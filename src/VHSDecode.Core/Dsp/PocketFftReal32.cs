// Float32 mixed-radix real FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftReal32
{
    private const int MinimumParallelComplexifiedPairs = 8 * 1024;
    private static readonly SingleCreationCache<int, Plan> Plans = new();

    internal static Complex32[] Forward(ReadOnlySpan<float> input)
    {
        ValidateLength(input.Length, nameof(input));

        return Plans.GetOrAdd(
            input.Length,
            static length => new Plan(length)).Forward(input);
    }

    internal static void ForwardPowerOfTwo(
        ReadOnlySpan<float> input,
        float[] packedWorkspace,
        Span<Complex32> output)
    {
        ArgumentNullException.ThrowIfNull(packedWorkspace);
        ValidateLength(input.Length, nameof(input));
        ValidateWorkspaceLength(
            packedWorkspace.Length,
            input.Length,
            nameof(packedWorkspace));
        ValidateWorkspaceLength(
            output.Length,
            (input.Length / 2) + 1,
            nameof(output));
        Plans.GetOrAdd(
                input.Length,
                static length => new Plan(length))
            .Forward(input, packedWorkspace, output);
    }

    internal static Complex32[] ForwardDucc(ReadOnlySpan<float> input)
    {
        ValidateLength(input.Length, nameof(input));
        return Plans.GetOrAdd(
            input.Length,
            static length => new Plan(length)).ForwardDucc(input);
    }

    internal static float[] Inverse(
        ReadOnlySpan<Complex32> input,
        int outputLength)
    {
        ValidateLength(outputLength, nameof(outputLength));

        if (input.Length != (outputLength / 2) + 1)
        {
            throw new ArgumentException(
                "Half-spectrum length does not match the requested real output length.",
                nameof(input));
        }

        return Plans.GetOrAdd(
            outputLength,
            static length => new Plan(length)).Inverse(input);
    }

    internal static void InversePowerOfTwo(
        ReadOnlySpan<Complex32> input,
        float[] output)
    {
        ArgumentNullException.ThrowIfNull(output);
        ValidateLength(output.Length, nameof(output));
        if (input.Length != (output.Length / 2) + 1)
        {
            throw new ArgumentException(
                "Half-spectrum length does not match the requested real output length.",
                nameof(input));
        }

        Plans.GetOrAdd(
                output.Length,
                static length => new Plan(length))
            .Inverse(input, output);
    }

    internal static Complex32[] ForwardAnyLength(
        ReadOnlySpan<float> input,
        int workerThreads = 1)
    {
        ValidateSupportedEvenLength(input.Length, nameof(input));
        return Plans.GetOrAdd(
            input.Length,
            static length => new Plan(length)).ForwardDucc(
                input,
                workerThreads);
    }

    internal static void ForwardAnyLength(
        ReadOnlySpan<float> input,
        Complex32[] complexInput,
        Complex32[] transformScratch,
        Span<Complex32> output,
        int workerThreads = 1)
    {
        ArgumentNullException.ThrowIfNull(complexInput);
        ArgumentNullException.ThrowIfNull(transformScratch);
        ValidateSupportedEvenLength(input.Length, nameof(input));
        int complexLength = input.Length / 2;
        ValidateWorkspaceLength(
            complexInput.Length,
            complexLength,
            nameof(complexInput));
        ValidateWorkspaceLength(
            transformScratch.Length,
            complexLength,
            nameof(transformScratch));
        ValidateWorkspaceLength(
            output.Length,
            complexLength + 1,
            nameof(output));
        Plans.GetOrAdd(
                input.Length,
                static length => new Plan(length))
            .ForwardDucc(
                input,
                complexInput,
                transformScratch,
                output,
                workerThreads);
    }

    internal static float[] InverseAnyLength(
        ReadOnlySpan<Complex32> input,
        int outputLength,
        int workerThreads = 1)
    {
        ValidateSupportedEvenLength(outputLength, nameof(outputLength));
        if (input.Length != (outputLength / 2) + 1)
        {
            throw new ArgumentException(
                "Half-spectrum length does not match the requested real output length.",
                nameof(input));
        }

        return Plans.GetOrAdd(
            outputLength,
            static length => new Plan(length)).InverseDucc(
                input,
                workerThreads);
    }

    internal static void InverseAnyLength(
        Complex32[] input,
        int outputLength,
        Complex32[] complexInput,
        Complex32[] transformScratch,
        Span<float> output,
        int workerThreads = 1)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(complexInput);
        ArgumentNullException.ThrowIfNull(transformScratch);
        ValidateSupportedEvenLength(outputLength, nameof(outputLength));
        int complexLength = outputLength / 2;
        ValidateWorkspaceLength(
            input.Length,
            complexLength + 1,
            nameof(input));
        ValidateWorkspaceLength(
            complexInput.Length,
            complexLength,
            nameof(complexInput));
        ValidateWorkspaceLength(
            transformScratch.Length,
            complexLength,
            nameof(transformScratch));
        ValidateWorkspaceLength(
            output.Length,
            outputLength,
            nameof(output));
        Plans.GetOrAdd(
                outputLength,
                static length => new Plan(length))
            .InverseDucc(
                input,
                complexInput,
                transformScratch,
                output,
                workerThreads);
    }

    private static void ValidateWorkspaceLength(
        int actual,
        int expected,
        string parameterName)
    {
        if (actual != expected)
        {
            throw new ArgumentException(
                "FFT workspace length does not match the transform length.",
                parameterName);
        }
    }

    private static void ValidateSupportedEvenLength(
        int length,
        string parameterName)
    {
        if (length < 4 || (length & 1) != 0)
        {
            throw new ArgumentException(
                "Real FFT length must be an even number of at least four.",
                parameterName);
        }

        int remaining = length / 2;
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
                "Half of the real FFT length may contain only factors 2, 3, 5, 7, and 11.",
                parameterName);
        }
    }

    private static void ValidateLength(int length, string parameterName)
    {
        if (length < 2 || (length & (length - 1)) != 0)
        {
            throw new ArgumentException(
                "Real FFT length must be a power of two of at least two.",
                parameterName);
        }
    }
}
