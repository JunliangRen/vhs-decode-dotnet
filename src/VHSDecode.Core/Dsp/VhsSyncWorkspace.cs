namespace VHSDecode.Core.Dsp;

internal sealed class VhsSyncWorkspace
{
    private double[] _filtered = [];
    private float[] _float32Filtered = [];
    private double[] _float32LevelValues = [];
    private double[] _partitioned = [];
    private double[] _candidateSyncLevels = [];
    private double[] _candidatePorchLevels = [];
    private double[] _statisticsScratch = [];
    private int[] _highHistogram = [];
    private int[] _middleHistograms = [];
    private int[] _gridSupportCounts = [];
    private bool[] _finalMask = [];
    private int[] _workerHistograms = [];
    private int[] _workerFlags = [];
    private List<int>[] _thresholdCrossingsByWorker = [];
    private int[] _thresholdCrossingOverflowFlags = [];

    public double[] EnsureFilteredLength(int length)
    {
        if (_filtered.Length < length)
        {
            _filtered = GC.AllocateUninitializedArray<double>(length);
        }

        return _filtered;
    }

    public float[] EnsureFloat32FilteredLength(int length)
    {
        if (_float32Filtered.Length < length)
        {
            _float32Filtered = GC.AllocateUninitializedArray<float>(length);
        }

        return _float32Filtered;
    }

    public double[] EnsureFloat32LevelValuesLength(int length)
    {
        if (_float32LevelValues.Length < length)
        {
            _float32LevelValues = GC.AllocateUninitializedArray<double>(length);
        }

        return _float32LevelValues;
    }

    public double[] EnsurePartitionedLength(int length)
    {
        if (_partitioned.Length < length)
        {
            _partitioned = GC.AllocateUninitializedArray<double>(length);
        }

        return _partitioned;
    }

    public double[] EnsureCandidateSyncLevels(int length)
    {
        if (_candidateSyncLevels.Length < length)
        {
            _candidateSyncLevels = GC.AllocateUninitializedArray<double>(length);
        }

        return _candidateSyncLevels;
    }

    public double[] EnsureCandidatePorchLevels(int length)
    {
        if (_candidatePorchLevels.Length < length)
        {
            _candidatePorchLevels = GC.AllocateUninitializedArray<double>(length);
        }

        return _candidatePorchLevels;
    }

    public double[] EnsureStatisticsScratch(int length)
    {
        if (_statisticsScratch.Length < length)
        {
            _statisticsScratch = GC.AllocateUninitializedArray<double>(length);
        }

        return _statisticsScratch;
    }

    public int[] EnsureGridSupportCounts(int length)
    {
        if (_gridSupportCounts.Length < length)
        {
            _gridSupportCounts = GC.AllocateUninitializedArray<int>(length);
        }

        return _gridSupportCounts;
    }

    public bool[] PrepareFinalMask(int length)
    {
        if (_finalMask.Length < length)
        {
            _finalMask = GC.AllocateUninitializedArray<bool>(length);
        }

        Array.Clear(_finalMask, 0, length);
        return _finalMask;
    }

    public int[] EnsureHighHistogram()
    {
        if (_highHistogram.Length < VhsSyncRadixHistogram.RadixHistogramWidth)
        {
            _highHistogram = GC.AllocateUninitializedArray<int>(VhsSyncRadixHistogram.RadixHistogramWidth);
        }

        return _highHistogram;
    }

    public int[] EnsureMiddleHistograms()
    {
        int length = VhsSyncRadixHistogram.RadixHistogramWidth * 2;
        if (_middleHistograms.Length < length)
        {
            _middleHistograms = GC.AllocateUninitializedArray<int>(length);
        }

        return _middleHistograms;
    }

    public int[] EnsureWorkerHistograms(
        int workerThreads,
        bool useCompactParallelRadix)
    {
        int length = checked(
            workerThreads
            * (useCompactParallelRadix
                ? VhsSyncRadixHistogram.MaximumParallelRadixHistogramLength
                : VhsSyncRadixHistogram.RadixHistogramWidth * 2));
        if (_workerHistograms.Length < length)
        {
            _workerHistograms = GC.AllocateUninitializedArray<int>(length);
        }

        return _workerHistograms;
    }

    public int[] EnsureWorkerFlags(int workerThreads)
    {
        if (_workerFlags.Length < workerThreads)
        {
            _workerFlags = GC.AllocateUninitializedArray<int>(workerThreads);
        }

        return _workerFlags;
    }

    public List<int>[] PrepareThresholdCrossingLists(
        int workerCount,
        int partitionCapacity)
    {
        if (_thresholdCrossingsByWorker.Length < workerCount)
        {
            Array.Resize(ref _thresholdCrossingsByWorker, workerCount);
        }

        for (int worker = 0; worker < workerCount; worker++)
        {
            List<int> crossings = _thresholdCrossingsByWorker[worker]
                ??= new List<int>(partitionCapacity);
            crossings.Clear();
            crossings.EnsureCapacity(partitionCapacity);
        }

        return _thresholdCrossingsByWorker;
    }

    public int[] PrepareThresholdCrossingOverflowFlags(int workerCount)
    {
        if (_thresholdCrossingOverflowFlags.Length < workerCount)
        {
            _thresholdCrossingOverflowFlags = new int[workerCount];
        }

        Array.Clear(_thresholdCrossingOverflowFlags, 0, workerCount);
        return _thresholdCrossingOverflowFlags;
    }
}
