using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class LaserDiscNativeBackendTests
{
    [Theory]
    [InlineData(DspBackend.VdspFast, "--pal", true, true)]
    [InlineData(DspBackend.VdspFast, "--ntsc", true, true)]
    [InlineData(DspBackend.VdspFast, "--ntsc", false, true)]
    [InlineData(DspBackend.VdspFast, "--pal", true, false)]
    [InlineData(DspBackend.ArmPlFast, "--pal", true, true)]
    [InlineData(DspBackend.ArmPlFast, "--ntsc", true, true)]
    [InlineData(DspBackend.ArmPlFast, "--ntsc", false, true)]
    [InlineData(DspBackend.ArmPlFast, "--pal", true, false)]
    [InlineData(DspBackend.IppFast, "--pal", true, true)]
    [InlineData(DspBackend.IppFast, "--ntsc", true, true)]
    public void NativeComplexRouteProducesVideoAndRequestedAudio(
        DspBackend backend, string standard, bool digital, bool analog)
    {
        Require(backend);
        using DecodeSession reference = CreateSession(DspBackend.Exact, standard, digital, analog);
        using DecodeSession candidate = CreateSession(backend, standard, digital, analog);
        Assert.Null(reference.Pipeline.ComplexFftBackend);
        Assert.Equal(backend, candidate.Pipeline.ComplexFftBackend);
        Assert.Equal(reference.Pipeline.CanOmitEnvelopeForOwnedImmediateLaserDisc,
            candidate.Pipeline.CanOmitEnvelopeForOwnedImmediateLaserDisc);

        var rf = new double[reference.BlockLength];
        double phase = 0;
        for (int i = 0; i < rf.Length; i++)
        {
            phase += Math.Tau * (7_500_000.0 + 475_000.0 * Math.Sin(i / 251.0)) / 40_000_000.0;
            rf[i] = 12_000.0 * Math.Cos(phase)
                + 700.0 * Math.Cos(Math.Tau * 2_300_000.0 * i / 40_000_000.0)
                + 550.0 * Math.Cos(Math.Tau * 2_850_000.0 * i / 40_000_000.0)
                + 250.0 * Math.Sin(Math.Tau * 1_200_000.0 * i / 40_000_000.0);
        }

        RfDemodulatedBlock first = reference.Pipeline.DecodePreparedBlock(rf).Demodulated;
        RfDemodulatedBlock second = candidate.Pipeline.DecodePreparedBlock(rf).Demodulated;
        AssertClose(first.Video, second.Video);
        if (digital)
        {
            short[] left = Assert.IsType<short[]>(first.Efm);
            short[] right = Assert.IsType<short[]>(second.Efm);
            Assert.NotEmpty(left);
            Assert.Contains(left, sample => sample != 0);
            Assert.Equal(left.Length, right.Length);
            for (int i = 0; i < left.Length; i++)
            {
                Assert.InRange(Math.Abs(left[i] - right[i]), 0, 1);
            }
        }
        else
        {
            Assert.Null(first.Efm);
            Assert.Null(second.Efm);
        }

        if (analog)
        {
            var left = Assert.IsType<LaserDiscAnalogAudioBlock>(first.AnalogAudio);
            var right = Assert.IsType<LaserDiscAnalogAudioBlock>(second.AnalogAudio);
            Assert.Equal(left.DecimationFactor, right.DecimationFactor);
            AssertClose(left.Left, right.Left);
            AssertClose(left.Right, right.Right);
        }
        else
        {
            Assert.Null(first.AnalogAudio);
            Assert.Null(second.AnalogAudio);
        }
    }

    [Theory]
    [InlineData(DspBackend.VdspFast)]
    [InlineData(DspBackend.ArmPlFast)]
    [InlineData(DspBackend.IppFast)]
    public void EmbeddedTbcFilePreviewUsesTheSameNativeLaserDiscPlan(DspBackend backend)
    {
        Require(backend);
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ld-native-preview-");
        string path = Path.Combine(directory.FullName, "disc.s16");
        try
        {
            File.WriteAllBytes(path, OwnedLaserDiscDefaultRunnerTests.BuildPalLaserDiscRf());
            var referenceOptions = new PreviewFieldOptions(path, PreviewSourceFormat.LaserDisc,
                PreviewVideoStandard.Pal, FieldCount: 2, Backend: DspBackend.Exact, IncludeTbcSamples: true);
            PreviewFieldOptions options = referenceOptions with { Backend = backend };
            CancellationToken ct = TestContext.Current.CancellationToken;
            PreviewTbcFilePlan plan = PreviewTbcFilePlan.Create(new PreviewFileOptions(
                path, PreviewSourceFormat.LaserDisc, PreviewVideoStandard.Pal, Backend: backend), ct);
            using (DecodeSession session = DecodeSessionFactory.Create(plan.Window))
            {
                Assert.Equal(backend, session.Pipeline.ComplexFftBackend);
            }

            var reference = new List<PreviewField>();
            var candidate = new List<PreviewField>();
            Assert.Equal(2, PreviewFileDecoder.DecodeFields(referenceOptions, reference.Add, ct));
            Assert.Equal(2, PreviewFileDecoder.DecodeFields(options, candidate.Add, ct));
            for (int i = 0; i < reference.Count; i++)
            {
                PreviewField first = reference[i];
                PreviewField second = candidate[i];
                Assert.Equal(first.Timestamp, second.Timestamp);
                Assert.Equal(first.IsTopField, second.IsTopField);
                Assert.Equal(first.RasterRect, second.RasterRect);
                Assert.Equal(first.ActiveVideoRect, second.ActiveVideoRect);
                Assert.Equal(first.TbcUnitsPerIre, second.TbcUnitsPerIre);
                Assert.Equal(first.TbcZeroIre, second.TbcZeroIre);
                ReadOnlySpan<ushort> left = first.TbcSamples.Span;
                ReadOnlySpan<ushort> right = second.TbcSamples.Span;
                Assert.Equal(first.Width * first.Height, left.Length);
                Assert.Equal(left.Length, right.Length);
                int maximum = 0;
                double squareSum = 0;
                for (int j = 0; j < left.Length; j++)
                {
                    int delta = Math.Abs(left[j] - right[j]);
                    maximum = Math.Max(maximum, delta);
                    squareSum += (double)delta * delta;
                }

                Assert.InRange(maximum, 0, 8192);
                Assert.InRange(Math.Sqrt(squareSum / left.Length), 0, first.TbcUnitsPerIre * 0.1);
            }
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    private static DecodeSession CreateSession(DspBackend backend, string standard, bool digital, bool analog)
    {
        var args = new List<string> { standard, "--dsp-backend", DspBackendParser.ToCommandLineValue(backend) };
        if (!digital)
        {
            args.Add("--noEFM");
        }
        if (!analog)
        {
            args.Add("--disable_analog_audio");
        }
        args.AddRange(["capture.s16", "out"]);
        return DecodeSessionFactory.Create(new CommandLineParser().Parse(CliSpecs.LaserDisc, [.. args]));
    }

    private static void AssertClose(double[] first, double[] second)
    {
        Assert.NotEmpty(first);
        Assert.Equal(first.Length, second.Length);
        double peak = Math.Max(1.0, first.Max(value => Math.Abs(value)));
        double maximum = 0;
        for (int i = 0; i < first.Length; i++)
        {
            Assert.True(double.IsFinite(first[i]) && double.IsFinite(second[i]));
            maximum = Math.Max(maximum, Math.Abs(first[i] - second[i]));
        }
        Assert.InRange(maximum, 0.0, 2.5e-7 * peak);
    }

    private static void Require(DspBackend backend)
    {
        if (backend == DspBackend.IppFast)
        {
            IppTestRuntime.Require();
            return;
        }
        if (backend == DspBackend.VdspFast)
        {
            Assert.SkipUnless(Environment.GetEnvironmentVariable("VHSDECODE_REQUIRE_VDSP") == "1"
                || VdspComplexFft64Plan.IsAvailable(), "Requires a native vDSP complex FFT.");
            Assert.True(VdspComplexFft64Plan.IsAvailable());
        }
        else
        {
            Assert.SkipUnless(Environment.GetEnvironmentVariable("VHSDECODE_REQUIRE_ARMPL") == "1"
                || ArmPlComplexFft64Plan.IsAvailable(), "Requires a native ArmPL complex FFT.");
            Assert.True(ArmPlComplexFft64Plan.IsAvailable());
        }
    }
}
