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
[Fact(DisplayName = "FFT round-trips complex samples")]
public void FftRoundTripsComplexSamples()
{
    Complex[] input =
    [
        new Complex(1, 2),
        new Complex(3, -1),
        new Complex(0, 0.5),
        new Complex(-2, 4),
        new Complex(5, 0),
        new Complex(-1, -1),
        new Complex(2, 2),
        new Complex(0, -3)
    ];

    Complex[] spectrum = FastFourierTransform.Forward(input);
    Complex[] roundTrip = FastFourierTransform.Inverse(spectrum);
    AssertComplexSequence(input, roundTrip, 1e-12);
    AssertThrows<ArgumentException>(() => FastFourierTransform.Forward([1.0, 2.0, 3.0]));

    Complex[] arbitrary = FastFourierTransform.ForwardAnyLength([1.0, 2.0, 3.0]);
    AssertComplexSequence(
        [
            new Complex(6.0, 0.0),
            new Complex(-1.5, Math.Sqrt(3.0) / 2.0),
            new Complex(-1.5, -Math.Sqrt(3.0) / 2.0)
        ],
        arbitrary,
        1e-12);

    double[] pocketInput = Enumerable.Range(0, 32)
        .Select(i => ((((i * 37) % 101) - 50) / 7.0))
        .ToArray();
    Complex[] pocketSpectrum = PocketFftReal.Forward(pocketInput);
    ulong[] expectedSpectrumBits =
    [
        13835058055282163712UL, 0UL,
        13837488070422103640UL, 4617572491043400501UL,
        13835567031234699046UL, 4594495300033290048UL,
        13849200329768882624UL, 4627365117720238004UL,
        13839508760067471504UL, 4607849324652951936UL,
        13830409813963133184UL, 13833922836641819600UL,
        13850435346296224210UL, 4619803001473520042UL,
        13841527284487530352UL, 13829620100269872344UL,
        4611686018427387904UL, 13835058055282163712UL,
        13855010667504094478UL, 13845835037866143772UL,
        13850435346296224210UL, 13846057476987553055UL,
        13853482893817393680UL, 13851309221333289420UL,
        4630380693095538276UL, 4629982627366005415UL,
        4616673146621170666UL, 4614003683221632092UL,
        13835567031234699042UL, 13845529130137268088UL,
        4617183252080502104UL, 4624236675447915160UL,
        4611686018427387904UL, 0UL
    ];
    for (int i = 0; i < pocketSpectrum.Length; i++)
    {
        WindowsFrozenBitOracle.Equal(expectedSpectrumBits[2 * i], BitConverter.DoubleToUInt64Bits(pocketSpectrum[i].Real));
        WindowsFrozenBitOracle.Equal(expectedSpectrumBits[(2 * i) + 1], BitConverter.DoubleToUInt64Bits(pocketSpectrum[i].Imaginary));
    }

    double[] pocketInverse = PocketFftReal.Inverse(pocketSpectrum, pocketInput.Length);
    ulong[] expectedInverseBits =
    [
        13843100197473896740UL, 13834414683906825072UL,
        4614902875304081116UL, 13841491769035550134UL,
        13824764113276745424UL, 4617154675117766364UL,
        13839883340597203529UL, 4607182418800017408UL,
        4618763103556112968UL, 13836988169408179640UL,
        4612651075490395865UL, 13842617668942392758UL,
        13832484569780809142UL, 4615867932367089080UL,
        13841009240504046152UL, 13596367275031527424UL,
        4617637203649270344UL, 13839239969221864888UL,
        4609112532926033335UL, 4619245632087616950UL,
        13836023112345171676UL, 4613616132553403830UL,
        13842135140410888779UL, 13830554455654793216UL,
        4616511303742427720UL, 13840526711972542170UL,
        4601392076421969624UL, 4618119732180774326UL,
        13838274912158856923UL, 4611042647052049261UL,
        4619728160619120934UL, 13835058055282163711UL
    ];
    for (int i = 0; i < pocketInverse.Length; i++)
    {
        WindowsFrozenBitOracle.Equal(expectedInverseBits[i], BitConverter.DoubleToUInt64Bits(pocketInverse[i]));
    }

    AssertThrows<ArgumentException>(() => PocketFftReal.Forward([1.0, 2.0, 3.0]));
    AssertThrows<ArgumentException>(() => PocketFftReal.Inverse([Complex.One], 4));
}

[Fact(DisplayName = "pocket complex FFT matches NumPy bit patterns")]
public void PocketComplexFftMatchesNumpyBitPatterns()
{
    Complex[] input = Enumerable.Range(0, 64)
        .Select(i => new Complex(
            ((((i * 37) % 101) - 50) / 8.0),
            ((((i * 19) % 67) - 30) / 16.0)))
        .ToArray();

    Complex[] spectrum = PocketFftComplex.Forward(input);
    WindowsFrozenBitOracle.Equal(
        "A61BAE490D21D7C0FA7F931044D220A1CEF8C0B15F21852F4323B7A0E48EFA1B",
        ComplexBitsSha256(spectrum));
    WindowsFrozenBitOracle.Equal(
        "FCB55A58B16247A7213A85788A7D0B21B2C9B2428AAED5826783C31C45E25EDE",
        ComplexBitsSha256(PocketFftComplex.Inverse(spectrum)));

    double[] real = input.Select(value => value.Real).ToArray();
    AssertComplexSequence(
        PocketFftComplex.Forward(real.Select(value => new Complex(value, 0.0)).ToArray()),
        PocketFftComplex.ForwardReal(real),
        0.0);
    AssertThrows<ArgumentException>(() => PocketFftComplex.Forward([Complex.One, Complex.Zero, Complex.One]));
    AssertThrows<ArgumentException>(() => PocketFftComplex.Inverse([Complex.One]));
}

[Fact(DisplayName = "pocket complex FFT odd-pass output remains bit-exact")]
public void PocketComplexFftOddPassOutputRemainsBitExact()
{
    const int length = 32_768;
    double[] input = Enumerable.Range(0, length)
        .Select(index => Math.Sin(index * 0.017) + (0.25 * Math.Cos(index * 0.031)))
        .ToArray();
    var output = new Complex[length];

    PocketFftComplex.ForwardReal(input, output);
    Complex[] inverse = PocketFftComplex.Inverse(output);
    AssertEqual(
        "950264D00BFBB9E577539DD1CD8BAE660B3EA9EAC82DD131794CAA108341061B",
        ComplexBitsSha256(output));
    AssertEqual(
        "3CC982F0D601FD7B484FECAF26FC912F0DDF77593B378E1E45ED9B9EBB1EF5B5",
        ComplexBitsSha256(inverse));
}

[Fact(DisplayName = "analytic signal recovers sinusoid quadrature")]
public void AnalyticSignalRecoversSinusoidQuadrature()
{
    const int n = 16;
    double[] input = Enumerable.Range(0, n)
        .Select(i => Math.Cos(Math.Tau * 2.0 * i / n))
        .ToArray();

    Complex[] analytic = AnalyticSignal.FromReal(input);
    for (int i = 0; i < n; i++)
    {
        double expectedReal = Math.Cos(Math.Tau * 2.0 * i / n);
        double expectedImaginary = Math.Sin(Math.Tau * 2.0 * i / n);
        AssertClose(expectedReal, analytic[i].Real, 1e-12);
        AssertClose(expectedImaginary, analytic[i].Imaginary, 1e-12);
    }
}

[Fact(DisplayName = "analytic FM demod recovers generated frequency")]
public void AnalyticFmDemodRecoversGeneratedFrequency()
{
    const int n = 32;
    const double sampleRate = 32.0;
    const double frequency = 4.0;
    Complex[] analytic = Enumerable.Range(0, n)
        .Select(i => Complex.FromPolarCoordinates(1.0, Math.Tau * frequency * i / sampleRate))
        .ToArray();

    double[] demod = AnalyticSignal.FmDemodulateAnalytic(analytic, sampleRate);
    AssertClose(0.0, demod[0], 1e-12);
    for (int i = 1; i < demod.Length; i++)
    {
        AssertClose(frequency, demod[i], 1e-12);
    }

    double[] real = analytic.Select(value => value.Real).ToArray();
    double[] realDemod = AnalyticSignal.FmDemodulate(real, sampleRate);
    for (int i = 2; i < realDemod.Length - 2; i++)
    {
        AssertClose(frequency, realDemod[i], 1e-10);
    }
}

[Fact(DisplayName = "RF demodulator recovers FM block with frequency filters")]
public void RfDemodulatorRecoversFmBlockWithFrequencyFilters()
{
    const int n = 32;
    const double sampleRate = 32.0;
    const double carrier = 4.0;
    double[] raw = Enumerable.Range(0, n)
        .Select(i => Math.Cos(Math.Tau * carrier * i / sampleRate))
        .ToArray();

    var demodulator = new RfDemodulator(sampleRate);
    Complex[] identity = RfDemodulator.IdentityFilter(n);
    RfDemodulatedBlock block = demodulator.Demodulate(raw, identity, identity);
    Complex[] precomputedSpectrum = PocketFftComplex.ForwardDuccRealFull(raw);
    RfDemodulatedBlock precomputedBlock = demodulator.Demodulate(
        raw,
        identity,
        identity,
        Array.Empty<Complex>(),
        identity,
        identity,
        precomputedInputSpectrum: precomputedSpectrum);
    AssertSequence(block.Video, precomputedBlock.Video);
    AssertSequence(block.DemodRaw, precomputedBlock.DemodRaw);
    AssertComplexSequence(block.Analytic, precomputedBlock.Analytic, 0.0);
    AssertEqual(n, block.Envelope.Length);
    AssertEqual(n, block.VideoLowPass.Length);
    AssertEqual(n, block.RfHighPass.Length);
    for (int i = 0; i < block.Envelope.Length; i++)
    {
        AssertClose(1.0, block.Envelope[i], 1e-12);
    }

    for (int i = 2; i < block.DemodRaw.Length - 2; i++)
    {
        AssertClose(carrier, block.DemodRaw[i], 1e-10);
        AssertClose(carrier, block.Video[i], 1e-10);
        AssertClose(carrier, block.VideoLowPass[i], 1e-10);
        AssertClose(raw[i], block.RfHighPass[i], 1e-10);
    }

    Complex[] zeroVideo = new Complex[n];
    RfDemodulatedBlock muted = demodulator.Demodulate(raw, identity, zeroVideo);
    AssertSequence(new double[n], muted.Video);
    AssertSequence(new double[n], muted.VideoLowPass);
    RfDemodulatedBlock lowPassMuted = demodulator.Demodulate(raw, identity, identity, zeroVideo);
    AssertSequence(new double[n], lowPassMuted.VideoLowPass);
    double phase = 0.0;
    double[] variedFm = new double[n];
    for (int i = 0; i < variedFm.Length; i++)
    {
        double instantaneous = 3.0 + (0.75 * Math.Sin(Math.Tau * i / variedFm.Length));
        phase += Math.Tau * instantaneous / sampleRate;
        variedFm[i] = Math.Cos(phase);
    }

    RfDemodulatedBlock noOffset = demodulator.Demodulate(variedFm, identity, identity, identity, videoLowPassOffset: 0);
    RfDemodulatedBlock shifted = demodulator.Demodulate(variedFm, identity, identity, identity, videoLowPassOffset: 5);
    AssertSequence(FrequencyDomainFilter.Roll(noOffset.VideoLowPass, -5), shifted.VideoLowPass);
    AssertThrows<ArgumentException>(() => demodulator.Demodulate(raw, identity, [Complex.One]));
    AssertThrows<ArgumentException>(() => demodulator.Demodulate(
        raw,
        identity,
        identity,
        Array.Empty<Complex>(),
        identity,
        identity,
        precomputedInputSpectrum: new Complex[n / 2]));

    const int ldN = 128;
    const double ldSampleRate = 8_000_000.0;
    const double lowCarrier = 1_000_000.0;
    double[] lowFm = Enumerable.Range(0, ldN)
        .Select(i => Math.Cos(Math.Tau * lowCarrier * i / ldSampleRate))
        .ToArray();
    Complex[] ldIdentity = RfDemodulator.IdentityFilter(ldN);
    var ldDemodulator = new RfDemodulator(ldSampleRate);
    RfDemodulatedBlock clipped = ldDemodulator.Demodulate(
        lowFm,
        ldIdentity,
        ldIdentity,
        ldIdentity,
        ldIdentity,
        ldIdentity,
        referenceFilters: new RfVideoReferenceFilterSet(null, 0, null, ClipDemodForVideo: true));
    for (int i = 4; i < clipped.DemodRaw.Length - 4; i++)
    {
        AssertClose(lowCarrier, clipped.DemodRaw[i], 1e-3);
        AssertClose(1_500_000.0, clipped.Video[i], 1e-3);
        AssertClose(1_500_000.0, clipped.VideoLowPass[i], 1e-3);
    }
}

[Fact(DisplayName = "RF demodulator applies RF high boost")]
public void RfDemodulatorAppliesRfHighBoost()
{
    const int n = 64;
    const double sampleRate = 64.0;
    const double carrier = 8.0;
    double[] raw = Enumerable.Range(0, n)
        .Select(i => Math.Cos(Math.Tau * carrier * i / sampleRate))
        .ToArray();

    var demodulator = new RfDemodulator(sampleRate);
    Complex[] identity = RfDemodulator.IdentityFilter(n);
    RfDemodulatedBlock plain = demodulator.Demodulate(raw, identity, identity, identity, identity, identity);
    RfDemodulatedBlock zeroBoost = demodulator.Demodulate(
        raw,
        identity,
        identity,
        identity,
        identity,
        identity,
        rfHighBoost: new RfHighBoostOptions(0.0, 6.0, 10.0));
    RfDemodulatedBlock boosted = demodulator.Demodulate(
        raw,
        identity,
        identity,
        identity,
        identity,
        identity,
        rfHighBoost: new RfHighBoostOptions(2.0, 6.0, 10.0));

    AssertComplexSequence(plain.Analytic, zeroBoost.Analytic, 1e-12);
    AssertTrue(MeanMagnitude(boosted.Analytic) > MeanMagnitude(plain.Analytic) * 1.1);
    AssertThrows<ArgumentOutOfRangeException>(() => demodulator.Demodulate(
        raw,
        identity,
        identity,
        identity,
        identity,
        identity,
        rfHighBoost: new RfHighBoostOptions(1.0, 10.0, 6.0)));

    double[] syntheticRaw = Enumerable.Range(0, n)
        .Select(i => 8.0 + (((i * 37) % 101) / 16.0))
        .ToArray();
    SosSection[] identitySos = [new SosSection(1.0, 0.0, 0.0, 1.0, 0.0, 0.0)];
    RfDemodulatedBlock vhsBoosted = demodulator.Demodulate(
        syntheticRaw,
        identity,
        identity,
        ReadOnlySpan<Complex>.Empty,
        identity,
        identity,
        rfHighBoost: new RfHighBoostOptions(1.25, 8.0, 24.0),
        fmDemodulatorMode: RfFmDemodulatorMode.VhsRustApproximation,
        vhsEnvelopeFilter: identitySos,
        vhsRfTopFilter: identitySos);
    WindowsFrozenBitOracle.Equal(
        "AB36B5F97FDEDD310957AD99B664A50A36CA6C602571B3C3FDE1FE719E3B1921",
        DoubleBitsSha256(vhsBoosted.Envelope));
    WindowsFrozenBitOracle.Equal(
        "717670CF99BE6928A0DF9CA1097A275AA4EEF584ED5F0E1E2F69AE943B32FEDF",
        ComplexBitsSha256(vhsBoosted.Analytic));

    Complex[] retainedAnalytic = vhsBoosted.Analytic.ToArray();
    RfDemodulatedBlock weakVhs = demodulator.Demodulate(
        new double[n],
        identity,
        identity,
        ReadOnlySpan<Complex>.Empty,
        identity,
        identity,
        rfHighBoost: new RfHighBoostOptions(1.25, 8.0, 24.0),
        fmDemodulatorMode: RfFmDemodulatorMode.VhsRustApproximation,
        vhsEnvelopeFilter: identitySos,
        vhsRfTopFilter: identitySos);
    AssertTrue(weakVhs.VhsWeakRfSignal);
    AssertComplexSequence(retainedAnalytic, vhsBoosted.Analytic, 0.0);
}

[Fact(DisplayName = "RF demodulator replaces diff demod spikes")]
public void RfDemodulatorReplacesDiffDemodSpikes()
{
    double[] demod = Enumerable.Repeat(10.0, 50).ToArray();
    double[] demodDiffed = Enumerable.Repeat(1.0, 50).ToArray();
    demod[20] = 100.0;
    RfDemodulator.ReplaceSpikes(demod, demodDiffed, maxValue: 50.0);

    for (int i = 12; i < 49; i++)
    {
        AssertClose(1.0, demod[i], 1e-12);
    }

    AssertClose(10.0, demod[11], 1e-12);
    AssertClose(10.0, demod[49], 1e-12);

    double[] notImproved = Enumerable.Repeat(10.0, 50).ToArray();
    double[] worseDiffed = Enumerable.Repeat(200.0, 50).ToArray();
    notImproved[20] = 100.0;
    RfDemodulator.ReplaceSpikes(notImproved, worseDiffed, maxValue: 50.0);
    AssertClose(100.0, notImproved[20], 1e-12);

    double[] overlapping = Enumerable.Repeat(10.0, 80).ToArray();
    double[] overlappingDiffed = Enumerable.Repeat(1.0, 80).ToArray();
    overlapping[20] = 100.0;
    overlapping[40] = 100.0;
    RfDemodulator.ReplaceSpikes(overlapping, overlappingDiffed, maxValue: 50.0);
    for (int i = 12; i < 70; i++)
    {
        AssertClose(1.0, overlapping[i], 1e-12);
    }

    AssertClose(10.0, overlapping[11], 1e-12);
    AssertClose(10.0, overlapping[70], 1e-12);
    AssertThrows<ArgumentException>(() => RfDemodulator.ReplaceSpikes([1.0], [1.0, 2.0], maxValue: 0.0));
}

[Fact(DisplayName = "RF demodulator applies chroma trap comb")]
public void RfDemodulatorAppliesChromaTrapComb()
{
    const int n = 64;
    const double sampleRate = 40.0;
    const double fsc = 5.0;
    double[] chroma = Enumerable.Range(0, n)
        .Select(i => Math.Sin(Math.Tau * fsc * i / sampleRate))
        .ToArray();
    double[] trapped = RfDemodulator.ApplyChromaTrap(chroma, sampleRate, fsc);
    AssertTrue(MaxAbs(trapped) < 1e-12);

    double[] dc = Enumerable.Repeat(123.0, n).ToArray();
    AssertSequence(dc, RfDemodulator.ApplyChromaTrap(dc, sampleRate, fsc));
    AssertThrows<ArgumentOutOfRangeException>(() => RfDemodulator.ApplyChromaTrap(dc, sampleRate, sampleRate / 2.0));

    (int ntscNumerator, int ntscDenominator) = SoxrQuickResampler.ApproximateRatio(28_636_363.0 / 40_000_000.0);
    AssertEqual(63, ntscNumerator);
    AssertEqual(88, ntscDenominator);
    (int palNumerator, int palDenominator) = SoxrQuickResampler.ApproximateRatio(35_468_950.0 / 40_000_000.0);
    AssertEqual(728, palNumerator);
    AssertEqual(821, palDenominator);

    double[] vhsInput = Enumerable.Range(0, 32 * 1024)
        .Select(i => 2_000_000.0 + (((i * 37.0) % 101.0) * 1_000.0))
        .ToArray();
    AssertEqual(
        "2B4E91B7B81337523BF5D3060A7E21A4B95195A56A2A593830A78A493B88268C",
        DoubleBitsSha256(RfDemodulator.ApplyChromaTrap(
            vhsInput,
            40_000_000.0,
            3.5795454545454546 * 1_000_000.0)));
    AssertEqual(
        "1A036B6D4B2E9224423A87DFFC47140454C7B10805E39AF5483438E9FAE8A609",
        DoubleBitsSha256(RfDemodulator.ApplyChromaTrap(
            vhsInput,
            40_000_000.0,
            4.43361875 * 1_000_000.0)));
}

[Fact(DisplayName = "VHS chroma decoder applies upstream output helpers")]
public void VhsChromaDecoderAppliesUpstreamOutputHelpers()
{
    ushort[] mapped = VhsChromaDecoder.ChromaToU16([
        -32768.0,
        -32767.0,
        -1.0,
        0.0,
        1.0,
        32768.0,
        double.NaN,
        double.PositiveInfinity,
        double.NegativeInfinity
    ]);
    AssertIntSequence(
        [0, 0, 32766, 32767, 32768, 65535, 0, 0, 0],
        mapped.Select(value => (int)value).ToArray());
    AssertIntSequence(
        [65535, 0, 32767, 32767, 47964, 47964],
        VhsChromaDecoder.ChromaToU16([80_733.0, -50_339.0, 0.0, 0.0, 80_733.0, -50_339.0])
            .Select(value => (int)value)
            .ToArray());

    AssertSequence([1.5, -1.5, -0.5, 0.5], VhsChromaDecoder.ShiftChromaAndRemoveDc([1.0, 2.0, 3.0, 4.0], move: 1));
    AssertSequence([-0.5, 0.5, 1.5, -1.5], VhsChromaDecoder.ShiftChromaAndRemoveDc([1.0, 2.0, 3.0, 4.0], move: -1));
    AssertSequence(
        [1.5, -1.5, -0.5, 0.5],
        VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32([1.0, 2.0, 3.0, 4.0], move: 5));
    AssertSequence(
        [-0.5, 0.5, 1.5, -1.5],
        VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32([1.0, 2.0, 3.0, 4.0], move: -1));
    var fastMeanProbe = new double[32];
    fastMeanProbe[0] = 1e20;
    fastMeanProbe[8] = 1.0;
    fastMeanProbe[16] = -1e20;
    fastMeanProbe[24] = 1.0;
    AssertSequence(
        fastMeanProbe.Select(value => (double)(float)value).ToArray(),
        VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32(fastMeanProbe, move: 0));

    double[] deemphasized = VhsChromaDecoder.ApplyBurstDeemphasis(
        Enumerable.Repeat(1.0, 16).ToArray(),
        lineOffset: 1,
        linesOut: 2,
        lineLength: 8,
        burstStart: 1,
        burstEnd: 2);
    AssertSequence([1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 2.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 2.0], deemphasized);

    double[] combInput = new double[20 * 2];
    for (int line = 0; line < 20; line++)
    {
        combInput[line * 2] = line * line;
        combInput[(line * 2) + 1] = (line * line) + 1;
    }

    double[] ntsc = VhsChromaDecoder.ApplyNtscComb(combInput, lineLength: 2);
    double[] pal = VhsChromaDecoder.ApplyPalComb(combInput, lineLength: 2);
    AssertClose(-0.5, ntsc[16 * 2], 1e-12);
    AssertClose(-0.5, ntsc[(16 * 2) + 1], 1e-12);
    AssertClose(-2.0, pal[16 * 2], 1e-12);
    AssertClose(-2.0, pal[(16 * 2) + 1], 1e-12);
    AssertClose(combInput[15 * 2], ntsc[15 * 2], 1e-12);
    AssertClose(combInput[18 * 2], ntsc[18 * 2], 1e-12);

    var preciseCombInput = new double[20];
    preciseCombInput[15] = -0.234567890123;
    preciseCombInput[16] = 1.000000000123;
    preciseCombInput[17] = 0.345678901234;
    double preciseCombined =
        ((preciseCombInput[16] * 2.0) - preciseCombInput[17] - preciseCombInput[15]) / 4.0;
    double[] float32Comb = VhsChromaDecoder.ApplyNtscComb(preciseCombInput, lineLength: 1);
    double[] float64Comb = VhsChromaDecoder.ApplyNtscComb(
        preciseCombInput,
        lineLength: 1,
        retainFloat32: false);
    AssertEqual((double)(float)preciseCombined, float32Comb[16]);
    AssertEqual(preciseCombined, float64Comb[16]);
    AssertFalse(float32Comb[16] == float64Comb[16]);

    double[] accInput = new double[18 * 4];
    new double[] { 100.0, 102.0, 98.0, 100.0 }.CopyTo(accInput, 16 * 4);
    new double[] { 200.0, 204.0, 196.0, 200.0 }.CopyTo(accInput, 17 * 4);
    AutomaticChromaGainResult acc = VhsChromaDecoder.ApplyAutomaticChromaGain(
        accInput,
        burstAbsRef: 10.0,
        burstStart: 1,
        burstEnd: 3,
        lineLength: 4,
        lines: 18,
        burstDetectedLine: 0);
    AssertClose(3.0, acc.MeanBurstRms, 1e-12);
    AssertSequence([500.0, 510.0, 490.0, 500.0], acc.Samples.Skip(16 * 4).Take(4).ToArray());
    AssertSequence([500.0, 510.0, 490.0, 500.0], acc.Samples.Skip(17 * 4).Take(4).ToArray());

    const int accProbeLineLength = 60;
    var accProbe = new double[18 * accProbeLineLength];
    for (int line = 16; line < 18; line++)
    {
        for (int i = 0; i < accProbeLineLength; i++)
        {
            accProbe[(line * accProbeLineLength) + i] = (float)(
                ((((i * 37) + (line * 11)) % 101) - 50) / 10.0f
                + (((i % 3) - 1) * 1000.0f));
        }
    }

    AutomaticChromaGainResult accFloat32 = VhsChromaDecoder.ApplyAutomaticChromaGain(
        accProbe,
        burstAbsRef: 4416.0,
        burstStart: 4,
        burstEnd: 56,
        lineLength: accProbeLineLength,
        lines: 18,
        burstDetectedLine: 0);
    AssertEqual(13886080547120341843UL, BitConverter.DoubleToUInt64Bits(accFloat32.Samples[960]));
    AssertEqual(13850057151597280334UL, BitConverter.DoubleToUInt64Bits(accFloat32.Samples[961]));
    AssertEqual(4662752321137288657UL, BitConverter.DoubleToUInt64Bits(accFloat32.Samples[977]));

    const int doubleAccLineLength = 52;
    var doubleAccProbe = new double[17 * doubleAccLineLength];
    for (int i = 0; i < doubleAccLineLength; i++)
    {
        doubleAccProbe[(16 * doubleAccLineLength) + i] =
            ((((i * 37) + 11) % 101) - 50) / 10.0
            + (((i % 3) - 1) * 1000.0)
            + ((i % 7) * 1e-9);
    }

    AutomaticChromaGainResult accFloat64 = VhsChromaDecoder.ApplyAutomaticChromaGain(
        doubleAccProbe,
        burstAbsRef: 4416.0,
        burstStart: 0,
        burstEnd: doubleAccLineLength,
        lineLength: doubleAccLineLength,
        lines: 17,
        burstDetectedLine: 0,
        useFloat32Rms: false);
    AssertEqual(4650426021891215527UL, BitConverter.DoubleToUInt64Bits(accFloat64.MeanBurstRms));

    AutomaticChromaGainResult killed = VhsChromaDecoder.ApplyAutomaticChromaGain(
        accInput,
        burstAbsRef: 10.0,
        burstStart: 1,
        burstEnd: 3,
        lineLength: 4,
        lines: 18,
        burstDetectedLine: 17);
    AssertClose(2.0, killed.MeanBurstRms, 1e-12);
    AssertSequence([0.0, 0.0, 0.0, 0.0], killed.Samples.Skip(16 * 4).Take(4).ToArray());
    AssertSequence([500.0, 510.0, 490.0, 500.0], killed.Samples.Skip(17 * 4).Take(4).ToArray());
}

[Fact(DisplayName = "VHS chroma decoder upconverts line phases")]
public void VhsChromaDecoderUpconvertsLinePhases()
{
    double[][] heterodyne = VhsChromaDecoder.BuildHeterodyneTable(
        sampleCount: 4,
        fscMHz: 3.0,
        colorUnderCarrierMHz: 1.0,
        outputSampleRateMHz: 16.0);
    AssertEqual(
        (double)(float)-Math.Cos(Math.Tau * (4.0 / 16.0) * 1.0),
        heterodyne[0][1]);
    AssertSequence([-1.0, 0.0, 1.0, 0.0], heterodyne[0]);
    AssertSequence([0.0, 1.0, 0.0, -1.0], heterodyne[1]);

    double[] chroma = [10.0, 20.0, 30.0, 40.0, 50.0, 60.0];
    double[] phase0 = Enumerable.Repeat(2.0, chroma.Length).ToArray();
    double[] phase1 = Enumerable.Repeat(-1.0, chroma.Length).ToArray();
    double[] upconverted = VhsChromaDecoder.UpconvertChroma(
        chroma,
        lineOffset: 1,
        lineLength: 3,
        [
            new ChromaPhaseLine(LineNumber: 1, PhaseRotation: 0),
            new ChromaPhaseLine(LineNumber: 2, PhaseRotation: 1)
        ],
        [phase0, phase1]);
    AssertSequence([20.0, 40.0, 60.0, -40.0, -50.0, -60.0], upconverted);

    double[] compensated = VhsChromaDecoder.UpconvertChromaPhaseCompensated(
        [1.0, 1.0, 1.0, 1.0],
        lineOffset: 0,
        lineLength: 2,
        [
            new ChromaPhaseLine(LineNumber: 0, PhaseRotation: 0, BurstPhaseDegrees: 0.0),
            new ChromaPhaseLine(LineNumber: 1, PhaseRotation: 1, BurstPhaseDegrees: 90.0)
        ],
        colorUnderCarrierHz: 0.0,
        fscMHz: 1.0,
        targetPhaseEvenDegrees: 0.0,
        targetPhaseOddDegrees: 0.0);
    AssertSequence([-1.0, 0.0, -1.0, 0.0], compensated);

    double[] numbaFastMathCompensated = VhsChromaDecoder.UpconvertChromaPhaseCompensated(
        [0.5, -1.25, 2.0, -3.5, 4.25, -5.0, 6.5, -7.75, 8.0, -9.5],
        lineOffset: 1,
        lineLength: 10,
        [new ChromaPhaseLine(LineNumber: 1, PhaseRotation: 3, BurstPhaseDegrees: 55.0)],
        colorUnderCarrierHz: 629_370.0,
        fscMHz: 315.0 / 88.0,
        targetPhaseEvenDegrees: -33.0,
        targetPhaseOddDegrees: -33.0);
    uint[] expectedNumbaBits =
    [
        3191852143, 1065141330, 1070476877, 3214743597, 3230108355,
        3212239443, 1085893508, 1084778306, 3229968243, 3239209412
    ];
    for (int i = 0; i < expectedNumbaBits.Length; i++)
    {
        AssertEqual(
            expectedNumbaBits[i],
            unchecked((uint)BitConverter.SingleToInt32Bits((float)numbaFastMathCompensated[i])));
    }

    double[] slicedChroma = [10.0, 20.0, 30.0, 40.0, 50.0, 60.0, 70.0, 80.0, 90.0];
    double[] slicedPhase0 = Enumerable.Repeat(2.0, slicedChroma.Length).ToArray();
    double[] slicedPhase1 = Enumerable.Repeat(-1.0, slicedChroma.Length).ToArray();
    double[] numpySliced = VhsChromaDecoder.UpconvertChroma(
        slicedChroma,
        lineOffset: 3,
        lineLength: 3,
        [
            new ChromaPhaseLine(LineNumber: 1, PhaseRotation: 0),
            new ChromaPhaseLine(LineNumber: 2, PhaseRotation: 1),
            new ChromaPhaseLine(LineNumber: 3, PhaseRotation: 1)
        ],
        [slicedPhase0, slicedPhase1]);
    AssertSequence([-10.0, -20.0, -30.0, 80.0, 100.0, 120.0, 0.0, 0.0, 0.0], numpySliced);

    double[] negativeIndexed = VhsChromaDecoder.UpconvertChromaPhaseCompensated(
        [1.0, 2.0, 3.0, 4.0],
        lineOffset: 1,
        lineLength: 2,
        [new ChromaPhaseLine(LineNumber: 0, PhaseRotation: 0, BurstPhaseDegrees: 0.0)],
        colorUnderCarrierHz: 0.0,
        fscMHz: 1.0,
        targetPhaseEvenDegrees: 0.0,
        targetPhaseOddDegrees: 0.0);
    AssertClose(0.0, negativeIndexed[0], 1e-12);
    AssertClose(0.0, negativeIndexed[1], 1e-12);
    AssertClose(3.0, negativeIndexed[2], 1e-12);
    AssertClose(0.0, negativeIndexed[3], 1e-12);
}
}
