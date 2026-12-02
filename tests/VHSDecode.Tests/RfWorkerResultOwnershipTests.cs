using VHSDecode.Core.Decode;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RfWorkerResultOwnershipTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InterruptionWindow = TimeSpan.FromMilliseconds(150);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedWaitRetainsSuccessfulWorkerResultForCleanup(bool failWorker)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var worker = new TaskCompletionSource<CountedLease?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = new CountedLease();
        using var returned = new ManualResetEventSlim();
        Exception? failure = null;
        CountedLease? ownedResult = null;
        var caller = new Thread(() =>
        {
            try
            {
                TbcFieldWorkerCompletion.Await(worker.Task, out ownedResult);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                ownedResult?.Dispose();
                returned.Set();
            }
        }) { IsBackground = true };

        caller.Start();
        try
        {
            RfForegroundInterruptionTests.InterruptWhileWaiting(caller);
            Assert.False(returned.Wait(InterruptionWindow, cancellationToken));
            Assert.Equal(0, lease.DisposeCount);
        }
        finally
        {
            if (failWorker)
            {
                worker.SetException(new IOException("worker failed after the caller was interrupted"));
            }
            else
            {
                worker.SetResult(lease);
            }

            Assert.True(caller.Join(WaitLimit));
        }

        Assert.IsType<ThreadInterruptedException>(failure);
        if (failWorker)
        {
            Assert.Null(ownedResult);
            Assert.Equal(0, lease.DisposeCount);
        }
        else
        {
            Assert.Same(lease, ownedResult);
            Assert.Equal(1, lease.DisposeCount);
        }
    }

    private sealed class CountedLease : IDisposable
    {
        public int DisposeCount { get; private set; }

        public void Dispose() => DisposeCount++;
    }
}
