using System.Runtime.ExceptionServices;

namespace VHSDecode.Core.Decode;

internal static class LaserDiscLineRanges
{
    internal static void Run(int count, Action<int, int> process)
    {
        const int rangeCount = 4;
        var failures = new ExceptionDispatchInfo?[rangeCount];
        var workers = new Task[rangeCount - 1];
        ExceptionDispatchInfo? dispatchFailure = null;
        ExceptionDispatchInfo? joinFailure = null;
        int queued = 0;
        try
        {
            for (int range = 1; range < rangeCount; range++)
            {
                int ordinal = range;
                workers[queued] = Task.Run(() => ProcessRange(ordinal));
                queued++;
            }

            ProcessRange(0);
        }
        catch (Exception error)
        {
            dispatchFailure = ExceptionDispatchInfo.Capture(error);
        }

        // Keep the borrowed field arrays live until every queued range ends,
        // even if the caller was interrupted while waiting for one of them.
        for (int index = 0; index < queued; index++)
        {
            Task worker = workers[index];
            while (true)
            {
                try
                {
                    worker.GetAwaiter().GetResult();
                    break;
                }
                catch (ThreadInterruptedException error) when (!worker.IsCompleted)
                {
                    joinFailure ??= ExceptionDispatchInfo.Capture(error);
                }
                catch (Exception error)
                {
                    joinFailure ??= ExceptionDispatchInfo.Capture(error);
                    break;
                }
            }
        }

        dispatchFailure?.Throw();
        joinFailure?.Throw();
        foreach (ExceptionDispatchInfo? failure in failures)
        {
            failure?.Throw();
        }

        void ProcessRange(int range)
        {
            try
            {
                process(count * range / rangeCount, count * (range + 1) / rangeCount);
            }
            catch (Exception error)
            {
                failures[range] = ExceptionDispatchInfo.Capture(error);
            }
        }
    }
}
