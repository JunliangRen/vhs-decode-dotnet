using System.Runtime.ExceptionServices;
using VHSDecode.Core.Decode;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RfLaserDiscWaveTests
{
    [Theory]
    [InlineData(7, 7, true, true, false, true, 1)]
    [InlineData(12, 6, true, true, false, false, 0)]
    [InlineData(64, 7, true, true, false, true, 1)]
    [InlineData(65, 7, true, true, false, false, 0)]
    [InlineData(12, 7, false, true, false, false, 1)]
    [InlineData(12, 7, true, false, false, false, 1)]
    [InlineData(12, 7, true, true, true, false, 1)]
    public void ExactMappedRfSixRequiresAnEligibleSeekableCpuWaveWithItsFirstMissSeeded(
        int blockCount,
        int missingBlockCount,
        bool canSeek,
        bool firstMissingBlockSeedSucceeded,
        bool hasDeferredCudaWork,
        bool expected,
        int expectedCanSeekChecks)
    {
        using var stream = new SeekProbeStream(canSeek);

        Assert.Equal(expected, RfBlockStreamDecoder.CanUseExactMappedRfSix(
            stream, blockCount, missingBlockCount, firstMissingBlockSeedSucceeded, hasDeferredCudaWork));
        Assert.Equal(expectedCanSeekChecks, stream.CanSeekChecks);
    }

    [Fact]
    public void HighPassAndCudaFailuresStayAheadOfWaveCancellation()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var highPassFailure = new InvalidOperationException("high-pass failed");
        var videoFailure = new IOException("CUDA video failed");
        ExceptionDispatchInfo capturedVideoFailure = ExceptionDispatchInfo.Capture(videoFailure);
        double[][] completed = [[3.0, 4.0]];

        Assert.Same(highPassFailure, Assert.Throws<InvalidOperationException>(() =>
            RfBlockStreamDecoder.FinishCudaVideoAndHighPass(
                Task.FromException<double[][]>(highPassFailure), null, capturedVideoFailure, cancel.Token)));
        Assert.Same(videoFailure, Assert.Throws<IOException>(() =>
            RfBlockStreamDecoder.FinishCudaVideoAndHighPass(null, completed, capturedVideoFailure, cancel.Token)));
        Assert.Equal(cancel.Token, Assert.Throws<OperationCanceledException>(() =>
            RfBlockStreamDecoder.FinishCudaVideoAndHighPass(
                Task.FromResult(completed), null, null, cancel.Token)).CancellationToken);

        Assert.Same(completed, RfBlockStreamDecoder.FinishCudaVideoAndHighPass(
            null, completed, null, CancellationToken.None));
    }

    [Fact]
    public void InterruptedCudaJoinWaitsForHighPassBeforeRethrowing()
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        var highPass = new TaskCompletionSource<double[][]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var waiting = new ManualResetEventSlim();
        using var returned = new ManualResetEventSlim();
        Exception? failure = null;
        var reader = new Thread(() =>
        {
            waiting.Set();
            try
            {
                _ = RfBlockStreamDecoder.FinishCudaVideoAndHighPass(
                    highPass.Task, null, null, cancellation);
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
            highPass.SetException(new IOException("high-pass failed after interruption"));
            Assert.True(reader.Join(TimeSpan.FromSeconds(5)));
        }

        Assert.IsType<ThreadInterruptedException>(failure);
    }

    private sealed class SeekProbeStream(bool canSeek) : MemoryStream
    {
        internal int CanSeekChecks { get; private set; }

        public override bool CanSeek
        {
            get
            {
                CanSeekChecks++;
                return canSeek;
            }
        }
    }
}
