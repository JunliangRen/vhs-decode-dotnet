namespace VHSDecode.Core.Tbc;

internal static class TbcLineResamplingSchedule
{
    internal const int ParallelSampleThreshold = 64 * 1024;
    private const int MinimumParallelSamplesPerWorker = 16 * 1024;

    internal static int GetCompactPrefixWorkerCount(int workerThreads, int lineCount, int compactLength)
    {
        int maximumUsefulWorkers = compactLength == 0
            ? 1
            : 1 + ((compactLength - 1) / MinimumParallelSamplesPerWorker);
        return Math.Min(Math.Min(workerThreads, lineCount), maximumUsefulWorkers);
    }
}
