using System.Text.Json;
using System.Text.Json.Nodes;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcFieldPipelineConstructionTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("vhs-tbc-pipeline-");

    [Theory]
    [InlineData("vhs", "--pal", false, false, false, true)]
    [InlineData("vhs", "--ntsc", true, false, false, true)]
    [InlineData("ld", "--pal", false, true, true, false)]
    [InlineData("ld", "--ntsc", false, true, true, false)]
    [InlineData("cvbs", "--pal", false, true, false, false)]
    [InlineData("cvbs", "--ntsc", false, true, false, false)]
    public void ComposedAndRecreatedPipelinesKeepFormatOptions(
        string decodeType, string system, bool currentVhs,
        bool decodesVbi, bool preservesRawMetrics, bool writesChroma)
    {
        (DecodeCommandSpec Spec, string[] Flags) setup = decodeType switch
        {
            "vhs" => (CliSpecs.Vhs, ["--compat-version", currentVhs ? "current" : "v0.4.0"]),
            "ld" => (CliSpecs.LaserDisc, ["--verboseVITS", "--noEFM"]),
            _ => (CliSpecs.Cvbs, [])
        };
        using DecodeSession session = CreateSession(setup.Spec, [system, "--dsp-backend", "exact", .. setup.Flags]);
        TbcFieldDecodePipeline composed = session.TbcFieldDecoder;
        Assert.Same(composed.DiagnosticLogger, session.TbcRenderer.DiagnosticLogger);

        using TbcFieldDecodePipeline recreated = TbcFieldDecodePipeline.FromSession(session);

        Assert.NotSame(composed, recreated);
        Assert.Same(recreated.DiagnosticLogger, session.TbcRenderer.DiagnosticLogger);
        double fps = session.Parameters.SysParams.GetProperty("FPS").GetDouble();
        int expectedNominalSamples = checked((int)(session.DecodeSampleRateHz / (2.0 * fps)) + 1);
        double? pilot = decodeType == "ld" && system == "--pal"
            ? session.Parameters.SysParams.GetProperty("pilot_mhz").GetDouble() : null;
        double? ntscBurst = decodeType != "vhs" && system == "--ntsc"
            ? session.Parameters.SysParams.GetProperty("fsc_mhz").GetDouble() : null;
        foreach (TbcFieldDecodePipeline pipeline in new[] { composed, recreated })
        {
            Assert.Equal(decodesVbi, pipeline.DecodesVbiData);
            Assert.Equal(preservesRawMetrics, pipeline.PreservesRawMetricSources);
            Assert.Equal(writesChroma, pipeline.HasChromaOutput);
            Assert.Equal(currentVhs ? UpstreamBehaviorProfile.Current : UpstreamBehaviorProfile.V040,
                pipeline.UpstreamBehaviorProfile);
            Assert.Equal(session.ExecutionOptions.WorkerThreads, pipeline.WorkerThreads);
            Assert.Equal(expectedNominalSamples, pipeline.EstimateNominalFieldSampleCount());
            Assert.Equal(pilot, pipeline.LaserDiscPalPilotFrequencyMHz);
            Assert.Equal(ntscBurst, pipeline.LaserDiscNtscBurstFrequencyMHz);
        }

        Assert.Equal(composed.EstimateReadSampleCount(extraLines: 8), recreated.EstimateReadSampleCount(extraLines: 8));
    }

    [Fact]
    public void IndependentCurrentChromaFiltersAndRendererDiagnosticBindingSurviveRecreation()
    {
        using DecodeSession owner = CreateSession(
            CliSpecs.Vhs, "--pal", "--dsp-backend", "exact", "--compat-version", "current", "--cafc");
        using var fileErrors = new StringWriter();
        using var previewErrors = new StringWriter();
        owner.RuntimeReporter = new DecodeRuntimeReporter(TextWriter.Null, fileErrors);
        string logPath = owner.OutputBase + ".log";
        Assert.IsType<Action<string, string>>(owner.TbcFieldDecoder.DiagnosticLogger)("INFO", "file diagnostic");
        var preview = owner with
        {
            ExecutionOptions = owner.ExecutionOptions with { SuppressFileOutputs = true },
            RuntimeReporter = new DecodeRuntimeReporter(TextWriter.Null, previewErrors)
        };
        using TbcFieldDecodePipeline recreated = TbcFieldDecodePipeline.FromSession(preview);

        Assert.Same(recreated.DiagnosticLogger, owner.TbcRenderer.DiagnosticLogger);
        Assert.IsType<Action<string, string>>(owner.TbcRenderer.DiagnosticLogger)("INFO", "preview diagnostic");
        Assert.Contains("file diagnostic", fileErrors.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("preview diagnostic", fileErrors.ToString(), StringComparison.Ordinal);
        Assert.Contains("preview diagnostic", previewErrors.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("preview diagnostic", File.ReadAllText(logPath), StringComparison.Ordinal);

        VhsChromaFieldOptions composedOptions = Assert.IsType<VhsChromaFieldOptions>(owner.TbcFieldDecoder.ChromaFieldOptions);
        VhsChromaFieldOptions recreatedOptions = Assert.IsType<VhsChromaFieldOptions>(recreated.ChromaFieldOptions);
        Assert.True(composedOptions.ChromaAfcTrackCarrier);
        Assert.True(recreatedOptions.ChromaAfcTrackCarrier);
        Assert.Equal(composedOptions.ChromaAfcLineFrequencyHz, recreatedOptions.ChromaAfcLineFrequencyHz);
        ChromaSuperGaussianFinalFilter originalFilter =
            Assert.IsType<ChromaSuperGaussianFinalFilter>(composedOptions.SuperGaussianFinalFilter);
        ChromaSuperGaussianFinalFilter recreatedFilter =
            Assert.IsType<ChromaSuperGaussianFinalFilter>(recreatedOptions.SuperGaussianFinalFilter);
        Assert.NotSame(originalFilter, recreatedFilter);

        recreated.Dispose();

        Assert.Throws<ObjectDisposedException>(() => recreatedFilter.ApplyInPlace([]));
        Assert.Throws<ArgumentException>(() => originalFilter.ApplyInPlace([]));
    }

    [Fact]
    public void RecreatedPipelineReadsUpdatedTimingWithoutRebuildingRenderer()
    {
        using DecodeSession owner = CreateSession(CliSpecs.Cvbs, "--pal", "--dsp-backend", "exact");
        JsonObject sys = ParseParameters(owner.Parameters.SysParams);
        const double changedFps = 24.0;
        sys["FPS"] = changedFps;
        var modified = owner with { Parameters = CopyParameters(owner.Parameters, sys) };

        using TbcFieldDecodePipeline recreated = TbcFieldDecodePipeline.FromSession(modified);

        Assert.Same(recreated.DiagnosticLogger, owner.TbcRenderer.DiagnosticLogger);
        Assert.NotEqual(owner.TbcFieldDecoder.EstimateNominalFieldSampleCount(), recreated.EstimateNominalFieldSampleCount());
        Assert.Equal((int)(owner.DecodeSampleRateHz / (2.0 * changedFps)) + 1, recreated.EstimateNominalFieldSampleCount());
    }

    [Fact]
    public void RecreatedCurrentPipelineStillReadsChromaBeforeActiveVideoTiming()
    {
        using DecodeSession owner = CreateSession(
            CliSpecs.Vhs, "--pal", "--dsp-backend", "exact", "--compat-version", "current");
        JsonObject sys = ParseParameters(owner.Parameters.SysParams);
        sys["activeVideoUS"] = 1;
        JsonObject rf = ParseParameters(owner.Parameters.RfParams);
        Assert.True(rf.Remove("color_under_carrier"));
        var badChromaAndTiming = owner with { Parameters = CopyParameters(owner.Parameters, sys, rf) };
        var badTimingOnly = owner with { Parameters = CopyParameters(owner.Parameters, sys) };

        Assert.Throws<KeyNotFoundException>(() => TbcFieldDecodePipeline.FromSession(badChromaAndTiming));
        Assert.Throws<InvalidOperationException>(() => TbcFieldDecodePipeline.FromSession(badTimingOnly));
    }

    [Fact]
    public void ChromaBuilderDisposesFinalFilterWhenLaterSetupFails()
    {
        using DecodeSession owner = CreateSession(
            CliSpecs.Vhs, "--pal", "--dsp-backend", "exact", "--compat-version", "current");
        JsonObject sys = ParseParameters(owner.Parameters.SysParams);
        Assert.True(sys.Remove("hsyncPulseUS"));
        FormatParameterSet invalid = CopyParameters(owner.Parameters, sys);
        ChromaSuperGaussianFinalFilter? allocated = null;
        ChromaSuperGaussianFinalFilter CreateFilter(
            int length, double fscHz, double carrierHz, DspBackend backend, ApproxProvider? provider)
            => allocated = new ChromaSuperGaussianFinalFilter(length, fscHz, carrierHz, backend, provider);

        try
        {
            Assert.Throws<KeyNotFoundException>(() =>
                VhsChromaFieldOptionsBuilder.Build(
                    owner.System, invalid, owner.TbcFrameSpec, owner.ChromaOptions, owner.FilterOptions,
                    owner.DecodeSampleRateHz, upstreamBehaviorProfile: UpstreamBehaviorProfile.Current,
                    createSuperGaussian: CreateFilter));
            ChromaSuperGaussianFinalFilter filter = Assert.IsType<ChromaSuperGaussianFinalFilter>(allocated);
            Assert.Throws<ObjectDisposedException>(() => filter.ApplyInPlace([]));
        }
        finally
        {
            allocated?.Dispose();
        }
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private DecodeSession CreateSession(DecodeCommandSpec spec, params string[] flags)
    {
        string inputName = spec == CliSpecs.Vhs ? "input.u8" : "input.s16";
        return DecodeSessionFactory.Create(new CommandLineParser().Parse(
            spec, ["--threads", "1", .. flags, inputName, Path.Combine(_directory.FullName, "output")]));
    }

    private static JsonObject ParseParameters(JsonElement parameters)
        => JsonNode.Parse(parameters.GetRawText())!.AsObject();

    private static FormatParameterSet CopyParameters(FormatParameterSet original, JsonObject sys, JsonObject? rf = null)
        => new(original.System, original.TapeFormat, original.TapeSpeed,
            JsonSerializer.SerializeToElement(sys),
            rf is null ? original.RfParams : JsonSerializer.SerializeToElement(rf), original.Warnings);
}
