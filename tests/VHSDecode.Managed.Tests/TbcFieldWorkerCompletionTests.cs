using System.Runtime.ExceptionServices;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcFieldWorkerCompletionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void InterruptedReaderKeepsWaitingUntilWorkerReleasesBuffers(bool checkResult, bool faultWorker)
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        var worker = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var waiting = new ManualResetEventSlim();
        using var returned = new ManualResetEventSlim();
        Exception? failure = null;
        var reader = new Thread(() =>
        {
            waiting.Set();
            try
            {
                if (checkResult)
                {
                    _ = TbcFieldWorkerCompletion.Await(worker.Task);
                }
                else
                {
                    TbcFieldWorkerCompletion.Drain(worker.Task);
                }
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                returned.Set();
            }
        }) { IsBackground = true };

        reader.Start();
        try
        {
            Assert.True(waiting.Wait(TimeSpan.FromSeconds(5), cancellation));
            Assert.True(SpinWait.SpinUntil(
                () => (reader.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(5)));
            reader.Interrupt();
            Assert.False(returned.Wait(TimeSpan.FromMilliseconds(100), cancellation));
        }
        finally
        {
            if (faultWorker)
            {
                worker.SetException(new InvalidOperationException("later worker failure"));
            }
            else
            {
                worker.SetResult(42);
            }

            Assert.True(reader.Join(TimeSpan.FromSeconds(5)));
        }

        if (checkResult)
        {
            Assert.IsType<ThreadInterruptedException>(failure);
        }
        else
        {
            Assert.Null(failure);
        }
    }

    [Fact]
    public void UninterruptedAwaitPropagatesOriginalWorkerFailure()
    {
        var failure = new InvalidOperationException("renderer failed");
        Task<int> worker = Task.FromException<int>(failure);

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => TbcFieldWorkerCompletion.Await(worker)));
        TbcFieldWorkerCompletion.Drain(worker);
    }

    [Fact]
    public void DiscardedVhsSlotCompletesOnceAndCannotBeReadAgain()
    {
        var failure = new InvalidOperationException("discarded render failed");
        int completions = 0;
        var pending = new PendingVhsField(100, 2.5, () =>
        {
            completions++;
            throw failure;
        });
        var lookahead = new TbcVhsFieldLookahead();
        var slot = TbcVhsFieldLookahead.ReadSlot.Pending(99, pending, diagnostics: null);
        lookahead.Set(slot);
        Assert.True(slot.TryEstimateNextBegin(out long nextBegin));
        Assert.Equal(103, nextBegin);

        lookahead.Dispose();
        lookahead.Dispose();

        Assert.Equal(1, completions);
        Assert.Null(lookahead.Take());
        Assert.False(slot.TryEstimateNextBegin(out _));
        Assert.Throws<InvalidOperationException>(slot.Complete);
    }

    [Fact]
    public void LaserDiscTailPublishesCapturedDiagnosticsBeforePreservingReadFailure()
    {
        List<(string Level, string Message)> published = [];
        var failure = new InvalidOperationException("next field read failed");
        var result = new TbcLaserDiscTailRead(
            null,
            ExceptionDispatchInfo.Capture(failure),
            [((level, message) => published.Add((level, message)), "warning", "read retry")]);

        Assert.Empty(published);
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(result.Complete));
        Assert.Equal([("warning", "read retry")], published);
    }

    [Fact]
    public void CancelledCvbsPrefetchDrainsAnInFlightProducerBeforeDisposalReturns()
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        using var sourceCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using DecodeSession session = DecodeSessionFactory.Create(
            new CommandLineParser().Parse(CliSpecs.Cvbs, ["--pal", "input.s16", "output"]));
        using var input = new MemoryStream();
        using var producerStarted = new ManualResetEventSlim();
        using var releaseProducer = new ManualResetEventSlim();
        using var producerReturned = new ManualResetEventSlim();
        using var prefetch = new TbcCvbsFieldPrefetch();
        TbcDecodedField? ReadField(
            DecodeSession _, Stream __, long begin, int readLength, int fieldNumber,
            int? writtenCount, bool retainChroma, bool overlapLaserDisc)
        {
            producerStarted.Set();
            releaseProducer.Wait(cancellation);
            producerReturned.Set();
            return null;
        }

        prefetch.Start(ReadField, sourceCancellation.Token, session, input, 12, 34, 2, 1);
        var dispose = new Thread(prefetch.Dispose) { IsBackground = true };
        try
        {
            Assert.True(producerStarted.Wait(TimeSpan.FromSeconds(5), cancellation));
            sourceCancellation.Cancel();
            dispose.Start();
            Assert.True(SpinWait.SpinUntil(
                () => (dispose.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(5)));
            Assert.False(producerReturned.IsSet);
        }
        finally
        {
            releaseProducer.Set();
            if ((dispose.ThreadState & ThreadState.Unstarted) == 0)
            {
                Assert.True(dispose.Join(TimeSpan.FromSeconds(5)));
            }
        }

        Assert.True(producerReturned.IsSet);
        Assert.Null(prefetch.Take());
    }

    [Fact]
    public void CvbsPrefetchRejectsDuplicateBeforeStartingAnotherProducer()
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        using DecodeSession session = DecodeSessionFactory.Create(
            new CommandLineParser().Parse(CliSpecs.Cvbs, ["--pal", "input.s16", "output"]));
        using var input = new MemoryStream();
        using var producerStarted = new ManualResetEventSlim();
        using var releaseProducer = new ManualResetEventSlim();
        using var prefetch = new TbcCvbsFieldPrefetch();
        int producers = 0;
        TbcDecodedField? ReadField(
            DecodeSession _, Stream __, long begin, int readLength, int fieldNumber,
            int? writtenCount, bool retainChroma, bool overlapLaserDisc)
        {
            Interlocked.Increment(ref producers);
            producerStarted.Set();
            releaseProducer.Wait(cancellation);
            return null;
        }

        prefetch.Start(ReadField, cancellation, session, input, 12, 34, 2, 1);
        try
        {
            Assert.True(producerStarted.Wait(TimeSpan.FromSeconds(5), cancellation));
            Assert.Throws<InvalidOperationException>(() =>
                prefetch.Start(ReadField, cancellation, session, input, 13, 34, 3, 2));
        }
        finally
        {
            releaseProducer.Set();
            prefetch.Dispose();
        }

        Assert.Equal(1, producers);
        Assert.Null(prefetch.Take());
    }
}
