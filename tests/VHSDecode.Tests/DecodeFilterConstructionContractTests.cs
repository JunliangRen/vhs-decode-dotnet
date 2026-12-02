using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using Xunit;

namespace VHSDecode.Tests;

public sealed class DecodeFilterConstructionContractTests
{
    private const double RfRate = 40_000_000.0;
    private const int TapeLength = 8192;
    private const int DiscLength = 32_768;

    // Anchors captured from the unmodified #301 merge (2dda2db). Both parts of
    // each complex bin matter. Tolerances allow platform libm variation.
    [Theory]
    [InlineData("PAL", "VHS", false, false, true, false)]
    [InlineData("PAL", "VHS", false, true, true, false)]
    [InlineData("PAL", "VHS", true, false, true, true)]
    [InlineData("PAL", "VHS", true, true, true, false)]
    [InlineData("NTSC", "VHS", false, false, true, false)]
    [InlineData("NTSC", "VHS", false, true, true, false)]
    [InlineData("NTSC", "VHS", true, false, true, true)]
    [InlineData("NTSC", "VHS", true, true, true, false)]
    [InlineData("NTSC", "BETAMAX", true, false, true, true)]
    [InlineData("NTSC", "BETAMAX", true, true, true, false)]
    [InlineData("NTSC", "BETAMAX", true, false, false, true)]
    public void TapeBuildKeepsConfiguredBurstAndPrecomputedGainIndependent(
        string system, string tape, bool current, bool afc, bool notch, bool hasStaticGain)
    {
        FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters(system, tape, "sp");
        var options = new DecodeFilterOptions(UseChromaAfc: afc, VideoNotchHz: notch ? 620_000 : null)
        {
            UseCurrentVhsFilters = current
        };
        DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(parameters, RfRate, TapeLength, options);
        TapeAnchors expected = (system, tape) switch
        {
            ("PAL", "VHS") => new(
                0.30989315668564493, new(-0.12283224585950285, 0.08071551326494995),
                0.9991012006451122, 0.2800733369859524, -1.6795145604752393, -1.3013126349819535),
            ("NTSC", "VHS") => new(
                0.27167096390073636, new(-0.12283224592856706, 0.08071551331033344),
                0.9979580433612064, 0.2797528810851922, -1.7052589311779383, -1.334366910655809),
            _ => new(
                notch ? 0.7436710281794262 : 0.7437383822729208,
                new(-0.21588578892541746, 0.0314364555504356),
                0.9995848046822492, 0.28020890342944516, -1.6540490367912168, -1.2995855456419538)
        };

        AssertResponse(filters.RfVideo, filters.RfVideoMagnitude, TapeLength, 922, new(expected.RfVideo, 0));
        AssertResponse(filters.VideoLowPass05, filters.VideoLowPass05Magnitude, TapeLength, 128, expected.Sync);
        AssertResponse(filters.ChromaBurst, filters.ChromaBurstMagnitude, TapeLength, 131, new(expected.Burst, 0));
        Assert.Equal(4, Assert.IsType<SosSection[]>(filters.ChromaBurstSos).Length);
        AssertClose(expected.BurstA1, filters.ChromaBurstSos![0].A1);
        AssertClose(-0.8956747083704728, Assert.Single(Assert.IsType<SosSection[]>(filters.VhsEnvelopeSos)).A1);
        AssertClose(expected.RfTopA1, Assert.Single(Assert.IsType<SosSection[]>(filters.VhsRfTopSos)).A1);
        Assert.Equal(5, filters.ChromaOffsetSamples);
        Assert.Equal(32, filters.VideoLowPass05Offset);
        Assert.Equal(0, filters.RfHighPassOffset);
        Assert.False(filters.ChromaBurstUsesDemodulatedVideo);
        Assert.Null(filters.ChromaBurstAudioNotch);
        if (notch)
        {
            TransferFunction videoNotch = Assert.IsType<TransferFunction>(filters.ChromaBurstVideoNotch);
            AssertClose(0.9951540900914496, videoNotch.Numerator[0]);
            AssertClose(0.9903081801828992, videoNotch.Denominator[2]);
        }
        else
        {
            Assert.Null(filters.ChromaBurstVideoNotch);
        }

        if (hasStaticGain)
        {
            Complex[] gain = Assert.IsType<Complex[]>(filters.CurrentChromaBlockGain);
            Assert.Equal(TapeLength, gain.Length);
            AssertComplex(new Complex(notch ? expected.NotchedBurst : expected.Burst, 0), gain[131]);
        }
        else
        {
            Assert.Null(filters.CurrentChromaBlockGain);
        }
    }

    [Theory]
    [InlineData("PAL", 0.9994277458826518)]
    [InlineData("NTSC", 0.9986617894383454)]
    public void NativeTwentyMegahertzScalesChromaOffsetAndBypassesUnavailableRfHighPass(
        string system, double burst)
    {
        FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters(system, "VHS", "sp");
        DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(parameters, 20_000_000.0, TapeLength);
        Assert.Equal(2, filters.ChromaOffsetSamples);
        Assert.Equal(TapeLength, filters.RfHighPass.Length);
        Assert.DoesNotContain(filters.RfHighPass, value => value != Complex.One);
        AssertResponse(filters.ChromaBurst, filters.ChromaBurstMagnitude, TapeLength, 254, new(burst, 0));
    }

    [Theory]
    [InlineData("PAL", true, 0.0007285381096159766, 0.3813312054052991, 0.09385399068151508)]
    [InlineData("PAL", false, 1.4386525352519722e-6, 0.8309319245378199, -0.026279366780793595)]
    [InlineData("NTSC", true, 0.0015841112686337466, 0.30025560933007067, 0.11435182187172113)]
    [InlineData("NTSC", false, 3.3148508159211714e-6, 0.7949884971182023, -0.03231996842930868)]
    public void TapeFinalChromaAndAfcKeepTransferFunctionAndSosCoefficients(
        string system, bool colorUnder, double b0, double lastDenominator, double sosA1)
    {
        FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters(system, "VHS", "sp");
        double outputRate = parameters.SysParams.GetProperty("fsc_mhz").GetDouble() * 4_000_000.0;
        TransferFunction final = Assert.IsType<TransferFunction>(
            DecodeFilterSetBuilder.BuildChromaFinalFilter(parameters, outputRate, colorUnder));
        SosSection[] finalSos = Assert.IsType<SosSection[]>(
            DecodeFilterSetBuilder.BuildChromaFinalSosFilter(parameters, outputRate, colorUnder));
        Assert.Equal(9, final.Numerator.Length);
        Assert.Equal(9, final.Denominator.Length);
        Assert.Equal(4, finalSos.Length);
        AssertClose(b0, final.Numerator[0]);
        AssertClose(lastDenominator, final.Denominator[^1]);
        AssertClose(b0, finalSos[0].B0);
        AssertClose(sosA1, finalSos[0].A1);

        TransferFunction afc = DecodeFilterSetBuilder.BuildChromaAfcBandPassFilter(parameters, RfRate);
        SosSection[] afcSos = DecodeFilterSetBuilder.BuildChromaAfcBandPassSosFilter(parameters, RfRate);
        ChromaAfcMeasurementFilterSet measure = DecodeFilterSetBuilder.BuildChromaAfcMeasurementFilters(parameters, outputRate);
        bool pal = system == "PAL";
        Assert.Equal(9, afc.Numerator.Length);
        Assert.Equal(9, afc.Denominator.Length);
        Assert.Equal(4, afcSos.Length);
        AssertClose(pal ? 0.6005390718453385 : 0.6258345049312948, afc.Denominator[^1]);
        AssertClose(pal ? -1.6795145604752393 : -1.7052589311779383, afcSos[0].A1);
        Assert.Equal(4, measure.HighPass.Length);
        Assert.Equal(4, measure.LowPass.Length);
        AssertClose(pal ? 0.9469959931528826 : 0.9314733846982023, measure.HighPass[0].B0);
        AssertClose(pal ? 0.011784756166198283 : 0.01800159775987068, measure.LowPass[0].B0);
    }

    [Theory]
    [InlineData("PAL", true, false, null)]
    [InlineData("PAL", false, true, 0.5)]
    [InlineData("NTSC", true, true, 0.5)]
    [InlineData("NTSC", false, false, null)]
    public void LaserDiscMtfReferencesAndAudioFollowTheirIndependentOptions(
        string system, bool digital, bool analog, double? mtf)
    {
        FormatParameterSet parameters = FormatCatalog.Default.GetLaserDiscParameters(system, lowBand: false);
        var options = new DecodeFilterOptions(
            LdDecodeDigitalAudio: digital, LdDecodeAnalogAudio: analog, LdMtfLevel: mtf);
        DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(parameters, RfRate, DiscLength, options);
        bool pal = system == "PAL";
        AssertResponse(filters.RfVideo, filters.RfVideoMagnitude, DiscLength, 3500,
            pal ? new(0.8732647184146968, 0.40918377213429546) : new(0.4457472297558028, 0.6710521858483383));
        AssertResponse(filters.LdVideoBurst, filters.LdVideoBurstMagnitude, DiscLength, 2933,
            pal ? new(0.016875119364366937, -0.008068852123123886) : new(0.2266378043737536, -0.3098831681217728));
        if (pal)
        {
            AssertResponse(filters.LdVideoPilot, filters.LdVideoPilotMagnitude, DiscLength, 307,
                new(0.002976649604225292, 0.0028849828638488127));
        }
        else
        {
            Assert.Null(filters.LdVideoPilot);
            Assert.Null(filters.LdVideoPilotMagnitude);
        }

        Assert.Equal(32, filters.VideoLowPass05Offset);
        Assert.Equal(40, filters.LdVideoBurstOffset);
        Assert.Equal(3, filters.RfHighPassOffset);
        AssertClose(pal ? 11.672587799617304 : 13.391801667275558, filters.LdVideoWhiteOffset);
        AssertClose(pal ? 11.684516626231016 : 13.363540156785348, filters.LdVideoSyncOffset);
        Assert.Null(filters.CvbsVideoBurst);
        Assert.Null(filters.ChromaBurst);
        Assert.Null(filters.LdAc3);
        Assert.Null(filters.LdAc3Magnitude);

        if (mtf is not null)
        {
            AssertResponse(filters.RfMtf, filters.RfMtfMagnitude, DiscLength, 4096,
                pal ? new(0.923140531908549, 0.2140136909758778) : new(0.8710820051858953, 0.12531720993863882));
        }
        else
        {
            Assert.Equal(DiscLength, filters.RfMtf.Length);
            Assert.DoesNotContain(filters.RfMtf, value => value != Complex.One);
        }

        if (digital)
        {
            AssertResponse(filters.LdEfm, filters.LdEfmMagnitude, DiscLength, 778,
                new(0.5826008396772593, 8.219398159150531));
            Assert.Equal(Complex.Zero, filters.LdEfm![1600]);
        }
        else
        {
            Assert.Null(filters.LdEfm);
            Assert.Null(filters.LdEfmMagnitude);
        }

        if (analog)
        {
            LaserDiscAnalogAudioFilterSet audio = Assert.IsType<LaserDiscAnalogAudioFilterSet>(filters.LdAnalogAudio);
            Assert.Equal(32, audio.DecimationFactor);
            AssertAnalogChannel(audio.Left, pal ? 304 : 1629,
                pal ? 683593.75 : 2301136.3636363638,
                pal ? new(-0.39652841051758225, -0.4498288324258827) : new(1.3546703255122696, 0.4470905130549784));
            AssertAnalogChannel(audio.Right, pal ? 618 : 2048,
                pal ? 1066406.25 : 2812500,
                pal ? new(-0.28574765675228686, 0.5383148281320009) : new(0.29995145372630866, -1.3957126314667754));
        }
        else
        {
            Assert.Null(filters.LdAnalogAudio);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfiguredAc3UsesItsCarrierWithoutDependingOnEfm(bool digital)
    {
        FormatParameterSet source = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: false);
        JsonObject sys = JsonNode.Parse(source.SysParams.GetRawText())!.AsObject();
        sys["AC3"] = true;
        sys["audio_rfreq"] = sys["audio_rfreq_AC3"]!.GetValue<double>();
        var parameters = new FormatParameterSet(source.System, source.TapeFormat, source.TapeSpeed,
            JsonSerializer.SerializeToElement(sys), source.RfParams, source.Warnings);
        DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(parameters, RfRate, DiscLength,
            new DecodeFilterOptions(LdDecodeDigitalAudio: digital, LdDecodeAnalogAudio: true));
        AssertResponse(filters.LdAc3, filters.LdAc3Magnitude, DiscLength, 2359,
            new(0.9796733064843902, -0.20059897357755369));
        Assert.Equal(2_880_000.0, filters.LdAnalogAudio!.Right.CenterFrequencyHz);
        Assert.Equal(digital, filters.LdEfm is not null);
    }

    [Theory]
    [InlineData("PAL", 908, -0.9142094320241689, -0.4052411705277965)]
    [InlineData("NTSC", 733, -0.8790117832005565, 0.47679898964481643)]
    public void CvbsDefaultsBuildTheirOwnBurstAndSharedSyncReference(string system, int bin, double real, double imaginary)
    {
        FormatParameterSet parameters = FormatCatalog.Default.GetCvbsParameters(system);
        DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(parameters, RfRate, TapeLength);
        AssertResponse(filters.VideoLowPass05, filters.VideoLowPass05Magnitude, TapeLength, 128,
            new(-0.5351582804819048, 0));
        AssertResponse(filters.CvbsVideoBurst, filters.CvbsVideoBurstMagnitude, TapeLength, bin, new(real, imaginary));
        Assert.Equal(32, filters.VideoLowPass05Offset);
        Assert.Equal(0, filters.LdVideoBurstOffset);
        Assert.Equal(0, filters.ChromaOffsetSamples);
        Assert.Null(filters.ChromaBurst);
        Assert.Null(filters.LdVideoBurst);
        Assert.Null(filters.LdEfm);
        Assert.Null(filters.LdAnalogAudio);
    }

    [Fact]
    public void PublicBuildersKeepUnsupportedChromaAndInvalidArgumentContracts()
    {
        FormatParameterSet vhs = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
        FormatParameterSet ld = FormatCatalog.Default.GetLaserDiscParameters("PAL", lowBand: false);
        Assert.Equal("sampleRateHz", Assert.Throws<ArgumentOutOfRangeException>(
            () => DecodeFilterSetBuilder.BuildBasic(vhs, 0, TapeLength)).ParamName);
        Assert.Equal("blockLength", Assert.Throws<ArgumentException>(
            () => DecodeFilterSetBuilder.BuildBasic(vhs, RfRate, TapeLength - 1)).ParamName);
        Assert.Equal("targetMtf", Assert.Throws<ArgumentOutOfRangeException>(
            () => DecodeFilterSetBuilder.BuildLaserDiscMtf(ld, new(), double.NaN, RfRate, DiscLength)).ParamName);
        Assert.Equal("outputSampleRateHz", Assert.Throws<ArgumentOutOfRangeException>(
            () => DecodeFilterSetBuilder.BuildChromaFinalSosFilter(vhs, 0)).ParamName);
        Assert.Equal("highCutHz", Assert.Throws<ArgumentOutOfRangeException>(
            () => DecodeFilterSetBuilder.BuildChromaAfcBandPassSosFilter(60_000, RfRate / 2, 4, RfRate)).ParamName);
        Assert.Null(DecodeFilterSetBuilder.BuildChromaFinalFilter(ld, RfRate));
        Assert.Null(DecodeFilterSetBuilder.BuildChromaFinalSosFilter(ld, RfRate));
        Assert.Null(DecodeFilterSetBuilder.BuildChromaVideoNotchFilter(new(VideoNotchHz: RfRate / 2), RfRate));
    }

    private static void AssertAnalogChannel(
        LaserDiscAnalogAudioChannelFilter channel, int startBin, double centerHz, Complex stage1)
    {
        Assert.Equal(startBin, channel.LowBin);
        Assert.Equal(1024, channel.BinCount);
        Assert.Equal(1_250_000.0, channel.SliceSampleRateHz);
        AssertClose(centerHz, channel.CenterFrequencyHz);
        Assert.Equal(1024, channel.Stage1Filter.Length);
        Assert.Equal(DiscLength, channel.Stage2Filter.Length);
        AssertComplex(stage1, channel.Stage1Filter[160]);
        AssertAnalogStage2Response(channel.Stage2Filter);
    }

    private static void AssertAnalogStage2Response(ReadOnlySpan<Complex> response)
    {
        // The narrow direct-form low-pass amplifies platform differences in
        // coefficient rounding. Rebuild the fixed audio response on this runtime.
        const double sliceSampleRateHz = 1_250_000.0;
        const double nyquistHz = sliceSampleRateHz / 2.0;
        (int order, double cutoff) = IirFilterDesign.ButterworthLowPassOrder(
            20_000.0 / nyquistHz, 24_000.0 / nyquistHz, passRippleDb: 1.0, stopAttenuationDb: 9.0);
        Complex[] lowPass = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthLowPassTransferFunction(order, cutoff), DiscLength);
        Complex[] deemphasis = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.EmphasisIir(5.3e-6, 75e-6, sliceSampleRateHz), DiscLength);

        ReadOnlySpan<int> referenceBins = [200, 524, 629, 1500];
        foreach (int bin in referenceBins)
        {
            AssertComplex(lowPass[bin] * deemphasis[bin], response[bin]);
        }
    }

    private static void AssertResponse(
        Complex[]? response, double[]? magnitudes, int length, int bin, Complex expected)
    {
        Complex[] values = Assert.IsType<Complex[]>(response);
        double[] magnitude = Assert.IsType<double[]>(magnitudes);
        Assert.Equal(length, values.Length);
        Assert.Equal(length, magnitude.Length);
        AssertComplex(expected, values[bin]);
        AssertClose(expected.Magnitude, magnitude[bin]);
    }

    private static void AssertComplex(Complex expected, Complex actual)
    {
        AssertClose(expected.Real, actual.Real);
        AssertClose(expected.Imaginary, actual.Imaginary);
    }

    private static void AssertClose(double expected, double actual)
    {
        double tolerance = Math.Max(2e-11, Math.Abs(expected) * 2e-9);
        Assert.InRange(actual, expected - tolerance, expected + tolerance);
    }

    private readonly record struct TapeAnchors(
        double RfVideo, Complex Sync, double Burst, double NotchedBurst, double BurstA1, double RfTopA1);
}
