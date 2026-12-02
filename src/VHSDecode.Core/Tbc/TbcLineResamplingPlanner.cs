using System.Buffers;
using VHSDecode.Core.Dsp;
using static VHSDecode.Core.Tbc.TbcLineResamplingSchedule;

namespace VHSDecode.Core.Tbc;

internal static class TbcLineResamplingPlanner
{
    internal static TbcLineResampler.ResamplingPlan Prepare(
        TbcLineResampler owner,
        TbcLineGeometry.ILineLocationInterpolator interpolator,
        int firstLine,
        int destinationLength,
        int workerThreads)
    {
        int outputLineLength = owner.OutputLineLength;
        double smoothing = owner.WowLevelAdjustSmoothing;
        int prefixSamples = checked(firstLine * outputLineLength);
        int scaledSampleCount = checked(prefixSamples + destinationLength);
        if (interpolator is TbcLineGeometry.LinearLineLocationInterpolator linear
            && scaledSampleCount % outputLineLength == 0)
        {
            double[] sourcePositions = ArrayPool<double>.Shared.Rent(destinationLength);
            double[]? rentedLevelAdjusts = null;
            try
            {
                double[] levelAdjusts = rentedLevelAdjusts = ArrayPool<double>.Shared.Rent(scaledSampleCount);
                void BuildSourcePositions()
                {
                    linear.FillOutputPositions(
                        prefixSamples,
                        outputLineLength,
                        sourcePositions.AsSpan(0, destinationLength));
                }

                if (workerThreads > 1 && destinationLength >= ParallelSampleThreshold)
                {
                    ParallelWithDrain.Invoke(
                        new ParallelOptions { MaxDegreeOfParallelism = 2 },
                        BuildSourcePositions,
                        () => BuildLinearLevelAdjusts(linear, scaledSampleCount, levelAdjusts, outputLineLength, smoothing));
                }
                else
                {
                    BuildSourcePositions();
                    BuildLinearLevelAdjusts(linear, scaledSampleCount, levelAdjusts, outputLineLength, smoothing);
                }

                return new TbcLineResampler.ResamplingPlan(
                    owner,
                    sourcePositions,
                    levelAdjusts,
                    prefixSamples,
                    destinationLength,
                    pooled: true);
            }
            catch
            {
                ArrayPool<double>.Shared.Return(sourcePositions);
                if (rentedLevelAdjusts is not null)
                {
                    ArrayPool<double>.Shared.Return(rentedLevelAdjusts);
                }

                throw;
            }
        }

        var allocatedSourcePositions = new double[destinationLength];
        var wowFactors = new double[scaledSampleCount];
        for (int i = 0; i < scaledSampleCount; i++)
        {
            double factor = interpolator.EvaluateOutputDerivative(i, outputLineLength);
            wowFactors[i] = factor;
            if (i >= prefixSamples)
            {
                allocatedSourcePositions[i - prefixSamples] = interpolator.EvaluateOutputPosition(
                    i,
                    outputLineLength);
            }
        }

        return new TbcLineResampler.ResamplingPlan(
            owner,
            allocatedSourcePositions,
            BuildLevelAdjusts(wowFactors, outputLineLength, smoothing),
            prefixSamples,
            destinationLength,
            pooled: false);
    }

    internal static double[] BuildLevelAdjusts(double[] wowFactors, int outputLineLength, double smoothing)
    {
        if (wowFactors.Length == 0)
        {
            return [];
        }

        double[] levelAdjusts = ReplaceWowFactorOutliers(wowFactors);
        SmoothLevelAdjusts(levelAdjusts, outputLineLength, smoothing);
        return levelAdjusts;
    }

    private static void BuildLinearLevelAdjusts(
        TbcLineGeometry.ILineLocationInterpolator interpolator,
        int sampleCount,
        double[] levelAdjusts,
        int outputLineLength,
        double smoothing)
    {
        if (levelAdjusts.Length < sampleCount)
        {
            throw new ArgumentException("Level-adjust buffer is shorter than the sample count.", nameof(levelAdjusts));
        }

        int lineCount = sampleCount / outputLineLength;
        if (lineCount == 0)
        {
            return;
        }

        double[] lineFactors = ArrayPool<double>.Shared.Rent(lineCount);
        double[] medianScratch = ArrayPool<double>.Shared.Rent(lineCount);
        double[] deviationScratch = ArrayPool<double>.Shared.Rent(lineCount);
        try
        {
            for (int line = 0; line < lineCount; line++)
            {
                lineFactors[line] = interpolator.EvaluateOutputDerivative(
                    line * outputLineLength,
                    outputLineLength);
            }

            ReadOnlySpan<double> factors = lineFactors.AsSpan(0, lineCount);
            double median = NumpyReduction.MedianFloat64(factors, medianScratch);
            for (int line = 0; line < lineCount; line++)
            {
                deviationScratch[line] = Math.Abs(lineFactors[line] - median);
            }

            double mad = NumpyReduction.MedianFloat64(
                deviationScratch.AsSpan(0, lineCount),
                medianScratch);
            double threshold = mad > 0.0 ? 15.0 * mad : 0.001;
            if (!(smoothing > 0.0))
            {
                for (int line = 0; line < lineCount; line++)
                {
                    double factor = lineFactors[line];
                    double adjustedFactor = Math.Abs(factor - median) > threshold
                        ? median
                        : factor;
                    Array.Fill(
                        levelAdjusts,
                        adjustedFactor,
                        line * outputLineLength,
                        outputLineLength);
                }

                return;
            }

            double alpha = 1.0 / (smoothing * outputLineLength);
            double previous = 0.0;
            int outputIndex = 0;
            for (int line = 0; line < lineCount; line++)
            {
                double factor = lineFactors[line];
                double adjustedFactor = Math.Abs(factor - median) > threshold
                    ? median
                    : factor;
                int lineEnd = outputIndex + outputLineLength;
                if (outputIndex == 0)
                {
                    previous = adjustedFactor;
                    levelAdjusts[outputIndex++] = previous;
                }

                while (outputIndex < lineEnd)
                {
                    previous = Math.FusedMultiplyAdd(
                        adjustedFactor - previous,
                        alpha,
                        previous);
                    levelAdjusts[outputIndex++] = previous;
                }
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(lineFactors);
            ArrayPool<double>.Shared.Return(medianScratch);
            ArrayPool<double>.Shared.Return(deviationScratch);
        }
    }

    private static void BuildLinearPrefixLevelAdjusts(
        TbcLineGeometry.ILineLocationInterpolator interpolator,
        int firstLine,
        int lineCount,
        int samplesPerLine,
        double[] levelAdjusts,
        int outputLineLength,
        double smoothing)
    {
        int scaledLineCount = checked(firstLine + lineCount);
        int compactLength = checked(lineCount * samplesPerLine);
        if (levelAdjusts.Length < compactLength)
        {
            throw new ArgumentException(
                "Level-adjust buffer is shorter than the compact sample count.",
                nameof(levelAdjusts));
        }

        if (scaledLineCount == 0)
        {
            return;
        }

        double[] lineFactors = ArrayPool<double>.Shared.Rent(scaledLineCount);
        double[] medianScratch = ArrayPool<double>.Shared.Rent(scaledLineCount);
        double[] deviationScratch = ArrayPool<double>.Shared.Rent(scaledLineCount);
        try
        {
            for (int line = 0; line < scaledLineCount; line++)
            {
                lineFactors[line] = interpolator.EvaluateOutputDerivative(
                    line * outputLineLength,
                    outputLineLength);
            }

            ReadOnlySpan<double> factors = lineFactors.AsSpan(0, scaledLineCount);
            double median = NumpyReduction.MedianFloat64(factors, medianScratch);
            for (int line = 0; line < scaledLineCount; line++)
            {
                deviationScratch[line] = Math.Abs(lineFactors[line] - median);
            }

            double mad = NumpyReduction.MedianFloat64(
                deviationScratch.AsSpan(0, scaledLineCount),
                medianScratch);
            double threshold = mad > 0.0 ? 15.0 * mad : 0.001;
            for (int line = 0; line < scaledLineCount; line++)
            {
                double factor = lineFactors[line];
                lineFactors[line] = Math.Abs(factor - median) > threshold
                    ? median
                    : factor;
            }

            if (smoothing <= 0.0)
            {
                for (int line = 0; line < lineCount; line++)
                {
                    Array.Fill(
                        levelAdjusts,
                        lineFactors[firstLine + line],
                        line * samplesPerLine,
                        samplesPerLine);
                }

                return;
            }

            double alpha = 1.0 / (smoothing * outputLineLength);
            double previous = lineFactors[0];
            for (int line = 0; line < scaledLineCount; line++)
            {
                double factor = lineFactors[line];
                int compactStart = (line - firstLine) * samplesPerLine;
                for (int sample = 0; sample < outputLineLength; sample++)
                {
                    if (line != 0 || sample != 0)
                    {
                        previous = Math.FusedMultiplyAdd(
                            factor - previous,
                            alpha,
                            previous);
                    }

                    if (line >= firstLine && sample < samplesPerLine)
                    {
                        levelAdjusts[compactStart + sample] = previous;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(lineFactors);
            ArrayPool<double>.Shared.Return(medianScratch);
            ArrayPool<double>.Shared.Return(deviationScratch);
        }
    }

    private static double[] ReplaceWowFactorOutliers(double[] wowFactors)
    {
        double median = NumpyReduction.MedianFloat64(wowFactors);
        var deviations = new double[wowFactors.Length];
        for (int i = 0; i < wowFactors.Length; i++)
        {
            deviations[i] = Math.Abs(wowFactors[i] - median);
        }

        double mad = NumpyReduction.MedianFloat64(deviations);
        double threshold = mad > 0.0 ? 15.0 * mad : 0.001;
        var levelAdjusts = new double[wowFactors.Length];
        for (int i = 0; i < wowFactors.Length; i++)
        {
            levelAdjusts[i] = Math.Abs(wowFactors[i] - median) > threshold ? median : wowFactors[i];
        }

        return levelAdjusts;
    }

    private static void SmoothLevelAdjusts(Span<double> levelAdjusts, int outputLineLength, double smoothing)
    {
        if (smoothing > 0.0)
        {
            double alpha = 1.0 / (smoothing * outputLineLength);
            for (int i = 1; i < levelAdjusts.Length; i++)
            {
                double previous = levelAdjusts[i - 1];
                levelAdjusts[i] = Math.FusedMultiplyAdd(
                    levelAdjusts[i] - previous,
                    alpha,
                    previous);
            }
        }
    }

    internal static CompactPrefixPlan PrepareCompactPrefixes(
        TbcLineResampler owner,
        TbcLineGeometry.LinearLineLocationInterpolator linear,
        int firstLine,
        int lineCount,
        int samplesPerLine,
        int workerThreads)
    {
        int outputLineLength = owner.OutputLineLength;
        double smoothing = owner.WowLevelAdjustSmoothing;
        int compactLength = checked(samplesPerLine * lineCount);
        double[] sourcePositions = ArrayPool<double>.Shared.Rent(compactLength);
        double[]? rentedLevelAdjusts = null;
        try
        {
            double[] levelAdjusts = rentedLevelAdjusts = ArrayPool<double>.Shared.Rent(compactLength);
            void BuildSourcePositions()
            {
                for (int line = 0; line < lineCount; line++)
                {
                    linear.FillOutputPositions(
                        checked((firstLine + line) * outputLineLength),
                        outputLineLength,
                        sourcePositions.AsSpan(line * samplesPerLine, samplesPerLine));
                }
            }

            if (workerThreads > 1 && compactLength >= ParallelSampleThreshold)
            {
                ParallelWithDrain.Invoke(
                    new ParallelOptions { MaxDegreeOfParallelism = 2 },
                    BuildSourcePositions,
                    () => BuildLinearPrefixLevelAdjusts(
                        linear, firstLine, lineCount, samplesPerLine, levelAdjusts, outputLineLength, smoothing));
            }
            else
            {
                BuildSourcePositions();
                BuildLinearPrefixLevelAdjusts(
                    linear, firstLine, lineCount, samplesPerLine, levelAdjusts, outputLineLength, smoothing);
            }

            return new CompactPrefixPlan(sourcePositions, levelAdjusts);
        }
        catch
        {
            ArrayPool<double>.Shared.Return(sourcePositions);
            if (rentedLevelAdjusts is not null)
            {
                ArrayPool<double>.Shared.Return(rentedLevelAdjusts);
            }

            throw;
        }
    }

    internal readonly ref struct CompactPrefixPlan(double[] sourcePositions, double[] levelAdjusts)
    {
        internal double[] SourcePositions { get; } = sourcePositions;

        internal double[] LevelAdjusts { get; } = levelAdjusts;

        public void Dispose()
        {
            ArrayPool<double>.Shared.Return(SourcePositions);
            ArrayPool<double>.Shared.Return(LevelAdjusts);
        }
    }
}
