using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace VHSDecode.Core.Decode;

internal sealed class TbcFieldOutputQueue : IDisposable
{
    internal sealed record WorkItem(
        TbcDecodedField? Field = null,
        TbcFieldOrderDecision? Decision = null,
        int ReportFieldsWrittenCount = 0,
        TaskCompletionSource? Completion = null,
        TbcPreparedFieldOutput? Prepared = null);

    private readonly BlockingCollection<WorkItem> _items = new(boundedCapacity: 1);
    private readonly Action<WorkItem> _write;
    private readonly TaskCompletionSource _workerCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ExceptionDispatchInfo? _failure;
    private bool _stopped;

    internal TbcFieldOutputQueue(Action<WorkItem> write)
    {
        _write = write;
        try
        {
            var worker = new Thread(Consume)
            {
                IsBackground = true,
                Name = "vhs-decode-payload-writer"
            };
            worker.Start();
        }
        catch
        {
            _items.Dispose();
            throw;
        }
    }

    internal void Enqueue(WorkItem work)
    {
        work.Field?.RetainOutputBuffers();
        bool added = false;
        try
        {
            while (!added)
            {
                ThrowIfFailed();
                try
                {
                    added = _items.TryAdd(work, millisecondsTimeout: 50);
                }
                catch (InvalidOperationException) when (Volatile.Read(ref _failure) is { } failure)
                {
                    failure.Throw();
                }
            }

            ThrowIfFailed();
        }
        finally
        {
            if (!added)
            {
                work.Field?.ReleaseOutputBuffers();
            }
        }
    }

    internal void ThrowIfFailed() => Volatile.Read(ref _failure)?.Throw();

    internal ExceptionDispatchInfo? Stop(out ExceptionDispatchInfo? interruption)
    {
        interruption = null;
        if (!_stopped)
        {
            // Stop is called only by the producer. It has no outstanding Enqueue.
            interruption = TbcOutputWorkerShutdown.Stop(_workerCompletion.Task, _items.CompleteAdding);
            _stopped = true;
        }

        return Volatile.Read(ref _failure);
    }

    public void Dispose()
    {
        _ = Stop(out ExceptionDispatchInfo? interruption);
        _items.Dispose();
        interruption?.Throw();
    }

    private void Consume()
    {
        TaskCompletionSource? activeCompletion = null;
        try
        {
            foreach (WorkItem work in _items.GetConsumingEnumerable())
            {
                activeCompletion = work.Completion;
                try
                {
                    _write(work);
                }
                finally
                {
                    work.Field?.ReleaseOutputBuffers();
                }

                activeCompletion?.TrySetResult();
                activeCompletion = null;
            }
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _failure, ExceptionDispatchInfo.Capture(exception));
            activeCompletion?.TrySetResult();
            try
            {
                _items.CompleteAdding();
            }
            catch (InvalidOperationException)
            {
                // Another shutdown path already completed the queue.
            }

            while (_items.TryTake(out WorkItem? abandoned))
            {
                abandoned.Field?.ReleaseOutputBuffers();
                abandoned.Completion?.TrySetResult();
            }
        }
        finally
        {
            _workerCompletion.SetResult();
        }
    }
}
