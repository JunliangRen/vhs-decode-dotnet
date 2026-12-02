using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal static class VhsChromaFilters
{
    internal static double[] ApplyChromaPreFilter(
        ReadOnlySpan<double> chroma,
        VhsChromaFieldOptions options,
        double? previousChromaAfcCarrierHz = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        double[] output = chroma.ToArray();
        return ApplyConfiguredChromaPreFilter(output, options, previousChromaAfcCarrierHz)
            ?? output;
    }

    internal static double[]? ApplyConfiguredChromaPreFilter(
        ReadOnlySpan<double> chroma,
        VhsChromaFieldOptions options,
        double? previousChromaAfcCarrierHz = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        TransferFunction? preFilter = options.ChromaPreFilter;
        IReadOnlyList<SosSection>? preSosFilter = options.ChromaPreSosFilter;
        if (options.ChromaAfcTrackCarrier
            && options.ChromaAfcPreFilterLowHz > 0.0
            && options.ChromaAfcPreFilterUpperRatio > 0.0
            && options.ChromaAfcPreFilterOrder > 0
            && options.ChromaAfcDecodeSampleRateHz > 0.0)
        {
            double carrierHz = previousChromaAfcCarrierHz ?? options.ColorUnderCarrierHz;
            preSosFilter = VhsChromaFilterBuilder.BuildChromaAfcBandPassSosFilter(
                options.ChromaAfcPreFilterLowHz,
                carrierHz * options.ChromaAfcPreFilterUpperRatio,
                options.ChromaAfcPreFilterOrder,
                options.ChromaAfcDecodeSampleRateHz);
        }

        double[] output;
        if (preSosFilter is not null)
        {
            output = SosFilter.ApplyForwardBackward(preSosFilter, chroma);
        }
        else if (preFilter is not null)
        {
            output = IirFilter.ApplyForwardBackward(preFilter, chroma);
        }
        else
        {
            return null;
        }
        if (options.ChromaAudioNotchFilter is not null)
        {
            output = IirFilter.ApplyForwardBackward(options.ChromaAudioNotchFilter, output);
        }

        if (options.ChromaVideoNotchFilter is not null)
        {
            output = IirFilter.ApplyForwardBackward(options.ChromaVideoNotchFilter, output);
        }

        return ShiftChromaAndRemoveDc(output, options.ChromaPreFilterMoveSamples);
    }

    internal static double[] ShiftChromaAndRemoveDc(ReadOnlySpan<double> chroma, int move)
    {
        var output = new double[chroma.Length];
        if (chroma.Length == 0)
        {
            return output;
        }

        for (int i = 0; i < chroma.Length; i++)
        {
            output[VhsChromaGeometry.PositiveModulo(i + move, chroma.Length)] = chroma[i];
        }

        double mean = NumbaReduction.MeanFloat64FastMath(output);
        for (int i = 0; i < output.Length; i++)
        {
            output[i] -= mean;
        }

        return output;
    }

    internal static double[] ShiftChromaAndRemoveDcInPlace(double[] chroma, int move)
    {
        ArgumentNullException.ThrowIfNull(chroma);
        if (chroma.Length == 0)
        {
            return chroma;
        }

        FrequencyDomainFilter.RollInPlace(chroma, move);
        double mean = NumbaReduction.MeanFloat64FastMath(chroma);
        for (int i = 0; i < chroma.Length; i++)
        {
            chroma[i] -= mean;
        }

        return chroma;
    }

    internal static double[] ShiftChromaAndRemoveDcFloat32(ReadOnlySpan<double> chroma, int move)
    {
        if (chroma.IsEmpty)
        {
            return [];
        }

        var rolled = new double[chroma.Length];
        int destinationOffset = VhsChromaGeometry.PositiveModulo(move, chroma.Length);
        int firstCopyLength = chroma.Length - destinationOffset;
        chroma[..firstCopyLength].CopyTo(rolled.AsSpan(destinationOffset));
        if (destinationOffset != 0)
        {
            chroma[firstCopyLength..].CopyTo(rolled.AsSpan(0, destinationOffset));
        }

        RfBlockDecodePipeline.QuantizeToFloat32InPlace(rolled);

        float mean = MeanFloat32FastMath(rolled);
        for (int i = 0; i < rolled.Length; i++)
        {
            rolled[i] = (float)((float)rolled[i] - mean);
        }

        return rolled;
    }

    internal static double[] ShiftChromaAndRemoveDcFloat32InPlace(double[] chroma, int move)
    {
        ArgumentNullException.ThrowIfNull(chroma);
        if (chroma.Length == 0)
        {
            return chroma;
        }

        FrequencyDomainFilter.RollInPlace(chroma, move);
        RfBlockDecodePipeline.QuantizeToFloat32InPlace(chroma);

        float mean = MeanFloat32FastMath(chroma);
        for (int i = 0; i < chroma.Length; i++)
        {
            chroma[i] = (float)((float)chroma[i] - mean);
        }

        return chroma;
    }

    internal static float[] ShiftChromaAndRemoveDcFloat32InPlace(float[] chroma, int move)
    {
        ArgumentNullException.ThrowIfNull(chroma);
        if (chroma.Length == 0)
        {
            return chroma;
        }

        FrequencyDomainFilter.RollInPlace(chroma, move);
        float mean = MeanFloat32FastMath(chroma);
        for (int i = 0; i < chroma.Length; i++)
        {
            chroma[i] = (float)(chroma[i] - mean);
        }

        return chroma;
    }

    internal static unsafe double[] ShiftChromaAndRemoveDcFloat32CurrentInPlace(
        double[] chroma,
        int move)
    {
        ArgumentNullException.ThrowIfNull(chroma);
        if (chroma.Length == 0)
        {
            return chroma;
        }

        int normalizedMove = VhsChromaGeometry.PositiveModulo(move, chroma.Length);
        Span<float> wrapped = normalizedMove <= 256
            ? stackalloc float[normalizedMove]
            : new float[normalizedMove];
        int firstWrappedIndex = chroma.Length - normalizedMove;
        for (int i = 0; i < normalizedMove; i++)
        {
            wrapped[i] = (float)chroma[firstWrappedIndex + i];
        }

        double meanAccumulator = 0.0;
        int sourceIndex = firstWrappedIndex - 1;
        if (Avx.IsSupported)
        {
            fixed (double* chromaPointer = chroma)
            {
                for (; sourceIndex >= 3; sourceIndex -= 4)
                {
                    int sourceStart = sourceIndex - 3;
                    Vector256<double> quantized = Avx.ConvertToVector256Double(
                        Avx.ConvertToVector128Single(
                            Avx.LoadVector256(chromaPointer + sourceStart)));
                    meanAccumulator += quantized.GetElement(3);
                    meanAccumulator += quantized.GetElement(2);
                    meanAccumulator += quantized.GetElement(1);
                    meanAccumulator += quantized.GetElement(0);
                    Avx.Store(chromaPointer + sourceStart + normalizedMove, quantized);
                }
            }
        }

        for (; sourceIndex >= 0; sourceIndex--)
        {
            double quantized = (float)chroma[sourceIndex];
            meanAccumulator += quantized;
            chroma[sourceIndex + normalizedMove] = quantized;
        }

        for (int i = 0; i < normalizedMove; i++)
        {
            meanAccumulator += wrapped[i];
            chroma[i] = wrapped[i];
        }

        meanAccumulator /= chroma.Length;
        int outputIndex = 0;
        if (Avx.IsSupported && double.IsFinite(meanAccumulator))
        {
            fixed (double* chromaPointer = chroma)
            {
                Vector256<double> mean = Vector256.Create(meanAccumulator);
                int vectorizedEnd = chroma.Length - (chroma.Length % 4);
                for (; outputIndex < vectorizedEnd; outputIndex += 4)
                {
                    Vector256<double> centered = Avx.Subtract(
                        Avx.LoadVector256(chromaPointer + outputIndex),
                        mean);
                    Avx.Store(
                        chromaPointer + outputIndex,
                        Avx.ConvertToVector256Double(
                            Avx.ConvertToVector128Single(centered)));
                }
            }
        }

        for (; outputIndex < chroma.Length; outputIndex++)
        {
            chroma[outputIndex] = (float)(chroma[outputIndex] - meanAccumulator);
        }

        return chroma;
    }

    internal static float[] ShiftChromaAndRemoveDcFloat32CurrentInPlace(
        float[] chroma,
        int move)
    {
        ArgumentNullException.ThrowIfNull(chroma);
        if (chroma.Length == 0)
        {
            return chroma;
        }

        int normalizedMove = VhsChromaGeometry.PositiveModulo(move, chroma.Length);
        Span<float> wrapped = normalizedMove <= 256
            ? stackalloc float[normalizedMove]
            : new float[normalizedMove];
        int firstWrappedIndex = chroma.Length - normalizedMove;
        chroma.AsSpan(firstWrappedIndex, normalizedMove).CopyTo(wrapped);

        chroma.AsSpan(0, firstWrappedIndex).CopyTo(chroma.AsSpan(normalizedMove));
        double meanAccumulator = 0.0;
        for (int i = chroma.Length - 1; i >= normalizedMove; i--)
        {
            meanAccumulator += chroma[i];
        }

        for (int i = 0; i < normalizedMove; i++)
        {
            meanAccumulator += wrapped[i];
            chroma[i] = wrapped[i];
        }

        meanAccumulator /= chroma.Length;
        int outputIndex = 0;
        if (Avx.IsSupported && double.IsFinite(meanAccumulator))
        {
            ref float chromaReference = ref MemoryMarshal.GetArrayDataReference(chroma);
            Vector256<double> mean = Vector256.Create(meanAccumulator);
            int vectorizedEnd = chroma.Length & ~7;
            for (; outputIndex < vectorizedEnd; outputIndex += 8)
            {
                Vector256<float> values = Vector256.LoadUnsafe(
                    ref chromaReference,
                    (nuint)outputIndex);
                Vector128<float> centeredLower = Avx.ConvertToVector128Single(
                    Avx.Subtract(
                        Avx.ConvertToVector256Double(values.GetLower()),
                        mean));
                Vector128<float> centeredUpper = Avx.ConvertToVector128Single(
                    Avx.Subtract(
                        Avx.ConvertToVector256Double(values.GetUpper()),
                        mean));
                centeredLower.StoreUnsafe(ref chromaReference, (nuint)outputIndex);
                centeredUpper.StoreUnsafe(ref chromaReference, (nuint)(outputIndex + 4));
            }
        }

        for (; outputIndex < chroma.Length; outputIndex++)
        {
            chroma[outputIndex] = (float)(chroma[outputIndex] - meanAccumulator);
        }

        return chroma;
    }

    internal static double[] ApplyBurstDeemphasis(
        ReadOnlySpan<double> chroma,
        int lineOffset,
        int linesOut,
        int lineLength,
        int burstStart,
        int burstEnd,
        int samplesAfterBurst = 5)
    {
        VhsChromaGeometry.ValidateLineShape(chroma.Length, linesOut, lineLength);
        ArgumentOutOfRangeException.ThrowIfNegative(lineOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(samplesAfterBurst);
        VhsChromaGeometry.ValidateBurstRange(burstStart, burstEnd, lineLength);

        double[] output = chroma.ToArray();
        ApplyBurstDeemphasisCore(
            output,
            lineOffset,
            linesOut,
            lineLength,
            burstEnd,
            samplesAfterBurst);
        return output;
    }

    internal static void ApplyBurstDeemphasisInPlace(
        Span<double> chroma,
        int lineOffset,
        int linesOut,
        int lineLength,
        int burstStart,
        int burstEnd,
        int samplesAfterBurst = 5)
    {
        VhsChromaGeometry.ValidateLineShape(chroma.Length, linesOut, lineLength);
        ArgumentOutOfRangeException.ThrowIfNegative(lineOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(samplesAfterBurst);
        VhsChromaGeometry.ValidateBurstRange(burstStart, burstEnd, lineLength);
        ApplyBurstDeemphasisCore(
            chroma,
            lineOffset,
            linesOut,
            lineLength,
            burstEnd,
            samplesAfterBurst);
    }

    private static void ApplyBurstDeemphasisCore(
        Span<double> output,
        int lineOffset,
        int linesOut,
        int lineLength,
        int burstEnd,
        int samplesAfterBurst)
    {
        int firstDoubledSample = checked(burstEnd + samplesAfterBurst);
        if (firstDoubledSample >= lineLength)
        {
            return;
        }

        for (int line = lineOffset; line < linesOut + lineOffset; line++)
        {
            int lineStart = (line - lineOffset) * lineLength;
            int lineEnd = lineStart + lineLength;
            for (int i = lineStart + firstDoubledSample; i < lineEnd; i++)
            {
                output[i] *= 2.0;
            }
        }
    }

    private static float MeanFloat32FastMath(ReadOnlySpan<double> values)
    {
        const int vectorWidth = 8;
        const int interleave = 4;
        const int stride = vectorWidth * interleave;
        Span<float> accumulators = stackalloc float[stride];
        for (int block = 0; block < values.Length; block += stride)
        {
            for (int group = 0; group < interleave; group++)
            {
                for (int lane = 0; lane < vectorWidth; lane++)
                {
                    int index = block + (group * vectorWidth) + lane;
                    if (index < values.Length)
                    {
                        int accumulator = (group * vectorWidth) + lane;
                        accumulators[accumulator] += (float)values[index];
                    }
                }
            }
        }

        Span<float> lanes = stackalloc float[vectorWidth];
        for (int lane = 0; lane < vectorWidth; lane++)
        {
            float left = accumulators[lane] + accumulators[vectorWidth + lane];
            float right = accumulators[(2 * vectorWidth) + lane]
                + accumulators[(3 * vectorWidth) + lane];
            lanes[lane] = left + right;
        }

        for (int count = vectorWidth; count > 1; count /= 2)
        {
            for (int lane = 0; lane < count / 2; lane++)
            {
                lanes[lane] += lanes[lane + (count / 2)];
            }
        }

        return lanes[0] / values.Length;
    }

    private static float MeanFloat32FastMath(ReadOnlySpan<float> values)
    {
        const int vectorWidth = 8;
        const int interleave = 4;
        const int stride = vectorWidth * interleave;
        Span<float> accumulators = stackalloc float[stride];
        for (int block = 0; block < values.Length; block += stride)
        {
            for (int group = 0; group < interleave; group++)
            {
                for (int lane = 0; lane < vectorWidth; lane++)
                {
                    int index = block + (group * vectorWidth) + lane;
                    if (index < values.Length)
                    {
                        int accumulator = (group * vectorWidth) + lane;
                        accumulators[accumulator] += values[index];
                    }
                }
            }
        }

        Span<float> lanes = stackalloc float[vectorWidth];
        for (int lane = 0; lane < vectorWidth; lane++)
        {
            float left = accumulators[lane] + accumulators[vectorWidth + lane];
            float right = accumulators[(2 * vectorWidth) + lane]
                + accumulators[(3 * vectorWidth) + lane];
            lanes[lane] = left + right;
        }

        for (int count = vectorWidth; count > 1; count /= 2)
        {
            for (int lane = 0; lane < count / 2; lane++)
            {
                lanes[lane] += lanes[lane + (count / 2)];
            }
        }

        return lanes[0] / values.Length;
    }
}
