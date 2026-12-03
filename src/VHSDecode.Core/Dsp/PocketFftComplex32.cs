// Float32 mixed-radix complex FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.
using System.Runtime.Intrinsics;

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftComplex32
{
    private static readonly SingleCreationCache<int, SinCos2PiByN> Roots = new(capacity: 32);
    private static readonly SingleCreationCache<(int Length, int RootLength), Plan> RootedPlans = new();
    private static readonly Vector256<float> FloatAbsoluteValueMask =
        Vector256.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFU));
    private static readonly Vector256<float> FloatPass3MaximumSafeMagnitude =
        Vector256.Create(float.MaxValue / 16.0f);
    private static readonly Vector256<float> FloatPass5MaximumSafeMagnitude =
        Vector256.Create(float.MaxValue / 16.0f);
    private static readonly Vector256<float> FloatPass11MaximumSafeMagnitude =
        Vector256.Create(float.MaxValue / 64.0f);
    private static readonly Vector256<int> Pass5PacketGatherIndices =
        Vector256.Create(0, 1, 10, 11, 20, 21, 30, 31);
    private static readonly Vector256<int> Pass11PacketGatherIndices =
        Vector256.Create(0, 1, 22, 23, 44, 45, 66, 67);
    private static readonly Vector256<float> NegateEvenComponents =
        Vector256.Create(-0.0f, 0.0f, -0.0f, 0.0f, -0.0f, 0.0f, -0.0f, 0.0f);
    [ThreadStatic]
    private static Value[]? _planValues;
    [ThreadStatic]
    private static Value[]? _planScratch;

    internal static Complex32[] ForwardDucc(
        ReadOnlySpan<Complex32> input,
        int workerThreads = 1)
    {
        ValidateLength(input.Length, nameof(input));
        if (input.Length is > 300 and <= 100_000)
        {
            return TransformDuccVectorized(input);
        }

        return input.Length > 10_000
            ? TransformLargeMultipass(
                input,
                input.Length,
                workerThreads)
            : new Plan(input.Length, input.Length).Transform(input);
    }

    internal static Complex32[] ForwardDuccOwned(
        Complex32[] input,
        int workerThreads = 1)
    {
        ArgumentNullException.ThrowIfNull(input);
        ValidateLength(input.Length, nameof(input));
        if (input.Length is > 300 and <= 100_000)
        {
            return TransformDuccVectorized(input);
        }

        return input.Length > 10_000
            ? TransformLargeMultipassOwned(
                input,
                input.Length,
                workerThreads)
            : new Plan(input.Length, input.Length).Transform(input);
    }

    internal static Complex32[] ForwardDuccOwned(
        Complex32[] input,
        Complex32[] scratch,
        int workerThreads = 1)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(scratch);
        ValidateLength(input.Length, nameof(input));
        ValidateTransformScratch(input, scratch);
        if (input.Length is > 300 and <= 100_000)
        {
            return TransformDuccVectorized(input);
        }

        return input.Length > 10_000
            ? TransformLargeMultipassOwned(
                input,
                input.Length,
                workerThreads,
                scratch)
            : new Plan(input.Length, input.Length).Transform(input);
    }

    internal static Complex32[] ForwardAnyLengthDucc(
        ReadOnlySpan<Complex32> input,
        int workerThreads = 1)
    {
        ValidateSupportedLength(input.Length, nameof(input));
        if (input.Length is > 300 and <= 100_000
            && input.Length % 4 == 0)
        {
            return TransformDuccVectorized(input);
        }

        return TransformWithRootLength(
            input,
            input.Length,
            workerThreads);
    }

    internal static Complex32[] TransformDirectScalarReference(
        ReadOnlySpan<Complex32> input)
    {
        ValidateSupportedLength(input.Length, nameof(input));
        return new Plan(input.Length, input.Length)
            .Transform(
                input,
                permitPass3Avx: false,
                permitPass5Avx: false,
                permitPass11Avx: false);
    }

    internal static Complex32[] TransformDirectPass11ScalarReference(
        ReadOnlySpan<Complex32> input)
    {
        ValidateSupportedLength(input.Length, nameof(input));
        return RootedPlans.GetOrAdd(
                (input.Length, input.Length),
                static key => new Plan(key.Length, key.RootLength))
            .Transform(
                input,
                permitPass3Avx: true,
                permitPass5Avx: true,
                permitPass11Avx: false);
    }

    internal static Complex32[] ForwardAnyLengthDuccOwned(
        Complex32[] input,
        int workerThreads = 1)
    {
        ArgumentNullException.ThrowIfNull(input);
        ValidateSupportedLength(input.Length, nameof(input));
        if (input.Length is > 300 and <= 100_000
            && input.Length % 4 == 0)
        {
            return TransformDuccVectorized(input);
        }

        return TransformWithRootLengthOwned(
            input,
            input.Length,
            workerThreads);
    }

    internal static Complex32[] ForwardAnyLengthDuccOwned(
        Complex32[] input,
        Complex32[] scratch,
        int workerThreads = 1)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(scratch);
        ValidateSupportedLength(input.Length, nameof(input));
        ValidateTransformScratch(input, scratch);
        if (input.Length is > 300 and <= 100_000
            && input.Length % 4 == 0)
        {
            return TransformDuccVectorized(input);
        }

        return TransformWithRootLengthOwned(
            input,
            input.Length,
            workerThreads,
            scratch);
    }

    internal static Complex32[] InverseAnyLengthDucc(
        ReadOnlySpan<Complex32> input,
        int workerThreads = 1)
    {
        Complex32[] transformed = BackwardAnyLengthDucc(
            input,
            workerThreads);
        float normalization = 1.0f / input.Length;
        for (int i = 0; i < transformed.Length; i++)
        {
            transformed[i] = new Complex32(
                transformed[i].Real * normalization,
                transformed[i].Imaginary * normalization);
        }

        return transformed;
    }

    internal static Complex32[] BackwardAnyLengthDucc(
        ReadOnlySpan<Complex32> input,
        int workerThreads = 1)
    {
        ValidateSupportedLength(input.Length, nameof(input));
        var conjugated = new Complex32[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            conjugated[i] = new Complex32(
                input[i].Real,
                -input[i].Imaginary);
        }

        return TransformConjugatedBackwardOwned(
            conjugated,
            scratch: null,
            workerThreads: workerThreads);
    }

    internal static Complex32[] BackwardAnyLengthDuccOwned(
        Complex32[] input,
        int workerThreads = 1)
    {
        ArgumentNullException.ThrowIfNull(input);
        ValidateSupportedLength(input.Length, nameof(input));
        for (int i = 0; i < input.Length; i++)
        {
            input[i] = new Complex32(
                input[i].Real,
                -input[i].Imaginary);
        }

        return TransformConjugatedBackwardOwned(
            input,
            scratch: null,
            workerThreads: workerThreads);
    }

    internal static Complex32[] BackwardAnyLengthDuccOwned(
        Complex32[] input,
        Complex32[] scratch,
        int workerThreads = 1)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(scratch);
        ValidateSupportedLength(input.Length, nameof(input));
        ValidateTransformScratch(input, scratch);
        for (int i = 0; i < input.Length; i++)
        {
            input[i] = new Complex32(
                input[i].Real,
                -input[i].Imaginary);
        }

        return TransformConjugatedBackwardOwned(
            input,
            scratch,
            workerThreads);
    }

    private static Complex32[] TransformConjugatedBackwardOwned(
        Complex32[] conjugated,
        Complex32[]? scratch,
        int workerThreads)
    {
        Complex32[] transformed = scratch is null
            ? ForwardAnyLengthDuccOwned(
                conjugated,
                workerThreads)
            : ForwardAnyLengthDuccOwned(
                conjugated,
                scratch,
                workerThreads);
        for (int i = 0; i < transformed.Length; i++)
        {
            float imaginary = transformed[i].Imaginary;
            transformed[i] = new Complex32(
                transformed[i].Real,
                imaginary == 0.0f ? 0.0f : -imaginary);
        }

        return transformed;
    }

    private static Complex32[] TransformWithRootLength(
        ReadOnlySpan<Complex32> input,
        int rootLength,
        int workerThreads = 1)
    {
        ValidateSupportedLength(input.Length, nameof(input));
        if (input.Length > 10_000)
        {
            return TransformLargeMultipass(
                input,
                rootLength,
                workerThreads);
        }

        return RootedPlans.GetOrAdd(
                (input.Length, rootLength),
                static key => new Plan(key.Length, key.RootLength))
            .Transform(input);
    }

    private static Complex32[] TransformWithRootLengthOwned(
        Complex32[] input,
        int rootLength,
        int workerThreads = 1,
        Complex32[]? scratch = null)
    {
        ValidateSupportedLength(input.Length, nameof(input));
        if (input.Length > 10_000)
        {
            return TransformLargeMultipassOwned(
                input,
                rootLength,
                workerThreads,
                scratch);
        }

        return RootedPlans.GetOrAdd(
                (input.Length, rootLength),
                static key => new Plan(key.Length, key.RootLength))
            .Transform(input);
    }

    private static T[] EnsureCapacity<T>(ref T[]? buffer, int length)
    {
        if (buffer is null || buffer.Length < length)
        {
            buffer = new T[length];
        }

        return buffer;
    }

    private static Complex32[] TransformDuccVectorized(
        ReadOnlySpan<Complex32> input)
    {
        const int VectorLength = 4;
        int laneLength = input.Length / VectorLength;
        Complex32[] firstPass = Plan.TransformInitialRadix4(input);
        var lanes = new Complex32[VectorLength][];
        var laneInput = new Complex32[laneLength];
        for (int lane = 0; lane < VectorLength; lane++)
        {
            for (int i = 0; i < laneLength; i++)
            {
                laneInput[i] = firstPass[(lane * laneLength) + i];
            }

            lanes[lane] = TransformWithRootLength(laneInput, input.Length);
        }

        var output = new Complex32[input.Length];
        for (int i = 0; i < laneLength; i++)
        {
            for (int lane = 0; lane < VectorLength; lane++)
            {
                output[(i * VectorLength) + lane] = lanes[lane][i];
            }
        }

        return output;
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

    private static void ValidateSupportedLength(
        int length,
        string parameterName)
    {
        if (length < 2)
        {
            throw new ArgumentException(
                "Complex FFT length must be at least two.",
                parameterName);
        }

        int remaining = length;
        foreach (int radix in new[] { 2, 3, 5, 7, 11 })
        {
            while (remaining % radix == 0)
            {
                remaining /= radix;
            }
        }

        if (remaining != 1)
        {
            throw new ArgumentException(
                "Complex FFT length may contain only factors 2, 3, 5, 7, and 11.",
                parameterName);
        }
    }
}
