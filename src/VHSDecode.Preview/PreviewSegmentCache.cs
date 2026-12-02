namespace VHSDecode.Preview;

public sealed class PreviewSegmentCache : IAsyncDisposable
{
    private readonly IPreviewSegmentProvider _provider;
    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly Dictionary<int, CacheEntry> _entries = [];
    private readonly Dictionary<int, PendingWindow> _pending = [];
    private readonly LinkedList<int> _lru = [];
    private Task? _close;

    public PreviewSegmentCache(IPreviewSegmentProvider provider, int capacity)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _capacity = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
    }

    public async Task<PreviewSegmentWindow> GetWindowAsync(
        int windowIndex,
        CancellationToken cancellationToken = default)
    {
        while (true)
        {
            PendingWindow entry;
            bool start = false;
            bool abandoned;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_close is not null, this);
                if (_entries.TryGetValue(windowIndex, out CacheEntry? cached))
                {
                    _lru.Remove(cached.Node);
                    _lru.AddFirst(cached.Node);
                    return cached.Window;
                }

                if (!_pending.TryGetValue(windowIndex, out entry!))
                {
                    entry = new PendingWindow();
                    _pending.Add(windowIndex, entry);
                    start = true;
                }

                abandoned = entry.Abandoned;
                if (!abandoned)
                {
                    entry.Waiters++;
                }
            }

            if (start)
            {
                _ = GenerateAsync(windowIndex, entry);
            }

            if (abandoned)
            {
                try
                {
                    await entry.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // The abandoned result cannot be used. Retry once the producer drains.
                }

                cancellationToken.ThrowIfCancellationRequested();
                continue;
            }

            try
            {
                return await entry.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ReleaseWaiter(windowIndex, entry);
            }
        }
    }

    private async Task GenerateAsync(int windowIndex, PendingWindow entry)
    {
        PreviewSegmentWindow? window = null;
        Exception? failure = null;
        try
        {
            window = await _provider.GenerateWindowAsync(windowIndex, entry.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            await entry.RetireAsync().ConfigureAwait(false);
        }

        lock (_gate)
        {
            if (_close is null && !entry.Abandoned && failure is null)
            {
                Store(windowIndex, window!);
            }

            // Publish before removing the slot, so close also drains request delivery.
            if (failure is OperationCanceledException canceled)
            {
                entry.Completion.SetCanceled(canceled.CancellationToken);
            }
            else if (failure is not null)
            {
                entry.Completion.SetException(failure);
                // The producer may have failed after its last waiter disconnected.
                _ = entry.Task.Exception;
            }
            else
            {
                entry.Completion.SetResult(window!);
            }

            _pending.Remove(windowIndex);
        }
    }

    private void Store(int windowIndex, PreviewSegmentWindow window)
    {
        _entries.Add(windowIndex, new CacheEntry(window, _lru.AddFirst(windowIndex)));
        if (_entries.Count > _capacity)
        {
            LinkedListNode<int> oldest = _lru.Last!;
            _lru.RemoveLast();
            _entries.Remove(oldest.Value);
        }
    }

    private void ReleaseWaiter(int windowIndex, PendingWindow entry)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(windowIndex, out PendingWindow? current)
                || !ReferenceEquals(current, entry)
                || --entry.Waiters != 0)
            {
                return;
            }

            entry.Abandoned = true;
        }

        entry.Cancel();
    }

    public ValueTask DisposeAsync()
    {
        PendingWindow[] pending;
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_close is not null)
            {
                return new ValueTask(_close);
            }

            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _close = completion.Task;
            pending = [.. _pending.Values];
            _entries.Clear();
            _lru.Clear();
        }

        _ = FinishAsync(pending, completion);
        return new ValueTask(completion.Task);
    }

    private async Task FinishAsync(PendingWindow[] pending, TaskCompletionSource completion)
    {
        foreach (PendingWindow entry in pending)
        {
            entry.Cancel();
        }

        try
        {
            await Task.WhenAll(pending.Select(entry => entry.Task)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Generation failures are reported to callers. Disposal only drains them.
        }

        try
        {
            await _provider.DisposeAsync().ConfigureAwait(false);
            completion.SetResult();
        }
        catch (Exception exception)
        {
            completion.SetException(exception);
        }
    }

    private sealed record CacheEntry(PreviewSegmentWindow Window, LinkedListNode<int> Node);

    private sealed class PendingWindow
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cancellation = new();
        private Task? _cancel;
        private bool _retired;

        internal TaskCompletionSource<PreviewSegmentWindow> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task<PreviewSegmentWindow> Task => Completion.Task;
        internal CancellationToken Token => _cancellation.Token;
        internal int Waiters { get; set; }
        internal bool Abandoned { get; set; }

        internal void Cancel()
        {
            lock (_gate)
            {
                if (!_retired)
                {
                    _cancel ??= _cancellation.CancelAsync();
                }
            }
        }

        internal async ValueTask RetireAsync()
        {
            Task? cancel;
            lock (_gate)
            {
                _retired = true;
                cancel = _cancel;
            }

            try
            {
                if (cancel is not null)
                {
                    await cancel.ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // Provider cancellation callbacks cannot retain an abandoned window.
            }
            finally
            {
                _cancellation.Dispose();
            }
        }
    }
}
