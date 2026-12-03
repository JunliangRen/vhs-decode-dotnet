using System.Runtime.Intrinsics.X86;

namespace VHSDecode.Core.Dsp;

public static partial class SosFilter
{
    private static void ConvertToFloat32(
        IReadOnlyList<SosSection> sections,
        Span<FloatSosSection> output)
    {
        if (output.Length != sections.Count)
        {
            throw new ArgumentException(
                "Float SOS destination length must match the section count.",
                nameof(output));
        }

        for (int i = 0; i < sections.Count; i++)
        {
            SosSection section = sections[i];
            output[i] = new FloatSosSection(
                (float)section.B0,
                (float)section.B1,
                (float)section.B2,
                (float)section.A0,
                (float)section.A1,
                (float)section.A2);
        }
    }

    private static float[] ConvertToFloat32(ReadOnlySpan<double> input)
    {
        var output = new float[input.Length];
        ConvertToFloat32(input, output);
        return output;
    }

    private static unsafe void ConvertToFloat32(ReadOnlySpan<double> input, Span<float> output)
    {
        if (output.Length < input.Length)
        {
            throw new ArgumentException("Output span is shorter than the input span.", nameof(output));
        }

        int index = 0;
        if (Avx.IsSupported)
        {
            fixed (double* inputPointer = input)
            fixed (float* outputPointer = output)
            {
                int vectorizedEnd = input.Length - (input.Length % 4);
                for (; index < vectorizedEnd; index += 4)
                {
                    Sse.Store(
                        outputPointer + index,
                        Avx.ConvertToVector128Single(Avx.LoadVector256(inputPointer + index)));
                }
            }
        }

        for (; index < input.Length; index++)
        {
            output[index] = (float)input[index];
        }
    }

    private static unsafe void ConvertToFloat64(ReadOnlySpan<float> input, Span<double> output)
    {
        if (output.Length < input.Length)
        {
            throw new ArgumentException("Output span is shorter than the input span.", nameof(output));
        }

        int index = 0;
        if (Avx.IsSupported)
        {
            fixed (float* inputPointer = input)
            fixed (double* outputPointer = output)
            {
                int vectorizedEnd = input.Length - (input.Length % 4);
                for (; index < vectorizedEnd; index += 4)
                {
                    Avx.Store(
                        outputPointer + index,
                        Avx.ConvertToVector256Double(Sse.LoadVector128(inputPointer + index)));
                }
            }
        }

        for (; index < input.Length; index++)
        {
            output[index] = input[index];
        }
    }

    private static void WriteOddExtension(
        ReadOnlySpan<double> input,
        int edge,
        Span<double> output)
    {
        if (input.Length <= edge)
        {
            throw new ArgumentException("Input length must be greater than pad length.");
        }

        int outputLength = checked(input.Length + (edge * 2));
        if (output.Length < outputLength)
        {
            throw new ArgumentException("Output span is shorter than the extended input.", nameof(output));
        }

        double first = input[0];
        for (int i = 0; i < edge; i++)
        {
            output[i] = (2.0 * first) - input[edge - i];
        }

        input.CopyTo(output.Slice(edge, input.Length));

        double last = input[^1];
        for (int i = 0; i < edge; i++)
        {
            output[edge + input.Length + i] = (2.0 * last) - input[input.Length - 2 - i];
        }
    }

    private static void WriteOddExtensionFloat32(
        ReadOnlySpan<float> input,
        int edge,
        Span<float> output)
    {
        if (input.Length <= edge)
        {
            throw new ArgumentException("Input length must be greater than pad length.");
        }

        int outputLength = checked(input.Length + (edge * 2));
        if (output.Length < outputLength)
        {
            throw new ArgumentException("Output span is shorter than the extended input.", nameof(output));
        }

        WriteOddExtensionEdgesFloat32(input, output[..edge], output.Slice(edge + input.Length, edge));
        input.CopyTo(output.Slice(edge, input.Length));
    }

    private static void WriteOddExtensionEdgesFloat32(
        ReadOnlySpan<float> input,
        Span<float> left,
        Span<float> right)
    {
        float first = input[0];
        float last = input[^1];
        for (int i = 0; i < left.Length; i++)
        {
            left[i] = (2.0f * first) - input[left.Length - i];
            right[i] = (2.0f * last) - input[input.Length - 2 - i];
        }
    }

    private static void WriteOddExtensionFloat32(
        ReadOnlySpan<double> input,
        int edge,
        Span<float> output)
    {
        if (input.Length <= edge)
        {
            throw new ArgumentException("Input length must be greater than pad length.");
        }

        int outputLength = checked(input.Length + (edge * 2));
        if (output.Length < outputLength)
        {
            throw new ArgumentException("Output span is shorter than the extended input.", nameof(output));
        }

        float first = (float)input[0];
        for (int i = 0; i < edge; i++)
        {
            output[i] = (2.0f * first) - (float)input[edge - i];
        }

        ConvertToFloat32(input, output.Slice(edge, input.Length));

        float last = (float)input[^1];
        for (int i = 0; i < edge; i++)
        {
            output[edge + input.Length + i] = (2.0f * last) - (float)input[input.Length - 2 - i];
        }
    }
}
