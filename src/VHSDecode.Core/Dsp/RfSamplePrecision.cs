using System.Runtime.Intrinsics.X86;

namespace VHSDecode.Core.Dsp;

internal static class RfSamplePrecision
{
    internal static unsafe void Narrow(
        ReadOnlySpan<double> input,
        Span<float> output)
    {
        if (output.Length < input.Length)
        {
            throw new ArgumentException("Destination is shorter than the source.", nameof(output));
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
                        Avx.ConvertToVector128Single(
                            Avx.LoadVector256(inputPointer + index)));
                }
            }
        }

        for (; index < input.Length; index++)
        {
            output[index] = (float)input[index];
        }
    }

    internal static unsafe void Widen(
        ReadOnlySpan<float> input,
        Span<double> output)
    {
        if (output.Length < input.Length)
        {
            throw new ArgumentException("Destination is shorter than the source.", nameof(output));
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
                        Avx.ConvertToVector256Double(
                            Sse.LoadVector128(inputPointer + index)));
                }
            }
        }

        for (; index < input.Length; index++)
        {
            output[index] = input[index];
        }
    }

    internal static unsafe void QuantizeToFloat32InPlace(Span<double> values)
    {
        int index = 0;
        if (Avx.IsSupported)
        {
            fixed (double* valuesPointer = values)
            {
                int vectorizedEnd = values.Length - (values.Length % 4);
                for (; index < vectorizedEnd; index += 4)
                {
                    Avx.Store(
                        valuesPointer + index,
                        Avx.ConvertToVector256Double(
                            Avx.ConvertToVector128Single(
                                Avx.LoadVector256(valuesPointer + index))));
                }
            }
        }

        for (; index < values.Length; index++)
        {
            values[index] = (float)values[index];
        }
    }
}
