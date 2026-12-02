using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VHSDecode.Core.Rf;

internal static class Pcm16SampleConversion
{
    internal static unsafe void ToDouble(
        ReadOnlySpan<short> source,
        Span<double> destination)
    {
        if (destination.Length < source.Length)
        {
            throw new ArgumentException(
                "PCM16 conversion destination is shorter than the source.",
                nameof(destination));
        }

        int index = 0;
        if (Avx2.IsSupported)
        {
            fixed (short* sourcePointer = source)
            fixed (double* destinationPointer = destination)
            {
                int vectorizedEnd = source.Length - (source.Length % 8);
                for (; index < vectorizedEnd; index += 8)
                {
                    var integers = Avx2.ConvertToVector256Int32(
                        Sse2.LoadVector128(sourcePointer + index));
                    Avx.Store(
                        destinationPointer + index,
                        Avx.ConvertToVector256Double(integers.GetLower()));
                    Avx.Store(
                        destinationPointer + index + 4,
                        Avx.ConvertToVector256Double(integers.GetUpper()));
                }
            }
        }

        for (; index < source.Length; index++)
        {
            destination[index] = source[index];
        }
    }

    internal static unsafe void ToFloat(
        ReadOnlySpan<short> source,
        Span<float> destination)
    {
        if (destination.Length < source.Length)
        {
            throw new ArgumentException(
                "PCM16 conversion destination is shorter than the source.",
                nameof(destination));
        }

        int index = 0;
        if (Avx2.IsSupported)
        {
            fixed (short* sourcePointer = source)
            fixed (float* destinationPointer = destination)
            {
                int vectorizedEnd = source.Length - (source.Length % 8);
                for (; index < vectorizedEnd; index += 8)
                {
                    Vector256<int> integers = Avx2.ConvertToVector256Int32(
                        Sse2.LoadVector128(sourcePointer + index));
                    Avx.Store(
                        destinationPointer + index,
                        Avx.ConvertToVector256Single(integers));
                }
            }
        }

        for (; index < source.Length; index++)
        {
            destination[index] = source[index];
        }
    }
}
