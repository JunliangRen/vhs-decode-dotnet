using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class PreviewWindowLifecycleTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AbandonedWindowCannotPublishAndAnotherWaiterCanCancelWhileItDrains()
    {
        CancellationToken testToken = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldWindow = new PreviewSegmentWindow(0, [1], []);
        var newWindow = new PreviewSegmentWindow(0, [2], []);
        var provider = new ControlledProvider(async (call, _) =>
        {
            if (call == 1)
            {
                await release.Task.WaitAsync(Timeout, testToken);
                return oldWindow;
            }

            return newWindow;
        });
        await using var cache = new PreviewSegmentCache(provider, 1);
        using var firstToken = CancellationTokenSource.CreateLinkedTokenSource(testToken);
        Task<PreviewSegmentWindow> first = cache.GetWindowAsync(0, firstToken.Token);
        await firstToken.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        try
        {
            using var secondToken = CancellationTokenSource.CreateLinkedTokenSource(testToken);
            Task<PreviewSegmentWindow> second = cache.GetWindowAsync(0, secondToken.Token);
            await secondToken.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Timeout, testToken));
            Assert.Equal(1, provider.GenerationCount);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Same(newWindow, await cache.GetWindowAsync(0, testToken).WaitAsync(Timeout, testToken));
        Assert.Same(newWindow, await cache.GetWindowAsync(0, testToken));
        Assert.Equal(2, provider.GenerationCount);
    }

    [Fact]
    public async Task ConcurrentCacheDisposalDrainsTheProviderOnce()
    {
        CancellationToken testToken = TestContext.Current.CancellationToken;
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ControlledProvider(async (_, token) =>
        {
            using CancellationTokenRegistration notify = token.Register(() => canceled.TrySetResult());
            await release.Task.WaitAsync(Timeout, testToken);
            token.ThrowIfCancellationRequested();
            return new PreviewSegmentWindow(0, [], []);
        });
        await using var cache = new PreviewSegmentCache(provider, 1);
        Task<PreviewSegmentWindow> build = cache.GetWindowAsync(0, testToken);
        Task first = cache.DisposeAsync().AsTask();
        Task second = cache.DisposeAsync().AsTask();
        try
        {
            await canceled.Task.WaitAsync(Timeout, testToken);
            Assert.Same(first, second);
            Assert.False(first.IsCompleted);
            Assert.Equal(0, provider.DisposeCount);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => cache.GetWindowAsync(0, testToken));
        }
        finally
        {
            release.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => build);
        await Task.WhenAll(first, second).WaitAsync(Timeout, testToken);
        Assert.Equal(1, provider.DisposeCount);
    }

    [Fact]
    public async Task WindowBuildsReleaseTheirSourceOnlyAfterActiveAndQueuedWorkHasDrained()
    {
        CancellationToken testToken = TestContext.Current.CancellationToken;
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new DisposalProbe();
        var builds = new PreviewWindowBuilds(concurrency: 1, source);
        Task<int> active = builds.RunAsync(async token =>
        {
            using CancellationTokenRegistration registration = token.Register(() => canceled.TrySetResult());
            await release.Task.WaitAsync(Timeout, testToken);
            token.ThrowIfCancellationRequested();
            return 1;
        }, testToken);
        Task<int> queued = builds.RunAsync(_ => Task.FromResult(2), testToken);
        Task close = builds.DisposeAsync().AsTask();
        try
        {
            await canceled.Task.WaitAsync(Timeout, testToken);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(Timeout, testToken));
            Assert.False(close.IsCompleted);
            Assert.Equal(0, source.DisposeCount);
        }
        finally
        {
            release.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        await close.WaitAsync(Timeout, testToken);
        await builds.DisposeAsync();
        Assert.Equal(1, source.DisposeCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => builds.RunAsync(_ => Task.FromResult(3), testToken));
    }

    [Fact]
    public void WindowPlanKeepsTheSourceOriginAndUsesTheDecodeClockForTailWindows()
    {
        var timeline = new PreviewTimeline(5.25, 25.0, 1.0, 2);
        PreviewHlsWindowPlan start = PreviewHlsWindowPlan.Create(timeline, 0, 1.5, 20_000_000);
        PreviewHlsWindowPlan tail = PreviewHlsWindowPlan.Create(timeline, 2, 1.5, 20_000_000);

        Assert.Equal(new PreviewHlsWindowPlan(1.5, 30_000_000, 50, 58, 108), start);
        Assert.Equal(5.38, tail.DecodeStartSeconds, 10);
        Assert.Equal(110_000_000, tail.TargetSample);
        Assert.Equal(31, tail.OutputFrameCount);
        Assert.Equal(43, tail.RequestedDecodeFrames);
        Assert.Equal(77, tail.MaximumFields);
    }

    private sealed class ControlledProvider(Func<int, CancellationToken, Task<PreviewSegmentWindow>> generate)
        : IPreviewSegmentProvider
    {
        private int _calls;

        internal int GenerationCount => Volatile.Read(ref _calls);
        internal int DisposeCount { get; private set; }

        public PreviewMediaInfo MediaInfo => throw new NotSupportedException();
        public PreviewTimeline Timeline => throw new NotSupportedException();

        public Task<PreviewSegmentWindow> GenerateWindowAsync(int windowIndex, CancellationToken cancellationToken)
            => generate(Interlocked.Increment(ref _calls), cancellationToken);

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DisposalProbe : IDisposable
    {
        internal int DisposeCount { get; private set; }

        public void Dispose() => DisposeCount++;
    }
}
