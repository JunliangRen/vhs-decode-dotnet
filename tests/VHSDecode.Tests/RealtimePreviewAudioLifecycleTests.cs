using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RealtimePreviewAudioLifecycleTests
{
    [Theory]
    [InlineData(PreviewAudioTrack.VhsHiFi, 20_000_000, 1)]
    [InlineData(PreviewAudioTrack.VhsHiFi, 40_000_000, 4)]
    [InlineData(PreviewAudioTrack.LaserDiscAnalog, 20_000_000, 2)]
    [InlineData(PreviewAudioTrack.LaserDiscAnalog, 40_000_000, 2)]
    public void AudioSinkFailureReturnsToCallerAndSessionCanBeReused(
        PreviewAudioTrack track, int rate, int threads)
    {
        PreviewFrameTests.RequireNativeRealtime();
        int caller = Environment.CurrentManagedThreadId;
        int callbacks = 0;
        var failure = new InvalidOperationException("Audio sink stopped");
        bool fail = true;
        using var session = CreateSession(track, rate, threads, block =>
        {
            Assert.Equal(caller, Environment.CurrentManagedThreadId);
            Assert.True(block.Frames > 0);
            callbacks++;
            if (fail)
                throw failure;
        });

        var rf = new short[2 * RealtimePreviewSession.BlockSamples + 1];
        CancellationToken token = TestContext.Current.CancellationToken;
        var received = Assert.Throws<InvalidOperationException>(() => session.Process(rf, 0, token));
        Assert.Same(failure, received);
        Assert.Equal(1, callbacks);

        session.Reset();
        fail = false;
        session.Process(rf, 1, token);
        Assert.True(callbacks > 1);
        session.Finish();
        Assert.False(session.LockStatus.AudioLocked);
    }

    [Theory]
    [InlineData(PreviewAudioTrack.VhsHiFi, 40_000_000, 4)]
    [InlineData(PreviewAudioTrack.LaserDiscAnalog, 20_000_000, 2)]
    public void AudioSinkCancellationStopsFurtherCallbacks(
        PreviewAudioTrack track, int rate, int threads)
    {
        PreviewFrameTests.RequireNativeRealtime();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int caller = Environment.CurrentManagedThreadId;
        int callbacks = 0;
        bool cancel = true;
        using var session = CreateSession(track, rate, threads, _ =>
        {
            Assert.Equal(caller, Environment.CurrentManagedThreadId);
            callbacks++;
            if (cancel)
                cancellation.Cancel();
        });

        var rf = new short[2 * RealtimePreviewSession.BlockSamples + 1];
        var received = Assert.ThrowsAny<OperationCanceledException>(() => session.Process(rf, 0, cancellation.Token));
        Assert.Equal(cancellation.Token, received.CancellationToken);
        Assert.Equal(1, callbacks);

        session.Reset();
        cancel = false;
        session.Process(rf, 1, TestContext.Current.CancellationToken);
        Assert.True(callbacks > 1);
    }

    private static RealtimePreviewSession CreateSession(PreviewAudioTrack track, int rate, int threads,
        Action<PreviewAudioBlock> audioSink)
    {
        bool vhs = track == PreviewAudioTrack.VhsHiFi;
        var options = new RealtimePreviewOptions(
            vhs ? PreviewSourceFormat.Vhs : PreviewSourceFormat.LaserDisc, PreviewVideoStandard.Ntsc, rate)
        {
            AudioTrack = track,
            DecodeThreads = threads
        };
        return new RealtimePreviewSession(options,
            vhs ? null : static _ => Assert.Fail("Unmodulated RF unexpectedly produced a video field"), audioSink);
    }
}
