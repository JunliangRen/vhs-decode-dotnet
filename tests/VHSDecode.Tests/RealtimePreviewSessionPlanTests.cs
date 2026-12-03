using VHSDecode.Preview;
using Xunit;
using Audio = VHSDecode.Preview.PreviewAudioTrack;
using Beta = VHSDecode.Preview.BetamaxVideoProfile;
using Signal = VHSDecode.Preview.PreviewSourceFormat;
using Standard = VHSDecode.Preview.PreviewVideoStandard;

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

    [Fact]
    public void CapabilityAndSessionPlanMatchTheCompleteWireMatrix()
    {
        var rows = new[]
        {
            (Signal.Vhs, Standard.Ntsc, Beta.Standard, Audio.None, 0),
            (Signal.Vhs, Standard.Pal, Beta.Standard, Audio.None, 0),
            (Signal.Vhs, Standard.Ntsc, Beta.Standard, Audio.VhsHiFi, 0),
            (Signal.Vhs, Standard.Pal, Beta.Standard, Audio.VhsHiFi, 0),
            (Signal.LaserDisc, Standard.Ntsc, Beta.Standard, Audio.None, 3),
            (Signal.LaserDisc, Standard.Ntsc, Beta.Standard, Audio.LaserDiscAnalog, 3),
            (Signal.LaserDisc, Standard.Ntsc, Beta.Standard, Audio.LaserDiscDigitalPcm, 3),
            (Signal.LaserDisc, Standard.Ntsc, Beta.Standard, Audio.LaserDiscDts, 3),
            (Signal.LaserDisc, Standard.Ntsc, Beta.Standard, Audio.LaserDiscAc3Rf, 3),
            (Signal.LaserDisc, Standard.Pal, Beta.Standard, Audio.None, 10),
            (Signal.LaserDisc, Standard.Pal, Beta.Standard, Audio.LaserDiscAnalog, 10),
            (Signal.LaserDisc, Standard.Pal, Beta.Standard, Audio.LaserDiscDigitalPcm, 10),
            (Signal.Betamax, Standard.Pal, Beta.Standard, Audio.None, 1),
            (Signal.Betamax, Standard.Ntsc, Beta.Standard, Audio.None, 1),
            (Signal.Betamax, Standard.Ntsc, Beta.Standard, Audio.BetamaxHiFi, 2),
            (Signal.Betamax, Standard.Ntsc, Beta.HiFi, Audio.None, 2),
            (Signal.Betamax, Standard.Ntsc, Beta.HiFi, Audio.BetamaxHiFi, 2),
            (Signal.Betamax, Standard.Ntsc, Beta.SuperBeta, Audio.None, 5),
            (Signal.Betamax, Standard.Ntsc, Beta.SuperBetaHiFi, Audio.None, 6),
            (Signal.Betamax, Standard.Ntsc, Beta.SuperBetaHiFi, Audio.BetamaxHiFi, 6),
            (Signal.Betamax, Standard.Ntsc, Beta.EdBeta, Audio.None, 9),
            (Signal.Betamax, Standard.Ntsc, Beta.EdBeta, Audio.BetamaxHiFi, 9),
            (Signal.Cvbs, Standard.Pal, Beta.Standard, Audio.None, 0),
            (Signal.Cvbs, Standard.Ntsc, Beta.Standard, Audio.None, 0),
            (Signal.SVhs, Standard.Pal, Beta.Standard, Audio.None, 4),
            (Signal.SVhs, Standard.Ntsc, Beta.Standard, Audio.None, 4),
            (Signal.SecamVhs, Standard.Pal, Beta.Standard, Audio.None, 7),
            (Signal.SecamVhs, Standard.Secam, Beta.Standard, Audio.None, 7),
            (Signal.MesecamVhs, Standard.Pal, Beta.Standard, Audio.None, 8),
            (Signal.MesecamVhs, Standard.Secam, Beta.Standard, Audio.None, 8)
        };
        int[] videoRates = [20_000_000, 40_000_000];
        int[] vhsAudioRates = [8_000_000, 8_192_000, 10_000_000, 20_000_000, 40_000_000];
        var expected = new Dictionary<RealtimePreviewCombination, int>();
        foreach (var (source, standard, profile, track, wire) in rows)
            foreach (int rate in track == Audio.VhsHiFi ? vhsAudioRates : videoRates)
                expected.Add(new(source, standard, rate, profile, track), wire);

        IReadOnlyList<RealtimePreviewCombination> combinations = RealtimePreviewCapabilities.SupportedCombinations;
        Assert.Equal(expected.Count, combinations.Count);
        Assert.Equal(expected.Count, combinations.Distinct().Count());
        Assert.All(combinations, combination => Assert.Contains(combination, expected.Keys));

        int[] candidateRates = [.. vhsAudioRates, 32_000_000];
        foreach (Signal source in Enum.GetValues<Signal>())
        foreach (Standard standard in Enum.GetValues<Standard>())
        foreach (Beta profile in Enum.GetValues<Beta>())
        foreach (Audio track in Enum.GetValues<Audio>())
        foreach (int rate in candidateRates)
        {
            var combination = new RealtimePreviewCombination(source, standard, rate, profile, track);
            var options = new RealtimePreviewOptions(source, standard, rate)
            {
                BetamaxProfile = profile,
                AudioTrack = track
            };
            bool supported = expected.TryGetValue(combination, out int wire);
            Assert.True(supported == RealtimePreviewCapabilities.IsSupported(options), combination.ToString());
            if (!supported)
                continue;

            RealtimePreviewSessionPlan plan = RealtimePreviewSessionPlan.Resolve(options);
            Assert.Equal(wire, (int)plan.NativeSource);
            Assert.Equal(source == Signal.Cvbs, plan.IsCvbs);
            Assert.Equal(track != Audio.None, plan.HasAudio);
            Assert.Equal(track != Audio.VhsHiFi, plan.HasVideo);
        }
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
