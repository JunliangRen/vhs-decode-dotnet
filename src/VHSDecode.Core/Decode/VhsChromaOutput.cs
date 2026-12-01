using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal static class VhsChromaOutput
{
    internal const double S16AbsMax = 32767.0;

    internal static ushort[] ChromaToU16(ReadOnlySpan<double> chroma)
    {
        var output = new ushort[chroma.Length];
        ChromaToU16(chroma, output);
        return output;
    }

    internal static void ChromaToU16(ReadOnlySpan<double> chroma, Span<ushort> output)
    {
        if (output.Length != chroma.Length)
        {
            throw new ArgumentException("Output length must match chroma length.", nameof(output));
        }

        int vectorizedLength = chroma.Length & ~3;
        int index = 0;
        if (Avx2.IsSupported && Sse41.IsSupported)
        {
            Vector256<double> offsetVector = Vector256.Create(S16AbsMax);
            Vector256<double> maximumVector = Vector256.Create((double)ushort.MaxValue);
            Vector256<long> exponentMask = Vector256.Create(0x7FF0_0000_0000_0000L);
            ref double sourceReference = ref MemoryMarshal.GetReference(chroma);
            ref ushort destinationReference = ref MemoryMarshal.GetReference(output);
            for (; index < vectorizedLength; index += 4)
            {
                Vector256<double> values = Vector256.LoadUnsafe(ref sourceReference, (nuint)index);
                Vector256<double> shifted = Avx.Add(values, offsetVector);
                Vector256<long> exponents = Avx2.And(shifted.AsInt64(), exponentMask);
                Vector256<double> finiteMask = Avx2.CompareGreaterThan(
                    exponentMask,
                    exponents).AsDouble();
                shifted = Avx.And(shifted, finiteMask);
                shifted = Avx.Max(shifted, Vector256<double>.Zero);
                shifted = Avx.Min(shifted, maximumVector);
                Vector128<int> converted = Avx.ConvertToVector128Int32WithTruncation(shifted);
                Vector128<ushort> packed = Sse41.PackUnsignedSaturate(
                    converted,
                    Vector128<int>.Zero);
                packed.GetLower().StoreUnsafe(ref destinationReference, (nuint)index);
            }
        }

        for (; index < vectorizedLength; index++)
        {
            double shifted = chroma[index] + S16AbsMax;
            output[index] = !double.IsFinite(shifted) || shifted <= 0.0
                ? ushort.MinValue
                : shifted >= ushort.MaxValue
                    ? ushort.MaxValue
                    : (ushort)shifted;
        }

        for (; index < chroma.Length; index++)
        {
            double shifted = chroma[index] + S16AbsMax;
            output[index] = !double.IsFinite(shifted) || shifted < long.MinValue || shifted > long.MaxValue
                ? ushort.MinValue
                : unchecked((ushort)(long)shifted);
        }

    }

    internal static double[] ApplyNtscComb(
        ReadOnlySpan<double> chroma,
        int lineLength,
        bool retainFloat32 = true)
    {
        double[] output = chroma.ToArray();
        ApplyCombInPlace(output, lineLength, lineDistance: 1, retainFloat32);
        return output;
    }

    internal static double[] ApplyPalComb(
        ReadOnlySpan<double> chroma,
        int lineLength,
        bool retainFloat32 = true)
    {
        double[] output = chroma.ToArray();
        ApplyCombInPlace(output, lineLength, lineDistance: 2, retainFloat32);
        return output;
    }

    internal static void ApplyNtscCombInPlace(
        Span<double> chroma,
        int lineLength,
        bool retainFloat32 = true)
        => ApplyCombInPlace(chroma, lineLength, lineDistance: 1, retainFloat32);

    internal static void ApplyPalCombInPlace(
        Span<double> chroma,
        int lineLength,
        bool retainFloat32 = true)
        => ApplyCombInPlace(chroma, lineLength, lineDistance: 2, retainFloat32);

    internal static void InitializeAutomaticGainChromaU16(
        Span<ushort> output,
        int firstProcessedSample,
        int configuredSampleCount)
    {
        output[..firstProcessedSample].Fill((ushort)S16AbsMax);
        output[configuredSampleCount..].Fill((ushort)S16AbsMax);
    }

    internal static void ValidateOutputLength(ushort[] output, int expectedLength)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (output.Length != expectedLength)
        {
            throw new ArgumentException("Output length must match chroma length.", nameof(output));
        }
    }

    internal static void WriteScaledChromaToU16(
        ReadOnlySpan<double> source,
        Span<ushort> output,
        int outputStart,
        double scale,
        int vectorizedLength)
    {
        Span<ushort> destination = output.Slice(outputStart, source.Length);
        int saturatingLength = Math.Clamp(vectorizedLength - outputStart, 0, source.Length);
        int index = 0;
        if (Avx2.IsSupported && Sse41.IsSupported)
        {
            int simdLength = saturatingLength & ~3;
            Vector256<double> scaleVector = Vector256.Create(scale);
            Vector256<double> offsetVector = Vector256.Create(S16AbsMax);
            Vector256<double> maximumVector = Vector256.Create((double)ushort.MaxValue);
            Vector256<long> exponentMask = Vector256.Create(0x7FF0_0000_0000_0000L);
            ref double sourceReference = ref MemoryMarshal.GetReference(source);
            ref ushort destinationReference = ref MemoryMarshal.GetReference(destination);
            for (; index < simdLength; index += 4)
            {
                Vector256<double> values = Vector256.LoadUnsafe(ref sourceReference, (nuint)index);
                Vector256<double> scaled = Avx.Multiply(values, scaleVector);
                Vector256<double> shifted = Avx.Add(scaled, offsetVector);
                // Ordered comparisons include infinities, so inspect exponent bits to match double.IsFinite.
                Vector256<long> exponents = Avx2.And(shifted.AsInt64(), exponentMask);
                Vector256<double> finiteMask = Avx2.CompareGreaterThan(exponentMask, exponents).AsDouble();
                shifted = Avx.And(shifted, finiteMask);
                shifted = Avx.Max(shifted, Vector256<double>.Zero);
                shifted = Avx.Min(shifted, maximumVector);
                Vector128<int> converted = Avx.ConvertToVector128Int32WithTruncation(shifted);
                Vector128<ushort> packed = Sse41.PackUnsignedSaturate(converted, Vector128<int>.Zero);
                packed.GetLower().StoreUnsafe(ref destinationReference, (nuint)index);
            }
        }

        for (; index < saturatingLength; index++)
        {
            double scaled = source[index] * scale;
            double shifted = scaled + S16AbsMax;
            destination[index] = !double.IsFinite(shifted) || shifted <= 0.0
                ? ushort.MinValue
                : shifted >= ushort.MaxValue
                    ? ushort.MaxValue
                    : (ushort)shifted;
        }

        for (; index < source.Length; index++)
        {
            double scaled = source[index] * scale;
            double shifted = scaled + S16AbsMax;
            destination[index] = !double.IsFinite(shifted) || shifted < long.MinValue || shifted > long.MaxValue
                ? ushort.MinValue
                : unchecked((ushort)(long)shifted);
        }
    }

    private static void ApplyCombInPlace(
        Span<double> chroma,
        int lineLength,
        int lineDistance,
        bool retainFloat32)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lineLength);

        int lineCount = chroma.Length / lineLength;
        if (lineCount <= VhsChromaGeometry.StartingLine + 2)
        {
            return;
        }

        int delayedLength = checked(lineDistance * lineLength);
        double[] rented = ArrayPool<double>.Shared.Rent(delayedLength);
        try
        {
            Span<double> delayedLines = rented.AsSpan(0, delayedLength);
            int firstDelayedStart = checked((VhsChromaGeometry.StartingLine - lineDistance) * lineLength);
            chroma.Slice(firstDelayedStart, delayedLength).CopyTo(delayedLines);

            for (int line = VhsChromaGeometry.StartingLine; line < lineCount - 2; line++)
            {
                int lineStart = line * lineLength;
                int advancedStart = (line + lineDistance) * lineLength;
                int delayedOffset = ((line - VhsChromaGeometry.StartingLine) % lineDistance) * lineLength;
                Span<double> delayedLine = delayedLines.Slice(delayedOffset, lineLength);
                for (int i = 0; i < lineLength; i++)
                {
                    double current = chroma[lineStart + i];
                    double advanced = chroma[advancedStart + i];
                    double delayed = delayedLine[i];
                    // Numba lowers PAL's float64 2H expression with the delayed term first; NTSC 1H retains source order.
                    double combined = !retainFloat32 && lineDistance == 2
                        ? ((current * 2.0) - delayed - advanced) / 4.0
                        : ((current * 2.0) - advanced - delayed) / 4.0;
                    chroma[lineStart + i] = retainFloat32 ? (double)(float)combined : combined;
                    delayedLine[i] = current;
                }
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(rented);
        }
    }
}
