using System.Buffers.Binary;
using System.Numerics;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Rf;
using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class VhsRealFftPlanTests
{
    private const double SampleRateHz = 40_000_000;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlansUseTheUnscaledHalfSpectrumAndNormalizedInverse(bool useIpp)
        => AssertRealFftContract(SelectFactory(useIpp));

    [Fact]
    public void VdspUsesTheUnscaledHalfSpectrumAndNormalizedInverse()
        => AssertRealFftContract(SelectVdspFactory());

    [Fact]
    public void ArmPlUsesTheUnscaledHalfSpectrumAndNormalizedInverse()
        => AssertRealFftContract(SelectArmPlFactory());

    private static void AssertRealFftContract(Func<int, IVhsRealFftPlan> create)
    {
        using IVhsRealFftPlan plan = create(8);
        double[] input = [0, 1, 0, 0, 0, 0, 0, 0];
        Complex sentinel = new(7, 9);
        Complex[] spectrum = Enumerable.Repeat(sentinel, 6).ToArray();
        plan.Forward(input, spectrum);
        Assert.Equal(new double[] { 0, 1, 0, 0, 0, 0, 0, 0 }, input);
        Assert.Equal(sentinel, spectrum[5]);
        for (int bin = 0; bin < 5; bin++)
        {
            Complex expected = Complex.FromPolarCoordinates(1, -Math.Tau * bin / 8);
            Assert.InRange(Complex.Abs(spectrum[bin] - expected), 0.0, 1e-14);
        }

        double[] restored = Enumerable.Repeat(123.0, 9).ToArray();
        plan.Inverse(spectrum.AsSpan(0, 5), restored);
        Assert.Equal(123.0, restored[8]);
        AssertChannel(input, restored[..8]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangingOnlyTheRealFftPlanPreservesVhsRfBlocks(bool useIpp)
        => AssertRfBlockContract(SelectFactory(useIpp));

    [Fact]
    public void ChangingOnlyTheRealFftPlanToVdspPreservesVhsRfBlocks()
        => AssertRfBlockContract(SelectVdspFactory());

    [Fact]
    public void ChangingOnlyTheRealFftPlanToArmPlPreservesVhsRfBlocks()
        => AssertRfBlockContract(SelectArmPlFactory());

    private static void AssertRfBlockContract(Func<int, IVhsRealFftPlan> create)
    {
        const int length = 1024;
        using var stream = new MemoryStream(BuildRfBlock(length), writable: false);
        var options = new DecodeFilterOptions(FmDemodulatorMode: RfFmDemodulatorMode.VhsRustApproximation);
        DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(
            FormatCatalog.Default.GetTapeParameters("NTSC", "VHS", "sp"), SampleRateHz, length, options);
        using var reference = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), filters, SampleRateHz, options);
        RfPipelineBlock expected = Assert.IsType<RfPipelineBlock>(reference.DecodeBlockWithInput(stream, 0, length));

        var plans = new List<RecordingPlan>();
        using (var pipeline = new RfBlockDecodePipeline(
            new Pcm16StreamSampleLoader(), filters, SampleRateHz, options,
            cvbsOptions: null, inputProcessor: null, diagnosticLogger: null,
            retainRfDiagnosticChannels: false, dspBackend: DspBackend.Exact, approxProvider: null,
            upstreamBehaviorProfile: UpstreamBehaviorProfile.V040, parallelizeVhsInverseStaging: false,
            vhsRealFftPlanFactory: size =>
            {
                var plan = new RecordingPlan(create(size));
                plans.Add(plan);
                return plan;
            }))
        {
            RfPipelineBlock full = Assert.IsType<RfPipelineBlock>(pipeline.DecodeBlockWithInput(stream, 0, length));
            RecordingPlan plan = Assert.Single(plans);
            Assert.True(plan.BorrowedForwards > 0);
            Assert.True(plan.Inverses > 0);
            Assert.Equal(0, plan.OwnedForwards);

            int borrowedBefore = plan.BorrowedForwards;
            int inverseBefore = plan.Inverses;
            RfPipelineBlock compact = Assert.IsType<RfPipelineBlock>(pipeline.DecodeStreamBlockWithInput(stream, 0, length));
            try
            {
                Assert.Single(plans);
                Assert.True(plan.BorrowedForwards > borrowedBefore);
                Assert.True(plan.Inverses > inverseBefore);
                Assert.True(plan.OwnedForwards > 0);
                Assert.Equal(0, plan.Disposals);
                Assert.Empty(compact.Demodulated.DemodRaw);
                Assert.Equal(expected.Input, full.Input);
                AssertChannel(expected.Demodulated.DemodRaw, full.Demodulated.DemodRaw);
                AssertChannel(expected.Demodulated.Video, full.Demodulated.Video);
                AssertChannel(expected.Demodulated.Video, compact.Demodulated.Video);
                AssertChannel(expected.Demodulated.VideoLowPass, compact.Demodulated.VideoLowPass);
            }
            finally
            {
                pipeline.ReleaseStreamBlock(compact);
            }
        }

        Assert.Equal(1, Assert.Single(plans).Disposals);
    }

    [Fact]
    public void DemodulatorCanRetryAfterAnInjectedFftPlanCreationFailure()
    {
        const int length = 128;
        double[] input = Enumerable.Range(0, length)
            .Select(index => Math.Sin(Math.Tau * index * 0.09))
            .ToArray();
        Complex[] filter = RfDemodulator.IdentityFilter(length);
        using var reference = new RfDemodulator(SampleRateHz);
        RfDemodulatedBlock expected = Decode(reference);
        RecordingPlan? plan = null;
        var thrown = new InvalidOperationException("Test FFT plan creation failed.");
        int attempts = 0;
        using var demodulator = new RfDemodulator(
            SampleRateHz,
            DspBackend.Exact,
            parallelizeVhsInverseStaging: false,
            vhsRealFftPlanFactory: size =>
            {
                Assert.Equal(length, size);
                if (++attempts == 1)
                {
                    throw thrown;
                }

                return plan = new RecordingPlan(VhsRealFftPlans.CreateManaged(size));
            });

        Assert.Same(thrown, Assert.Throws<InvalidOperationException>(() => Decode(demodulator)));
        RfDemodulatedBlock retried = Decode(demodulator);
        Assert.Equal(expected.Video, retried.Video);
        Assert.Equal(expected.VideoLowPass, retried.VideoLowPass);
        Assert.Equal(expected.DemodRaw, retried.DemodRaw);
        Assert.Equal(expected.Video, Decode(demodulator).Video);
        Assert.Equal(2, attempts);
        Assert.NotNull(plan);
        Assert.True(plan.BorrowedForwards > 0);
        Assert.True(plan.Inverses > 0);

        demodulator.Dispose();
        demodulator.Dispose();
        Assert.Equal(1, plan.Disposals);
        Assert.Throws<ObjectDisposedException>(() => Decode(demodulator));

        RfDemodulatedBlock Decode(RfDemodulator rf) => rf.Demodulate(
            input, filter, filter, [], filter, filter,
            fmDemodulatorMode: RfFmDemodulatorMode.VhsRustApproximation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostFmForwardFailureReturnsThePlanAndPreservesRetryOutput(bool streamBlock)
    {
        const int length = 1024;
        var options = new DecodeFilterOptions(FmDemodulatorMode: RfFmDemodulatorMode.VhsRustApproximation);
        DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(
            FormatCatalog.Default.GetTapeParameters("NTSC", "VHS", "sp"), SampleRateHz, length, options);
        using var reference = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), filters, SampleRateHz, options);
        using var input = new MemoryStream(BuildRfBlock(length), writable: false);
        RfPipelineBlock expected = Assert.IsType<RfPipelineBlock>(reference.DecodeBlockWithInput(input, 0, length));

        var failure = new InvalidOperationException("Injected post-FM forward failure.");
        int postFmForward = streamBlock ? 1 : 2;
        var plans = new List<RecordingPlan>();
        using (var pipeline = new RfBlockDecodePipeline(
            new Pcm16StreamSampleLoader(), filters, SampleRateHz, options,
            cvbsOptions: null, inputProcessor: null, diagnosticLogger: null,
            retainRfDiagnosticChannels: false, dspBackend: DspBackend.Exact, approxProvider: null,
            upstreamBehaviorProfile: UpstreamBehaviorProfile.V040, parallelizeVhsInverseStaging: false,
            vhsRealFftPlanFactory: size =>
            {
                var plan = new RecordingPlan(
                    VhsRealFftPlans.CreateManaged(size),
                    (owned, count) => owned == streamBlock && count == postFmForward ? failure : null);
                plans.Add(plan);
                return plan;
            }))
        {
            RfPipelineBlock? Decode() => streamBlock
                ? pipeline.DecodeStreamBlockWithInput(input, 0, length)
                : pipeline.DecodeBlockWithInput(input, 0, length);

            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => Decode()));
            RecordingPlan plan = Assert.Single(plans);
            Assert.True(plan.Inverses > 0);
            Assert.Equal(0, plan.Disposals);
            Assert.Equal(streamBlock ? 1 : 2, plan.BorrowedForwards);
            Assert.Equal(streamBlock ? 1 : 0, plan.OwnedForwards);

            RfPipelineBlock actual = Assert.IsType<RfPipelineBlock>(Decode());
            try
            {
                Assert.Same(plan, Assert.Single(plans));
                AssertChannel(expected.Demodulated.Video, actual.Demodulated.Video);
                AssertChannel(expected.Demodulated.VideoLowPass, actual.Demodulated.VideoLowPass);
                AssertChannel(expected.Demodulated.Envelope, actual.Demodulated.Envelope);
            }
            finally
            {
                if (streamBlock)
                {
                    pipeline.ReleaseStreamBlock(actual);
                }
            }
        }

        Assert.Equal(1, Assert.Single(plans).Disposals);
    }

    [Fact]
    public void WorkspaceLeasesReusePlansAndKeepInFlightPlansAliveDuringShutdown()
    {
        var plans = new List<RecordingPlan>();
        using var pool = new VhsRealFftWorkspacePool(DspBackend.Exact, size =>
        {
            var plan = new RecordingPlan(VhsRealFftPlans.CreateManaged(size));
            plans.Add(plan);
            return plan;
        }, useCompanionPlan: false, approxProvider: null, cudaFft: null);

        using var first = pool.Rent(8);
        using var second = pool.Rent(8);
        var original = first.Workspace;
        Assert.NotSame(original, second.Workspace);

        first.Dispose();
        using var reused = pool.Rent(8);
        Assert.Same(original, reused.Workspace);
        reused.Dispose();
        using var resized = pool.Rent(16);
        Assert.Equal(1, plans[0].Disposals);

        pool.Dispose();
        Assert.Equal(0, plans[1].Disposals);
        Assert.Equal(0, plans[2].Disposals);
        Assert.Throws<ObjectDisposedException>(() => pool.Rent(8));
        Parallel.Invoke(second.Dispose, second.Dispose);
        resized.Dispose();
        Assert.All(plans, plan => Assert.Equal(1, plan.Disposals));
    }

    [Theory]
    [InlineData("vhs", true, false, false, DspBackend.VdspFast)]
    [InlineData("vhs", false, false, true, DspBackend.ArmPlFast)]
    [InlineData("vhs", false, true, false, DspBackend.IppFast)]
    [InlineData("vhs", false, false, false, DspBackend.Exact)]
    [InlineData("ld", true, false, true, DspBackend.VdspFast)]
    [InlineData("ld", false, false, true, DspBackend.ArmPlFast)]
    [InlineData("ld", false, true, false, DspBackend.IppFast)]
    [InlineData("ld", false, false, false, DspBackend.Exact)]
    public void AutomaticCpuBackendUsesAvailableNativePlan(
        string command, bool vdspAvailable, bool ippAvailable, bool armPlAvailable, DspBackend expected)
    {
        Assert.Equal(expected, DspBackendSupport.SelectAutomaticCpuBackend(
            command, ippProbe: () => ippAvailable, vdspProbe: () => vdspAvailable, armPlProbe: () => armPlAvailable));
    }

    [Fact]
    public void VdspIsTheNativeVhsPreviewDefault()
    {
        RequireVdsp();
        AssertPreviewSelection(DspBackend.VdspFast);
    }

    [Fact]
    public void ArmPlIsTheNativeVhsPreviewDefault()
    {
        RequireArmPl();
        AssertPreviewSelection(DspBackend.ArmPlFast);
    }

    private static void AssertPreviewSelection(DspBackend automaticBackend)
    {
        var parser = new CommandLineParser();
        foreach (DspBackend backend in new[] { DspBackend.Automatic, automaticBackend, DspBackend.Exact })
        {
            string[] flags = backend == DspBackend.Automatic
                ? [] : ["--dsp-backend", DspBackendParser.ToCommandLineValue(backend)];
            ParsedCommand command = parser.Parse(CliSpecs.Vhs, ["--preview-server", .. flags, "capture.s16"]);
            var cliPreview = new FileDecodeRequest(command);
            FileDecodeRequest embeddedPreview = FileDecodeRequest.ForPreviewFile(
                CliSpecs.Vhs, "capture.s16", true, 40_000_000, backend, null);

            foreach (FileDecodeRequest request in new[] { cliPreview, embeddedPreview })
            {
                using DecodeSession session = DecodeSessionFactory.Create(
                    PreviewDecodeCommandFactory.CreateFastTemplate(request));
                Assert.Equal(backend == DspBackend.Automatic ? automaticBackend : backend, session.ExecutionOptions.DspBackend);
            }
        }
    }

    private static Func<int, IVhsRealFftPlan> SelectFactory(bool useIpp)
    {
        if (useIpp)
        {
            IppTestRuntime.Require();
            return VhsRealFftPlans.CreateIpp;
        }
        return VhsRealFftPlans.CreateManaged;
    }

    private static Func<int, IVhsRealFftPlan> SelectVdspFactory()
    {
        RequireVdsp();
        return length => new VdspVhsRealFftPlan(length);
    }

    private static Func<int, IVhsRealFftPlan> SelectArmPlFactory()
    {
        RequireArmPl();
        return length => new ArmPlVhsRealFftPlan(length);
    }

    private static void RequireVdsp()
        => TestCapability.Require(
            VdspVhsRealFftPlan.IsSupported,
            Environment.GetEnvironmentVariable("VHSDECODE_REQUIRE_VDSP") == "1",
            "vDSP requires native macOS ARM64.");

    private static void RequireArmPl()
        => TestCapability.Require(
            ArmPlVhsRealFftPlan.IsAvailable(),
            Environment.GetEnvironmentVariable("VHSDECODE_REQUIRE_ARMPL") == "1",
            "ArmPL is unavailable.");

    private static byte[] BuildRfBlock(int length)
    {
        var pcm = new byte[length * sizeof(short)];
        for (int i = 0; i < length; i++)
        {
            double sample = 12_000.0 * Math.Cos(Math.Tau * 0.1 * i + 0.12 * Math.Sin(0.031 * i));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * sizeof(short)), (short)Math.Round(sample));
        }
        return pcm;
    }

    private static void AssertChannel(double[] expected, double[] actual)
    {
        Assert.NotEmpty(expected);
        Assert.Equal(expected.Length, actual.Length);
        double tolerance = 1e-12 * Math.Max(1.0, expected.Max(value => Math.Abs(value)));
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.InRange(Math.Abs(actual[i] - expected[i]), 0.0, tolerance);
        }
    }

    private sealed class RecordingPlan(
        IVhsRealFftPlan inner, Func<bool, int, Exception?>? forwardFailure = null) : IVhsRealFftPlan
    {
        public int BorrowedForwards { get; private set; }
        public int OwnedForwards { get; private set; }
        public int Inverses { get; private set; }
        public int Disposals { get; private set; }

        public void Forward(ReadOnlySpan<double> input, Complex[] output)
        {
            BorrowedForwards++;
            if (forwardFailure?.Invoke(false, BorrowedForwards) is { } failure)
            {
                throw failure;
            }

            inner.Forward(input, output);
        }

        public void ForwardOwned(double[] input, Complex[] output)
        {
            OwnedForwards++;
            if (forwardFailure?.Invoke(true, OwnedForwards) is { } failure)
            {
                throw failure;
            }

            inner.ForwardOwned(input, output);
            Array.Fill(input, double.NaN);
        }

        public void Inverse(ReadOnlySpan<Complex> input, double[] output)
        {
            Inverses++;
            inner.Inverse(input, output);
        }

        public void Dispose()
        {
            Disposals++;
            inner.Dispose();
        }
    }
}
