using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;
using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class DecodeSessionPlanTests
{
    [Theory]
    [InlineData(40_000_000, true, 2, 6)]
    [InlineData(20_000_000, false, 1, 13)]
    public void ExactPreviewPlanKeepsTheInputAndDecodeClocksDistinct(
        int sourceRate, bool halfRateInput, int scale, long startSample)
    {
        FileDecodeRequest request = FileDecodeRequest.ForPreviewFile(
            CliSpecs.Vhs, "missing.s16", pal: true, sourceRate, DspBackend.Exact, threads: 2);
        var preview = PreviewDecodeCommandFactory.CreateFastTemplate(request);

        DecodeSessionPlan plan = Resolve(preview.ForWindow(12.5 / sourceRate, sourceRate, requestedFrames: 3));

        Assert.Equal(halfRateInput ? DecodeSessionInputKind.HalfRateVhs : DecodeSessionInputKind.NativeVhs,
            plan.Source.Rf.Input.Kind);
        Assert.Equal(sourceRate / 1_000_000.0, plan.Source.Rf.Input.InputRateMHz);
        Assert.Equal(20.0, plan.Source.Rf.DecodeRateMHz);
        Assert.Equal(scale, plan.Source.Rf.SourceSamplesPerDecodeSample);
        Assert.Equal(startSample, plan.ResolveBounds(nominalFieldSamples: 400_001).StartSample);
        Assert.Equal(DspBackend.Exact, plan.Source.ExecutionOptions.DspBackend);
        Assert.Equal(ParsedOptionSource.ExplicitValue, plan.Source.BackendSource);
        Assert.True(plan.Source.ExecutionOptions.SuppressFileOutputs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SessionPlanningPreservesTheParsedBackendSource(bool explicitExact)
    {
        var request = new FileDecodeRequest(new CommandLineParser().Parse(
            CliSpecs.Vhs, explicitExact
                ? ["--dsp-backend", "exact", "missing.s16", "output"]
                : ["missing.s16", "output"]));

        DecodeSessionPlan plan = Resolve(request);

        Assert.Equal(DspBackend.Exact, plan.Source.ExecutionOptions.DspBackend);
        Assert.Equal(explicitExact ? ParsedOptionSource.ExplicitValue : ParsedOptionSource.Default,
            plan.Source.BackendSource);
        Assert.False(plan.Source.ExecutionOptions.SuppressFileOutputs);
    }

    [Theory]
    [InlineData("v0.4.0", false)]
    [InlineData("current", true)]
    public void RfAndTbcPoliciesComposeWithTheSameProfileAndRawOutput(string profile, bool current)
    {
        var request = new FileDecodeRequest(new CommandLineParser().Parse(CliSpecs.Vhs,
            ["--pal", "--dsp-backend", "exact", "--compat-version", profile, "--no_resample",
             "--export_raw_tbc", "--wow_interpolation_method", "linear", "input.s16", "output"]));

        DecodeSessionPlan plan = Resolve(request);

        Assert.Equal(current ? UpstreamBehaviorProfile.Current : UpstreamBehaviorProfile.V040,
            plan.Source.ExecutionOptions.UpstreamBehaviorProfile);
        Assert.Equal(current, plan.Source.Rf.FilterOptions.UseCurrentVhsFilters);
        Assert.Equal(current, plan.Source.Tbc.ActiveVideoStartUs.HasValue);
        Assert.True(plan.Source.Rf.FilterOptions.ExportRawTbc);
        Assert.True(plan.Source.Tbc.ExportRaw);
        Assert.Equal(VHSDecode.Core.Tbc.TbcLineInterpolationMethod.Linear, plan.Source.Tbc.Interpolation);
    }

    [Theory]
    [InlineData("input.lds")]
    [InlineData("input.r30")]
    public void UnsupportedResamplingIsReportedBeforeThreadInitialization(string input)
    {
        var request = new FileDecodeRequest(new CommandLineParser().Parse(CliSpecs.Vhs,
            ["--pal", "--frequency", "32", "--threads", "-1", input, "output"]));

        var error = Assert.Throws<NotSupportedException>(() => Resolve(request));

        Assert.Equal($"File format not supported when resampling: {input}", error.Message);
    }

    [Fact]
    public void InvalidRfFilterFrequencyIsReportedBeforeThreadInitialization()
    {
        var request = new FileDecodeRequest(new CommandLineParser().Parse(CliSpecs.Vhs,
            ["--dsp-backend", "exact", "--pal", "--frequency", "1", "--no_resample",
                "--threads", "-1", "input.s16", "output"]));

        var error = Assert.Throws<ArgumentOutOfRangeException>("normalizedFrequency", () => Resolve(request));

        Assert.Contains("Frequency must be normalized to the Nyquist range", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AComposedSessionOwnsItsInputUntilDisposal()
    {
        DecodeSessionPlan plan = CreateLaserDiscPlan();
        var input = new TrackingInput();

        using (DecodeSession session = DecodeSessionComposer.Compose(plan, input))
        {
            Assert.Same(input, session.Loader);
            Assert.Same(plan.Filters, session.Filters);
            Assert.Same(plan.Source.VideoOutput, session.VideoOutput);
            Assert.Equal(0, input.DisposeCalls);
            Assert.Equal(0, input.ReadCalls);
        }

        Assert.Equal(1, input.DisposeCalls);
    }

    [Fact]
    public void StreamCompositionFailureDisposesInputWithoutReplacingTheSetupError()
    {
        DecodeSessionPlan plan = CreateLaserDiscPlan();
        DecodeSessionRfPlan rf = plan.Source.Rf;
        plan = plan with { Source = plan.Source with { Rf = rf with { BlockCutEnd = rf.BlockLength - rf.BlockCut } } };
        var input = new TrackingInput(failDisposal: true);

        Assert.Throws<ArgumentOutOfRangeException>(
            "blockStride", () => DecodeSessionComposer.Compose(plan, input));
        Assert.Equal(1, input.DisposeCalls);
        Assert.Equal(0, input.ReadCalls);
    }

    private static DecodeSessionPlan CreateLaserDiscPlan()
        => Resolve(new FileDecodeRequest(new CommandLineParser().Parse(
            CliSpecs.LaserDisc, ["--pal", "--dsp-backend", "exact", "missing.s16", "output"])));

    private static DecodeSessionPlan Resolve(FileDecodeRequest request)
        => DecodeSessionPlanResolver.Resolve(
            request, DecodeSessionFactory.DefaultBlockLength, enforceVhsFieldClass: true,
            verifyExactLaserDiscRfSixInput: false, usesVhsCudaFft: false);

    private sealed class TrackingInput(bool failDisposal = false) : IRfSampleLoader, IDisposable
    {
        internal int ReadCalls { get; private set; }

        internal int DisposeCalls { get; private set; }

        public double[]? Read(Stream stream, long sample, int readLength)
        {
            ReadCalls++;
            return null;
        }

        public void Dispose()
        {
            DisposeCalls++;
            if (failDisposal)
                throw new IOException("Synthetic input disposal failure.");
        }
    }
}
