using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class PreviewSourcePlanningTests
{
    [Theory]
    [InlineData(true, true, true, true, DspBackend.VdspFast, "V")]
    [InlineData(true, false, true, true, DspBackend.ArmPlFast, "VA")]
    [InlineData(true, false, false, true, DspBackend.IppFast, "VAI")]
    [InlineData(true, false, false, false, DspBackend.Exact, "VAI")]
    [InlineData(false, true, true, true, DspBackend.VdspFast, "V")]
    [InlineData(false, false, true, true, DspBackend.ArmPlFast, "VA")]
    [InlineData(false, false, false, true, DspBackend.IppFast, "VAI")]
    [InlineData(false, false, false, false, DspBackend.Exact, "VAI")]
    public void AutomaticPreviewUsesTheSameProbeOrderAsDecode(
        bool isTape, bool vdspAvailable, bool armPlAvailable, bool ippAvailable, DspBackend backend, string expectedProbes)
    {
        DecodeCommandSpec spec = isTape ? CliSpecs.Vhs : CliSpecs.LaserDisc;
        var parser = new CommandLineParser();
        var cli = new FileDecodeRequest(parser.Parse(spec, ["--pal", "--frequency", "40", "capture.s16", "output"]));
        var preview = FileDecodeRequest.ForPreviewFile(spec, "capture.s16", true, 40_000_000, DspBackend.Automatic, null);
        string probes = string.Empty;
        bool Probe(char label, bool result)
        {
            probes += label;
            return result;
        }

        Func<bool> ipp = () => Probe('I', ippAvailable);
        Func<bool> vdsp = () => Probe('V', vdspAvailable);
        Func<bool> armPl = () => Probe('A', armPlAvailable);

        DspBackendSelection selected = cli.ResolveBackendSelection(ipp, vdsp, armPl);
        Assert.Equal(backend, selected.Backend);
        Assert.Equal(backend == DspBackend.Exact
            ? DspBackendSelectionReason.AutomaticExactFallback
            : DspBackendSelectionReason.AutomaticNative, selected.Reason);
        Assert.Equal(expectedProbes, probes);

        probes = string.Empty;
        PreviewDecodeSourcePlan plan = PreviewDecodeCommandFactory.PlanSource(preview, ipp, vdsp, armPl);
        Assert.Equal(expectedProbes, probes);
        Assert.Equal(selected, plan.BackendSelection);
        Assert.Equal(backend, plan.Backend);
        Assert.Equal(backend, plan.Template.Backend);
        Assert.Equal(ParsedOptionSource.Default, plan.Template.Options.GetSource("dsp_backend"));
        Assert.Equal(40_000_000.0, plan.SourceSampleRateHz);
        Assert.Null(plan.Template.Window);
    }

    [Theory]
    [InlineData("exact", DspBackend.Exact)]
    [InlineData("ipp-fast", DspBackend.IppFast)]
    [InlineData("vdsp-fast", DspBackend.VdspFast)]
    [InlineData("armpl-fast", DspBackend.ArmPlFast)]
    [InlineData("approx-fast", DspBackend.ApproxFast)]
    [InlineData("cuda-fast", DspBackend.CudaFast)]
    public void ExplicitPreviewBackendIsPreservedWithoutProbingNativeAvailability(string backendName, DspBackend backend)
    {
        ParsedCommand command = new CommandLineParser().Parse(CliSpecs.Vhs,
            ["--preview-server", "--dsp-backend", backendName, "capture.s16"]);
        bool UnexpectedProbe() => throw new InvalidOperationException("An explicit backend must not probe another backend.");

        PreviewDecodeSourcePlan plan = PreviewDecodeCommandFactory.PlanSource(
            new FileDecodeRequest(command), UnexpectedProbe, UnexpectedProbe, UnexpectedProbe);

        Assert.Equal(backend, plan.Backend);
        Assert.Equal(backend, plan.Template.Backend);
        Assert.Equal(DspBackendSelectionReason.Explicit, plan.BackendSelection.Reason);
        Assert.Equal(ParsedOptionSource.ExplicitValue, plan.Template.Options.GetSource("dsp_backend"));
        Assert.Equal(backend == DspBackend.CudaFast ? UpstreamBehaviorProfile.V040 : UpstreamBehaviorProfile.Current,
            UpstreamBehaviorProfileParser.Parse(plan.Template.Options.Get<string>("compat_version")));
    }

    [Theory]
    [InlineData(DspBackend.VdspFast)]
    [InlineData(DspBackend.ArmPlFast)]
    public void ExplicitLaserDiscPreviewPreservesTheBackendAndVideoOnlyOptions(DspBackend backend)
    {
        ParsedCommand command = new CommandLineParser().Parse(CliSpecs.LaserDisc,
            ["--preview-server", "--dsp-backend", DspBackendParser.ToCommandLineValue(backend), "capture.s16"]);
        bool UnexpectedProbe() => throw new InvalidOperationException("An explicit backend must not probe another backend.");

        PreviewDecodeSourcePlan plan = PreviewDecodeCommandFactory.PlanSource(
            new FileDecodeRequest(command), UnexpectedProbe, UnexpectedProbe, UnexpectedProbe);

        Assert.Equal(backend, plan.Backend);
        Assert.Equal(backend, plan.Template.Backend);
        Assert.Equal(DspBackendSelectionReason.Explicit, plan.BackendSelection.Reason);
        Assert.True(plan.Template.Options.Get<bool>("noefm"));
        Assert.True(plan.Template.Options.Get<bool>("daa"));
    }

    [Theory]
    [InlineData(20_000_000, 1_100_000)]
    [InlineData(40_000_000, 2_200_000)]
    public void TbcFilePrerollIsOnSourceClockAndAcceptanceIsOnDecodeClock(int sourceRate, long startSample)
    {
        var options = new PreviewFileOptions("capture.s16", PreviewSourceFormat.Vhs, PreviewVideoStandard.Pal,
            InputSampleRateHz: sourceRate, Start: TimeSpan.FromMilliseconds(175), FrameCount: 3, Backend: DspBackend.Exact)
        {
            DecodeThreads = 3
        };
        PreviewTbcFilePlan plan = PreviewTbcFilePlan.Create(options, TestContext.Current.CancellationToken);
        Assert.Equal(new FileDecodeWindow(startSample, 15), plan.Window.Window);
        Assert.Equal(30, plan.MaximumFields);

        using DecodeSession session = DecodeSessionFactory.Create(plan.Window);
        Assert.Equal(3, session.ExecutionOptions.WorkerThreads);
        Assert.Equal(1_100_000L, session.RunBounds.StartSample);
        Assert.Equal(new PreviewTbcFileTiming(25.0, 20_000_000.0, 3_500_000L), plan.ResolveTiming(session));
    }

    [Theory]
    [InlineData(20_000_000, "capture.S16", false, 1_100_000, 3_500_000)]
    [InlineData(40_000_000, "capture.FlAc", true, 2_200_000, 7_000_000)]
    public void RealtimeFilePlanKeepsNativeSourceClockAndCvbsOptions(
        int sourceRate, string path, bool usesContainer, long startSample, long targetSample)
    {
        var options = new PreviewFieldOptions(path, PreviewSourceFormat.Cvbs, PreviewVideoStandard.Pal,
            InputSampleRateHz: sourceRate, Start: TimeSpan.FromMilliseconds(175), FieldCount: 3)
        {
            DecodeMode = PreviewDecodeMode.Realtime,
            Cvbs50Ohms = true,
            IncludeSignalScopes = true
        };

        PreviewRealtimeFilePlan plan = PreviewRealtimeFilePlan.Create(options, TestContext.Current.CancellationToken);
        Assert.Equal(Path.GetFullPath(path), plan.Path);
        Assert.Equal(usesContainer, plan.UsesContainer);
        Assert.Equal(startSample, plan.StartSourceSample);
        Assert.Equal(targetSample, plan.TargetSourceSample);
        Assert.Equal(PreviewSourceFormat.Cvbs, plan.Options.SourceFormat);
        Assert.Equal(PreviewVideoStandard.Pal, plan.Options.Standard);
        Assert.Equal(sourceRate, plan.Options.InputSampleRateHz);
        Assert.True(plan.Options.Cvbs50Ohms);
        Assert.True(plan.Options.IncludeSignalScopes);
        Assert.Equal(1, plan.Options.DecodeThreads);
        Assert.Equal(PreviewRegion.FullRaster, plan.Options.Region);
        Assert.Equal(PreviewAudioTrack.None, plan.Options.AudioTrack);
    }

    [Fact]
    public void RealtimeFileRejectsTbcOptionsBeforeLookingUpTheInput()
    {
        var options = new PreviewFieldOptions("unsupported.extension", PreviewSourceFormat.Vhs,
            PreviewVideoStandard.Ntsc, Backend: DspBackend.IppFast, IncludeTbcSamples: true)
        {
            DecodeMode = PreviewDecodeMode.Realtime
        };
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        Assert.Equal("Realtime preview does not produce 16-bit TBC planes.", Assert.Throws<NotSupportedException>(() =>
            PreviewFileDecoder.DecodeFields(options, _ => { }, cancellationToken)).Message);
        Assert.Equal("The Backend option applies only to TBC preview.", Assert.Throws<NotSupportedException>(() =>
            PreviewFileDecoder.DecodeFields(options with { IncludeTbcSamples = false }, _ => { }, cancellationToken)).Message);
    }
}
