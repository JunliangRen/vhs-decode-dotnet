namespace VHSDecode.Preview;

internal sealed class PreviewWindowBuilds(int concurrency, IDisposable? source = null) : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _slots = new(concurrency, concurrency);
    private readonly CancellationTokenSource _shutdown = new();
    private int _accepted;
    private TaskCompletionSource? _drained;
    private Task? _close;

    internal bool IsClosing
    {
        get
        {
            lock (_gate)
            {
                return _close is not null;
            }
        }
    }

    internal async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> build, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_close is not null, this);
            _accepted++;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
            await _slots.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                return await build(linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _slots.Release();
            }
        }
        finally
        {
            lock (_gate)
            {
                if (--_accepted == 0)
                {
                    _drained?.TrySetResult();
                }
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        Task drain;
        lock (_gate)
        {
            if (_close is not null)
            {
                return new ValueTask(_close);
            }

            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _close = completion.Task;
            if (_accepted != 0)
            {
                _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            drain = _drained?.Task ?? Task.CompletedTask;
        }

        _ = FinishAsync(drain, completion);
        return new ValueTask(completion.Task);
    }

    private async Task FinishAsync(Task drain, TaskCompletionSource completion)
    {
        try
        {
            try
            {
                await _shutdown.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                await drain.ConfigureAwait(false);
                _slots.Dispose();
                _shutdown.Dispose();
                source?.Dispose();
            }

            completion.SetResult();
        }
        catch (Exception exception)
        {
            completion.SetException(exception);
        }
    }
}
