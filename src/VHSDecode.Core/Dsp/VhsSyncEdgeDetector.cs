using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VHSDecode.Core.Dsp;

internal static class VhsSyncEdgeDetector
{
    private const int MaximumBufferedThresholdCrossingsPerWorker = 16_384;

    internal static (int[] Falls, int[] Rises) FindInitialEdgesParallel(
        double[] filtered,
        int sampleCount,
        double slicerLevel,
        double minimumWidth,
        double maximumWidth,
        int workerThreads,
        int initialCapacity)
    {
        int scanLimit = sampleCount - 1;
        int workerCount = Math.Min(workerThreads, scanLimit);
        int overlap = maximumWidth >= scanLimit - 2.0
            ? scanLimit
            : (int)Math.Ceiling(maximumWidth) + 2;
        var fallsByWorker = new List<int>[workerCount];
        var risesByWorker = new List<int>[workerCount];
        Parallel.For(
            0,
            workerCount,
            new ParallelOptions { MaxDegreeOfParallelism = workerCount },
            worker =>
            {
                int coreStart = (int)(((long)scanLimit * worker) / workerCount);
                int coreEnd = (int)(((long)scanLimit * (worker + 1)) / workerCount);
                int scanStart = Math.Max(0, coreStart - overlap);
                int scanEnd = (int)Math.Min(scanLimit, (long)coreEnd + overlap);
                int partitionCapacity = Math.Max(4, (initialCapacity / workerCount) + 2);
                var localFalls = new List<int>(partitionCapacity);
                var localRises = new List<int>(partitionCapacity);
                int fallingIndex = -1;
                for (int index = scanStart; index < scanEnd; index++)
                {
                    if (filtered[index] >= slicerLevel
                        && filtered[index + 1] < slicerLevel)
                    {
                        fallingIndex = index;
                    }
                    else if (fallingIndex != -1
                             && filtered[index] < slicerLevel
                             && filtered[index + 1] >= slicerLevel)
                    {
                        int width = index - fallingIndex;
                        if (fallingIndex >= coreStart
                            && fallingIndex < coreEnd
                            && minimumWidth < width
                            && width < maximumWidth)
                        {
                            localFalls.Add(fallingIndex);
                            localRises.Add(index);
                        }

                        fallingIndex = -1;
                    }
                }

                fallsByWorker[worker] = localFalls;
                risesByWorker[worker] = localRises;
            });

        int candidateCount = 0;
        for (int worker = 0; worker < workerCount; worker++)
        {
            candidateCount = checked(candidateCount + fallsByWorker[worker].Count);
        }

        var falls = new int[candidateCount];
        var rises = new int[candidateCount];
        int destination = 0;
        for (int worker = 0; worker < workerCount; worker++)
        {
            List<int> localFalls = fallsByWorker[worker];
            List<int> localRises = risesByWorker[worker];
            localFalls.CopyTo(falls, destination);
            localRises.CopyTo(rises, destination);
            destination += localFalls.Count;
        }

        return (falls, rises);
    }

    internal static (int[] Falls, int[] Rises) FindInitialEdgesParallelFloat32(
        float[] filtered,
        int sampleCount,
        double slicerLevel,
        double minimumWidth,
        double maximumWidth,
        int workerThreads,
        int initialCapacity)
    {
        int scanLimit = sampleCount - 1;
        int workerCount = Math.Min(workerThreads, scanLimit);
        int overlap = maximumWidth >= scanLimit - 2.0
            ? scanLimit
            : (int)Math.Ceiling(maximumWidth) + 2;
        float slicerThreshold = CeilingToFloatThreshold(slicerLevel);
        var fallsByWorker = new List<int>[workerCount];
        var risesByWorker = new List<int>[workerCount];
        Parallel.For(
            0,
            workerCount,
            new ParallelOptions { MaxDegreeOfParallelism = workerCount },
            worker =>
            {
                int coreStart = (int)(((long)scanLimit * worker) / workerCount);
                int coreEnd = (int)(((long)scanLimit * (worker + 1)) / workerCount);
                int scanStart = Math.Max(0, coreStart - overlap);
                int scanEnd = (int)Math.Min(scanLimit, (long)coreEnd + overlap);
                int partitionCapacity = Math.Max(4, (initialCapacity / workerCount) + 2);
                var localFalls = new List<int>(partitionCapacity);
                var localRises = new List<int>(partitionCapacity);
                int fallingIndex = -1;
                for (int index = scanStart; index < scanEnd; index++)
                {
                    if (filtered[index] >= slicerThreshold
                        && filtered[index + 1] < slicerThreshold)
                    {
                        fallingIndex = index;
                    }
                    else if (fallingIndex != -1
                             && filtered[index] < slicerThreshold
                             && filtered[index + 1] >= slicerThreshold)
                    {
                        int width = index - fallingIndex;
                        if (fallingIndex >= coreStart
                            && fallingIndex < coreEnd
                            && minimumWidth < width
                            && width < maximumWidth)
                        {
                            localFalls.Add(fallingIndex);
                            localRises.Add(index);
                        }

                        fallingIndex = -1;
                    }
                }

                fallsByWorker[worker] = localFalls;
                risesByWorker[worker] = localRises;
            });

        int candidateCount = 0;
        for (int worker = 0; worker < workerCount; worker++)
        {
            candidateCount = checked(candidateCount + fallsByWorker[worker].Count);
        }

        var falls = new int[candidateCount];
        var rises = new int[candidateCount];
        int destination = 0;
        for (int worker = 0; worker < workerCount; worker++)
        {
            List<int> localFalls = fallsByWorker[worker];
            List<int> localRises = risesByWorker[worker];
            localFalls.CopyTo(falls, destination);
            localRises.CopyTo(rises, destination);
            destination += localFalls.Count;
        }

        return (falls, rises);
    }

    internal static unsafe (int[] Falls, int[] Rises) FindInitialEdgesSequentialFloat32(
        ReadOnlySpan<float> filtered,
        double slicerLevel,
        double minimumWidth,
        double maximumWidth,
        int initialCapacity,
        bool allowAvx)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);
        var falls = new List<int>(initialCapacity);
        var rises = new List<int>(initialCapacity);
        int comparisonCount = Math.Max(0, filtered.Length - 1);
        float slicerThreshold = CeilingToFloatThreshold(slicerLevel);
        int fallingIndex = -1;
        int index = 0;
        if (allowAvx && Avx.IsSupported && comparisonCount >= 8)
        {
            fixed (float* filteredPointer = filtered)
            {
                Vector256<float> threshold = Vector256.Create(slicerThreshold);
                int vectorizedEnd = comparisonCount & ~7;
                for (; index < vectorizedEnd; index += 8)
                {
                    Vector256<float> current = Avx.LoadVector256(filteredPointer + index);
                    Vector256<float> next = Avx.LoadVector256(filteredPointer + index + 1);
                    int fallingMask = Avx.MoveMask(Avx.And(
                        Avx.Compare(
                            threshold,
                            current,
                            FloatComparisonMode.OrderedLessThanOrEqualNonSignaling),
                        Avx.Compare(
                            next,
                            threshold,
                            FloatComparisonMode.OrderedLessThanNonSignaling)));
                    int risingMask = Avx.MoveMask(Avx.And(
                        Avx.Compare(
                            current,
                            threshold,
                            FloatComparisonMode.OrderedLessThanNonSignaling),
                        Avx.Compare(
                            threshold,
                            next,
                            FloatComparisonMode.OrderedLessThanOrEqualNonSignaling)));
                    int crossingMask = fallingMask | risingMask;
                    while (crossingMask != 0)
                    {
                        int lane = BitOperations.TrailingZeroCount((uint)crossingMask);
                        int bit = 1 << lane;
                        int crossingIndex = index + lane;
                        if ((fallingMask & bit) != 0)
                        {
                            fallingIndex = crossingIndex;
                        }
                        else if (fallingIndex != -1)
                        {
                            int width = crossingIndex - fallingIndex;
                            if (minimumWidth < width && width < maximumWidth)
                            {
                                falls.Add(fallingIndex);
                                rises.Add(crossingIndex);
                            }

                            fallingIndex = -1;
                        }

                        crossingMask &= crossingMask - 1;
                    }
                }
            }
        }

        for (; index < comparisonCount; index++)
        {
            if (filtered[index] >= slicerThreshold
                && filtered[index + 1] < slicerThreshold)
            {
                fallingIndex = index;
            }
            else if (fallingIndex != -1
                     && filtered[index] < slicerThreshold
                     && filtered[index + 1] >= slicerThreshold)
            {
                int width = index - fallingIndex;
                if (minimumWidth < width && width < maximumWidth)
                {
                    falls.Add(fallingIndex);
                    rises.Add(index);
                }

                fallingIndex = -1;
            }
        }

        return (falls.ToArray(), rises.ToArray());
    }

    internal static (List<int>[] CrossingsByWorker, int WorkerCount, bool Overflowed)
        FindThresholdCrossingsParallel(
        double[] filtered,
        int sampleCount,
        double threshold,
        int workerThreads,
        int initialCapacity,
        VhsSyncWorkspace workspace)
    {
        int scanLimit = sampleCount - 1;
        int workerCount = Math.Min(workerThreads, scanLimit);
        int partitionCapacity = Math.Min(
            MaximumBufferedThresholdCrossingsPerWorker,
            Math.Max(
                8,
                checked((int)((((long)initialCapacity * 2) / workerCount) + 2))));
        List<int>[] crossingsByWorker = workspace.PrepareThresholdCrossingLists(
            workerCount,
            partitionCapacity);
        int[] overflowFlags = workspace.PrepareThresholdCrossingOverflowFlags(workerCount);
        Parallel.For(
            0,
            workerCount,
            new ParallelOptions { MaxDegreeOfParallelism = workerCount },
            worker =>
            {
                int start = (int)(((long)scanLimit * worker) / workerCount);
                int end = (int)(((long)scanLimit * (worker + 1)) / workerCount);
                List<int> crossings = crossingsByWorker[worker];
                if (!TryFillThresholdCrossingsPartition(
                    filtered,
                    start,
                    end,
                    threshold,
                    MaximumBufferedThresholdCrossingsPerWorker,
                    crossings))
                {
                    overflowFlags[worker] = 1;
                }
            });

        bool overflowed = Array.IndexOf(overflowFlags, 1, 0, workerCount) >= 0;
        return (crossingsByWorker, workerCount, overflowed);
    }

    internal static (List<int>[] CrossingsByWorker, int WorkerCount, bool Overflowed)
        FindThresholdCrossingsParallelFloat32(
        float[] filtered,
        int sampleCount,
        double threshold,
        int workerThreads,
        int initialCapacity,
        VhsSyncWorkspace workspace)
    {
        int scanLimit = sampleCount - 1;
        int workerCount = Math.Min(workerThreads, scanLimit);
        int partitionCapacity = Math.Min(
            MaximumBufferedThresholdCrossingsPerWorker,
            Math.Max(
                8,
                checked((int)((((long)initialCapacity * 2) / workerCount) + 2))));
        List<int>[] crossingsByWorker = workspace.PrepareThresholdCrossingLists(
            workerCount,
            partitionCapacity);
        int[] overflowFlags = workspace.PrepareThresholdCrossingOverflowFlags(workerCount);
        float thresholdBoundary = CeilingToFloatThreshold(threshold);
        Parallel.For(
            0,
            workerCount,
            new ParallelOptions { MaxDegreeOfParallelism = workerCount },
            worker =>
            {
                int start = (int)(((long)scanLimit * worker) / workerCount);
                int end = (int)(((long)scanLimit * (worker + 1)) / workerCount);
                List<int> crossings = crossingsByWorker[worker];
                if (!TryFillThresholdCrossingsPartitionFloat32(
                    filtered,
                    start,
                    end,
                    thresholdBoundary,
                    MaximumBufferedThresholdCrossingsPerWorker,
                    crossings))
                {
                    overflowFlags[worker] = 1;
                }
            });

        bool overflowed = Array.IndexOf(overflowFlags, 1, 0, workerCount) >= 0;
        return (crossingsByWorker, workerCount, overflowed);
    }

    internal static bool TryFillThresholdCrossingsPartition(
        double[] filtered,
        int start,
        int end,
        double threshold,
        int maximumCrossings,
        List<int> crossings)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumCrossings);
        for (int index = start; index < end; index++)
        {
            int crossing;
            if (filtered[index] >= threshold
                && filtered[index + 1] < threshold)
            {
                crossing = index;
            }
            else if (filtered[index] < threshold
                     && filtered[index + 1] >= threshold)
            {
                // Complements keep rising index zero distinct in the shared event list.
                crossing = ~index;
            }
            else
            {
                continue;
            }

            if (crossings.Count >= maximumCrossings)
            {
                return false;
            }

            crossings.Add(crossing);
        }

        return true;
    }

    internal static bool TryFillThresholdCrossingsPartitionFloat32(
        float[] filtered,
        int start,
        int end,
        float threshold,
        int maximumCrossings,
        List<int> crossings)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumCrossings);
        for (int index = start; index < end; index++)
        {
            int crossing;
            if (filtered[index] >= threshold
                && filtered[index + 1] < threshold)
            {
                crossing = index;
            }
            else if (filtered[index] < threshold
                     && filtered[index + 1] >= threshold)
            {
                crossing = ~index;
            }
            else
            {
                continue;
            }

            if (crossings.Count >= maximumCrossings)
            {
                return false;
            }

            crossings.Add(crossing);
        }

        return true;
    }

    internal static unsafe void FindPreciseEdgesOnValidGrid(
        ReadOnlySpan<double> filtered,
        double preciseMidpoint,
        int[] falls,
        bool[] finalMask,
        int amplitudeCount,
        double effectiveLineLength,
        double jitterTolerance,
        List<int> fallingEdges,
        List<int> risingEdges,
        bool allowAvx)
    {
        ArgumentNullException.ThrowIfNull(falls);
        ArgumentNullException.ThrowIfNull(finalMask);
        ArgumentNullException.ThrowIfNull(fallingEdges);
        ArgumentNullException.ThrowIfNull(risingEdges);
        if ((uint)amplitudeCount > (uint)falls.Length
            || (uint)amplitudeCount > (uint)finalMask.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(amplitudeCount));
        }

        int comparisonCount = Math.Max(0, filtered.Length - 1);
        int fallingIndex = -1;
        int index = 0;
        if (allowAvx && Avx.IsSupported && comparisonCount >= 4)
        {
            fixed (double* filteredPointer = filtered)
            {
                Vector256<double> midpoint = Vector256.Create(preciseMidpoint);
                int vectorizedEnd = comparisonCount & ~3;
                for (; index < vectorizedEnd; index += 4)
                {
                    Vector256<double> current = Avx.LoadVector256(
                        filteredPointer + index);
                    Vector256<double> next = Avx.LoadVector256(
                        filteredPointer + index + 1);
                    int fallingMask = Avx.MoveMask(Avx.And(
                        Avx.Compare(
                            midpoint,
                            current,
                            FloatComparisonMode.OrderedLessThanOrEqualNonSignaling),
                        Avx.Compare(
                            next,
                            midpoint,
                            FloatComparisonMode.OrderedLessThanNonSignaling)));
                    int risingMask = Avx.MoveMask(Avx.And(
                        Avx.Compare(
                            current,
                            midpoint,
                            FloatComparisonMode.OrderedLessThanNonSignaling),
                        Avx.Compare(
                            midpoint,
                            next,
                            FloatComparisonMode.OrderedLessThanOrEqualNonSignaling)));
                    int crossingMask = fallingMask | risingMask;
                    // Commit crossings in scalar index order so pulse state is identical.
                    while (crossingMask != 0)
                    {
                        int lane = BitOperations.TrailingZeroCount(
                            (uint)crossingMask);
                        int bit = 1 << lane;
                        int crossingIndex = index + lane;
                        if ((fallingMask & bit) != 0)
                        {
                            fallingIndex = crossingIndex;
                        }
                        else if (fallingIndex != -1)
                        {
                            if (IsOnValidGrid(
                                fallingIndex,
                                falls,
                                finalMask,
                                amplitudeCount,
                                effectiveLineLength,
                                jitterTolerance))
                            {
                                fallingEdges.Add(fallingIndex);
                                risingEdges.Add(crossingIndex);
                            }

                            fallingIndex = -1;
                        }

                        crossingMask &= crossingMask - 1;
                    }
                }
            }
        }

        for (; index < comparisonCount; index++)
        {
            if (filtered[index] >= preciseMidpoint
                && filtered[index + 1] < preciseMidpoint)
            {
                fallingIndex = index;
            }
            else if (fallingIndex != -1
                     && filtered[index] < preciseMidpoint
                     && filtered[index + 1] >= preciseMidpoint)
            {
                if (IsOnValidGrid(
                    fallingIndex,
                    falls,
                    finalMask,
                    amplitudeCount,
                    effectiveLineLength,
                    jitterTolerance))
                {
                    fallingEdges.Add(fallingIndex);
                    risingEdges.Add(index);
                }

                fallingIndex = -1;
            }
        }
    }

    internal static unsafe void FindPreciseEdgesOnValidGridFloat32(
        ReadOnlySpan<float> filtered,
        double preciseMidpoint,
        int[] falls,
        bool[] finalMask,
        int amplitudeCount,
        double effectiveLineLength,
        double jitterTolerance,
        List<int> fallingEdges,
        List<int> risingEdges,
        bool allowAvx)
    {
        ArgumentNullException.ThrowIfNull(falls);
        ArgumentNullException.ThrowIfNull(finalMask);
        ArgumentNullException.ThrowIfNull(fallingEdges);
        ArgumentNullException.ThrowIfNull(risingEdges);
        if ((uint)amplitudeCount > (uint)falls.Length
            || (uint)amplitudeCount > (uint)finalMask.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(amplitudeCount));
        }

        int comparisonCount = Math.Max(0, filtered.Length - 1);
        float midpointBoundary = CeilingToFloatThreshold(preciseMidpoint);
        int fallingIndex = -1;
        int index = 0;
        if (allowAvx && Avx.IsSupported && comparisonCount >= 8)
        {
            fixed (float* filteredPointer = filtered)
            {
                Vector256<float> midpoint = Vector256.Create(midpointBoundary);
                int vectorizedEnd = comparisonCount & ~7;
                for (; index < vectorizedEnd; index += 8)
                {
                    Vector256<float> current = Avx.LoadVector256(
                        filteredPointer + index);
                    Vector256<float> next = Avx.LoadVector256(
                        filteredPointer + index + 1);
                    int fallingMask = Avx.MoveMask(Avx.And(
                        Avx.Compare(
                            midpoint,
                            current,
                            FloatComparisonMode.OrderedLessThanOrEqualNonSignaling),
                        Avx.Compare(
                            next,
                            midpoint,
                            FloatComparisonMode.OrderedLessThanNonSignaling)));
                    int risingMask = Avx.MoveMask(Avx.And(
                        Avx.Compare(
                            current,
                            midpoint,
                            FloatComparisonMode.OrderedLessThanNonSignaling),
                        Avx.Compare(
                            midpoint,
                            next,
                            FloatComparisonMode.OrderedLessThanOrEqualNonSignaling)));
                    int crossingMask = fallingMask | risingMask;
                    while (crossingMask != 0)
                    {
                        int lane = BitOperations.TrailingZeroCount((uint)crossingMask);
                        int bit = 1 << lane;
                        int crossingIndex = index + lane;
                        if ((fallingMask & bit) != 0)
                        {
                            fallingIndex = crossingIndex;
                        }
                        else if (fallingIndex != -1)
                        {
                            if (IsOnValidGrid(
                                fallingIndex,
                                falls,
                                finalMask,
                                amplitudeCount,
                                effectiveLineLength,
                                jitterTolerance))
                            {
                                fallingEdges.Add(fallingIndex);
                                risingEdges.Add(crossingIndex);
                            }

                            fallingIndex = -1;
                        }

                        crossingMask &= crossingMask - 1;
                    }
                }
            }
        }

        for (; index < comparisonCount; index++)
        {
            if (filtered[index] >= midpointBoundary
                && filtered[index + 1] < midpointBoundary)
            {
                fallingIndex = index;
            }
            else if (fallingIndex != -1
                     && filtered[index] < midpointBoundary
                     && filtered[index + 1] >= midpointBoundary)
            {
                if (IsOnValidGrid(
                    fallingIndex,
                    falls,
                    finalMask,
                    amplitudeCount,
                    effectiveLineLength,
                    jitterTolerance))
                {
                    fallingEdges.Add(fallingIndex);
                    risingEdges.Add(index);
                }

                fallingIndex = -1;
            }
        }
    }

    private static float CeilingToFloatThreshold(double value)
    {
        // For a float sample f, comparing f against this boundary is equivalent
        // to first widening f to double and comparing it against value.
        float rounded = (float)value;
        if (float.IsNaN(rounded) || (double)rounded >= value)
        {
            return rounded;
        }

        return MathF.BitIncrement(rounded);
    }

    internal static bool TryAppendOrderedPreciseEdges(
        (List<int>[] CrossingsByWorker, int WorkerCount, bool Overflowed) scan,
        int[] candidateFalls,
        in VhsSyncFittedGrid grid,
        List<int> fallingEdges,
        List<int> risingEdges)
    {
        if (scan.Overflowed)
        {
            return false;
        }

        bool[] finalMask = grid.Selection;
        int candidateCount = grid.CandidateCount;
        double effectiveLineLength = grid.EffectiveLineLength;
        double jitterTolerance = grid.JitterTolerance;

        // A pulse can start in one worker range and end in the next.
        int fallingIndex = -1;
        for (int worker = 0; worker < scan.WorkerCount; worker++)
        {
            List<int> crossings = scan.CrossingsByWorker[worker];
            for (int index = 0; index < crossings.Count; index++)
            {
                int crossing = crossings[index];
                if (crossing >= 0)
                {
                    fallingIndex = crossing;
                }
                else if (fallingIndex != -1)
                {
                    if (IsOnValidGrid(
                        fallingIndex,
                        candidateFalls,
                        finalMask,
                        candidateCount,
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

        return true;
    }

    internal static bool IsOnValidGrid(
        int fallingIndex,
        int[] falls,
        bool[] finalMask,
        int amplitudeCount,
        double effectiveLineLength,
        double jitterTolerance)
    {
        for (int candidate = 0; candidate < amplitudeCount; candidate++)
        {
            if (!finalMask[candidate])
            {
                continue;
            }

            int delta = Math.Abs(fallingIndex - falls[candidate]);
            double remainder = delta % effectiveLineLength;
            if (remainder < jitterTolerance
                || remainder > effectiveLineLength - jitterTolerance)
            {
                return true;
            }
        }

        return false;
    }

    internal static void FillOrderedGridSupportCounts(
        ReadOnlySpan<int> falls,
        int count,
        double effectiveLineLength,
        double jitterTolerance,
        Span<int> supportCounts)
    {
        if ((uint)count > (uint)falls.Length
            || (uint)count > (uint)supportCounts.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        Span<int> counts = supportCounts[..count];
        counts.Fill(1);
        double upperTolerance = effectiveLineLength - jitterTolerance;
        for (int first = 0; first < count - 1; first++)
        {
            for (int second = first + 1; second < count; second++)
            {
                int delta = falls[second] - falls[first];
                double remainder = delta % effectiveLineLength;
                if (remainder < jitterTolerance
                    || remainder > upperTolerance)
                {
                    counts[first]++;
                    counts[second]++;
                }
            }
        }
    }
}
