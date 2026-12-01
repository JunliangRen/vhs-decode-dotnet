using System.Collections.Concurrent;

namespace VHSDecode.Core.Dsp;

public readonly record struct VhsMeasuredSyncPulse(
    int Start,
    int Length,
    double Transition,
    double SyncLevel,
    double BlankLevel);

public sealed record VhsSyncDetectionResult(
    IReadOnlyList<VhsMeasuredSyncPulse> Pulses,
    double SyncTipLevel,
    double BlankLevel);

public sealed class VhsSyncDetector
{
    private const int ConservativeParallelBoxcarWorkers = 4;
    private const int MaximumParallelBoxcarWorkers = 8;
    private const int MinimumParallelBoxcarSamples = 65_536;
    private const int MinimumParallelEdgeScanSamples = 65_536;
    private const double SyncSpacingTolerance = 0.15;
    private const int MinimumGridLength = 8;
    private readonly double _hSyncLength;
    private readonly double _backPorchLength;
    private readonly int _lineLength;
    private readonly double _approximateTransition;
    private readonly int _workerThreads;
    private readonly bool _parallelizePreciseEdgeScan;
    private readonly bool _useCompactParallelRadix;
    private readonly ConcurrentBag<VhsSyncWorkspace> _workspaces = [];

    // Upstream: oyvindln/vhs-decode
    // Baseline: 2f21e8ed6018b14561396cc95f1f6828054470b8
    // Source: vhsdecode/field.py FieldShared.get_pulses and _get_pulses
    // Port policy: preserve float64 conversion points and per-stage operation order.
    public VhsSyncDetector(
        double hSyncLength,
        double backPorchLength,
        int lineLength,
        double approximateTransition)
        : this(
            hSyncLength,
            backPorchLength,
            lineLength,
            approximateTransition,
            workerThreads: 1)
    {
    }

    internal VhsSyncDetector(
        double hSyncLength,
        double backPorchLength,
        int lineLength,
        double approximateTransition,
        int workerThreads,
        bool parallelizePreciseEdgeScan = true,
        bool useCompactParallelRadix = true,
        bool useWideParallelPreprocessing = true)
    {
        _hSyncLength = double.IsFinite(hSyncLength) && hSyncLength > 0.0
            ? hSyncLength
            : throw new ArgumentOutOfRangeException(nameof(hSyncLength));
        _backPorchLength = double.IsFinite(backPorchLength) && backPorchLength > 0.0
            ? backPorchLength
            : throw new ArgumentOutOfRangeException(nameof(backPorchLength));
        _lineLength = lineLength > 0
            ? lineLength
            : throw new ArgumentOutOfRangeException(nameof(lineLength));
        _approximateTransition = double.IsFinite(approximateTransition) && approximateTransition > 0.0
            ? approximateTransition
            : throw new ArgumentOutOfRangeException(nameof(approximateTransition));
        _workerThreads = ResolveParallelWorkerCount(
            workerThreads,
            useWideParallelPreprocessing);
        _parallelizePreciseEdgeScan = parallelizePreciseEdgeScan;
        _useCompactParallelRadix = useCompactParallelRadix;
    }

    internal static int ResolveParallelWorkerCount(
        int workerThreads,
        bool useWideParallelPreprocessing)
    {
        int maximumWorkers = useWideParallelPreprocessing
            && workerThreads >= MaximumParallelBoxcarWorkers
                ? MaximumParallelBoxcarWorkers
                : ConservativeParallelBoxcarWorkers;
        return Math.Clamp(workerThreads, 1, maximumWorkers);
    }

    internal VhsSyncDetectionResult Detect(
        double[] demodulated,
        bool detectLevels,
        double syncTipEstimate,
        double blankingEstimate)
    {
        ArgumentNullException.ThrowIfNull(demodulated);
        if (_workerThreads == 1
            || demodulated.Length < MinimumParallelBoxcarSamples)
        {
            return Detect(
                demodulated.AsSpan(),
                detectLevels,
                syncTipEstimate,
                blankingEstimate);
        }

        int windowSize = Math.Max(3, (int)_approximateTransition);
        if ((windowSize & 1) == 0)
        {
            windowSize++;
        }

        VhsSyncWorkspace workspace =
            _workspaces.TryTake(out VhsSyncWorkspace? available)
                ? available
                : new VhsSyncWorkspace();
        try
        {
            int filteredLength = Math.Max(
                demodulated.Length,
                windowSize);
            double[] filtered =
                workspace.EnsureFilteredLength(filteredLength);
            VhsSyncBoxcar.ConvolveBoxcarSameParallel(
                demodulated,
                windowSize,
                filtered,
                filteredLength,
                _workerThreads);
            if (detectLevels)
            {
                (syncTipEstimate, blankingEstimate) =
                    VhsSyncLevelEstimator.EstimateLevelsParallel(
                        filtered,
                        filteredLength,
                        workspace,
                        _workerThreads,
                        _useCompactParallelRadix);
            }

            return DetectFiltered(
                filtered.AsSpan(0, filteredLength),
                syncTipEstimate,
                blankingEstimate,
                workspace,
                filtered,
                _workerThreads);
        }
        finally
        {
            _workspaces.Add(workspace);
        }
    }

    public VhsSyncDetectionResult Detect(
        ReadOnlySpan<double> demodulated,
        bool detectLevels,
        double syncTipEstimate,
        double blankingEstimate)
    {
        if (demodulated.IsEmpty)
        {
            return new VhsSyncDetectionResult([], syncTipEstimate, blankingEstimate);
        }

        int windowSize = Math.Max(3, (int)_approximateTransition);
        if ((windowSize & 1) == 0)
        {
            windowSize++;
        }

        VhsSyncWorkspace workspace = _workspaces.TryTake(out VhsSyncWorkspace? available)
            ? available
            : new VhsSyncWorkspace();
        try
        {
            int filteredLength = Math.Max(demodulated.Length, windowSize);
            double[] filtered = workspace.EnsureFilteredLength(filteredLength);
            VhsSyncBoxcar.ConvolveBoxcarSame(
                demodulated,
                windowSize,
                filtered.AsSpan(0, filteredLength));
            if (detectLevels)
            {
                (syncTipEstimate, blankingEstimate) =
                    VhsSyncLevelEstimator.EstimateLevels(
                        filtered.AsSpan(0, filteredLength),
                        workspace);
            }

            return DetectFiltered(
                filtered.AsSpan(0, filteredLength),
                syncTipEstimate,
                blankingEstimate,
                workspace);
        }
        finally
        {
            _workspaces.Add(workspace);
        }
    }

    // Experimental Approx island. Production callers remain on Detect(double).
    // The float32 boxcar and scans intentionally form a separate numerical contract.
    internal VhsSyncDetectionResult DetectApproxFloat32(
        float[] demodulated,
        bool detectLevels,
        double syncTipEstimate,
        double blankingEstimate,
        bool allowAvx = true)
    {
        ArgumentNullException.ThrowIfNull(demodulated);
        if (_workerThreads == 1
            || demodulated.Length < MinimumParallelBoxcarSamples)
        {
            return DetectApproxFloat32(
                demodulated.AsSpan(),
                detectLevels,
                syncTipEstimate,
                blankingEstimate,
                allowAvx);
        }

        int windowSize = Math.Max(3, (int)_approximateTransition);
        if ((windowSize & 1) == 0)
        {
            windowSize++;
        }

        if (windowSize != 9)
        {
            throw new InvalidOperationException(
                "The Approx float32 sync specialization requires a nine-tap boxcar.");
        }

        VhsSyncWorkspace workspace =
            _workspaces.TryTake(out VhsSyncWorkspace? available)
                ? available
                : new VhsSyncWorkspace();
        try
        {
            int filteredLength = Math.Max(demodulated.Length, windowSize);
            float[] filtered = workspace.EnsureFloat32FilteredLength(filteredLength);
            VhsSyncBoxcar.ConvolveBoxcarSameParallelFloat32(
                demodulated,
                windowSize,
                filtered,
                filteredLength,
                _workerThreads,
                allowAvx);
            if (detectLevels)
            {
                (syncTipEstimate, blankingEstimate) = VhsSyncLevelEstimator.EstimateLevelsParallelFloat32(
                    filtered,
                    filteredLength,
                    workspace,
                    _workerThreads,
                    _useCompactParallelRadix);
            }

            return DetectFilteredFloat32(
                filtered.AsSpan(0, filteredLength),
                syncTipEstimate,
                blankingEstimate,
                workspace,
                allowAvx,
                filtered,
                _workerThreads);
        }
        finally
        {
            _workspaces.Add(workspace);
        }
    }

    internal VhsSyncDetectionResult DetectApproxFloat32(
        ReadOnlySpan<float> demodulated,
        bool detectLevels,
        double syncTipEstimate,
        double blankingEstimate,
        bool allowAvx = true)
    {
        if (demodulated.IsEmpty)
        {
            return new VhsSyncDetectionResult([], syncTipEstimate, blankingEstimate);
        }

        int windowSize = Math.Max(3, (int)_approximateTransition);
        if ((windowSize & 1) == 0)
        {
            windowSize++;
        }

        if (windowSize != 9)
        {
            throw new InvalidOperationException(
                "The Approx float32 sync specialization requires a nine-tap boxcar.");
        }

        VhsSyncWorkspace workspace = _workspaces.TryTake(out VhsSyncWorkspace? available)
            ? available
            : new VhsSyncWorkspace();
        try
        {
            int filteredLength = Math.Max(demodulated.Length, windowSize);
            float[] filtered = workspace.EnsureFloat32FilteredLength(filteredLength);
            VhsSyncBoxcar.ConvolveBoxcarSameFloat32(
                demodulated,
                windowSize,
                filtered.AsSpan(0, filteredLength),
                allowAvx);
            if (detectLevels)
            {
                (syncTipEstimate, blankingEstimate) = VhsSyncLevelEstimator.EstimateLevelsFloat32(
                    filtered.AsSpan(0, filteredLength),
                    workspace);
            }

            return DetectFilteredFloat32(
                filtered.AsSpan(0, filteredLength),
                syncTipEstimate,
                blankingEstimate,
                workspace,
                allowAvx);
        }
        finally
        {
            _workspaces.Add(workspace);
        }
    }

    private VhsSyncDetectionResult DetectFiltered(
        ReadOnlySpan<double> filtered,
        double syncTipEstimate,
        double blankingEstimate,
        VhsSyncWorkspace workspace,
        double[]? parallelFiltered = null,
        int parallelWorkerThreads = 1)
    {
        int sampleCount = filtered.Length;
        double slicerLevelEstimate = (syncTipEstimate + blankingEstimate) / 2.0;
        int candidateStride = Math.Max(10, _lineLength / 2);
        int initialCapacity = Math.Max(4, sampleCount / candidateStride);
        double minimumWidth = _hSyncLength * 0.6;
        double maximumWidth = _hSyncLength * 1.4;
        int fallingIndex = -1;
        int[] falls;
        int[] rises;
        if (parallelFiltered is not null
            && parallelWorkerThreads > 1
            && sampleCount >= MinimumParallelEdgeScanSamples)
        {
            (falls, rises) = VhsSyncEdgeDetector.FindInitialEdgesParallel(
                parallelFiltered,
                sampleCount,
                slicerLevelEstimate,
                minimumWidth,
                maximumWidth,
                parallelWorkerThreads,
                initialCapacity);
        }
        else
        {
            var hSyncFalls = new List<int>(initialCapacity);
            var hSyncRises = new List<int>(initialCapacity);
            for (int index = 0; index < sampleCount - 1; index++)
            {
                if (filtered[index] >= slicerLevelEstimate
                    && filtered[index + 1] < slicerLevelEstimate)
                {
                    fallingIndex = index;
                }
                else if (fallingIndex != -1
                         && filtered[index] < slicerLevelEstimate
                         && filtered[index + 1] >= slicerLevelEstimate)
                {
                    int width = index - fallingIndex;
                    if (minimumWidth < width && width < maximumWidth)
                    {
                        hSyncFalls.Add(fallingIndex);
                        hSyncRises.Add(index);
                    }

                    fallingIndex = -1;
                }
            }

            falls = hSyncFalls.ToArray();
            rises = hSyncRises.ToArray();
        }

        if (falls.Length == 0)
        {
            return new VhsSyncDetectionResult([], syncTipEstimate, blankingEstimate);
        }

        int candidateCount = falls.Length;
        double[] candidateSyncLevels = workspace.EnsureCandidateSyncLevels(candidateCount);
        double[] candidatePorchLevels = workspace.EnsureCandidatePorchLevels(candidateCount);
        for (int candidate = 0; candidate < candidateCount; candidate++)
        {
            int middle = (falls[candidate] + rises[candidate]) / 2;
            candidateSyncLevels[candidate] = VhsSyncLevelEstimator.UpperMedianOfWindow(
                filtered,
                Math.Max(0, middle - 2),
                Math.Min(sampleCount, middle + 3),
                syncTipEstimate);

            int porchCenter = (int)(rises[candidate] + (_backPorchLength * 0.5));
            candidatePorchLevels[candidate] = VhsSyncLevelEstimator.UpperMedianOfWindow(
                filtered,
                Math.Max(0, porchCenter - 2),
                Math.Min(sampleCount, porchCenter + 3),
                blankingEstimate);
        }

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
            return new VhsSyncDetectionResult([], syncTipEstimate, blankingEstimate);
        }

        double effectiveLineLength = _lineLength * (1.0 + SyncSpacingTolerance);
        double jitterTolerance = _lineLength * 0.1;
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

        double syncTipLevel = syncTipEstimate;
        double backPorchLevel = blankingEstimate;
        if (hSyncFitCount > 0)
        {
            (double syncSum, double porchSum) = VhsSyncLevelEstimator.SumSelectedLevelsInUpstreamOrder(
                candidateSyncLevels,
                candidatePorchLevels,
                finalMask,
                amplitudeCount);
            double reciprocalFitCount = 1.0 / hSyncFitCount;
            syncTipLevel = syncSum * reciprocalFitCount;
            backPorchLevel = porchSum * reciprocalFitCount;
        }
        else
        {
            return new VhsSyncDetectionResult([], syncTipLevel, backPorchLevel);
        }

        double preciseMidpoint = (syncTipLevel + backPorchLevel) / 2.0;
        var fallingEdges = new List<int>(initialCapacity);
        var risingEdges = new List<int>(initialCapacity);
        bool preciseScanCompleted = false;
        if (_parallelizePreciseEdgeScan
            && parallelFiltered is not null
            && parallelWorkerThreads > 1
            && sampleCount >= MinimumParallelEdgeScanSamples)
        {
            (List<int>[] crossingsByWorker, int workerCount, bool overflowed) =
                VhsSyncEdgeDetector.FindThresholdCrossingsParallel(
                    parallelFiltered,
                    sampleCount,
                    preciseMidpoint,
                    parallelWorkerThreads,
                    initialCapacity,
                    workspace);
            if (!overflowed)
            {
                fallingIndex = -1;
                for (int worker = 0; worker < workerCount; worker++)
                {
                    List<int> crossings = crossingsByWorker[worker];
                    for (int index = 0; index < crossings.Count; index++)
                    {
                        int crossing = crossings[index];
                        if (crossing >= 0)
                        {
                            fallingIndex = crossing;
                        }
                        else if (fallingIndex != -1)
                        {
                            if (VhsSyncEdgeDetector.IsOnValidGrid(
                                fallingIndex,
                                falls,
                                finalMask,
                                amplitudeCount,
                                effectiveLineLength,
                                jitterTolerance))
                            {
                                fallingEdges.Add(fallingIndex);
                                risingEdges.Add(~crossing);
                            }

                            fallingIndex = -1;
                        }
                    }
                }

                preciseScanCompleted = true;
            }
        }

        if (!preciseScanCompleted)
        {
            VhsSyncEdgeDetector.FindPreciseEdgesOnValidGrid(
                filtered,
                preciseMidpoint,
                falls,
                finalMask,
                amplitudeCount,
                effectiveLineLength,
                jitterTolerance,
                fallingEdges,
                risingEdges,
                allowAvx: true);
        }

        if (fallingEdges.Count == 0)
        {
            return new VhsSyncDetectionResult([], syncTipLevel, backPorchLevel);
        }

        double[] slopes = workspace.EnsureStatisticsScratch(fallingEdges.Count);
        int slopeCount = 0;
        for (int index = 0; index < fallingEdges.Count; index++)
        {
            int rise = risingEdges[index];
            if (10 < rise && rise < sampleCount - 10)
            {
                slopes[slopeCount++] = Math.Abs(filtered[rise + 1] - filtered[rise - 1]);
            }
        }

        double transition;
        if (slopeCount > 0)
        {
            Array.Sort(slopes, 0, slopeCount, NumpyDoubleComparer.Instance);
            double fitSharpness = Math.Max(
                0.1,
                slopes[slopeCount / 2] / Math.Max(1e-5, backPorchLevel - syncTipLevel));
            transition = 1.0 / fitSharpness;
        }
        else
        {
            transition = _approximateTransition;
        }

        var pulses = new VhsMeasuredSyncPulse[fallingEdges.Count];
        int pulseCount = 0;
        for (int index = 0; index < fallingEdges.Count; index++)
        {
            int fall = fallingEdges[index];
            int rise = risingEdges[index];
            double fallingFirst = filtered[fall] - preciseMidpoint;
            double fallingSecond = filtered[fall + 1] - preciseMidpoint;
            double fallingDifference = fallingFirst - fallingSecond;
            double subpixelFall = fall + (fallingDifference != 0.0
                ? fallingFirst / fallingDifference
                : 0.0);

            double risingFirst = filtered[rise] - preciseMidpoint;
            double risingSecond = filtered[rise + 1] - preciseMidpoint;
            double risingDifference = risingSecond - risingFirst;
            double subpixelRise = rise + (risingDifference != 0.0
                ? Math.Abs(risingFirst) / risingDifference
                : 0.0);

            double calculatedLength = subpixelRise - subpixelFall;
            if (calculatedLength <= 0.0)
            {
                continue;
            }

            int syncIndex = (int)(subpixelFall + (calculatedLength * 0.5));
            int porchIndex = (int)(subpixelRise + (_backPorchLength * 0.5));
            double pulseSyncLevel = syncIndex >= 0 && syncIndex < sampleCount
                ? filtered[syncIndex]
                : syncTipLevel;
            double pulseBlankLevel = porchIndex >= 0 && porchIndex < sampleCount
                ? filtered[porchIndex]
                : backPorchLevel;
            pulses[pulseCount++] = new VhsMeasuredSyncPulse(
                checked((int)Math.Round(subpixelFall, MidpointRounding.ToEven)),
                checked((int)Math.Round(calculatedLength, MidpointRounding.ToEven)),
                transition * 2.0,
                pulseSyncLevel,
                pulseBlankLevel);
        }

        return new VhsSyncDetectionResult(
            pulseCount == pulses.Length ? pulses : pulses[..pulseCount],
            syncTipLevel,
            backPorchLevel);
    }

    private VhsSyncDetectionResult DetectFilteredFloat32(
        ReadOnlySpan<float> filtered,
        double syncTipEstimate,
        double blankingEstimate,
        VhsSyncWorkspace workspace,
        bool allowAvx,
        float[]? parallelFiltered = null,
        int parallelWorkerThreads = 1)
    {
        int sampleCount = filtered.Length;
        double slicerLevelEstimate = (syncTipEstimate + blankingEstimate) / 2.0;
        int candidateStride = Math.Max(10, _lineLength / 2);
        int initialCapacity = Math.Max(4, sampleCount / candidateStride);
        double minimumWidth = _hSyncLength * 0.6;
        double maximumWidth = _hSyncLength * 1.4;
        int fallingIndex = -1;
        int[] falls;
        int[] rises;
        if (parallelFiltered is not null
            && parallelWorkerThreads > 1
            && sampleCount >= MinimumParallelEdgeScanSamples)
        {
            (falls, rises) = VhsSyncEdgeDetector.FindInitialEdgesParallelFloat32(
                parallelFiltered,
                sampleCount,
                slicerLevelEstimate,
                minimumWidth,
                maximumWidth,
                parallelWorkerThreads,
                initialCapacity);
        }
        else
        {
            (falls, rises) = VhsSyncEdgeDetector.FindInitialEdgesSequentialFloat32(
                filtered,
                slicerLevelEstimate,
                minimumWidth,
                maximumWidth,
                initialCapacity,
                allowAvx);
        }

        if (falls.Length == 0)
        {
            return new VhsSyncDetectionResult([], syncTipEstimate, blankingEstimate);
        }

        int candidateCount = falls.Length;
        double[] candidateSyncLevels = workspace.EnsureCandidateSyncLevels(candidateCount);
        double[] candidatePorchLevels = workspace.EnsureCandidatePorchLevels(candidateCount);
        for (int candidate = 0; candidate < candidateCount; candidate++)
        {
            int middle = (falls[candidate] + rises[candidate]) / 2;
            candidateSyncLevels[candidate] = VhsSyncLevelEstimator.UpperMedianOfWindowFloat32(
                filtered,
                Math.Max(0, middle - 2),
                Math.Min(sampleCount, middle + 3),
                syncTipEstimate);

            int porchCenter = (int)(rises[candidate] + (_backPorchLength * 0.5));
            candidatePorchLevels[candidate] = VhsSyncLevelEstimator.UpperMedianOfWindowFloat32(
                filtered,
                Math.Max(0, porchCenter - 2),
                Math.Min(sampleCount, porchCenter + 3),
                blankingEstimate);
        }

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
            return new VhsSyncDetectionResult([], syncTipEstimate, blankingEstimate);
        }

        double effectiveLineLength = _lineLength * (1.0 + SyncSpacingTolerance);
        double jitterTolerance = _lineLength * 0.1;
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

        double syncTipLevel = syncTipEstimate;
        double backPorchLevel = blankingEstimate;
        if (hSyncFitCount > 0)
        {
            (double syncSum, double porchSum) = VhsSyncLevelEstimator.SumSelectedLevelsInUpstreamOrder(
                candidateSyncLevels,
                candidatePorchLevels,
                finalMask,
                amplitudeCount);
            double reciprocalFitCount = 1.0 / hSyncFitCount;
            syncTipLevel = syncSum * reciprocalFitCount;
            backPorchLevel = porchSum * reciprocalFitCount;
        }
        else
        {
            return new VhsSyncDetectionResult([], syncTipLevel, backPorchLevel);
        }

        double preciseMidpoint = (syncTipLevel + backPorchLevel) / 2.0;
        var fallingEdges = new List<int>(initialCapacity);
        var risingEdges = new List<int>(initialCapacity);
        bool preciseScanCompleted = false;
        if (_parallelizePreciseEdgeScan
            && parallelFiltered is not null
            && parallelWorkerThreads > 1
            && sampleCount >= MinimumParallelEdgeScanSamples)
        {
            (List<int>[] crossingsByWorker, int workerCount, bool overflowed) =
                VhsSyncEdgeDetector.FindThresholdCrossingsParallelFloat32(
                    parallelFiltered,
                    sampleCount,
                    preciseMidpoint,
                    parallelWorkerThreads,
                    initialCapacity,
                    workspace);
            if (!overflowed)
            {
                fallingIndex = -1;
                for (int worker = 0; worker < workerCount; worker++)
                {
                    List<int> crossings = crossingsByWorker[worker];
                    for (int index = 0; index < crossings.Count; index++)
                    {
                        int crossing = crossings[index];
                        if (crossing >= 0)
                        {
                            fallingIndex = crossing;
                        }
                        else if (fallingIndex != -1)
                        {
                            if (VhsSyncEdgeDetector.IsOnValidGrid(
                                fallingIndex,
                                falls,
                                finalMask,
                                amplitudeCount,
                                effectiveLineLength,
                                jitterTolerance))
                            {
                                fallingEdges.Add(fallingIndex);
                                risingEdges.Add(~crossing);
                            }

                            fallingIndex = -1;
                        }
                    }
                }

                preciseScanCompleted = true;
            }
        }

        if (!preciseScanCompleted)
        {
            VhsSyncEdgeDetector.FindPreciseEdgesOnValidGridFloat32(
                filtered,
                preciseMidpoint,
                falls,
                finalMask,
                amplitudeCount,
                effectiveLineLength,
                jitterTolerance,
                fallingEdges,
                risingEdges,
                allowAvx);
        }

        if (fallingEdges.Count == 0)
        {
            return new VhsSyncDetectionResult([], syncTipLevel, backPorchLevel);
        }

        double[] slopes = workspace.EnsureStatisticsScratch(fallingEdges.Count);
        int slopeCount = 0;
        for (int index = 0; index < fallingEdges.Count; index++)
        {
            int rise = risingEdges[index];
            if (10 < rise && rise < sampleCount - 10)
            {
                slopes[slopeCount++] = Math.Abs(
                    (double)filtered[rise + 1] - filtered[rise - 1]);
            }
        }

        double transition;
        if (slopeCount > 0)
        {
            Array.Sort(slopes, 0, slopeCount, NumpyDoubleComparer.Instance);
            double fitSharpness = Math.Max(
                0.1,
                slopes[slopeCount / 2] / Math.Max(1e-5, backPorchLevel - syncTipLevel));
            transition = 1.0 / fitSharpness;
        }
        else
        {
            transition = _approximateTransition;
        }

        var pulses = new VhsMeasuredSyncPulse[fallingEdges.Count];
        int pulseCount = 0;
        for (int index = 0; index < fallingEdges.Count; index++)
        {
            int fall = fallingEdges[index];
            int rise = risingEdges[index];
            double fallingFirst = (double)filtered[fall] - preciseMidpoint;
            double fallingSecond = (double)filtered[fall + 1] - preciseMidpoint;
            double fallingDifference = fallingFirst - fallingSecond;
            double subpixelFall = fall + (fallingDifference != 0.0
                ? fallingFirst / fallingDifference
                : 0.0);

            double risingFirst = (double)filtered[rise] - preciseMidpoint;
            double risingSecond = (double)filtered[rise + 1] - preciseMidpoint;
            double risingDifference = risingSecond - risingFirst;
            double subpixelRise = rise + (risingDifference != 0.0
                ? Math.Abs(risingFirst) / risingDifference
                : 0.0);

            double calculatedLength = subpixelRise - subpixelFall;
            if (calculatedLength <= 0.0)
            {
                continue;
            }

            int syncIndex = (int)(subpixelFall + (calculatedLength * 0.5));
            int porchIndex = (int)(subpixelRise + (_backPorchLength * 0.5));
            double pulseSyncLevel = syncIndex >= 0 && syncIndex < sampleCount
                ? filtered[syncIndex]
                : syncTipLevel;
            double pulseBlankLevel = porchIndex >= 0 && porchIndex < sampleCount
                ? filtered[porchIndex]
                : backPorchLevel;
            pulses[pulseCount++] = new VhsMeasuredSyncPulse(
                checked((int)Math.Round(subpixelFall, MidpointRounding.ToEven)),
                checked((int)Math.Round(calculatedLength, MidpointRounding.ToEven)),
                transition * 2.0,
                pulseSyncLevel,
                pulseBlankLevel);
        }

        return new VhsSyncDetectionResult(
            pulseCount == pulses.Length ? pulses : pulses[..pulseCount],
            syncTipLevel,
            backPorchLevel);
    }
}
