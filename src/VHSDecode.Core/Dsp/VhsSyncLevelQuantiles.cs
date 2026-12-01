using System.Numerics;

namespace VHSDecode.Core.Dsp;

internal static class VhsSyncLevelQuantiles
{
    private const int PartitionSortThreshold = 32;

    internal static (double SyncTip, double Blanking) SelectLevelQuantilesRadix(
        ReadOnlySpan<double> values,
        double[] scratch,
        int[] highHistogram,
        int[] middleHistograms,
        int syncTarget,
        int blankingTarget)
        => SelectLevelQuantilesRadixCore(
            values,
            parallelValues: null,
            parallelValueCount: 0,
            scratch,
            highHistogram,
            middleHistograms,
            workerHistograms: null,
            workerFlags: null,
            syncTarget,
            blankingTarget,
            workerThreads: 1,
            useCompactParallelRadix: false);

    internal static (double SyncTip, double Blanking) SelectLevelQuantilesRadixParallel(
        double[] values,
        int valueCount,
        double[] scratch,
        int[] highHistogram,
        int[] middleHistograms,
        int[] workerHistograms,
        int[] workerFlags,
        int syncTarget,
        int blankingTarget,
        int workerThreads,
        bool useCompactParallelRadix = true)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(valueCount);
        if (valueCount > values.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(valueCount));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerThreads);
        return SelectLevelQuantilesRadixCore(
            values.AsSpan(0, valueCount),
            values,
            valueCount,
            scratch,
            highHistogram,
            middleHistograms,
            workerHistograms,
            workerFlags,
            syncTarget,
            blankingTarget,
            workerThreads,
            useCompactParallelRadix);
    }

    internal static (double SyncTip, double Blanking) SelectLevelQuantilesRadixFloat32(
        ReadOnlySpan<float> values,
        double[] widenedValues,
        double[] scratch,
        int[] highHistogram,
        int[] middleHistograms,
        int syncTarget,
        int blankingTarget)
    {
        ValidateFloat32QuantileArguments(
            values.Length,
            widenedValues,
            scratch,
            highHistogram,
            middleHistograms,
            syncTarget,
            blankingTarget);

        bool finiteNonZero = VhsSyncRadixHistogram.FillFirstHistogramSequentialFloat32(
            values,
            highHistogram);
        if (!finiteNonZero)
        {
            WidenFloat32(values, widenedValues);
            return SelectLevelQuantilesRadix(
                widenedValues.AsSpan(0, values.Length),
                scratch,
                highHistogram,
                middleHistograms,
                syncTarget,
                blankingTarget);
        }

        BucketSelection syncFirst = LocateBucket(
            highHistogram.AsSpan(0, VhsSyncRadixHistogram.ParallelRadixFirstWidth),
            syncTarget);
        BucketSelection blankingFirst = LocateBucket(
            highHistogram.AsSpan(0, VhsSyncRadixHistogram.ParallelRadixFirstWidth),
            blankingTarget);
        int secondHistogramOffset = syncFirst.Bucket == blankingFirst.Bucket
            ? 0
            : VhsSyncRadixHistogram.ParallelRadixSecondWidth;
        int secondHistogramLength = secondHistogramOffset + VhsSyncRadixHistogram.ParallelRadixSecondWidth;
        VhsSyncRadixHistogram.FillSecondHistogramsSequentialFloat32(
            values,
            middleHistograms,
            syncFirst.Bucket,
            blankingFirst.Bucket,
            secondHistogramOffset,
            secondHistogramLength);

        BucketSelection syncSecond = LocateBucket(
            middleHistograms.AsSpan(0, VhsSyncRadixHistogram.ParallelRadixSecondWidth),
            syncFirst.RankWithinBucket);
        BucketSelection blankingSecond = LocateBucket(
            middleHistograms.AsSpan(secondHistogramOffset, VhsSyncRadixHistogram.ParallelRadixSecondWidth),
            blankingFirst.RankWithinBucket);
        int syncSecondPrefix =
            (syncFirst.Bucket << 11) | syncSecond.Bucket;
        int blankingSecondPrefix =
            (blankingFirst.Bucket << 11) | blankingSecond.Bucket;
        int thirdHistogramOffset = syncSecondPrefix == blankingSecondPrefix
            ? 0
            : VhsSyncRadixHistogram.ParallelRadixThirdWidth;
        int thirdHistogramLength = thirdHistogramOffset + VhsSyncRadixHistogram.ParallelRadixThirdWidth;
        VhsSyncRadixHistogram.FillThirdHistogramsSequentialFloat32(
            values,
            highHistogram,
            syncSecondPrefix,
            blankingSecondPrefix,
            thirdHistogramOffset,
            thirdHistogramLength);

        BucketSelection syncThird = LocateBucket(
            highHistogram.AsSpan(0, VhsSyncRadixHistogram.ParallelRadixThirdWidth),
            syncSecond.RankWithinBucket);
        BucketSelection blankingThird = LocateBucket(
            highHistogram.AsSpan(thirdHistogramOffset, VhsSyncRadixHistogram.ParallelRadixThirdWidth),
            blankingSecond.RankWithinBucket);
        uint syncKey = ((uint)syncSecondPrefix << 10) | (uint)syncThird.Bucket;
        uint blankingKey =
            ((uint)blankingSecondPrefix << 10) | (uint)blankingThird.Bucket;
        return (
            VhsSyncRadixHistogram.SortableKeyToFloat32(syncKey),
            VhsSyncRadixHistogram.SortableKeyToFloat32(blankingKey));
    }

    internal static (double SyncTip, double Blanking) SelectLevelQuantilesRadixFloat32Parallel(
        float[] values,
        int valueCount,
        double[] widenedValues,
        double[] scratch,
        int[] firstAndThirdHistograms,
        int[] secondHistograms,
        int[] workerHistograms,
        int[] workerFlags,
        int syncTarget,
        int blankingTarget,
        int workerThreads,
        bool useCompactParallelRadix = true)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(valueCount);
        if (valueCount > values.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(valueCount));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerThreads);
        ValidateFloat32QuantileArguments(
            valueCount,
            widenedValues,
            scratch,
            firstAndThirdHistograms,
            secondHistograms,
            syncTarget,
            blankingTarget);
        ArgumentNullException.ThrowIfNull(workerHistograms);
        ArgumentNullException.ThrowIfNull(workerFlags);

        if (!useCompactParallelRadix)
        {
            WidenFloat32Parallel(
                values,
                widenedValues,
                valueCount,
                workerThreads);
            return SelectLevelQuantilesRadixParallel(
                widenedValues,
                valueCount,
                scratch,
                firstAndThirdHistograms,
                secondHistograms,
                workerHistograms,
                workerFlags,
                syncTarget,
                blankingTarget,
                workerThreads,
                useCompactParallelRadix: false);
        }

        bool finiteNonZero = VhsSyncRadixHistogram.FillParallelFirstHistogramFloat32(
            values,
            valueCount,
            firstAndThirdHistograms,
            workerHistograms,
            workerFlags,
            workerThreads);
        if (!finiteNonZero)
        {
            WidenFloat32Parallel(
                values,
                widenedValues,
                valueCount,
                workerThreads);
            return SelectLevelQuantilesRadixParallel(
                widenedValues,
                valueCount,
                scratch,
                firstAndThirdHistograms,
                secondHistograms,
                workerHistograms,
                workerFlags,
                syncTarget,
                blankingTarget,
                workerThreads,
                useCompactParallelRadix: true);
        }

        BucketSelection syncFirst = LocateBucket(
            firstAndThirdHistograms.AsSpan(0, VhsSyncRadixHistogram.ParallelRadixFirstWidth),
            syncTarget);
        BucketSelection blankingFirst = LocateBucket(
            firstAndThirdHistograms.AsSpan(0, VhsSyncRadixHistogram.ParallelRadixFirstWidth),
            blankingTarget);
        int secondHistogramOffset = syncFirst.Bucket == blankingFirst.Bucket
            ? 0
            : VhsSyncRadixHistogram.ParallelRadixSecondWidth;
        int secondHistogramLength = secondHistogramOffset + VhsSyncRadixHistogram.ParallelRadixSecondWidth;
        VhsSyncRadixHistogram.FillParallelChildHistogramsFloat32(
            values,
            valueCount,
            secondHistograms,
            workerHistograms,
            syncFirst.Bucket,
            blankingFirst.Bucket,
            secondHistogramOffset,
            secondHistogramLength,
            parentShift: VhsSyncRadixHistogram.ParallelRadixFirstShift,
            childShift: VhsSyncRadixHistogram.ParallelRadixSecondShift,
            childMask: VhsSyncRadixHistogram.ParallelRadixSecondWidth - 1,
            workerThreads);

        BucketSelection syncSecond = LocateBucket(
            secondHistograms.AsSpan(0, VhsSyncRadixHistogram.ParallelRadixSecondWidth),
            syncFirst.RankWithinBucket);
        BucketSelection blankingSecond = LocateBucket(
            secondHistograms.AsSpan(secondHistogramOffset, VhsSyncRadixHistogram.ParallelRadixSecondWidth),
            blankingFirst.RankWithinBucket);
        int syncSecondPrefix =
            (syncFirst.Bucket << 11) | syncSecond.Bucket;
        int blankingSecondPrefix =
            (blankingFirst.Bucket << 11) | blankingSecond.Bucket;
        int thirdHistogramOffset = syncSecondPrefix == blankingSecondPrefix
            ? 0
            : VhsSyncRadixHistogram.ParallelRadixThirdWidth;
        int thirdHistogramLength = thirdHistogramOffset + VhsSyncRadixHistogram.ParallelRadixThirdWidth;
        VhsSyncRadixHistogram.FillParallelChildHistogramsFloat32(
            values,
            valueCount,
            firstAndThirdHistograms,
            workerHistograms,
            syncSecondPrefix,
            blankingSecondPrefix,
            thirdHistogramOffset,
            thirdHistogramLength,
            parentShift: VhsSyncRadixHistogram.ParallelRadixSecondShift,
            childShift: 0,
            childMask: VhsSyncRadixHistogram.ParallelRadixThirdWidth - 1,
            workerThreads);

        BucketSelection syncThird = LocateBucket(
            firstAndThirdHistograms.AsSpan(0, VhsSyncRadixHistogram.ParallelRadixThirdWidth),
            syncSecond.RankWithinBucket);
        BucketSelection blankingThird = LocateBucket(
            firstAndThirdHistograms.AsSpan(thirdHistogramOffset, VhsSyncRadixHistogram.ParallelRadixThirdWidth),
            blankingSecond.RankWithinBucket);
        uint syncKey = ((uint)syncSecondPrefix << 10) | (uint)syncThird.Bucket;
        uint blankingKey =
            ((uint)blankingSecondPrefix << 10) | (uint)blankingThird.Bucket;
        return (
            VhsSyncRadixHistogram.SortableKeyToFloat32(syncKey),
            VhsSyncRadixHistogram.SortableKeyToFloat32(blankingKey));
    }

    private static void ValidateFloat32QuantileArguments(
        int valueCount,
        double[] widenedValues,
        double[] scratch,
        int[] highHistogram,
        int[] middleHistograms,
        int syncTarget,
        int blankingTarget)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(valueCount);
        ArgumentNullException.ThrowIfNull(widenedValues);
        ArgumentNullException.ThrowIfNull(scratch);
        ArgumentNullException.ThrowIfNull(highHistogram);
        ArgumentNullException.ThrowIfNull(middleHistograms);
        if ((uint)syncTarget >= (uint)valueCount
            || (uint)blankingTarget >= (uint)valueCount
            || syncTarget > blankingTarget)
        {
            throw new ArgumentOutOfRangeException(nameof(syncTarget));
        }

        if (widenedValues.Length < valueCount
            || scratch.Length < valueCount
            || highHistogram.Length < VhsSyncRadixHistogram.RadixHistogramWidth
            || middleHistograms.Length < VhsSyncRadixHistogram.RadixHistogramWidth * 2)
        {
            throw new ArgumentException("The float32 radix quantile workspaces are too small.");
        }
    }

    private static (double SyncTip, double Blanking) SelectLevelQuantilesRadixCore(
        ReadOnlySpan<double> values,
        double[]? parallelValues,
        int parallelValueCount,
        double[] scratch,
        int[] highHistogram,
        int[] middleHistograms,
        int[]? workerHistograms,
        int[]? workerFlags,
        int syncTarget,
        int blankingTarget,
        int workerThreads,
        bool useCompactParallelRadix)
    {
        if (values.IsEmpty)
        {
            throw new ArgumentException("At least one level sample is required.", nameof(values));
        }

        if ((uint)syncTarget >= (uint)values.Length
            || (uint)blankingTarget >= (uint)values.Length
            || syncTarget > blankingTarget)
        {
            throw new ArgumentOutOfRangeException(nameof(syncTarget));
        }

        if (scratch.Length < values.Length
            || highHistogram.Length < VhsSyncRadixHistogram.RadixHistogramWidth
            || middleHistograms.Length < VhsSyncRadixHistogram.RadixHistogramWidth * 2)
        {
            throw new ArgumentException("The radix quantile workspaces are too small.");
        }

        if (parallelValues is not null)
        {
            ArgumentNullException.ThrowIfNull(workerHistograms);
            ArgumentNullException.ThrowIfNull(workerFlags);

            return useCompactParallelRadix
                ? SelectLevelQuantilesRadixParallelThreeStage(
                    parallelValues,
                    parallelValueCount,
                    scratch,
                    highHistogram,
                    middleHistograms,
                    workerHistograms,
                    workerFlags,
                    syncTarget,
                    blankingTarget,
                    workerThreads)
                : SelectLevelQuantilesRadixParallelTwoStage(
                    parallelValues,
                    parallelValueCount,
                    scratch,
                    highHistogram,
                    middleHistograms,
                    workerHistograms,
                    workerFlags,
                    syncTarget,
                    blankingTarget,
                    workerThreads);
        }

        bool finiteNonZero = VhsSyncRadixHistogram.FillHighHistogramSequential(values, highHistogram);
        if (!finiteNonZero)
        {
            values.CopyTo(scratch);
            return SelectLevelQuantilesSequential(
                scratch,
                syncTarget,
                blankingTarget,
                values.Length);
        }

        BucketSelection syncHigh = LocateBucket(
            highHistogram.AsSpan(0, VhsSyncRadixHistogram.RadixHistogramWidth),
            syncTarget);
        BucketSelection blankingHigh = LocateBucket(
            highHistogram.AsSpan(0, VhsSyncRadixHistogram.RadixHistogramWidth),
            blankingTarget);

        int middleHistogramLength = syncHigh.Bucket == blankingHigh.Bucket
            ? VhsSyncRadixHistogram.RadixHistogramWidth
            : VhsSyncRadixHistogram.RadixHistogramWidth * 2;
        int blankingHistogramOffset = syncHigh.Bucket == blankingHigh.Bucket
            ? 0
            : VhsSyncRadixHistogram.RadixHistogramWidth;
        VhsSyncRadixHistogram.FillMiddleHistogramsSequential(
            values,
            middleHistograms,
            syncHigh.Bucket,
            blankingHigh.Bucket,
            blankingHistogramOffset,
            middleHistogramLength);

        BucketSelection syncMiddle = LocateBucket(
            middleHistograms.AsSpan(0, VhsSyncRadixHistogram.RadixHistogramWidth),
            syncHigh.RankWithinBucket);
        BucketSelection blankingMiddle = LocateBucket(
            middleHistograms.AsSpan(blankingHistogramOffset, VhsSyncRadixHistogram.RadixHistogramWidth),
            blankingHigh.RankWithinBucket);
        uint syncPrefix = ((uint)syncHigh.Bucket << 16) | (uint)syncMiddle.Bucket;
        uint blankingPrefix = ((uint)blankingHigh.Bucket << 16) | (uint)blankingMiddle.Bucket;

        return SelectLevelQuantilesFromPrefixes(
            values,
            scratch,
            syncPrefix,
            blankingPrefix,
            syncMiddle,
            blankingMiddle);
    }

    private static (double SyncTip, double Blanking) SelectLevelQuantilesRadixParallelThreeStage(
        double[] values,
        int valueCount,
        double[] scratch,
        int[] firstAndThirdHistograms,
        int[] secondHistograms,
        int[] workerHistograms,
        int[] workerFlags,
        int syncTarget,
        int blankingTarget,
        int workerThreads)
    {
        bool finiteNonZero = VhsSyncRadixHistogram.FillParallelFirstHistogram(
            values,
            valueCount,
            firstAndThirdHistograms,
            workerHistograms,
            workerFlags,
            workerThreads);
        if (!finiteNonZero)
        {
            values.AsSpan(0, valueCount).CopyTo(scratch);
            return SelectLevelQuantilesSequential(
                scratch,
                syncTarget,
                blankingTarget,
                valueCount);
        }

        BucketSelection syncFirst = LocateBucket(
            firstAndThirdHistograms.AsSpan(0, VhsSyncRadixHistogram.ParallelRadixFirstWidth),
            syncTarget);
        BucketSelection blankingFirst = LocateBucket(
            firstAndThirdHistograms.AsSpan(0, VhsSyncRadixHistogram.ParallelRadixFirstWidth),
            blankingTarget);

        int secondHistogramOffset = syncFirst.Bucket == blankingFirst.Bucket
            ? 0
            : VhsSyncRadixHistogram.ParallelRadixSecondWidth;
        int secondHistogramLength = secondHistogramOffset + VhsSyncRadixHistogram.ParallelRadixSecondWidth;
        VhsSyncRadixHistogram.FillParallelChildHistograms(
            values,
            valueCount,
            secondHistograms,
            workerHistograms,
            syncFirst.Bucket,
            blankingFirst.Bucket,
            secondHistogramOffset,
            secondHistogramLength,
            parentShift: VhsSyncRadixHistogram.ParallelRadixFirstShift,
            childShift: VhsSyncRadixHistogram.ParallelRadixSecondShift,
            childMask: VhsSyncRadixHistogram.ParallelRadixSecondWidth - 1,
            workerThreads);

        BucketSelection syncSecond = LocateBucket(
            secondHistograms.AsSpan(0, VhsSyncRadixHistogram.ParallelRadixSecondWidth),
            syncFirst.RankWithinBucket);
        BucketSelection blankingSecond = LocateBucket(
            secondHistograms.AsSpan(secondHistogramOffset, VhsSyncRadixHistogram.ParallelRadixSecondWidth),
            blankingFirst.RankWithinBucket);
        int syncSecondPrefix =
            (syncFirst.Bucket << 11) | syncSecond.Bucket;
        int blankingSecondPrefix =
            (blankingFirst.Bucket << 11) | blankingSecond.Bucket;

        int thirdHistogramOffset = syncSecondPrefix == blankingSecondPrefix
            ? 0
            : VhsSyncRadixHistogram.ParallelRadixThirdWidth;
        int thirdHistogramLength = thirdHistogramOffset + VhsSyncRadixHistogram.ParallelRadixThirdWidth;
        VhsSyncRadixHistogram.FillParallelChildHistograms(
            values,
            valueCount,
            firstAndThirdHistograms,
            workerHistograms,
            syncSecondPrefix,
            blankingSecondPrefix,
            thirdHistogramOffset,
            thirdHistogramLength,
            parentShift: VhsSyncRadixHistogram.ParallelRadixSecondShift,
            childShift: 0,
            childMask: VhsSyncRadixHistogram.ParallelRadixThirdWidth - 1,
            workerThreads);

        BucketSelection syncThird = LocateBucket(
            firstAndThirdHistograms.AsSpan(0, VhsSyncRadixHistogram.ParallelRadixThirdWidth),
            syncSecond.RankWithinBucket);
        BucketSelection blankingThird = LocateBucket(
            firstAndThirdHistograms.AsSpan(thirdHistogramOffset, VhsSyncRadixHistogram.ParallelRadixThirdWidth),
            blankingSecond.RankWithinBucket);
        uint syncPrefix = ((uint)syncSecondPrefix << 10) | (uint)syncThird.Bucket;
        uint blankingPrefix = ((uint)blankingSecondPrefix << 10) | (uint)blankingThird.Bucket;

        return SelectLevelQuantilesFromPrefixesParallel(
            values,
            valueCount,
            scratch,
            syncPrefix,
            blankingPrefix,
            syncThird,
            blankingThird,
            workerHistograms,
            thirdHistogramLength,
            workerThreads);
    }

    private static (double SyncTip, double Blanking) SelectLevelQuantilesRadixParallelTwoStage(
        double[] values,
        int valueCount,
        double[] scratch,
        int[] highHistogram,
        int[] middleHistograms,
        int[] workerHistograms,
        int[] workerFlags,
        int syncTarget,
        int blankingTarget,
        int workerThreads)
    {
        bool finiteNonZero = VhsSyncRadixHistogram.FillParallelHighHistogramTwoStage(
            values,
            valueCount,
            highHistogram,
            workerHistograms,
            workerFlags,
            workerThreads);
        if (!finiteNonZero)
        {
            values.AsSpan(0, valueCount).CopyTo(scratch);
            return SelectLevelQuantilesSequential(
                scratch,
                syncTarget,
                blankingTarget,
                valueCount);
        }

        BucketSelection syncHigh = LocateBucket(
            highHistogram.AsSpan(0, VhsSyncRadixHistogram.RadixHistogramWidth),
            syncTarget);
        BucketSelection blankingHigh = LocateBucket(
            highHistogram.AsSpan(0, VhsSyncRadixHistogram.RadixHistogramWidth),
            blankingTarget);

        int blankingHistogramOffset = syncHigh.Bucket == blankingHigh.Bucket
            ? 0
            : VhsSyncRadixHistogram.RadixHistogramWidth;
        int middleHistogramLength = blankingHistogramOffset + VhsSyncRadixHistogram.RadixHistogramWidth;
        VhsSyncRadixHistogram.FillParallelMiddleHistogramsTwoStage(
            values,
            valueCount,
            middleHistograms,
            workerHistograms,
            syncHigh.Bucket,
            blankingHigh.Bucket,
            blankingHistogramOffset,
            middleHistogramLength,
            workerThreads);

        BucketSelection syncMiddle = LocateBucket(
            middleHistograms.AsSpan(0, VhsSyncRadixHistogram.RadixHistogramWidth),
            syncHigh.RankWithinBucket);
        BucketSelection blankingMiddle = LocateBucket(
            middleHistograms.AsSpan(blankingHistogramOffset, VhsSyncRadixHistogram.RadixHistogramWidth),
            blankingHigh.RankWithinBucket);
        uint syncPrefix = ((uint)syncHigh.Bucket << 16) | (uint)syncMiddle.Bucket;
        uint blankingPrefix = ((uint)blankingHigh.Bucket << 16) | (uint)blankingMiddle.Bucket;

        return SelectLevelQuantilesFromPrefixes(
            values.AsSpan(0, valueCount),
            scratch,
            syncPrefix,
            blankingPrefix,
            syncMiddle,
            blankingMiddle);
    }

    private static (double SyncTip, double Blanking) SelectLevelQuantilesFromPrefixes(
        ReadOnlySpan<double> values,
        double[] scratch,
        uint syncPrefix,
        uint blankingPrefix,
        BucketSelection syncSelection,
        BucketSelection blankingSelection)
    {

        if (syncPrefix == blankingPrefix)
        {
            int write = 0;
            for (int index = 0; index < values.Length; index++)
            {
                double value = values[index];
                if (VhsSyncRadixHistogram.SortablePrefix(value) == syncPrefix)
                {
                    scratch[write++] = value;
                }
            }

            System.Diagnostics.Debug.Assert(write == syncSelection.Count);
            return SelectTwoInRange(
                scratch,
                left: 0,
                count: write,
                syncSelection.RankWithinBucket,
                blankingSelection.RankWithinBucket);
        }

        int syncWrite = 0;
        int blankingStart = syncSelection.Count;
        int blankingWrite = blankingStart;
        for (int index = 0; index < values.Length; index++)
        {
            double value = values[index];
            uint prefix = VhsSyncRadixHistogram.SortablePrefix(value);
            if (prefix == syncPrefix)
            {
                scratch[syncWrite++] = value;
            }
            else if (prefix == blankingPrefix)
            {
                scratch[blankingWrite++] = value;
            }
        }

        System.Diagnostics.Debug.Assert(syncWrite == syncSelection.Count);
        System.Diagnostics.Debug.Assert(blankingWrite - blankingStart == blankingSelection.Count);
        double syncTip = SelectKth(
            scratch,
            syncSelection.RankWithinBucket,
            left: 0,
            right: syncWrite - 1,
            out _,
            out _);
        int blankingTargetInScratch = blankingStart + blankingSelection.RankWithinBucket;
        double blanking = SelectKth(
            scratch,
            blankingTargetInScratch,
            left: blankingStart,
            right: blankingWrite - 1,
            out _,
            out _);
        return (syncTip, blanking);
    }

    private static (double SyncTip, double Blanking) SelectLevelQuantilesFromPrefixesParallel(
        double[] values,
        int valueCount,
        double[] scratch,
        uint syncPrefix,
        uint blankingPrefix,
        BucketSelection syncSelection,
        BucketSelection blankingSelection,
        int[] workerHistograms,
        int workerHistogramLength,
        int workerThreads)
    {
        int syncBucket = (int)(syncPrefix & (VhsSyncRadixHistogram.ParallelRadixThirdWidth - 1));
        int blankingBucket = (int)(blankingPrefix & (VhsSyncRadixHistogram.ParallelRadixThirdWidth - 1));
        if (syncPrefix != blankingPrefix
            && (syncPrefix >> 10) != (blankingPrefix >> 10))
        {
            blankingBucket += VhsSyncRadixHistogram.ParallelRadixThirdWidth;
        }

        int syncWrite = 0;
        int blankingWrite = syncPrefix == blankingPrefix
            ? 0
            : syncSelection.Count;
        for (int worker = 0; worker < workerThreads; worker++)
        {
            int workerOffset = worker * workerHistogramLength;
            int syncEntry = workerOffset + syncBucket;
            int syncCount = workerHistograms[syncEntry];
            workerHistograms[syncEntry] = syncWrite;
            syncWrite += syncCount;

            if (syncPrefix != blankingPrefix)
            {
                int blankingEntry = workerOffset + blankingBucket;
                int blankingCount = workerHistograms[blankingEntry];
                workerHistograms[blankingEntry] = blankingWrite;
                blankingWrite += blankingCount;
            }
        }

        System.Diagnostics.Debug.Assert(syncWrite == syncSelection.Count);
        System.Diagnostics.Debug.Assert(
            syncPrefix == blankingPrefix
                || blankingWrite - syncSelection.Count == blankingSelection.Count);
        Parallel.For(
            fromInclusive: 0,
            toExclusive: workerThreads,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = workerThreads
            },
            worker =>
            {
                int start = (int)(((long)valueCount * worker) / workerThreads);
                int end = (int)(((long)valueCount * (worker + 1)) / workerThreads);
                int workerOffset = worker * workerHistogramLength;
                int syncDestination = workerHistograms[workerOffset + syncBucket];
                int blankingDestination = syncPrefix == blankingPrefix
                    ? 0
                    : workerHistograms[workerOffset + blankingBucket];
                for (int index = start; index < end; index++)
                {
                    double value = values[index];
                    uint prefix = VhsSyncRadixHistogram.SortablePrefix(value);
                    if (prefix == syncPrefix)
                    {
                        scratch[syncDestination++] = value;
                    }
                    else if (prefix == blankingPrefix)
                    {
                        scratch[blankingDestination++] = value;
                    }
                }
            });

        if (syncPrefix == blankingPrefix)
        {
            return SelectTwoInRange(
                scratch,
                left: 0,
                count: syncWrite,
                syncSelection.RankWithinBucket,
                blankingSelection.RankWithinBucket);
        }

        double syncTip = SelectKth(
            scratch,
            syncSelection.RankWithinBucket,
            left: 0,
            right: syncWrite - 1,
            out _,
            out _);
        int blankingTargetInScratch =
            syncSelection.Count + blankingSelection.RankWithinBucket;
        double blanking = SelectKth(
            scratch,
            blankingTargetInScratch,
            left: syncSelection.Count,
            right: blankingWrite - 1,
            out _,
            out _);
        return (syncTip, blanking);
    }

    private static BucketSelection LocateBucket(ReadOnlySpan<int> histogram, int target)
    {
        int before = 0;
        for (int bucket = 0; bucket < histogram.Length; bucket++)
        {
            int count = histogram[bucket];
            if (target < before + count)
            {
                return new BucketSelection(bucket, target - before, count);
            }

            before += count;
        }

        throw new ArgumentOutOfRangeException(nameof(target));
    }

    internal static (double SyncTip, double Blanking) SelectLevelQuantiles(
        double[] values,
        int syncTarget,
        int blankingTarget,
        int count)
    {
        for (int index = 0; index < count; index++)
        {
            double value = values[index];
            if (!double.IsFinite(value) || value == 0.0)
            {
                return SelectLevelQuantilesSequential(
                    values,
                    syncTarget,
                    blankingTarget,
                    count);
            }
        }

        return SelectTwoInRange(
            values,
            left: 0,
            count,
            syncTarget,
            blankingTarget);
    }

    private static (double SyncTip, double Blanking) SelectTwoInRange(
        double[] values,
        int left,
        int count,
        int syncTargetWithinRange,
        int blankingTargetWithinRange)
    {
        int syncTarget = left + syncTargetWithinRange;
        int blankingTarget = left + blankingTargetWithinRange;
        double blanking = SelectKth(
            values,
            blankingTarget,
            left,
            right: left + count - 1,
            out int lowerBound,
            out _);
        double syncTip = syncTarget < lowerBound
            ? SelectKth(
                values,
                syncTarget,
                left,
                right: lowerBound - 1,
                out _,
                out _)
            : values[syncTarget];
        return (syncTip, blanking);
    }

    internal static (double SyncTip, double Blanking) SelectLevelQuantilesSequential(
        double[] values,
        int syncTarget,
        int blankingTarget,
        int count)
    {
        double syncTip = SelectKth(values, syncTarget, count);
        double blanking = SelectKth(values, blankingTarget, count);
        return (syncTip, blanking);
    }

    private static double SelectKth(double[] values, int target, int count)
        => SelectKth(
            values,
            target,
            left: 0,
            right: count - 1,
            out _,
            out _);

    private static double SelectKth(
        double[] values,
        int target,
        int left,
        int right,
        out int lowerBound,
        out int upperBound)
    {
        int depthLimit =
            2 * (BitOperations.Log2((uint)(right - left + 1)) + 1);
        while (left < right)
        {
            int length = right - left + 1;
            if (length <= PartitionSortThreshold || depthLimit-- == 0)
            {
                Array.Sort(values, left, length, NumpyDoubleComparer.Instance);
                lowerBound = target;
                upperBound = target;
                return values[target];
            }

            double pivot = MedianOfThree(
                values[left],
                values[left + (length / 2)],
                values[right]);
            int lower = left;
            int index = left;
            int upper = right;
            while (index <= upper)
            {
                int comparison = NumpyDoubleComparer.Instance.Compare(values[index], pivot);
                if (comparison < 0)
                {
                    (values[lower], values[index]) = (values[index], values[lower]);
                    lower++;
                    index++;
                }
                else if (comparison > 0)
                {
                    (values[index], values[upper]) = (values[upper], values[index]);
                    upper--;
                }
                else
                {
                    index++;
                }
            }

            if (target < lower)
            {
                right = lower - 1;
            }
            else if (target > upper)
            {
                left = upper + 1;
            }
            else
            {
                lowerBound = lower;
                upperBound = upper;
                return values[target];
            }
        }

        lowerBound = left;
        upperBound = right;
        return values[target];
    }

    private static double MedianOfThree(double first, double second, double third)
    {
        if (NumpyDoubleComparer.Instance.Compare(first, second) > 0)
        {
            (first, second) = (second, first);
        }

        if (NumpyDoubleComparer.Instance.Compare(second, third) > 0)
        {
            (second, third) = (third, second);
        }

        if (NumpyDoubleComparer.Instance.Compare(first, second) > 0)
        {
            (first, second) = (second, first);
        }

        return second;
    }

    private readonly record struct BucketSelection(
        int Bucket,
        int RankWithinBucket,
        int Count);

    private static void WidenFloat32Parallel(
        float[] values,
        double[] output,
        int length,
        int workerThreads)
    {
        int workerCount = Math.Min(workerThreads, length);
        Parallel.For(
            fromInclusive: 0,
            toExclusive: workerCount,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = workerCount
            },
            worker =>
            {
                int start = (int)(((long)length * worker) / workerCount);
                int end = (int)(((long)length * (worker + 1)) / workerCount);
                for (int index = start; index < end; index++)
                {
                    output[index] = values[index];
                }
            });
    }

    private static void WidenFloat32(
        ReadOnlySpan<float> values,
        double[] output)
    {
        if (output.Length < values.Length)
        {
            throw new ArgumentException(
                "The float32 level workspace is too small.",
                nameof(output));
        }

        for (int index = 0; index < values.Length; index++)
        {
            output[index] = values[index];
        }
    }
}
