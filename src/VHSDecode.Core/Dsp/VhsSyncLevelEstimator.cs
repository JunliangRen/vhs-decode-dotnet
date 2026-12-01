namespace VHSDecode.Core.Dsp;

internal static class VhsSyncLevelEstimator
{
    private const int MinimumParallelRadixSamples = 524_288;

    internal static (double SyncSum, double PorchSum) SumSelectedLevelsInUpstreamOrder(
        ReadOnlySpan<double> syncLevels,
        ReadOnlySpan<double> porchLevels,
        ReadOnlySpan<bool> selected,
        int count)
    {
        if ((uint)count > (uint)syncLevels.Length
            || (uint)count > (uint)porchLevels.Length
            || (uint)count > (uint)selected.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        // Numba's fastmath loop in the pinned upstream baseline is reduced as
        // two four-lane accumulators over groups of eight, followed by
        // (lane0 + lane2) + (lane1 + lane3). Keep that order explicit.
        Span<double> firstSync = stackalloc double[4];
        Span<double> secondSync = stackalloc double[4];
        Span<double> firstPorch = stackalloc double[4];
        Span<double> secondPorch = stackalloc double[4];
        firstSync.Clear();
        secondSync.Clear();
        firstPorch.Clear();
        secondPorch.Clear();
        int vectorizedLength = count & ~7;
        for (int index = 0; index < vectorizedLength; index += 8)
        {
            for (int lane = 0; lane < 4; lane++)
            {
                int firstIndex = index + lane;
                if (selected[firstIndex])
                {
                    firstSync[lane] += syncLevels[firstIndex];
                    firstPorch[lane] += porchLevels[firstIndex];
                }

                int secondIndex = firstIndex + 4;
                if (selected[secondIndex])
                {
                    secondSync[lane] += syncLevels[secondIndex];
                    secondPorch[lane] += porchLevels[secondIndex];
                }
            }
        }

        double syncLane0 = secondSync[0] + firstSync[0];
        double syncLane1 = secondSync[1] + firstSync[1];
        double syncLane2 = secondSync[2] + firstSync[2];
        double syncLane3 = secondSync[3] + firstSync[3];
        double syncSum = (syncLane0 + syncLane2) + (syncLane1 + syncLane3);

        double porchLane0 = secondPorch[0] + firstPorch[0];
        double porchLane1 = secondPorch[1] + firstPorch[1];
        double porchLane2 = secondPorch[2] + firstPorch[2];
        double porchLane3 = secondPorch[3] + firstPorch[3];
        double porchSum = (porchLane0 + porchLane2) + (porchLane1 + porchLane3);

        for (int index = vectorizedLength; index < count; index++)
        {
            if (selected[index])
            {
                syncSum = syncLevels[index] + syncSum;
                porchSum = porchLevels[index] + porchSum;
            }
        }

        return (syncSum, porchSum);
    }

    internal static (double SyncTip, double Blanking) EstimateLevels(
        ReadOnlySpan<double> filtered,
        VhsSyncWorkspace workspace)
    {
        int syncIndex = (int)(filtered.Length * 0.05);
        int blankingIndex = (int)(filtered.Length * 0.25);
        return VhsSyncLevelQuantiles.SelectLevelQuantilesRadix(
            filtered,
            workspace.EnsurePartitionedLength(filtered.Length),
            workspace.EnsureHighHistogram(),
            workspace.EnsureMiddleHistograms(),
            syncIndex,
            blankingIndex);
    }

    internal static (double SyncTip, double Blanking) EstimateLevelsParallel(
        double[] filtered,
        int filteredLength,
        VhsSyncWorkspace workspace,
        int workerThreads,
        bool useCompactParallelRadix)
    {
        if (workerThreads <= 1
            || filteredLength < MinimumParallelRadixSamples)
        {
            return EstimateLevels(
                filtered.AsSpan(0, filteredLength),
                workspace);
        }

        int syncIndex = (int)(filteredLength * 0.05);
        int blankingIndex = (int)(filteredLength * 0.25);
        return VhsSyncLevelQuantiles.SelectLevelQuantilesRadixParallel(
            filtered,
            filteredLength,
            workspace.EnsurePartitionedLength(filteredLength),
            workspace.EnsureHighHistogram(),
            workspace.EnsureMiddleHistograms(),
            workspace.EnsureWorkerHistograms(
                workerThreads,
                useCompactParallelRadix),
            workspace.EnsureWorkerFlags(workerThreads),
            syncIndex,
            blankingIndex,
            workerThreads,
            useCompactParallelRadix);
    }

    internal static (double SyncTip, double Blanking) EstimateLevelsFloat32(
        ReadOnlySpan<float> filtered,
        VhsSyncWorkspace workspace)
    {
        int syncIndex = (int)(filtered.Length * 0.05);
        int blankingIndex = (int)(filtered.Length * 0.25);
        return VhsSyncLevelQuantiles.SelectLevelQuantilesRadixFloat32(
            filtered,
            workspace.EnsureFloat32LevelValuesLength(filtered.Length),
            workspace.EnsurePartitionedLength(filtered.Length),
            workspace.EnsureHighHistogram(),
            workspace.EnsureMiddleHistograms(),
            syncIndex,
            blankingIndex);
    }

    internal static (double SyncTip, double Blanking) EstimateLevelsParallelFloat32(
        float[] filtered,
        int filteredLength,
        VhsSyncWorkspace workspace,
        int workerThreads,
        bool useCompactParallelRadix)
    {
        if (workerThreads <= 1
            || filteredLength < MinimumParallelRadixSamples)
        {
            return EstimateLevelsFloat32(
                filtered.AsSpan(0, filteredLength),
                workspace);
        }

        int syncIndex = (int)(filteredLength * 0.05);
        int blankingIndex = (int)(filteredLength * 0.25);
        return VhsSyncLevelQuantiles.SelectLevelQuantilesRadixFloat32Parallel(
            filtered,
            filteredLength,
            workspace.EnsureFloat32LevelValuesLength(filteredLength),
            workspace.EnsurePartitionedLength(filteredLength),
            workspace.EnsureHighHistogram(),
            workspace.EnsureMiddleHistograms(),
            workspace.EnsureWorkerHistograms(
                workerThreads,
                useCompactParallelRadix),
            workspace.EnsureWorkerFlags(workerThreads),
            syncIndex,
            blankingIndex,
            workerThreads,
            useCompactParallelRadix);
    }

    internal static double UpperMedianOfWindow(
        ReadOnlySpan<double> values,
        int start,
        int end,
        double fallback)
    {
        int length = end - start;
        if (length <= 0)
        {
            return fallback;
        }

        Span<double> window = stackalloc double[5];
        values[start..end].CopyTo(window);
        for (int index = 1; index < length; index++)
        {
            double value = window[index];
            int insertion = index - 1;
            while (insertion >= 0
                   && NumpyDoubleComparer.Instance.Compare(window[insertion], value) > 0)
            {
                window[insertion + 1] = window[insertion];
                insertion--;
            }

            window[insertion + 1] = value;
        }

        return window[length / 2];
    }

    internal static double UpperMedianOfWindowFloat32(
        ReadOnlySpan<float> values,
        int start,
        int end,
        double fallback)
    {
        int length = end - start;
        if (length <= 0)
        {
            return fallback;
        }

        Span<double> window = stackalloc double[5];
        for (int index = 0; index < length; index++)
        {
            window[index] = values[start + index];
        }

        for (int index = 1; index < length; index++)
        {
            double value = window[index];
            int insertion = index - 1;
            while (insertion >= 0
                   && NumpyDoubleComparer.Instance.Compare(window[insertion], value) > 0)
            {
                window[insertion + 1] = window[insertion];
                insertion--;
            }

            window[insertion + 1] = value;
        }

        return window[length / 2];
    }
}

internal sealed class NumpyDoubleComparer : IComparer<double>
{
    public static NumpyDoubleComparer Instance { get; } = new();

    public int Compare(double first, double second)
    {
        bool firstNaN = double.IsNaN(first);
        bool secondNaN = double.IsNaN(second);
        if (firstNaN)
        {
            return secondNaN ? 0 : 1;
        }

        return secondNaN ? -1 : first.CompareTo(second);
    }
}
