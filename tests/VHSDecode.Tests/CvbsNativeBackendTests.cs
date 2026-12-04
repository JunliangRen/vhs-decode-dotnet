using System.Buffers.Binary;
using System.Numerics;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class CvbsNativeBackendTests
{
    private const double SampleRateHz = 40_000_000;

    [Theory]
    [InlineData("ipp-fast", "PAL", "standard")]
    [InlineData("ipp-fast", "NTSC", "vhd")]
    [InlineData("vdsp-fast", "PAL", "standard")]
    [InlineData("vdsp-fast", "NTSC", "standard")]
    [InlineData("vdsp-fast", "PAL", "50ohms")]
    [InlineData("vdsp-fast", "NTSC", "50ohms")]
    [InlineData("vdsp-fast", "NTSC", "vhd")]
    [InlineData("vdsp-fast", "NTSC", "manual")]
    [InlineData("armpl-fast", "PAL", "standard")]
    [InlineData("armpl-fast", "NTSC", "standard")]
    [InlineData("armpl-fast", "PAL", "50ohms")]
    [InlineData("armpl-fast", "NTSC", "50ohms")]
    [InlineData("armpl-fast", "NTSC", "vhd")]
    [InlineData("armpl-fast", "NTSC", "manual")]
    public void CvbsNativeRealFftPreservesReceiverRoutingAndRfStages(string backend, string standard, string mode)
    {
        RequireNativeBackend(backend);

        using DecodeSession exact = CreateSession("exact", standard, mode);
        using DecodeSession native = CreateSession(backend, standard, mode);
        Assert.Equal(DspBackendParser.Parse(backend), native.Pipeline.ActiveDspBackend);
        Assert.Equal(standard, native.System);
        Assert.Equal(mode is "50ohms" or "vhd", native.TbcRenderer.UseCvbsReceiver);
        Assert.Equal(mode == "vhd", native.TbcRenderer.CaptureCvbsBlanking);
        Assert.Equal(mode == "vhd", native.RestoreVhdCvbsLuma);

        byte[] input = BuildCvbsBlock(native.BlockLength, standard);
        RfDemodulatedBlock expected = Decode(exact, input);
        RfDemodulatedBlock actual = Decode(native, input);

        Assert.Equal(native.BlockLength, actual.Video.Length);
        Assert.Empty(actual.Analytic);
        AssertClose(expected.DemodRaw, actual.DemodRaw, 2e-11, "CVBS reconstruction");
        AssertClose(expected.Video, actual.Video, 2e-11, "CVBS luma");
        AssertClose(expected.VideoLowPass, actual.VideoLowPass, 2e-11, "CVBS sync low-pass");
        AssertClose(expected.Envelope, actual.Envelope, 2e-11, "CVBS envelope");
        if (expected.VideoBurst is { } expectedBurst)
        {
            // CVBS stores this plane after rounding to float32.
            AssertClose(expectedBurst, Assert.IsType<double[]>(actual.VideoBurst), 1.2e-7, "CVBS burst");
        }
        else
        {
            Assert.Null(actual.VideoBurst);
        }
    }

    [Theory]
    [InlineData("ipp-fast")]
    [InlineData("vdsp-fast")]
    [InlineData("armpl-fast")]
    public void CvbsReconstructionMatchesAnIndependentNativeFftPlan(string backend)
    {
        RequireNativeBackend(backend);

        using DecodeSession session = CreateSession(backend, "PAL", "standard");
        byte[] input = BuildCvbsBlock(session.BlockLength, "PAL");
        using var stream = new MemoryStream(input, writable: false);
        RfPipelineBlock decoded = Assert.IsType<RfPipelineBlock>(
            session.Pipeline.DecodeBlockWithInput(stream, 0, session.BlockLength));

        var spectrum = new Complex[(session.BlockLength / 2) + 1];
        var reconstructed = new double[session.BlockLength];
        var createPlan = VhsRealFftPlans.GetNativePlanFactory(DspBackendParser.Parse(backend));
        Assert.NotNull(createPlan);
        using IVhsRealFftPlan plan = createPlan(session.BlockLength);
        plan.Forward(decoded.Input, spectrum);
        plan.Inverse(spectrum, reconstructed);
        Assert.Equal(reconstructed, decoded.Demodulated.DemodRaw);
    }

    private static void RequireNativeBackend(string backend)
    {
        switch (backend)
        {
            case "ipp-fast":
                IppTestRuntime.Require();
                break;
            case "vdsp-fast":
                TestCapability.Require(
                    VdspVhsRealFftPlan.IsAvailable(),
                    Environment.GetEnvironmentVariable("VHSDECODE_REQUIRE_VDSP") == "1",
                    "vDSP requires native macOS ARM64.");
                break;
            case "armpl-fast":
                TestCapability.Require(
                    ArmPlVhsRealFftPlan.IsAvailable(),
                    Environment.GetEnvironmentVariable("VHSDECODE_REQUIRE_ARMPL") == "1",
                    "ArmPL is unavailable.");
                break;
        }
    }

    private static DecodeSession CreateSession(string backend, string standard, string mode)
    {
        string[] routeOptions = mode switch
        {
            "50ohms" => ["--50ohms"],
            "vhd" => ["--tf", "VHD"],
            "manual" => ["--no_auto_sync", "--ct", "--notch", "4.75"],
            _ => []
        };
        string systemOption = standard == "PAL" ? "--pal" : "--ntsc";
        ParsedCommand command = new CommandLineParser().Parse(CliSpecs.Cvbs,
            [systemOption, "--dsp-backend", backend, .. routeOptions, "input.s16", "output"]);
        return DecodeSessionFactory.Create(command);
    }

    private static RfDemodulatedBlock Decode(DecodeSession session, byte[] input)
    {
        using var stream = new MemoryStream(input, writable: false);
        return Assert.IsType<RfDemodulatedBlock>(session.Pipeline.DecodeBlock(stream, 0, session.BlockLength));
    }

    private static byte[] BuildCvbsBlock(int length, string standard)
    {
        int linePeriod = standard == "PAL" ? 2560 : 2542;
        double burstFrequency = standard == "PAL" ? 4_433_618.75 : 315e6 / 88;
        var pcm = new byte[length * sizeof(short)];
        for (int i = 0; i < length; i++)
        {
            int inLine = i % linePeriod;
            double sample = inLine switch
            {
                < 188 => -11_000,
                >= 224 and < 324 => 3_000 * Math.Sin(Math.Tau * burstFrequency / SampleRateHz * i),
                > 400 => 7_000 + 2_100 * Math.Sin(0.19 * i) + 900 * Math.Cos(0.071 * i),
                _ => 0
            };
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * sizeof(short)), (short)Math.Round(sample));
        }
        return pcm;
    }

    private static void AssertClose(double[] expected, double[] actual, double relativeLimit, string label)
    {
        Assert.Equal(expected.Length, actual.Length);
        double peak = 1;
        double maximumDelta = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            peak = Math.Max(peak, Math.Abs(expected[i]));
            maximumDelta = Math.Max(maximumDelta, Math.Abs(actual[i] - expected[i]));
        }
        double limit = relativeLimit * peak;
        Assert.True(maximumDelta <= limit, $"{label}: max delta {maximumDelta:R}, limit {limit:R}");
    }
}
