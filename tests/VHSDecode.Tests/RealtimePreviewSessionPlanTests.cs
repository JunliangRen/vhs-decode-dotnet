using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RealtimePreviewSessionPlanTests
{
    [Theory]
    [InlineData(PreviewSourceFormat.Vhs, PreviewVideoStandard.Ntsc, BetamaxVideoProfile.Standard, PreviewAudioTrack.None, 0)]
    [InlineData(PreviewSourceFormat.Betamax, PreviewVideoStandard.Ntsc, BetamaxVideoProfile.Standard, PreviewAudioTrack.None, 1)]
    [InlineData(PreviewSourceFormat.Betamax, PreviewVideoStandard.Ntsc, BetamaxVideoProfile.Standard, PreviewAudioTrack.BetamaxHiFi, 2)]
    [InlineData(PreviewSourceFormat.LaserDisc, PreviewVideoStandard.Ntsc, BetamaxVideoProfile.Standard, PreviewAudioTrack.LaserDiscDts, 3)]
    [InlineData(PreviewSourceFormat.SVhs, PreviewVideoStandard.Pal, BetamaxVideoProfile.Standard, PreviewAudioTrack.None, 4)]
    [InlineData(PreviewSourceFormat.Betamax, PreviewVideoStandard.Ntsc, BetamaxVideoProfile.SuperBeta, PreviewAudioTrack.None, 5)]
    [InlineData(PreviewSourceFormat.Betamax, PreviewVideoStandard.Ntsc, BetamaxVideoProfile.SuperBetaHiFi, PreviewAudioTrack.BetamaxHiFi, 6)]
    [InlineData(PreviewSourceFormat.SecamVhs, PreviewVideoStandard.Secam, BetamaxVideoProfile.Standard, PreviewAudioTrack.None, 7)]
    [InlineData(PreviewSourceFormat.MesecamVhs, PreviewVideoStandard.Pal, BetamaxVideoProfile.Standard, PreviewAudioTrack.None, 8)]
    [InlineData(PreviewSourceFormat.Betamax, PreviewVideoStandard.Ntsc, BetamaxVideoProfile.EdBeta, PreviewAudioTrack.BetamaxHiFi, 9)]
    [InlineData(PreviewSourceFormat.LaserDisc, PreviewVideoStandard.Pal, BetamaxVideoProfile.Standard, PreviewAudioTrack.LaserDiscDigitalPcm, 10)]
    public void SessionPlanPreservesNativeSourceNumbers(PreviewSourceFormat source, PreviewVideoStandard standard,
        BetamaxVideoProfile profile, PreviewAudioTrack track, int wireSource)
    {
        var options = new RealtimePreviewOptions(source, standard, 20_000_000)
        {
            BetamaxProfile = profile,
            AudioTrack = track
        };

        RealtimePreviewSessionPlan plan = RealtimePreviewSessionPlan.Resolve(options);

        Assert.Equal(wireSource, (int)plan.NativeSource);
        Assert.False(plan.IsCvbs);
        Assert.True(plan.HasVideo);
        Assert.Equal(track != PreviewAudioTrack.None, plan.HasAudio);
    }

    [Theory]
    [InlineData(20_000_000, 33L, 33L)]
    [InlineData(40_000_000, 51L, 50L)]
    public void FieldStartAndExclusiveAudioEndUseDifferentHalfBandClocks(int rate,
        long fieldSourceSample, long audioSourceEnd)
    {
        var options = new RealtimePreviewOptions(PreviewSourceFormat.LaserDisc, PreviewVideoStandard.Pal, rate)
        {
            AudioTrack = PreviewAudioTrack.LaserDiscDigitalPcm
        };
        RealtimePreviewSessionPlan plan = RealtimePreviewSessionPlan.Resolve(options);

        Assert.Equal(fieldSourceSample, plan.FieldSourceSample(33));
        Assert.Equal(audioSourceEnd, plan.AudioEndSourceSample(33));
        Assert.Equal(0, plan.FieldSourceSample(0));
        Assert.Equal(0, plan.AudioEndSourceSample(0));
        Assert.Equal(44_100, plan.AudioSampleRateHz);
        Assert.Equal(TimeSpan.Zero, plan.AudioPresentationDelay);
        Assert.Equal(50, plan.FieldsPerSecond);
    }

    [Fact]
    public void ResolveKeepsAudioOnlyAndCompositeSpecialCases()
    {
        var composite = new RealtimePreviewOptions(PreviewSourceFormat.Cvbs, PreviewVideoStandard.Ntsc, 40_000_000)
        {
            Cvbs50Ohms = true,
            Region = PreviewRegion.FullRaster
        };
        var vhsAudio = new RealtimePreviewOptions(PreviewSourceFormat.Vhs, PreviewVideoStandard.Ntsc, 8_192_000)
        {
            AudioTrack = PreviewAudioTrack.VhsHiFi
        };
        var ac3 = new RealtimePreviewOptions(PreviewSourceFormat.LaserDisc, PreviewVideoStandard.Ntsc, 20_000_000)
        {
            AudioTrack = PreviewAudioTrack.LaserDiscAc3Rf,
            LaserDiscAc3PresentationDelay = TimeSpan.FromMilliseconds(71)
        };

        Assert.True(RealtimePreviewSessionPlan.Resolve(composite).IsCvbs);
        RealtimePreviewSessionPlan audio = RealtimePreviewSessionPlan.Resolve(vhsAudio);
        Assert.True(audio.HasAudio);
        Assert.False(audio.HasVideo);
        Assert.Equal(48_000, audio.AudioSampleRateHz);
        Assert.Equal(71, RealtimePreviewSessionPlan.Resolve(ac3).AudioPresentationDelay.TotalMilliseconds);
        Assert.Throws<NotSupportedException>(() => RealtimePreviewSessionPlan.Resolve(vhsAudio with { IncludeSignalScopes = true }));
        Assert.Throws<NotSupportedException>(() => RealtimePreviewSessionPlan.Resolve(ac3 with { Standard = PreviewVideoStandard.Pal }));
        Assert.Throws<ArgumentOutOfRangeException>(() => RealtimePreviewSessionPlan.Resolve(composite with { DecodeThreads = 65 }));
    }
}
