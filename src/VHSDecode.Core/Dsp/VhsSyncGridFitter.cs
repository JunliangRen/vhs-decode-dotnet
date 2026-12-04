namespace VHSDecode.Core.Dsp;

internal readonly record struct VhsSyncFittedGrid(
    int CandidateCount,
    bool[] Selection,
    double EffectiveLineLength,
    double JitterTolerance,
    double SyncTipLevel,
    double BackPorchLevel);

internal static class VhsSyncGridFitter
{
    private const double SyncSpacingTolerance = 0.15;
    private const int MinimumGridLength = 8;

    // The initial edges and their measured levels stay paired as candidates
    // are compacted. Keep this pass in the original edge order for both widths.
    internal static bool TryFit(
        int[] falls,
        int[] rises,
        double[] candidateSyncLevels,
        double[] candidatePorchLevels,
        int lineLength,
        VhsSyncWorkspace workspace,
        out VhsSyncFittedGrid grid)
    {
        int candidateCount = falls.Length;
        double[] statisticsScratch = workspace.EnsureStatisticsScratch(candidateCount);
        candidateSyncLevels.AsSpan(0, candidateCount).CopyTo(statisticsScratch);
        Array.Sort(
            statisticsScratch,
            0,
            candidateCount,
            NumpyDoubleComparer.Instance);
        double medianSync = statisticsScratch[candidateCount / 2];
        for (int index = 0; index < candidateCount; index++)
        {
            statisticsScratch[index] = Math.Abs(candidateSyncLevels[index] - medianSync);
        }

        Array.Sort(
            statisticsScratch,
            0,
            candidateCount,
            NumpyDoubleComparer.Instance);
        double medianAbsoluteDeviation = statisticsScratch[candidateCount / 2];
        if (!(medianAbsoluteDeviation > 0.0))
        {
            medianAbsoluteDeviation = 1.0;
        }

        int amplitudeCount = 0;
        for (int index = 0; index < candidateCount; index++)
        {
            if (Math.Abs(candidateSyncLevels[index] - medianSync)
                <= 2.5 * medianAbsoluteDeviation)
            {
                falls[amplitudeCount] = falls[index];
                rises[amplitudeCount] = rises[index];
                candidateSyncLevels[amplitudeCount] = candidateSyncLevels[index];
                candidatePorchLevels[amplitudeCount] = candidatePorchLevels[index];
                amplitudeCount++;
            }
        }

        if (amplitudeCount == 0)
        {
            grid = default;
            return false;
        }

        double effectiveLineLength = lineLength * (1.0 + SyncSpacingTolerance);
        double jitterTolerance = lineLength * 0.1;
        int[] gridSupportCount = workspace.EnsureGridSupportCounts(amplitudeCount);
        VhsSyncEdgeDetector.FillOrderedGridSupportCounts(
            falls,
            amplitudeCount,
            effectiveLineLength,
            jitterTolerance,
            gridSupportCount);

        bool[] finalMask = workspace.PrepareFinalMask(amplitudeCount);
        int hSyncFitCount = 0;
        for (int index = 0; index < amplitudeCount; index++)
        {
            if (gridSupportCount[index] >= MinimumGridLength)
            {
                finalMask[index] = true;
                hSyncFitCount++;
            }
        }


        if (hSyncFitCount == 0)
        {
            grid = default;
            return false;
        }

        (double syncSum, double porchSum) = VhsSyncLevelEstimator.SumSelectedLevelsInUpstreamOrder(
            candidateSyncLevels,
            candidatePorchLevels,
            finalMask,
            amplitudeCount);
        double reciprocalFitCount = 1.0 / hSyncFitCount;
        grid = new VhsSyncFittedGrid(
            amplitudeCount, finalMask, effectiveLineLength, jitterTolerance,
            syncSum * reciprocalFitCount, porchSum * reciprocalFitCount);
        return true;
    }
}
