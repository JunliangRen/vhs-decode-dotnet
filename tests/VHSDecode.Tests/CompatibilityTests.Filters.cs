using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using NetMQ;
using NetMQ.Sockets;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Rf;
using VHSDecode.Core.Tbc;

using Xunit;

namespace VHSDecode.Tests;

public sealed partial class CompatibilityTests
{
[Fact(DisplayName = "RF demodulator applies sharpness EQ")]
public void RfDemodulatorAppliesSharpnessEq()
{
    const int n = 128;
    const double sampleRate = 128.0;
    double[] mixed = Enumerable.Range(0, n)
        .Select(i => 10.0
            + Math.Sin(Math.Tau * 4.0 * i / sampleRate)
            + (0.25 * Math.Sin(Math.Tau * 32.0 * i / sampleRate)))
        .ToArray();
    double[] sharpened = RfDemodulator.ApplySharpnessEq(
        mixed,
        sampleRate,
        new SharpnessEqOptions(Level: 0.5, CornerHz: 16.0, TransitionHz: 4.0, OrderLimit: 2));

    double[] dc = Enumerable.Repeat(10.0, n).ToArray();
    double[] dcSharpened = RfDemodulator.ApplySharpnessEq(
        dc,
        sampleRate,
        new SharpnessEqOptions(Level: 0.5, CornerHz: 16.0, TransitionHz: 4.0, OrderLimit: 2));
    for (int i = 10; i < dcSharpened.Length; i++)
    {
        AssertClose(10.0, dcSharpened[i], 1e-9);
    }

    AssertTrue(AmplitudeAtBin(sharpened, bin: 32) > AmplitudeAtBin(mixed, bin: 32) * 1.5);
    AssertTrue(AmplitudeAtBin(sharpened, bin: 4) < AmplitudeAtBin(mixed, bin: 4) * 1.25);
    AssertThrows<ArgumentOutOfRangeException>(() => RfDemodulator.ApplySharpnessEq(
        mixed,
        sampleRate,
        new SharpnessEqOptions(Level: 0.5, CornerHz: sampleRate / 2.0, TransitionHz: 4.0, OrderLimit: 2)));

    var statefulDemodulator = new RfDemodulator(sampleRate);
    var statefulOptions = new SharpnessEqOptions(Level: 0.5, CornerHz: 16.0, TransitionHz: 4.0, OrderLimit: 2);
    double[] firstStateful = statefulDemodulator.ApplySharpnessEqStateful(mixed, statefulOptions);
    double[] secondStateful = statefulDemodulator.ApplySharpnessEqStateful(mixed, statefulOptions);
    AssertTrue(firstStateful[..10].Where((value, index) =>
        BitConverter.DoubleToInt64Bits(value) != BitConverter.DoubleToInt64Bits(secondStateful[index])).Any());
    for (int i = 10; i < mixed.Length; i++)
    {
        AssertEqual(
            BitConverter.DoubleToInt64Bits(firstStateful[i]),
            BitConverter.DoubleToInt64Bits(secondStateful[i]));
    }

    const double vhs17Point9SampleRate = 17_900_000.0;
    const double vhs17Point9Nyquist = vhs17Point9SampleRate / 2.0;
    (int vhs17Point9Order, double vhs17Point9Cutoff) = IirFilterDesign.ButterworthLowPassOrder(
        2_620_000.0 / vhs17Point9Nyquist,
        3_120_000.0 / vhs17Point9Nyquist,
        3.0,
        30.0);
    AssertEqual(17, vhs17Point9Order);
    WindowsFrozenBitOracle.Equal(4598945745717935080L, BitConverter.DoubleToInt64Bits(vhs17Point9Cutoff));
    TransferFunction vhs17Point9Filter = IirFilterDesign.ButterworthHighPassTransferFunction(
        vhs17Point9Order,
        vhs17Point9Cutoff);
    WindowsFrozenBitOracle.Equal(
        "36079D664FA54271CD212A1CE5C8297565B6CB1713D2EE18977FEF15CEADEB74",
        DoubleBitsSha256(vhs17Point9Filter.Numerator));
    WindowsFrozenBitOracle.Equal(
        "C93A519F4E268ABB2E9155B67093F001A2360F3C9DBB3726F5F1960E21266572",
        DoubleBitsSha256(vhs17Point9Filter.Denominator));
    WindowsFrozenBitOracle.Equal(
        "CB44D5BE6BFC51F6B3EE6F192A995724A766111574C16CE70E9BF9FAB9F0A3D0",
        DoubleBitsSha256(IirFilter.SteadyStateInitialConditions(vhs17Point9Filter)));

    const double vhsSampleRate = 40_000_000.0;
    const double vhsNyquist = vhsSampleRate / 2.0;
    (int vhsOrder, double vhsCutoff) = IirFilterDesign.ButterworthLowPassOrder(
        2_620_000.0 / vhsNyquist,
        3_120_000.0 / vhsNyquist,
        3.0,
        30.0);
    TransferFunction vhsFilter = IirFilterDesign.ButterworthHighPassTransferFunction(vhsOrder, vhsCutoff);
    WindowsFrozenBitOracle.Equal(
        "D341D4551C29058C87B5EA724290B02B44DEDBCAC39573DEA73D003757979401",
        DoubleBitsSha256(vhsFilter.Numerator));
    WindowsFrozenBitOracle.Equal(
        "697B2DAF9C1DBDE7DB4B15E2EFA9CB177214A37369F6250CAC9C84F9DAF3A158",
        DoubleBitsSha256(vhsFilter.Denominator));
    WindowsFrozenBitOracle.Equal(
        "CF47B3A6CCA5F62A2DEA8D5037E2250775AD778630C00A8779059FA6DA599F30",
        DoubleBitsSha256(IirFilter.SteadyStateInitialConditions(vhsFilter)));

    double[] vhsInput = Enumerable.Range(0, 32 * 1024)
        .Select(i => 3_000_000.0 + (((i * 37.0) % 101.0) * 1_000.0))
        .ToArray();
    double[] vhsSharpened = RfDemodulator.ApplySharpnessEq(
        vhsInput,
        vhsSampleRate,
        new SharpnessEqOptions(0.5, 2_620_000.0, 500_000.0, 20));
    WindowsFrozenBitOracle.Equal(
        "CC66AFB0124BAFA71F6606042456182217602B640B095F6C5D36A5E24EBF9A63",
        DoubleBitsSha256(vhsSharpened));
}

[Fact(DisplayName = "RF demodulator applies nonlinear deemphasis")]
public void RfDemodulatorAppliesNonlinearDeemphasis()
{
    const int n = 128;
    const double sampleRate = 128.0;
    double[] video = Enumerable.Range(0, n)
        .Select(i => Math.Sin(Math.Tau * 4.0 * i / sampleRate)
            + Math.Sin(Math.Tau * 32.0 * i / sampleRate))
        .ToArray();
    Complex[] videoSpectrum = FastFourierTransform.Forward(video);
    var options = new NonlinearDeemphasisOptions(
        HighPassHz: 16.0,
        BandPassUpperHz: null,
        Order: 2,
        LimitLow: -0.25,
        LimitHigh: 0.25);
    string originalVideoHash = DoubleBitsSha256(video);
    double[] processed = RfDemodulator.ApplyNonlinearDeemphasis(video, videoSpectrum, sampleRate, options);

    AssertFalse(ReferenceEquals(video, processed));
    AssertEqual(originalVideoHash, DoubleBitsSha256(video));
    AssertTrue(AmplitudeAtBin(processed, bin: 32) < AmplitudeAtBin(video, bin: 32));
    AssertTrue(AmplitudeAtBin(processed, bin: 4) > AmplitudeAtBin(video, bin: 4) * 0.95);
    for (int i = 0; i < video.Length; i++)
    {
        double removed = video[i] - processed[i];
        AssertTrue(removed >= options.LimitLow - 1e-9);
        AssertTrue(removed <= options.LimitHigh + 1e-9);
    }

    AssertThrows<ArgumentException>(() => RfDemodulator.ApplyNonlinearDeemphasis(
        video,
        videoSpectrum.AsSpan(0, videoSpectrum.Length - 1).ToArray(),
        sampleRate,
        options));
    AssertThrows<ArgumentOutOfRangeException>(() => RfDemodulator.ApplyNonlinearDeemphasis(
        video,
        videoSpectrum,
        sampleRate,
        options with { HighPassHz = sampleRate / 2.0 }));
}

[Fact(DisplayName = "RF demodulator applies sub-deemphasis")]
public void RfDemodulatorAppliesSubDeemphasis()
{
    const int n = 128;
    const double sampleRate = 128.0;
    double[] video = Enumerable.Range(0, n)
        .Select(i => Math.Sin(Math.Tau * 4.0 * i / sampleRate)
            + Math.Sin(Math.Tau * 32.0 * i / sampleRate))
        .ToArray();
    Complex[] videoSpectrum = FastFourierTransform.Forward(video);
    var options = new SubDeemphasisOptions(
        HighPassHz: 16.0,
        BandPassUpperHz: null,
        Order: 2,
        AmplitudeLowPassHz: 8.0,
        Deviation: 4.0,
        ExponentialScaling: 1.0,
        Scaling1: null,
        Scaling2: null,
        LogisticMid: null,
        LogisticRate: null,
        StaticFactor: null);

    string originalVideoHash = DoubleBitsSha256(video);
    double[] processed = RfDemodulator.ApplySubDeemphasis(video, videoSpectrum, sampleRate, options);

    AssertFalse(ReferenceEquals(video, processed));
    AssertEqual(originalVideoHash, DoubleBitsSha256(video));
    AssertTrue(AmplitudeAtBin(processed, bin: 32) < AmplitudeAtBin(video, bin: 32));
    AssertTrue(AmplitudeAtBin(processed, bin: 4) > AmplitudeAtBin(video, bin: 4) * 0.90);
    AssertTrue(processed.Zip(video, (a, b) => Math.Abs(a - b)).Average() > 0.01);

    double[] logistic = RfDemodulator.ApplySubDeemphasis(
        video,
        videoSpectrum,
        sampleRate,
        options with { LogisticMid = 0.2, LogisticRate = 14.0, Scaling1 = 0.8, Scaling2 = 1.2, StaticFactor = 0.1 });
    AssertFalse(ReferenceEquals(video, logistic));
    AssertEqual(originalVideoHash, DoubleBitsSha256(video));
    AssertTrue(AmplitudeAtBin(logistic, bin: 32) < AmplitudeAtBin(video, bin: 32));

    AssertThrows<ArgumentException>(() => RfDemodulator.ApplySubDeemphasis(
        video,
        videoSpectrum.AsSpan(0, videoSpectrum.Length - 1).ToArray(),
        sampleRate,
        options));
    AssertThrows<ArgumentOutOfRangeException>(() => RfDemodulator.ApplySubDeemphasis(
        video,
        videoSpectrum,
        sampleRate,
        options with { Deviation = 0.0 }));

    const int fixtureLength = 32768;
    const double fixtureSampleRate = 40_000_000.0;
    double[] fixture = Enumerable.Range(0, fixtureLength)
        .Select(index =>
            ((((index * 7919.0) % 65521.0) - 32760.0) * 32.0)
            + ((((index * 37.0) % 101.0) - 50.0) * 4096.0))
        .ToArray();
    string fixtureHash = DoubleBitsSha256(fixture);
    Complex[] fixtureSpectrum = PocketFftReal.Forward(fixture);

    double[] svhs = RfDemodulator.ApplySubDeemphasisReal(
        fixture,
        fixtureSpectrum,
        fixtureSampleRate,
        new SubDeemphasisOptions(
            HighPassHz: 320_000.0,
            BandPassUpperHz: null,
            Order: 1,
            AmplitudeLowPassHz: 590_000.0,
            Deviation: 1_600_000.0,
            ExponentialScaling: 0.23,
            Scaling1: null,
            Scaling2: 0.72,
            LogisticMid: 0.2,
            LogisticRate: 14.0,
            StaticFactor: null));
    AssertFalse(ReferenceEquals(fixture, svhs));
    AssertEqual(fixtureHash, DoubleBitsSha256(fixture));
    AssertClose(-1_017_798.6896995121, svhs[0], 1e-8);
    AssertClose(281_293.7336982782, svhs[1024], 1e-8);
    AssertClose(-886_929.7006694467, svhs[32533], 1e-8);
    AssertClose(-238_660.32260580471, svhs[^1], 1e-8);

    double[] betamax = RfDemodulator.ApplySubDeemphasisReal(
        fixture,
        fixtureSpectrum,
        fixtureSampleRate,
        new SubDeemphasisOptions(
            HighPassHz: 662_300.0,
            BandPassUpperHz: 4_500_000.0,
            Order: 1,
            AmplitudeLowPassHz: 700_000.0,
            Deviation: 1_400_000.0,
            ExponentialScaling: 0.25,
            Scaling1: 0.7,
            Scaling2: null,
            LogisticMid: null,
            LogisticRate: null,
            StaticFactor: null));
    AssertFalse(ReferenceEquals(fixture, betamax));
    AssertEqual(fixtureHash, DoubleBitsSha256(fixture));
    AssertClose(-1_183_587.7581180683, betamax[0], 1e-8);
    AssertClose(-534_215.2407867257, betamax[10], 1e-8);
    AssertClose(1_104_548.9812005796, betamax[27734], 1e-8);
    AssertClose(772_657.0510404956, betamax[32599], 1e-8);
    AssertClose(-275_657.39673635113, betamax[^1], 1e-8);
}

[Fact(DisplayName = "RF demodulator removes LD PAL V4300D spur")]
public void RfDemodulatorRemovesLdPalV4300DSpur()
{
    const int length = 4096;
    const double sampleRateHz = 40_000_000.0;
    var spectrum = new Complex[length];
    int start = (int)(length * (8_420_000.0 / sampleRateHz));
    int end = (int)(1.0 + (length * (8_600_000.0 / sampleRateHz)));
    for (int i = start; i < end; i++)
    {
        spectrum[i] = Complex.One;
        spectrum[length - i] = Complex.One;
    }

    int spur = (int)Math.Round(length * (8_500_000.0 / sampleRateHz));
    spectrum[spur] = new Complex(100.0, 0.0);
    spectrum[length - spur] = new Complex(100.0, 0.0);

    Complex[] cleaned = RfDemodulator.RemoveLdPalV4300DSpur(spectrum, sampleRateHz);

    AssertEqual(new Complex(100.0, 0.0), spectrum[spur]);
    AssertEqual(Complex.Zero, cleaned[spur - 1]);
    AssertEqual(Complex.Zero, cleaned[spur]);
    AssertEqual(Complex.Zero, cleaned[spur + 1]);
    AssertEqual(Complex.Zero, cleaned[length - (spur - 1)]);
    AssertEqual(Complex.Zero, cleaned[length - spur]);
    AssertEqual(Complex.Zero, cleaned[length - (spur + 1)]);
    AssertEqual(Complex.One, cleaned[start]);
    AssertEqual(Complex.One, cleaned[end - 1]);
    AssertThrows<ArgumentOutOfRangeException>(() => RfDemodulator.RemoveLdPalV4300DSpur(spectrum, 0.0));
}

[Fact(DisplayName = "ported unwrap hilbert recovers instantaneous frequency")]
public void PortedUnwrapHilbertRecoversInstantaneousFrequency()
{
    double sampleRate = 8.0;
    Complex[] analytic =
    [
        Complex.FromPolarCoordinates(1.0, 0.0),
        Complex.FromPolarCoordinates(1.0, Math.PI / 2),
        Complex.FromPolarCoordinates(1.0, Math.PI),
        Complex.FromPolarCoordinates(1.0, -Math.PI / 2),
        Complex.FromPolarCoordinates(1.0, 0.0)
    ];
    double[] result = PortedMath.UnwrapHilbert(analytic, sampleRate);
    AssertSequence([0.0, 2.0, 2.0, 2.0, 2.0], result);

    Complex[] wrapped =
    [
        Complex.FromPolarCoordinates(1.0, 7.0 * Math.PI / 4.0),
        Complex.FromPolarCoordinates(1.0, Math.PI / 4.0)
    ];
    AssertSequence([0.0, 2.0], PortedMath.UnwrapHilbert(wrapped, sampleRate));

    Complex[] nonUnit = [new(1, 2), new(-3, 4), new(-2, -5), new(7, -1)];
    double[] conjugateExpected = [0.0, 1.409665529398267, 2.6961931748400927, 2.3038068251599078];
    AssertSequence(conjugateExpected, PortedMath.UnwrapHilbertConjugateProduct(nonUnit, sampleRate));
    AssertSequence(conjugateExpected, PortedMath.UnwrapHilbert(nonUnit, sampleRate));

    Complex[] vhsRustInput =
    [
        new(0.0, 0.0),
        new(1.0, 0.0),
        new(0.0, 1.0),
        new(-1.0, 0.0),
        new(0.0, -1.0),
        new(1.0, 2.0),
        new(-3.0, 4.0),
        new(-2.0, -5.0),
        new(7.0, -1.0),
        new(0.125, -0.75),
        new(-0.25, 0.5),
        new(3.25, 1.5),
        new(-4.5, -2.25),
        new(1e-20, 2e-20),
        new(-1e-20, 3e-20),
        new(12345.678, -9876.543)
    ];
    ulong[] expectedVhsRustBits =
    [
        0UL,
        0UL,
        4706563005637197824UL,
        4706563005637197824UL,
        4706563006174068736UL,
        4709949726936530944UL,
        4704027848577384448UL,
        4708235600656859136UL,
        4707292908485607424UL,
        4713938717541138432UL,
        4711523152771940352UL,
        4713421323232083968UL,
        4711114384628252672UL,
        4712050829232701440UL,
        4702059408694181888UL,
        4711944988353626112UL
    ];
    double[] vhsRust = PortedMath.UnwrapHilbertVhsRustApproximation(vhsRustInput, 17_900_000.0);
    for (int i = 0; i < vhsRust.Length; i++)
    {
        AssertEqual(expectedVhsRustBits[i], BitConverter.DoubleToUInt64Bits(vhsRust[i]));
    }
}

[Fact(DisplayName = "ported unwrap matches numpy-style behavior")]
public void PortedUnwrapMatchesExpectedBehavior()
{
    double[] result = PortedMath.UnwrapAngles([0.0, 0.5 * Math.PI, -0.75 * Math.PI, -0.5 * Math.PI]);
    AssertClose(0.0, result[0], 1e-12);
    AssertClose(0.5 * Math.PI, result[1], 1e-12);
    AssertClose(1.25 * Math.PI, result[2], 1e-12);
    AssertClose(1.5 * Math.PI, result[3], 1e-12);
}

[Fact(DisplayName = "ported diff forward matches ediff1d to_begin zero")]
public void PortedDiffForwardMatchesExpectedBehavior()
{
    double[] data = [3.0, 7.0, 2.0, 10.0];
    PortedMath.DiffForwardInPlace(data);
    AssertSequence([0.0, 4.0, -5.0, 8.0], data);
}

[Fact(DisplayName = "ported Hilbert and super-Gaussian helpers match expected shape")]
public void PortedFilterHelpersMatchExpectedShape()
{
    AssertSequence([1, 2, 2, 2, 1, 0, 0, 0], PortedMath.BuildHilbertMultiplier(8));
    AssertThrows<ArgumentException>(() => PortedMath.BuildHilbertMultiplier(7));

    double center = PortedMath.SuperGaussian(5.0, frequency: 4.0, order: 2, centerFrequency: 5.0);
    double edge = PortedMath.SuperGaussian(1.0, frequency: 4.0, order: 2, centerFrequency: 5.0);
    AssertClose(1.0, center, 1e-12);
    AssertTrue(edge < center);

    double[] envelope = PortedMath.GenerateBandPassSuperGaussian(
        frequencyLow: 2.0,
        frequencyHigh: 6.0,
        order: 2,
        nyquistHz: 8.0,
        blockLength: 8);
    AssertEqual(8, envelope.Length);
    AssertClose(envelope[0], envelope[7], 1e-12);
    AssertClose(envelope[1], envelope[6], 1e-12);
    AssertClose(envelope[2], envelope[5], 1e-12);
    AssertClose(envelope[3], envelope[4], 1e-12);
    AssertTrue(envelope[2] > envelope[0]);
}

[Fact(DisplayName = "frequency-domain filter helpers build masks and apply responses")]
public void FrequencyDomainFilterHelpersBuildMasksAndApplyResponses()
{
    double[] lowPass = FrequencyDomainFilter.LowPassSuperGaussianHalf(
        cornerFrequency: 4.0,
        order: 2,
        nyquistHz: 8.0,
        blockLength: 8);
    AssertEqual(5, lowPass.Length);
    AssertClose(1.0, lowPass[0], 1e-12);
    AssertTrue(lowPass[4] < lowPass[2]);

    double[] bandPass = FrequencyDomainFilter.BandPassSuperGaussianHalf(
        lowFrequency: 2.0,
        highFrequency: 6.0,
        order: 2,
        nyquistHz: 8.0,
        blockLength: 8);
    AssertClose(1.0, bandPass[2], 1e-12);
    AssertTrue(bandPass[0] < bandPass[2]);

    AssertSequence([1, 2, 3, 4, 3, 2], FrequencyDomainFilter.MirrorHalfToFull([1, 2, 3, 4]));
    AssertSequence([0, 0, 1.0, 2.0, 2.0, 1.0, 0, 0], FrequencyDomainFilter.RampFilter(
        startFrequencyHz: 10_000_000.0,
        boostStart: 1.0,
        boostMax: 2.0,
        nyquistHz: 20_000_000.0,
        blockLength: 8));
    AssertEqual(
        "30E7B1AE81ACDB0D670C9AC6CB0BCF18C080010004C0BFADA8D403ACE161277F",
        DoubleBitsSha256(FrequencyDomainFilter.RampFilter(
            startFrequencyHz: 626_953.0,
            boostStart: 0.0,
            boostMax: 1.0,
            nyquistHz: 20_000_000.0,
            blockLength: 32_768)));

    Complex[] spectrum = [new Complex(1, 1), new Complex(2, 0)];
    Complex[] filtered = FrequencyDomainFilter.Apply(spectrum, [2.0, 0.5]);
    AssertComplexSequence([new Complex(2, 2), new Complex(1, 0)], filtered, 1e-12);
    AssertSequence([3, 4, 1, 2], FrequencyDomainFilter.Roll([1, 2, 3, 4], 2));
    AssertSequence([2, 3, 4, 1], FrequencyDomainFilter.Roll([1, 2, 3, 4], -1));
}

[Fact(DisplayName = "IIR filter design builds Butterworth and notch filters")]
public void IirFilterDesignBuildsButterworthAndNotchFilters()
{
    (int ldAudioOrder, double ldAudioCutoff) = IirFilterDesign.ButterworthLowPassOrder(
        normalizedPassFrequency: 0.032,
        normalizedStopFrequency: 0.0384,
        passRippleDb: 1.0,
        stopAttenuationDb: 9.0);
    AssertEqual(10, ldAudioOrder);
    AssertClose(0.03423247992877569, ldAudioCutoff, 1e-15);

    SosSection[] firstLow = IirFilterDesign.ButterworthLowPass(order: 1, normalizedCutoff: 0.5);
    AssertEqual(1, firstLow.Length);
    AssertClose(0.5, firstLow[0].B0, 1e-12);
    AssertClose(0.5, firstLow[0].B1, 1e-12);
    AssertClose(0.0, firstLow[0].A1, 1e-12);

    SosSection[] firstHigh = IirFilterDesign.ButterworthHighPass(order: 1, normalizedCutoff: 0.5);
    AssertClose(0.5, firstHigh[0].B0, 1e-12);
    AssertClose(-0.5, firstHigh[0].B1, 1e-12);

    SosSection rfTop = IirFilterDesign.ButterworthBandPassSos(
        order: 1,
        normalizedLowCutoff: 4_500_000.0 / 8_950_000.0,
        normalizedHighCutoff: 5_400_000.0 / 8_950_000.0)[0];
    AssertEqual(
        "B7948BB50B0C9B2535A4FF62BACE4BBC98D4DFD66225B0A148A213677BA7DA0D",
        DoubleBitsSha256(
        [
            rfTop.B0,
            rfTop.B1,
            rfTop.B2,
            rfTop.A0,
            rfTop.A1,
            rfTop.A2
        ]));

    SosSection[] secondLow = IirFilterDesign.ButterworthLowPass(order: 2, normalizedCutoff: 0.5);
    AssertEqual(1, secondLow.Length);
    AssertClose(0.2928932188134525, secondLow[0].B0, 1e-12);
    AssertClose(0.585786437626905, secondLow[0].B1, 1e-12);
    AssertClose(0.1715728752538099, secondLow[0].A2, 1e-12);

    Complex[] lowResponse = IirFilterDesign.FrequencyResponse(secondLow, 8, whole: true);
    AssertClose(1.0, lowResponse[0].Magnitude, 1e-12);
    AssertTrue(lowResponse[2].Magnitude < lowResponse[1].Magnitude);

    Complex[] highResponse = IirFilterDesign.FrequencyResponse(
        IirFilterDesign.ButterworthHighPass(order: 2, normalizedCutoff: 0.5),
        8,
        whole: true);
    AssertClose(0.0, highResponse[0].Magnitude, 1e-12);
    AssertTrue(highResponse[2].Magnitude > highResponse[1].Magnitude);

    TransferFunction notch = IirFilterDesign.Notch(normalizedFrequency: 0.5, q: 10.0);
    AssertEqual(
        "E8C77271026DA202C2709B1429D6DF71128FB1D69AE150EC58E5D8E53AC27282",
        DoubleBitsSha256(notch.Numerator));
    AssertEqual(
        "F1003E750661821F95167DD2756A32171AFF2625AC56264F56BD8AF1C249625E",
        DoubleBitsSha256(notch.Denominator));
    Complex[] notchResponse = IirFilterDesign.FrequencyResponse(notch, 8, whole: true);
    AssertTrue(notchResponse[2].Magnitude < 1e-10);
    AssertTrue(notchResponse[0].Magnitude > 0.99);

    TransferFunction bandStop = IirFilterDesign.ButterworthBandStop(order: 3, normalizedLowCutoff: 0.2, normalizedHighCutoff: 0.3);
    Complex[] bandStopResponse = IirFilterDesign.FrequencyResponse(bandStop, 1024, whole: true);
    AssertTrue(bandStopResponse[0].Magnitude > 0.99);
    AssertTrue(bandStopResponse[128].Magnitude < 0.05);
    AssertTrue(bandStopResponse[260].Magnitude > 0.95);

    TransferFunction bandPass = IirFilterDesign.ButterworthBandPass(order: 3, normalizedLowCutoff: 0.2, normalizedHighCutoff: 0.3);
    Complex[] bandPassResponse = IirFilterDesign.FrequencyResponse(bandPass, 1024, whole: true);
    SosSection[] bandPassSos = IirFilterDesign.ButterworthBandPassSos(order: 3, normalizedLowCutoff: 0.2, normalizedHighCutoff: 0.3);
    Complex[] bandPassSosResponse = IirFilterDesign.FrequencyResponse(bandPassSos, 1024, whole: true);
    AssertEqual(3, bandPassSos.Length);
    AssertTrue(bandPassResponse[0].Magnitude < 1e-8);
    AssertTrue(bandPassResponse[128].Magnitude > 0.95);
    AssertTrue(bandPassResponse[260].Magnitude < 0.05);
    for (int i = 0; i < bandPassResponse.Length; i++)
    {
        AssertClose(bandPassResponse[i].Magnitude, bandPassSosResponse[i].Magnitude, 1e-8);
    }

    TransferFunction ntscVhsBandPass = IirFilterDesign.ButterworthBandPass(
        order: 8,
        normalizedLowCutoff: 500_000.0 / 20_000_000.0,
        normalizedHighCutoff: 6_500_000.0 / 20_000_000.0);
    AssertEqual(
        "5A14DA56D71AFABC38CE2C0270D32F5B05D163D195E1C1EC8983EAE692BA679E",
        DoubleBitsSha256(ntscVhsBandPass.Numerator));
    AssertEqual(
        "4DA6E81E8DA9095AFC90D374CBEE670ABE4F315DDA9E67BC5ABB28B23017C598",
        DoubleBitsSha256(ntscVhsBandPass.Denominator));

    AssertThrows<ArgumentOutOfRangeException>(() => IirFilterDesign.ButterworthLowPass(0, 0.5));
    AssertThrows<ArgumentOutOfRangeException>(() => IirFilterDesign.Notch(1.0, 10.0));
    AssertThrows<ArgumentException>(() => IirFilterDesign.ButterworthBandStop(3, 0.3, 0.2));
    AssertThrows<ArgumentException>(() => IirFilterDesign.ButterworthBandPass(3, 0.3, 0.2));
}

[Fact(DisplayName = "IIR filter design builds constant-Q peaking filters")]
public void IirFilterDesignBuildsConstantQPeakingFilters()
{
    TransferFunction boost = IirFilterDesign.PeakingConstantQ(
        normalizedFrequency: 0.5,
        gainDb: 6.0,
        bandwidthOctaves: 0.5);
    Complex[] boostResponse = IirFilterDesign.FrequencyResponse(boost, 8, whole: true);
    AssertClose(1.0, boostResponse[0].Magnitude, 1e-12);
    AssertClose(Math.Pow(10.0, 6.0 / 20.0), boostResponse[2].Magnitude, 1e-12);
    AssertClose(1.0, boostResponse[4].Magnitude, 1e-12);

    TransferFunction cut = IirFilterDesign.PeakingConstantQ(
        normalizedFrequency: 0.5,
        gainDb: -6.0,
        bandwidthOctaves: 0.5);
    Complex[] cutResponse = IirFilterDesign.FrequencyResponse(cut, 8, whole: true);
    AssertClose(Math.Pow(10.0, -6.0 / 20.0), cutResponse[2].Magnitude, 1e-12);
    AssertThrows<ArgumentOutOfRangeException>(() => IirFilterDesign.PeakingConstantQ(0.5, 6.0, 0.0));
}

[Fact(DisplayName = "IIR filter design builds video deemphasis shelves")]
public void IirFilterDesignBuildsVideoDeemphasisShelves()
{
    TransferFunction highShelf = IirFilterDesign.Shelf(
        centerFrequencyHz: 2.0,
        gainDb: 6.0,
        kind: ShelfKind.High,
        sampleRateHz: 8.0,
        q: 0.5);
    Complex[] highShelfResponse = IirFilterDesign.FrequencyResponse(highShelf, 8, whole: true);
    AssertTrue(highShelfResponse[0].Magnitude < highShelfResponse[3].Magnitude);

    TransferFunction deemp = IirFilterDesign.VideoDeEmphasisShelf(
        sampleRateHz: 8.0,
        gainDb: 6.0,
        midpointHz: 2.0,
        q: 0.5);
    Complex[] deempResponse = IirFilterDesign.FrequencyResponse(deemp, 8, whole: true);
    AssertTrue(deempResponse[0].Magnitude > deempResponse[3].Magnitude);
    AssertThrows<ArgumentOutOfRangeException>(() => IirFilterDesign.Shelf(5.0, 6.0, ShelfKind.High, 8.0, 0.5));
}

[Fact(DisplayName = "FIR frequency response matches SciPy DUCC packet FFT")]
public void FirFrequencyResponseMatchesScipyDuccPacketFft()
{
    Complex[] response = IirFilterDesign.FrequencyResponse(
        new TransferFunction([0.25, 0.75], [1.0]),
        32_768,
        whole: true);
    AssertEqual(
        "7E82F70A283DFB70224AFDB2BF844EF2B0DB667966511650CD7406E3DA97B001",
        ComplexBitsSha256(response.AsSpan(0, 16_385)));
}

[Fact(DisplayName = "VHS video low-pass matches SciPy SOS response bits")]
public void VhsVideoLowPassMatchesScipySosResponseBits()
{
    const int blockLength = 32_768;
    SosSection[] sections = IirFilterDesign.ButterworthLowPassScipySos(
        order: 6,
        normalizedCutoff: 5_200_000.0 / 20_000_000.0);
    AssertEqual(
        "030CEA3602790BB439DCD6FBE34EB5F35C770BA152D959C0A7825653BD71A87E",
        DoubleBitsSha256(sections.SelectMany(section => new[]
        {
            section.B0,
            section.B1,
            section.B2,
            section.A0,
            section.A1,
            section.A2
        }).ToArray()));

    Complex[] response = IirFilterDesign.FrequencyResponse(sections, blockLength);
    AssertEqual(
        "02A0BB695FE1B7A001012161FC502DBB4E80E9B79DA4C1B558E28A5DD570598E",
        ComplexBitsSha256(response.AsSpan(0, (blockLength / 2) + 1)));

    FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters("PAL", "QUADRUPLEX", "sp");
    DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(
        parameters,
        sampleRateHz: 40_000_000.0,
        blockLength);
    double[] magnitude = filters.VideoLowPass
        .AsSpan(0, (blockLength / 2) + 1)
        .ToArray()
        .Select(value => value.Real)
        .ToArray();
    AssertEqual(
        "448F993297D9C20DDCB15802F79A0CC9536926EEFD7954A2D60B38B0AE27B8DE",
        DoubleBitsSha256(magnitude));
}

[Theory(DisplayName = "VHS RF extra low-pass matches SciPy SOS bits")]
[InlineData(2, 0.3275, "CF38E344054215FBABFF8776E814DAC1145AAFC71C12E00D2C162606EF171E08", "D42EC9D8C218A3E6AE021EEFDA0615FEA6CEBEACB3946C6C091B388A239341BC")]
[InlineData(3, 0.36, "4FC81659124602118DB58CE4C0678648EEE0E60834AF130C0F7A744B5A6E369E", "62217F2B459C009E6C884BA2BA79B43916DA51473DAF31A5B4FF0186D94BBA4D")]
[InlineData(14, 0.34, "12B43ED032D8D93CB878D4597B924A18956ED053E02D86A163AA2F7FFE08CA9A", "892BF89766C150730D5D1C1793064F9F4560A7C137F089E8A18EE0AAE9FFAF40")]
[InlineData(15, 0.3825, "073716D6A89D3084DEDF6B59DD18A166B989DEF7A9D0707CF419CCA28654CFCD", "A0A0FC15C8A9308702CD4FDB744CBE35B5911866C3E01EB5559F131616AF065A")]
[InlineData(16, 0.5155, "5FFA57406908CC0B49402A7F6984E8F63DEC7B9E3466BA663356085B886CA630", "8D573F77BB7DCE2CF227AF052FD2F8BF785F618963CF4877799AD5F6579F772A")]
[InlineData(17, 0.3575, "5C6D0C75D26649009F2D3E7C8F0BC950D1ED4B13FC5E8D4BE8C816354A408DC6", "5E40B11CC1E17EFF1AA31C0CEBB75E3A90DE9FDEDC4435E88DC9C7F6B7324F3D")]
[InlineData(20, 0.2955, "CD974BB7CFDAF4588912B3E43510BE7D63807114C1EFF4B92E822873495A7A25", "BAFE536D4F318FD2E73C3FD908CCA2E947727A3FA1A02B2AACA0160CA11ABD1C")]
[InlineData(25, 0.455, "5ABE21DE65655670A48444CF566C2958B26E7BA26CB2CFC60E9FDA343E546997", "47811BC1AC99EFA64BD50477B643A7065AF33CDEDC1DBE1F65D85441CD76DBB5")]
public void VhsRfExtraLowPassMatchesScipySosBits(
    int order,
    double normalizedCutoff,
    string expectedSectionHash,
    string expectedResponseHash)
{
    SosSection[] sections = IirFilterDesign.ButterworthLowPassScipySos(
        order,
        normalizedCutoff);
    AssertEqual(
        expectedSectionHash,
        DoubleBitsSha256(sections.SelectMany(section => new[]
        {
            section.B0,
            section.B1,
            section.B2,
            section.A0,
            section.A1,
            section.A2
        }).ToArray()));
    AssertEqual(
        expectedResponseHash,
        ComplexBitsSha256(IirFilterDesign.FrequencyResponse(sections, 32_768)));
}

[Fact(DisplayName = "PAL VHS RF response uses the SciPy extra low-pass path")]
public void PalVhsRfResponseUsesScipyExtraLowPassPath()
{
    FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(
        parameters,
        sampleRateHz: 40_000_000.0,
        blockLength: 32_768);
    AssertEqual(
        "27C68FEE9D6C846C9548E9EA2161BE73AB6504DF39264D583235E94113DB327B",
        ComplexBitsSha256(filters.RfVideo));
}

[Theory(DisplayName = "VHS RF high-pass SOS matches SciPy section bits")]
[InlineData(1, "38514F5E186DB41B0A41D6CDEF92EE179A129526D3ECF3484546B08810B8D9BA")]
[InlineData(3, "D4C3ECF7ED506F25FAF4528C1D7401ABFDC113403A9407D4606381240A0F96AB")]
[InlineData(17, "B2D46E35F933A3BECB41342AA1B4424B3D5350A63A8760F4934E8AC9A903D652")]
[InlineData(20, "E041CBB92B98027E081A934E989DC6A1045B2CB4D892ADFC27BD53EE5E2F3E30")]
public void VhsRfHighPassSosMatchesScipySectionBits(int order, string expectedHash)
{
    SosSection[] sections = IirFilterDesign.ButterworthHighPassScipySos(
        order,
        normalizedCutoff: 1_200_000.0 / 20_000_000.0);
    AssertEqual(
        expectedHash,
        DoubleBitsSha256(sections.SelectMany(section => new[]
        {
            section.B0,
            section.B1,
            section.B2,
            section.A0,
            section.A1,
            section.A2
        }).ToArray()));
}

[Fact(DisplayName = "NTSC VHS RF high-pass matches SciPy SOS response bits")]
public void NtscVhsRfHighPassMatchesScipySosResponseBits()
{
    const int blockLength = 32_768;
    SosSection[] sections = IirFilterDesign.ButterworthHighPassScipySos(
        order: 20,
        normalizedCutoff: 1_200_000.0 / 20_000_000.0);
    Complex[] response = IirFilterDesign.FrequencyResponse(sections, blockLength);
    AssertEqual(
        "E58DCE1B2AAE2930E90C2CAE371BBD46DAE97D9BD550A74D6238D25E5079CEAE",
        ComplexBitsSha256(response));
}

[Fact(DisplayName = "NTSC Betamax HiFi RF filter matches v0.4.0 SciPy bits")]
public void NtscBetamaxHifiRfFilterMatchesV040ScipyBits()
{
    const int blockLength = 32_768;
    SosSection[] sections = IirFilterDesign.ButterworthHighPassScipySos(
        order: 12,
        normalizedCutoff: 2_000_000.0 / 20_000_000.0);
    AssertEqual(
        "C1C0DC72EC05217A8A95B9D4D6B99D5C81162A08F2473503E75A94743E261AFE",
        DoubleBitsSha256(sections.SelectMany(section => new[]
        {
            section.B0,
            section.B1,
            section.B2,
            section.A0,
            section.A1,
            section.A2
        }).ToArray()));
    AssertEqual(
        "78FF2F7FCE64E778E2C5CFDAE2C1817DBE61E98A139E1E7C4D1A905623A5D1AF",
        ComplexBitsSha256(IirFilterDesign.FrequencyResponse(sections, blockLength)));

    FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters(
        "NTSC",
        "BETAMAX_HIFI",
        "sp");
    DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(
        parameters,
        sampleRateHz: 40_000_000.0,
        blockLength);
    AssertEqual(
        "D88A645958098C71026C038E2B16591842EE4A3B8066D222732E156B5580B053",
        ComplexBitsSha256(filters.RfVideo));
}

[Fact(DisplayName = "sub-deemphasis analytic magnitude matches SciPy hilbert bits")]
public void SubDeemphasisAnalyticMagnitudeMatchesScipyHilbertBits()
{
    const int length = 32_768;
    var input = new double[length];
    for (ulong i = 0; i < (ulong)input.Length; i++)
    {
        input[(int)i] = (unchecked((i * 1_103_515_245UL) + 12_345UL) & 0xffffUL) - 32_768.0;
    }

    const string expectedSha256 =
        "2AD6816EF4E085A2C65950897ACD97863248F3152377DE6F17322CB38AA9ED13";
    double[] allocatingMagnitude = RfDemodulator.BuildAnalyticMagnitude(input);
    WindowsFrozenBitOracle.Equal(expectedSha256, DoubleBitsSha256(allocatingMagnitude));

    var magnitude = new double[length];
    var spectrum = new Complex[length];
    var transformScratch = new Complex[length];
    RfDemodulator.BuildAnalyticMagnitudeWithWorkspace(
        input,
        magnitude,
        spectrum,
        transformScratch);
    AssertSequence(allocatingMagnitude, magnitude);
    WindowsFrozenBitOracle.Equal(expectedSha256, DoubleBitsSha256(magnitude));
}

[Fact(DisplayName = "complex FFT matches SciPy DUCC packet transforms")]
public void ComplexFftMatchesScipyDuccPacketTransforms()
{
    const int length = 32_768;
    var input = new Complex[length];
    for (ulong i = 0; i < (ulong)input.Length; i++)
    {
        double real = (unchecked((i * 1_103_515_245UL) + 12_345UL) & 0xffffUL) - 32_768.0;
        double imaginary = ((unchecked((i * 2_654_435_761UL) + 1_013_904_223UL) & 0xffffUL) - 32_768.0) * 0.25;
        input[(int)i] = new Complex(real, imaginary);
    }

    Complex[] forward = PocketFftComplex.ForwardDucc(input);
    AssertEqual(
        "FF623DBBEAEEFE8422AC5DA3281A3D4C6CC954E7C0ED73A0F160FF1F7C812134",
        ComplexBitsSha256(forward));
    AssertEqual(
        "F3B5C7DCE8BF5BC11B087BD2930FFC3D6EA656DC1196344B995EC192218E6B96",
        ComplexBitsSha256(PocketFftComplex.InverseDucc(forward)));
}

[Fact(DisplayName = "complex FFT packet buffers allocate no arrays after warmup")]
public void ComplexFftPacketBuffersAllocateNoArraysAfterWarmup()
{
    const int length = 32_768;
    var values = new Complex[length];
    for (int i = 0; i < values.Length; i++)
    {
        values[i] = new Complex(
            ((((i * 37) % 101) - 50) / 64.0)
            + ((((i * 19) % 67) - 30) / 128.0),
            ((((i * 13) % 89) - 40) / 96.0)
            - ((((i * 29) % 73) - 35) / 160.0));
    }

    PocketFftComplex.InverseDuccInPlace(values);
    PocketFftComplex.InverseDuccInPlace(values);

    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 16; i++)
    {
        PocketFftComplex.InverseDuccInPlace(values);
    }

    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    Assert.True(
        allocated < 1_024,
        $"Warm 32K complex packet transforms allocated {allocated:N0} bytes.");
}

[Fact(DisplayName = "real full FFT matches SciPy DUCC packet transform")]
public void RealFullFftMatchesScipyDuccPacketTransform()
{
    const int length = 32_768;
    var input = new double[length];
    for (ulong i = 0; i < (ulong)input.Length; i++)
    {
        input[(int)i] = (unchecked((i * 1_103_515_245UL) + 12_345UL) & 0xffffUL) - 32_768.0;
    }

    Complex[] spectrum = PocketFftComplex.ForwardDuccRealFull(input);
    const string expectedSha256 =
        "5ED16316814D498111E0A6EE33EDED7E0862CBD7ACBACD9D00DA13C8125FACF4";
    WindowsFrozenBitOracle.Equal(expectedSha256, ComplexBitsSha256(spectrum));
    WindowsFrozenBitOracle.Equal(
        BitConverter.DoubleToInt64Bits(-0.0),
        BitConverter.DoubleToInt64Bits(spectrum[0].Imaginary));
    WindowsFrozenBitOracle.Equal(
        BitConverter.DoubleToInt64Bits(-0.0),
        BitConverter.DoubleToInt64Bits(spectrum[length / 2].Imaginary));

    var preallocated = new Complex[length];
    var transformScratch = new Complex[length];
    PocketFftComplex.ForwardDuccRealFull(input, preallocated, transformScratch);
    AssertEqual(ComplexBitsSha256(spectrum), ComplexBitsSha256(preallocated));
    WindowsFrozenBitOracle.Equal(expectedSha256, ComplexBitsSha256(preallocated));
    WindowsFrozenBitOracle.Equal(
        BitConverter.DoubleToInt64Bits(-0.0),
        BitConverter.DoubleToInt64Bits(preallocated[0].Imaginary));
    WindowsFrozenBitOracle.Equal(
        BitConverter.DoubleToInt64Bits(-0.0),
        BitConverter.DoubleToInt64Bits(preallocated[length / 2].Imaginary));

    const int smallLength = 1_024;
    var smallInput = new double[smallLength];
    for (int i = 0; i < smallInput.Length; i++)
    {
        smallInput[i] = Math.Sin(i * 0.019) + (0.25 * Math.Cos(i * 0.037));
    }

    Complex[] smallExpected = PocketFftComplex.ForwardDuccRealFull(smallInput);
    var smallPreallocated = new Complex[smallLength];
    var smallScratch = new Complex[smallLength / 2];
    PocketFftComplex.ForwardDuccRealFull(smallInput, smallPreallocated, smallScratch);
    AssertEqual(ComplexBitsSha256(smallExpected), ComplexBitsSha256(smallPreallocated));

    Assert.Throws<ArgumentException>(
        () => PocketFftComplex.ForwardDuccRealFull(
            smallInput,
            new Complex[smallLength],
            new Complex[(smallLength / 2) - 1]));
    Assert.Throws<ArgumentException>(
        () =>
        {
            var overlapping = new Complex[smallLength];
            PocketFftComplex.ForwardDuccRealFull(smallInput, overlapping, overlapping);
        });

    ArgumentException allocatingLengthTwo = Assert.Throws<ArgumentException>(
        () => PocketFftComplex.ForwardDuccRealFull(new double[2]));
    ArgumentException preallocatedLengthTwo = Assert.Throws<ArgumentException>(
        () => PocketFftComplex.ForwardDuccRealFull(
            new double[2],
            new Complex[2],
            new Complex[1]));
    Assert.Equal(allocatingLengthTwo.ParamName, preallocatedLengthTwo.ParamName);
    Assert.Equal(allocatingLengthTwo.Message, preallocatedLengthTwo.Message);
}

[Fact(DisplayName = "LD IIR filters match SciPy 1.18 bits")]
public void LaserDiscIirFiltersMatchScipy18Bits()
{
    TransferFunction videoLowPass = IirFilterDesign.ButterworthLowPassTransferFunction(
        order: 7,
        normalizedCutoff: 5_800_000.0 / 20_000_000.0);
    AssertEqual(
        "330DABE20E63227AC920B082C47AD60D9510E58FCEFADC2C3BC40635D82E2D76",
        DoubleBitsSha256(videoLowPass.Numerator));
    AssertEqual(
        "43B80CA9955D7FD32F468AF225F1775A2C4874DDA74BA71B653BAE2D93155E48",
        DoubleBitsSha256(videoLowPass.Denominator));
    AssertEqual(
        "117E917EFACCF2211FE4CE705D02D472530B8752CEF95FC462E7AC3F7D100C69",
        ComplexBitsSha256(IirFilterDesign.FrequencyResponse(videoLowPass, 32_768)));

    TransferFunction rfLowPass = IirFilterDesign.ButterworthLowPassTransferFunction(
        order: 3,
        normalizedCutoff: 14_000_000.0 / 20_000_000.0);
    AssertEqual(
        "D5D55F5E68E61BEE04034B426E2DDC86C297D1B2D50C78BC835DCFDF4E2FD001",
        DoubleBitsSha256(rfLowPass.Numerator));
    AssertEqual(
        "E35C5B36DE2A4261E4E4D6082395D489F79689B5CC833F2CC83A907D303EF035",
        DoubleBitsSha256(rfLowPass.Denominator));
    AssertEqual(
        "5E8B76A504F7484FB0A04016F3993C8AB8E94E3446C8E333ECF1D27C6F891D1C",
        ComplexBitsSha256(IirFilterDesign.FrequencyResponse(rfLowPass, 32_768)));

    TransferFunction deemphasis = IirFilterDesign.EmphasisIir(
        zeroTimeConstant: 100e-9,
        poleTimeConstant: 400e-9,
        sampleRateHz: 40_000_000.0);
    AssertEqual(
        "E2EF9503A35F287431765D364614BC90D90BDBE09F3B0813B47C479AA07A54FC",
        DoubleBitsSha256(deemphasis.Numerator));
    AssertEqual(
        "AFC5EFD261856C97E7ED87FBF4759C50ED89B27EBFD40322B3B67F0FC86E9461",
        DoubleBitsSha256(deemphasis.Denominator));
    AssertEqual(
        "BF1845F29E85D81BCA34BC0069536F58BADFDC40AE5AB1A2DE06F1A55CE3561D",
        ComplexBitsSha256(IirFilterDesign.FrequencyResponse(deemphasis, 32_768)));
}

[Fact(DisplayName = "IIR filter design builds LD emphasis filters")]
public void IirFilterDesignBuildsLdEmphasisFilters()
{
    TransferFunction deemp = IirFilterDesign.EmphasisIir(
        zeroTimeConstant: 1.0e-6,
        poleTimeConstant: 3.0e-6,
        sampleRateHz: 40_000_000.0);
    Complex[] response = IirFilterDesign.FrequencyResponse(deemp, 1024, whole: true);
    AssertClose(1.0, response[0].Magnitude, 1e-12);
    AssertTrue(response[100].Magnitude < response[1].Magnitude);
    AssertThrows<ArgumentOutOfRangeException>(() => IirFilterDesign.EmphasisIir(0.0, 3.0e-6, 40_000_000.0));
}

[Fact(DisplayName = "IIR filter applies forward-backward filtering")]
public void IirFilterAppliesForwardBackwardFiltering()
{
    var gain = new TransferFunction([0.5], [1.0]);
    AssertSequence([0.25, 0.5, 0.75, 1.0], IirFilter.ApplyForwardBackward(gain, [1.0, 2.0, 3.0, 4.0], padLength: 0));

    var smoother = new TransferFunction([0.5, 0.5], [1.0]);
    double[] alternating = Enumerable.Range(0, 64).Select(i => (i & 1) == 0 ? 1.0 : -1.0).ToArray();
    double[] smoothed = IirFilter.ApplyForwardBackward(smoother, alternating, padLength: 0);
    AssertTrue(MaxAbs(smoothed) < MaxAbs(alternating));
    AssertThrows<ArgumentException>(() => IirFilter.ApplyForward(new TransferFunction([], [1.0]), [1.0]));
}

[Fact(DisplayName = "decode filter-set builder creates RF and video responses")]
public void DecodeFilterSetBuilderCreatesRfAndVideoResponses()
{
    FormatParameterSet palVhs = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    DecodeFilterSet palFilters = DecodeFilterSetBuilder.BuildBasic(palVhs, sampleRateHz: 40_000_000.0, blockLength: 1024);
    AssertEqual(1024, palFilters.RfVideo.Length);
    AssertEqual(1024, palFilters.RfHighPass.Length);
    AssertEqual(1024, palFilters.Video.Length);
    AssertEqual(1024, palFilters.VideoLowPass.Length);
    AssertEqual(1024, palFilters.VideoLowPass05.Length);
    AssertEqual(DecodeFilterSet.DefaultVideoLowPass05Offset, palFilters.VideoLowPass05Offset);
    AssertEqual(0, palFilters.RfHighPassOffset);
    AssertTrue(palFilters.RfVideoMagnitude[0] < 0.05);
    AssertTrue(palFilters.RfHighPassMagnitude[0] < 1e-6);
    AssertClose(Math.Sin(Math.PI / 1024.0), palFilters.RfHighPassMagnitude[1], 1e-12);
    AssertClose(Math.Sqrt(0.5), palFilters.RfHighPassMagnitude[256], 1e-12);
    AssertClose(1.0, palFilters.RfHighPassMagnitude[512], 1e-12);
    AssertTrue(Max(palFilters.RfVideoMagnitude) > 0.1);
    AssertTrue(palFilters.RfVideoMagnitude[110] > palFilters.RfVideoMagnitude[0]);
    AssertTrue(palFilters.RfVideo.All(value => value.Imaginary == 0.0));
    AssertTrue(palFilters.VideoMagnitude[10] < palFilters.VideoLowPassMagnitude[10]);
    AssertTrue(palFilters.VideoLowPass.All(value => value.Imaginary == 0.0));
    AssertTrue(palFilters.VideoLowPassMagnitude[0] > 0.99);
    AssertTrue(palFilters.VideoLowPassMagnitude[400] < palFilters.VideoLowPassMagnitude[10]);
    AssertTrue(palFilters.VideoLowPass05Magnitude[0] > 0.99);
    AssertTrue(palFilters.VideoLowPass05Magnitude[100] < palFilters.VideoLowPassMagnitude[100]);

    FormatParameterSet ntscVhs = FormatCatalog.Default.GetTapeParameters("NTSC", "VHS", "sp");
    DecodeFilterSet ntscFilters = DecodeFilterSetBuilder.BuildBasic(ntscVhs, sampleRateHz: 40_000_000.0, blockLength: 1024);
    AssertTrue(ntscFilters.VideoLowPassMagnitude[0] > 0.99);
    AssertTrue(ntscFilters.VideoLowPassMagnitude[400] < 0.05);
    DecodeFilterSet ntscReferenceFilters = DecodeFilterSetBuilder.BuildBasic(
        ntscVhs,
        sampleRateHz: 17_900_000.0,
        blockLength: 32768);
    (int Bin, double Magnitude)[] upstreamRfVideoProbes =
    [
        (2000, 0.0036885238249112291),
        (4000, 0.096185267421832601),
        (6000, 0.20772545707194212),
        (8000, 0.30408426676313194),
        (10000, 0.31567465623546165),
        (12000, 0.00049813742392739),
        (30000, 0.050278803398900694)
    ];
    foreach ((int bin, double magnitude) in upstreamRfVideoProbes)
    {
        AssertClose(magnitude, ntscReferenceFilters.RfVideoMagnitude[bin], 2e-12);
    }

    FormatParameterSet ldNtsc = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: false);
    DecodeFilterSet ldFilters = DecodeFilterSetBuilder.BuildBasic(ldNtsc, sampleRateHz: 40_000_000.0, blockLength: 1024);
    AssertTrue(ldFilters.RfVideoMagnitude[0] < 0.05);
    AssertTrue(Max(ldFilters.RfVideoMagnitude) > 0.9);
    AssertTrue(ldFilters.RfVideo.Any(value => Math.Abs(value.Imaginary) > 1e-12));
    AssertTrue(ldFilters.VideoLowPass.Any(value => Math.Abs(value.Imaginary) > 1e-12));
    AssertTrue(ldFilters.VideoMagnitude[100] != ldFilters.VideoLowPassMagnitude[100]);

    FormatParameterSet palSvhs = FormatCatalog.Default.GetTapeParameters("PAL", "SVHS", "sp");
    DecodeFilterSet svhsFilters = DecodeFilterSetBuilder.BuildBasic(palSvhs, sampleRateHz: 40_000_000.0, blockLength: 32768);
    JsonObject svhsRfWithoutCustomNode = JsonNode.Parse(palSvhs.RfParams.GetRawText())!.AsObject();
    AssertTrue(svhsRfWithoutCustomNode.Remove("video_custom_luma_filters"));
    var palSvhsWithoutCustom = new FormatParameterSet(
        palSvhs.System,
        palSvhs.TapeFormat,
        palSvhs.TapeSpeed,
        palSvhs.SysParams,
        JsonSerializer.SerializeToElement(svhsRfWithoutCustomNode),
        palSvhs.Warnings);
    DecodeFilterSet svhsWithoutCustomFilters = DecodeFilterSetBuilder.BuildBasic(
        palSvhsWithoutCustom,
        sampleRateHz: 40_000_000.0,
        blockLength: 32768);
    AssertEqual(32768, svhsFilters.Video.Length);
    AssertEqual(0, svhsFilters.RfHighPassOffset);
    AssertTrue(svhsFilters.VideoMagnitude[200] != svhsFilters.VideoLowPassMagnitude[200]);
    AssertTrue(svhsFilters.Video.Where((value, index) => value != svhsWithoutCustomFilters.Video[index]).Any());
    AssertComplexSequence(svhsWithoutCustomFilters.VideoLowPass05, svhsFilters.VideoLowPass05, 0.0);
}

[Fact(DisplayName = "decode delay estimator applies LD fake-video filtering")]
public void DecodeDelayEstimatorAppliesLdFakeVideoFiltering()
{
    const int blockLength = 8192;
    const double sampleRateHz = 40_000_000.0;
    FormatParameterSet ldNtsc = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: false);
    Complex[] identity = Enumerable.Repeat(Complex.One, blockLength).ToArray();
    DecodeFilterSet baselineFilters = BuildProbeFilters(identity);
    DecodeFilterSet suppressedFilters = BuildProbeFilters(new Complex[blockLength]);

    double baseline = DecodeDelayEstimator.EstimateVideoWhiteOffset(ldNtsc, baselineFilters, sampleRateHz, blockLength);
    double suppressed = DecodeDelayEstimator.EstimateVideoWhiteOffset(ldNtsc, suppressedFilters, sampleRateHz, blockLength);
    DecodeDelayEstimates combined = DecodeDelayEstimator.EstimateLaserDiscDelays(ldNtsc, baselineFilters, sampleRateHz, blockLength);

    AssertTrue(Math.Abs(baseline) < 128);
    AssertTrue(baseline != Math.Truncate(baseline));
    AssertClose(baseline, combined.VideoWhiteOffset, 0.0);
    AssertClose(
        DecodeDelayEstimator.EstimateVideoSyncOffset(ldNtsc, baselineFilters, sampleRateHz, blockLength),
        combined.VideoSyncOffset,
        0.0);
    AssertEqual(
        DecodeDelayEstimator.EstimateRfHighPassOffset(ldNtsc, baselineFilters, sampleRateHz, blockLength),
        combined.RfHighPassOffset);
    AssertTrue(double.IsFinite(suppressed));
    AssertTrue(Math.Abs(baseline - suppressed) > 1e-6);

    static DecodeFilterSet BuildProbeFilters(Complex[] videoLowPass)
    {
        Complex[] identity = Enumerable.Repeat(Complex.One, videoLowPass.Length).ToArray();
        double[] identityMagnitude = Enumerable.Repeat(1.0, videoLowPass.Length).ToArray();
        return new DecodeFilterSet(
            identity,
            identity,
            identity,
            identity,
            videoLowPass,
            identity,
            null,
            identityMagnitude,
            identityMagnitude,
            identityMagnitude,
            identityMagnitude,
            videoLowPass.Select(value => value.Magnitude).ToArray(),
            identityMagnitude,
            null);
    }

}

[Fact(DisplayName = "decode filter-set builder applies video notch options")]
public void DecodeFilterSetBuilderAppliesVideoNotchOptions()
{
    FormatParameterSet palVhs = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    DecodeFilterSet withoutNotch = DecodeFilterSetBuilder.BuildBasic(palVhs, sampleRateHz: 40_000_000.0, blockLength: 1024);
    DecodeFilterSet withNotch = DecodeFilterSetBuilder.BuildBasic(
        palVhs,
        sampleRateHz: 40_000_000.0,
        blockLength: 1024,
        new DecodeFilterOptions(VideoNotchHz: 2_500_000.0, VideoNotchQ: 20.0));

    AssertTrue(withNotch.RfVideoMagnitude[64] < withoutNotch.RfVideoMagnitude[64] * 1e-6);
    const int passBandProbeBin = 100;
    AssertTrue(withNotch.RfVideoMagnitude[passBandProbeBin] > withoutNotch.RfVideoMagnitude[passBandProbeBin] * 0.95);
    AssertClose(withoutNotch.VideoMagnitude[64], withNotch.VideoMagnitude[64], 1e-12);
    AssertClose(withoutNotch.VideoLowPass05Magnitude[64], withNotch.VideoLowPass05Magnitude[64], 1e-12);
    AssertThrows<ArgumentOutOfRangeException>(() => DecodeFilterSetBuilder.BuildBasic(
        palVhs,
        sampleRateHz: 40_000_000.0,
        blockLength: 1024,
        new DecodeFilterOptions(VideoNotchHz: 20_000_000.0, VideoNotchQ: 20.0)));
}

[Fact(DisplayName = "decode filter-set builder applies chroma burst options")]
public void DecodeFilterSetBuilderAppliesChromaBurstOptions()
{
    FormatParameterSet palVhs = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    const double sampleRateHz = 40_000_000.0;
    const int blockLength = 8192;
    DecodeFilterSet plain = DecodeFilterSetBuilder.BuildBasic(palVhs, sampleRateHz, blockLength);
    DecodeFilterSet notched = DecodeFilterSetBuilder.BuildBasic(
        palVhs,
        sampleRateHz,
        blockLength,
        new DecodeFilterOptions(VideoNotchHz: JsonDouble(palVhs.RfParams, "color_under_carrier"), VideoNotchQ: 10.0));

    AssertTrue(plain.ChromaBurst is not null);
    AssertTrue(plain.ChromaBurstMagnitude is not null);
    AssertTrue(plain.ChromaBurstSos is not null);
    AssertFalse(plain.ChromaBurstUsesDemodulatedVideo);
    AssertEqual(4, plain.ChromaBurstSos!.Length);
    AssertEqual(null, plain.ChromaBurstAudioNotch);
    AssertEqual(null, plain.ChromaBurstVideoNotch);
    AssertTrue(notched.ChromaBurstVideoNotch is not null);
    AssertEqual(blockLength, plain.ChromaBurst!.Length);
    AssertEqual(5, plain.ChromaOffsetSamples);
    int carrierBin = FrequencyBin(JsonDouble(palVhs.RfParams, "color_under_carrier"), sampleRateHz, blockLength);
    int stopBin = FrequencyBin(5_000_000.0, sampleRateHz, blockLength);
    AssertTrue(plain.ChromaBurstMagnitude![carrierBin] > 0.5);
    AssertTrue(plain.ChromaBurstMagnitude[0] < 1e-6);
    AssertTrue(plain.ChromaBurstMagnitude[stopBin] < plain.ChromaBurstMagnitude[carrierBin] * 0.01);
    AssertClose(plain.ChromaBurstMagnitude[carrierBin], notched.ChromaBurstMagnitude![carrierBin], 1e-12);
    Complex[] chromaVideoNotch = IirFilterDesign.FrequencyResponse(notched.ChromaBurstVideoNotch!, blockLength);
    AssertTrue(chromaVideoNotch[carrierBin].Magnitude < 0.1);

    double outputRateHz = JsonDouble(palVhs.SysParams, "outfreq") * 1_000_000.0;
    TransferFunction chromaFinal = DecodeFilterSetBuilder.BuildChromaFinalFilter(palVhs, outputRateHz)!;
    SosSection[] chromaFinalSos = DecodeFilterSetBuilder.BuildChromaFinalSosFilter(palVhs, outputRateHz)!;
    Complex[] chromaFinalResponse = IirFilterDesign.FrequencyResponse(chromaFinal, blockLength);
    Complex[] chromaFinalSosResponse = IirFilterDesign.FrequencyResponse(chromaFinalSos, blockLength);
    int fscBin = FrequencyBin(JsonDouble(palVhs.SysParams, "fsc_mhz") * 1_000_000.0, outputRateHz, blockLength);
    int nyquistBin = blockLength / 2;
    AssertEqual(4, chromaFinalSos.Length);
    AssertTrue(chromaFinalResponse[fscBin].Magnitude > 0.9);
    AssertClose(chromaFinalResponse[fscBin].Magnitude, chromaFinalSosResponse[fscBin].Magnitude, 1e-8);
    AssertTrue(chromaFinalResponse[0].Magnitude < 1e-6);
    AssertTrue(chromaFinalResponse[nyquistBin].Magnitude < 0.05);
    TransferFunction chromaDeemphasis = DecodeFilterSetBuilder.BuildChromaDeemphasisFilter(palVhs, outputRateHz);
    Complex[] deemphasisResponse = IirFilterDesign.FrequencyResponse(chromaDeemphasis, blockLength);
    AssertTrue(deemphasisResponse[fscBin].Magnitude > deemphasisResponse[0].Magnitude * 1.3);
    AssertTrue(deemphasisResponse[0].Magnitude > 0.99);
    TransferFunction chromaAfcBandPass = DecodeFilterSetBuilder.BuildChromaAfcBandPassFilter(palVhs, sampleRateHz);
    Complex[] chromaAfcResponse = IirFilterDesign.FrequencyResponse(chromaAfcBandPass, blockLength);
    AssertTrue(chromaAfcResponse[carrierBin].Magnitude > 0.5);
    AssertTrue(chromaAfcResponse[0].Magnitude < 1e-6);
    AssertTrue(chromaAfcResponse[stopBin].Magnitude < chromaAfcResponse[carrierBin].Magnitude * 0.01);

    FormatParameterSet hi8 = FormatCatalog.Default.GetTapeParameters("NTSC", "HI8", "sp");
    double hi8OutputRateHz = JsonDouble(hi8.SysParams, "outfreq") * 1_000_000.0;
    TransferFunction chromaAudioNotch = DecodeFilterSetBuilder.BuildChromaAudioNotchFilter(hi8, hi8OutputRateHz)!;
    Complex[] chromaAudioNotchResponse = IirFilterDesign.FrequencyResponse(chromaAudioNotch, blockLength);
    int chromaAudioBin = FrequencyBin(JsonDouble(hi8.RfParams, "chroma_audio_notch_freq"), hi8OutputRateHz, blockLength);
    AssertTrue(chromaAudioNotchResponse[chromaAudioBin].Magnitude < 0.2);
    AssertEqual(null, DecodeFilterSetBuilder.BuildChromaAudioNotchFilter(palVhs, outputRateHz));

    FormatParameterSet typeC = FormatCatalog.Default.GetTapeParameters("PAL", "TYPEC", "sp");
    DecodeFilterSet typeCFilters = DecodeFilterSetBuilder.BuildBasic(typeC, sampleRateHz, blockLength);
    AssertTrue(typeCFilters.ChromaBurst is not null);
    AssertTrue(typeCFilters.ChromaBurstMagnitude is not null);
    AssertTrue(typeCFilters.ChromaBurstSos is not null);
    AssertTrue(typeCFilters.ChromaBurstUsesDemodulatedVideo);
    AssertEqual(4, typeCFilters.ChromaBurstSos!.Length);
    AssertEqual(
        "47F567112E4A2993642C76AF409033A479A096C79974263D4E83AEBB4098C41D",
        DoubleBitsSha256(typeCFilters.ChromaBurstSos.SelectMany(section => new[]
        {
            section.B0,
            section.B1,
            section.B2,
            section.A0,
            section.A1,
            section.A2
        }).ToArray()));
    AssertEqual(null, DecodeFilterSetBuilder.BuildChromaFinalFilter(typeC, outputRateHz));
    AssertEqual(null, DecodeFilterSetBuilder.BuildChromaFinalSosFilter(typeC, outputRateHz));

    FormatParameterSet ntscTypeC = FormatCatalog.Default.GetTapeParameters("NTSC", "TYPEC", "sp");
    DecodeFilterSet ntscTypeCFilters = DecodeFilterSetBuilder.BuildBasic(ntscTypeC, sampleRateHz, blockLength);
    AssertEqual(
        "50AB4CCCB3B5DFC004246B3E984DDB5E1FF87132A57F876F8A578E6F35FC8DA8",
        DoubleBitsSha256(ntscTypeCFilters.ChromaBurstSos!.SelectMany(section => new[]
        {
            section.B0,
            section.B1,
            section.B2,
            section.A0,
            section.A1,
            section.A2
        }).ToArray()));

    FormatParameterSet ldNtsc = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: false);
    DecodeFilterSet ldFilters = DecodeFilterSetBuilder.BuildBasic(ldNtsc, sampleRateHz, blockLength);
    AssertEqual(null, ldFilters.ChromaBurst);
    AssertEqual(null, ldFilters.ChromaBurstMagnitude);
    AssertEqual(null, ldFilters.ChromaBurstSos);
    AssertFalse(ldFilters.ChromaBurstUsesDemodulatedVideo);
    AssertEqual(null, DecodeFilterSetBuilder.BuildChromaFinalSosFilter(ldNtsc, outputRateHz));
}

[Fact(DisplayName = "decode filter-set builder applies FM audio notch options")]
public void DecodeFilterSetBuilderAppliesFmAudioNotchOptions()
{
    FormatParameterSet palVhs = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    const double sampleRateHz = 40_000_000.0;
    const int blockLength = 20_000;
    DecodeFilterSet withoutNotch = DecodeFilterSetBuilder.BuildBasic(palVhs, sampleRateHz, blockLength);
    DecodeFilterSet withNotch = DecodeFilterSetBuilder.BuildBasic(
        palVhs,
        sampleRateHz,
        blockLength,
        new DecodeFilterOptions(FmAudioNotchQ: 10.0));
    DecodeFilterSet fractionalDisabled = DecodeFilterSetBuilder.BuildBasic(
        palVhs,
        sampleRateHz,
        blockLength,
        new DecodeFilterOptions(FmAudioNotchQ: 0.5));

    int leftBin = FrequencyBin(JsonDouble(palVhs.RfParams, "fm_audio_channel_0_freq"), sampleRateHz, blockLength);
    int rightBin = FrequencyBin(JsonDouble(palVhs.RfParams, "fm_audio_channel_1_freq"), sampleRateHz, blockLength);

    AssertTrue(withNotch.RfVideoMagnitude[leftBin] < withoutNotch.RfVideoMagnitude[leftBin] * 1e-6);
    AssertTrue(withNotch.RfVideoMagnitude[rightBin] < withoutNotch.RfVideoMagnitude[rightBin] * 1e-6);
    AssertClose(withoutNotch.RfVideoMagnitude[leftBin], fractionalDisabled.RfVideoMagnitude[leftBin], 1e-12);
    AssertClose(withoutNotch.RfVideoMagnitude[rightBin], fractionalDisabled.RfVideoMagnitude[rightBin], 1e-12);

    FormatParameterSet ntscVhs = FormatCatalog.Default.GetTapeParameters("NTSC", "VHS", "sp");
    double[] vhs17Point9Magnitude = DecodeFilterSetBuilder.BuildFmAudioNotchMagnitude(
        JsonDouble(ntscVhs.RfParams, "fm_audio_channel_0_freq"),
        JsonDouble(ntscVhs.RfParams, "fm_audio_channel_1_freq"),
        q: 10.0,
        nyquistHz: 17_900_000.0 / 2.0,
        blockLength: 32_768);
    WindowsFrozenBitOracle.Equal(
        "E03D50C2898303E53A1A5870578AACFE38F0838CFF3A613285B5C8BFB6A46ADB",
        DoubleBitsSha256(vhs17Point9Magnitude));
}

[Fact(DisplayName = "decode filter-set builder applies Betamax fsc notch")]
public void DecodeFilterSetBuilderAppliesBetamaxFscNotch()
{
    FormatParameterSet betamax = FormatCatalog.Default.GetTapeParameters("NTSC", "BETAMAX", "sp");
    const double sampleRateHz = 40_000_000.0;
    const int blockLength = 8192;
    double fscHz = JsonDouble(betamax.SysParams, "fsc_mhz") * 1_000_000.0;
    DecodeFilterSet plain = DecodeFilterSetBuilder.BuildBasic(betamax, sampleRateHz, blockLength);
    DecodeFilterSet notched = DecodeFilterSetBuilder.BuildBasic(
        betamax,
        sampleRateHz,
        blockLength,
        new DecodeFilterOptions(BetamaxFscNotchHz: fscHz));

    int fscBin = FrequencyBin(fscHz, sampleRateHz, blockLength);
    AssertClose(plain.VideoMagnitude[fscBin], notched.VideoMagnitude[fscBin], 1e-12);
    AssertClose(plain.VideoLowPass05Magnitude[fscBin], notched.VideoLowPass05Magnitude[fscBin], 1e-12);

    double[] input = Enumerable.Range(0, blockLength)
        .Select(index =>
            Math.Sin(Math.Tau * fscHz * index / sampleRateHz)
            + Math.Sin(Math.Tau * 1_000_000.0 * index / sampleRateHz))
        .ToArray();
    double[] filtered = RfDemodulator.ApplyBetamaxFscNotch(input, sampleRateHz, fscHz);
    int lowBin = FrequencyBin(1_000_000.0, sampleRateHz, blockLength);
    AssertTrue(AmplitudeAtBin(filtered, fscBin) < AmplitudeAtBin(input, fscBin) * 0.01);
    AssertTrue(AmplitudeAtBin(filtered, lowBin) > AmplitudeAtBin(input, lowBin) * 0.95);
    AssertThrows<ArgumentOutOfRangeException>(() => RfDemodulator.ApplyBetamaxFscNotch(
        input,
        sampleRateHz,
        sampleRateHz / 2.0));
}

[Fact(DisplayName = "Betamax fsc notch in-place path is bit-exact")]
public void BetamaxFscNotchInPlaceIsBitExact()
{
    const double sampleRateHz = 40_000_000.0;
    const double fscHz = 3_579_545.0;
    foreach (int length in new[] { 8, 8192 })
    {
        double[] input = Enumerable.Range(0, length)
            .Select(index =>
                Math.Sin(Math.Tau * fscHz * index / sampleRateHz)
                + (0.25 * Math.Cos(Math.Tau * 1_000_000.0 * index / sampleRateHz)))
            .ToArray();
        input[0] = -0.0;
        double[] expected = RfDemodulator.ApplyBetamaxFscNotch(
            input,
            sampleRateHz,
            fscHz);
        double[] actual = input.ToArray();

        RfDemodulator.ApplyBetamaxFscNotchInPlace(actual, sampleRateHz, fscHz);

        AssertEqual(DoubleBitsSha256(expected), DoubleBitsSha256(actual));
    }
}

[Fact(DisplayName = "decode filter-set builder applies LD MTF options")]
public void DecodeFilterSetBuilderAppliesLdMtfOptions()
{
    FormatParameterSet ldNtsc = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: false);
    DecodeFilterSet enabled = DecodeFilterSetBuilder.BuildBasic(
        ldNtsc,
        sampleRateHz: 40_000_000.0,
        blockLength: 4096,
        new DecodeFilterOptions(LdMtfLevel: 1.0));
    DecodeFilterSet disabled = DecodeFilterSetBuilder.BuildBasic(
        ldNtsc,
        sampleRateHz: 40_000_000.0,
        blockLength: 4096,
        new DecodeFilterOptions(LdMtfLevel: 0.0));

    int mtfBin = (int)Math.Round(JsonDouble(ldNtsc.RfParams, "MTF_freq") * 1_000_000.0 / 40_000_000.0 * 4096);
    AssertEqual(4096, enabled.RfMtf.Length);
    AssertTrue(enabled.RfMtfMagnitude[mtfBin] > enabled.RfMtfMagnitude[0]);
    AssertTrue(enabled.RfMtfMagnitude[mtfBin] > disabled.RfMtfMagnitude[mtfBin]);
    AssertClose(1.0, disabled.RfMtfMagnitude[0], 1e-12);
    AssertClose(1.0, disabled.RfMtfMagnitude[mtfBin], 1e-12);

    DecodeFilterOptions scaledOptions = new(LdMtfLevel: 2.0, LdMtfOffset: 0.1);
    Complex[] dynamicHalf = DecodeFilterSetBuilder.BuildLaserDiscMtf(
        ldNtsc,
        scaledOptions,
        targetMtf: 0.5,
        sampleRateHz: 40_000_000.0,
        blockLength: 4096);
    DecodeFilterSet equivalentStatic = DecodeFilterSetBuilder.BuildBasic(
        ldNtsc,
        sampleRateHz: 40_000_000.0,
        blockLength: 4096,
        scaledOptions with { LdMtfLevel = 1.0 });
    AssertSequence(equivalentStatic.RfMtf.Select(value => value.Real).ToArray(), dynamicHalf.Select(value => value.Real).ToArray());
    AssertSequence(equivalentStatic.RfMtf.Select(value => value.Imaginary).ToArray(), dynamicHalf.Select(value => value.Imaginary).ToArray());

    FormatParameterSet palVhs = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    DecodeFilterSet ignoredForVhs = DecodeFilterSetBuilder.BuildBasic(
        palVhs,
        sampleRateHz: 40_000_000.0,
        blockLength: 1024,
        new DecodeFilterOptions(LdMtfLevel: 1.0));
    AssertClose(1.0, ignoredForVhs.RfMtfMagnitude[0], 1e-12);
    AssertClose(1.0, ignoredForVhs.RfMtfMagnitude[128], 1e-12);
}

[Fact(DisplayName = "decode filter-set builder applies LD video group delay equalizer")]
public void DecodeFilterSetBuilderAppliesLdVideoGroupDelayEqualizer()
{
    FormatParameterSet ldNtsc = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: false);
    const double sampleRateHz = 40_000_000.0;
    const int blockLength = 32768;
    DecodeFilterOptions enabledOptions = new(LdMtfLevel: 1.0);
    DecodeFilterOptions disabledOptions = enabledOptions with { LdVideoGroupDelayEqualizer = false };
    DecodeFilterSet enabled = DecodeFilterSetBuilder.BuildBasic(ldNtsc, sampleRateHz, blockLength, enabledOptions);
    DecodeFilterSet disabled = DecodeFilterSetBuilder.BuildBasic(ldNtsc, sampleRateHz, blockLength, disabledOptions);

    int chromaBin = FrequencyBin(JsonDouble(ldNtsc.SysParams, "fsc_mhz") * 1_000_000.0, sampleRateHz, blockLength);
    Complex ratio = enabled.Video[chromaBin] / disabled.Video[chromaBin];
    AssertClose(1.0, ratio.Magnitude, 1e-9);
    AssertTrue(Math.Abs(ratio.Phase) > 0.01);
    AssertClose(disabled.VideoMagnitude[chromaBin], enabled.VideoMagnitude[chromaBin], 1e-9);
    AssertClose(disabled.VideoLowPass05[chromaBin].Real, enabled.VideoLowPass05[chromaBin].Real, 1e-12);
    AssertClose(disabled.VideoLowPass05[chromaBin].Imaginary, enabled.VideoLowPass05[chromaBin].Imaginary, 1e-12);

    DecodeSession defaultDeemp = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "input.s16",
        "outbase"
    ]), blockLength);
    DecodeSession weakerDeemp = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--deemp_strength",
        "0.5",
        "input.s16",
        "outbase"
    ]), blockLength);
    AssertTrue(Math.Abs(defaultDeemp.Filters.Video[chromaBin].Magnitude - weakerDeemp.Filters.Video[chromaBin].Magnitude) > 1e-6);
    AssertClose(defaultDeemp.Filters.VideoLowPass05[chromaBin].Real, weakerDeemp.Filters.VideoLowPass05[chromaBin].Real, 1e-12);
    AssertClose(defaultDeemp.Filters.VideoLowPass05[chromaBin].Imaginary, weakerDeemp.Filters.VideoLowPass05[chromaBin].Imaginary, 1e-12);

    FormatParameterSet palVhs = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    DecodeFilterSet vhsEnabled = DecodeFilterSetBuilder.BuildBasic(palVhs, sampleRateHz, blockLength, enabledOptions);
    DecodeFilterSet vhsDisabled = DecodeFilterSetBuilder.BuildBasic(palVhs, sampleRateHz, blockLength, disabledOptions);
    int vhsBin = FrequencyBin(3_000_000.0, sampleRateHz, blockLength);
    AssertClose(vhsDisabled.Video[vhsBin].Real, vhsEnabled.Video[vhsBin].Real, 1e-12);
    AssertClose(vhsDisabled.Video[vhsBin].Imaginary, vhsEnabled.Video[vhsBin].Imaginary, 1e-12);
}

[Fact(DisplayName = "decode filter-set builder applies LD video burst and pilot references")]
public void DecodeFilterSetBuilderAppliesLdVideoBurstAndPilotReferences()
{
    const double sampleRateHz = 40_000_000.0;
    const int blockLength = 32768;
    FormatParameterSet ldNtsc = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: false);
    FormatParameterSet ldPal = FormatCatalog.Default.GetLaserDiscParameters("PAL", lowBand: false);

    DecodeFilterSet ntsc = DecodeFilterSetBuilder.BuildBasic(ldNtsc, sampleRateHz, blockLength);
    AssertTrue(ntsc.LdVideoBurst is not null);
    AssertTrue(ntsc.LdVideoBurstMagnitude is not null);
    AssertEqual(blockLength, ntsc.LdVideoBurst!.Length);
    AssertEqual(DecodeFilterSet.DefaultLdVideoBurstOffset, ntsc.LdVideoBurstOffset);
    AssertEqual(null, ntsc.LdVideoPilot);
    AssertEqual(null, ntsc.LdVideoPilotMagnitude);

    int ntscFscBin = FrequencyBin(JsonDouble(ldNtsc.SysParams, "fsc_mhz") * 1_000_000.0, sampleRateHz, blockLength);
    int ntscOffBin = FrequencyBin((JsonDouble(ldNtsc.SysParams, "fsc_mhz") * 1_000_000.0) + 900_000.0, sampleRateHz, blockLength);
    AssertTrue(ntsc.LdVideoBurstMagnitude![ntscFscBin] > 0.2);
    AssertTrue(ntsc.LdVideoBurstMagnitude[0] < ntsc.LdVideoBurstMagnitude[ntscFscBin] * 0.1);
    AssertTrue(ntsc.LdVideoBurstMagnitude[ntscOffBin] < ntsc.LdVideoBurstMagnitude[ntscFscBin] * 0.2);

    DecodeSession defaultDeemp = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "input.s16",
        "outbase"
    ]), blockLength);
    DecodeSession weakerDeemp = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--deemp_strength",
        "0.5",
        "input.s16",
        "outbase"
    ]), blockLength);
    AssertClose(defaultDeemp.Filters.LdVideoBurst![ntscFscBin].Real, weakerDeemp.Filters.LdVideoBurst![ntscFscBin].Real, 1e-12);
    AssertClose(defaultDeemp.Filters.LdVideoBurst[ntscFscBin].Imaginary, weakerDeemp.Filters.LdVideoBurst[ntscFscBin].Imaginary, 1e-12);

    DecodeFilterSet pal = DecodeFilterSetBuilder.BuildBasic(ldPal, sampleRateHz, blockLength);
    AssertTrue(pal.LdVideoBurst is not null);
    AssertTrue(pal.LdVideoPilot is not null);
    AssertTrue(pal.LdVideoPilotMagnitude is not null);
    int palPilotBin = FrequencyBin(JsonDouble(ldPal.SysParams, "pilot_mhz") * 1_000_000.0, sampleRateHz, blockLength);
    int palPilotOffBin = FrequencyBin((JsonDouble(ldPal.SysParams, "pilot_mhz") * 1_000_000.0) + 600_000.0, sampleRateHz, blockLength);
    AssertTrue(pal.LdVideoPilotMagnitude![palPilotBin] > 0.2);
    AssertTrue(pal.LdVideoPilotMagnitude[0] < pal.LdVideoPilotMagnitude[palPilotBin] * 0.01);
    AssertTrue(pal.LdVideoPilotMagnitude[palPilotOffBin] < pal.LdVideoPilotMagnitude[palPilotBin] * 0.3);

    FormatParameterSet palVhs = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    DecodeFilterSet vhs = DecodeFilterSetBuilder.BuildBasic(palVhs, sampleRateHz, blockLength);
    AssertEqual(null, vhs.LdVideoBurst);
    AssertEqual(null, vhs.LdVideoPilot);
}

[Fact(DisplayName = "decode filter-set builder applies LD EFM options")]
public void DecodeFilterSetBuilderAppliesLdEfmOptions()
{
    FormatParameterSet ldNtsc = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: false);
    const double sampleRateHz = 40_000_000.0;
    const int blockLength = 32768;
    DecodeFilterSet enabled = DecodeFilterSetBuilder.BuildBasic(
        ldNtsc,
        sampleRateHz,
        blockLength,
        new DecodeFilterOptions(LdDecodeDigitalAudio: true));
    DecodeFilterSet disabled = DecodeFilterSetBuilder.BuildBasic(
        ldNtsc,
        sampleRateHz,
        blockLength,
        new DecodeFilterOptions(LdDecodeDigitalAudio: false));

    AssertTrue(enabled.LdEfm is not null);
    AssertTrue(enabled.LdEfmMagnitude is not null);
    AssertEqual(blockLength, enabled.LdEfm!.Length);
    AssertEqual(null, disabled.LdEfm);
    AssertEqual(null, disabled.LdEfmMagnitude);

    int centerBin = FrequencyBin(950_000.0, sampleRateHz, blockLength);
    int upperStopBin = FrequencyBin(1_900_000.0, sampleRateHz, blockLength);
    AssertTrue(enabled.LdEfmMagnitude![centerBin] > 4.0);
    AssertClose(0.0, enabled.LdEfmMagnitude[0], 1e-12);
    AssertTrue(enabled.LdEfmMagnitude[upperStopBin] < enabled.LdEfmMagnitude[centerBin] * 0.01);

    FormatParameterSet palVhs = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    DecodeFilterSet ignoredForVhs = DecodeFilterSetBuilder.BuildBasic(
        palVhs,
        sampleRateHz,
        blockLength,
        new DecodeFilterOptions(LdDecodeDigitalAudio: true));
    AssertEqual(null, ignoredForVhs.LdEfm);
}

[Fact(DisplayName = "decode filter-set builder applies LD analog audio options")]
public void DecodeFilterSetBuilderAppliesLdAnalogAudioOptions()
{
    FormatParameterSet ldNtsc = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: false);
    const double sampleRateHz = 40_000_000.0;
    const int blockLength = 32768;
    DecodeFilterSet enabled = DecodeFilterSetBuilder.BuildBasic(
        ldNtsc,
        sampleRateHz,
        blockLength,
        new DecodeFilterOptions(LdDecodeAnalogAudio: true));
    DecodeFilterSet disabled = DecodeFilterSetBuilder.BuildBasic(
        ldNtsc,
        sampleRateHz,
        blockLength,
        new DecodeFilterOptions(LdDecodeAnalogAudio: false));

    AssertTrue(enabled.LdAnalogAudio is not null);
    LaserDiscAnalogAudioFilterSet audio = enabled.LdAnalogAudio!;
    AssertEqual(blockLength / audio.Left.BinCount, audio.DecimationFactor);
    AssertEqual(audio.Left.BinCount, audio.Left.Stage1Filter.Length);
    AssertEqual(audio.Right.BinCount, audio.Right.Stage1Filter.Length);
    AssertEqual(blockLength, audio.Left.Stage2Filter.Length);
    AssertEqual(blockLength, audio.Right.Stage2Filter.Length);
    AssertTrue(audio.Left.LowBin > 0);
    AssertTrue(audio.Right.LowBin > audio.Left.LowBin);
    AssertClose(JsonDouble(ldNtsc.SysParams, "audio_lfreq"), audio.Left.CenterFrequencyHz, 1e-9);
    AssertClose(JsonDouble(ldNtsc.SysParams, "audio_rfreq"), audio.Right.CenterFrequencyHz, 1e-9);
    AssertEqual(null, disabled.LdAnalogAudio);

    FormatParameterSet palVhs = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    DecodeFilterSet ignoredForVhs = DecodeFilterSetBuilder.BuildBasic(
        palVhs,
        sampleRateHz,
        blockLength,
        new DecodeFilterOptions(LdDecodeAnalogAudio: true));
    AssertEqual(null, ignoredForVhs.LdAnalogAudio);
}

[Fact(DisplayName = "decode filter-set builder applies LD NTSC analog audio notch")]
public void DecodeFilterSetBuilderAppliesLdNtscAnalogAudioNotch()
{
    DecodeSession ntsc = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--disable_analog_audio",
        "input.s16",
        "outbase"
    ]), blockLength: 32768);
    DecodeFilterSet noNotch = DecodeFilterSetBuilder.BuildBasic(
        ntsc.Parameters,
        ntsc.DecodeSampleRateHz,
        ntsc.BlockLength,
        ntsc.FilterOptions with { LdNtscAnalogAudioNotch = false });

    int leftBin = FrequencyBin(JsonDouble(ntsc.Parameters.SysParams, "audio_lfreq"), ntsc.DecodeSampleRateHz, ntsc.BlockLength);
    int rightBin = FrequencyBin(JsonDouble(ntsc.Parameters.SysParams, "audio_rfreq"), ntsc.DecodeSampleRateHz, ntsc.BlockLength);
    AssertTrue(ntsc.FilterOptions.LdNtscAnalogAudioNotch);
    AssertTrue(ntsc.Filters.RfVideoMagnitude[leftBin] < noNotch.RfVideoMagnitude[leftBin] * 1e-2);
    AssertTrue(ntsc.Filters.RfVideoMagnitude[rightBin] < noNotch.RfVideoMagnitude[rightBin] * 1e-2);
    double nyquistHz = ntsc.DecodeSampleRateHz / 2.0;
    int order = JsonInt(ntsc.Parameters.RfParams, "audio_notchorder");
    double width = JsonDouble(ntsc.Parameters.RfParams, "audio_notchwidth");
    Complex[] leftNotch = IirFilterDesign.FrequencyResponse(
        IirFilterDesign.ButterworthBandStop(
            order,
            (JsonDouble(ntsc.Parameters.SysParams, "audio_lfreq") - width) / nyquistHz,
            (JsonDouble(ntsc.Parameters.SysParams, "audio_lfreq") + width) / nyquistHz),
        ntsc.BlockLength);
    Complex[] rightNotch = IirFilterDesign.FrequencyResponse(
        IirFilterDesign.ButterworthBandStop(
            order,
            (JsonDouble(ntsc.Parameters.SysParams, "audio_rfreq") - width) / nyquistHz,
            (JsonDouble(ntsc.Parameters.SysParams, "audio_rfreq") + width) / nyquistHz),
        ntsc.BlockLength);
    int phaseProbeBin = FrequencyBin(2_500_000.0, ntsc.DecodeSampleRateHz, ntsc.BlockLength);
    Complex expected = noNotch.RfVideo[phaseProbeBin]
        * (leftNotch[phaseProbeBin] * rightNotch[phaseProbeBin]);
    AssertClose(expected.Real, ntsc.Filters.RfVideo[phaseProbeBin].Real, 1e-12);
    AssertClose(expected.Imaginary, ntsc.Filters.RfVideo[phaseProbeBin].Imaginary, 1e-12);

    DecodeSession pal = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--PAL",
        "input.s16",
        "outbase"
    ]), blockLength: 32768);
    AssertFalse(pal.FilterOptions.LdNtscAnalogAudioNotch);
}

[Fact(DisplayName = "LD v0.4 block demodulation matches upstream float32 hashes")]
public void LaserDiscV04BlockDemodulationMatchesUpstreamFloat32Hashes()
{
    const int blockLength = 32768;
    const double sampleRateHz = 40_000_000.0;
    FormatParameterSet parameters = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: false);
    var options = new DecodeFilterOptions(
        LdNtscAnalogAudioNotch: true,
        LdDecodeDigitalAudio: false,
        LdDecodeAnalogAudio: false,
        LdMtfLevel: 1.0,
        LdMtfOffset: 0.0,
        LdClipDemodForVideo: true);
    DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(
        parameters,
        sampleRateHz,
        blockLength,
        options);
    var references = new RfVideoReferenceFilterSet(
        filters.LdVideoBurst,
        filters.LdVideoBurstOffset,
        filters.LdVideoPilot,
        ClipDemodForVideo: true);

    uint state = 0x12345678;
    var input = new double[blockLength];
    for (int i = 0; i < input.Length; i++)
    {
        state = unchecked((state * 1664525) + 1013904223);
        input[i] = (int)((state >> 8) & 0xFFFF) - 32768;
    }

    RfDemodulatedBlock block = new RfDemodulator(sampleRateHz).Demodulate(
        input,
        filters.RfVideo,
        filters.RfHighPass,
        filters.RfMtf,
        filters.Video,
        filters.VideoLowPass05,
        filters.VideoLowPass05Offset,
        referenceFilters: references,
        fmDemodulatorMode: RfFmDemodulatorMode.ConjugateProduct);

    AssertEqual(
        "F26441091BA02C2CCB084630A23D4BEC3FF0373715CBFA28C6EEB6FA09B69AAD",
        FloatBitsSha256(block.Video));
    AssertEqual(
        "F56DFD321AB864EBFA3000D305034995FDA12401D94FAB6E0E4B600AA456D556",
        FloatBitsSha256(block.DemodRaw));
    AssertEqual(
        "F007BBA52141A095BC814E41B9AAFEACF4E41D9FE03D779BDE98D349A4DB23DE",
        FloatBitsSha256(block.VideoLowPass));
    AssertEqual(
        "B59CC4E9A487CF06482B97793B61124ACADA0FD1C7B6B6327D0CDDA1F35939C0",
        FloatBitsSha256(block.VideoBurst!));
}

[Fact(DisplayName = "PAL LD v0.4 block demodulation matches upstream bits")]
public void PalLaserDiscV04BlockDemodulationMatchesUpstreamBits()
{
    const int blockLength = 32_768;
    const double sampleRateHz = 40_000_000.0;
    FormatParameterSet parameters = FormatCatalog.Default.GetLaserDiscParameters("PAL", lowBand: false);
    var options = new DecodeFilterOptions(
        LdDecodeDigitalAudio: false,
        LdDecodeAnalogAudio: false,
        LdMtfLevel: 1.0,
        LdMtfOffset: 0.0,
        LdClipDemodForVideo: true);
    DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(
        parameters,
        sampleRateHz,
        blockLength,
        options);
    var references = new RfVideoReferenceFilterSet(
        filters.LdVideoBurst,
        filters.LdVideoBurstOffset,
        filters.LdVideoPilot,
        ClipDemodForVideo: true);

    var input = new double[blockLength];
    for (ulong i = 0; i < (ulong)input.Length; i++)
    {
        input[(int)i] = (unchecked((i * 1_103_515_245UL) + 12_345UL) & 0xffffUL) - 32_768.0;
    }

    AssertEqual(
        "F57895C848D823B791F4A015D3A8B1FDF4FF16E9A83E8FEE72C1D5FF4BB1AC77",
        ComplexBitsSha256(filters.RfMtf));
    AssertEqual(
        "117E917EFACCF2211FE4CE705D02D472530B8752CEF95FC462E7AC3F7D100C69",
        ComplexBitsSha256(filters.VideoLowPass));
    AssertEqual(
        "6474816519E6AA38B324A16B7271584621C1AFC6B909AFA1100C6AE0B5B8C459",
        ComplexBitsSha256(filters.VideoLowPass05));
    AssertEqual(
        "8A4706CD55C8BE77C2382B63C59FE01C512C418AED506AEE912AB17C5C7FF8CF",
        ComplexBitsSha256(filters.LdVideoBurst!));
    AssertEqual(
        "F63020FE0A0AB422BA3D384B47464B0924B9EC0C3C79DD65F0319A8297DF403D",
        ComplexBitsSha256(filters.LdVideoPilot!));

    RfDemodulatedBlock block = new RfDemodulator(sampleRateHz).Demodulate(
        input,
        filters.RfVideo,
        filters.RfHighPass,
        filters.RfMtf,
        filters.Video,
        filters.VideoLowPass05,
        filters.VideoLowPass05Offset,
        referenceFilters: references,
        fmDemodulatorMode: RfFmDemodulatorMode.ConjugateProduct);

    AssertEqual(
        "20525ABB338B1640D387EAE935FCBB0D1D0729A38008819AAD0ADB900C4D8C33",
        ComplexBitsSha256(block.Analytic));
    AssertEqual(
        "FEDE6AC5EFBEE32513A9247CA4F89491B73769E046BC708ABD781BFBCC09FEF6",
        DoubleBitsSha256(block.DemodRaw));
    AssertEqual(
        "F55C50873424A2A56706BC360792B8706ABFE596C43A0E6973E72FE6BAA64507",
        DoubleBitsSha256(block.VideoPilot!));
    AssertEqual(
        "ADFFFDAEEDDE27DC86E34A26CED2C7D6B424592769BA212881C4ECC558744C08",
        FloatBitsSha256(block.Video));
    AssertEqual(
        "E4AC0D4BB8769F27761AFEF067E3F935919E53707AA0C06D08988FD24E1C8CD2",
        FloatBitsSha256(block.DemodRaw));
    AssertEqual(
        "8488CE08A2AA742547BD4A959319AE40D928EE4F060391C479E2B4BEDA969810",
        FloatBitsSha256(block.VideoLowPass));
    AssertEqual(
        "15B13EB9267EF8AFF44F8C0AEB0E66214981019B7BD3078E80D7966F2AD23154",
        FloatBitsSha256(block.VideoBurst!));
    AssertEqual(
        "23B44A32BD6CEF0BBD8D957390856AD1D29330E9849546FE18027A7CB636E950",
        FloatBitsSha256(block.VideoPilot!));
}

[Fact(DisplayName = "LD analog audio phase 2 matches upstream overlap and peak suppression")]
public void LaserDiscAnalogAudioPhase2MatchesUpstreamOverlapAndPeakSuppression()
{
    const int blockLength = 1024;
    Complex[] identity = Enumerable.Repeat(Complex.One, blockLength).ToArray();
    var leftFilter = new LaserDiscAnalogAudioChannelFilter(
        LowBin: 0,
        BinCount: blockLength,
        SliceSampleRateHz: 1_000_000.0,
        LowFrequencyHz: 0.0,
        CenterFrequencyHz: 1_000.0,
        Stage1Filter: identity,
        Stage2Filter: identity);
    var rightFilter = leftFilter with { CenterFrequencyHz = 2_000.0 };
    var filters = new LaserDiscAnalogAudioFilterSet(leftFilter, rightFilter, DecimationFactor: 1);

    double[] shortLeft = Enumerable.Range(0, 8).Select(value => 1_000.0 + value).ToArray();
    double[] shortRight = Enumerable.Range(0, 8).Select(value => 2_000.0 + (2 * value)).ToArray();
    LaserDiscAnalogAudioBlock shortResult = LaserDiscAnalogAudioPhase2.Apply(
        new LaserDiscAnalogAudioBlock(shortLeft, shortRight, 1),
        filters);
    for (int i = 0; i < shortLeft.Length; i++)
    {
        AssertClose(shortLeft[i], shortResult.Left[i], 1e-8);
        AssertClose(shortRight[i], shortResult.Right[i], 1e-8);
    }

    const double ntscLeftCarrier = 2_301_136.3636363638;
    LaserDiscAnalogAudioChannelFilter float32CenterFilter = leftFilter with
    {
        CenterFrequencyHz = ntscLeftCarrier
    };
    double[] float32Source = [2_313_564.0, 2_310_882.0, 2_308_120.0];
    LaserDiscAnalogAudioBlock float32Centered = LaserDiscAnalogAudioPhase2.Apply(
        new LaserDiscAnalogAudioBlock(float32Source, float32Source, 1),
        new LaserDiscAnalogAudioFilterSet(float32CenterFilter, float32CenterFilter, 1));
    for (int i = 0; i < float32Source.Length; i++)
    {
        double expected = ((float)float32Source[i] - (float)ntscLeftCarrier) + ntscLeftCarrier;
        AssertClose(expected, float32Centered.Left[i], 1e-8);
    }

    double[] longLeft = Enumerable.Range(0, 1500).Select(value => 1_000.0 + value).ToArray();
    double[] longRight = Enumerable.Range(0, 1500).Select(value => 2_000.0 + value).ToArray();
    LaserDiscAnalogAudioBlock overlapResult = LaserDiscAnalogAudioPhase2.Apply(
        new LaserDiscAnalogAudioBlock(longLeft, longRight, 1),
        filters);
    AssertClose(longLeft[987], overlapResult.Left[988], 1e-8);
    AssertClose(longRight[1498], overlapResult.Right[1499], 1e-8);

    LaserDiscAnalogAudioBlock suppressed = LaserDiscAnalogAudioPhase2.Apply(
        new LaserDiscAnalogAudioBlock(
            [1_000.0, 601_001.0, 701_001.0, 1_000.0],
            [2_000.0, 2_010.0, 2_020.0, 2_030.0],
            1),
        filters);
    AssertTrue(suppressed.Left.All(value => Math.Abs(value - 1_000.0) < 1e-8));
    AssertTrue(suppressed.Right.All(value => Math.Abs(value - 2_000.0) < 1e-8));
}

[Fact(DisplayName = "LD AC3 filter processes RF TBC blocks")]
public void LaserDiscAc3FilterProcessesRfTbcBlocks()
{
    Complex[] identity = Enumerable.Repeat(Complex.One, 2048).ToArray();
    var filter = new LaserDiscAc3Filter(identity);
    short[] first = Enumerable.Repeat((short)640, 2048).ToArray();
    byte[] firstOutput = filter.Process(first);

    AssertEqual(1024, firstOutput.Length);
    AssertTrue(firstOutput.All(value => value == 10));

    short[] second = Enumerable.Repeat((short)-640, 1024).ToArray();
    byte[] secondOutput = filter.Process(second);
    AssertEqual(1024, secondOutput.Length);
    AssertTrue(secondOutput.All(value =>
    {
        sbyte signed = unchecked((sbyte)value);
        return signed >= -10 && signed <= -9;
    }));

    byte[] clipped = new LaserDiscAc3Filter(identity).Process(Enumerable.Repeat(short.MaxValue, 2048).Select(value => (short)value).ToArray());
    AssertTrue(clipped.All(value => value == 100));

    DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--noEFM",
        "--disable_analog_audio",
        "--AC3",
        "input.s16",
        "out"
    ]));
    Complex[] scipyReferenceFilter = session.Filters.LdAc3!;
    var expectedResponse = new Dictionary<int, Complex>
    {
        [0] = Complex.Zero,
        [1949] = new(0.012475326115833124, 0.003276734500210017),
        [2241] = new(-0.6603543508442894, 0.24387858420918887),
        [2359] = new(0.97967330642849015, -0.20059897361900103),
        [2477] = new(-0.70741946891498231, -0.040971756241497063),
        [2769] = new(0.020188156105713204, -0.0032826894262266231),
        [32767] = new(-2.9652555526707439e-25, -1.1560457639309072e-28)
    };
    foreach ((int bin, Complex expected) in expectedResponse)
    {
        AssertClose(expected.Real, scipyReferenceFilter[bin].Real, 1e-8);
        AssertClose(expected.Imaginary, scipyReferenceFilter[bin].Imaginary, 1e-8);
    }

    short[] referenceInput = new short[32_768];
    for (int i = 0; i < referenceInput.Length; i++)
    {
        double sample =
            (4_000.0 * Math.Sin(Math.Tau * 2_880_000.0 * i / 40_000_000.0)) +
            (2_000.0 * Math.Cos(Math.Tau * 1_100_000.0 * i / 40_000_000.0)) +
            (1_500.0 * Math.Sin(Math.Tau * 6_500_000.0 * i / 40_000_000.0));
        referenceInput[i] = checked((short)Math.Round(sample, MidpointRounding.ToEven));
    }

    AssertEqual(
        "F7A933E489422EE4C51DEC1128A62688FA08CFEF210DAB8D070AB8A559F2504E",
        Convert.ToHexString(SHA256.HashData(BuildPcm16Bytes(referenceInput))));
    byte[] referenceOutput = new LaserDiscAc3Filter(scipyReferenceFilter).Process(referenceInput);
    AssertEqual(31_744, referenceOutput.Length);
    AssertEqual(
        "9638AF6FD0F818A9CACFEF29B37F1EDB76A69E7002692FFE1B578886C03D3DAA",
        Convert.ToHexString(SHA256.HashData(referenceOutput)));
}

[Fact(DisplayName = "LD AC3 process specs match upstream pipeline")]
public void LaserDiscAc3ProcessSpecsMatchUpstreamPipeline()
{
    IReadOnlyList<LaserDiscAc3ProcessSpec> specs = LaserDiscAc3Pipe.BuildProcessSpecs("capture.ac3");
    AssertEqual(3, specs.Count);

    AssertEqual("ld-ac3-decode", specs[0].FileName);
    AssertEqual("-|capture.ac3", string.Join('|', specs[0].Arguments));
    AssertTrue(specs[0].RedirectInput);
    AssertTrue(specs[0].RedirectOutput);
    AssertTrue(specs[0].RedirectErrorToLog);

    AssertEqual("ld-ac3-demodulate", specs[1].FileName);
    AssertEqual("-v|3|-|-", string.Join('|', specs[1].Arguments));
    AssertTrue(specs[1].RedirectInput);
    AssertTrue(specs[1].RedirectOutput);
    AssertFalse(specs[1].RedirectErrorToLog);

    AssertEqual("sox", specs[2].FileName);
    AssertEqual(
        "-r|40000000|-b|8|-c|1|-e|signed|-t|raw|-|-b|8|-r|46080000|-e|unsigned|-c|1|-t|raw|-",
        string.Join('|', specs[2].Arguments));
    AssertTrue(specs[2].RedirectInput);
    AssertTrue(specs[2].RedirectOutput);
    AssertFalse(specs[2].RedirectErrorToLog);
    AssertThrows<ArgumentException>(() => LaserDiscAc3Pipe.BuildProcessSpecs(""));
}

[Fact(DisplayName = "LD EFM PLL preserves state across buffers")]
public void LaserDiscEfmPllPreservesStateAcrossBuffers()
{
    short[] signal = BuildEfmSquareWave(2048, halfPeriodSamples: 9, amplitude: 12_000);
    var single = new LaserDiscEfmPll();
    byte[] singlePass = single.Process(signal);

    var split = new LaserDiscEfmPll();
    byte[] splitA = split.Process(signal.AsSpan(0, 777));
    byte[] splitB = split.Process(signal.AsSpan(777));
    byte[] splitPass = splitA.Concat(splitB).ToArray();

    AssertTrue(singlePass.Length > 20);
    AssertIntSequence(singlePass.Select(value => (int)value).ToArray(), splitPass.Select(value => (int)value).ToArray());
    foreach (byte value in singlePass)
    {
        AssertTrue(value >= 3 && value <= 11);
    }

    byte[] silent = new LaserDiscEfmPll().Process(Enumerable.Repeat((short)1000, 256).ToArray());
    AssertEqual(0, silent.Length);
}

[Fact(DisplayName = "RF block decode pipeline connects loader filters and demodulator")]
public void RfBlockDecodePipelineConnectsLoaderFiltersAndDemodulator()
{
    const int n = 32;
    const double sampleRate = 32.0;
    const double carrier = 4.0;
    short[] samples = Enumerable.Range(0, n)
        .Select(i => (short)Math.Round(10000.0 * Math.Cos(Math.Tau * carrier * i / sampleRate)))
        .ToArray();
    byte[] bytes = new byte[n * 2];
    for (int i = 0; i < samples.Length; i++)
    {
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), samples[i]);
    }

    Complex[] identity = RfDemodulator.IdentityFilter(n);
    double[] ones = Enumerable.Repeat(1.0, n).ToArray();
    var filters = new DecodeFilterSet(identity, identity, identity, identity, identity, identity, null, ones, ones, ones, ones, ones, ones, null);
    var pipeline = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), filters, sampleRate);

    RfDemodulatedBlock? block = pipeline.DecodeBlock(new MemoryStream(bytes), 0, n);
    if (block is null)
    {
        throw new Exception("Expected decoded RF block.");
    }

    for (int i = 2; i < block.DemodRaw.Length - 2; i++)
    {
        AssertClose(carrier, block.DemodRaw[i], 1e-3);
    }
    AssertEqual(n, block.VideoLowPass.Length);
    AssertEqual(n, block.RfHighPass.Length);
    AssertEqual(null, block.Efm);

    var vhsRustPipeline = new RfBlockDecodePipeline(
        new Pcm16StreamSampleLoader(),
        filters,
        sampleRate,
        new DecodeFilterOptions(FmDemodulatorMode: RfFmDemodulatorMode.VhsRustApproximation));
    RfDemodulatedBlock vhsRustBlock = vhsRustPipeline.DecodeBlock(new MemoryStream(bytes), 0, n)!;
    AssertSequence(
        PortedMath.UnwrapHilbertVhsRustApproximation(vhsRustBlock.Analytic, sampleRate),
        vhsRustBlock.DemodRaw);

    Complex[] zeroFilter = new Complex[n];
    var zeroVideoFilters = new DecodeFilterSet(identity, identity, identity, zeroFilter, identity, identity, null, ones, ones, ones, ones, ones, ones, null);
    var filteredPipeline = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), zeroVideoFilters, sampleRate);
    RfDemodulatedBlock filteredBlock = filteredPipeline.DecodeBlock(new MemoryStream(bytes), 0, n)!;
    AssertClose(0.0, MaxAbs(filteredBlock.Video), 1e-12);

    var rawPipeline = new RfBlockDecodePipeline(
        new Pcm16StreamSampleLoader(),
        zeroVideoFilters,
        sampleRate,
        new DecodeFilterOptions(ExportRawTbc: true));
    RfDemodulatedBlock rawBlock = rawPipeline.DecodeBlock(new MemoryStream(bytes), 0, n)!;
    AssertSequence(rawBlock.DemodRaw, rawBlock.Video);
    AssertTrue(MaxAbs(rawBlock.Video) > 0.1);

    short[] chromaSamples = [1, 2, 3, 4, 5, 6, 7, 8];
    byte[] chromaBytes = BuildPcm16Bytes(chromaSamples);
    Complex[] chromaIdentity = RfDemodulator.IdentityFilter(chromaSamples.Length);
    double[] chromaOnes = Enumerable.Repeat(1.0, chromaSamples.Length).ToArray();
    var chromaFilters = new DecodeFilterSet(
        chromaIdentity,
        chromaIdentity,
        chromaIdentity,
        chromaIdentity,
        chromaIdentity,
        chromaIdentity,
        null,
        chromaOnes,
        chromaOnes,
        chromaOnes,
        chromaOnes,
        chromaOnes,
        chromaOnes,
        null,
        ChromaBurst: chromaIdentity,
        ChromaBurstMagnitude: chromaOnes,
        ChromaOffsetSamples: 2);
    var chromaPipeline = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), chromaFilters, sampleRate);
    RfDemodulatedBlock chromaBlock = chromaPipeline.DecodeBlock(new MemoryStream(chromaBytes), 0, chromaSamples.Length)!;
    double[] expectedChroma = FrequencyDomainFilter.Roll(chromaSamples.Select(value => (double)value).ToArray(), 2);
    double chromaMean = expectedChroma.Average();
    for (int i = 0; i < expectedChroma.Length; i++)
    {
        expectedChroma[i] -= chromaMean;
    }

    AssertTrue(chromaBlock.Chroma is not null);
    AssertSequence(expectedChroma, chromaBlock.Chroma!);

    SosSection[] chromaSos = [new SosSection(0.5, 0.5, 0.0, 1.0, 0.0, 0.0)];
    DecodeFilterSet sosChromaFilters = filters with
    {
        ChromaBurst = identity,
        ChromaBurstMagnitude = ones,
        ChromaBurstSos = chromaSos,
        ChromaOffsetSamples = 1
    };
    var sosChromaPipeline = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), sosChromaFilters, sampleRate);
    RfDemodulatedBlock sosChromaBlock = sosChromaPipeline.DecodeBlock(new MemoryStream(bytes), 0, n)!;
    double[] expectedSosChroma = SosFilter.ApplyForwardBackwardFloat32(
        chromaSos,
        samples.Select(value => (double)value).ToArray());
    expectedSosChroma = VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32(expectedSosChroma, 1);

    AssertSequence(expectedSosChroma, sosChromaBlock.Chroma!);
    AssertTrue(expectedSosChroma.Where((value, i) => Math.Abs(value - samples[i]) > 1e-6).Any());

    var chromaAfcPipeline = new RfBlockDecodePipeline(
        new Pcm16StreamSampleLoader(),
        chromaFilters,
        sampleRate,
        new DecodeFilterOptions(UseChromaAfc: true));
    RfDemodulatedBlock chromaAfcBlock = chromaAfcPipeline.DecodeBlock(new MemoryStream(chromaBytes), 0, chromaSamples.Length)!;
    AssertSequence(chromaSamples.Select(value => (double)value).ToArray(), chromaAfcBlock.Chroma!);

    var referenceFilters = new DecodeFilterSet(
        identity,
        identity,
        identity,
        identity,
        identity,
        identity,
        null,
        ones,
        ones,
        ones,
        ones,
        ones,
        ones,
        null,
        LdVideoBurst: identity,
        LdVideoBurstMagnitude: ones,
        LdVideoPilot: identity,
        LdVideoPilotMagnitude: ones)
    {
        LdVideoBurstOffset = 3
    };
    var referencePipeline = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), referenceFilters, sampleRate);
    RfDemodulatedBlock referenceBlock = referencePipeline.DecodeBlock(new MemoryStream(bytes), 0, n)!;
    AssertTrue(referenceBlock.VideoBurst is not null);
    AssertTrue(referenceBlock.VideoPilot is not null);
    AssertSequence(FrequencyDomainFilter.Roll(referenceBlock.DemodRaw, -3), referenceBlock.VideoBurst!);
    AssertSequence(referenceBlock.DemodRaw, referenceBlock.VideoPilot!);

    var ldQuantizedPipeline = new RfBlockDecodePipeline(
        new Pcm16StreamSampleLoader(),
        referenceFilters,
        40_000_000.0,
        new DecodeFilterOptions(LdClipDemodForVideo: true));
    RfDemodulatedBlock ldQuantized = ldQuantizedPipeline.DecodeBlock(new MemoryStream(bytes), 0, n)!;
    AssertSequence(ldQuantized.Video.Select(value => (double)(float)value).ToArray(), ldQuantized.Video);
    AssertSequence(ldQuantized.DemodRaw.Select(value => (double)(float)value).ToArray(), ldQuantized.DemodRaw);
    AssertSequence(ldQuantized.VideoLowPass.Select(value => (double)(float)value).ToArray(), ldQuantized.VideoLowPass);
    AssertSequence(ldQuantized.RfHighPass.Select(value => (double)(float)value).ToArray(), ldQuantized.RfHighPass);
    AssertSequence(ldQuantized.VideoBurst!.Select(value => (double)(float)value).ToArray(), ldQuantized.VideoBurst!);
    AssertSequence(ldQuantized.VideoPilot!.Select(value => (double)(float)value).ToArray(), ldQuantized.VideoPilot!);

    AssertEqual(null, pipeline.DecodeBlock(new MemoryStream(bytes), n - 1, n));
}

[Fact(DisplayName = "GNU Radio RF AFE bridge matches upstream ZMQ protocol")]
public async Task GnuRadioRfAfeBridgeMatchesUpstreamZmqProtocol()
{
    int sendPort = GnuRadioRfAfeBridge.FindAvailablePort(20_000, 24_999)
        ?? throw new InvalidOperationException("No test ZMQ send port was available.");
    int receivePort = GnuRadioRfAfeBridge.FindAvailablePort(sendPort + 1, 25_999)
        ?? throw new InvalidOperationException("No test ZMQ receive port was available.");
    AssertEqual<int?>(
        receivePort,
        GnuRadioRfAfeBridge.FindAvailablePort(sendPort, receivePort, sendPort));
    var log = new StringWriter();
    using var bridge = new GnuRadioRfAfeBridge(sendPort, receivePort, log);

    double[] input = [1.25, -2.5, 16_777_217.0, Math.PI];
    double[] firstResponse = [10.5, 20.25];
    double[] secondResponse = [-30.75, 40.125];
    using var companionReady = new ManualResetEventSlim();
    Task companion = Task.Factory.StartNew(
        () =>
        {
            using var source = new RequestSocket();
            using var sink = new ResponseSocket();
            source.Options.Linger = TimeSpan.Zero;
            sink.Options.Linger = TimeSpan.Zero;
            source.Connect($"tcp://localhost:{sendPort}");
            sink.Bind($"tcp://*:{receivePort}");
            companionReady.Set();

            source.SendFrame(Array.Empty<byte>());
            double[] sentInput = ReadFloat32Samples(source.ReceiveFrameBytes());
            AssertSequence(input.Select(value => (double)(float)value).ToArray(), sentInput);

            AssertTrue(sink.ReceiveFrameBytes().SequenceEqual([(byte)'0']));
            sink.SendFrame(BuildFloat32Bytes(firstResponse));
            AssertTrue(sink.ReceiveFrameBytes().SequenceEqual([(byte)'0']));
            sink.SendFrame(BuildFloat32Bytes(secondResponse));
        },
        TestContext.Current.CancellationToken,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default);

    AssertTrue(companionReady.Wait(
        TimeSpan.FromSeconds(5),
        TestContext.Current.CancellationToken));
    double[] processed = bridge.Process(input);
    await companion.WaitAsync(
        TimeSpan.FromSeconds(5),
        TestContext.Current.CancellationToken);
    AssertSequence(firstResponse.Concat(secondResponse).ToArray(), processed);
    AssertTrue(log.ToString().Contains($"tcp://localhost:{sendPort}", StringComparison.Ordinal));
    AssertTrue(log.ToString().Contains($"tcp://*:{receivePort}", StringComparison.Ordinal));

    AssertThrows<ArgumentOutOfRangeException>(() => GnuRadioRfAfeBridge.FindAvailablePort(10, 9));

    const int blockLength = 8;
    Complex[] identity = RfDemodulator.IdentityFilter(blockLength);
    double[] ones = Enumerable.Repeat(1.0, blockLength).ToArray();
    var filters = new DecodeFilterSet(
        identity, identity, identity, identity, identity, identity, null,
        ones, ones, ones, ones, ones, ones, null);
    var processor = new TestRfInputProcessor(values => values.Select(value => value + 100.0).ToArray());
    var pipeline = new RfBlockDecodePipeline(
        new Pcm16StreamSampleLoader(),
        filters,
        sampleRateHz: blockLength,
        inputProcessor: processor);
    RfPipelineBlock pipelineBlock = pipeline.DecodeBlockWithInput(
        new MemoryStream(BuildPcm16Bytes([1, 2, 3, 4, 5, 6, 7, 8])),
        sample: 0,
        blockLength)!;
    AssertSequence([101, 102, 103, 104, 105, 106, 107, 108], pipelineBlock.Input);
    pipeline.Dispose();
    AssertTrue(processor.Disposed);
}

[Fact(DisplayName = "RF block decode pipeline emits LD EFM blocks")]
public void RfBlockDecodePipelineEmitsLdEfmBlocks()
{
    const int n = 32;
    const double sampleRate = 32.0;
    byte[] bytes = BuildPcm16Bytes(Enumerable.Repeat((short)20000, n).ToArray());
    Complex[] identity = RfDemodulator.IdentityFilter(n);
    Complex[] doubleGain = Enumerable.Repeat(new Complex(2.0, 0.0), n).ToArray();
    double[] ones = Enumerable.Repeat(1.0, n).ToArray();
    double[] twos = Enumerable.Repeat(2.0, n).ToArray();
    var filters = new DecodeFilterSet(identity, identity, identity, identity, identity, identity, doubleGain, ones, ones, ones, ones, ones, ones, twos);
    var pipeline = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), filters, sampleRate);

    RfDemodulatedBlock block = pipeline.DecodeBlock(new MemoryStream(bytes), 0, n)!;
    AssertTrue(block.Efm is not null);
    AssertEqual(n, block.Efm!.Length);
    AssertIntSequence(Enumerable.Repeat((int)short.MaxValue, n).ToArray(), block.Efm.Select(value => (int)value).ToArray());

    const int streamBlockLength = 16;
    const int blockCut = 2;
    const int blockCutEnd = 2;
    Complex[] streamIdentity = RfDemodulator.IdentityFilter(streamBlockLength);
    double[] streamOnes = Enumerable.Repeat(1.0, streamBlockLength).ToArray();
    var streamFilters = new DecodeFilterSet(
        streamIdentity,
        streamIdentity,
        streamIdentity,
        streamIdentity,
        streamIdentity,
        streamIdentity,
        streamIdentity,
        streamOnes,
        streamOnes,
        streamOnes,
        streamOnes,
        streamOnes,
        streamOnes,
        streamOnes,
        ChromaBurst: streamIdentity,
        ChromaBurstMagnitude: streamOnes,
        LdVideoBurst: streamIdentity,
        LdVideoBurstMagnitude: streamOnes,
        LdVideoPilot: streamIdentity,
        LdVideoPilotMagnitude: streamOnes)
    {
        LdVideoBurstOffset = 3
    };
    byte[] streamBytes = BuildPcm16Bytes(Enumerable.Repeat((short)123, 40).ToArray());
    var streamPipeline = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), streamFilters, streamBlockLength);
    var streamDecoder = new RfBlockStreamDecoder(streamPipeline, streamBlockLength, blockCut, blockCutEnd);

    RfDecodedSpan span = streamDecoder.Read(new MemoryStream(streamBytes), begin: 5, length: 15)!;
    AssertTrue(span.Efm is not null);
    AssertIntSequence(Enumerable.Repeat(123, 15).ToArray(), span.Efm!.Select(value => (int)value).ToArray());
    AssertTrue(span.Chroma is not null);
    AssertEqual(15, span.Chroma!.Length);
    AssertClose(0.0, MaxAbs(span.Chroma), 1e-12);
    AssertTrue(span.VideoBurst is not null);
    AssertTrue(span.VideoPilot is not null);
    AssertEqual(15, span.VideoBurst!.Length);
    AssertEqual(15, span.VideoPilot!.Length);
}

[Fact(DisplayName = "RF block decode pipeline handles CVBS direct luma")]
public void RfBlockDecodePipelineHandlesCvbsDirectLuma()
{
    const int n = 32;
    const double sampleRate = 32.0;
    short[] samples = Enumerable.Range(0, n).Select(value => (short)(value * 10)).ToArray();
    byte[] bytes = BuildPcm16Bytes(samples);
    Complex[] identity = RfDemodulator.IdentityFilter(n);
    Complex[] zero = new Complex[n];
    double[] ones = Enumerable.Repeat(1.0, n).ToArray();
    var filters = new DecodeFilterSet(
        identity,
        identity,
        identity,
        zero,
        identity,
        identity,
        null,
        ones,
        ones,
        ones,
        new double[n],
        ones,
        ones,
        null,
        CvbsVideoBurst: identity,
        CvbsVideoBurstMagnitude: ones);
    var converter = new VideoOutputConverter(
        ire0: 100.0,
        hzIre: 10.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 1.0);
    var autoSyncPipeline = new RfBlockDecodePipeline(
        new Pcm16StreamSampleLoader(),
        filters,
        sampleRate,
        cvbsOptions: new CvbsDecodeOptions(AutoSync: true, converter));

    RfDemodulatedBlock autoSync = autoSyncPipeline.DecodeBlock(new MemoryStream(bytes), 0, n)!;
    double[] reconstructed = CvbsFftRoundTrip(samples.Select(value => (double)value).ToArray());
    AssertSequence(reconstructed, autoSync.DemodRaw);
    AssertSequence(reconstructed, autoSync.Video);
    AssertSequence(
        CvbsFftRoundTrip(reconstructed).Select(value => (double)(float)value).ToArray(),
        autoSync.VideoBurst!);
    AssertEqual(0, autoSync.Analytic.Length);

    var noAutoSyncPipeline = new RfBlockDecodePipeline(
        new Pcm16StreamSampleLoader(),
        filters,
        sampleRate,
        cvbsOptions: new CvbsDecodeOptions(AutoSync: false, converter));
    RfDemodulatedBlock noAutoSync = noAutoSyncPipeline.DecodeBlock(new MemoryStream(bytes), 0, n)!;
    double[] expectedMapped = RfBlockDecodePipeline.ConvertCvbsRawToHz(reconstructed, converter);
    AssertSequence(expectedMapped, noAutoSync.DemodRaw);
    AssertSequence(expectedMapped, noAutoSync.Video);
    AssertSequence(
        CvbsFftRoundTrip(expectedMapped).Select(value => (double)(float)value).ToArray(),
        noAutoSync.VideoBurst!);

    DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "input.s16",
        "out"
    ]), blockLength: 4096);
    byte[] sessionBytes = BuildPcm16Bytes(Enumerable.Range(0, session.BlockLength).Select(value => (short)(value % 100)).ToArray());
    RfDemodulatedBlock sessionBlock = session.Pipeline.DecodeBlock(new MemoryStream(sessionBytes), 0, session.BlockLength)!;
    AssertClose(0.0, sessionBlock.DemodRaw[0], 1e-9);
    AssertClose(1.0, sessionBlock.DemodRaw[1], 1e-9);
    AssertSequence(sessionBlock.DemodRaw, sessionBlock.Video);
    AssertTrue(sessionBlock.VideoBurst is not null);
}

[Fact(DisplayName = "CVBS v0.4 block filters match upstream float32 hashes")]
public void CvbsV04BlockFiltersMatchUpstreamFloat32Hashes()
{
    const int blockLength = 32768;
    FormatParameterSet parameters = FormatCatalog.Default.GetCvbsParameters("NTSC");
    uint state = 0x12345678;
    var input = new double[blockLength];
    for (int i = 0; i < input.Length; i++)
    {
        state = unchecked((state * 1664525) + 1013904223);
        int value = (int)((state >> 8) & 0xFFFF) - 32768;
        input[i] = value == 0 ? 1 : value;
    }

    AssertCvbsV04Hashes(
        parameters,
        input,
        new DecodeFilterOptions(),
        autoSync: true,
        "3DAE4DFDEA2CB35381BAB7FA78905D9AB0DFD534CABD834F7805724CA69441D0",
        "36AC5FFB7704AF4B8004CF08D3B5DE8EFCB2161EB65593C8FBDEBB28DAEBF5CB",
        "7977594BEB52A0C6BA1C1CE96A62F3C036FCDF81B9F6FAC467E1BADB380FD0B1",
        "45F1F20764D84B3950C3E216FB827C78736DC31DC210EF418C18BC3F4B024159",
        "EBB605C0FD21EE5499202CE9456DB5B28538DA421215F66BEC1FC4CDF620B80A");
    AssertCvbsV04Hashes(
        parameters,
        input,
        new DecodeFilterOptions(),
        autoSync: false,
        "81D70D24493E54E3094D9CBD62F9AE2B7975A8DC8FCCE044C865C5643E629EBF",
        "EF971B10B1B630C3E55D4A9C0100DB30CB5034F9FE80AD6A179A152634EC31D0",
        "2AB184BA686E60AFC61737E665CD23A5914B895B8DF05F417CE575A3D7A368E3",
        "BE92347A04CAFCDF0D71409EE64918F6C7F4647EA0434211AF00BEB4B7A95662",
        "3D9B7A1A7403727941C4F8C0E758F1E458C842D38E385C15DE51DCA92352A986");
    AssertCvbsV04Hashes(
        parameters,
        input,
        new DecodeFilterOptions(VideoNotchHz: 2_500_000.0, VideoNotchQ: 15.0),
        autoSync: true,
        "9064E2552859B8CD15CEED9141B382E6458B85955E0CB36D96008CBE2A349222",
        "CF856DDC49407AB9F37873D218B7F3A35AC73F570C6B28E6C70880D45183E11D",
        "FD22A43C118D6BBEA7B357FB9535DC338F09047688BC7701FFC9355B3C7FE5A7",
        "99D7FC86631EAB0A8B275425359D059E619115D6D52EBA8DD994B426CD4922C4",
        "A62D9F7CBB1F31813D1B52BE6B83C42EB3D4C341529027C7A22805301C975F74");
}

static void AssertCvbsV04Hashes(
    FormatParameterSet parameters,
    double[] input,
    DecodeFilterOptions options,
    bool autoSync,
    string demodDoubleHash,
    string video05DoubleHash,
    string demodHash,
    string video05Hash,
    string burstHash)
{
    DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(
        parameters,
        40_000_000.0,
        input.Length,
        options);
    using var pipeline = new RfBlockDecodePipeline(
        new Pcm16StreamSampleLoader(),
        filters,
        40_000_000.0,
        options,
        new CvbsDecodeOptions(autoSync, VideoOutputConverter.FromParameters(parameters)));
    RfDemodulatedBlock block = pipeline.DecodePreparedBlock(input).Demodulated;
    AssertEqual(demodDoubleHash, DoubleBitsSha256(block.DemodRaw));
    AssertEqual(video05DoubleHash, DoubleBitsSha256(block.VideoLowPass));
    AssertEqual(demodHash, FloatBitsSha256(block.DemodRaw));
    AssertEqual(video05Hash, FloatBitsSha256(block.VideoLowPass));
    AssertEqual(burstHash, FloatBitsSha256(block.VideoBurst!));
}

[Fact(DisplayName = "CVBS DUCC real FFT filtering matches SciPy double bits")]
public void CvbsDuccRealFftFilteringMatchesScipyDoubleBits()
{
    const int blockLength = 32_768;
    uint state = 0x12345678;
    var input = new double[blockLength];
    for (int i = 0; i < input.Length; i++)
    {
        state = unchecked((state * 1664525) + 1013904223);
        int value = (int)((state >> 8) & 0xFFFF) - 32768;
        input[i] = value == 0 ? 1 : value;
    }

    WindowsFrozenBitOracle.Equal(
        "A8B3FFBA42B93344094A5BD9B3056EE8E1358FC589EAB1AB0F9C47C634E71560",
        DoubleBitsSha256(input));

    DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(
        FormatCatalog.Default.GetCvbsParameters("NTSC"),
        40_000_000.0,
        blockLength);
    WindowsFrozenBitOracle.Equal(
        "7E0AA1AB29320D3DFDB5C8C5843274C57611EB30434335A32EE61775DDCF1E35",
        ComplexBitsSha256(filters.VideoLowPass05));

    Complex[] halfSpectrum = PocketFftComplex.ForwardDuccReal(input);
    WindowsFrozenBitOracle.Equal(
        "14467469A931E878E066F4E9F7CB04950D951A32DD5FFB7A6BD9B4BF693F1768",
        ComplexBitsSha256(halfSpectrum));
    double[] reconstructed = PocketFftComplex.InverseDuccReal(halfSpectrum, blockLength);
    WindowsFrozenBitOracle.Equal(
        "3DAE4DFDEA2CB35381BAB7FA78905D9AB0DFD534CABD834F7805724CA69441D0",
        DoubleBitsSha256(reconstructed));
    Complex[] reconstructedSpectrum = PocketFftComplex.ForwardDuccReal(reconstructed);
    WindowsFrozenBitOracle.Equal(
        "4536090FA1058E7761561A0A2377188ED1A9F96167F6C746C5D26E48740F1D01",
        ComplexBitsSha256(reconstructedSpectrum));

    var filteredSpectrum = new Complex[reconstructedSpectrum.Length];
    for (int i = 0; i < filteredSpectrum.Length; i++)
    {
        Complex value = reconstructedSpectrum[i];
        Complex coefficient = filters.VideoLowPass05[i];
        filteredSpectrum[i] = new Complex(
            Math.FusedMultiplyAdd(
                value.Real,
                coefficient.Real,
                -(value.Imaginary * coefficient.Imaginary)),
            Math.FusedMultiplyAdd(
                value.Real,
                coefficient.Imaginary,
                value.Imaginary * coefficient.Real));
    }

    WindowsFrozenBitOracle.Equal(
        "8B98C81888AC03D255815CA8043790BD502890A4CD68541DCC9FDE80E5922339",
        ComplexBitsSha256(filteredSpectrum));
    WindowsFrozenBitOracle.Equal(
        "40B996E074F1A1CD7A8F9989864CD61F4457CCFCFAC5C1B4B62629A307D83593",
        DoubleBitsSha256(PocketFftComplex.InverseDuccReal(filteredSpectrum, blockLength)));

    double[] secondRoundTrip = PocketFftComplex.InverseDuccReal(
        reconstructedSpectrum,
        blockLength);
    WindowsFrozenBitOracle.Equal(
        "5347913DE0967DB8EB0605C4603769AA2150CBB8CF03103BA3A7334C39CE5855",
        DoubleBitsSha256(secondRoundTrip));
    AssertThrows<ArgumentException>(() => PocketFftComplex.InverseDuccReal(halfSpectrum, 1024));
}

static double[] CvbsFftRoundTrip(ReadOnlySpan<double> input)
{
    Complex[] halfSpectrum = PocketFftComplex.ForwardDuccReal(input);
    return PocketFftComplex.InverseDuccReal(halfSpectrum, input.Length);
}

[Fact(DisplayName = "RF block stream decoder stitches overlap-save blocks")]
public void RfBlockStreamDecoderStitchesOverlapSaveBlocks()
{
    const int blockLength = 16;
    const int blockCut = 2;
    const int blockCutEnd = 2;
    const double sampleRate = 16.0;
    byte[] bytes = BuildPcm16Bytes(Enumerable.Range(0, 64).Select(value => (short)value).ToArray());
    Complex[] identity = RfDemodulator.IdentityFilter(blockLength);
    double[] ones = Enumerable.Repeat(1.0, blockLength).ToArray();
    var filters = new DecodeFilterSet(identity, identity, identity, identity, identity, identity, null, ones, ones, ones, ones, ones, ones, null);
    var pipeline = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), filters, sampleRate);
    var streamDecoder = new RfBlockStreamDecoder(pipeline, blockLength, blockCut, blockCutEnd);

    AssertEqual(12, streamDecoder.BlockStride);
    RfDecodedSpan? span = streamDecoder.Read(new MemoryStream(bytes), begin: 5, length: 15);
    if (span is null)
    {
        throw new Exception("Expected decoded span.");
    }

    AssertEqual(5L, span.StartSample);
    AssertSequence(Enumerable.Range(7, 15).Select(value => (double)value).ToArray(), span.Input);
    AssertEqual(15, span.Video.Length);
    AssertEqual(15, span.DemodRaw.Length);
    AssertEqual(15, span.Envelope!.Length);
    AssertEqual(15, span.VideoLowPass!.Length);
    AssertEqual(15, span.RfHighPass!.Length);

    var parallelPipeline = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), filters, sampleRate);
    var parallelDecoder = new RfBlockStreamDecoder(
        parallelPipeline,
        blockLength,
        blockCut,
        blockCutEnd,
        workerThreads: 4);
    RfDecodedSpan parallel = parallelDecoder.Read(new MemoryStream(bytes), begin: 5, length: 15)
        ?? throw new Exception("Expected parallel decoded span.");
    AssertEqual(4, parallelDecoder.WorkerThreads);
    AssertSequence(span.Input, parallel.Input);
    AssertSequence(span.Video, parallel.Video);
    AssertSequence(span.DemodRaw, parallel.DemodRaw);
    AssertSequence(span.Envelope!, parallel.Envelope!);
    AssertSequence(span.VideoLowPass!, parallel.VideoLowPass!);
    AssertSequence(span.RfHighPass!, parallel.RfHighPass!);

    DecodeFilterSet delayedFilters = filters with { RfHighPassOffset = 1 };
    var delayedPipeline = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), delayedFilters, sampleRate);
    var delayedDecoder = new RfBlockStreamDecoder(delayedPipeline, blockLength, blockCut, blockCutEnd);
    RfDecodedSpan delayed = delayedDecoder.Read(new MemoryStream(bytes), begin: 5, length: 15)
        ?? throw new Exception("Expected delay-aligned decoded span.");
    AssertSequence(
        Enumerable.Range(6, 15).Select(value => (double)value).ToArray(),
        delayed.RfHighPass!);
    AssertSequence(span.Input, delayed.Input);
    AssertSequence(span.Video, delayed.Video);

    var statefulPipeline = new RfBlockDecodePipeline(
        new Pcm16StreamSampleLoader(),
        filters,
        sampleRate,
        new DecodeFilterOptions(SharpnessEq: new SharpnessEqOptions(
            Level: 0.5,
            CornerHz: 2.0,
            TransitionHz: 1.0,
            OrderLimit: 2)));
    var statefulDecoder = new RfBlockStreamDecoder(
        statefulPipeline,
        blockLength,
        blockCut,
        blockCutEnd,
        workerThreads: 4);
    RfDecodedSpan statefulFirst = statefulDecoder.Read(new MemoryStream(bytes), begin: 0, length: 24)
        ?? throw new Exception("Expected first stateful decoded span.");
    RfDecodedSpan statefulOverlap = statefulDecoder.Read(new MemoryStream(bytes), begin: 12, length: 24)
        ?? throw new Exception("Expected overlapping stateful decoded span.");
    AssertSequence(statefulFirst.DemodRaw[12..24], statefulOverlap.DemodRaw[..12]);
    AssertSequence(statefulFirst.Video[12..24], statefulOverlap.Video[..12]);

    var statefulGapPipeline = new RfBlockDecodePipeline(
        new Pcm16StreamSampleLoader(),
        filters,
        sampleRate,
        new DecodeFilterOptions(SharpnessEq: new SharpnessEqOptions(0.5, 2.0, 1.0, 2)));
    var statefulGapDecoder = new RfBlockStreamDecoder(
        statefulGapPipeline,
        blockLength,
        blockCut,
        blockCutEnd);
    _ = statefulGapDecoder.Read(new MemoryStream(bytes), begin: 0, length: 24);
    _ = statefulGapDecoder.Read(new MemoryStream(bytes), begin: 36, length: 12);
    RfDecodedSpan warmedGap = statefulGapDecoder.Read(new MemoryStream(bytes), begin: 24, length: 24)
        ?? throw new Exception("Expected cached stateful gap span.");

    var statefulReferencePipeline = new RfBlockDecodePipeline(
        new Pcm16StreamSampleLoader(),
        filters,
        sampleRate,
        new DecodeFilterOptions(SharpnessEq: new SharpnessEqOptions(0.5, 2.0, 1.0, 2)));
    var statefulReferenceDecoder = new RfBlockStreamDecoder(
        statefulReferencePipeline,
        blockLength,
        blockCut,
        blockCutEnd);
    RfDecodedSpan statefulReference = statefulReferenceDecoder.Read(new MemoryStream(bytes), begin: 0, length: 48)
        ?? throw new Exception("Expected stateful reference span.");
    AssertSequence(statefulReference.DemodRaw[24..48], warmedGap.DemodRaw);
    AssertSequence(statefulReference.Video[24..48], warmedGap.Video);

    var delayedParallelPipeline = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), delayedFilters, sampleRate);
    var delayedParallelDecoder = new RfBlockStreamDecoder(
        delayedParallelPipeline,
        blockLength,
        blockCut,
        blockCutEnd,
        workerThreads: 4);
    RfDecodedSpan delayedParallel = delayedParallelDecoder.Read(new MemoryStream(bytes), begin: 5, length: 15)
        ?? throw new Exception("Expected parallel delay-aligned decoded span.");
    AssertSequence(delayed.RfHighPass!, delayedParallel.RfHighPass!);

    DecodeFilterSet advancedFilters = filters with { RfHighPassOffset = -1 };
    var advancedPipeline = new RfBlockDecodePipeline(new Pcm16StreamSampleLoader(), advancedFilters, sampleRate);
    var advancedDecoder = new RfBlockStreamDecoder(advancedPipeline, blockLength, blockCut, blockCutEnd);
    RfDecodedSpan advanced = advancedDecoder.Read(new MemoryStream(bytes), begin: 5, length: 15)
        ?? throw new Exception("Expected advance-aligned decoded span.");
    AssertSequence(
        Enumerable.Range(8, 15).Select(value => (double)value).ToArray(),
        advanced.RfHighPass!);

    RfDecodedSpan empty = streamDecoder.Read(new MemoryStream(bytes), begin: 4, length: 0)!;
    AssertEqual(0, empty.Input.Length);

    byte[] shortBytes = BuildPcm16Bytes(Enumerable.Range(0, 28).Select(value => (short)value).ToArray());
    AssertEqual(null, streamDecoder.Read(new MemoryStream(shortBytes), begin: 20, length: 10));
    AssertThrows<ArgumentException>(() => new RfBlockStreamDecoder(pipeline, blockLength: 8, blockCut: 4, blockCutEnd: 4));
    AssertThrows<ArgumentOutOfRangeException>(() => new RfBlockStreamDecoder(pipeline, blockLength, blockCut, blockCutEnd, workerThreads: -1));
    AssertThrows<ArgumentOutOfRangeException>(() => new RfBlockStreamDecoder(pipeline, blockLength, blockCut, blockCutEnd, prefetchBlocks: -1));
}

[Fact(DisplayName = "SOS filter applies forward and forward-backward filtering")]
public void SosFilterAppliesForwardAndForwardBackwardFiltering()
{
    SosSection[] identity = SosFilter.FromScipyArray(1, [1, 0, 0, 1, 0, 0]);
    AssertSequence([1, 2, 3, 4], SosFilter.ApplyForward(identity, [1, 2, 3, 4]));
    AssertSequence([1, 2, 3, 4], SosFilter.ApplyForwardBackward(identity, [1, 2, 3, 4], padLength: 0));

    SosSection[] lowPass = SosFilter.FromScipyArray(1, [0.5, 0, 0, 1, -0.5, 0]);
    AssertSequence([0.5, 0.75, 0.875], SosFilter.ApplyForward(lowPass, [1, 1, 1]));
    AssertSequence([1, 1, 1, 1, 1, 1, 1, 1], SosFilter.ApplyForwardBackward(lowPass, [1, 1, 1, 1, 1, 1, 1, 1]));
    AssertEqual(6, SosFilter.DefaultPadLength(lowPass));

    double[,] zi = SosFilter.SteadyStateInitialConditions(lowPass);
    AssertClose(0.5, zi[0, 0], 1e-12);
    AssertClose(0.0, zi[0, 1], 1e-12);

    SosSection[] nonBinary = SosFilter.FromScipyArray(
        1,
        [0.123456789, 0.234567891, 0.123456789, 1.0, -0.345678912, 0.123456789]);
    double[] signal = Enumerable.Range(0, 32).Select(i => Math.Sin(i * 0.37) * 1000.0).ToArray();
    double[] float32 = SosFilter.ApplyForwardBackwardFloat32(nonBinary, signal);
    AssertSequence(float32.Select(value => (double)(float)value).ToArray(), float32);
    double[] float64 = SosFilter.ApplyForwardBackward(nonBinary, signal);
    AssertTrue(float32.Where((value, i) => value != float64[i]).Any());

    double[] rustInput = Enumerable.Range(0, 32)
        .Select(index => (double)((((index * 37) % 19) - 9) * 17))
        .ToArray();
    uint[] rustBits =
    [
        3261761440, 1092793341, 1110893777, 1111851246, 1109703267, 1107514260, 1104092684, 1100718532,
        1095782194, 1087418848, 975120384, 3234896008, 3243261489, 3248209863, 3251616036, 3255022434,
        3257094770, 3258878218, 3257845104, 3247751310, 1100267661, 1110361455, 1111394570, 1109611124,
        1107538790, 1104132378, 1100726126, 1095777494, 1087413279, 995687424, 3234886930, 3243277327
    ];
    double[] rustCompatible = SosFilter.ApplyForwardBackwardFloat32(nonBinary, rustInput);
    for (int i = 0; i < rustBits.Length; i++)
    {
        AssertEqual(rustBits[i], BitConverter.SingleToUInt32Bits((float)rustCompatible[i]));
    }
}
}
