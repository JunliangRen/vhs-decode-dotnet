using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal static class VhsChromaGain
{
    private const int CurrentAccParallelSampleThreshold = 64 * 1024;
    private const int MaximumCurrentAccParallelWorkers = 8;
    private const int MaximumCurrentAccParallelScratchLength = 4 * 1024;
    private static readonly Vector256<double> DoubleAbsoluteValueMask = Vector256.Create(
        BitConverter.UInt64BitsToDouble(0x7FFF_FFFF_FFFF_FFFFUL));
    private static readonly Vector256<double> DoubleMaximumFinite = Vector256.Create(double.MaxValue);

    internal static AutomaticChromaGainResult ApplyAutomaticChromaGain(
        ReadOnlySpan<double> chroma,
        double burstAbsRef,
        int burstStart,
        int burstEnd,
        int lineLength,
        int lines,
        int burstDetectedLine,
        bool useFloat32Rms = true)
    {
        if (lines <= VhsChromaGeometry.StartingLine)
        {
            throw new ArgumentOutOfRangeException(nameof(lines), "Chroma ACC requires more than 16 lines.");
        }

        VhsChromaGeometry.ValidateLineShape(chroma.Length, lines, lineLength);
        VhsChromaGeometry.ValidateBurstRange(burstStart, burstEnd, lineLength);

        double[] output = new double[chroma.Length];
        double meanBurstAccumulator = 0.0;
        for (int line = VhsChromaGeometry.StartingLine; line < lines; line++)
        {
            int lineStart = line * lineLength;
            if (line < burstDetectedLine)
            {
                continue;
            }

            ReadOnlySpan<double> burst = chroma.Slice(
                lineStart + burstStart,
                burstEnd - burstStart);
            double rms = useFloat32Rms ? RmsFloat32(burst) : Rms(burst);
            double scale = rms != 0.0 ? burstAbsRef / rms : 1.0;
            for (int i = 0; i < lineLength; i++)
            {
                output[lineStart + i] = chroma[lineStart + i] * scale;
            }

            meanBurstAccumulator += rms;
        }

        return new AutomaticChromaGainResult(output, meanBurstAccumulator / (lines - VhsChromaGeometry.StartingLine));
    }

    internal static CurrentAutomaticChromaGainResult ApplyCurrentAutomaticChromaGainInPlace(
        Span<double> chroma,
        double burstAbsRef,
        IReadOnlyList<ChromaPhaseLine> phaseSequence,
        int burstDetectedLine,
        int syncTipLength,
        int smoothingWindow = 8,
        double madScale = 2.0)
        => ApplyCurrentAutomaticChromaGainInPlaceCore(
            chroma,
            burstAbsRef,
            phaseSequence,
            burstDetectedLine,
            syncTipLength,
            workerThreads: 1,
            smoothingWindow,
            madScale);

    internal static CurrentAutomaticChromaGainResult ApplyCurrentAutomaticChromaGainInPlace(
        Span<double> chroma,
        double burstAbsRef,
        ChromaPhaseLine[] phaseSequence,
        int burstDetectedLine,
        int syncTipLength,
        int workerThreads,
        int smoothingWindow = 8,
        double madScale = 2.0,
        int lineOffset = 0,
        int lineLength = 0)
        => ApplyCurrentAutomaticChromaGainInPlaceCore(
            chroma,
            burstAbsRef,
            phaseSequence,
            burstDetectedLine,
            syncTipLength,
            workerThreads,
            smoothingWindow,
            madScale,
            lineOffset,
            lineLength);

    private static CurrentAutomaticChromaGainResult ApplyCurrentAutomaticChromaGainInPlaceCore(
        Span<double> chroma,
        double burstAbsRef,
        IReadOnlyList<ChromaPhaseLine> phaseSequence,
        int burstDetectedLine,
        int syncTipLength,
        int workerThreads,
        int smoothingWindow,
        double madScale,
        int lineOffset = 0,
        int lineLength = 0)
    {
        ArgumentNullException.ThrowIfNull(phaseSequence);
        ArgumentOutOfRangeException.ThrowIfNegative(smoothingWindow);
        ArgumentOutOfRangeException.ThrowIfNegative(lineOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(lineLength);
        int burstCount = phaseSequence.Count;
        if (burstCount == 0)
        {
            return new CurrentAutomaticChromaGainResult(0.0, 0.0);
        }

        int scratchLength = Math.Max(burstCount, Math.Max(0, syncTipLength));
        double[]? rawGains = null;
        double[]? validGains = null;
        double[]? validAmplitudes = null;
        double[]? smoothedGains = null;
        double[]? medianScratch = null;
        double[]? deviationScratch = null;
        try
        {
            rawGains = ArrayPool<double>.Shared.Rent(burstCount);
            validGains = ArrayPool<double>.Shared.Rent(burstCount);
            validAmplitudes = ArrayPool<double>.Shared.Rent(burstCount);
            smoothedGains = ArrayPool<double>.Shared.Rent(burstCount);
            medianScratch = ArrayPool<double>.Shared.Rent(
                Math.Max(1, scratchLength));
            deviationScratch = ArrayPool<double>.Shared.Rent(
                Math.Max(1, scratchLength));
            int validCount = 0;
            for (int index = 0; index < burstCount; index++)
            {
                ChromaPhaseLine burst = phaseSequence[index];
                double amplitude = burst.BurstAmplitude != 0.0
                    ? burst.BurstAmplitude
                    : 1e-8;
                double gain = burstAbsRef / amplitude;
                rawGains[index] = gain;
                if (burst.LineNumber >= burstDetectedLine)
                {
                    validGains[validCount] = gain;
                    validAmplitudes[validCount] = amplitude;
                    validCount++;
                }
            }

            double maximumGain;
            if (validCount > 0)
            {
                double medianGain = NumpyReduction.MedianFloat64(
                    validGains.AsSpan(0, validCount),
                    medianScratch);
                for (int index = 0; index < validCount; index++)
                {
                    deviationScratch[index] = Math.Abs(
                        validGains[index] - medianGain);
                }

                double medianAbsoluteDeviation = NumpyReduction.MedianFloat64(
                    deviationScratch.AsSpan(0, validCount),
                    medianScratch);
                maximumGain = medianGain + (madScale * medianAbsoluteDeviation);
            }
            else
            {
                maximumGain = 1.0;
            }

            for (int index = 0; index < burstCount; index++)
            {
                rawGains[index] = Math.Min(rawGains[index], maximumGain);
            }

            int halfWindow = smoothingWindow / 2;
            for (int index = 0; index < burstCount; index++)
            {
                int start = Math.Max(0, index - halfWindow);
                int end = Math.Min(burstCount, index + halfWindow + 1);
                smoothedGains[index] = NumbaReduction.SumFloat64FastMath(
                    rawGains.AsSpan(start, end - start)) / (end - start);
            }

            (double noiseSum, int noiseSamples) = phaseSequence is ChromaPhaseLine[] phaseLines
                && CanParallelizeCurrentAutomaticChromaGainSegments(
                    chroma.Length,
                    phaseLines,
                    burstDetectedLine,
                    syncTipLength,
                    workerThreads,
                    lineOffset,
                    lineLength)
                    ? ApplyCurrentAutomaticChromaGainSegmentsParallel(
                        chroma,
                        smoothedGains,
                        phaseLines,
                        burstDetectedLine,
                        syncTipLength,
                        workerThreads,
                        lineOffset,
                        lineLength)
                    : ApplyCurrentAutomaticChromaGainSegmentsSerial(
                        chroma,
                        smoothedGains,
                        phaseSequence,
                        burstDetectedLine,
                        syncTipLength,
                        medianScratch,
                        deviationScratch,
                        lineOffset,
                        lineLength);

            double noiseFloor = noiseSamples > 0
                ? noiseSum / noiseSamples
                : 0.0;
            double meanAmplitude = validCount > 0
                ? NumbaReduction.MeanFloat64FastMath(
                    validAmplitudes.AsSpan(0, validCount))
                : 0.0;
            return new CurrentAutomaticChromaGainResult(
                meanAmplitude,
                noiseFloor);
        }
        finally
        {
            if (rawGains is not null)
            {
                ArrayPool<double>.Shared.Return(rawGains);
            }

            if (validGains is not null)
            {
                ArrayPool<double>.Shared.Return(validGains);
            }

            if (validAmplitudes is not null)
            {
                ArrayPool<double>.Shared.Return(validAmplitudes);
            }

            if (smoothedGains is not null)
            {
                ArrayPool<double>.Shared.Return(smoothedGains);
            }

            if (medianScratch is not null)
            {
                ArrayPool<double>.Shared.Return(medianScratch);
            }

            if (deviationScratch is not null)
            {
                ArrayPool<double>.Shared.Return(deviationScratch);
            }
        }
    }

    private static (double NoiseSum, int NoiseSamples)
        ApplyCurrentAutomaticChromaGainSegmentsSerial(
            Span<double> chroma,
            double[] smoothedGains,
            IReadOnlyList<ChromaPhaseLine> phaseSequence,
            int burstDetectedLine,
            int syncTipLength,
            double[] medianScratch,
            double[] deviationScratch,
            int lineOffset,
            int lineLength)
    {
        double noiseSum = 0.0;
        int noiseSamples = 0;
        for (int index = 0; index < phaseSequence.Count; index++)
        {
            ChromaPhaseLine burst = phaseSequence[index];
            if (lineLength != 0 && burst.LineNumber < lineOffset)
            {
                continue;
            }

            int currentStart = CurrentChromaGainStart(burst, lineOffset, lineLength);
            int nextStart = index < phaseSequence.Count - 1
                ? CurrentChromaGainStart(phaseSequence[index + 1], lineOffset, lineLength)
                : chroma.Length;
            (int segmentStart, int segmentEnd) = VhsChromaGeometry.GetNumpySliceRange(
                chroma.Length,
                currentStart,
                nextStart);
            if (burst.LineNumber < burstDetectedLine)
            {
                chroma[segmentStart..segmentEnd].Clear();
                continue;
            }

            double gainStart = smoothedGains[index];
            double gainEnd = index < phaseSequence.Count - 1
                ? smoothedGains[index + 1]
                : gainStart;
            int length = nextStart - currentStart;
            if (length <= 0)
            {
                continue;
            }

            double gainIncrement = (gainEnd - gainStart) / length;
            ApplyCurrentAutomaticChromaGainSegmentInPlace(
                chroma[segmentStart..segmentEnd],
                gainStart,
                gainIncrement);

            (int syncStart, int syncEnd) = VhsChromaGeometry.GetNumpySliceRange(
                chroma.Length,
                nextStart + 4 - syncTipLength,
                nextStart - 4);
            int syncLength = syncEnd - syncStart;
            for (int sample = 0; sample < syncLength; sample++)
            {
                medianScratch[sample] = (float)chroma[syncStart + sample];
            }

            double median = NumbaReduction.MedianFloat32(
                medianScratch.AsSpan(0, syncLength));
            for (int sample = 0; sample < syncLength; sample++)
            {
                deviationScratch[sample] = Math.Abs(
                    medianScratch[sample] - median);
            }

            double medianAbsoluteDeviation = NumpyReduction.MedianFloat64(
                deviationScratch.AsSpan(0, syncLength),
                medianScratch);
            noiseSum = Math.FusedMultiplyAdd(
                medianAbsoluteDeviation,
                1.4826,
                noiseSum);
            noiseSamples++;
        }

        return (noiseSum, noiseSamples);
    }

    private static unsafe (double NoiseSum, int NoiseSamples)
        ApplyCurrentAutomaticChromaGainSegmentsParallel(
            Span<double> chroma,
            double[] smoothedGains,
            ChromaPhaseLine[] phaseSequence,
            int burstDetectedLine,
            int syncTipLength,
            int workerThreads,
            int lineOffset,
            int lineLength)
    {
        int workerCount = Math.Min(
            Math.Min(workerThreads, phaseSequence.Length),
            MaximumCurrentAccParallelWorkers);
        int scratchLength = Math.Max(1, syncTipLength);
        double[]? noiseMads = null;
        double[][]? medianScratches = null;
        double[][]? deviationScratches = null;
        float[][]? medianFloatScratches = null;
        try
        {
            noiseMads = ArrayPool<double>.Shared.Rent(phaseSequence.Length);
            medianScratches = new double[workerCount][];
            deviationScratches = new double[workerCount][];
            medianFloatScratches = new float[workerCount][];
            for (int workerIndex = 0; workerIndex < workerCount; workerIndex++)
            {
                medianScratches[workerIndex] = ArrayPool<double>.Shared.Rent(scratchLength);
                deviationScratches[workerIndex] = ArrayPool<double>.Shared.Rent(scratchLength);
                medianFloatScratches[workerIndex] = ArrayPool<float>.Shared.Rent(scratchLength);
            }

            var workerFailures = new ExceptionDispatchInfo?[workerCount];
            fixed (double* chromaPointer = chroma)
            {
                nint chromaAddress = (nint)chromaPointer;
                int chromaLength = chroma.Length;
                Parallel.For(
                    0,
                    workerCount,
                    new ParallelOptions { MaxDegreeOfParallelism = workerCount },
                    workerIndex =>
                    {
                        try
                        {
                            var workerChroma = (double*)chromaAddress;
                            int firstIndex = (phaseSequence.Length * workerIndex) / workerCount;
                            int lastIndex = (phaseSequence.Length * (workerIndex + 1)) / workerCount;
                            double[] workerMedianScratch = medianScratches[workerIndex];
                            double[] workerDeviationScratch = deviationScratches[workerIndex];
                            float[] workerMedianFloatScratch = medianFloatScratches[workerIndex];
                            for (int index = firstIndex; index < lastIndex; index++)
                            {
                                ChromaPhaseLine burst = phaseSequence[index];
                                if (lineLength != 0 && burst.LineNumber < lineOffset)
                                {
                                    continue;
                                }

                                int currentStart = CurrentChromaGainStart(burst, lineOffset, lineLength);
                                int nextStart = index < phaseSequence.Length - 1
                                    ? CurrentChromaGainStart(phaseSequence[index + 1], lineOffset, lineLength)
                                    : chromaLength;
                                (int segmentStart, int segmentEnd) = VhsChromaGeometry.GetNumpySliceRange(
                                    chromaLength,
                                    currentStart,
                                    nextStart);
                                if (burst.LineNumber < burstDetectedLine)
                                {
                                    new Span<double>(
                                        workerChroma + segmentStart,
                                        segmentEnd - segmentStart).Clear();
                                    continue;
                                }

                                double gainStart = smoothedGains[index];
                                double gainEnd = index < phaseSequence.Length - 1
                                    ? smoothedGains[index + 1]
                                    : gainStart;
                                int length = nextStart - currentStart;
                                if (length <= 0)
                                {
                                    continue;
                                }

                                double gainIncrement = (gainEnd - gainStart) / length;
                                ApplyCurrentAutomaticChromaGainSegmentInPlace(
                                    new Span<double>(
                                        workerChroma + segmentStart,
                                        segmentEnd - segmentStart),
                                    gainStart,
                                    gainIncrement);

                                (int syncStart, int syncEnd) = VhsChromaGeometry.GetNumpySliceRange(
                                    chromaLength,
                                    nextStart + 4 - syncTipLength,
                                    nextStart - 4);
                                int syncLength = syncEnd - syncStart;
                                for (int sample = 0; sample < syncLength; sample++)
                                {
                                    workerMedianScratch[sample] = (float)workerChroma[syncStart + sample];
                                }

                                double median = NumbaReduction.MedianFloat32(
                                    workerMedianScratch.AsSpan(0, syncLength),
                                    workerMedianFloatScratch);
                                for (int sample = 0; sample < syncLength; sample++)
                                {
                                    workerDeviationScratch[sample] = Math.Abs(
                                        workerMedianScratch[sample] - median);
                                }

                                noiseMads[index] = NumpyReduction.MedianFloat64(
                                    workerDeviationScratch.AsSpan(0, syncLength),
                                    workerMedianScratch);
                            }
                        }
                        catch (Exception exception)
                        {
                            workerFailures[workerIndex] = ExceptionDispatchInfo.Capture(exception);
                        }
                    });
            }

            for (int workerIndex = 0; workerIndex < workerFailures.Length; workerIndex++)
            {
                workerFailures[workerIndex]?.Throw();
            }

            double noiseSum = 0.0;
            int noiseSamples = 0;
            for (int index = 0; index < phaseSequence.Length; index++)
            {
                ChromaPhaseLine burst = phaseSequence[index];
                int nextStart = index < phaseSequence.Length - 1
                    ? CurrentChromaGainStart(phaseSequence[index + 1], lineOffset, lineLength)
                    : chroma.Length;
                if (burst.LineNumber < burstDetectedLine
                    || (lineLength != 0 && burst.LineNumber < lineOffset)
                    || nextStart - CurrentChromaGainStart(burst, lineOffset, lineLength) <= 0)
                {
                    continue;
                }

                noiseSum = Math.FusedMultiplyAdd(
                    noiseMads[index],
                    1.4826,
                    noiseSum);
                noiseSamples++;
            }

            return (noiseSum, noiseSamples);
        }
        finally
        {
            if (noiseMads is not null)
            {
                ArrayPool<double>.Shared.Return(noiseMads);
            }

            for (int workerIndex = 0; workerIndex < workerCount; workerIndex++)
            {
                if (medianScratches?[workerIndex] is { } medianScratch)
                {
                    ArrayPool<double>.Shared.Return(medianScratch);
                }

                if (deviationScratches?[workerIndex] is { } deviationScratch)
                {
                    ArrayPool<double>.Shared.Return(deviationScratch);
                }

                if (medianFloatScratches?[workerIndex] is { } medianFloatScratch)
                {
                    ArrayPool<float>.Shared.Return(medianFloatScratch);
                }
            }
        }
    }

    private static bool CanParallelizeCurrentAutomaticChromaGainSegments(
        int chromaLength,
        ChromaPhaseLine[] phaseSequence,
        int burstDetectedLine,
        int syncTipLength,
        int workerThreads,
        int lineOffset,
        int lineLength)
    {
        if (workerThreads <= 1
            || chromaLength < CurrentAccParallelSampleThreshold
            || syncTipLength <= 0
            || syncTipLength > MaximumCurrentAccParallelScratchLength)
        {
            return false;
        }

        for (int index = 1; index < phaseSequence.Length; index++)
        {
            if (phaseSequence[index] is null
                || phaseSequence[index - 1] is null
                || CurrentChromaGainStart(phaseSequence[index], lineOffset, lineLength)
                    < CurrentChromaGainStart(phaseSequence[index - 1], lineOffset, lineLength))
            {
                return false;
            }
        }

        if (phaseSequence.Length > 0 && phaseSequence[0] is null)
        {
            return false;
        }

        for (int index = 0; index < phaseSequence.Length; index++)
        {
            ChromaPhaseLine burst = phaseSequence[index];
            if (burst.LineNumber < burstDetectedLine || (lineLength != 0 && burst.LineNumber < lineOffset))
            {
                continue;
            }

            int currentStart = CurrentChromaGainStart(burst, lineOffset, lineLength);
            int nextStart = index < phaseSequence.Length - 1
                ? CurrentChromaGainStart(phaseSequence[index + 1], lineOffset, lineLength)
                : chromaLength;
            if (nextStart - currentStart <= 0)
            {
                continue;
            }

            (int segmentStart, int segmentEnd) = VhsChromaGeometry.GetNumpySliceRange(
                chromaLength,
                currentStart,
                nextStart);
            (int syncStart, int syncEnd) = VhsChromaGeometry.GetNumpySliceRange(
                chromaLength,
                nextStart + 4 - syncTipLength,
                nextStart - 4);
            if (syncStart < segmentStart || syncEnd > segmentEnd)
            {
                return false;
            }
        }

        return true;
    }

    private static int CurrentChromaGainStart(ChromaPhaseLine line, int lineOffset, int lineLength)
        => lineLength == 0 ? line.BurstStart : checked((line.LineNumber - lineOffset) * lineLength);

    internal static void ApplyCurrentAutomaticChromaGainSegmentInPlace(
        Span<double> chroma,
        double gainStart,
        double gainIncrement)
    {
        int sample = 0;
        double gain = gainStart;
        if (Avx.IsSupported)
        {
            ref double chromaReference = ref MemoryMarshal.GetReference(chroma);
            int vectorizedEnd = chroma.Length & ~3;
            for (; sample < vectorizedEnd; sample += 4)
            {
                double gain0 = gain;
                gain += gainIncrement;
                double gain1 = gain;
                gain += gainIncrement;
                double gain2 = gain;
                gain += gainIncrement;
                double gain3 = gain;
                gain += gainIncrement;

                Vector256<double> values = Vector256.LoadUnsafe(
                    ref chromaReference,
                    (nuint)sample);
                Vector256<double> gains = Vector256.Create(
                    gain0,
                    gain1,
                    gain2,
                    gain3);
                Vector256<double> finiteValues = Avx.Compare(
                    Avx.And(values, DoubleAbsoluteValueMask),
                    DoubleMaximumFinite,
                    FloatComparisonMode.OrderedLessThanOrEqualNonSignaling);
                Vector256<double> finiteGains = Avx.Compare(
                    Avx.And(gains, DoubleAbsoluteValueMask),
                    DoubleMaximumFinite,
                    FloatComparisonMode.OrderedLessThanOrEqualNonSignaling);
                if (Avx.MoveMask(Avx.And(finiteValues, finiteGains)) == 0b1111)
                {
                    Vector256<double> float32Values = Avx.ConvertToVector256Double(
                        Avx.ConvertToVector128Single(values));
                    Vector256<double> scaled = Avx.Multiply(float32Values, gains);
                    Avx.ConvertToVector256Double(
                            Avx.ConvertToVector128Single(scaled))
                        .StoreUnsafe(ref chromaReference, (nuint)sample);
                    continue;
                }

                chroma[sample] = (float)((float)chroma[sample] * gain0);
                chroma[sample + 1] = (float)((float)chroma[sample + 1] * gain1);
                chroma[sample + 2] = (float)((float)chroma[sample + 2] * gain2);
                chroma[sample + 3] = (float)((float)chroma[sample + 3] * gain3);
            }
        }

        for (; sample < chroma.Length; sample++)
        {
            chroma[sample] = (float)((float)chroma[sample] * gain);
            gain += gainIncrement;
        }
    }

    internal static ushort[] ApplyAutomaticChromaGainToU16(
        ReadOnlySpan<double> chroma,
        double burstAbsRef,
        int burstStart,
        int burstEnd,
        int lineLength,
        int lines,
        int burstDetectedLine,
        bool useFloat32Rms)
        => ApplyAutomaticChromaGainToU16(
            chroma,
            burstAbsRef,
            burstStart,
            burstEnd,
            lineLength,
            lines,
            burstDetectedLine,
            useFloat32Rms,
            new ushort[chroma.Length]);

    internal static ushort[] ApplyAutomaticChromaGainToU16(
        ReadOnlySpan<double> chroma,
        double burstAbsRef,
        int burstStart,
        int burstEnd,
        int lineLength,
        int lines,
        int burstDetectedLine,
        bool useFloat32Rms,
        ushort[] output)
    {
        if (lines <= VhsChromaGeometry.StartingLine)
        {
            throw new ArgumentOutOfRangeException(nameof(lines), "Chroma ACC requires more than 16 lines.");
        }

        VhsChromaGeometry.ValidateLineShape(chroma.Length, lines, lineLength);
        VhsChromaGeometry.ValidateBurstRange(burstStart, burstEnd, lineLength);
        VhsChromaOutput.ValidateOutputLength(output, chroma.Length);

        int firstProcessedLine = Math.Min(lines, Math.Max(VhsChromaGeometry.StartingLine, burstDetectedLine));
        int configuredSampleCount = checked(lines * lineLength);
        VhsChromaOutput.InitializeAutomaticGainChromaU16(
            output,
            checked(firstProcessedLine * lineLength),
            configuredSampleCount);
        int vectorizedLength = chroma.Length & ~3;
        for (int line = firstProcessedLine; line < lines; line++)
        {
            int lineStart = line * lineLength;
            ReadOnlySpan<double> lineSamples = chroma.Slice(lineStart, lineLength);
            ReadOnlySpan<double> burst = lineSamples.Slice(burstStart, burstEnd - burstStart);
            double rms = useFloat32Rms ? RmsFloat32(burst) : Rms(burst);
            double scale = rms != 0.0 ? burstAbsRef / rms : 1.0;
            VhsChromaOutput.WriteScaledChromaToU16(lineSamples, output, lineStart, scale, vectorizedLength);
        }

        return output;
    }

    internal static AutomaticChromaGainResult ApplyAutomaticChromaGainWithComb(
        ReadOnlySpan<double> chroma,
        double burstAbsRef,
        int burstStart,
        int burstEnd,
        int lineLength,
        int lines,
        int burstDetectedLine,
        int lineDistance,
        bool retainFloat32,
        bool useFloat32Rms)
    {
        if (lines <= VhsChromaGeometry.StartingLine)
        {
            throw new ArgumentOutOfRangeException(nameof(lines), "Chroma ACC requires more than 16 lines.");
        }

        if (lineDistance is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(lineDistance));
        }

        VhsChromaGeometry.ValidateLineShape(chroma.Length, lines, lineLength);
        VhsChromaGeometry.ValidateBurstRange(burstStart, burstEnd, lineLength);

        const int MaxStackLineLength = 4_096;
        Span<double> combinedLine = lineLength <= MaxStackLineLength
            ? stackalloc double[lineLength]
            : new double[lineLength];
        double[] output = new double[chroma.Length];
        double meanBurstAccumulator = 0.0;
        for (int line = VhsChromaGeometry.StartingLine; line < lines; line++)
        {
            if (line < burstDetectedLine)
            {
                continue;
            }

            int lineStart = line * lineLength;
            double rms;
            if (line < lines - 2)
            {
                ReadOnlySpan<double> current = chroma.Slice(lineStart, lineLength);
                ReadOnlySpan<double> advanced = chroma.Slice(
                    (line + lineDistance) * lineLength,
                    lineLength);
                ReadOnlySpan<double> delayed = chroma.Slice(
                    (line - lineDistance) * lineLength,
                    lineLength);
                for (int i = 0; i < lineLength; i++)
                {
                    // Match Numba's PAL delayed-first and NTSC source-order subtraction.
                    double combined = !retainFloat32 && lineDistance == 2
                        ? ((current[i] * 2.0) - delayed[i] - advanced[i]) / 4.0
                        : ((current[i] * 2.0) - advanced[i] - delayed[i]) / 4.0;
                    combinedLine[i] = retainFloat32 ? (double)(float)combined : combined;
                }

                ReadOnlySpan<double> burst = combinedLine.Slice(
                    burstStart,
                    burstEnd - burstStart);
                rms = useFloat32Rms ? RmsFloat32(burst) : Rms(burst);
                double scale = rms != 0.0 ? burstAbsRef / rms : 1.0;
                for (int i = 0; i < lineLength; i++)
                {
                    output[lineStart + i] = combinedLine[i] * scale;
                }
            }
            else
            {
                ReadOnlySpan<double> lineSamples = chroma.Slice(lineStart, lineLength);
                ReadOnlySpan<double> burst = lineSamples.Slice(
                    burstStart,
                    burstEnd - burstStart);
                rms = useFloat32Rms ? RmsFloat32(burst) : Rms(burst);
                double scale = rms != 0.0 ? burstAbsRef / rms : 1.0;
                for (int i = 0; i < lineLength; i++)
                {
                    output[lineStart + i] = lineSamples[i] * scale;
                }
            }

            meanBurstAccumulator += rms;
        }

        return new AutomaticChromaGainResult(output, meanBurstAccumulator / (lines - VhsChromaGeometry.StartingLine));
    }

    internal static ushort[] ApplyAutomaticChromaGainWithCombToU16(
        ReadOnlySpan<double> chroma,
        double burstAbsRef,
        int burstStart,
        int burstEnd,
        int lineLength,
        int lines,
        int burstDetectedLine,
        int lineDistance,
        bool retainFloat32,
        bool useFloat32Rms)
        => ApplyAutomaticChromaGainWithCombToU16(
            chroma,
            burstAbsRef,
            burstStart,
            burstEnd,
            lineLength,
            lines,
            burstDetectedLine,
            lineDistance,
            retainFloat32,
            useFloat32Rms,
            new ushort[chroma.Length]);

    internal static ushort[] ApplyAutomaticChromaGainWithCombToU16(
        ReadOnlySpan<double> chroma,
        double burstAbsRef,
        int burstStart,
        int burstEnd,
        int lineLength,
        int lines,
        int burstDetectedLine,
        int lineDistance,
        bool retainFloat32,
        bool useFloat32Rms,
        ushort[] output)
    {
        if (lines <= VhsChromaGeometry.StartingLine)
        {
            throw new ArgumentOutOfRangeException(nameof(lines), "Chroma ACC requires more than 16 lines.");
        }

        if (lineDistance is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(lineDistance));
        }

        VhsChromaGeometry.ValidateLineShape(chroma.Length, lines, lineLength);
        VhsChromaGeometry.ValidateBurstRange(burstStart, burstEnd, lineLength);
        VhsChromaOutput.ValidateOutputLength(output, chroma.Length);

        const int MaxStackLineLength = 4_096;
        Span<double> combinedLine = lineLength <= MaxStackLineLength
            ? stackalloc double[lineLength]
            : new double[lineLength];
        int firstProcessedLine = Math.Min(lines, Math.Max(VhsChromaGeometry.StartingLine, burstDetectedLine));
        int configuredSampleCount = checked(lines * lineLength);
        VhsChromaOutput.InitializeAutomaticGainChromaU16(
            output,
            checked(firstProcessedLine * lineLength),
            configuredSampleCount);
        int vectorizedLength = chroma.Length & ~3;
        for (int line = firstProcessedLine; line < lines; line++)
        {
            int lineStart = line * lineLength;
            double rms;
            if (line < lines - 2)
            {
                ReadOnlySpan<double> current = chroma.Slice(lineStart, lineLength);
                ReadOnlySpan<double> advanced = chroma.Slice(
                    (line + lineDistance) * lineLength,
                    lineLength);
                ReadOnlySpan<double> delayed = chroma.Slice(
                    (line - lineDistance) * lineLength,
                    lineLength);
                for (int i = 0; i < lineLength; i++)
                {
                    // Match Numba's PAL delayed-first and NTSC source-order subtraction.
                    double combined = !retainFloat32 && lineDistance == 2
                        ? ((current[i] * 2.0) - delayed[i] - advanced[i]) / 4.0
                        : ((current[i] * 2.0) - advanced[i] - delayed[i]) / 4.0;
                    combinedLine[i] = retainFloat32 ? (double)(float)combined : combined;
                }

                ReadOnlySpan<double> burst = combinedLine.Slice(
                    burstStart,
                    burstEnd - burstStart);
                rms = useFloat32Rms ? RmsFloat32(burst) : Rms(burst);
                double scale = rms != 0.0 ? burstAbsRef / rms : 1.0;
                VhsChromaOutput.WriteScaledChromaToU16(combinedLine, output, lineStart, scale, vectorizedLength);
            }
            else
            {
                ReadOnlySpan<double> lineSamples = chroma.Slice(lineStart, lineLength);
                ReadOnlySpan<double> burst = lineSamples.Slice(
                    burstStart,
                    burstEnd - burstStart);
                rms = useFloat32Rms ? RmsFloat32(burst) : Rms(burst);
                double scale = rms != 0.0 ? burstAbsRef / rms : 1.0;
                VhsChromaOutput.WriteScaledChromaToU16(lineSamples, output, lineStart, scale, vectorizedLength);
            }
        }

        return output;
    }

    private static double Rms(ReadOnlySpan<double> values)
    {
        if (values.Length == 0)
        {
            return 0.0;
        }

        double mean = 0.0;
        for (int i = 0; i < values.Length; i++)
        {
            mean += values[i];
        }

        mean /= values.Length;
        double sumSquares = 0.0;
        for (int i = 0; i < values.Length; i++)
        {
            double centered = values[i] - mean;
            sumSquares += centered * centered;
        }

        return Math.Sqrt(sumSquares / values.Length);
    }

    private static float RmsFloat32(ReadOnlySpan<double> values)
    {
        if (values.IsEmpty)
        {
            return 0.0f;
        }

        float mean = 0.0f;
        for (int i = 0; i < values.Length; i++)
        {
            mean += (float)values[i];
        }

        mean /= values.Length;
        float sumSquares = 0.0f;
        for (int i = 0; i < values.Length; i++)
        {
            float centered = (float)values[i] - mean;
            float square = centered * centered;
            sumSquares += square;
        }

        return MathF.Sqrt(sumSquares / values.Length);
    }
}
