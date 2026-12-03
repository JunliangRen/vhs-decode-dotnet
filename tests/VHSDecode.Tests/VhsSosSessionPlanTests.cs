using System.Runtime.InteropServices;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;
using VHSDecode.Preview;
using VHSDecode.Tests.Ipp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class VhsSosSessionPlanTests
{
    private static readonly SosSection ZeroFilter = new(0, 0, 0, 1, 0, 0);

    [Theory]
    [InlineData("--pal", "20")]
    [InlineData("--ntsc", "40")]
    public void PrivateFileSessionUsesPlansAndPublicSessionObservesLiveCoefficients(string system, string rate)
    {
        ParsedCommand command = ParseFile(system, rate);
        using DecodeSession publicSession = DecodeSessionFactory.Create(command);
        using DecodeSession ownedSession = DecodeFileExecution.CreatePrivateDefaultRunnerSession(
            command, isRequestedExact: true, out _);
        Assert.False(publicSession.Pipeline.UsesManagedVhsEnvelopeSosPlan);
        Assert.False(publicSession.Pipeline.UsesManagedVhsChromaSosPlan);
        Assert.True(ownedSession.Pipeline.UsesManagedVhsEnvelopeSosPlan);
        Assert.True(ownedSession.Pipeline.UsesManagedVhsChromaSosPlan);
        Assert.Single(ownedSession.Filters.VhsEnvelopeSos!);
        Assert.Equal(4, ownedSession.Filters.ChromaBurstSos!.Length);

        double[] input = BuildSignal(publicSession.BlockLength, publicSession.DecodeSampleRateHz);
        RfDemodulatedBlock live = publicSession.Pipeline.DecodePreparedBlock(input.ToArray(), reportDiagnostics: false).Demodulated;
        RfDemodulatedBlock planned = ownedSession.Pipeline.DecodePreparedBlock(input.ToArray(), reportDiagnostics: false).Demodulated;

        Assert.Contains(live.Envelope, value => value > 0);
        double[] chroma = Assert.IsType<double[]>(live.Chroma);
        Assert.Contains(chroma, value => value != 0);
        AssertSameBits(live.Envelope, planned.Envelope);
        AssertSameBits(chroma, Assert.IsType<double[]>(planned.Chroma));

        RfPipelineBlock liveCompact = publicSession.Pipeline.DecodePreparedStreamBlock(input.ToArray(), reportDiagnostics: false);
        try
        {
            RfPipelineBlock plannedCompact = ownedSession.Pipeline.DecodePreparedStreamBlock(input.ToArray(), reportDiagnostics: false);
            try
            {
                AssertSameBits(liveCompact.Demodulated.Envelope, plannedCompact.Demodulated.Envelope);
                var expected = Assert.IsType<float[]>(liveCompact.Demodulated.ChromaFloat32);
                var actual = Assert.IsType<float[]>(plannedCompact.Demodulated.ChromaFloat32);
                Assert.True(MemoryMarshal.AsBytes(expected.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.AsSpan())));
            }
            finally
            {
                ownedSession.Pipeline.ReleaseStreamBlock(plannedCompact);
            }
        }
        finally
        {
            publicSession.Pipeline.ReleaseStreamBlock(liveCompact);
        }

        using var callerPipeline = new RfBlockDecodePipeline(
            new Int16SampleLoader(), publicSession.Filters, publicSession.DecodeSampleRateHz, publicSession.FilterOptions);
        Assert.False(callerPipeline.UsesManagedVhsEnvelopeSosPlan);
        Assert.False(callerPipeline.UsesManagedVhsChromaSosPlan);
        Array.Fill(publicSession.Filters.VhsEnvelopeSos!, ZeroFilter);
        Array.Fill(publicSession.Filters.ChromaBurstSos!, ZeroFilter);
        RfDemodulatedBlock edited = publicSession.Pipeline.DecodePreparedBlock(input.ToArray(), reportDiagnostics: false).Demodulated;
        Assert.All(edited.Envelope, value => Assert.Equal(0.0, value));
        Assert.All(Assert.IsType<double[]>(edited.Chroma), value => Assert.Equal(0.0, value));

        RfDemodulatedBlock editedCaller = callerPipeline.DecodePreparedBlock(input.ToArray(), reportDiagnostics: false).Demodulated;
        Assert.All(editedCaller.Envelope, value => Assert.Equal(0.0, value));
        Assert.All(Assert.IsType<double[]>(editedCaller.Chroma), value => Assert.Equal(0.0, value));
    }

    [Theory]
    [InlineData("--pal", "40")]
    [InlineData("--ntsc", "20")]
    public void PreviewProbeAndBoundWindowsOwnManagedPlans(string system, string rate)
    {
        ParsedCommand command = new CommandLineParser().Parse(CliSpecs.Vhs,
            [system, "--frequency", rate, "--preview-server", "--compat-version", "v0.4.0",
             "--dsp-backend", "exact", "--threads", "1", "input.s16"]);
        PreviewDecodeSourcePlan preview = PreviewDecodeCommandFactory.PlanSource(new FileDecodeRequest(command));
        using DecodeSession probe = DecodeSessionFactory.OpenPreviewSource(preview.Template, out var source);
        using DecodeSession window = DecodeSessionFactory.CreateForPreviewWindow(
            source, new FileDecodeWindow(StartSourceSample: 0, FrameCount: 2));

        Assert.True(probe.Pipeline.UsesManagedVhsEnvelopeSosPlan);
        Assert.True(probe.Pipeline.UsesManagedVhsChromaSosPlan);
        Assert.True(window.Pipeline.UsesManagedVhsEnvelopeSosPlan);
        Assert.True(window.Pipeline.UsesManagedVhsChromaSosPlan);
    }

    [Theory]
    [InlineData("current", false)]
    [InlineData("v0.4.0", true)]
    public void FrequencyDomainAndAfcChromaKeepTheirExistingRoutes(string profile, bool afc)
    {
        var args = new List<string> { "--pal", "--frequency", "40", "--no_resample", "--threads", "1",
            "--dsp-backend", "exact", "--compat-version", profile };
        if (afc)
        {
            args.Add("--cafc");
        }
        args.AddRange(["input.s16", "output"]);
        ParsedCommand command = new CommandLineParser().Parse(CliSpecs.Vhs, args.ToArray());
        using DecodeSession session = DecodeSessionFactory.Create(new FileDecodeRequest(command));

        Assert.True(session.Pipeline.UsesManagedVhsEnvelopeSosPlan);
        Assert.False(session.Pipeline.UsesManagedVhsChromaSosPlan);
        Assert.Equal(afc, session.FilterOptions.UseChromaAfc);
        if (!afc)
        {
            Assert.NotNull(session.Filters.CurrentChromaBlockGain);
        }
    }

    [Fact]
    public void PrivateIppSessionKeepsNativeSosPools()
    {
        IppTestRuntime.Require();
        using DecodeSession session = DecodeSessionFactory.Create(new FileDecodeRequest(ParseFile("--pal", "40", "ipp-fast")));
        Assert.True(session.Pipeline.UsesIppVhsEnvelopeSos);
        Assert.False(session.Pipeline.UsesManagedVhsEnvelopeSosPlan);
        Assert.False(session.Pipeline.UsesManagedVhsChromaSosPlan);
    }

    private static ParsedCommand ParseFile(string system, string rate, string backend = "exact")
        => new CommandLineParser().Parse(CliSpecs.Vhs,
            [system, "--frequency", rate, "--no_resample", "--threads", "1",
             "--compat-version", "v0.4.0", "--dsp-backend", backend, "input.s16", "output"]);

    private static double[] BuildSignal(int length, double rate)
    {
        var signal = new double[length];
        for (int i = 0; i < length; i++)
        {
            double time = i / rate;
            signal[i] = 12_000.0 * Math.Sin(time * 2 * Math.PI * 4_000_000.0)
                + 1_400.0 * Math.Cos(time * 2 * Math.PI * 650_000.0);
        }

        return signal;
    }

    private static void AssertSameBits(double[] expected, double[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        Assert.True(MemoryMarshal.AsBytes(expected.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.AsSpan())));
    }
}
