using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class VhsInverseCompanionInterruptionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void InterruptDoesNotReleaseAcceptedInverseBeforeWorkerCompletes(bool disposeScheduler, bool failWork)
    {
        using var scheduler = new VhsInverseCompanionScheduler(workerCount: 1);
        using var workEntered = new ManualResetEventSlim();
        using var releaseWork = new ManualResetEventSlim();
        var workFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(scheduler.TryQueue(() =>
        {
            workEntered.Set();
            try
            {
                if (!releaseWork.Wait(Timeout))
                {
                    throw new TimeoutException("The test did not release the companion.");
                }

                if (failWork)
                {
                    throw new InvalidOperationException("Companion failed after the caller was interrupted.");
                }
            }
            finally
            {
                workFinished.TrySetResult();
            }
        }, out VhsInverseCompanionWorkItem accepted));
        using var item = accepted;
        var outcome = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiter = new Thread(() =>
        {
            Exception? failure = Record.Exception(() =>
            {
                if (disposeScheduler)
                {
                    scheduler.Dispose();
                }
                else
                {
                    item.Wait();
                }
            });

            outcome.SetResult(failure);
        })
        {
            IsBackground = true
        };

        bool started = false;
        Exception? workFailure = null;
        try
        {
            Assert.True(workEntered.Wait(Timeout));
            waiter.Start();
            started = true;
            Assert.True(SpinWait.SpinUntil(
                () => (waiter.ThreadState & ThreadState.WaitSleepJoin) != 0,
                Timeout));
            waiter.Interrupt();
            Assert.False(outcome.Task.Wait(TimeSpan.FromMilliseconds(150)));
            Assert.False(workFinished.Task.IsCompleted);
        }
        finally
        {
            releaseWork.Set();
            try
            {
                if (started)
                {
                    Assert.True(waiter.Join(Timeout));
                }
            }
            finally
            {
                // Keep the worker's signal alive even when the tested wait
                // returns too early and the preceding assertion fails.
                workFailure = Record.Exception(item.Wait);
            }
        }

        Assert.IsType<ThreadInterruptedException>(outcome.Task.GetAwaiter().GetResult());
        Assert.True(workFinished.Task.IsCompleted);
        if (failWork)
        {
            Assert.IsType<InvalidOperationException>(workFailure);
        }
        else
        {
            Assert.Null(workFailure);
        }
    }
}
