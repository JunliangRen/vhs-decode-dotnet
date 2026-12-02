using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace VHSDecode.Core.Dsp;

internal sealed class VhsInverseCompanionScheduler : IDisposable
{
    private readonly BlockingCollection<VhsInverseCompanionWorkItem> _queue;
    private readonly TaskCompletionSource _workersFinished = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private int _remainingWorkers;
    private int _disposed;

    internal VhsInverseCompanionScheduler(int workerCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerCount);
        WorkerCount = workerCount;
        _queue = new BlockingCollection<VhsInverseCompanionWorkItem>(
            boundedCapacity: checked(workerCount * 2));
        _remainingWorkers = workerCount;
        int startedWorkers = 0;
        try
        {
            for (int i = 0; i < workerCount; i++)
            {
                var worker = new Thread(ProcessQueue)
                {
                    IsBackground = true,
                    Name = $"VHS inverse companion {i + 1}"
                };
                worker.Start();
                startedWorkers++;
            }
        }
        catch
        {
            // Reserve one completion per worker before startup. Only workers
            // that successfully started can signal from their queue loop.
            SignalWorkersFinished(workerCount - startedWorkers);
            ExceptionDispatchInfo? ignoredInterruption = null;
            CloseQueue(ref ignoredInterruption);
            WaitForCompletion(_workersFinished.Task, ref ignoredInterruption);
            _queue.Dispose();
            throw;
        }
    }

    internal int WorkerCount { get; }

    internal static VhsInverseCompanionScheduler? TryCreate(
        int workerCount)
    {
        try
        {
            return new VhsInverseCompanionScheduler(workerCount);
        }
        catch (Exception exception) when (
            exception is not OutOfMemoryException
                and not AccessViolationException)
        {
            // Optional concurrency must not change decode startup behavior.
            return null;
        }
    }

    internal bool TryQueue(
        Action action,
        out VhsInverseCompanionWorkItem workItem)
    {
        ArgumentNullException.ThrowIfNull(action);
        var candidate = new VhsInverseCompanionWorkItem(action);
        try
        {
            if (Volatile.Read(ref _disposed) == 0
                && _queue.TryAdd(candidate))
            {
                workItem = candidate;
                return true;
            }
        }
        catch (InvalidOperationException)
        {
            // Disposal completed or disposed the bounded queue between the state check and add.
        }

        candidate.Dispose();
        workItem = null!;
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ExceptionDispatchInfo? interruption = null;
        CloseQueue(ref interruption);
        WaitForCompletion(_workersFinished.Task, ref interruption);
        _queue.Dispose();
        interruption?.Throw();
    }

    private void CloseQueue(ref ExceptionDispatchInfo? interruption)
    {
        // CompleteAdding must wake the consumers even if the disposing thread
        // is interrupted while it waits. Never run it inline on that caller.
        var closed = new TaskCompletionSource<ExceptionDispatchInfo?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void CompleteAdding()
        {
            try
            {
                _queue.CompleteAdding();
                closed.SetResult(null);
            }
            catch (Exception exception)
            {
                closed.SetResult(ExceptionDispatchInfo.Capture(exception));
            }
        }

        // A pool caller may itself be occupying the last available pool thread.
        if (Thread.CurrentThread.IsThreadPoolThread
            || !ThreadPool.UnsafeQueueUserWorkItem(static close => close(), (Action)CompleteAdding, preferLocal: false))
        {
            new Thread(CompleteAdding) { IsBackground = true }.Start();
        }

        WaitForCompletion(closed.Task, ref interruption);
        closed.Task.GetAwaiter().GetResult()?.Throw();
    }

    private static void WaitForCompletion(Task completion, ref ExceptionDispatchInfo? interruption)
    {
        while (true)
        {
            try
            {
                completion.GetAwaiter().GetResult();
                return;
            }
            catch (ThreadInterruptedException exception)
            {
                interruption ??= ExceptionDispatchInfo.Capture(exception);
            }
        }
    }

    private void ProcessQueue()
    {
        try
        {
            foreach (VhsInverseCompanionWorkItem workItem in _queue.GetConsumingEnumerable())
            {
                workItem.Execute();
            }
        }
        finally
        {
            // Queue iteration and every accepted transform have ended. No
            // worker may touch the queue or FFT plans after this signal.
            SignalWorkersFinished(1);
        }
    }

    private void SignalWorkersFinished(int count)
    {
        if (Interlocked.Add(ref _remainingWorkers, -count) == 0)
        {
            _workersFinished.SetResult();
        }
    }
}

internal sealed class VhsInverseCompanionWorkItem : IDisposable
{
    private readonly ManualResetEventSlim _completion = new(
        initialState: false,
        spinCount: 0);
    private Action? _action;
    private int _setCompleted;
    private ExceptionDispatchInfo? _failure;

    internal VhsInverseCompanionWorkItem(Action action)
    {
        _action = action;
    }

    internal void Execute()
    {
        try
        {
            Interlocked.Exchange(ref _action, null)?.Invoke();
        }
        catch (Exception exception)
        {
            _failure = ExceptionDispatchInfo.Capture(exception);
        }
        finally
        {
            _completion.Set();
            Volatile.Write(ref _setCompleted, 1);
        }
    }

    internal void Wait()
    {
        ExceptionDispatchInfo? interruption = null;
        while (true)
        {
            try
            {
                _completion.Wait();
                SpinWait spinner = default;
                while (Volatile.Read(ref _setCompleted) == 0)
                {
                    spinner.SpinOnce();
                }

                break;
            }
            catch (ThreadInterruptedException exception)
            {
                // The inverse and its completion signal still borrow the workspace.
                interruption ??= ExceptionDispatchInfo.Capture(exception);
            }
        }

        interruption?.Throw();
        _failure?.Throw();
    }

    public void Dispose()
        => _completion.Dispose();
}
