// Radix-2/4/8 complex FFT adapted from pocketfft's BSD-3-Clause implementation.
using System.Numerics;
using System.Runtime.Intrinsics;

namespace VHSDecode.Core.Dsp;

public static partial class PocketFftComplex
{
    private const byte SwapComplexComponents = 0b0101;
    private const byte SelectImaginaryComponents = 0b1010;
    private const double Pass8HalfSqrt2 = 0.707106781186547524400844362104849;
    private static readonly Vector256<double> NegateAllComponents = Vector256.Create(-0.0);
    private static readonly Vector256<double> NegateEvenComponents =
        Vector256.Create(-0.0, 0.0, -0.0, 0.0);
    private static readonly Vector256<double> NegateOddComponents =
        Vector256.Create(0.0, -0.0, 0.0, -0.0);
    private static readonly Vector256<double> Pass8HalfSqrt2Vector =
        Vector256.Create(Pass8HalfSqrt2);
    private static readonly Vector256<double> DoubleAbsoluteValueMask =
        Vector256.Create(BitConverter.UInt64BitsToDouble(0x7FFFFFFFFFFFFFFFUL));
    private static readonly SingleCreationCache<int, Plan> Plans = new();
    private static readonly SingleCreationCache<(int Length, int RootLength), Plan> RootedPlans = new();
    private static readonly SingleCreationCache<int, SinCos2PiByN> Roots = new();
    private static readonly SingleCreationCache<int, DuccPacketPlan> DuccPacketPlans = new();
    private static readonly Lazy<Value[]> DuccReal32KRoots = new(CreateDuccReal32KRoots);
    [ThreadStatic]
    private static Complex[]? _packetStage;
    [ThreadStatic]
    private static Complex[]? _packetFirst;
    [ThreadStatic]
    private static Complex[]? _realInput;
    [ThreadStatic]
    private static Complex[]? _realHalfSpectrum;
    [ThreadStatic]
    private static Value[]? _planScratch;

    public static Complex[] Forward(ReadOnlySpan<Complex> input)
        => Transform(input, forward: true);

    internal static Complex[] ForwardDucc(ReadOnlySpan<Complex> input)
    {
        ValidateLength(input.Length, nameof(input));
        return input.Length > 10_000
            ? TransformDuccPacketized(input, forward: true)
            : Forward(input);
    }

    internal static void ForwardDuccInPlace(Complex[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateLength(values.Length, nameof(values));
        if (values.Length > 10_000)
        {
            TransformDuccPacketized(values, forward: true, values);
        }
        else
        {
            Plans.GetOrAdd(values.Length, static length => new Plan(length))
                .Transform(values, values, forward: true);
        }
    }

    internal static Complex[] ForwardDucc(ReadOnlySpan<double> input)
    {
        ValidateLength(input.Length, nameof(input));
        var complexInput = new Complex[input.Length];
        for (int i = 0; i < complexInput.Length; i++)
        {
            complexInput[i] = new Complex(input[i], 0.0);
        }

        return input.Length > 10_000
            ? TransformDuccPacketized(complexInput, forward: true)
            : Forward(complexInput);
    }

    internal static Complex[] InverseDucc(ReadOnlySpan<Complex> input)
    {
        ValidateLength(input.Length, nameof(input));
        return input.Length > 10_000
            ? TransformDuccPacketized(input, forward: false)
            : Inverse(input);
    }

    internal static void InverseDuccInPlace(Complex[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateLength(values.Length, nameof(values));
        if (values.Length > 10_000)
        {
            TransformDuccPacketized(values, forward: false, values);
        }
        else
        {
            Plans.GetOrAdd(values.Length, static length => new Plan(length))
                .Transform(values, values, forward: false);
        }
    }

    public static Complex[] ForwardReal(ReadOnlySpan<double> input)
    {
        ValidateLength(input.Length, nameof(input));
        var output = new Complex[input.Length];
        Plans.GetOrAdd(input.Length, static length => new Plan(length))
            .TransformReal(input, output);
        return output;
    }

    internal static void ForwardReal(
        ReadOnlySpan<double> input,
        Span<Complex> output)
    {
        ValidateLength(input.Length, nameof(input));
        if (output.Length != input.Length)
        {
            throw new ArgumentException(
                "FFT output length must match the input length.",
                nameof(output));
        }

        Plans.GetOrAdd(input.Length, static length => new Plan(length))
            .TransformReal(input, output);
    }

    internal static void ForwardRealScalarStagingReference(
        ReadOnlySpan<double> input,
        Span<Complex> output)
    {
        ValidateLength(input.Length, nameof(input));
        if (output.Length != input.Length)
        {
            throw new ArgumentException(
                "FFT output length must match the input length.",
                nameof(output));
        }

        Plans.GetOrAdd(input.Length, static length => new Plan(length))
            .TransformReal(
                input,
                output,
                permitStagingAvx: false,
                permitTransformAvx: true);
    }

    public static Complex[] Inverse(ReadOnlySpan<Complex> input)
        => Transform(input, forward: false);

    internal static Complex[] TransformScalarReference(
        ReadOnlySpan<Complex> input,
        bool forward)
    {
        ValidateLength(input.Length, nameof(input));
        return Plans.GetOrAdd(input.Length, static length => new Plan(length))
            .Transform(input, forward, permitAvx: false);
    }

    internal static void Inverse(
        ReadOnlySpan<Complex> input,
        Span<Complex> output)
    {
        ValidateLength(input.Length, nameof(input));
        if (output.Length != input.Length)
        {
            throw new ArgumentException(
                "FFT output length must match the input length.",
                nameof(output));
        }

        Plans.GetOrAdd(input.Length, static length => new Plan(length))
            .Transform(input, output, forward: false);
    }

    internal static Complex[] InverseOwned(
        Complex[] input,
        Complex[] scratch)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(scratch);
        ValidateLength(input.Length, nameof(input));
        if (scratch.Length != input.Length)
        {
            throw new ArgumentException(
                "FFT scratch length must match the input length.",
                nameof(scratch));
        }

        if (ReferenceEquals(input, scratch))
        {
            throw new ArgumentException(
                "Owned FFT input and scratch buffers must be distinct.",
                nameof(scratch));
        }

        return Plans.GetOrAdd(input.Length, static length => new Plan(length))
            .TransformOwned(input, scratch, forward: false);
    }

    private static Complex[] Transform(ReadOnlySpan<Complex> input, bool forward)
    {
        ValidateLength(input.Length, nameof(input));
        return Plans.GetOrAdd(input.Length, static length => new Plan(length))
            .Transform(input, forward);
    }

    private static void ValidateLength(int length, string parameterName)
    {
        if (length < 2 || (length & (length - 1)) != 0)
        {
            throw new ArgumentException(
                "Complex FFT length must be a power of two of at least two.",
                parameterName);
        }
    }

    private static T[] EnsureCapacity<T>(ref T[]? buffer, int length)
    {
        if (buffer is null || buffer.Length < length)
        {
            buffer = new T[length];
        }

        return buffer;
    }
}
