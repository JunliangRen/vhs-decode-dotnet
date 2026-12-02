namespace VHSDecode.Core.Decode;

// The reader owns the operation. Only the producer reads the stream and only the
// foreground reader may harvest slots or transfer their buffers to the cache.
internal sealed class RfBlockPrefetcher(
    RfBlockDecodePipeline pipeline,
    RfDecodedBlockCache cache,
    int blockLength,
    int blockStride,
    int capacity,
    int workerLimit)
{
    private PrefetchOperation? _operation;
    private int _cancellationCount;

    internal bool HasActiveOperation => _operation is not null;

    internal int CancellationCount => Volatile.Read(ref _cancellationCount);

    internal int CompletedBlockCount
    {
        get
        {
            int count = 0;
            if (Volatile.Read(ref _operation) is { } operation)
            {
                foreach (PrefetchSlot slot in operation.Slots)
                {
                    if (slot.HasAvailableBlock)
                    {
                        count++;
                    }
                }
            }

            return count;
        }
    }

    internal void Start(Stream stream, long lastBlock)
    {
        if (capacity == 0 || lastBlock == long.MaxValue)
        {
            return;
        }

        CompleteIfReady();
        if (_operation is not null)
        {
            return;
        }

        int availableSlots = capacity - cache.PrefetchedCount;
        if (availableSlots <= 0)
        {
            return;
        }

        var slots = new PrefetchSlot[availableSlots];
        int count = 0;
        for (long candidate = lastBlock + 1; count < availableSlots; candidate++)
        {
            if (!cache.Contains(candidate))
            {
                slots[count++] = new PrefetchSlot(candidate);
            }

            if (candidate == long.MaxValue)
            {
                break;
            }
        }

        if (count == 0)
        {
            return;
        }

        if (count != slots.Length)
        {
            Array.Resize(ref slots, count);
        }

        var operation = new PrefetchOperation(slots, Math.Min(count, workerLimit));
        try
        {
            operation.Producer = Task.Run(() => Produce(stream, operation));
            _operation = operation;
        }
        catch
        {
            operation.Dispose();
            throw;
        }
    }

    internal bool TryTake(long block, out RfPipelineBlock decoded)
    {
        if (_operation is { } operation)
        {
            foreach (PrefetchSlot slot in operation.Slots)
            {
                if (slot.Block != block || slot.Harvested)
                {
                    continue;
                }

                RfPipelineBlock? result;
                try
                {
                    result = slot.Completion.Task.GetAwaiter().GetResult();
                }
                catch
                {
                    Cancel();
                    throw;
                }

                slot.Harvested = true;
                if (result is not null)
                {
                    decoded = result;
                    return true;
                }

                // A short or failed speculative read leaves the direct reader to retry.
                Finish(operation, cancel: false);
                break;
            }
        }

        decoded = null!;
        return false;
    }

    internal void CompleteIfReady()
    {
        if (_operation is { Producer.IsCompleted: true } operation)
        {
            Finish(operation, cancel: false);
        }
    }

    internal void Cancel()
    {
        if (_operation is { } operation)
        {
            Finish(operation, cancel: true);
        }
    }

    private void Finish(PrefetchOperation operation, bool cancel)
    {
        _operation = null;
        try
        {
            if (cancel)
            {
                try
                {
                    operation.Cancellation.Cancel();
                }
                catch
                {
                    TbcFieldWorkerCompletion.Drain(operation.Producer);
                    throw;
                }

                Interlocked.Increment(ref _cancellationCount);
            }

            try
            {
                TbcFieldWorkerCompletion.Await(operation.Producer);
                if (!cancel)
                {
                    foreach (PrefetchSlot slot in operation.Slots)
                    {
                        if (slot.TakeAvailableBlock() is { } decoded)
                        {
                            cache.StorePrefetched(slot.Block, decoded);
                        }
                    }
                }
            }
            catch (Exception exception) when (
                cancel && exception is not OutOfMemoryException and not AccessViolationException)
            {
                // A speculative failure must not fail the direct read that replaces it.
            }
        }
        finally
        {
            foreach (PrefetchSlot slot in operation.Slots)
            {
                if (slot.TakeAvailableBlock() is { } decoded)
                {
                    pipeline.ReleaseStreamBlock(decoded);
                }
            }

            operation.Dispose();
        }
    }

    private void Produce(Stream stream, PrefetchOperation operation)
    {
        CancellationToken token = operation.Cancellation.Token;
        var workers = new List<Task>(operation.Slots.Length);
        Exception? failure = null;
        try
        {
            foreach (PrefetchSlot slot in operation.Slots)
            {
                token.ThrowIfCancellationRequested();
                operation.WorkerSlots.Wait(token);

                double[]? input;
                try
                {
                    input = pipeline.LoadStreamBlockInput(
                        stream, checked(slot.Block * blockStride), blockLength, parallelDecode: true);
                }
                catch (Exception exception) when (
                    exception is not OutOfMemoryException and not AccessViolationException)
                {
                    input = null;
                }

                if (input is null)
                {
                    operation.WorkerSlots.Release();
                    break;
                }

                Task worker;
                try
                {
                    worker = Task.Run(() => Decode(operation, slot, input, token));
                }
                catch
                {
                    pipeline.ReturnStreamBlockInput(input, parallelDecode: true);
                    operation.WorkerSlots.Release();
                    throw;
                }

                workers.Add(worker);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            try
            {
                TbcFieldWorkerCompletion.Await(Task.WhenAll(workers));
            }
            catch (Exception exception)
            {
                failure ??= exception;
                throw;
            }
            finally
            {
                operation.CompleteUnscheduledSlots(token, failure);
            }
        }
    }

    private void Decode(PrefetchOperation operation, PrefetchSlot slot, double[] input, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            slot.Completion.SetResult(pipeline.DecodePreparedStreamBlock(input, reportDiagnostics: false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            slot.Completion.SetCanceled(token);
        }
        catch (Exception exception)
        {
            slot.Completion.SetException(exception);
            throw;
        }
        finally
        {
            pipeline.ReturnStreamBlockInput(input, parallelDecode: true);
            operation.WorkerSlots.Release();
        }
    }

    private sealed class PrefetchOperation(PrefetchSlot[] slots, int workerCount) : IDisposable
    {
        internal PrefetchSlot[] Slots { get; } = slots;
        internal SemaphoreSlim WorkerSlots { get; } = new(workerCount, workerCount);
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task Producer { get; set; } = Task.CompletedTask;

        internal void CompleteUnscheduledSlots(CancellationToken token, Exception? failure)
        {
            // All scheduled workers have joined. The remaining slots follow the first
            // unavailable input, or the cancellation/failure that stopped production.
            foreach (PrefetchSlot slot in Slots)
            {
                if (slot.Completion.Task.IsCompleted)
                {
                    continue;
                }

                if (token.IsCancellationRequested)
                {
                    slot.Completion.SetCanceled(token);
                }
                else if (failure is not null)
                {
                    slot.Completion.SetException(failure);
                }
                else
                {
                    slot.Completion.SetResult(null);
                }
            }
        }

        public void Dispose()
        {
            foreach (PrefetchSlot slot in Slots)
            {
                if (slot.Completion.Task.IsFaulted)
                {
                    _ = slot.Completion.Task.Exception;
                }
            }

            WorkerSlots.Dispose();
            Cancellation.Dispose();
        }
    }

    private sealed class PrefetchSlot(long block)
    {
        internal long Block { get; } = block;
        internal TaskCompletionSource<RfPipelineBlock?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Harvested { get; set; }

        internal bool HasAvailableBlock =>
            !Harvested && Completion.Task.IsCompletedSuccessfully && Completion.Task.Result is not null;

        internal RfPipelineBlock? TakeAvailableBlock()
        {
            if (!HasAvailableBlock)
            {
                return null;
            }

            Harvested = true;
            return Completion.Task.Result;
        }
    }
}
