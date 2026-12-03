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
[Fact(DisplayName = "TBC line resampler extracts fixed-width lines")]
public void TbcLineResamplerExtractsFixedWidthLines()
{
    double[] source = Enumerable.Range(0, 64).Select(value => (double)value).ToArray();
    double[] lineLocations = [10.0, 30.0, 50.0];
    var resampler = new TbcLineResampler(outputLineLength: 4);

    AssertSequence([10.0, 15.0, 20.0, 25.0], resampler.ResampleLine(source, lineLocations, line: 0));
    AssertSequence(
        [10.0, 15.0, 20.0, 25.0, 30.0, 35.0, 40.0, 45.0],
        resampler.ResampleLines(source, lineLocations, firstLine: 0, lineCount: 2));

    double[] halfSampleRamp = resampler.ResampleLine(source, [20.5, 24.5], line: 0);
    AssertClose(20.5, halfSampleRamp[0], 1e-7);
    double[] halfSampleImpulse = new double[64];
    halfSampleImpulse[20] = 1.0;
    float halfSample = (float)resampler.ResampleLine(halfSampleImpulse, [20.5, 36.5], line: 0)[0];
    AssertEqual(unchecked((int)0x3f21c07b), BitConverter.SingleToInt32Bits(halfSample));

    double[] constantEdgeSource = Enumerable.Repeat(7.0, 64).ToArray();
    AssertSequence(
        [(float)7.0, (float)7.0, (float)7.0, (float)7.0],
        resampler.ResampleLine(constantEdgeSource, [-10.0, 10.0], line: 0));
    AssertSequence(
        [(float)7.0, (float)7.0, (float)7.0, (float)7.0],
        resampler.ResampleLine(constantEdgeSource, [60.0, 80.0], line: 0));

    double[] identitySource = Enumerable.Range(0, 80).Select(value => (double)value).ToArray();
    double[] curvedLocations = [20.0, 24.0, 30.0, 38.0];
    var quadratic = new TbcLineResampler(2, TbcLineInterpolationMethod.Quadratic);
    var cubic = new TbcLineResampler(2, TbcLineInterpolationMethod.Cubic);
    double[] quadraticLine = quadratic.ResampleLine(identitySource, curvedLocations, line: 1);
    AssertClose((float)20.0, quadraticLine[0], 1e-7);
    AssertClose((float)26.74681398808025, quadraticLine[1], 1e-7);
    double[] cubicLine = cubic.ResampleLine(identitySource, curvedLocations, line: 1);
    AssertClose((float)19.2, cubicLine[0], 1e-7);
    AssertClose((float)26.697085807449184, cubicLine[1], 1e-7);

    double[] scipyQuadraticLocations = [10.0, 20.0, 35.0, 50.0, 80.0];
    var scipyQuadratic = new TbcLineResampler(
        outputLineLength: 4,
        TbcLineInterpolationMethod.Quadratic,
        nominalInputLineLength: 10.0);
    double[] quadraticWow = scipyQuadratic.ResampleLines(
        Enumerable.Repeat(1.0, 128).ToArray(),
        scipyQuadraticLocations,
        firstLine: 1,
        lineCount: 1);
    AssertClose(13.142857142857142 / 10.0, quadraticWow[0], 2e-7);
    AssertClose(14.714285714285714 / 10.0, quadraticWow[1], 2e-7);
    AssertClose(16.285714285714285 / 10.0, quadraticWow[2], 2e-7);
    AssertClose(15.285714285714286 / 10.0, quadraticWow[3], 2e-7);
    AssertIntSequence(
        [0x3fa83a84, 0x3fbc57c5, 0x3fd07508, 0x3fc3a83b],
        quadraticWow.Select(value => BitConverter.SingleToInt32Bits((float)value)).ToArray());
    var scipyCubic = new TbcLineResampler(
        outputLineLength: 4,
        TbcLineInterpolationMethod.Cubic,
        nominalInputLineLength: 10.0);
    double[] cubicWow = scipyCubic.ResampleLines(
        Enumerable.Repeat(1.0, 128).ToArray(),
        scipyQuadraticLocations,
        firstLine: 1,
        lineCount: 1);
    AssertIntSequence(
        [0x3fa92492, 0x3fc0b6db, 0x3fc9b6db, 0x3fc42493],
        cubicWow.Select(value => BitConverter.SingleToInt32Bits((float)value)).ToArray());
    double[] quadraticRamp = scipyQuadratic.ResampleLines(
        Enumerable.Range(0, 128).Select(value => (double)value).ToArray(),
        scipyQuadraticLocations,
        firstLine: 1,
        lineCount: 1);
    AssertClose(26.285715, quadraticRamp[0], 1e-5);
    AssertClose(34.55276, quadraticRamp[1], 1e-5);
    AssertClose(44.556835, quadraticRamp[2], 1e-5);
    AssertClose(47.85416, quadraticRamp[3], 1e-5);

    var negativeWowQuadratic = new TbcLineResampler(
        outputLineLength: 8,
        TbcLineInterpolationMethod.Quadratic,
        nominalInputLineLength: 1.0);
    double[] negativeWow = negativeWowQuadratic.ResampleLines(
        Enumerable.Repeat(1.0, 256).ToArray(),
        [20.0, 120.0, 121.0, 122.0],
        firstLine: 1,
        lineCount: 1);
    AssertClose(42.25, negativeWow[0], 1e-5);
    AssertClose(13.375, negativeWow[2], 1e-5);
    AssertClose(-1.0625, negativeWow[3], 1e-5);
    AssertClose(-15.5, negativeWow[4], 1e-5);
    AssertClose(-9.3125, negativeWow[7], 1e-5);

    double[] constantSource = Enumerable.Repeat(1.0, 80).ToArray();
    var smoothed = new TbcLineResampler(2, TbcLineInterpolationMethod.Linear, wowLevelAdjustSmoothing: 1.0);
    AssertSequence([(float)(2.0 / 3.0), (float)(2.0 / 3.0), (float)(5.0 / 6.0), (float)(11.0 / 12.0)], smoothed.ResampleLines(
        constantSource,
        curvedLocations,
        firstLine: 0,
        lineCount: 2));

    var upstreamPrefixSmoothing = new TbcLineResampler(
        outputLineLength: 4,
        TbcLineInterpolationMethod.Linear,
        wowLevelAdjustSmoothing: 1.0,
        nominalInputLineLength: 10.0);
    AssertSequence(
        [(float)1.125, (float)1.21875, (float)1.2890625, (float)1.341796875],
        upstreamPrefixSmoothing.ResampleLines(
            constantSource,
            [10.0, 20.0, 35.0],
            firstLine: 1,
            lineCount: 1));

    double[] fastMathLevels = TbcLineResamplingPlanner.BuildLevelAdjusts(
        [0.99995, 0.999987], outputLineLength: 910, smoothing: 262.5);
    AssertEqual(0x3FEFFF9724899D5DUL, BitConverter.DoubleToUInt64Bits(fastMathLevels[1]));

    Range secondLine = TbcLineResampler.GetOutputLineRange(oneBasedLine: 2, outputLineLength: 4);
    AssertEqual(4, secondLine.Start.Value);
    AssertEqual(8, secondLine.End.Value);

    using DecodeSession splineSession = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--wow_interpolation_method",
        "quadratic",
        "input.s16",
        "output"
    ]));
    double[] lookaheadLocations = Enumerable.Range(0, 273).Select(value => value * 1138.0).ToArray();
    var lookaheadResult = new LineLocationResult(lookaheadLocations, new bool[lookaheadLocations.Length]);
    double[] retainedLookahead = splineSession.TbcFieldDecoder.RenderLineLocations(lookaheadResult, 1);
    AssertEqual(273, retainedLookahead.Length);
    AssertEqual(lookaheadLocations[^1], retainedLookahead[^1]);

    AssertThrows<ArgumentOutOfRangeException>(() => resampler.ResampleLine(source, lineLocations, line: 2));
    AssertThrows<ArgumentException>(() => resampler.ResampleLine(source, [10.0, double.NaN], line: 0));
    AssertThrows<ArgumentException>(() => resampler.ResampleLine(source, [10.0, double.PositiveInfinity], line: 0));
}

[Fact(DisplayName = "video output converter maps Hz to TBC samples")]
public void VideoOutputConverterMapsHzToTbcSamples()
{
    var converter = new VideoOutputConverter(
        ire0: 1000.0,
        hzIre: 10.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);

    AssertEqual((ushort)256, converter.ConvertHz(converter.IreToHz(-40.0)));
    AssertEqual((ushort)656, converter.ConvertHz(converter.IreToHz(0.0)));
    AssertEqual((ushort)1656, converter.ConvertHz(converter.IreToHz(100.0)));
    AssertClose(0.0, converter.HzToIre(converter.IreToHz(0.0)), 1e-12);
    AssertClose(0.0, converter.OutputToIre(656), 1e-12);
    AssertEqual(ushort.MaxValue, converter.ConvertHz(1_000_000_000.0));
    AssertEqual((ushort)0, converter.ConvertHz(-1_000_000_000.0));

    ushort[] converted = converter.ConvertHz([converter.IreToHz(-40.0), converter.IreToHz(0.0)]);
    AssertEqual((ushort)256, converted[0]);
    AssertEqual((ushort)656, converted[1]);

    FormatParameterSet palVhs = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    VideoOutputConverter palConverter = VideoOutputConverter.FromParameters(palVhs);
    double vsyncIre = JsonDouble(palVhs.SysParams, "vsync_ire");
    AssertClose(VideoOutputConverter.ComputeOutputScale(isPal: true, vsyncIre), palConverter.OutputScale, 1e-12);
    ushort expectedBlank = (ushort)(JsonInt(palVhs.SysParams, "outputZero") - (vsyncIre * palConverter.OutputScale) + 0.5);
    AssertEqual(expectedBlank, palConverter.ConvertHz(palConverter.IreToHz(0.0)));
}

[Fact(DisplayName = "video output array conversion matches Numba fastmath boundaries")]
public void VideoOutputArrayConversionMatchesNumbaFastMathBoundaries()
{
    var converter = new VideoOutputConverter(
        ire0: 7_100_000.0,
        hzIre: 8_000.0,
        outputZero: 256,
        vsyncIre: -42.857142857142854,
        outputScale: 376.32);

    ushort[] converted = converter.ConvertHz(
        [6_760_937.5, 6_789_062.5, 6_754_687.5, 6_767_187.5]);
    AssertEqual((ushort)434, converted[0]);
    AssertEqual((ushort)1_757, converted[1]);
    AssertEqual((ushort)140, converted[2]);
    AssertEqual((ushort)728, converted[3]);
}

[Fact(DisplayName = "LD sync pulse search uses the upstream minus 20 IRE threshold")]
public void LaserDiscSyncPulseSearchUsesMinusTwentyIreThreshold()
{
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 40_000_000.0,
        linePeriodUs: 64.0,
        hsyncPulseUs: 4.7,
        equalizingPulseUs: 2.35,
        vsyncPulseUs: 27.3);
    var frameSpec = new TbcFrameSpec(
        "PAL",
        OutputLineLength: 4,
        OutputLineCount: 2,
        OutputSampleRateHz: 17_734_475.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 7_100_000.0,
        hzIre: 8_000.0,
        outputZero: 256,
        vsyncIre: -42.857142857142854,
        outputScale: 376.32);
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(frameSpec, converter),
        converter,
        "PAL",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: SyncDetectionOptions.Disabled,
        decodeType: "ld");
    double[] samples = [7_100_000.0];
    SyncPreparedSpan prepared = pipeline.PrepareSyncSpan(
        new RfDecodedSpan(0, samples, samples, samples, VideoLowPass: samples), explicitThreshold: null);

    AssertClose(6_940_000.0, prepared.Threshold, 0.0);
}

[Fact(DisplayName = "TBC field renderer emits upstream-shaped little-endian fields")]
public void TbcFieldRendererEmitsUpstreamShapedFields()
{
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 4,
        OutputLineCount: 2,
        OutputSampleRateHz: 14_318_180.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var renderer = new TbcFieldRenderer(spec, converter);

    double[] videoHz = Enumerable.Range(0, 64).Select(value => (double)value).ToArray();
    double[] lineLocations = [0.0, 20.0, 40.0];
    double[] rawField = renderer.ResampleField(videoHz, lineLocations);
    ushort[] field = renderer.RenderField(videoHz, lineLocations);

    AssertSequence([0.0, 5.0, 10.0, 15.0, 20.0, 25.0, 30.0, 35.0], rawField);
    AssertEqual(8, field.Length);
    AssertEqual((ushort)656, field[0]);
    AssertEqual((ushort)706, field[1]);
    AssertEqual((ushort)856, field[4]);
    AssertEqual((ushort)1006, field[7]);

    byte[] bytes = TbcOutputWriter.ToLittleEndianBytes(field);
    AssertEqual(16, bytes.Length);
    AssertEqual((byte)0x90, bytes[0]);
    AssertEqual((byte)0x02, bytes[1]);

    using var output = new MemoryStream();
    TbcOutputWriter.WriteFrame(output, field, spec);
    AssertEqual(16L, output.Length);
    AssertThrows<ArgumentException>(() => TbcOutputWriter.WriteFrame(Stream.Null, [1, 2, 3], spec));
    AssertThrows<ArgumentException>(() => renderer.ResampleField(videoHz, lineLocations, lineCount: 1));
    AssertThrows<ArgumentException>(() => renderer.RenderField(videoHz, lineLocations, lineCount: 1));
}

[Fact(DisplayName = "TBC field renderer emits raw float payloads")]
public void TbcFieldRendererEmitsRawFloatPayloads()
{
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 3,
        OutputLineCount: 2,
        OutputSampleRateHz: 14_318_180.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var renderer = new TbcFieldRenderer(spec, converter, exportRawTbc: true);

    TbcRenderedField rendered = renderer.RenderFieldPayload([1.0, 2.0, 3.0, 4.0, 5.0, 6.0], [0.0, 3.0, 6.0]);

    AssertTrue(rendered.OutputPayload is not null);
    AssertEqual(TbcOutputSampleFormat.Float32, rendered.OutputPayload!.SampleFormat);
    AssertEqual(24, rendered.OutputPayload.Bytes.Length);
    AssertSequence([1.0, 2.0, 3.0, 4.0, 5.0, 6.0], ReadFloat32Samples(rendered.OutputPayload.Bytes));
    AssertSequence(ReadFloat32Samples(rendered.OutputPayload.Bytes), ReadFloat32Samples(renderer.RenderFieldBytes(
        [1.0, 2.0, 3.0, 4.0, 5.0, 6.0],
        [0.0, 3.0, 6.0])));
    AssertEqual((ushort)666, rendered.Samples[0]);
}

[Fact(DisplayName = "TBC field renderer snapshots a dynamic converter after resampling")]
public void TbcFieldRendererSnapshotsDynamicConverterAfterResampling()
{
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 3,
        OutputLineCount: 2,
        OutputSampleRateHz: 14_318_180.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var fallback = new VideoOutputConverter(0.0, 1.0, 256, -40.0, 10.0);
    var selected = new VideoOutputConverter(5.0, 2.0, 256, -40.0, 10.0);
    var renderer = new TbcFieldRenderer(spec, fallback);
    double[] videoHz = [10.0, 20.0, 30.0, 40.0, 50.0, 60.0];
    int providerCalls = 0;

    TbcRenderedField rendered = renderer.RenderFieldPayloadWithConverterProvider(
        videoHz,
        [0.0, 3.0, 6.0],
        firstLine: 0,
        lineCount: null,
        fieldNumber: 0,
        converterFallback: fallback,
        converterProvider: () =>
        {
            providerCalls++;
            Array.Fill(videoHz, 1_000.0);
            return selected;
        });

    AssertEqual(1, providerCalls);
    AssertEqual(selected.ConvertHz(10.0), rendered.Samples[0]);
    AssertTrue(rendered.Samples[0] != selected.ConvertHz(1_000.0));
    AssertTrue(ReferenceEquals(selected, rendered.OutputConverter));
}

[Fact(DisplayName = "TBC field renderer applies y-comb")]
public void TbcFieldRendererAppliesYComb()
{
    double[] data = [0.0, 0.0, 10.0, 10.0, 0.0, 0.0];
    TbcFieldRenderer.ApplyYCombInPlace(data, lineLength: 2, limit: 4.0);
    AssertSequence([2.0, 2.0, 8.0, 8.0, 2.0, 2.0], data);

    double[] float32Data = [1_000_000.1, -2.3, 1_000_000.7, -2.8, 999_999.2, -1.1];
    TbcFieldRenderer.ApplyYCombInPlace(float32Data, lineLength: 2, limit: 0.37);
    AssertIntSequence(
        [
            0x497423ff,
            unchecked((int)0xc0075c29),
            0x49742408,
            unchecked((int)0xc0275c29),
            0x497423f6,
            unchecked((int)0xbfa47ae2)
        ],
        float32Data.Select(value => BitConverter.SingleToInt32Bits((float)value)).ToArray());

    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 2,
        OutputLineCount: 3,
        OutputSampleRateHz: 14_318_180.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 0,
        vsyncIre: 0.0,
        outputScale: 1.0);
    var renderer = new TbcFieldRenderer(spec, converter, yCombLimitHz: 4.0);
    ushort[] samples = renderer.RenderField([0.0, 0.0, 10.0, 10.0, 0.0, 0.0], [0.0, 2.0, 4.0, 6.0]);
    AssertIntSequence([2, 2, 8, 8, 2, 2], samples.Select(value => (int)value).ToArray());

    AssertThrows<ArgumentException>(() => TbcFieldRenderer.ApplyYCombInPlace([1.0, 2.0, 3.0], lineLength: 2, limit: 1.0));
    AssertThrows<ArgumentOutOfRangeException>(() => TbcFieldRenderer.ApplyYCombInPlace([1.0, 2.0], lineLength: 2, limit: -1.0));
}

[Fact(DisplayName = "TBC field renderer applies ire0 adjust")]
public void TbcFieldRendererAppliesIre0Adjust()
{
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 200,
        OutputLineCount: 3,
        OutputSampleRateHz: 14_318_180.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 100.0,
        hzIre: 10.0,
        outputZero: 0,
        vsyncIre: -40.0,
        outputScale: 1.0);

    double[] video = Enumerable.Repeat(230.0, 600).ToArray();
    for (int line = 0; line < 3; line++)
    {
        int lineBase = line * 200;
        for (int i = lineBase + 4; i < lineBase + 70; i++)
        {
            video[i] = 90.0;
        }

        for (int i = lineBase + 78; i < lineBase + 120; i++)
        {
            video[i] = 130.0;
        }
    }

    double[] lineLocations = [0.0, 200.0, 400.0, 600.0];
    var adjustedRenderer = new TbcFieldRenderer(
        spec,
        converter,
        ire0Adjust: new Ire0AdjustOptions(BackPorch: true, HSync: true, BackPorchStart: 74, BackPorchEnd: 124));
    var plainRenderer = new TbcFieldRenderer(spec, converter);

    ushort[] adjusted = adjustedRenderer.RenderField(video, lineLocations);
    ushort[] plain = plainRenderer.RenderField(video, lineLocations);

    AssertEqual((ushort)0, adjusted[10]);
    AssertEqual((ushort)40, adjusted[90]);
    AssertEqual((ushort)140, adjusted[150]);
    AssertTrue(adjusted[150] > plain[150] * 2);

    var backPorchOnly = new TbcFieldRenderer(
        spec,
        converter,
        ire0Adjust: new Ire0AdjustOptions(BackPorch: true, HSync: false, BackPorchStart: 74, BackPorchEnd: 124));
    ushort[] backPorchAdjusted = backPorchOnly.RenderField(video, lineLocations);
    AssertEqual((ushort)40, backPorchAdjusted[90]);
    AssertTrue(backPorchAdjusted[150] < adjusted[150]);

    var precisionSpec = spec with { OutputLineCount = 263 };
    var precisionRenderer = new TbcFieldRenderer(
        precisionSpec,
        converter,
        ire0Adjust: new Ire0AdjustOptions(BackPorch: true, HSync: false, BackPorchStart: 74, BackPorchEnd: 124));
    var precisionField = new double[precisionSpec.FieldSampleCount];
    for (int line = 0; line < precisionSpec.OutputLineCount; line++)
    {
        float level = BitConverter.Int32BitsToSingle(unchecked((int)(0x49700000u + (uint)line)));
        Array.Fill(precisionField, (double)level, (line * precisionSpec.OutputLineLength) + 78, 42);
    }

    var measuredConverter = (VideoOutputConverter)InvokePrivateMethod(
        precisionRenderer,
        "BuildFieldConverter",
        precisionField,
        0,
        null,
        null)!;
    AssertEqual(0x49700083, BitConverter.SingleToInt32Bits((float)measuredConverter.Ire0));

    var hsyncPrecisionConverter = new VideoOutputConverter(
        ire0: 100.1,
        hzIre: 10.0,
        outputZero: 0,
        vsyncIre: -40.0,
        outputScale: 1.0);
    var hsyncPrecisionRenderer = new TbcFieldRenderer(
        precisionSpec,
        hsyncPrecisionConverter,
        ire0Adjust: new Ire0AdjustOptions(BackPorch: false, HSync: true, BackPorchStart: 74, BackPorchEnd: 124));
    var hsyncPrecisionField = new double[precisionSpec.FieldSampleCount];
    for (int line = 0; line < precisionSpec.OutputLineCount; line++)
    {
        Array.Fill(
            hsyncPrecisionField,
            (double)(float)13.37,
            (line * precisionSpec.OutputLineLength) + 4,
            66);
    }

    var hsyncMeasuredConverter = (VideoOutputConverter)InvokePrivateMethod(
        hsyncPrecisionRenderer,
        "BuildFieldConverter",
        hsyncPrecisionField,
        0,
        null,
        null)!;
    AssertEqual(
        (double)(float)(((float)hsyncPrecisionConverter.Ire0 - (float)13.37) / 40.0f),
        hsyncMeasuredConverter.HzIre);
}

[Fact(DisplayName = "TBC field renderer applies track phase offsets")]
public void TbcFieldRendererAppliesTrackPhaseOffsets()
{
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 2,
        OutputLineCount: 2,
        OutputSampleRateHz: 14_318_180.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 100.0,
        hzIre: 10.0,
        outputZero: 0,
        vsyncIre: -40.0,
        outputScale: 1.0);
    double[] video = [200.0, 200.0, 200.0, 200.0];
    double[] lineLocations = [0.0, 2.0, 4.0];

    var phase0 = new TbcFieldRenderer(
        spec,
        converter,
        trackPhaseIre0Offset: new TrackPhaseIre0OffsetOptions(TrackPhase: 0, Offset0Hz: 20.0, Offset1Hz: 0.0));
    var phase1 = new TbcFieldRenderer(
        spec,
        converter,
        trackPhaseIre0Offset: new TrackPhaseIre0OffsetOptions(TrackPhase: 1, Offset0Hz: 20.0, Offset1Hz: 0.0));

    AssertEqual((ushort)48, phase0.RenderField(video, lineLocations, fieldNumber: 0)[0]);
    AssertEqual((ushort)50, phase0.RenderField(video, lineLocations, fieldNumber: 1)[0]);
    AssertEqual((ushort)50, phase1.RenderField(video, lineLocations, fieldNumber: 0)[0]);
    AssertEqual((ushort)48, phase1.RenderField(video, lineLocations, fieldNumber: 1)[0]);
    AssertEqual((ushort)50, phase0.RenderField(video, lineLocations, fieldNumber: 0, trackPhaseOverride: 1)[0]);
    AssertEqual((ushort)48, phase1.RenderField(video, lineLocations, fieldNumber: 0, trackPhaseOverride: 0)[0]);
}

[Fact(DisplayName = "TBC field renderer applies CVBS clamp AGC")]
public void TbcFieldRendererAppliesCvbsClampAgc()
{
    const int lineLength = 200;
    const int lineCount = 20;
    var spec = new TbcFrameSpec(
        "NTSC",
        lineLength,
        lineCount,
        OutputSampleRateHz: 14_318_180.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 100.0,
        hzIre: 1.0,
        outputZero: 0,
        vsyncIre: -40.0,
        outputScale: 1.0);
    double[] video = Enumerable.Repeat(200.0, lineLength * lineCount).ToArray();
    for (int line = 0; line < lineCount; line++)
    {
        int lineBase = line * lineLength;
        for (int i = lineBase + 12; i < lineBase + 72; i++)
        {
            video[i] = 60.0;
        }

        for (int i = lineBase + 96; i < lineBase + 164; i++)
        {
            video[i] = 100.0;
        }
    }

    double[] lineLocations = Enumerable.Range(0, lineCount + 1).Select(line => line * (double)lineLength).ToArray();
    var renderer = new TbcFieldRenderer(
        spec,
        converter,
        cvbsClampAgc: new CvbsClampAgcOptions(Speed: 1.0, GainFactor: 1.0, SetGain: 0.0));
    ushort[] samples = renderer.RenderField(video, lineLocations);

    AssertEqual((ushort)0, samples[20]);
    AssertEqual((ushort)40, samples[120]);
    AssertEqual((ushort)140, samples[180]);
    AssertTrue(renderer.CvbsAgcStatistics is not null);
    AssertClose(1.0, renderer.CvbsAgcStatistics!.LowestDetectedGain, 1e-12);
    double[] higherGainVideo = video.ToArray();
    for (int line = 0; line < lineCount; line++)
    {
        int lineBase = line * lineLength;
        Array.Fill(higherGainVideo, 20.0, lineBase + 12, 60);
    }

    renderer.RenderField(higherGainVideo, lineLocations);
    AssertClose(1.0, renderer.CvbsAgcStatistics.LowestDetectedGain, 1e-12);
    AssertClose(2.0, renderer.CvbsAgcStatistics.HighestDetectedGain, 1e-12);
    AssertClose(1.0, renderer.CvbsAgcStatistics.LowestUsedGain, 1e-12);
    AssertClose(2.0, renderer.CvbsAgcStatistics.HighestUsedGain, 1e-12);

    var setGainRenderer = new TbcFieldRenderer(
        spec,
        converter,
        cvbsClampAgc: new CvbsClampAgcOptions(Speed: 1.0, GainFactor: 1.0, SetGain: 2.0));
    ushort[] setGainSamples = setGainRenderer.RenderField(video, lineLocations);
    AssertEqual((ushort)20, setGainSamples[20]);
    AssertEqual((ushort)40, setGainSamples[120]);
    AssertEqual((ushort)90, setGainSamples[180]);
    AssertEqual<CvbsAgcStatistics?>(null, setGainRenderer.CvbsAgcStatistics);

    double[] orderedVideo = Enumerable.Repeat(400.0, lineLength * lineCount).ToArray();
    for (int line = 0; line < lineCount; line++)
    {
        double blank = line is >= 7 and <= 11 ? 300.0 : 100.0;
        int lineBase = line * lineLength;
        for (int i = lineBase + 12; i < lineBase + 72; i++)
        {
            orderedVideo[i] = blank - 40.0;
        }

        for (int i = lineBase + 96; i < lineBase + 164; i++)
        {
            orderedVideo[i] = blank;
        }
    }

    var orderedRenderer = new TbcFieldRenderer(
        spec,
        converter,
        cvbsClampAgc: new CvbsClampAgcOptions(Speed: 1.0, GainFactor: 1.0, SetGain: 1.0));
    ushort[] orderedSamples = orderedRenderer.RenderField(orderedVideo, lineLocations);
    AssertEqual((ushort)140, orderedSamples[180]);
    AssertTrue(orderedRenderer.LastCvbsSyncLevels.HasValue);
    AssertClose(60.0, orderedRenderer.LastCvbsSyncLevels!.Value.SyncLevel, 1e-12);
    AssertClose(100.0, orderedRenderer.LastCvbsSyncLevels.Value.BlankLevel, 1e-12);

    DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--clamp_agc",
        "--agc_speed",
        "0.25",
        "--agc_gain_factor",
        "1.5",
        "--agc_set_gain",
        "2",
        "input.s16",
        "out"
    ]));
    AssertClose(0.25, session.TbcRenderer.CvbsClampAgc!.Speed, 1e-12);
    AssertClose(1.5, session.TbcRenderer.CvbsClampAgc.GainFactor, 1e-12);
    AssertClose(2.0, session.TbcRenderer.CvbsClampAgc.SetGain, 1e-12);
}

[Fact(DisplayName = "CVBS clamp AGC matches NumPy float32 staging")]
public void CvbsClampAgcMatchesNumpyFloat32Staging()
{
    const int lineLength = 200;
    const int lineCount = 20;
    var spec = new TbcFrameSpec(
        "PAL",
        lineLength,
        lineCount,
        OutputSampleRateHz: 17_734_475.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    VideoOutputConverter converter = VideoOutputConverter.FromParameters(
        FormatCatalog.Default.GetCvbsParameters("PAL"));
    var options = new CvbsClampAgcOptions(Speed: 1.0, GainFactor: 1.0, SetGain: 0.0);
    var output = new TbcCvbsFieldOutput(spec, converter);
    var field = new double[lineLength * lineCount];
    for (int line = 0; line < lineCount; line++)
    {
        float blank = 10_000.0f + (line * 17.25f);
        int lineStart = line * lineLength;
        for (int x = 0; x < lineLength; x++)
        {
            field[lineStart + x] = blank + (2_000.0f + (((x % 37) - 18) * 13.125f));
        }

        for (int x = 12; x < 72; x++)
        {
            field[lineStart + x] = blank + (-8_000.0f + (((x % 5) - 2) * 0.125f));
        }

        for (int x = 96; x < 164; x++)
        {
            field[lineStart + x] = blank + (((x % 7) - 3) * 0.0625f);
        }
    }

    int roundingBoundary = (6 * lineLength) + 180;
    field[roundingBoundary] = 12_906.9931640625f;
    ushort[] samples = output.ConvertClampAgc(field, options);

    AssertEqual((ushort)42_405, samples[roundingBoundary]);
    AssertEqual(
        "31B045161C504B79C5491F6A80B0E48C46D7B03705F0E4AD2666F035CE34D039",
        Convert.ToHexString(SHA256.HashData(TbcOutputWriter.ToLittleEndianBytes(samples))));
}

[Fact(DisplayName = "CVBS AGC statistics match upstream reporting")]
public void CvbsAgcStatisticsMatchUpstreamReporting()
{
    var statistics = new CvbsAgcStatistics(
        LowestDetectedGain: 0.75,
        HighestDetectedGain: 1.25,
        LowestUsedGain: 0.9,
        HighestUsedGain: 1.1);
    var error = new StringWriter();

    DecodeRunner.WriteCvbsAgcStatistics(statistics, error);

    AssertEqual(
        "Automatic gain control statistics:" + Environment.NewLine
        + " Lowest detected gain:   0.75" + Environment.NewLine
        + " Highest detected gain:  1.25" + Environment.NewLine
        + " Lowest used gain:       0.9" + Environment.NewLine
        + " Highest used gain:      1.1" + Environment.NewLine,
        error.ToString());
    var empty = new StringWriter();
    DecodeRunner.WriteCvbsAgcStatistics(null, empty);
    AssertEqual(string.Empty, empty.ToString());

    var completed = new StringWriter();
    DecodeRunner.WriteCompletionMessage(2, completed);
    AssertEqual(
        Environment.NewLine + "Completed: saving JSON and exiting." + Environment.NewLine,
        completed.ToString());
    var noFrames = new StringWriter();
    DecodeRunner.WriteCompletionMessage(0, noFrames);
    AssertEqual(
        Environment.NewLine + "Completed without handling any frames." + Environment.NewLine,
        noFrames.ToString());

    var testLdfReport = new StringWriter();
    DecodeRunner.WriteTestLdfReport(
        new LdTestLdfWriteResult(
            false,
            "Short read at sample 123.",
            SamplesWritten: 23,
            StartSample: 100,
            EndSample: 1_100_100,
            OutputPath: "bug.ldf",
            ShortReadSample: 123),
        testLdfReport);
    AssertEqual(
        Environment.NewLine
        + "Writing input samples to bug.ldf..." + Environment.NewLine
        + "  Start sample: 100" + Environment.NewLine
        + "  End sample: 1100100" + Environment.NewLine
        + "WARNING: Short read at sample 123" + Environment.NewLine
        + "  Samples written: 23" + Environment.NewLine
        + "Successfully wrote bug.ldf" + Environment.NewLine,
        testLdfReport.ToString());
}

[Fact(DisplayName = "decode runtime reporter matches upstream stream protocol")]
public void DecodeRuntimeReporterMatchesUpstreamStreamProtocol()
{
    var output = new StringWriter();
    var error = new StringWriter();
    double elapsedSeconds = 0.0;
    var reporter = new DecodeRuntimeReporter(output, error, () => elapsedSeconds);

    reporter.Status("Frame status");
    reporter.Log("DEBUG", "log-only detail");
    reporter.Log("WARNING", "visible warning");
    AssertEqual(
        "Frame status" + new string(' ', 80 - "Frame status".Length) + '\r' + Environment.NewLine,
        output.ToString());
    AssertEqual("visible warning" + Environment.NewLine, error.ToString());

    elapsedSeconds = 1.0;
    reporter.FieldsWritten(1);
    elapsedSeconds = 2.0;
    reporter.FieldsWritten(1);
    elapsedSeconds = 5.0;
    reporter.WriteStatistics();
    reporter.WriteStatistics();
    AssertEqual(
        "visible warning" + Environment.NewLine
        + "Took 5.00 seconds to decode 1 frames (0.25 FPS post-setup)" + Environment.NewLine,
        error.ToString());
}

[Fact(DisplayName = "VHS disk guard matches upstream cadence and pause protocol")]
public void VhsDiskGuardMatchesUpstreamCadenceAndPauseProtocol()
{
    AssertTrue(VhsDiskSpaceGuard.ShouldCheck(0));
    AssertTrue(VhsDiskSpaceGuard.ShouldCheck(99));
    AssertFalse(VhsDiskSpaceGuard.ShouldCheck(100));
    AssertFalse(VhsDiskSpaceGuard.ShouldCheck(499));
    AssertTrue(VhsDiskSpaceGuard.ShouldCheck(500));
    AssertFalse(VhsDiskSpaceGuard.ShouldCheck(501));
    AssertTrue(VhsDiskSpaceGuard.ShouldCheck(1_000));

    var output = new StringWriter();
    var error = new StringWriter();
    var reporter = new DecodeRuntimeReporter(output, error, () => 0.0);
    reporter.Status("active status");
    var freeBytes = new Queue<long>(
        [VhsDiskSpaceGuard.MinimumFreeBytes - 1, VhsDiskSpaceGuard.MinimumFreeBytes - 1, VhsDiskSpaceGuard.MinimumFreeBytes]);
    var waits = new List<TimeSpan>();
    string? checkedDirectory = null;
    var guard = new VhsDiskSpaceGuard(
        directory =>
        {
            checkedDirectory = directory;
            return freeBytes.Dequeue();
        },
        waits.Add);
    string outputBase = Path.Combine(Path.GetTempPath(), "vhs-disk-guard", "capture");

    guard.Check(
        outputBase,
        fieldsWritten: 1,
        reporter,
        TestContext.Current.CancellationToken);

    string status = "active status";
    AssertEqual(status + new string(' ', 80 - status.Length) + '\r', output.ToString());
    AssertEqual(Path.GetDirectoryName(Path.GetFullPath(outputBase)), checkedDirectory);
    AssertEqual(2, waits.Count);
    AssertEqual(TimeSpan.FromSeconds(1.0), waits[0]);
    AssertEqual(TimeSpan.FromSeconds(1.0), waits[1]);
    AssertEqual(
        Environment.NewLine
        + "Less than 10GB of free disk space is remaining, decoding paused. "
        + "Decoding will resume once there is more space, or press Ctrl+C to exit."
        + Environment.NewLine
        + Environment.NewLine
        + "Disk space available, resuming decode."
        + Environment.NewLine,
        error.ToString());

    int skippedQueries = 0;
    new VhsDiskSpaceGuard(_ =>
    {
        skippedQueries++;
        return 0;
    }).Check(
        outputBase,
        fieldsWritten: 100,
        reporter,
        TestContext.Current.CancellationToken);
    AssertEqual(0, skippedQueries);

    var ignoredError = new StringWriter();
    var ignoredReporter = new DecodeRuntimeReporter(TextWriter.Null, ignoredError, () => 0.0);
    new VhsDiskSpaceGuard(_ => throw new IOException("unavailable"))
        .Check(
            outputBase,
            fieldsWritten: 1,
            ignoredReporter,
            TestContext.Current.CancellationToken);
    AssertEqual(string.Empty, ignoredError.ToString());

    using var cancellationSource = new CancellationTokenSource();
    var cancellationError = new StringWriter();
    var cancellationReporter = new DecodeRuntimeReporter(
        TextWriter.Null,
        cancellationError,
        () => 0.0);
    var cancellationGuard = new VhsDiskSpaceGuard(
        _ => VhsDiskSpaceGuard.MinimumFreeBytes - 1,
        _ => cancellationSource.Cancel());
    AssertThrows<OperationCanceledException>(() => cancellationGuard.Check(
        outputBase,
        fieldsWritten: 1,
        cancellationReporter,
        cancellationSource.Token));
    AssertEqual(
        Environment.NewLine
        + "Less than 10GB of free disk space is remaining, decoding paused. "
        + "Decoding will resume once there is more space, or press Ctrl+C to exit."
        + Environment.NewLine,
        cancellationError.ToString());
}

[Fact(DisplayName = "decode cancellation finalizes partial output and matches upstream streams")]
public void DecodeCancellationFinalizesPartialOutputAndMatchesUpstreamStreams()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string partialBase = Path.Combine(tempDirectory, "partial");
        using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--write_db",
            "input.u8",
            partialBase
        ]));
        using var fieldCancellation = new CancellationTokenSource();
        int reads = 0;
        TbcDecodedField? ReadField(DecodeSession activeSession, Stream _, long begin, int __, int ___)
        {
            reads++;
            if (reads == 2)
            {
                fieldCancellation.Cancel();
                fieldCancellation.Token.ThrowIfCancellationRequested();
            }

            return BuildSyntheticTbcField(
                    begin,
                    new ushort[activeSession.TbcFrameSpec.FieldSampleCount],
                    detectedFirstField: true)
                with
                {
                    NextFieldOffsetSamples = 100.0,
                    ChromaSamples = new ushort[activeSession.TbcFrameSpec.FieldSampleCount]
                };
        }

        var engine = new TbcFieldSequenceDecodeEngine(
            readField: ReadField,
            cancellationToken: fieldCancellation.Token);
        AssertThrows<OperationCanceledException>(() => engine.TryDecodeAndWrite(session, Stream.Null));
        AssertEqual(2, reads);
        AssertEqual(
            session.TbcFrameSpec.FieldSampleCount * sizeof(ushort),
            new FileInfo(partialBase + ".tbc").Length);
        AssertEqual(
            session.TbcFrameSpec.FieldSampleCount * sizeof(ushort),
            new FileInfo(partialBase + "_chroma.tbc").Length);
        using (JsonDocument partialJson = JsonDocument.Parse(File.ReadAllText(partialBase + ".tbc.json")))
        {
            AssertEqual(1, partialJson.RootElement.GetProperty("fields").GetArrayLength());
        }

        AssertFalse(File.Exists(partialBase + ".tbc.json.tmp"));
        AssertFalse(File.Exists(partialBase + ".tbc.json.fields.tmp"));
        AssertEqual(1L, SqliteLong(partialBase + ".tbc.db", "SELECT COUNT(*) FROM field_record"));
        AssertEqual(
            1L,
            SqliteLong(partialBase + ".tbc.db", "SELECT number_of_sequential_fields FROM capture"));

        string inputPath = Path.Combine(tempDirectory, "empty.u8");
        File.WriteAllBytes(inputPath, []);
        string runnerBase = Path.Combine(tempDirectory, "runner");
        ParsedCommand command = Parse(CliSpecs.Vhs, [
            "--pal",
            "--no_resample",
            "--dsp-backend", "exact",
            "--length", "1",
            inputPath,
            runnerBase
        ]);
        using var runnerCancellation = new CancellationTokenSource();
        runnerCancellation.Cancel();
        var output = new StringWriter();
        var error = new StringWriter();

        int exitCode = new DecodeRunner().Run(
            command,
            output,
            error,
            runnerCancellation.Token);

        string termination = Environment.NewLine
            + "Terminated, saving JSON and exiting"
            + Environment.NewLine;
        AssertEqual(1, exitCode);
        AssertEqual(termination, output.ToString());
        AssertEqual(string.Empty, error.ToString());
        AssertFalse(File.Exists(runnerBase + ".tbc.json"));
        AssertEqual("{", File.ReadAllText(runnerBase + ".tbc.json.tmp"));

        var ldOutput = new StringWriter();
        var ldError = new StringWriter();
        DecodeRunner.WriteTerminationMessage(CliSpecs.LaserDisc, ldOutput, ldError);
        AssertEqual(string.Empty, ldOutput.ToString());
        AssertEqual(termination, ldError.ToString());

        var cvbsOutput = new StringWriter();
        var cvbsError = new StringWriter();
        DecodeRunner.WriteTerminationMessage(CliSpecs.Cvbs, cvbsOutput, cvbsError);
        AssertEqual(termination, cvbsOutput.ToString());
        AssertEqual(string.Empty, cvbsError.ToString());
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "VHS runtime Namespace matches Release 4.0 argparse repr")]
public void VhsRuntimeNamespaceMatchesRelease40ArgparseRepr()
{
    ParsedCommand command = Parse(CliSpecs.Vhs, [
        "-",
        "namespace-out.tmp",
        "--noAGC",
        "--frequency", "0.00001",
        "--fm_audio_notch",
        "--y_comb"
    ]);

    AssertEqual(
        "Namespace(infile='-', outfile='namespace-out.tmp', AGC=False, system='NTSC', start=0, "
        + "start_fileloc=-1, length=99999999, overwrite=False, write_db=False, inputfreq=1e-05, "
        + "cxadc=False, threads=5, chroma_trap=False, sharpness=0, notch=None, notch_q=10.0, "
        + "pal=False, ntsc=False, palm=False, ntscj=False, debug=False, skip_hsync_refine=False, "
        + "tape_format='VHS', tape_speed='sp', params_file=None, orc=False, level_adjust=0.1, "
        + "ire0_adjust=False, high_boost=None, wow_level_adjust_smoothing=None, "
        + "wow_interpolation_method='linear', disable_diff_demod=False, fm_audio_notch=10, "
        + "disable_dc_offset=True, enable_dc_offset=False, nldeemp=False, subdeemp=False, "
        + "y_comb=1.5, cafc=False, track_phase=None, detect_chroma_track_phase=False, "
        + "disable_phase_correction=False, disable_burst_hsync=False, enable_color_killer=False, "
        + "disable_comb=False, skip_chroma=False, debug_plot=None, disable_right_hsync=False, "
        + "level_detect_divisor=3, no_resample=False, fallback_vsync=False, relaxed_line0=False, "
        + "field_order_confidence=100, field_order_action='detect', saved_levels=False, "
        + "export_raw_tbc=False, nodod=False, dod_threshold_p=None, dod_threshold_a=None, "
        + "dod_hysteresis=1.25, gnrc_afe=False, noAGC=True)",
        PythonNamespaceFormatter.Format(command));

    string paramsPath = typeof(CompatibilityTests).Assembly.Location;
    ParsedCommand paramsCommand = Parse(CliSpecs.Vhs, ["--params_file", paramsPath, "-", "out"]);
    string paramsNamespace = PythonNamespaceFormatter.Format(paramsCommand);
    AssertContains(
        paramsNamespace,
        $"params_file=<_io.TextIOWrapper name={PythonNamespaceFormatter.FormatString(paramsPath)} mode='r' encoding=");
}

[Fact(DisplayName = "CVBS runtime Namespace matches Release 4.0 argparse repr")]
public void CvbsRuntimeNamespaceMatchesRelease40ArgparseRepr()
{
    ParsedCommand command = Parse(CliSpecs.Cvbs, [
        "--noAGC",
        "-A",
        "--clamp_agc",
        "--agc_speed", "0.25",
        "--frequency", "0.00001",
        "-",
        "namespace-out.tmp"
    ]);

    AssertEqual(
        "Namespace(infile='-', outfile='namespace-out.tmp', AGC=False, system='NTSC', start=0, "
        + "start_fileloc=-1, length=99999999, overwrite=False, write_db=False, inputfreq=1e-05, "
        + "cxadc=False, threads=5, chroma_trap=False, sharpness=0, notch=None, notch_q=10.0, "
        + "pal=False, ntsc=False, palm=False, ntscj=False, debug=False, skip_hsync_refine=False, "
        + "seek=-1, auto_sync=True, no_auto_sync=False, clamp_agc=True, agc_speed=0.25, "
        + "agc_gain_factor=1.0, agc_set_gain=0.0, rhs_hsync=False, wow_level_adjust_smoothing=0, "
        + "wow_interpolation_method='linear', noAGC=True)",
        PythonNamespaceFormatter.Format(command));
}

[Fact(DisplayName = "LD runtime Namespace matches Release 4.0 argparse repr")]
public void LaserDiscRuntimeNamespaceMatchesRelease40ArgparseRepr()
{
    ParsedCommand command = Parse(CliSpecs.LaserDisc, [
        "in'put.s16",
        "out\"base",
        "--start_fileloc", "-1",
        "--deemp_strength", "1",
        "--frequency", "0.00001"
    ]);

    AssertEqual(
        "Namespace(infile=\"in'put.s16\", outfile='out\"base', start=0, length=110000, seek=-1, "
        + "pal=False, ntsc=False, ntscj=False, MTF=1.0, MTF_offset=0, noAGC=False, nodod=False, "
        + "noefm=False, prefm=False, daa=False, AC3=False, start_fileloc=-1.0, ignoreleadout=False, "
        + "verboseVITS=False, RF_TBC=False, lowband=False, NTSC_color_notch_filter=False, "
        + "V4300D_notch_filter=False, deemp_low=0, deemp_high=0, deemp_strength=1.0, "
        + "wow_level_adjust_smoothing=0, wow_interpolation_method='linear', threads=4, "
        + "inputfreq=1e-05, analog_audio_freq=44100, ntsc_audio_rate=False, vbpf_low=None, "
        + "vbpf_high=None, vlpf=None, vlpf_order=-1, audio_filterwidth=None, use_profiler=False, "
        + "write_test_ldf=None)",
        PythonNamespaceFormatter.Format(command));
    AssertEqual("1e+16", PythonNamespaceFormatter.FormatValue(1e16));
    AssertEqual("-0.0", PythonNamespaceFormatter.FormatValue(-0.0));
    AssertEqual("'line\\n\\x00'", PythonNamespaceFormatter.FormatValue("line\n\0"));
}

[Fact(DisplayName = "decode read errors report context and finalize partial output")]
public void DecodeReadErrorsReportContextAndFinalizePartialOutput()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string inputPath = Path.Combine(tempDirectory, "empty.u8");
        string outputBase = Path.Combine(tempDirectory, "partial-error");
        File.WriteAllBytes(inputPath, []);
        ParsedCommand command = Parse(CliSpecs.Vhs, [
            "--pal",
            "--no_resample",
            "--dsp-backend", "exact",
            "--write_db",
            "--length", "1",
            inputPath,
            outputBase
        ]);
        int reads = 0;
        int fieldSampleCount = 0;
        TbcDecodedField? ReadField(
            DecodeSession activeSession,
            Stream _,
            long begin,
            int __,
            int ___)
        {
            reads++;
            if (reads == 2)
            {
                throw new InvalidOperationException("synthetic field failure");
            }

            fieldSampleCount = activeSession.TbcFrameSpec.FieldSampleCount;
            return BuildSyntheticTbcField(
                    begin,
                    new ushort[activeSession.TbcFrameSpec.FieldSampleCount],
                    detectedFirstField: true)
                with
                {
                    NextFieldOffsetSamples = 100.0,
                    ChromaSamples = new ushort[activeSession.TbcFrameSpec.FieldSampleCount]
                };
        }

        var runner = new DecodeRunner(cancellationToken => new TbcFieldSequenceDecodeEngine(
            readField: ReadField,
            vhsDiskSpaceGuard: new VhsDiskSpaceGuard(
                _ => VhsDiskSpaceGuard.MinimumFreeBytes + 1),
            cancellationToken: cancellationToken));
        var output = new StringWriter();
        var error = new StringWriter();

        int exitCode = runner.Run(
            command,
            output,
            error,
            TestContext.Current.CancellationToken);

        string errorText = error.ToString();
        AssertEqual(1, exitCode);
        AssertEqual(2, reads);
        AssertEqual(string.Empty, output.ToString());
        AssertTrue(errorText.StartsWith(
            Environment.NewLine
            + "ERROR - please paste the following into a bug report:"
            + Environment.NewLine,
            StringComparison.Ordinal));
        AssertContains(errorText, "current sample: 100" + Environment.NewLine);
        AssertContains(
            errorText,
            "arguments: " + PythonNamespaceFormatter.Format(command) + Environment.NewLine);
        AssertContains(errorText, "Exception: synthetic field failure  Traceback:" + Environment.NewLine);
        AssertContains(errorText, "  File \"");
        AssertContains(errorText, "g__ReadField");
        AssertContains(errorText, "Took ");

        AssertEqual(fieldSampleCount * (long)sizeof(ushort), new FileInfo(outputBase + ".tbc").Length);
        AssertEqual(
            fieldSampleCount * (long)sizeof(ushort),
            new FileInfo(outputBase + "_chroma.tbc").Length);
        using (JsonDocument partialJson = JsonDocument.Parse(File.ReadAllText(outputBase + ".tbc.json")))
        {
            AssertEqual(1, partialJson.RootElement.GetProperty("fields").GetArrayLength());
        }

        AssertEqual(1L, SqliteLong(outputBase + ".tbc.db", "SELECT COUNT(*) FROM field_record"));
        AssertEqual(
            1L,
            SqliteLong(outputBase + ".tbc.db", "SELECT number_of_sequential_fields FROM capture"));
        AssertFalse(File.Exists(outputBase + ".tbc.json.tmp"));
        AssertFalse(File.Exists(outputBase + ".tbc.json.fields.tmp"));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field decode pipeline detects sync and renders a field")]
public void TbcFieldDecodePipelineDetectsSyncAndRendersField()
{
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 4,
        OutputLineCount: 2,
        OutputSampleRateHz: 14_318_180.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var renderer = new TbcFieldRenderer(spec, converter);
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0);
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        new TbcDropoutDetectionOptions(Enabled: true, ThresholdFraction: 0.18, AbsoluteThreshold: 2.0, Hysteresis: 2.0));

    double[] video = Enumerable.Repeat(0.0, 320).ToArray();
    PaintPulse(video, 10, 10, -40.0);
    PaintPulse(video, 110, 10, -40.0);
    PaintPulse(video, 210, 10, -40.0);
    double[] envelope = Enumerable.Repeat(10.0, video.Length).ToArray();
    for (int i = 125; i <= 140; i++)
    {
        envelope[i] = 1.0;
    }

    short[] efm = Enumerable.Range(0, 400).Select(value => (short)value).ToArray();
    double[] chroma = Enumerable.Range(0, video.Length).Select(value => 1000.0 + value).ToArray();
    var span = new RfDecodedSpan(StartSample: 1234, Input: [], Video: video, DemodRaw: video, Envelope: envelope, Efm: efm, Chroma: chroma);

    TbcDecodedField decoded = pipeline.Decode(span);

    AssertEqual(1234L, decoded.StartSample);
    AssertEqual(3, decoded.RawPulseCount);
    AssertEqual(3, decoded.ClassifiedPulseCount);
    AssertEqual<bool?>(true, decoded.DetectedFirstField);
    AssertEqual(0, decoded.DetectedFirstFieldConfidence);
    AssertClose(-20.0, decoded.SyncThresholdHz, 1e-12);
    AssertClose(100.0, decoded.MeanLineLength, 1e-12);
    AssertSequence([10.0, 110.0, 210.0, 310.0], decoded.LineLocations.Locations.Take(4).ToArray());
    AssertEqual(8, decoded.Samples.Length);
    AssertEqual((ushort)256, decoded.Samples[0]);
    AssertEqual((ushort)656, decoded.Samples[1]);
    AssertEqual((ushort)656, decoded.Samples[3]);
    AssertEqual((ushort)256, decoded.Samples[4]);
    AssertTrue(decoded.ChromaBurstSamples is not null);
    AssertEqual(spec.FieldSampleCount, decoded.ChromaBurstSamples!.Length);
    AssertSequence([1110.0, 1135.0, 1160.0, 1185.0, 1210.0, 1235.0, 1260.0, 1285.0], decoded.ChromaBurstSamples);
    AssertTrue(decoded.ChromaSamples is null);
    AssertTrue(decoded.Efm is not null);
    AssertEqual(200, decoded.Efm!.Length);
    AssertEqual((short)110, decoded.Efm[0]);
    AssertEqual((short)309, decoded.Efm[^1]);
    AssertEqual(1, decoded.Dropouts!.Count);
    AssertIntSequence([1], decoded.Dropouts.FieldLine);
    AssertIntSequence([0], decoded.Dropouts.StartX);
    AssertIntSequence([2], decoded.Dropouts.EndX);
    AssertTrue(decoded.RawInputSamples is null);
    AssertTrue(decoded.PreTbcVideoSamples is null);

    var rawMetricPipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        preserveRawMetricSources: true);
    double[] rawInput = Enumerable.Range(0, video.Length).Select(value => 10_000.0 + value).ToArray();
    TbcDecodedField rawMetricDecoded = rawMetricPipeline.Decode(span with { Input = rawInput });
    AssertSequence(rawInput, rawMetricDecoded.RawInputSamples!);
    AssertSequence(video, rawMetricDecoded.PreTbcVideoSamples!);

    var levelDetectPipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: new SyncDetectionOptions(DetectLevels: true, LevelDetectDivisor: 1));
    double[] levelDetectLowPass = Enumerable.Repeat(0.0, video.Length).ToArray();
    PaintPulse(levelDetectLowPass, 10, 10, -60.0);
    PaintPulse(levelDetectLowPass, 110, 10, -60.0);
    PaintPulse(levelDetectLowPass, 210, 10, -60.0);
    TbcDecodedField levelDetected = levelDetectPipeline.Decode(new RfDecodedSpan(
        0,
        [],
        video,
        video,
        VideoLowPass: levelDetectLowPass));
    AssertClose(-30.0, levelDetected.SyncThresholdHz, 1e-12);

    var clampPipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: new SyncDetectionOptions(DetectLevels: true, LevelDetectDivisor: 1, ClampDcOffset: true));
    double[] shiftedVideo = video.Select(value => value + 15.0).ToArray();
    double[] shiftedLowPass = levelDetectLowPass.Select(value => value + 15.0).ToArray();
    TbcDecodedField clampDetected = clampPipeline.Decode(new RfDecodedSpan(
        0,
        [],
        shiftedVideo,
        shiftedVideo,
        VideoLowPass: shiftedLowPass));
    AssertClose(-30.0, clampDetected.SyncThresholdHz, 1e-12);
    AssertEqual(decoded.Samples[0], clampDetected.Samples[0]);
    AssertEqual(decoded.Samples[1], clampDetected.Samples[1]);

    var savedLevelPipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: new SyncDetectionOptions(DetectLevels: true, LevelDetectDivisor: 1, UseSavedLevels: true));
    TbcDecodedField savedFirst = savedLevelPipeline.Decode(new RfDecodedSpan(
        0,
        [],
        video,
        video,
        VideoLowPass: levelDetectLowPass));
    double[] changedLowPass = Enumerable.Repeat(0.0, video.Length).ToArray();
    PaintPulse(changedLowPass, 10, 10, -80.0);
    PaintPulse(changedLowPass, 110, 10, -80.0);
    PaintPulse(changedLowPass, 210, 10, -80.0);
    TbcDecodedField savedSecond = savedLevelPipeline.Decode(new RfDecodedSpan(
        0,
        [],
        video,
        video,
        VideoLowPass: changedLowPass));
    AssertClose(-30.0, savedFirst.SyncThresholdHz, 1e-12);
    AssertClose(-30.0, savedSecond.SyncThresholdHz, 1e-12);

    double[] shallowVideo = Enumerable.Repeat(0.0, video.Length).ToArray();
    PaintPulse(shallowVideo, 10, 10, -10.0);
    PaintPulse(shallowVideo, 110, 10, -10.0);
    PaintPulse(shallowVideo, 210, 10, -10.0);
    TbcDecodedField savedRetry = savedLevelPipeline.Decode(new RfDecodedSpan(
        0,
        [],
        shallowVideo,
        shallowVideo,
        VideoLowPass: shallowVideo));
    AssertClose(-5.0, savedRetry.SyncThresholdHz, 1e-12);
    AssertEqual(3, savedRetry.RawPulseCount);

    var ldVbiAnalyzer = new SyncAnalyzer(
        sampleRateHz: 40_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0);
    var ldVbiSpec = spec with { OutputLineCount = 20 };
    var ldVbiRenderer = new TbcFieldRenderer(ldVbiSpec, converter);
    var ldVbiPipeline = new TbcFieldDecodePipeline(
        ldVbiAnalyzer,
        ldVbiRenderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        decodeLaserDiscVbi: true);
    const int VbiLineLength = 4_000;
    double[] ldVbiVideo = Enumerable.Repeat(100.0, 35 * VbiLineLength).ToArray();
    for (int line = 0; line < 34; line++)
    {
        if (line is 16 or 17 or 18)
        {
            continue;
        }

        PaintPulse(ldVbiVideo, 10 + (line * VbiLineLength), 400, -40.0);
    }

    PaintPhilipsCode(ldVbiVideo, lineStart: 10 + (16 * VbiLineLength), code: 0xAAAAAA, sampleRateMHz: 40.0);
    foreach (int line in Enumerable.Range(11, 23).Where(line => line is not (16 or 17 or 18)))
    {
        int burstStart = 10 + (line * VbiLineLength) + 220;
        Array.Fill(ldVbiVideo, 100.0, burstStart, 97);
        ldVbiVideo[burstStart + 1] = 95.0;
        ldVbiVideo[burstStart + 2] = 105.0;
    }

    TbcDecodedField ldVbiDecoded = ldVbiPipeline.Decode(new RfDecodedSpan(
        0,
        [],
        ldVbiVideo,
        ldVbiVideo));
    AssertEqual(ldVbiSpec.OutputLineCount + 10, ldVbiDecoded.LineLocations.Locations.Length);
    AssertIntSequence([0xAAAAAA], ldVbiDecoded.VbiData!);
    const double NumbaBurstRms = 1.0153461561907278;
    AssertClose(NumbaBurstRms, ldVbiDecoded.MedianBurstIre!.Value, 1e-12);

    var cvbsVbiPipeline = new TbcFieldDecodePipeline(
        ldVbiAnalyzer,
        ldVbiRenderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        decodeVbiData: true);
    TbcDecodedField cvbsVbiDecoded = cvbsVbiPipeline.Decode(new RfDecodedSpan(
        0,
        [],
        ldVbiVideo,
        ldVbiVideo));
    AssertTrue(cvbsVbiPipeline.DecodesVbiData);
    AssertIntSequence([0xAAAAAA], cvbsVbiDecoded.VbiData!);
    AssertClose(NumbaBurstRms, cvbsVbiDecoded.MedianBurstIre!.Value, 1e-12);

    var refineAnalyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 7.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0);
    var refinePipeline = new TbcFieldDecodePipeline(
        refineAnalyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        hSyncRefineOptions: HSyncRefineOptions.LeftOnly);
    double[] lowPass = Enumerable.Repeat(0.0, video.Length).ToArray();
    PaintPulse(lowPass, 11, 7, -40.0);
    PaintPulse(lowPass, 111, 7, -40.0);
    PaintPulse(lowPass, 211, 7, -40.0);
    TbcDecodedField refined = refinePipeline.Decode(new RfDecodedSpan(
        0,
        [],
        video,
        video,
        VideoLowPass: lowPass));
    AssertSequence([11.0, 111.0, 211.0, 311.0], refined.LineLocations.Locations.Take(4).ToArray());

    var highRateAnalyzer = new SyncAnalyzer(
        sampleRateHz: 10_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 5.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0);
    var highRatePipeline = new TbcFieldDecodePipeline(
        highRateAnalyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        hSyncRefineOptions: HSyncRefineOptions.Default);
    double[] highRateVideo = Enumerable.Repeat(0.0, 3_200).ToArray();
    PaintPulse(highRateVideo, 100, 50, -40.0);
    PaintPulse(highRateVideo, 1_100, 50, -40.0);
    PaintPulse(highRateVideo, 2_100, 50, -40.0);
    double[] highRateLowPass = Enumerable.Repeat(0.0, highRateVideo.Length).ToArray();
    PaintPulse(highRateLowPass, 101, 50, -40.0);
    PaintPulse(highRateLowPass, 1_101, 50, -40.0);
    PaintPulse(highRateLowPass, 2_101, 50, -40.0);
    TbcDecodedField rightRefined = highRatePipeline.Decode(new RfDecodedSpan(
        0,
        [],
        highRateVideo,
        highRateVideo,
        VideoLowPass: highRateLowPass));
    AssertSequence([101.0625, 1101.0625, 2101.0625, 3101.0], rightRefined.LineLocations.Locations.Take(4).ToArray());

    double[] derivativeBadVideo = Enumerable.Repeat(0.0, 3_200).ToArray();
    PaintPulse(derivativeBadVideo, 100, 50, -40.0);
    PaintPulse(derivativeBadVideo, 1_110, 50, -40.0);
    PaintPulse(derivativeBadVideo, 2_100, 50, -40.0);
    var rightRescuePipeline = new TbcFieldDecodePipeline(
        highRateAnalyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        hSyncRefineOptions: HSyncRefineOptions.Default,
        decodeLaserDiscVbi: true);
    TbcDecodedField rightRescued = rightRescuePipeline.Decode(new RfDecodedSpan(
        0,
        [],
        derivativeBadVideo,
        derivativeBadVideo,
        VideoLowPass: highRateLowPass));
    AssertClose(1_101.0625, rightRescued.LineLocations.Locations[1], 1e-12);
    AssertClose(2_101.0625, rightRescued.LineLocations.Locations[2], 1e-12);
    AssertFalse(rightRescued.LineLocations.Filled[1]);
    AssertFalse(rightRescued.LineLocations.Filled[2]);

    double[] porchStateLowPass = Enumerable.Repeat(20.0, highRateVideo.Length).ToArray();
    PaintPulse(porchStateLowPass, 101, 50, -40.0);
    PaintPulse(porchStateLowPass, 1_101, 50, -40.0);
    PaintPulse(porchStateLowPass, 2_101, 50, -40.0);
    for (int sample = 1_091; sample < 1_097; sample++)
    {
        porchStateLowPass[sample] = 80.0;
    }

    porchStateLowPass[1_120] = 50.0;
    var porchStatePipeline = new TbcFieldDecodePipeline(
        highRateAnalyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        hSyncRefineOptions: HSyncRefineOptions.LeftOnly);
    TbcDecodedField porchStateField = porchStatePipeline.Decode(new RfDecodedSpan(
        0,
        [],
        highRateVideo,
        highRateVideo,
        VideoLowPass: porchStateLowPass));
    AssertFalse(porchStateField.LineLocations.Filled[1]);
    AssertTrue(PulseDetection.InRange(porchStateField.LineLocations.Locations[1], 1_100.0, 1_102.0));

    var trackedRenderer = new TbcFieldRenderer(
        spec,
        converter,
        trackPhaseIre0Offset: new TrackPhaseIre0OffsetOptions(TrackPhase: 0, Offset0Hz: 10.0, Offset1Hz: 0.0));
    var trackedPipeline = new TbcFieldDecodePipeline(analyzer, trackedRenderer, converter, "NTSC", TbcDropoutDetectionOptions.Disabled);
    TbcDecodedField trackedField0 = trackedPipeline.Decode(span, fieldNumber: 0);
    TbcDecodedField trackedField1 = trackedPipeline.Decode(span, fieldNumber: 1);
    AssertTrue(trackedField0.Samples[1] < trackedField1.Samples[1]);

    AssertThrows<InvalidOperationException>(() => pipeline.Decode(new RfDecodedSpan(0, [], [0.0, 0.0, 0.0], [])));

    var palParitySpec = spec with { OutputLineCount = 12 };
    var palParityRenderer = new TbcFieldRenderer(palParitySpec, converter);
    var palAnalyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0,
        numPulses: 5);
    var palParityPipeline = new TbcFieldDecodePipeline(palAnalyzer, palParityRenderer, converter, "PAL");
    double[] palParityVideo = Enumerable.Repeat(0.0, 2_500).ToArray();
    PaintPulse(palParityVideo, 10, 10, -40.0);
    PaintPulse(palParityVideo, 110, 10, -40.0);
    PaintTestVBlank(palParityVideo, line0: 210, isFirstField: true, system: "PAL");
    PaintPulse(palParityVideo, 1_010, 10, -40.0);
    PaintPulse(palParityVideo, 1_110, 10, -40.0);
    TbcDecodedField palParityDecoded = palParityPipeline.Decode(new RfDecodedSpan(0, [], palParityVideo, palParityVideo));
    AssertClose(210.0, palParityDecoded.LineLocations.Locations[0], 1e-12);
    AssertEqual<bool?>(true, palParityDecoded.DetectedFirstField);
    AssertEqual((ushort)256, palParityDecoded.Samples[0]);

    double[] palSecondVideo = Enumerable.Repeat(0.0, 2_800).ToArray();
    PaintPulse(palSecondVideo, 10, 10, -40.0);
    PaintPulse(palSecondVideo, 110, 10, -40.0);
    PaintTestVBlank(palSecondVideo, line0: 210, isFirstField: false, system: "PAL");
    PaintPulse(palSecondVideo, 1_110, 10, -40.0);
    PaintPulse(palSecondVideo, 1_210, 10, -40.0);
    double[] palSecondChroma = Enumerable.Range(0, palSecondVideo.Length).Select(value => (double)value).ToArray();
    TbcDecodedField palSecondDecoded = new TbcFieldDecodePipeline(
        palAnalyzer,
        palParityRenderer,
        converter,
        "PAL").Decode(new RfDecodedSpan(
            0,
            [],
            palSecondVideo,
            palSecondVideo,
            Chroma: palSecondChroma));
    AssertEqual<bool?>(false, palSecondDecoded.DetectedFirstField);
    AssertClose(
        (float)palSecondDecoded.LineLocations.Locations[4],
        palSecondDecoded.ChromaBurstSamples![0],
        1e-5);
}

[Fact(DisplayName = "TBC field decode pipeline applies fallback vsync line0")]
public void TbcFieldDecodePipelineAppliesFallbackVsyncLine0()
{
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 4,
        OutputLineCount: 12,
        OutputSampleRateHz: 14_318_180.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var renderer = new TbcFieldRenderer(spec, converter);
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0);

    double[] firstVideo = BuildLine0FallbackVideo(
        length: 2_200,
        hsyncStarts: Enumerable.Range(0, 14).Select(line => 10 + (line * 100)));
    double[] lateSecondVideo = BuildLine0FallbackVideo(
        length: 2_200,
        hsyncStarts: Enumerable.Range(0, 9).Select(line => 510 + (line * 100)));

    var defaultPipeline = new TbcFieldDecodePipeline(analyzer, renderer, converter, "NTSC", TbcDropoutDetectionOptions.Disabled);
    defaultPipeline.Decode(new RfDecodedSpan(1000, [], firstVideo, firstVideo));
    TbcDecodedField defaultSecond = defaultPipeline.Decode(new RfDecodedSpan(2100, [], lateSecondVideo, lateSecondVideo));
    AssertClose(110.0, defaultSecond.LineLocations.Locations[0], 1e-12);

    double[] shiftedSecondVideo = BuildLine0FallbackVideo(
        length: 2_200,
        hsyncStarts: Enumerable.Range(0, 9).Select(line => 512 + (line * 100)));
    var alignedPredictionPipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled);
    alignedPredictionPipeline.Decode(new RfDecodedSpan(1000, [], firstVideo, firstVideo));
    TbcDecodedField alignedPrediction = alignedPredictionPipeline.Decode(new RfDecodedSpan(
        2100,
        [],
        shiftedSecondVideo,
        shiftedSecondVideo));
    AssertClose(112.0, alignedPrediction.LineLocations.Locations[0], 1e-12);

    double[] snappedSecondVideo = BuildLine0FallbackVideo(
        length: 2_200,
        hsyncStarts: Enumerable.Range(0, 9).Select(line => 510 + (line * 100)));
    PaintPulse(snappedSecondVideo, 112, 20, -40.0);
    var fallbackPipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: new SyncDetectionOptions(
            DetectLevels: true,
            LevelDetectDivisor: 1,
            UseFallbackVSync: true));
    fallbackPipeline.Decode(new RfDecodedSpan(1000, [], firstVideo, firstVideo));
    TbcDecodedField snappedSecond = fallbackPipeline.Decode(new RfDecodedSpan(2100, [], snappedSecondVideo, snappedSecondVideo));
    AssertClose(-190.0, snappedSecond.LineLocations.Locations[0], 1e-12);

    var relaxedPipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: new SyncDetectionOptions(
            DetectLevels: true,
            LevelDetectDivisor: 1,
            UseFallbackVSync: true,
            RelaxedLine0: true));
    relaxedPipeline.Decode(new RfDecodedSpan(1000, [], firstVideo, firstVideo));
    TbcDecodedField relaxedSecond = relaxedPipeline.Decode(new RfDecodedSpan(2100, [], lateSecondVideo, lateSecondVideo));
    AssertClose(210.0, relaxedSecond.LineLocations.Locations[0], 1e-12);

    double[] detectedSecondField = Enumerable.Repeat(0.0, 2_800).ToArray();
    PaintPulse(detectedSecondField, 10, 10, -40.0);
    PaintPulse(detectedSecondField, 110, 10, -40.0);
    PaintTestVBlank(detectedSecondField, line0: 210, isFirstField: false, system: "NTSC");
    foreach (int line in Enumerable.Range(0, 14))
    {
        PaintPulse(detectedSecondField, 1_210 + (line * 100), 10, -40.0);
    }
    var parityAwarePipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: new SyncDetectionOptions(
            DetectLevels: true,
            LevelDetectDivisor: 1,
            UseFallbackVSync: true,
            RelaxedLine0: true));
    TbcDecodedField detectedSecond = parityAwarePipeline.Decode(new RfDecodedSpan(1000, [], detectedSecondField, detectedSecondField));
    AssertEqual<bool?>(false, detectedSecond.DetectedFirstField);
    TbcDecodedField parityAwareNext = parityAwarePipeline.Decode(new RfDecodedSpan(2300, [], lateSecondVideo, lateSecondVideo));
    AssertClose(210.0, parityAwareNext.LineLocations.Locations[0], 1e-12);

    var driftPipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: new SyncDetectionOptions(
            DetectLevels: true,
            LevelDetectDivisor: 1,
            UseFallbackVSync: true));
    driftPipeline.Decode(new RfDecodedSpan(1000, [], firstVideo, firstVideo));
    double[] driftObservedVideo = Enumerable.Repeat(0.0, 2_200).ToArray();
    PaintPulse(driftObservedVideo, 12, 10, -40.0);
    PaintTestVBlank(driftObservedVideo, line0: 112, isFirstField: false, system: "NTSC");
    foreach (int line in Enumerable.Range(0, 10))
    {
        PaintPulse(driftObservedVideo, 1_112 + (line * 100), 10, -40.0);
    }

    TbcDecodedField driftObserved = driftPipeline.Decode(new RfDecodedSpan(
        2100,
        [],
        driftObservedVideo,
        driftObservedVideo));
    AssertClose(112.0, driftObserved.LineLocations.Locations[0], 1e-12);
    AssertClose(
        0.02,
        driftPipeline.CaptureState().SyncHistory.PreviousHSyncDifference,
        1e-12);

    double[] driftEstimatedVideo = Enumerable.Repeat(0.0, 2_200).ToArray();
    for (int pulse = 0; pulse < 6; pulse++)
    {
        PaintPulse(driftEstimatedVideo, 500 + (pulse * 50), 5, -40.0);
    }

    TbcDecodedField driftEstimated = driftPipeline.Decode(new RfDecodedSpan(
        3200,
        [],
        driftEstimatedVideo,
        driftEstimatedVideo));
    AssertClose(114.0, driftEstimated.LineLocations.Locations[0], 1e-12);

    var noHSyncPipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled);
    noHSyncPipeline.Decode(new RfDecodedSpan(1000, [], firstVideo, firstVideo));
    double[] equalizingOnlyVideo = Enumerable.Repeat(0.0, 2_200).ToArray();
    for (int pulse = 0; pulse < 6; pulse++)
    {
        PaintPulse(equalizingOnlyVideo, 50 + (pulse * 50), 5, -40.0);
    }

    TbcDecodedField noHSyncEstimate = noHSyncPipeline.Decode(new RfDecodedSpan(
        3300,
        [],
        equalizingOnlyVideo,
        equalizingOnlyVideo));
    AssertClose(-1_000.0, noHSyncEstimate.LineLocations.Locations[0], 1e-12);
}

[Fact(DisplayName = "TBC field decode delays CAFC carrier used for burst phase by one field")]
public void TbcFieldDecodeDelaysCafcBurstPhaseCarrier()
{
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 4,
        OutputLineCount: 2,
        OutputSampleRateHz: 14_318_180.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(0.0, 1.0, 256, -40.0, 10.0);
    var chroma = new VhsFieldChroma(
        new TbcFieldRenderer(spec, converter), null, UpstreamBehaviorProfile.V040, TbcSampleResamplingKernel.KaiserSinc16);
    var phase = new ChromaPhaseSequenceResult(0, [], 0, 0.0, 0.0, 0.0, 0.0);

    chroma.Commit(new VhsChromaFieldResult([], 0, null, 0, phase)
    {
        CarrierEstimate = new ChromaCarrierEstimate(629_370.0, 629_355.0, 629_355.0, -15.0, 0.125)
    });
    VhsFieldChromaState afterFirstField = chroma.Capture();
    AssertClose(629_355.0, afterFirstField.ChromaAfcCarrierHz!.Value, 0.0);
    AssertEqual<double?>(null, afterFirstField.ChromaAfcPhaseCarrierHz);
    AssertClose(0.0, afterFirstField.ChromaAfcPhaseCarrierRadians, 0.0);

    chroma.Commit(new VhsChromaFieldResult([], 0, null, 0, phase)
    {
        CarrierEstimate = new ChromaCarrierEstimate(629_370.0, 629_386.0, 629_386.0, 16.0, 0.25)
    });
    VhsFieldChromaState afterSecondField = chroma.Capture();
    AssertClose(629_386.0, afterSecondField.ChromaAfcCarrierHz!.Value, 0.0);
    AssertClose(629_355.0, afterSecondField.ChromaAfcPhaseCarrierHz!.Value, 0.0);
    AssertClose(0.125, afterSecondField.ChromaAfcPhaseCarrierRadians, 0.0);
}

[Fact(DisplayName = "TBC field decode pipeline computes upstream next-field offsets")]
public void TbcFieldDecodePipelineComputesNextFieldOffsets()
{
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 4,
        OutputLineCount: 50,
        OutputSampleRateHz: 14_318_180.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0);
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec, converter),
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled);

    double[] withNextVBlank = Enumerable.Repeat(0.0, 8_000).ToArray();
    foreach (int line in Enumerable.Range(0, 9))
    {
        PaintPulse(withNextVBlank, 10 + (line * 100), 10, -40.0);
    }

    PaintTestVBlank(withNextVBlank, line0: 810, isFirstField: true, system: "NTSC");
    foreach (int line in Enumerable.Range(0, 41))
    {
        PaintPulse(withNextVBlank, 1_810 + (line * 100), 10, -40.0);
    }

    PaintTestVBlank(withNextVBlank, line0: 5_810, isFirstField: false, system: "NTSC");
    PaintPulse(withNextVBlank, 6_910, 10, -40.0);
    PaintPulse(withNextVBlank, 7_010, 10, -40.0);

    TbcDecodedField vblankField = pipeline.Decode(new RfDecodedSpan(
        1_000,
        [],
        withNextVBlank,
        withNextVBlank));
    AssertClose(810.0, vblankField.LineLocations.Locations[0], 1e-12);
    AssertClose(5_010.0, vblankField.NextFieldOffsetSamples!.Value, 1e-12);
    AssertEqual(6_010L, TbcFieldSequenceDecodeEngine.EstimateNextFieldStart(
        DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["input.u8", "out"])),
        vblankField));

    var blockCutPipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec, converter),
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        inputBlockCutSamples: 1_024);
    TbcDecodedField blockCutField = blockCutPipeline.Decode(new RfDecodedSpan(
        1_000,
        [],
        withNextVBlank,
        withNextVBlank));
    AssertClose(6_034.0, blockCutField.NextFieldOffsetSamples!.Value, 1e-12);

    double[] withoutNextVBlank = Enumerable.Repeat(0.0, 8_000).ToArray();
    foreach (int line in Enumerable.Range(0, 9))
    {
        PaintPulse(withoutNextVBlank, 10 + (line * 100), 10, -40.0);
    }

    PaintTestVBlank(withoutNextVBlank, line0: 810, isFirstField: true, system: "NTSC");
    foreach (int line in Enumerable.Range(0, 54))
    {
        PaintPulse(withoutNextVBlank, 1_810 + (line * 100), 10, -40.0);
    }

    TbcDecodedField fallbackField = pipeline.Decode(new RfDecodedSpan(
        0,
        [],
        withoutNextVBlank,
        withoutNextVBlank));
    AssertClose(810.0, fallbackField.LineLocations.Locations[0], 1e-12);
    AssertClose(5_110.0, fallbackField.NextFieldOffsetSamples!.Value, 1e-12);
    double expectedNominalFieldLength = fallbackField.DetectedFirstField == false ? 4_900.0 : 5_000.0;
    AssertClose(expectedNominalFieldLength, fallbackField.NominalFieldLengthSamples!.Value, 1e-12);
}

[Fact(DisplayName = "TBC history line0 prediction matches C rounding")]
public void TbcHistoryLine0PredictionMatchesCRounding()
{
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 4,
        OutputLineCount: 12,
        OutputSampleRateHz: 4_000_000.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0);
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec, converter),
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        decodeType: "vhs");
    pipeline.SyncRecovery.History.Restore(pipeline.SyncRecovery.History.Capture() with
    {
        PreviousFirstHSyncLocation = 1_800.5,
        PreviousFirstHSyncReadLocation = 0L,
        PreviousDetectedFirstField = true,
        PreviousHSyncDifference = -1.0
    });

    double[] equalizingOnly = new double[5_000];
    for (int pulse = 0; pulse < analyzer.NumPulses; pulse++)
    {
        PaintPulse(equalizingOnly, 100 + (pulse * 50), 5, -40.0);
    }

    TbcDecodedField field = pipeline.Decode(new RfDecodedSpan(
        1_000,
        equalizingOnly,
        equalizingOnly,
        equalizingOnly));
    AssertClose(1_000.6743055555555, field.LineLocations.Locations[0], 1e-12);

    var palSpec = spec with { System = "PAL", OutputLineCount = 313 };
    var palAnalyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0,
        numPulses: 5);
    var palPipeline = new TbcFieldDecodePipeline(
        palAnalyzer,
        new TbcFieldRenderer(palSpec, converter),
        converter,
        "PAL",
        TbcDropoutDetectionOptions.Disabled,
        decodeType: "vhs");
    palPipeline.SyncRecovery.History.Restore(palPipeline.SyncRecovery.History.Capture() with
    {
        PreviousFirstHSyncLocation = 900.0,
        PreviousFirstHSyncReadLocation = 1_000L,
        PreviousDetectedFirstField = false,
        PreviousHSyncDifference = -1.0
    });

    ClassifiedSyncPulse[] palPulses =
    [
        Sync(SyncPulseKind.HSync, 30_820),
        Sync(SyncPulseKind.HSync, 31_102),
        Sync(SyncPulseKind.HSync, 31_202),
        Sync(SyncPulseKind.HSync, 31_280, inOrder: false)
    ];
    TbcFieldSyncRecovery palSync = palPipeline.SyncRecovery;
    Line0Resolution palEstimate = TbcPreviousFieldSync.TryEstimateLine0(
        palSync.Geometry, palSync.History.Capture(),
        palPulses,
        2_000L,
        100.0,
        312,
        true)!;
    AssertClose(30_302.0, palEstimate.Location, 1e-12);
    AssertClose(31_102.0, palEstimate.FirstHSyncLocation, 1e-12);

    Line0Resolution sameReadLocationEstimate = TbcPreviousFieldSync.TryEstimateLine0(
        palSync.Geometry, palSync.History.Capture(),
        Array.Empty<ClassifiedSyncPulse>(),
        1_000L,
        100.0,
        312,
        true)!;
    AssertClose(31_300.0, sameReadLocationEstimate.Location, 1e-12);
}
}
