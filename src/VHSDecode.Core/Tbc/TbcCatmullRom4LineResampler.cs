using System.Collections.Concurrent;
using VHSDecode.Core.Dsp;
using static VHSDecode.Core.Tbc.TbcLineResamplingSchedule;

namespace VHSDecode.Core.Tbc;

internal static class TbcCatmullRom4LineResampler
{
    internal static unsafe void Resample(
        ReadOnlySpan<double> source,
        TbcLineResampler.ResamplingPlan plan,
        double sourcePositionShift,
        double[] destination,
        int workerThreads)
    {
        if (workerThreads <= 1 || destination.Length < ParallelSampleThreshold)
        {
            ApproxCatmullRom4Resampler.Resample(
                source,
                plan.SourcePositions.AsSpan(0, plan.DestinationLength),
                plan.LevelAdjusts.AsSpan(plan.PrefixSamples, plan.DestinationLength),
                sourcePositionShift,
                destination);
            return;
        }

        fixed (double* sourcePointer = source)
        {
            nint sourceAddress = (nint)sourcePointer;
            int sourceLength = source.Length;
            ParallelWithDrain.ForEach(
                Partitioner.Create(0, destination.Length),
                new ParallelOptions { MaxDegreeOfParallelism = workerThreads },
                range =>
                {
                    int rangeLength = range.Item2 - range.Item1;
                    ApproxCatmullRom4Resampler.Resample(
                        new ReadOnlySpan<double>((void*)sourceAddress, sourceLength),
                        plan.SourcePositions.AsSpan(range.Item1, rangeLength),
                        plan.LevelAdjusts.AsSpan(
                            plan.PrefixSamples + range.Item1,
                            rangeLength),
                        sourcePositionShift,
                        destination.AsSpan(range.Item1, rangeLength));
                });
        }
    }

    internal static unsafe void Resample(
        ReadOnlySpan<float> source,
        TbcLineResampler.ResamplingPlan plan,
        double sourcePositionShift,
        double[] destination,
        int workerThreads)
    {
        if (workerThreads <= 1 || destination.Length < ParallelSampleThreshold)
        {
            ApproxCatmullRom4Resampler.Resample(
                source,
                plan.SourcePositions.AsSpan(0, plan.DestinationLength),
                plan.LevelAdjusts.AsSpan(plan.PrefixSamples, plan.DestinationLength),
                sourcePositionShift,
                destination);
            return;
        }

        fixed (float* sourcePointer = source)
        {
            nint sourceAddress = (nint)sourcePointer;
            int sourceLength = source.Length;
            ParallelWithDrain.ForEach(
                Partitioner.Create(0, destination.Length),
                new ParallelOptions { MaxDegreeOfParallelism = workerThreads },
                range =>
                {
                    int rangeLength = range.Item2 - range.Item1;
                    ApproxCatmullRom4Resampler.Resample(
                        new ReadOnlySpan<float>((void*)sourceAddress, sourceLength),
                        plan.SourcePositions.AsSpan(range.Item1, rangeLength),
                        plan.LevelAdjusts.AsSpan(
                            plan.PrefixSamples + range.Item1,
                            rangeLength),
                        sourcePositionShift,
                        destination.AsSpan(range.Item1, rangeLength));
                });
        }
    }

    internal static unsafe void ResampleToUInt16(
        ReadOnlySpan<double> source,
        TbcLineResampler.ResamplingPlan plan,
        VideoOutputConverter converter,
        ushort[] destination,
        int workerThreads)
    {
        if (workerThreads <= 1 || destination.Length < ParallelSampleThreshold)
        {
            ApproxCatmullRom4Resampler.ResampleToUInt16(
                source,
                plan.SourcePositions.AsSpan(0, plan.DestinationLength),
                plan.LevelAdjusts.AsSpan(plan.PrefixSamples, plan.DestinationLength),
                converter,
                destination);
            return;
        }

        fixed (double* sourcePointer = source)
        {
            nint sourceAddress = (nint)sourcePointer;
            int sourceLength = source.Length;
            ParallelWithDrain.ForEach(
                Partitioner.Create(0, destination.Length),
                new ParallelOptions { MaxDegreeOfParallelism = workerThreads },
                range =>
                {
                    int rangeLength = range.Item2 - range.Item1;
                    ApproxCatmullRom4Resampler.ResampleToUInt16(
                        new ReadOnlySpan<double>((void*)sourceAddress, sourceLength),
                        plan.SourcePositions.AsSpan(range.Item1, rangeLength),
                        plan.LevelAdjusts.AsSpan(
                            plan.PrefixSamples + range.Item1,
                            rangeLength),
                        converter,
                        destination.AsSpan(range.Item1, rangeLength));
                });
        }
    }

    internal static unsafe void ResampleToUInt16(
        ReadOnlySpan<float> source,
        TbcLineResampler.ResamplingPlan plan,
        VideoOutputConverter converter,
        ushort[] destination,
        int workerThreads)
    {
        if (workerThreads <= 1 || destination.Length < ParallelSampleThreshold)
        {
            ApproxCatmullRom4Resampler.ResampleToUInt16(
                source,
                plan.SourcePositions.AsSpan(0, plan.DestinationLength),
                plan.LevelAdjusts.AsSpan(plan.PrefixSamples, plan.DestinationLength),
                converter,
                destination);
            return;
        }

        fixed (float* sourcePointer = source)
        {
            nint sourceAddress = (nint)sourcePointer;
            int sourceLength = source.Length;
            ParallelWithDrain.ForEach(
                Partitioner.Create(0, destination.Length),
                new ParallelOptions { MaxDegreeOfParallelism = workerThreads },
                range =>
                {
                    int rangeLength = range.Item2 - range.Item1;
                    ApproxCatmullRom4Resampler.ResampleToUInt16(
                        new ReadOnlySpan<float>((void*)sourceAddress, sourceLength),
                        plan.SourcePositions.AsSpan(range.Item1, rangeLength),
                        plan.LevelAdjusts.AsSpan(
                            plan.PrefixSamples + range.Item1,
                            rangeLength),
                        converter,
                        destination.AsSpan(range.Item1, rangeLength));
                });
        }
    }

    internal static unsafe void ResamplePrefixes(
        ReadOnlySpan<double> source,
        TbcLineResampler.ResamplingPlan preparation,
        int samplesPerLine,
        double[] destination,
        int outputLineLength,
        int workerThreads)
    {
        double[] sourcePositions = preparation.SourcePositions;
        double[] levelAdjusts = preparation.LevelAdjusts;
        int prefixSamples = preparation.PrefixSamples;
        int lineCount = destination.Length / outputLineLength;
        int resampledSampleCount = checked(lineCount * samplesPerLine);
        if (workerThreads <= 1 || resampledSampleCount < ParallelSampleThreshold)
        {
            for (int line = 0; line < lineCount; line++)
            {
                int lineStart = line * outputLineLength;
                ApproxCatmullRom4Resampler.Resample(
                    source,
                    sourcePositions.AsSpan(lineStart, samplesPerLine),
                    levelAdjusts.AsSpan(prefixSamples + lineStart, samplesPerLine),
                    destination.AsSpan(lineStart, samplesPerLine));
            }

            return;
        }

        fixed (double* sourcePointer = source)
        {
            nint sourceAddress = (nint)sourcePointer;
            int sourceLength = source.Length;
            int workerCount = Math.Min(workerThreads, lineCount);
            ParallelWithDrain.For(
                0,
                workerCount,
                new ParallelOptions { MaxDegreeOfParallelism = workerCount },
                workerIndex =>
                {
                    var parallelSource = new ReadOnlySpan<double>(
                        (void*)sourceAddress,
                        sourceLength);
                    int firstLine = (lineCount * workerIndex) / workerCount;
                    int lastLine = (lineCount * (workerIndex + 1)) / workerCount;
                    for (int line = firstLine; line < lastLine; line++)
                    {
                        int lineStart = line * outputLineLength;
                        ApproxCatmullRom4Resampler.Resample(
                            parallelSource,
                            sourcePositions.AsSpan(lineStart, samplesPerLine),
                            levelAdjusts.AsSpan(
                                prefixSamples + lineStart,
                                samplesPerLine),
                            destination.AsSpan(lineStart, samplesPerLine));
                    }
                });
        }
    }

    internal static unsafe void ResampleCompactPrefixes(
        ReadOnlySpan<double> source,
        double[] sourcePositions,
        double[] levelAdjusts,
        int lineCount,
        int samplesPerLine,
        double[] destination,
        int outputLineLength,
        int workerThreads)
    {
        int compactLength = checked(lineCount * samplesPerLine);
        int workerCount = GetCompactPrefixWorkerCount(workerThreads, lineCount, compactLength);
        if (workerCount <= 1 || compactLength < ParallelSampleThreshold)
        {
            for (int line = 0; line < lineCount; line++)
            {
                int compactStart = line * samplesPerLine;
                int destinationStart = line * outputLineLength;
                ApproxCatmullRom4Resampler.Resample(
                    source,
                    sourcePositions.AsSpan(compactStart, samplesPerLine),
                    levelAdjusts.AsSpan(compactStart, samplesPerLine),
                    destination.AsSpan(destinationStart, samplesPerLine));
            }

            return;
        }

        fixed (double* sourcePointer = source)
        {
            nint sourceAddress = (nint)sourcePointer;
            int sourceLength = source.Length;
            ParallelWithDrain.For(
                0,
                workerCount,
                new ParallelOptions { MaxDegreeOfParallelism = workerCount },
                workerIndex =>
                {
                    var parallelSource = new ReadOnlySpan<double>(
                        (void*)sourceAddress,
                        sourceLength);
                    int firstWorkerLine = (lineCount * workerIndex) / workerCount;
                    int lastWorkerLine = (lineCount * (workerIndex + 1)) / workerCount;
                    for (int line = firstWorkerLine; line < lastWorkerLine; line++)
                    {
                        int compactStart = line * samplesPerLine;
                        int destinationStart = line * outputLineLength;
                        ApproxCatmullRom4Resampler.Resample(
                            parallelSource,
                            sourcePositions.AsSpan(compactStart, samplesPerLine),
                            levelAdjusts.AsSpan(compactStart, samplesPerLine),
                            destination.AsSpan(destinationStart, samplesPerLine));
                    }
                });
        }
    }
}
