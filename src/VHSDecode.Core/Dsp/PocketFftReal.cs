// Radix-2/4 real FFT adapted from pocketfft's BSD-3-Clause implementation.
using System.Numerics;

namespace VHSDecode.Core.Dsp;

public static partial class PocketFftReal
{
    private static readonly SingleCreationCache<int, Plan> Plans = new();

    public static Complex[] Forward(ReadOnlySpan<double> input)
    {
        if (input.Length < 2 || (input.Length & (input.Length - 1)) != 0)
        {
            throw new ArgumentException("Real FFT length must be a power of two of at least two.", nameof(input));
        }

        var output = new Complex[(input.Length / 2) + 1];
        Plans.GetOrAdd(input.Length, static length => new Plan(length)).Forward(input, output);
        return output;
    }

    internal static void Forward(ReadOnlySpan<double> input, Complex[] output)
    {
        if (input.Length < 2 || (input.Length & (input.Length - 1)) != 0)
        {
            throw new ArgumentException("Real FFT length must be a power of two of at least two.", nameof(input));
        }

        ArgumentNullException.ThrowIfNull(output);
        int outputLength = (input.Length / 2) + 1;
        if (output.Length < outputLength)
        {
            throw new ArgumentException("Output buffer is shorter than the real half-spectrum.", nameof(output));
        }

        Plans.GetOrAdd(input.Length, static length => new Plan(length)).Forward(input, output);
    }

    internal static void ForwardOwned(double[] input, Complex[] output)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Length < 2 || (input.Length & (input.Length - 1)) != 0)
        {
            throw new ArgumentException("Real FFT length must be a power of two of at least two.", nameof(input));
        }

        ArgumentNullException.ThrowIfNull(output);
        int outputLength = (input.Length / 2) + 1;
        if (output.Length < outputLength)
        {
            throw new ArgumentException("Output buffer is shorter than the real half-spectrum.", nameof(output));
        }

        Plans.GetOrAdd(input.Length, static length => new Plan(length)).ForwardOwned(input, output);
    }

    public static double[] Inverse(ReadOnlySpan<Complex> input, int outputLength)
    {
        if (outputLength < 2 || (outputLength & (outputLength - 1)) != 0)
        {
            throw new ArgumentException("Real FFT length must be a power of two of at least two.", nameof(outputLength));
        }

        if (input.Length != (outputLength / 2) + 1)
        {
            throw new ArgumentException("Half-spectrum length does not match the requested real output length.", nameof(input));
        }

        var output = new double[outputLength];
        Plans.GetOrAdd(outputLength, static length => new Plan(length)).Inverse(input, output);
        return output;
    }

    internal static void Inverse(
        ReadOnlySpan<Complex> input,
        int outputLength,
        double[] output)
    {
        if (outputLength < 2 || (outputLength & (outputLength - 1)) != 0)
        {
            throw new ArgumentException("Real FFT length must be a power of two of at least two.", nameof(outputLength));
        }

        if (input.Length != (outputLength / 2) + 1)
        {
            throw new ArgumentException("Half-spectrum length does not match the requested real output length.", nameof(input));
        }

        ArgumentNullException.ThrowIfNull(output);
        if (output.Length < outputLength)
        {
            throw new ArgumentException("Output buffer is shorter than the requested real transform length.", nameof(output));
        }

        Plans.GetOrAdd(outputLength, static length => new Plan(length)).Inverse(input, output);
    }

    internal static double[] InverseScalarReference(
        ReadOnlySpan<Complex> input,
        int outputLength)
    {
        if (outputLength < 2 || (outputLength & (outputLength - 1)) != 0)
        {
            throw new ArgumentException("Real FFT length must be a power of two of at least two.", nameof(outputLength));
        }

        if (input.Length != (outputLength / 2) + 1)
        {
            throw new ArgumentException("Half-spectrum length does not match the requested real output length.", nameof(input));
        }

        var output = new double[outputLength];
        Plans.GetOrAdd(outputLength, static length => new Plan(length))
            .Inverse(input, output, permitAvx: false);
        return output;
    }
}
