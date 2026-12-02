using System.Collections.Concurrent;
using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

[Collection(RfBlockCacheConcurrencyCollection.Name)]
public sealed class ParallelWithDrainTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InterruptionWindow = TimeSpan.FromMilliseconds(150);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedJoinKeepsCallerStorageActiveUntilTheWorkerLeaves(bool invokePair)
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        using var callerFinishing = new ManualResetEventSlim();
        using var siblingStarted = new ManualResetEventSlim();
        using var releaseSibling = new ManualResetEventSlim();
        using var returned = new ManualResetEventSlim();
        bool callerScopeReleased = false;
        bool siblingSawLiveStorage = false;
        Exception? failure = null;
        Thread? caller = null;

        void BorrowStorage()
        {
            if (ReferenceEquals(Thread.CurrentThread, caller))
            {
                if (!siblingStarted.Wait(WaitLimit, cancellation))
                {
                    throw new TimeoutException("The second worker did not start.");
                }

                callerFinishing.Set();
                return;
            }

            siblingStarted.Set();
            if (!releaseSibling.Wait(WaitLimit, cancellation))
            {
                throw new TimeoutException("The second worker was not released.");
            }

            // The resampling stages need fixed pointers or pooled plans to stay
            // valid here. Observe scope lifetime without dereferencing a pointer.
            siblingSawLiveStorage = !Volatile.Read(ref callerScopeReleased);
        }

        caller = new Thread(() =>
        {
            try
            {
                var options = new ParallelOptions { MaxDegreeOfParallelism = 2 };
                if (invokePair)
                {
                    ParallelWithDrain.Invoke(options, BorrowStorage, BorrowStorage);
                }
                else
                {
                    ParallelWithDrain.ForEach(
                        Partitioner.Create(0, 2, rangeSize: 1), options, _ => BorrowStorage());
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Volatile.Write(ref callerScopeReleased, true);
                returned.Set();
            }
        }) { IsBackground = true };

        caller.Start();
        try
        {
            Assert.True(callerFinishing.Wait(WaitLimit, cancellation));
            RfForegroundInterruptionTests.InterruptWhileWaiting(caller);
            Assert.False(returned.Wait(InterruptionWindow, cancellation));
            caller.Interrupt();
            Assert.False(returned.Wait(InterruptionWindow, cancellation));
            Assert.False(Volatile.Read(ref callerScopeReleased));
        }
        finally
        {
            releaseSibling.Set();
            Assert.True(caller.Join(WaitLimit));
        }

        Assert.IsType<ThreadInterruptedException>(failure);
        Assert.True(siblingSawLiveStorage);
    }
}
