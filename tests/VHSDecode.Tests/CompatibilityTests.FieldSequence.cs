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
[Fact(DisplayName = "TBC field decode pipeline applies LD AGC")]
public void TbcFieldDecodePipelineAppliesLdAgc()
{
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 4,
        OutputLineCount: 20,
        OutputSampleRateHz: 14_318_180.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 1000.0,
        hzIre: 10.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0);
    var renderer = new TbcFieldRenderer(spec, converter);
    var agcOptions = new LaserDiscAgcOptions(
        ColorBurstEndUsec: 10.0,
        ActiveVideoStartUsec: 20.0,
        WhiteSlices: [new LaserDiscVitsLevelSlice(Line: 15, StartUsec: 12.0, LengthUsec: 8.0, Percentile: 50.0)]);
    var noAgcPipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        decodeLaserDiscVbi: true);
    var agcPipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        laserDiscAgcOptions: agcOptions,
        decodeLaserDiscVbi: true);

    double[] video = Enumerable.Repeat(1100.0, 2_400).ToArray();
    double[] lowPass = Enumerable.Repeat(1100.0, video.Length).ToArray();
    for (int line = 0; line < 23; line++)
    {
        int pulseLength = line is 3 or 4 ? 20 : 10;
        int pulseStart = 10 + (line * 100);
        PaintPulse(video, pulseStart, pulseLength, 700.0);
        PaintPulse(lowPass, pulseStart, pulseLength, 700.0);
    }

    for (int i = 0; i < 8; i++)
    {
        video[10 + (15 * 100) + 12 + i] = 2050.0;
    }

    var span = new RfDecodedSpan(0, [], video, video, VideoLowPass: lowPass);
    TbcDecodedField noAgc = noAgcPipeline.Decode(span);
    TbcFieldDecodeState beforeAgc = agcPipeline.CaptureState();
    TbcDecodedField agc = agcPipeline.Decode(span);

    AssertEqual<bool?>(true, agc.DetectedFirstField);
    AssertEqual(0, agc.DetectedFirstFieldConfidence);
    AssertTrue(agc.SyncConfidence > 80);
    AssertFalse(noAgc.LaserDiscAgcAdjusted);
    AssertTrue(agc.LaserDiscAgcAdjusted);
    AssertEqual((ushort)756, noAgc.Samples[1]);
    AssertEqual((ushort)677, agc.Samples[1]);
    AssertTrue(noAgc.MedianBurstIre.HasValue);
    AssertTrue(agc.MedianBurstIre.HasValue);
    AssertTrue(agc.OutputConverter is not null);
    AssertTrue(ReferenceEquals(agc.OutputConverter, agcPipeline.CaptureState().LaserDiscAgcConverter));
    agcPipeline.RestoreStateForRetry(beforeAgc);
    AssertTrue(ReferenceEquals(agc.OutputConverter, agcPipeline.CaptureState().LaserDiscAgcConverter));
    double noAgcMedianBurstIre = noAgc.MedianBurstIre
        ?? throw new InvalidOperationException("The non-AGC LD field did not report a burst level.");
    double agcMedianBurstIre = agc.MedianBurstIre
        ?? throw new InvalidOperationException("The AGC LD field did not report a burst level.");
    VideoOutputConverter agcOutputConverter = agc.OutputConverter
        ?? throw new InvalidOperationException("The AGC LD field did not retain its field-level converter.");
    AssertClose(
        noAgcMedianBurstIre * converter.HzIre / agcOutputConverter.HzIre,
        agcMedianBurstIre,
        1e-12);

    var diagnostics = new List<(string Level, string Message)>();
    var levels = new LaserDiscFieldLevels(
        new LaserDiscLineTiming(analyzer.SampleRateMHz, analyzer.NominalLineLength),
        renderer.FrameSpec, "NTSC", agcOptions, rfMetricOptions: null);
    double[] malformedVideo = Enumerable.Repeat(1100.0, 2_400).ToArray();
    double[] malformedLowPass = Enumerable.Repeat(1100.0, malformedVideo.Length).ToArray();
    for (int line = 0; line < 23; line++)
    {
        PaintPulse(malformedVideo, line * 100, 10, 950.0);
        PaintPulse(malformedLowPass, line * 100, 10, 950.0);
    }

    for (int i = 0; i < 8; i++)
    {
        malformedVideo[(15 * 100) + 12 + i] = 2050.0;
    }

    double[] agcLineLocations = Enumerable.Range(0, 24).Select(line => line * 100.0).ToArray();
    var (_, adjusted) = levels.ResolveAgcConverter(
        new RfDecodedSpan(
            0,
            [],
            malformedVideo,
            malformedVideo,
            VideoLowPass: malformedLowPass),
        agcLineLocations,
        isFirstField: true,
        initialSyncConfidence: 100,
        baseConverter: converter,
        previousConverter: null,
        fieldNumber: 0,
        diagnosticLogger: (level, message) => diagnostics.Add((level, message)));

    AssertFalse(adjusted);
    AssertEqual(1, diagnostics.Count);
    AssertEqual("WARNING", diagnostics[0].Level);
    AssertEqual(
        "At field #0, Auto-level detection malfunction "
            + "(vsync IRE computed at -15.79, nominal ~= -40), possible disk skipping",
        diagnostics[0].Message);
}

[Fact(DisplayName = "TBC field decode pipeline computes LD RF ratio")]
public void TbcFieldDecodePipelineComputesLdRfRatio()
{
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 100,
        OutputLineCount: 20,
        OutputSampleRateHz: 1_000_000.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 1_000.0,
        hzIre: 10.0,
        outputZero: 10_000,
        vsyncIre: -40.0,
        outputScale: 100.0);
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0);
    var metricOptions = new LaserDiscRfMetricOptions(
        WhiteSlices: [new LaserDiscVitsLevelSlice(Line: 15, StartUsec: 12.0, LengthUsec: 8.0, Percentile: 50.0)],
        BlackSlice: new LaserDiscVitsLevelSlice(Line: 16, StartUsec: 12.0, LengthUsec: 8.0, Percentile: 50.0),
        VideoWhiteDelaySamples: 0,
        VideoSyncDelaySamples: 0);
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec, converter),
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        laserDiscRfMetricOptions: metricOptions);

    double[] video = Enumerable.Repeat(1_000.0, 2_400).ToArray();
    for (int line = 0; line < 23; line++)
    {
        int pulseLength = line is 3 or 4 ? 20 : 10;
        PaintPulse(video, 10 + (line * 100), pulseLength, 600.0);
    }

    for (int i = 0; i < 30; i++)
    {
        video[10 + (15 * 100) + 5 + i] = 2_000.0;
    }

    double[] raw = new double[video.Length];
    double[] whitePattern = [-1.0, 0.0, 1.0, -1.0, 0.0, 1.0, -1.0, 0.0, 1.0];
    double[] blackPattern = whitePattern.Select(value => value * 2.0).ToArray();
    Array.Copy(whitePattern, 0, raw, 10 + (15 * 100) + 12, whitePattern.Length);
    Array.Copy(blackPattern, 0, raw, 10 + (16 * 100) + 12, blackPattern.Length);

    TbcDecodedField decoded = pipeline.Decode(new RfDecodedSpan(0, raw, video, video));
    AssertEqual<bool?>(true, decoded.DetectedFirstField);
    AssertClose(2.0, decoded.BlackToWhiteRfRatio ?? double.NaN, 0.0);
}

[Fact(DisplayName = "TBC field decode pipeline refines LD PAL pilot line locations")]
public void TbcFieldDecodePipelineRefinesLdPalPilotLineLocations()
{
    var spec = new TbcFrameSpec(
        "PAL",
        OutputLineLength: 4,
        OutputLineCount: 4,
        OutputSampleRateHz: 14_187_500.0,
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
    var renderer = new TbcFieldRenderer(spec, converter);
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "PAL",
        TbcDropoutDetectionOptions.Disabled,
        decodeLaserDiscVbi: true,
        laserDiscPilotRefineOptions: new LaserDiscPilotRefineOptions(PilotMHz: 0.125));

    double[] video = Enumerable.Repeat(0.0, 760).ToArray();
    for (int line = 0; line < 7; line++)
    {
        PaintPulse(video, 10 + (line * 100), 10, -40.0);
    }

    double[] pilot = new double[video.Length];
    for (int line = 0; line < 6; line++)
    {
        int start = 10 + (line * 100);
        if (line == 3)
        {
            pilot[start] = 1.0;
            pilot[start + 1] = 1.0;
            pilot[start + 2] = 1.0;
            pilot[start + 3] = 0.0;
            pilot[start + 4] = -1.0;
            pilot[start + 5] = -1.0;
        }
        else
        {
            pilot[start] = 1.0;
            pilot[start + 1] = 1.0;
            pilot[start + 2] = 0.0;
            pilot[start + 3] = -1.0;
            pilot[start + 4] = -1.0;
            pilot[start + 5] = -1.0;
        }
    }

    TbcDecodedField plain = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "PAL",
        TbcDropoutDetectionOptions.Disabled,
        decodeLaserDiscVbi: true).Decode(new RfDecodedSpan(0, [], video, video));
    TbcDecodedField refined = pipeline.Decode(new RfDecodedSpan(0, [], video, video, VideoPilot: pilot));

    int palLineOffset = refined.DetectedFirstField == false ? 3 : 2;
    AssertEqual(spec.OutputLineCount + palLineOffset + 10 + 3, refined.LineLocations.Locations.Length);
    AssertClose(310.0, plain.LineLocations.Locations[3], 1e-12);
    if (refined.LineLocations.Locations[3] <= plain.LineLocations.Locations[3] + 0.25)
    {
        throw new Exception($"Expected PAL pilot refinement to move line 3; plain={plain.LineLocations.Locations[3]}, refined={refined.LineLocations.Locations[3]}.");
    }

    var lineTiming = new LaserDiscLineTiming(analyzer.SampleRateMHz, analyzer.NominalLineLength);
    double boundaryLineRate = lineTiming.SamplesPerMicrosecond(
        [0.0, 100.0, 200.0, 300.0, 420.0, 500.0], line: 4, fieldLineBoundary: 4);
    AssertClose(1.2, boundaryLineRate, 1e-12);
}

[Fact(DisplayName = "LD line sample rate uses Release 4.0 rounded nominal line length")]
public void LaserDiscLineSampleRateUsesRelease40RoundedNominalLineLength()
{
    var lineTiming = new LaserDiscLineTiming(SampleRateMHz: 1.0, NominalLineLength: 100.4);
    double samplesPerUsec = lineTiming.SamplesPerMicrosecond(
        [0.0, 120.0, 240.0], line: 0, fieldLineBoundary: 2);

    AssertClose(1.2, samplesPerUsec, 1e-12);
}

[Fact(DisplayName = "TBC field decode determines PAL eight-field burst phase transactionally")]
public void TbcFieldDecodeDeterminesPalBurstPhaseTransactionally()
{
    const double fscMHz = 4.43361875;
    const double sampleRateHz = 40_000_000.0;
    const int lineSamples = 2_560;
    const int lineCount = 326;
    var spec = new TbcFrameSpec(
        "PAL",
        OutputLineLength: 1_135,
        OutputLineCount: 313,
        OutputSampleRateHz: fscMHz * 4_000_000.0,
        ColourBurstStart: 98,
        ColourBurstEnd: 138,
        ActiveVideoStart: 185,
        ActiveVideoEnd: 1_107);
    var converter = new VideoOutputConverter(
        ire0: 10_000.0,
        hzIre: 100.0,
        outputZero: 256,
        vsyncIre: -42.857142857142854,
        outputScale: 1.0);
    var analyzer = new SyncAnalyzer(
        sampleRateHz,
        linePeriodUs: 64.0,
        hsyncPulseUs: 4.7,
        equalizingPulseUs: 2.35,
        vsyncPulseUs: 27.3,
        numPulses: 5);
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec, converter),
        converter,
        "PAL",
        TbcDropoutDetectionOptions.Disabled,
        decodeType: "cvbs",
        decodeVbiData: true);
    var locations = new LineLocationResult(
        Enumerable.Range(0, lineCount)
            .Select(line => (line * (double)lineSamples) - 0.46964792488)
            .ToArray(),
        new bool[lineCount]);

    static RfDecodedSpan BuildBurstSpan(int regularLineOrigin, double fsc)
    {
        double[] video = Enumerable.Repeat(10_000.0, lineCount * lineSamples).ToArray();
        double[] burst = new double[video.Length];
        for (int line = 0; line < lineCount; line++)
        {
            int phaseIndex = ((line - regularLineOrigin) % 4 + 4) % 4;
            double phase = phaseIndex * Math.PI / 2.0;
            int lineStart = line * lineSamples;
            const int burstStart = 224;
            const int burstEnd = 314;
            for (int offset = burstStart; offset < burstEnd; offset++)
            {
                double value = 900.0 * Math.Sin(
                    (Math.Tau * fsc * (offset - burstStart) / 40.0) + phase);
                video[lineStart + offset] += value;
                burst[lineStart + offset] = value;
            }
        }

        return new RfDecodedSpan(0, [], video, video, VideoBurst: burst);
    }

    RfDecodedSpan firstSpan = BuildBurstSpan(regularLineOrigin: 8, fscMHz);
    RfDecodedSpan secondSpan = BuildBurstSpan(regularLineOrigin: 9, fscMHz);
    int? Analyze(RfDecodedSpan span, bool firstField)
        => pipeline.DetermineLaserDiscPalFieldPhase(span, locations, firstField, medianBurstIre: 9.0, converter);

    AssertEqual<int?>(7, Analyze(firstSpan, firstField: true));
    TbcFieldDecodeState afterFirst = pipeline.CaptureState();
    AssertEqual<int?>(2, Analyze(secondSpan, firstField: false));
    TbcFieldDecodeState afterSecond = pipeline.CaptureState();
    AssertEqual<int?>(2, afterSecond.PreviousLaserDiscPalFieldPhaseId);
    AssertEqual(4, afterSecond.PreviousLaserDiscPalPhaseAdjustments!.Count);

    pipeline.RestoreStateForRetry(afterFirst);
    AssertEqual<int?>(2, Analyze(secondSpan, firstField: false));
    RfDecodedSpan missingPhase = secondSpan with { VideoBurst = new double[secondSpan.Video.Length] };
    AssertEqual<int?>(3, Analyze(missingPhase, firstField: true));
}

[Fact(DisplayName = "TBC field decode pipeline refines LD NTSC burst line locations")]
public void TbcFieldDecodePipelineRefinesLdNtscBurstLineLocations()
{
    const double fscMHz = 0.4;
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 4,
        OutputLineCount: 20,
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
    var renderer = new TbcFieldRenderer(spec, converter);
    TbcFieldDecodePipeline CreatePipeline() => new(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        decodeLaserDiscVbi: true,
        laserDiscNtscBurstRefineOptions: new LaserDiscNtscBurstRefineOptions(FscMHz: fscMHz));

    double[] video = Enumerable.Repeat(0.0, 2_400).ToArray();
    for (int line = 0; line < 23; line++)
    {
        int pulseLength = line is 3 or 4 ? 20 : 10;
        PaintPulse(video, 10 + (line * 100), pulseLength, -40.0);
    }

    double[] burst = new double[video.Length];
    for (int line = 0; line < 22; line++)
    {
        if (line is 3 or 4)
        {
            continue;
        }

        int lineStart = 10 + (line * 100);
        for (int offset = 45; offset < 80; offset++)
        {
            int index = lineStart + offset;
            if (index < burst.Length)
            {
                burst[index] = 5.0 * Math.Sin(Math.Tau * ((fscMHz * offset) + 0.17));
            }
        }
    }

    TbcDecodedField plain = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled).Decode(new RfDecodedSpan(0, [], video, video));
    TbcDecodedField preBurst = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        decodeLaserDiscVbi: true).Decode(new RfDecodedSpan(0, [], video, video));
    TbcDecodedField shiftOnly = CreatePipeline().Decode(new RfDecodedSpan(
        0,
        [],
        video,
        video,
        VideoBurst: new double[video.Length]));
    TbcDecodedField refined = CreatePipeline().Decode(new RfDecodedSpan(0, [], video, video, VideoBurst: burst));

    AssertEqual(spec.OutputLineCount + 10, refined.LineLocations.Locations.Length);
    AssertClose(1210.0, plain.LineLocations.Locations[12], 1e-12);
    double expectedFscPhaseShift = ((117.25 / 360.0) / fscMHz) * analyzer.SampleRateMHz;
    AssertClose(
        plain.LineLocations.Locations[12] - expectedFscPhaseShift,
        shiftOnly.LineLocations.Locations[12],
        1e-12);
    AssertTrue(Math.Abs(refined.LineLocations.Locations[12] - plain.LineLocations.Locations[12]) > 0.05);
    AssertClose(preBurst.MedianBurstIre!.Value, refined.MedianBurstIre!.Value, 1e-12);
    AssertEqual<bool?>(true, refined.DetectedFirstField);
    AssertEqual(0, refined.DetectedFirstFieldConfidence);
    AssertEqual<int?>(1, refined.FieldPhaseId);
    var probeLocations = new LineLocationResult([10.0, 20.0], [false, false]);
    LineLocationResult shiftedProbe = LaserDiscNtscBurstRefiner.ShiftFscPhase(
        probeLocations, fscMHz, analyzer.SampleRateMHz);
    AssertSequence(
        [10.0 - expectedFscPhaseShift, 20.0 - expectedFscPhaseShift],
        shiftedProbe.Locations);
}

[Fact(DisplayName = "LD NTSC burst search matches Release 4.0 zero-crossing limit")]
public void LaserDiscNtscBurstSearchMatchesRelease40ZeroCrossingLimit()
{
    const double fscMHz = 0.25;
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
        hzIre: 1_000.0,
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
        decodeLaserDiscVbi: true,
        laserDiscNtscBurstRefineOptions: new LaserDiscNtscBurstRefineOptions(fscMHz));

    var burst = new double[300];
    for (int offset = 0; offset < 28; offset++)
    {
        burst[84 + offset] = offset switch
        {
            0 => -10.0,
            >= 20 and <= 24 => 3.0,
            _ => -1.0
        };
    }

    double[] video = burst.ToArray();
    bool found = pipeline.BurstAnalyzer.TryComputeLine(
        video,
        burst,
        [0.0, 100.0, 200.0],
        line: 0,
        previousPhaseAdjustment: 0.125,
        fieldLineBoundary: 2,
        fscMHz,
        converter.HzIre,
        out bool rising,
        out double phaseAdjustment);

    AssertTrue(found);
    AssertFalse(rising);
    AssertClose(0.125, phaseAdjustment, 0.0);
}

[Fact(DisplayName = "TBC field decode pipeline emits chroma samples")]
public void TbcFieldDecodePipelineEmitsChromaSamples()
{
    var spec = new TbcFrameSpec(
        "PAL",
        OutputLineLength: 20,
        OutputLineCount: 40,
        OutputSampleRateHz: 4_000_000.0,
        ColourBurstStart: 5,
        ColourBurstEnd: 10,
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
    var chromaOptions = new VhsChromaFieldOptions(
        ColorSystem: "PAL",
        OutputLineLength: spec.OutputLineLength,
        OutputLineCount: spec.OutputLineCount,
        OutputSampleRateHz: spec.OutputSampleRateHz,
        FscMHz: 1.0,
        ColorUnderCarrierHz: 0.0,
        BurstStart: 5,
        BurstEnd: 10,
        BurstAbsRef: 10.0,
        ChromaRotation: null,
        DisableComb: true,
        DisablePhaseCorrection: true,
        EnableColorKiller: false,
        DetectChromaTrackPhase: false);
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec, converter),
        converter,
        "PAL",
        TbcDropoutDetectionOptions.Disabled,
        chromaFieldOptions: chromaOptions);

    double[] video = Enumerable.Repeat(0.0, 4_500).ToArray();
    for (int line = 0; line < 43; line++)
    {
        PaintPulse(video, 10 + (line * 100), 10, -40.0);
    }

    double[] chroma = BuildRawChromaCarrier(
        video.Length,
        firstLineStart: 10,
        lineLength: 100,
        lineCount: 43,
        outputLineLength: spec.OutputLineLength,
        fscMHz: chromaOptions.FscMHz,
        outputSampleRateHz: spec.OutputSampleRateHz);
    TbcDecodedField decoded = pipeline.Decode(new RfDecodedSpan(0, [], video, video, Chroma: chroma));

    AssertTrue(decoded.ChromaBurstSamples is not null);
    AssertTrue(decoded.ChromaSamples is not null);
    AssertEqual(spec.FieldSampleCount, decoded.ChromaSamples!.Length);
    int line16 = 16 * spec.OutputLineLength;
    AssertEqual(32746, decoded.ChromaSamples[line16]);
    AssertEqual(32746, decoded.ChromaSamples[line16 + 2]);
}

[Theory(DisplayName = "NTSC multi-field parallel sequence chroma matches retained storage bit-exactly")]
[InlineData(false)]
[InlineData(true)]
public void NtscSequenceCompactChromaMatchesRetainedStorageBitExactly(
    bool useCurrentProcessing)
{
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 20,
        OutputLineCount: 40,
        OutputSampleRateHz: 4_000_000.0,
        ColourBurstStart: 5,
        ColourBurstEnd: 10,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var chromaOptions = new VhsChromaFieldOptions(
        ColorSystem: "NTSC",
        OutputLineLength: spec.OutputLineLength,
        OutputLineCount: spec.OutputLineCount,
        OutputSampleRateHz: spec.OutputSampleRateHz,
        FscMHz: 1.0,
        ColorUnderCarrierHz: 0.0,
        BurstStart: 5,
        BurstEnd: 10,
        BurstAbsRef: 10.0,
        ChromaRotation: null,
        DisableComb: false,
        DisablePhaseCorrection: true,
        EnableColorKiller: false,
        DetectChromaTrackPhase: false)
    {
        UseCurrentChromaProcessing = useCurrentProcessing
    };

    TbcFieldDecodePipeline CreatePipeline(int workerThreads)
    {
        var analyzer = new SyncAnalyzer(
            sampleRateHz: 1_000_000.0,
            linePeriodUs: 100.0,
            hsyncPulseUs: 10.0,
            equalizingPulseUs: 5.0,
            vsyncPulseUs: 20.0,
            numPulses: 6);
        return new TbcFieldDecodePipeline(
            analyzer,
            new TbcFieldRenderer(spec, converter, workerThreads: workerThreads),
            converter,
            "NTSC",
            TbcDropoutDetectionOptions.Disabled,
            chromaFieldOptions: chromaOptions with { WorkerThreads = workerThreads },
            decodeType: "vhs",
            workerThreads: workerThreads,
            dspBackend: useCurrentProcessing ? DspBackend.IppFast : DspBackend.Exact);
    }

    double[] video = Enumerable.Repeat(0.0, 6_500).ToArray();
    PaintPulse(video, 10, 10, -40.0);
    PaintPulse(video, 110, 10, -40.0);
    PaintTestVBlank(video, line0: 210, isFirstField: true, system: "NTSC");
    for (int line = 11; line <= 60; line++)
    {
        PaintPulse(video, 210 + (line * 100), 10, -40.0);
    }

    double[] firstChroma = BuildRawChromaCarrier(
        video.Length,
        firstLineStart: 210,
        lineLength: 100,
        lineCount: 61,
        outputLineLength: spec.OutputLineLength,
        fscMHz: chromaOptions.FscMHz,
        outputSampleRateHz: spec.OutputSampleRateHz);
    double[] secondChroma = firstChroma.ToArray();
    for (int sample = 3_200; sample < secondChroma.Length; sample++)
    {
        secondChroma[sample] *= -0.75;
    }

    double[] firstChromaSnapshot = firstChroma.ToArray();
    double[] secondChromaSnapshot = secondChroma.ToArray();
    var firstSpan = new RfDecodedSpan(
        0,
        video,
        video,
        video,
        VideoLowPass: video,
        Chroma: firstChroma);
    var secondSpan = firstSpan with
    {
        StartSample = video.Length,
        Chroma = secondChroma
    };
    TbcFieldDecodePipeline compactPipeline = CreatePipeline(workerThreads: 4);
    TbcFieldDecodePipeline retainedPipeline = CreatePipeline(workerThreads: 1);
    TbcFieldDecodePipeline pooledPipeline = CreatePipeline(workerThreads: 4);
    TbcFieldDecodePipeline wavefrontPipeline = CreatePipeline(workerThreads: 4);

    TbcDecodedField compactFirst = compactPipeline.DecodeVhsForSequence(
        firstSpan,
        fieldNumber: 0,
        retainChromaBurstSamples: false);
    TbcDecodedField retainedFirst = retainedPipeline.DecodeVhsForSequence(
        firstSpan,
        fieldNumber: 0,
        retainChromaBurstSamples: true);
    TbcDecodedField pooledFirst = pooledPipeline.DecodeVhsForSequence(
        firstSpan,
        fieldNumber: 0,
        retainChromaBurstSamples: false,
        usePooledOutputBuffers: true);
    Assert.NotNull(retainedFirst.ChromaBurstSamples);
    double[] retainedFirstBurstSnapshot = retainedFirst.ChromaBurstSamples.ToArray();
    ushort[] compactFirstOutputSnapshot = compactFirst.ChromaSamples!.ToArray();

    TbcDecodedField compactSecond = compactPipeline.DecodeVhsForSequence(
        secondSpan,
        fieldNumber: 1,
        retainChromaBurstSamples: false);
    TbcDecodedField retainedSecond = retainedPipeline.DecodeVhsForSequence(
        secondSpan,
        fieldNumber: 1,
        retainChromaBurstSamples: true);
    TbcDecodedField pooledSecond = pooledPipeline.DecodeVhsForSequence(
        secondSpan,
        fieldNumber: 1,
        retainChromaBurstSamples: false,
        usePooledOutputBuffers: true);
    using PendingVhsField pendingWavefrontFirst =
        wavefrontPipeline.BeginDecodeVhsForSequence(firstSpan, fieldNumber: 0);
    using PendingVhsField pendingWavefrontSecond =
        wavefrontPipeline.BeginDecodeVhsForSequence(secondSpan, fieldNumber: 1);
    TbcDecodedField wavefrontFirst = pendingWavefrontFirst.Complete();
    TbcDecodedField wavefrontSecond = pendingWavefrontSecond.Complete();

    try
    {
        Assert.Null(compactFirst.ChromaBurstSamples);
        Assert.Null(compactSecond.ChromaBurstSamples);
        Assert.NotNull(retainedSecond.ChromaBurstSamples);
        Assert.NotSame(retainedFirst.ChromaBurstSamples, retainedSecond.ChromaBurstSamples);
        Assert.Equal<double>(retainedFirstBurstSnapshot, retainedFirst.ChromaBurstSamples);
        Assert.Equal<ushort>(compactFirstOutputSnapshot, compactFirst.ChromaSamples);
        Assert.Equal<double>(firstChromaSnapshot, firstChroma);
        Assert.Equal<double>(secondChromaSnapshot, secondChroma);
        Assert.False(firstChroma.SequenceEqual(secondChroma));
        Assert.Equal<ushort>(retainedFirst.Samples, compactFirst.Samples);
        Assert.Equal<ushort>(retainedFirst.ChromaSamples!, compactFirst.ChromaSamples);
        Assert.Equal(retainedFirst.FieldPhaseId, compactFirst.FieldPhaseId);
        Assert.Equal(retainedFirst.BurstStartLine, compactFirst.BurstStartLine);
        Assert.Equal<ushort>(retainedSecond.Samples, compactSecond.Samples);
        Assert.Equal<ushort>(retainedSecond.ChromaSamples!, compactSecond.ChromaSamples!);
        Assert.Equal(retainedSecond.FieldPhaseId, compactSecond.FieldPhaseId);
        Assert.Equal(retainedSecond.BurstStartLine, compactSecond.BurstStartLine);
        Assert.NotNull(pooledFirst.OutputBufferLease);
        Assert.NotNull(pooledSecond.OutputBufferLease);
        Assert.Same(pooledFirst.OutputBufferLease.Luma, pooledFirst.Samples);
        Assert.Same(pooledFirst.OutputBufferLease.Chroma, pooledFirst.ChromaSamples);
        Assert.Same(pooledSecond.OutputBufferLease.Luma, pooledSecond.Samples);
        Assert.Same(pooledSecond.OutputBufferLease.Chroma, pooledSecond.ChromaSamples);
        Assert.Equal<ushort>(compactFirst.Samples, pooledFirst.Samples);
        Assert.Equal<ushort>(compactFirst.ChromaSamples!, pooledFirst.ChromaSamples!);
        Assert.Equal<ushort>(compactSecond.Samples, pooledSecond.Samples);
        Assert.Equal<ushort>(compactSecond.ChromaSamples!, pooledSecond.ChromaSamples!);
        Assert.NotSame(wavefrontFirst.Samples, wavefrontSecond.Samples);
        Assert.NotSame(wavefrontFirst.ChromaSamples, wavefrontSecond.ChromaSamples);
        Assert.Equal<ushort>(retainedFirst.Samples, wavefrontFirst.Samples);
        Assert.Equal<ushort>(retainedFirst.ChromaSamples!, wavefrontFirst.ChromaSamples!);
        Assert.Equal(retainedFirst.FieldPhaseId, wavefrontFirst.FieldPhaseId);
        Assert.Equal(retainedFirst.BurstStartLine, wavefrontFirst.BurstStartLine);
        Assert.Equal<ushort>(retainedSecond.Samples, wavefrontSecond.Samples);
        Assert.Equal<ushort>(retainedSecond.ChromaSamples!, wavefrontSecond.ChromaSamples!);
        Assert.Equal(retainedSecond.FieldPhaseId, wavefrontSecond.FieldPhaseId);
        Assert.Equal(retainedSecond.BurstStartLine, wavefrontSecond.BurstStartLine);
        Assert.Equal(wavefrontFirst.NextFieldOffsetSamples, pendingWavefrontFirst.NextFieldOffsetSamples);
        Assert.Equal(wavefrontSecond.NextFieldOffsetSamples, pendingWavefrontSecond.NextFieldOffsetSamples);
    }
    finally
    {
        pooledFirst.ReleaseOutputBuffers();
        pooledSecond.ReleaseOutputBuffers();
        wavefrontFirst.ReleaseOutputBuffers();
        wavefrontSecond.ReleaseOutputBuffers();
    }
}

[Theory(DisplayName = "TBC field decode pipeline applies analyzed VHS track phase to luma")]
[InlineData(0, 0, 456, 0, 656)]
[InlineData(1, 0, 456, 0, 656)]
public void TbcFieldDecodePipelineAppliesAnalyzedVhsTrackPhaseToLuma(
    int initialTrackPhase,
    int firstNextTrackPhase,
    ushort firstExpectedSample,
    int secondNextTrackPhase,
    ushort secondExpectedSample)
{
    var spec = new TbcFrameSpec(
        "PAL",
        OutputLineLength: 20,
        OutputLineCount: 40,
        OutputSampleRateHz: 4_000_000.0,
        ColourBurstStart: 5,
        ColourBurstEnd: 10,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var chromaOptions = new VhsChromaFieldOptions(
        ColorSystem: "PAL",
        OutputLineLength: spec.OutputLineLength,
        OutputLineCount: spec.OutputLineCount,
        OutputSampleRateHz: spec.OutputSampleRateHz,
        FscMHz: 1.0,
        ColorUnderCarrierHz: 0.0,
        BurstStart: 5,
        BurstEnd: 10,
        BurstAbsRef: 10.0,
        ChromaRotation: [0, 3],
        DisableComb: true,
        DisablePhaseCorrection: true,
        EnableColorKiller: false,
        DetectChromaTrackPhase: false)
    {
        DisableBurstHsync = true,
        InitialChromaRotationIndex = initialTrackPhase
    };

    TbcFieldDecodePipeline CreatePipeline(int workerThreads)
    {
        var analyzer = new SyncAnalyzer(
            sampleRateHz: 1_000_000.0,
            linePeriodUs: 100.0,
            hsyncPulseUs: 10.0,
            equalizingPulseUs: 5.0,
            vsyncPulseUs: 20.0,
            numPulses: 5);
        var renderer = new TbcFieldRenderer(
            spec,
            converter,
            trackPhaseIre0Offset: new TrackPhaseIre0OffsetOptions(
                initialTrackPhase,
                Offset0Hz: 20.0,
                Offset1Hz: 0.0),
            workerThreads: workerThreads);
        return new TbcFieldDecodePipeline(
            analyzer,
            renderer,
            converter,
            "PAL",
            TbcDropoutDetectionOptions.Disabled,
            chromaFieldOptions: chromaOptions with { WorkerThreads = workerThreads },
            decodeType: "vhs");
    }

    TbcFieldDecodePipeline serialPipeline = CreatePipeline(workerThreads: 1);
    TbcFieldDecodePipeline pipeline = CreatePipeline(workerThreads: 4);
    TbcFieldDecodePipeline sequencePipeline = CreatePipeline(workerThreads: 4);
    TbcFieldDecodePipeline retainedSequencePipeline = CreatePipeline(workerThreads: 4);

    double[] video = Enumerable.Repeat(0.0, 6_500).ToArray();
    PaintPulse(video, 10, 10, -40.0);
    PaintPulse(video, 110, 10, -40.0);
    PaintTestVBlank(video, line0: 210, isFirstField: true, system: "PAL");
    for (int line = 11; line <= 60; line++)
    {
        PaintPulse(video, 210 + (line * 100), 10, -40.0);
    }

    double[] chroma = BuildRawChromaCarrier(
        video.Length,
        firstLineStart: 210,
        lineLength: 100,
        lineCount: 61,
        outputLineLength: spec.OutputLineLength,
        fscMHz: chromaOptions.FscMHz,
        outputSampleRateHz: spec.OutputSampleRateHz);
    var firstSpan = new RfDecodedSpan(0, video, video, video, VideoLowPass: video, Chroma: chroma);
    var secondSpan = firstSpan with { StartSample = video.Length };
    int stableLumaSample = (16 * spec.OutputLineLength) + 5;

    TbcDecodedField serialFirst = serialPipeline.Decode(firstSpan, fieldNumber: 0);
    TbcDecodedField serialSecond = serialPipeline.Decode(secondSpan, fieldNumber: 1);
    TbcDecodedField sequenceFirst =
        sequencePipeline.DecodeVhsForSequence(
            firstSpan,
            fieldNumber: 0,
            retainChromaBurstSamples: false);
    TbcDecodedField sequenceSecond =
        sequencePipeline.DecodeVhsForSequence(
            secondSpan,
            fieldNumber: 1,
            retainChromaBurstSamples: false);
    TbcDecodedField retainedSequenceFirst =
        retainedSequencePipeline.DecodeVhsForSequence(
            firstSpan,
            fieldNumber: 0,
            retainChromaBurstSamples: true);
    TbcDecodedField retainedSequenceSecond =
        retainedSequencePipeline.DecodeVhsForSequence(
            secondSpan,
            fieldNumber: 1,
            retainChromaBurstSamples: true);
    TbcDecodedField first = pipeline.Decode(firstSpan, fieldNumber: 0);
    AssertEqual<int?>(firstNextTrackPhase, pipeline.CaptureState().Chroma.ChromaRotationIndex);
    AssertEqual(firstExpectedSample, first.Samples[stableLumaSample]);

    TbcDecodedField second = pipeline.Decode(secondSpan, fieldNumber: 1);
    AssertEqual<int?>(secondNextTrackPhase, pipeline.CaptureState().Chroma.ChromaRotationIndex);
    AssertEqual(secondExpectedSample, second.Samples[stableLumaSample]);
    Assert.Equal<ushort>(serialFirst.Samples, first.Samples);
    Assert.Equal<ushort>(serialFirst.ChromaSamples!, first.ChromaSamples!);
    Assert.Equal<ushort>(serialSecond.Samples, second.Samples);
    Assert.Equal<ushort>(serialSecond.ChromaSamples!, second.ChromaSamples!);
    Assert.NotNull(serialFirst.ChromaBurstSamples);
    Assert.NotNull(serialSecond.ChromaBurstSamples);
    Assert.NotSame(serialFirst.ChromaBurstSamples, serialSecond.ChromaBurstSamples);
    Assert.Null(sequenceFirst.ChromaBurstSamples);
    Assert.Null(sequenceSecond.ChromaBurstSamples);
    Assert.NotNull(retainedSequenceFirst.ChromaBurstSamples);
    Assert.NotNull(retainedSequenceSecond.ChromaBurstSamples);
    Assert.NotSame(
        retainedSequenceFirst.ChromaBurstSamples,
        retainedSequenceSecond.ChromaBurstSamples);
    Assert.Equal<double>(
        serialFirst.ChromaBurstSamples!,
        retainedSequenceFirst.ChromaBurstSamples!);
    Assert.Equal<double>(
        serialSecond.ChromaBurstSamples!,
        retainedSequenceSecond.ChromaBurstSamples!);
    Assert.Equal<ushort>(serialFirst.Samples, sequenceFirst.Samples);
    Assert.Equal<ushort>(serialFirst.ChromaSamples!, sequenceFirst.ChromaSamples!);
    Assert.Equal<ushort>(serialSecond.Samples, sequenceSecond.Samples);
    Assert.Equal<ushort>(serialSecond.ChromaSamples!, sequenceSecond.ChromaSamples!);
    Assert.Equal<ushort>(serialFirst.Samples, retainedSequenceFirst.Samples);
    Assert.Equal<ushort>(
        serialFirst.ChromaSamples!,
        retainedSequenceFirst.ChromaSamples!);
    Assert.Equal<ushort>(serialSecond.Samples, retainedSequenceSecond.Samples);
    Assert.Equal<ushort>(
        serialSecond.ChromaSamples!,
        retainedSequenceSecond.ChromaSamples!);
}

static double[] BuildOutputChromaCarrier(int lineLength, int lineCount, double fscMHz, double outputSampleRateHz)
{
    var chroma = new double[checked(lineLength * lineCount)];
    double cyclesPerSample = fscMHz / (outputSampleRateHz / 1_000_000.0);
    for (int line = 0; line < lineCount; line++)
    {
        int lineStart = line * lineLength;
        for (int sample = 0; sample < lineLength; sample++)
        {
            chroma[lineStart + sample] = Math.Cos(Math.Tau * cyclesPerSample * sample);
        }
    }

    return chroma;
}

static double[] BuildRawChromaCarrier(
    int sampleCount,
    int firstLineStart,
    int lineLength,
    int lineCount,
    int outputLineLength,
    double fscMHz,
    double outputSampleRateHz)
{
    var chroma = new double[sampleCount];
    double cyclesPerOutputSample = fscMHz / (outputSampleRateHz / 1_000_000.0);
    for (int line = 0; line < lineCount; line++)
    {
        int start = firstLineStart + (line * lineLength);
        int end = Math.Min(sampleCount, start + lineLength);
        for (int sample = Math.Max(0, start); sample < end; sample++)
        {
            double outputSample = (sample - start) * (double)outputLineLength / lineLength;
            chroma[sample] = Math.Cos(Math.Tau * cyclesPerOutputSample * outputSample);
        }
    }

    return chroma;
}

[Fact(DisplayName = "TBC field decode pipeline downscales LD analog audio")]
public void TbcFieldDecodePipelineDownscalesLdAnalogAudio()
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
    var pipeline = new TbcFieldDecodePipeline(
        new SyncAnalyzer(
            sampleRateHz: 1_000_000.0,
            linePeriodUs: 100.0,
            hsyncPulseUs: 10.0,
            equalizingPulseUs: 5.0,
            vsyncPulseUs: 20.0),
        new TbcFieldRenderer(spec, converter),
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        analogAudioOptions: new LaserDiscAnalogAudioOutputOptions(
            LinePeriodUs: 100.0,
            LineCount: 2,
            OutputFrequency: 10_000.0,
            LeftCarrierHz: 1_000.0,
            RightCarrierHz: 2_000.0));

    double[] video = Enumerable.Repeat(0.0, 360).ToArray();
    PaintPulse(video, 10, 10, -40.0);
    PaintPulse(video, 110, 10, -40.0);
    PaintPulse(video, 210, 10, -40.0);
    double leftOffset = -371_081.0 * 1000.0 / 32767.0;
    double rightOffset = 371_081.0 * 500.0 / 32767.0;
    double[] left = Enumerable.Repeat(1_000.0 + leftOffset, 40).ToArray();
    double[] right = Enumerable.Repeat(2_000.0 + rightOffset, 40).ToArray();
    var span = new RfDecodedSpan(
        StartSample: 0,
        Input: [],
        Video: video,
        DemodRaw: video,
        AnalogAudio: new LaserDiscAnalogAudioBlock(left, right, DecimationFactor: 10));

    TbcDecodedField decoded = pipeline.Decode(span);
    AssertTrue(decoded.AudioPcm is not null);
    AssertEqual(4, decoded.AudioPcm!.Length);
    AssertEqual((short)1000, decoded.AudioPcm[0]);
    AssertEqual((short)-500, decoded.AudioPcm[1]);

    var paritySpec = spec with { OutputLineCount = 12 };
    var parityPipeline = new TbcFieldDecodePipeline(
        new SyncAnalyzer(
            sampleRateHz: 1_000_000.0,
            linePeriodUs: 100.0,
            hsyncPulseUs: 10.0,
            equalizingPulseUs: 5.0,
            vsyncPulseUs: 20.0,
            numPulses: 6),
        new TbcFieldRenderer(paritySpec, converter),
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        analogAudioOptions: new LaserDiscAnalogAudioOutputOptions(
            LinePeriodUs: 100.0,
            LineCount: 12,
            OutputFrequency: 10_000.0,
            LeftCarrierHz: 1_000.0,
            RightCarrierHz: 2_000.0));
    double[] secondFieldVideo = Enumerable.Repeat(0.0, 3_000).ToArray();
    PaintPulse(secondFieldVideo, 10, 10, -40.0);
    PaintPulse(secondFieldVideo, 110, 10, -40.0);
    PaintTestVBlank(secondFieldVideo, line0: 210, isFirstField: false, system: "NTSC");
    foreach (int line in Enumerable.Range(0, 14))
    {
        PaintPulse(secondFieldVideo, 1_210 + (line * 100), 10, -40.0);
    }

    double[] parityLeft = Enumerable.Repeat(1_000.0, 300).ToArray();
    double[] parityRight = Enumerable.Repeat(2_000.0, 300).ToArray();
    TbcDecodedField secondAudioField = parityPipeline.Decode(new RfDecodedSpan(
        StartSample: 0,
        Input: [],
        Video: secondFieldVideo,
        DemodRaw: secondFieldVideo,
        Efm: Enumerable.Range(0, secondFieldVideo.Length).Select(value => (short)value).ToArray(),
        AnalogAudio: new LaserDiscAnalogAudioBlock(parityLeft, parityRight, DecimationFactor: 10)));
    AssertEqual<bool?>(false, secondAudioField.DetectedFirstField);
    AssertEqual(22, secondAudioField.AudioPcm!.Length);
    int secondEfmStart = (int)secondAudioField.LineLocations.Locations[1];
    int secondEfmEnd = (int)secondAudioField.LineLocations.Locations[12];
    AssertEqual(secondEfmEnd - secondEfmStart, secondAudioField.Efm!.Length);
    AssertEqual((short)(secondEfmEnd - 1), secondAudioField.Efm[^1]);
}

[Fact(DisplayName = "LD analog audio timing matches upstream field alignment")]
public void LaserDiscAnalogAudioTimingMatchesUpstreamFieldAlignment()
{
    long skippedFieldNumber = LaserDiscAnalogAudioTiming.EstimateFieldNumber(
        previousFieldNumber: 0,
        previousReadLocation: 1_000,
        currentReadLocation: 11_000,
        sampleRateHz: 1_000_000.0,
        framesPerSecond: 100.0);
    AssertEqual(2L, skippedFieldNumber);

    long tieToEven = LaserDiscAnalogAudioTiming.EstimateFieldNumber(
        previousFieldNumber: 0,
        previousReadLocation: 1_000,
        currentReadLocation: 3_500,
        sampleRateHz: 1_000_000.0,
        framesPerSecond: 100.0);
    AssertEqual(0L, tieToEven);

    double secondFieldOffset = LaserDiscAnalogAudioTiming.ComputeTimeOffset(
        fieldNumber: 1,
        isFirstField: false,
        firstFieldLines: 12,
        secondFieldLines: 11,
        linePeriodUs: 100.0,
        outputFrequency: 44_100.0);
    AssertClose(0.08 / 44_100.0, secondFieldOffset, 1e-15);

    double nextFirstFieldOffset = LaserDiscAnalogAudioTiming.ComputeTimeOffset(
        fieldNumber: 2,
        isFirstField: true,
        firstFieldLines: 12,
        secondFieldLines: 11,
        linePeriodUs: 100.0,
        outputFrequency: 44_100.0);
    AssertClose(-0.43 / 44_100.0, nextFirstFieldOffset, 1e-15);
    AssertClose(0.0, LaserDiscAnalogAudioTiming.ComputeTimeOffset(
        fieldNumber: 3,
        isFirstField: false,
        firstFieldLines: 12,
        secondFieldLines: 11,
        linePeriodUs: 100.0,
        outputFrequency: 10_000.0), 1e-15);
}

[Fact(DisplayName = "TBC field decode pipeline builds LD RF TBC")]
public void TbcFieldDecodePipelineBuildsLdRfTbc()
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
        rfTbcOptions: new LaserDiscRfTbcOptions(WriteRfTbc: true, VideoWhiteOffsetSamples: 5));

    double[] video = Enumerable.Repeat(0.0, 700).ToArray();
    PaintPulse(video, 10, 10, -40.0);
    PaintPulse(video, 110, 10, -40.0);
    PaintPulse(video, 210, 10, -40.0);
    double[] input = Enumerable.Range(0, video.Length).Select(value => (double)value).ToArray();

    TbcDecodedField decoded = pipeline.Decode(new RfDecodedSpan(0, input, video, video));
    AssertTrue(decoded.RfTbc is not null);
    AssertEqual(200, decoded.RfTbc!.Length);
    AssertEqual((short)5, decoded.RfTbc[0]);
    AssertEqual((short)104, decoded.RfTbc[99]);
    AssertEqual((short)105, decoded.RfTbc[100]);

    var payload = new LaserDiscFieldPayloadBuilder(
        analyzer.SampleRateHz, analyzer.NominalLineLength, isNtsc: true, [2, 2],
        analogAudioOptions: null,
        rfTbcOptions: new LaserDiscRfTbcOptions(WriteRfTbc: true, VideoWhiteOffsetSamples: 5));
    short[] nominalLength = payload.BuildRfTbc(input, [10.0, 130.0, 250.0], fieldLineCount: 2)!;
    AssertEqual(200, nominalLength.Length);
    AssertEqual((short)5, nominalLength[0]);
    AssertEqual((short)124, nominalLength[99]);
    AssertEqual((short)125, nominalLength[100]);

    TbcDecodedField fractionalDelay = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec, converter),
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        rfTbcOptions: new LaserDiscRfTbcOptions(WriteRfTbc: true, VideoWhiteOffsetSamples: 5.5))
        .Decode(new RfDecodedSpan(0, input, video, video));
    AssertEqual((short)4, fractionalDelay.RfTbc![0]);

    var palPipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec with { System = "PAL" }, converter),
        converter,
        "PAL",
        TbcDropoutDetectionOptions.Disabled,
        rfTbcOptions: new LaserDiscRfTbcOptions(WriteRfTbc: true, VideoWhiteOffsetSamples: 0));
    TbcDecodedField palDecoded = palPipeline.Decode(new RfDecodedSpan(0, input, video, video));
    AssertEqual(100, palDecoded.RfTbc!.Length);
    AssertEqual((short)160, palDecoded.RfTbc![0]);

    double[] overflowingInput = Enumerable.Repeat(40_000.0, video.Length).ToArray();
    TbcDecodedField wrapped = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec, converter),
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        rfTbcOptions: new LaserDiscRfTbcOptions(WriteRfTbc: true, VideoWhiteOffsetSamples: 0))
        .Decode(new RfDecodedSpan(0, overflowingInput, video, video));
    AssertEqual(unchecked((short)40_000), wrapped.RfTbc![0]);
}

[Fact(DisplayName = "TBC field decode pipeline detects demod-level dropouts")]
public void TbcFieldDecodePipelineDetectsDemodLevelDropouts()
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
        hsyncPulseUs: 15.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 25.0);
    TbcFieldDecodePipeline CreateLaserDiscPipeline(int rfHighPassOffset = 0) => new(
        analyzer,
        renderer,
        converter,
        "NTSC",
        new TbcDropoutDetectionOptions(
            Enabled: true,
            ThresholdFraction: 0.18,
            AbsoluteThreshold: null,
            Hysteresis: 2.0,
            Mode: TbcDropoutDetectionMode.LaserDiscDemod),
        rfHighPassOffset);

    double[] baseVideo = Enumerable.Repeat(0.0, 1_400).ToArray();
    PaintPulse(baseVideo, 10, 15, -40.0);
    PaintPulse(baseVideo, 110, 15, -40.0);
    PaintPulse(baseVideo, 210, 15, -40.0);

    double[] syncDipVideo = baseVideo.ToArray();
    for (int i = 112; i < 124; i++)
    {
        syncDipVideo[i] = -70.0;
    }

    TbcDecodedField syncDipDecoded = CreateLaserDiscPipeline().Decode(
        new RfDecodedSpan(0, [], syncDipVideo, new double[syncDipVideo.Length]));
    AssertEqual(0, syncDipDecoded.Dropouts!.Count);

    double[] activeLowVideo = baseVideo.ToArray();
    for (int i = 1_050; i < 1_066; i++)
    {
        activeLowVideo[i] = -60.0;
    }

    TbcDecodedField activeLowDecoded = CreateLaserDiscPipeline().Decode(
        new RfDecodedSpan(0, [], activeLowVideo, new double[activeLowVideo.Length]));
    AssertEqual(1, activeLowDecoded.Dropouts!.Count);
    AssertIntSequence([10], activeLowDecoded.Dropouts.FieldLine);
    AssertIntSequence([1], activeLowDecoded.Dropouts.StartX);
    AssertIntSequence([2], activeLowDecoded.Dropouts.EndX);

    double[] rawDemod = new double[baseVideo.Length];
    for (int i = 1_050; i < 1_066; i++)
    {
        rawDemod[i] = 600_000.0;
    }

    TbcDecodedField rawDemodDecoded = CreateLaserDiscPipeline().Decode(
        new RfDecodedSpan(0, [], baseVideo, rawDemod));
    AssertEqual(1, rawDemodDecoded.Dropouts!.Count);
    AssertIntSequence([10], rawDemodDecoded.Dropouts.FieldLine);
    AssertIntSequence([1], rawDemodDecoded.Dropouts.StartX);
    AssertIntSequence([2], rawDemodDecoded.Dropouts.EndX);

    double[] videoLowPass = baseVideo.ToArray();
    for (int i = 1_050; i < 1_066; i++)
    {
        videoLowPass[i] = 120.0;
    }

    TbcDecodedField lowPassDecoded = CreateLaserDiscPipeline().Decode(new RfDecodedSpan(
        0,
        [],
        baseVideo,
        new double[baseVideo.Length],
        VideoLowPass: videoLowPass));
    AssertEqual(1, lowPassDecoded.Dropouts!.Count);
    AssertIntSequence([10], lowPassDecoded.Dropouts.FieldLine);
    AssertIntSequence([1], lowPassDecoded.Dropouts.StartX);
    AssertIntSequence([2], lowPassDecoded.Dropouts.EndX);

    double[] rfHighPass = new double[baseVideo.Length];
    for (int i = 1_050; i < 1_066; i++)
    {
        rfHighPass[i] = 100.0;
    }

    TbcDecodedField rfHighPassDecoded = CreateLaserDiscPipeline().Decode(new RfDecodedSpan(
        0,
        [],
        baseVideo,
        new double[baseVideo.Length],
        RfHighPass: rfHighPass));
    AssertEqual(1, rfHighPassDecoded.Dropouts!.Count);
    AssertIntSequence([10], rfHighPassDecoded.Dropouts.FieldLine);
    AssertIntSequence([1], rfHighPassDecoded.Dropouts.StartX);
    AssertIntSequence([2], rfHighPassDecoded.Dropouts.EndX);

    TbcFieldDecodePipeline offsetPipeline = CreateLaserDiscPipeline(rfHighPassOffset: 5);
    double[] shiftedRfHighPass = new double[baseVideo.Length];
    for (int i = 1_045; i < 1_061; i++)
    {
        shiftedRfHighPass[i] = 100.0;
    }

    TbcDecodedField shiftedRfHighPassDecoded = offsetPipeline.Decode(new RfDecodedSpan(
        0,
        [],
        baseVideo,
        new double[baseVideo.Length],
        RfHighPass: shiftedRfHighPass));
    AssertEqual(1, shiftedRfHighPassDecoded.Dropouts!.Count);
    AssertIntSequence([10], shiftedRfHighPassDecoded.Dropouts.FieldLine);
    AssertIntSequence([1], shiftedRfHighPassDecoded.Dropouts.StartX);
    AssertIntSequence([2], shiftedRfHighPassDecoded.Dropouts.EndX);

    double[] lowEnvelope = Enumerable.Repeat(10.0, baseVideo.Length).ToArray();
    for (int i = 1_050; i < 1_066; i++)
    {
        lowEnvelope[i] = 0.0;
    }

    TbcDecodedField ldIgnoresEnvelope = CreateLaserDiscPipeline().Decode(new RfDecodedSpan(
        0,
        [],
        baseVideo,
        new double[baseVideo.Length],
        Envelope: lowEnvelope));
    AssertEqual(0, ldIgnoresEnvelope.Dropouts!.Count);

    var tapePipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        new TbcDropoutDetectionOptions(
            Enabled: true,
            ThresholdFraction: 0.18,
            AbsoluteThreshold: null,
            Hysteresis: 2.0,
            Mode: TbcDropoutDetectionMode.TapeEnvelope));
    TbcDecodedField tapeIgnoresDemod = tapePipeline.Decode(new RfDecodedSpan(
        0,
        [],
        baseVideo,
        rawDemod,
        Envelope: Enumerable.Repeat(10.0, baseVideo.Length).ToArray()));
    AssertEqual(0, tapeIgnoresDemod.Dropouts!.Count);

    double[] nanDemod = Enumerable.Repeat(double.NaN, baseVideo.Length).ToArray();
    double[] nanRfHighPass = Enumerable.Repeat(double.NaN, baseVideo.Length).ToArray();
    double[] nanLowPass = baseVideo.ToArray();
    for (int i = 1_050; i < 1_066; i++)
    {
        nanLowPass[i] = double.NaN;
    }

    TbcDecodedField ldKeepsNumpyNanComparisonSemantics = CreateLaserDiscPipeline().Decode(new RfDecodedSpan(
        0,
        [],
        baseVideo,
        nanDemod,
        VideoLowPass: nanLowPass,
        RfHighPass: nanRfHighPass));
    AssertEqual(0, ldKeepsNumpyNanComparisonSemantics.Dropouts!.Count);
}

[Fact(DisplayName = "TBC first-field engine writes output artifacts")]
public void TbcFirstFieldEngineWritesOutputArtifacts()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string inputPath = Path.Combine(tempDirectory, "input.u8");
        string outputBase = Path.Combine(tempDirectory, "capture");
        File.WriteAllBytes(inputPath, []);
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--pal", "--level_adjust", "0.25", inputPath, outputBase]));

        ushort[] samples = new ushort[session.TbcFrameSpec.FieldSampleCount];
        samples[0] = 0x1234;
        samples[^1] = 0xABCD;
        (int whiteLine, double whiteStart, double whiteLength) = FirstVitsSlice(session.Parameters.SysParams, "LD_VITS_whitelocs");
        ushort whiteOutput = session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(100.0));
        PaintTbcMetricSlice(samples, session, whiteLine, whiteStart, whiteLength, i => (ushort)(whiteOutput + (i % 2 == 0 ? -8 : 8)));
        (int blackLine, double blackStart, double blackLength) = FirstVitsSlice(session.Parameters.SysParams, "blacksnr_slice");
        ushort blackOutput = session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(0.0));
        PaintTbcMetricSlice(samples, session, blackLine, blackStart, blackLength, i => (ushort)(blackOutput + (i % 2 == 0 ? -6 : 6)));
        TbcDecodedField field = BuildSyntheticTbcField(startSample: 42, samples: samples, rawPulseCount: 7, classifiedPulseCount: 6)
            with { SyncConfidence = 45 };

        var engine = new TbcFirstFieldDecodeEngine();
        TbcFirstFieldDecodeResult result = engine.WriteDecodedField(session, field);

        AssertTrue(result.Success);
        AssertEqual(outputBase + ".tbc", result.Paths!.TbcPath);
        AssertEqual(outputBase + ".tbc.json", result.Paths.JsonPath);
        AssertEqual(outputBase + "_chroma.tbc", result.Paths.ChromaPath);
        AssertFalse(File.Exists(result.Paths.ChromaPath!));
        string compactJson = File.ReadAllText(result.Paths.JsonPath);
        AssertTrue(compactJson.StartsWith("{\"pcmAudioParameters\":", StringComparison.Ordinal));
        AssertFalse(compactJson.Contains(Environment.NewLine + " ", StringComparison.Ordinal));
        AssertTrue(compactJson.Contains("\"sampleRate\":0", StringComparison.Ordinal));
        AssertTrue(compactJson.Contains("\"diskLoc\":0.0", StringComparison.Ordinal));
        AssertTrue(compactJson.Contains(
            "\"fields\":[{\"isFirstField\":true,\"detectedFirstField\":true,\"isDuplicateField\":false,\"burstStartLine\":0,\"syncConf\":45,\"seqNo\":1",
            StringComparison.Ordinal));
        AssertEqual(samples.Length * 2L, new FileInfo(result.Paths.TbcPath).Length);
        byte[] bytes = File.ReadAllBytes(result.Paths.TbcPath);
        AssertEqual((byte)0x34, bytes[0]);
        AssertEqual((byte)0x12, bytes[1]);
        AssertEqual((byte)0xCD, bytes[^2]);
        AssertEqual((byte)0xAB, bytes[^1]);

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(result.Paths.JsonPath));
        JsonElement root = document.RootElement;
        JsonElement pcmAudio = root.GetProperty("pcmAudioParameters");
        AssertEqual(16, JsonInt(pcmAudio, "bits"));
        AssertTrue(pcmAudio.GetProperty("isLittleEndian").GetBoolean());
        AssertTrue(pcmAudio.GetProperty("isSigned").GetBoolean());
        AssertClose(0.0, JsonDouble(pcmAudio, "sampleRate"), 1e-12);
        JsonElement video = root.GetProperty("videoParameters");
        AssertEqual(1, JsonInt(video, "numberOfSequentialFields"));
        AssertEqual(DecodeVersionInfo.Version, video.GetProperty("version").GetString());
        AssertFalse(string.IsNullOrWhiteSpace(video.GetProperty("osInfo").GetString()));
        AssertEqual("vhs_decode", video.GetProperty("gitBranch").GetString());
        AssertEqual("g4315520", video.GetProperty("gitCommit").GetString());
        AssertEqual("PAL", video.GetProperty("system").GetString());
        AssertFalse(video.TryGetProperty("decoder", out _));
        AssertEqual("VHS", video.GetProperty("tapeFormat").GetString());
        AssertEqual(session.TbcFrameSpec.OutputLineLength, JsonInt(video, "fieldWidth"));
        AssertEqual(session.TbcFrameSpec.OutputLineCount, JsonInt(video, "fieldHeight"));
        AssertClose(session.TbcFrameSpec.OutputSampleRateHz, JsonDouble(video, "sampleRate"), 1e-6);
        AssertEqual(0.0, session.BlackIre);
        double unadjustedBlack = session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(session.BlackIre));
        double unadjustedWhite = session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(100.0));
        double unadjustedBlanking = session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(0.0));
        AssertClose(0.25, session.LevelAdjust, 1e-12);
        AssertClose(unadjustedBlack * 0.75, JsonDouble(video, "black16bIre"), 1e-6);
        AssertClose(unadjustedWhite * 1.25, JsonDouble(video, "white16bIre"), 1e-6);
        AssertClose(unadjustedBlanking, JsonDouble(video, "blanking16bIre"), 1e-6);

        JsonElement fieldInfo = root.GetProperty("fields")[0];
        AssertEqual(42, JsonInt(fieldInfo, "fileLoc"));
        AssertEqual(45, JsonInt(fieldInfo, "syncConf"));
        AssertEqual(0, JsonInt(fieldInfo, "burstStartLine"));
        AssertClose(0.0, JsonDouble(fieldInfo, "diskLoc"), 1e-12);
        AssertEqual(1, JsonInt(fieldInfo, "fieldPhaseID"));
        JsonElement vitsMetrics = fieldInfo.GetProperty("vitsMetrics");
        AssertEqual(JsonValueKind.Object, vitsMetrics.ValueKind);
        AssertTrue(JsonDouble(vitsMetrics, "wSNR") > 0.0);
        AssertTrue(JsonDouble(vitsMetrics, "bPSNR") > 0.0);
        double quantizedBlackPsnr = JsonDouble(vitsMetrics, "bPSNR");
        var rawMetricSamples = Enumerable.Repeat(3_600_000.0, samples.Length).ToArray();
        PaintTbcMetricSlice(
            rawMetricSamples,
            session,
            blackLine,
            blackStart,
            blackLength,
            i => i % 2 == 0 ? 2_600_000.0 : 4_600_000.0);
        string rawMetricJsonPath = Path.Combine(tempDirectory, "raw-metrics.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            session,
            [field with
            {
                OutputPayload = new TbcOutputPayload(
                    TbcOutputWriter.ToLittleEndianFloat32Bytes(rawMetricSamples),
                    TbcOutputSampleFormat.Float32)
            }],
            rawMetricJsonPath);
        using JsonDocument rawMetricDocument = JsonDocument.Parse(File.ReadAllText(rawMetricJsonPath));
        double rawBlackPsnr = JsonDouble(
            rawMetricDocument.RootElement.GetProperty("fields")[0].GetProperty("vitsMetrics"),
            "bPSNR");
        AssertTrue(rawBlackPsnr < quantizedBlackPsnr);
        AssertFalse(fieldInfo.TryGetProperty("rawPulseCount", out _));
        AssertFalse(fieldInfo.TryGetProperty("classifiedPulseCount", out _));
        AssertFalse(fieldInfo.TryGetProperty("meanLineLength", out _));
        AssertFalse(fieldInfo.TryGetProperty("syncThresholdHz", out _));

        double framesPerSecond = session.Parameters.SysParams.GetProperty("FPS").GetDouble();
        long upstreamFieldSamples = ((long)(session.DecodeSampleRateHz / (framesPerSecond * 2.0))) + 1;
        string longLocationJsonPath = Path.Combine(tempDirectory, "long-location.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            session,
            [BuildSyntheticTbcField(
                startSample: upstreamFieldSamples * 100,
                samples: Array.Empty<ushort>())],
            longLocationJsonPath);
        using JsonDocument longLocationDocument = JsonDocument.Parse(File.ReadAllText(longLocationJsonPath));
        AssertClose(
            100.0,
            JsonDouble(longLocationDocument.RootElement.GetProperty("fields")[0], "diskLoc"),
            1e-12);

        TbcOutputPaths explicitTbc = TbcFirstFieldDecodeEngine.BuildOutputPaths(Path.Combine(tempDirectory, "explicit.tbc"));
        AssertEqual(Path.Combine(tempDirectory, "explicit.tbc.tbc"), explicitTbc.TbcPath);
        AssertEqual(Path.Combine(tempDirectory, "explicit.tbc.tbc.json"), explicitTbc.JsonPath);
        AssertEqual(Path.Combine(tempDirectory, "explicit.tbc_chroma.tbc"), explicitTbc.ChromaPath);

        DecodeSession oldRawChromaSession = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--orc",
            "input.u8",
            Path.Combine(tempDirectory, "oldraw")
        ]));
        TbcOutputPaths oldRawChroma = TbcFirstFieldDecodeEngine.BuildOutputPaths(oldRawChromaSession);
        AssertEqual(Path.Combine(tempDirectory, "oldraw.tbcy"), oldRawChroma.TbcPath);
        AssertEqual(Path.Combine(tempDirectory, "oldraw.tbc.json"), oldRawChroma.JsonPath);
        AssertEqual(Path.Combine(tempDirectory, "oldraw.tbcc"), oldRawChroma.ChromaPath);
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC first-field engine writes raw float payloads")]
public void TbcFirstFieldEngineWritesRawFloatPayloads()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "capture");
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--export_raw_tbc",
            "input.u8",
            outputBase
        ]));

        ushort[] samples = new ushort[session.TbcFrameSpec.FieldSampleCount];
        double[] raw = new double[session.TbcFrameSpec.FieldSampleCount];
        raw[0] = 1.5;
        raw[^1] = -2.25;
        TbcDecodedField field = BuildSyntheticTbcField(startSample: 42, samples: samples)
            with
            {
                OutputPayload = new TbcOutputPayload(
                    TbcOutputWriter.ToLittleEndianFloat32Bytes(raw),
                    TbcOutputSampleFormat.Float32)
            };

        var engine = new TbcFirstFieldDecodeEngine();
        TbcFirstFieldDecodeResult result = engine.WriteDecodedField(session, field);

        AssertTrue(result.Success);
        AssertEqual(samples.Length * 4L, new FileInfo(result.Paths!.TbcPath).Length);
        double[] written = ReadFloat32Samples(File.ReadAllBytes(result.Paths.TbcPath));
        AssertClose(1.5, written[0], 1e-12);
        AssertClose(-2.25, written[^1], 1e-12);

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(result.Paths.JsonPath));
        JsonElement video = document.RootElement.GetProperty("videoParameters");
        AssertClose((float)session.VideoOutput.IreToHz(session.BlackIre) * 0.9, JsonDouble(video, "black16bIre"), 1e-6);
        AssertClose((float)session.VideoOutput.IreToHz(100.0) * 1.1, JsonDouble(video, "white16bIre"), 1e-6);
        AssertClose((float)session.VideoOutput.IreToHz(0.0), JsonDouble(video, "blanking16bIre"), 1e-6);
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine writes multiple fields")]
public void TbcFieldSequenceEngineWritesMultipleFields()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string inputPath = Path.Combine(tempDirectory, "input.u8");
        string outputBase = Path.Combine(tempDirectory, "capture.tbc");
        File.WriteAllBytes(inputPath, []);
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--pal", inputPath, outputBase]));

        ushort[] firstSamples = new ushort[session.TbcFrameSpec.FieldSampleCount];
        ushort[] secondSamples = new ushort[session.TbcFrameSpec.FieldSampleCount];
        ushort[] firstChroma = new ushort[session.TbcFrameSpec.FieldSampleCount];
        ushort[] secondChroma = new ushort[session.TbcFrameSpec.FieldSampleCount];
        firstSamples[0] = 0x1111;
        secondSamples[0] = 0x2222;
        firstChroma[0] = 0x3333;
        secondChroma[0] = 0x4444;
        TbcDecodedField first = BuildSyntheticTbcField(
            startSample: 0,
            samples: firstSamples,
            lineLocations: BuildLineLocationsForAdvance(session, 300.0),
            rawPulseCount: 3,
            classifiedPulseCount: 3)
            with
            {
                ChromaSamples = firstChroma
            };
        TbcDecodedField second = BuildSyntheticTbcField(startSample: 360, samples: secondSamples, rawPulseCount: 4, classifiedPulseCount: 4)
            with
            {
                ChromaSamples = secondChroma,
                BurstStartLine = 12
            };
        second = second with { DetectedFirstField = false, DetectedFirstFieldConfidence = 100 };

        var engine = new TbcFieldSequenceDecodeEngine();
        TbcFieldSequenceDecodeResult result = engine.WriteDecodedFields(session, [first, second]);

        AssertTrue(result.Success);
        AssertEqual(outputBase + ".tbc", result.Paths!.TbcPath);
        AssertEqual(outputBase + ".tbc.json", result.Paths.JsonPath);
        AssertEqual(outputBase + "_chroma.tbc", result.Paths.ChromaPath);
        AssertEqual(outputBase + ".tbc.db", result.Paths.DbPath);
        AssertFalse(File.Exists(result.Paths.DbPath!));
        AssertEqual(2, result.Fields.Count);
        AssertEqual(session.TbcFrameSpec.FieldSampleCount * 4L, new FileInfo(result.Paths.TbcPath).Length);
        byte[] bytes = File.ReadAllBytes(result.Paths.TbcPath);
        AssertEqual((byte)0x11, bytes[0]);
        AssertEqual((byte)0x11, bytes[1]);
        AssertEqual((byte)0x22, bytes[session.TbcFrameSpec.FieldSampleCount * 2]);
        AssertEqual((byte)0x22, bytes[(session.TbcFrameSpec.FieldSampleCount * 2) + 1]);
        byte[] chromaBytes = File.ReadAllBytes(result.Paths.ChromaPath!);
        AssertEqual(session.TbcFrameSpec.FieldSampleCount * 4L, chromaBytes.Length);
        AssertEqual((byte)0x33, chromaBytes[0]);
        AssertEqual((byte)0x33, chromaBytes[1]);
        AssertEqual((byte)0x44, chromaBytes[session.TbcFrameSpec.FieldSampleCount * 2]);
        AssertEqual((byte)0x44, chromaBytes[(session.TbcFrameSpec.FieldSampleCount * 2) + 1]);

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(result.Paths.JsonPath));
        JsonElement fields = document.RootElement.GetProperty("fields");
        AssertEqual(2, fields.GetArrayLength());
        AssertEqual(1, JsonInt(fields[0], "seqNo"));
        AssertTrue(fields[0].GetProperty("isFirstField").GetBoolean());
        AssertEqual(2, JsonInt(fields[1], "seqNo"));
        AssertEqual(1, JsonInt(fields[0], "fieldPhaseID"));
        AssertEqual(1, JsonInt(fields[1], "fieldPhaseID"));
        AssertEqual(0, JsonInt(fields[0], "burstStartLine"));
        AssertEqual(12, JsonInt(fields[1], "burstStartLine"));
        AssertFalse(fields[1].GetProperty("isFirstField").GetBoolean());
        AssertFalse(fields[1].GetProperty("detectedFirstField").GetBoolean());
        AssertFalse(fields[1].GetProperty("isDuplicateField").GetBoolean());
        AssertFalse(fields[1].TryGetProperty("decodeFaults", out _));
        AssertEqual(100, JsonInt(fields[1], "syncConf"));
        AssertEqual(360, JsonInt(fields[1], "fileLoc"));

        AssertEqual(300L, TbcFieldSequenceDecodeEngine.EstimateNextFieldStart(session, first));
        TbcFieldSequenceDecodeResult empty = engine.WriteDecodedFields(session, []);
        AssertTrue(empty.Success);
        AssertEqual(0, empty.WrittenFieldCount);
        AssertEqual(0L, new FileInfo(empty.Paths!.TbcPath).Length);
        AssertEqual(0L, new FileInfo(empty.Paths.ChromaPath!).Length);
        AssertFalse(File.Exists(empty.Paths.JsonPath));
        AssertEqual("{", File.ReadAllText(empty.Paths.JsonPath + ".tmp"));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine accepts stdin streams")]
public void TbcFieldSequenceEngineAcceptsStdinStreams()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "stdin-capture");
        using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--no_resample",
            "-",
            outputBase
        ]));
        var engine = new TbcFieldSequenceDecodeEngine(readField: (_, _, _, _, _) => null);
        using var input = new MemoryStream([1, 2, 3, 4]);

        TbcFieldSequenceDecodeResult result = engine.TryDecodeAndWrite(session, input);

        AssertTrue(result.Success);
        AssertEqual(0, result.WrittenFieldCount);
        AssertEqual(0L, new FileInfo(outputBase + ".tbc").Length);
        AssertEqual(0L, new FileInfo(outputBase + "_chroma.tbc").Length);
        AssertFalse(File.Exists(outputBase + ".tbc.json"));
        AssertEqual("{", File.ReadAllText(outputBase + ".tbc.json.tmp"));
        AssertTrue(input.CanRead);
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine performs VHS terminal lookahead")]
public void TbcFieldSequenceEnginePerformsVhsTerminalLookahead()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "lookahead");
        using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--length",
            "2",
            "input.u8",
            outputBase
        ]));
        var statusOutput = new StringWriter();
        session.RuntimeReporter = new DecodeRuntimeReporter(
            statusOutput,
            new StringWriter(),
            () => 0.0);
        DecodeSessionLogWriter.Write(session);

        int reads = 0;
        int diskChecks = 0;
        var begins = new List<long>();
        TbcDecodedField? ReadField(DecodeSession activeSession, Stream _, long begin, int __, int ___)
        {
            reads++;
            begins.Add(begin);
            DecodeSessionLogWriter.Append(activeSession, "DEBUG", $"decode marker {reads}");
            activeSession.TbcFieldDecoder.DiagnosticLogger?.Invoke(
                "DEBUG",
                $"field diagnostic {reads}");
            activeSession.TbcRenderer.DiagnosticLogger?.Invoke(
                "DEBUG",
                $"render diagnostic {reads}");
            if (reads == 5)
            {
                DecodeSessionLogWriter.Append(activeSession, "DEBUG", "terminal lookahead marker");
            }

            return BuildSyntheticTbcField(
                    begin,
                    new ushort[activeSession.TbcFrameSpec.FieldSampleCount],
                    detectedFirstField: (reads & 1) != 0)
                with
                {
                    NextFieldOffsetSamples = 100.0,
                    DiskLocation = reads - 1,
                    ChromaSamples = new ushort[activeSession.TbcFrameSpec.FieldSampleCount]
                };
        }

        var diskGuard = new VhsDiskSpaceGuard(
            _ =>
            {
                diskChecks++;
                return long.MaxValue;
            },
            _ => throw new Exception("The disk guard should not wait when space is available."));
        TbcFieldSequenceDecodeResult result = new TbcFieldSequenceDecodeEngine(
            readField: ReadField,
            vhsDiskSpaceGuard: diskGuard).TryDecodeAndWrite(session, Stream.Null);

        if (!result.Success)
        {
            throw new Exception(result.Message);
        }
        AssertEqual(4, result.WrittenFieldCount);
        AssertEqual(5, reads);
        AssertEqual(4, diskChecks);
        AssertTrue(begins.SequenceEqual([0L, 100L, 200L, 300L, 400L]));
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(result.Paths!.JsonPath));
        AssertEqual(4, document.RootElement.GetProperty("fields").GetArrayLength());

        string log = File.ReadAllText(outputBase + ".log");
        int lookaheadIndex = log.IndexOf("terminal lookahead marker", StringComparison.Ordinal);
        int firstStatusIndex = log.IndexOf("File Frame 0: VHS ", StringComparison.Ordinal);
        int secondStatusIndex = log.IndexOf("File Frame 1: VHS ", StringComparison.Ordinal);
        int firstDecodeIndex = log.IndexOf("decode marker 1", StringComparison.Ordinal);
        int firstFieldDiagnosticIndex = log.IndexOf("field diagnostic 1", StringComparison.Ordinal);
        int secondDecodeIndex = log.IndexOf("decode marker 2", StringComparison.Ordinal);
        int secondFieldDiagnosticIndex = log.IndexOf("field diagnostic 2", StringComparison.Ordinal);
        int firstRenderIndex = log.IndexOf("render diagnostic 1", StringComparison.Ordinal);
        int thirdDecodeIndex = log.IndexOf("decode marker 3", StringComparison.Ordinal);
        int thirdFieldDiagnosticIndex = log.IndexOf("field diagnostic 3", StringComparison.Ordinal);
        int secondRenderIndex = log.IndexOf("render diagnostic 2", StringComparison.Ordinal);
        int fourthDecodeIndex = log.IndexOf("decode marker 4", StringComparison.Ordinal);
        int fourthFieldDiagnosticIndex = log.IndexOf("field diagnostic 4", StringComparison.Ordinal);
        int thirdRenderIndex = log.IndexOf("render diagnostic 3", StringComparison.Ordinal);
        int fifthDecodeIndex = log.IndexOf("decode marker 5", StringComparison.Ordinal);
        int fifthFieldDiagnosticIndex = log.IndexOf("field diagnostic 5", StringComparison.Ordinal);
        int fourthRenderIndex = log.IndexOf("render diagnostic 4", StringComparison.Ordinal);
        AssertTrue(lookaheadIndex >= 0);
        AssertTrue(firstDecodeIndex < firstFieldDiagnosticIndex);
        AssertTrue(firstFieldDiagnosticIndex < secondDecodeIndex);
        AssertTrue(secondDecodeIndex < secondFieldDiagnosticIndex);
        AssertTrue(secondFieldDiagnosticIndex < firstRenderIndex);
        AssertTrue(firstRenderIndex < thirdDecodeIndex);
        AssertTrue(thirdDecodeIndex < thirdFieldDiagnosticIndex);
        AssertTrue(thirdFieldDiagnosticIndex < secondRenderIndex);
        AssertTrue(secondRenderIndex < firstStatusIndex);
        AssertTrue(firstStatusIndex < fourthDecodeIndex);
        AssertTrue(fourthDecodeIndex < fourthFieldDiagnosticIndex);
        AssertTrue(fourthFieldDiagnosticIndex < thirdRenderIndex);
        AssertTrue(thirdRenderIndex < fifthDecodeIndex);
        AssertTrue(fifthDecodeIndex < lookaheadIndex);
        AssertTrue(lookaheadIndex < fifthFieldDiagnosticIndex);
        AssertTrue(fifthFieldDiagnosticIndex < fourthRenderIndex);
        AssertTrue(fourthRenderIndex < secondStatusIndex);
        Assert.DoesNotContain("render diagnostic 5", log, StringComparison.Ordinal);
        string firstStatus = "File Frame 0: VHS ";
        string secondStatus = "File Frame 1: VHS ";
        AssertEqual(
            firstStatus + new string(' ', 80 - firstStatus.Length) + '\r'
                + secondStatus + new string(' ', 80 - secondStatus.Length) + '\r',
            statusOutput.ToString());
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "VHS frame status skips field-order recovery fields")]
public void VhsFrameStatusSkipsFieldOrderRecoveryFields()
{
    string tempDirectory = Path.Combine(
        Path.GetTempPath(),
        "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "vhs-status-recovery");
        using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--length",
            "2",
            "input.u8",
            outputBase
        ]));
        var statusOutput = new StringWriter();
        session.RuntimeReporter = new DecodeRuntimeReporter(
            statusOutput,
            new StringWriter(),
            () => 0.0);
        bool[] detectedFirstFields = [true, false, false, true, false, true];

        TbcDecodedField? ReadField(
            DecodeSession activeSession,
            Stream _,
            long begin,
            int __,
            int fieldNumber)
        {
            if (fieldNumber >= detectedFirstFields.Length)
            {
                return null;
            }

            activeSession.TbcRenderer.DiagnosticLogger?.Invoke(
                "DEBUG",
                $"render diagnostic {fieldNumber}");
            return BuildSyntheticTbcField(
                    begin,
                    new ushort[activeSession.TbcFrameSpec.FieldSampleCount],
                    detectedFirstField: detectedFirstFields[fieldNumber])
                with
                {
                    NextFieldOffsetSamples = 100.0,
                    DiskLocation = fieldNumber,
                    ChromaSamples = new ushort[activeSession.TbcFrameSpec.FieldSampleCount]
                };
        }

        TbcFieldSequenceDecodeResult result = new TbcFieldSequenceDecodeEngine(
            readField: ReadField).TryDecodeAndWrite(session, Stream.Null);

        if (!result.Success)
        {
            throw new Exception(result.Message);
        }

        AssertEqual(4, result.WrittenFieldCount);
        string status = statusOutput.ToString();
        AssertContains(status, "File Frame 0: VHS ");
        Assert.DoesNotContain("File Frame 1: VHS ", status, StringComparison.Ordinal);
        AssertContains(status, "File Frame 2: VHS ");
        AssertEqual(2, status.Split("File Frame ", StringSplitOptions.None).Length - 1);
        string log = File.ReadAllText(outputBase + ".log");
        int renderIndex = log.IndexOf("render diagnostic 2", StringComparison.Ordinal);
        int recoveryIndex = log.IndexOf(
            "Possibly skipped field (Two fields with same isFirstField in a row), dropping the last field to compensate...",
            StringComparison.Ordinal);
        AssertTrue(renderIndex >= 0);
        AssertTrue(renderIndex < recoveryIndex);
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "VHS recovered field diagnostics precede pending frame status")]
public void VhsRecoveredFieldDiagnosticsPrecedePendingFrameStatus()
{
    string tempDirectory = Path.Combine(
        Path.GetTempPath(),
        "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "vhs-status-read-recovery");
        using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--length",
            "2",
            "input.u8",
            outputBase
        ]));
        session.RuntimeReporter = new DecodeRuntimeReporter(
            new StringWriter(),
            new StringWriter(),
            () => 0.0);
        DecodeSessionLogWriter.Write(session);

        int reads = 0;
        TbcDecodedField? ReadField(
            DecodeSession activeSession,
            Stream _,
            long begin,
            int __,
            int ___)
        {
            reads++;
            activeSession.TbcRenderer.DiagnosticLogger?.Invoke(
                "DEBUG",
                $"render diagnostic {reads}");
            if (reads == 3)
            {
                throw new TbcFieldDecodeRecoveryException(
                    TbcFieldDecodeRecoveryKind.NoFirstHSync,
                    suggestedOffsetSamples: 100,
                    "synthetic field recovery");
            }

            return BuildSyntheticTbcField(
                    begin,
                    new ushort[activeSession.TbcFrameSpec.FieldSampleCount],
                    detectedFirstField: reads is 1 or 4 or 6)
                with
                {
                    NextFieldOffsetSamples = 100.0,
                    DiskLocation = reads - 1,
                    ChromaSamples = new ushort[activeSession.TbcFrameSpec.FieldSampleCount]
                };
        }

        TbcFieldSequenceDecodeResult result = new TbcFieldSequenceDecodeEngine(
            readField: ReadField).TryDecodeAndWrite(session, Stream.Null);

        if (!result.Success)
        {
            throw new Exception(result.Message);
        }

        AssertEqual(4, result.WrittenFieldCount);
        AssertEqual(6, reads);
        string log = File.ReadAllText(outputBase + ".log");
        int previousRenderIndex = log.IndexOf("render diagnostic 2", StringComparison.Ordinal);
        int pendingStatusIndex = log.IndexOf("File Frame 0: VHS ", StringComparison.Ordinal);
        int failedRenderIndex = log.IndexOf("render diagnostic 3", StringComparison.Ordinal);
        int recoveryIndex = log.IndexOf(
            "Unable to determine start of field - dropping field",
            StringComparison.Ordinal);
        AssertTrue(failedRenderIndex >= 0);
        AssertTrue(failedRenderIndex < recoveryIndex);
        AssertTrue(recoveryIndex < previousRenderIndex);
        AssertTrue(previousRenderIndex < pendingStatusIndex);
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine emits LD frame status")]
public void TbcFieldSequenceEngineEmitsLdFrameStatus()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "ld-status");
        using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--PAL",
            "--length", "2",
            "--noEFM",
            "--disable_analog_audio",
            "input.s16",
            outputBase
        ]));
        var statusOutput = new StringWriter();
        session.RuntimeReporter = new DecodeRuntimeReporter(
            statusOutput,
            new StringWriter(),
            () => 0.0);

        TbcDecodedField? ReadField(DecodeSession activeSession, Stream _, long begin, int __, int fieldNumber)
        {
            if (fieldNumber >= 4)
            {
                return null;
            }

            int[] vbiData = fieldNumber == 3
                ? [EncodeLaserDiscCavFrameCode(123)]
                : [];
            return BuildSyntheticTbcField(
                    begin,
                    new ushort[activeSession.TbcFrameSpec.FieldSampleCount],
                    detectedFirstField: (fieldNumber & 1) == 0)
                with
                {
                    DiskLocation = fieldNumber,
                    FieldPhaseId = fieldNumber + 1,
                    NextFieldOffsetSamples = 100.0,
                    VbiData = vbiData
                };
        }

        var diskGuard = new VhsDiskSpaceGuard(
            _ => throw new Exception("LD recovery snapshots must not query free disk space."));
        TbcFieldSequenceDecodeResult result = new TbcFieldSequenceDecodeEngine(
            readField: ReadField,
            vhsDiskSpaceGuard: diskGuard).TryDecodeAndWrite(session, Stream.Null);

        AssertTrue(result.Success);
        string log = File.ReadAllText(outputBase + ".log");
        AssertTrue(log.Contains(
            "DEBUG - Frame 1/2: File Frame 0: CAV Pulldown/Telecine Frame",
            StringComparison.Ordinal));
        AssertTrue(log.Contains(
            "DEBUG - Frame 2/2: File Frame 1: CAV Frame #123",
            StringComparison.Ordinal));
        string firstStatus = "Frame 1/2: File Frame 0: CAV Pulldown/Telecine Frame";
        string secondStatus = "Frame 2/2: File Frame 1: CAV Frame #123";
        AssertEqual(
            firstStatus + new string(' ', 80 - firstStatus.Length) + '\r'
            + secondStatus + new string(' ', 80 - secondStatus.Length) + '\r',
            statusOutput.ToString());
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "LD frame status uses unrounded v0.4.0 read location")]
public void LaserDiscFrameStatusUsesUnroundedReadLocation()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "ld-status-unrounded");
        using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--PAL",
            "--length", "1",
            "--noEFM",
            "--disable_analog_audio",
            "input.s16",
            outputBase
        ]));
        double framesPerSecond = session.Parameters.SysParams.GetProperty("FPS").GetDouble();
        long samplesPerField = ((long)(session.DecodeSampleRateHz / (framesPerSecond * 2.0))) + 1;
        long roundedBoundary = checked(samplesPerField * 1_808L);

        TbcDecodedField? ReadField(DecodeSession activeSession, Stream _, long __, int ___, int fieldNumber)
        {
            if (fieldNumber >= 2)
            {
                return null;
            }

            long startSample = fieldNumber == 0
                ? roundedBoundary - samplesPerField - 1
                : roundedBoundary - 1;
            return BuildSyntheticTbcField(
                    startSample,
                    new ushort[activeSession.TbcFrameSpec.FieldSampleCount],
                    detectedFirstField: fieldNumber == 0)
                with
                {
                    FieldPhaseId = fieldNumber + 1,
                    NextFieldOffsetSamples = samplesPerField,
                    VbiData = []
                };
        }

        TbcFieldSequenceDecodeResult result = new TbcFieldSequenceDecodeEngine(
            readField: ReadField).TryDecodeAndWrite(session, Stream.Null);

        AssertTrue(result.Success);
        string log = File.ReadAllText(outputBase + ".log");
        AssertContains(log, "DEBUG - Frame 1/1: File Frame 903: CAV Pulldown/Telecine Frame");
        Assert.DoesNotContain("File Frame 904:", log, StringComparison.Ordinal);
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "LD frame status formats CLV and persistent lead states")]
public void LaserDiscFrameStatusFormatsClvAndPersistentLeadStates()
{
    var earlyClv = new LaserDiscVbiInterpretation(
        FrameNumber: 4_980,
        IsClv: true,
        IsEarlyClv: true,
        ClvMinutes: 83,
        ClvSeconds: null,
        ClvFrameNumber: null,
        LeadIn: false,
        LeadOut: false);
    AssertEqual(
        "Frame 1/10: File Frame 4: CLV Timecode 83:xx ",
        TbcFieldSequenceDecodeEngine.FormatLaserDiscFrameStatus(1, 10, 4, earlyClv, false, false));
    AssertEqual(
        "Frame 1/10: File Frame 4: CLV Timecode 83:xx ",
        TbcFieldSequenceDecodeEngine.FormatLaserDiscFrameStatus(0, 10, 4, earlyClv, false, false));

    var clv = earlyClv with
    {
        FrameNumber = 149_862,
        IsEarlyClv = false,
        ClvSeconds = 15,
        ClvFrameNumber = 12
    };
    AssertEqual(
        "Frame 2/10: File Frame 5: CLV Timecode 83:15.12 Frame #149862 ",
        TbcFieldSequenceDecodeEngine.FormatLaserDiscFrameStatus(3, 10, 5, clv, false, false));

    var noCode = new LaserDiscVbiInterpretation(null, false, false, null, null, null, false, false);
    AssertEqual(
        "Frame 3/10: File Frame 6: CAV Frame #123 ",
        TbcFieldSequenceDecodeEngine.FormatLaserDiscFrameStatus(
            5,
            10,
            6,
            noCode with { FrameNumber = 123 },
            false,
            false));
    AssertEqual(
        "Frame 3/10: File Frame 6: CAV Lead In",
        TbcFieldSequenceDecodeEngine.FormatLaserDiscFrameStatus(5, 10, 6, noCode, true, true));
    AssertEqual(
        "Frame 3/10: File Frame 6: CAV Lead Out",
        TbcFieldSequenceDecodeEngine.FormatLaserDiscFrameStatus(5, 10, 6, noCode, false, true));
    AssertEqual(
        "Frame 3/10: File Frame 6: CAV Pulldown/Telecine Frame",
        TbcFieldSequenceDecodeEngine.FormatLaserDiscFrameStatus(
            5,
            10,
            6,
            noCode with { FrameNumber = 0 },
            false,
            false));
}

[Fact(DisplayName = "TBC field sequence engine streams fields before decode completes")]
public void TbcFieldSequenceEngineStreamsFieldsBeforeDecodeCompletes()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string batchBase = Path.Combine(tempDirectory, "batch");
        string streamingBase = Path.Combine(tempDirectory, "streaming");
        using DecodeSession batchSession = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "input.u8",
            batchBase
        ]));
        using DecodeSession streamingSession = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "input.u8",
            streamingBase
        ]));

        int fieldSampleCount = batchSession.TbcFrameSpec.FieldSampleCount;
        TbcDecodedField[] fields =
        [
            BuildSyntheticTbcField(
                    startSample: 0,
                    samples: Enumerable.Repeat((ushort)0x1111, fieldSampleCount).ToArray(),
                    lineLocations: BuildLineLocationsForAdvance(batchSession, 300.0),
                    detectedFirstField: true)
                with { ChromaSamples = Enumerable.Repeat((ushort)0x3333, fieldSampleCount).ToArray() },
            BuildSyntheticTbcField(
                    startSample: 300,
                    samples: Enumerable.Repeat((ushort)0x2222, fieldSampleCount).ToArray(),
                    lineLocations: BuildLineLocationsForAdvance(batchSession, 300.0),
                    detectedFirstField: false)
                with { ChromaSamples = Enumerable.Repeat((ushort)0x4444, fieldSampleCount).ToArray() }
        ];

        TbcFieldSequenceDecodeResult batch = new TbcFieldSequenceDecodeEngine().WriteDecodedFields(batchSession, fields);
        int reads = 0;
        TbcDecodedField? ReadField(DecodeSession _, Stream __, long ___, int ____, int fieldNumber)
        {
            if (fieldNumber == 1)
            {
                AssertTrue(File.Exists(streamingBase + ".tbc"));
                AssertTrue(File.Exists(streamingBase + ".tbc.json.fields.tmp"));
                AssertEqual(fieldSampleCount * 2L, new FileInfo(streamingBase + ".tbc").Length);
                AssertEqual(fieldSampleCount * 2L, new FileInfo(streamingBase + "_chroma.tbc").Length);
            }

            reads++;
            return fields[fieldNumber];
        }

        var engine = new TbcFieldSequenceDecodeEngine(readField: ReadField);
        TbcFieldSequenceDecodeResult streaming = engine.TryDecodeAndWrite(streamingSession, Stream.Null, maxFields: 2);

        AssertTrue(streaming.Success);
        AssertEqual(2, reads);
        AssertEqual(2, streaming.WrittenFieldCount);
        AssertEqual(0, streaming.Fields.Count);
        AssertTrue(File.ReadAllBytes(batch.Paths!.TbcPath).SequenceEqual(File.ReadAllBytes(streaming.Paths!.TbcPath)));
        AssertTrue(File.ReadAllBytes(batch.Paths.ChromaPath!).SequenceEqual(File.ReadAllBytes(streaming.Paths.ChromaPath!)));
        AssertEqual(File.ReadAllText(batch.Paths.JsonPath), File.ReadAllText(streaming.Paths.JsonPath));
        AssertFalse(File.Exists(streaming.Paths.JsonPath + ".fields.tmp"));
        AssertFalse(File.Exists(streaming.Paths.JsonPath + ".tmp"));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "LD auto MTF controller matches upstream scaling")]
public void LaserDiscAutoMtfControllerMatchesUpstreamScaling()
{
    var gentle = new LaserDiscAutoMtfController();
    LaserDiscMtfUpdate gentleUpdate = gentle.Observe(1.4486);
    AssertClose(0.97, gentleUpdate.Level, 1e-12);
    AssertFalse(gentleUpdate.RequiresRetry);

    var controller = new LaserDiscAutoMtfController();
    LaserDiscMtfUpdate first = controller.Observe(1.08);
    AssertClose(1.0, first.PreviousLevel, 0.0);
    AssertClose(0.0, first.Level, 0.0);
    AssertTrue(first.RequiresRetry);
    AssertEqual(1, first.RatioCount);

    LaserDiscMtfUpdate stable = controller.Observe(1.08);
    AssertClose(0.0, stable.Level, 0.0);
    AssertFalse(stable.RequiresRetry);
    for (int i = 0; i < 35; i++)
    {
        controller.Observe(1.46);
    }

    AssertEqual(30, controller.BlackToWhiteRatios.Count);

    var clv = new LaserDiscAutoMtfController();
    clv.ObserveAcceptedField(
        BuildSyntheticTbcField(0, [], detectedFirstField: true) with { VbiData = [0x8AE001] },
        "NTSC");
    clv.ObserveAcceptedField(
        BuildSyntheticTbcField(100, [], detectedFirstField: false) with { VbiData = [0xF0DD01] },
        "NTSC");
    AssertTrue(clv.IsClv);
    for (int i = 0; i < 35; i++)
    {
        clv.Observe(1.46);
    }

    AssertEqual(35, clv.BlackToWhiteRatios.Count);
}

[Fact(DisplayName = "TBC field sequence engine delays gentle LD MTF by one speculative field")]
public void TbcFieldSequenceEngineDelaysGentleLdMtfByOneSpeculativeField()
{
    using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--noEFM",
        "--disable_analog_audio",
        "input.s16",
        "out"
    ]), blockLength: 4096);
    int mtfBin = FrequencyBin(
        JsonDouble(session.Parameters.RfParams, "MTF_freq") * 1_000_000.0,
        session.DecodeSampleRateHz,
        session.BlockLength);
    Complex[] initialMtf = DecodeFilterSetBuilder.BuildLaserDiscMtf(
        session.Parameters,
        session.FilterOptions,
        targetMtf: 1.0,
        session.DecodeSampleRateHz,
        session.BlockLength);
    Complex[] gentleMtf = DecodeFilterSetBuilder.BuildLaserDiscMtf(
        session.Parameters,
        session.FilterOptions,
        targetMtf: 0.97,
        session.DecodeSampleRateHz,
        session.BlockLength);
    var observedMtf = new List<double>();

    TbcDecodedField? ReadField(
        DecodeSession activeSession,
        Stream _,
        long begin,
        int __,
        int fieldNumber)
    {
        observedMtf.Add(activeSession.Filters.RfMtfMagnitude[mtfBin]);
        return BuildSyntheticTbcField(
                begin,
                new ushort[activeSession.TbcFrameSpec.FieldSampleCount],
                detectedFirstField: (fieldNumber & 1) == 0)
            with
            {
                BlackToWhiteRfRatio = 1.4486,
                NextFieldOffsetSamples = 100.0,
                NominalFieldLengthSamples = 100.0
            };
    }

    IReadOnlyList<TbcDecodedField> fields = new TbcFieldSequenceDecodeEngine(
        readField: ReadField).DecodeFields(session, Stream.Null, maxFields: 3);

    AssertEqual(3, fields.Count);
    AssertEqual(3, observedMtf.Count);
    AssertClose(initialMtf[mtfBin].Magnitude, observedMtf[0], 1e-12);
    AssertClose(initialMtf[mtfBin].Magnitude, observedMtf[1], 1e-12);
    AssertClose(gentleMtf[mtfBin].Magnitude, observedMtf[2], 1e-12);
}

[Fact(DisplayName = "TBC field sequence engine retries dynamic LD MTF")]
public void TbcFieldSequenceEngineRetriesDynamicLdMtf()
{
    using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "input.s16",
        "out"
    ]), blockLength: 4096);
    int mtfBin = FrequencyBin(
        JsonDouble(session.Parameters.RfParams, "MTF_freq") * 1_000_000.0,
        session.DecodeSampleRateHz,
        session.BlockLength);
    AssertTrue(session.Filters.RfMtfMagnitude[mtfBin] > 1.0);

    int reads = 0;
    var readBegins = new List<long>();
    TbcDecodedField? ReadField(
        DecodeSession activeSession,
        Stream _,
        long begin,
        int __,
        int ___)
    {
        reads++;
        readBegins.Add(begin);
        if (reads == 1)
        {
            TbcFieldDecodeState saved = activeSession.TbcFieldDecoder.CaptureState();
            activeSession.TbcFieldDecoder.RestoreStateForRetry(saved with
            {
                SyncHistory = saved.SyncHistory with
                {
                    PreviousFirstHSyncReadLocation = 123L
                },
                Chroma = saved.Chroma with { ChromaRotationIndex = 3 }
            });
        }
        else
        {
            TbcFieldDecodeState retryState = activeSession.TbcFieldDecoder.CaptureState();
            AssertEqual<long?>(null, retryState.SyncHistory.PreviousFirstHSyncReadLocation);
            AssertEqual<int?>(null, retryState.Chroma.ChromaRotationIndex);
        }

        return BuildSyntheticTbcField(
                begin,
                new ushort[activeSession.TbcFrameSpec.FieldSampleCount],
                detectedFirstField: true)
            with
            {
                BlackToWhiteRfRatio = 1.08,
                NextFieldOffsetSamples = 100.0,
                NominalFieldLengthSamples = 100.0
            };
    }

    IReadOnlyList<TbcDecodedField> fields = new TbcFieldSequenceDecodeEngine(
        readField: ReadField).DecodeFields(session, Stream.Null, maxFields: 1);
    AssertEqual(1, fields.Count);
    AssertEqual(2, reads);
    AssertSequence([0.0, 0.0], readBegins.Select(value => (double)value).ToArray());
    AssertTrue(session.Filters.RfMtf.All(value => value == Complex.One));
    AssertTrue(session.Filters.RfMtfMagnitude.All(value => value == 1.0));
}

[Fact(DisplayName = "TBC field sequence engine retries LD AGC")]
public void TbcFieldSequenceEngineRetriesLdAgc()
{
    using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "input.s16",
        "out"
    ]), blockLength: 4096);
    TbcFieldDecodeState initial = session.TbcFieldDecoder.CaptureState();
    initial = initial with
    {
        PreviousAnalogAudioStartSample = 120,
        PreviousAnalogAudioFieldNumber = 5,
        SyncHistory = initial.SyncHistory with { PreviousFirstHSyncReadLocation = 110, PreviousSyncConfidence = 85 },
        LaserDiscNtscPhaseAdjustMedian = 0.125,
        PreviousLaserDiscPalFieldPhaseId = 6,
        PreviousLaserDiscPalPhaseAdjustments = new Dictionary<int, double> { [7] = 0.25 }
    };
    session.TbcFieldDecoder.RestoreStateForRetry(initial);
    var calibratedOutput = new VideoOutputConverter(100, 2, 256, -40, 10);
    var readBegins = new List<long>();
    TbcDecodedField? ReadField(
        DecodeSession activeSession,
        Stream _,
        long begin,
        int __,
        int ___)
    {
        readBegins.Add(begin);
        if (readBegins.Count == 1)
        {
            activeSession.TbcFieldDecoder.RestoreStateForRetry(initial with
            {
                LaserDiscAgcConverter = calibratedOutput,
                SyncHistory = initial.SyncHistory with { PreviousFirstHSyncReadLocation = 210 },
                PreviousAnalogAudioStartSample = 220,
                PreviousAnalogAudioFieldNumber = 10,
                LaserDiscNtscPhaseAdjustMedian = 0.5,
                PreviousLaserDiscPalFieldPhaseId = 2,
                PreviousLaserDiscPalPhaseAdjustments = null
            });
        }
        else
        {
            TbcFieldDecodeState retry = activeSession.TbcFieldDecoder.CaptureState();
            Assert.Same(calibratedOutput, retry.LaserDiscAgcConverter);
            Assert.Equal(initial.SyncHistory, retry.SyncHistory);
            Assert.Equal(initial.PreviousAnalogAudioStartSample, retry.PreviousAnalogAudioStartSample);
            Assert.Equal(initial.PreviousAnalogAudioFieldNumber, retry.PreviousAnalogAudioFieldNumber);
            Assert.Equal(initial.LaserDiscNtscPhaseAdjustMedian, retry.LaserDiscNtscPhaseAdjustMedian);
            Assert.Equal(initial.PreviousLaserDiscPalFieldPhaseId, retry.PreviousLaserDiscPalFieldPhaseId);
            Assert.Same(initial.PreviousLaserDiscPalPhaseAdjustments, retry.PreviousLaserDiscPalPhaseAdjustments);
        }

        return BuildSyntheticTbcField(
                begin,
                new ushort[activeSession.TbcFrameSpec.FieldSampleCount],
                detectedFirstField: true)
            with
            {
                LaserDiscAgcAdjusted = readBegins.Count == 1,
                NextFieldOffsetSamples = 100.0,
                NominalFieldLengthSamples = 100.0
            };
    }

    IReadOnlyList<TbcDecodedField> fields = new TbcFieldSequenceDecodeEngine(
        readField: ReadField).DecodeFields(session, Stream.Null, maxFields: 1);
    AssertEqual(1, fields.Count);
    Assert.Equal([0L, 0L], readBegins);
    AssertFalse(fields[0].LaserDiscAgcAdjusted);
}

[Fact(DisplayName = "TBC field sequence engine writes SQLite debug DB")]
public void TbcFieldSequenceEngineWritesSqliteDebugDb()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "capture");
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--write_db",
            "input.u8",
            outputBase
        ]));

        TbcDecodedField first = BuildSyntheticTbcField(
                startSample: 0,
                samples: new ushort[session.TbcFrameSpec.FieldSampleCount],
                lineLocations: BuildLineLocationsForAdvance(session, 300.0),
                detectedFirstField: true,
                dropouts: new TbcDropoutMap([10], [20], [30]))
            with
            {
                VitsMetrics = new Dictionary<string, double>
                {
                    ["wSNR"] = 12.5,
                    ["bPSNR"] = 9.75
                }
            };
        TbcDecodedField second = BuildSyntheticTbcField(
            startSample: 300,
            samples: new ushort[session.TbcFrameSpec.FieldSampleCount],
            lineLocations: BuildLineLocationsForAdvance(session, 300.0),
            detectedFirstField: false);

        TbcFieldSequenceDecodeResult result = new TbcFieldSequenceDecodeEngine().WriteDecodedFields(session, [first, second]);

        AssertTrue(result.Success);
        AssertEqual(outputBase + ".tbc.db", result.Paths!.DbPath);
        AssertTrue(File.Exists(result.Paths.DbPath!));
        AssertEqual(1L, SqliteLong(result.Paths.DbPath!, "SELECT user_version FROM pragma_user_version"));
        AssertEqual(8L, SqliteLong(result.Paths.DbPath!, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table'"));
        byte[] sqliteBytes = File.ReadAllBytes(result.Paths.DbPath!);
        AssertEqual(12u, BinaryPrimitives.ReadUInt32BigEndian(sqliteBytes.AsSpan(24, sizeof(uint))));
        AssertEqual(12u, BinaryPrimitives.ReadUInt32BigEndian(sqliteBytes.AsSpan(92, sizeof(uint))));
        AssertEqual(3_050_004u, BinaryPrimitives.ReadUInt32BigEndian(sqliteBytes.AsSpan(96, sizeof(uint))));
        AssertTrue(SqliteString(
            result.Paths.DbPath!,
            "SELECT sql FROM sqlite_master WHERE name = 'vits_metrics'")
            .Contains("FOREIGN KEY (capture_id, field_id) \n        REFERENCES", StringComparison.Ordinal));
        AssertEqual("PAL", SqliteString(result.Paths.DbPath!, "SELECT system FROM capture"));
        AssertEqual("ld-decode", SqliteString(result.Paths.DbPath!, "SELECT decoder FROM capture"));
        AssertEqual("vhs_decode", SqliteString(result.Paths.DbPath!, "SELECT git_branch FROM capture"));
        AssertEqual("g4315520", SqliteString(result.Paths.DbPath!, "SELECT git_commit FROM capture"));
        AssertEqual(2L, SqliteLong(result.Paths.DbPath!, "SELECT number_of_sequential_fields FROM capture"));
        AssertEqual(2L, SqliteLong(result.Paths.DbPath!, "SELECT COUNT(*) FROM field_record"));
        AssertEqual(1L, SqliteLong(result.Paths.DbPath!, "SELECT capture_id FROM field_record WHERE field_id = 0"));
        AssertEqual(1L, SqliteLong(result.Paths.DbPath!, "SELECT is_first_field FROM field_record WHERE field_id = 0"));
        AssertEqual(0L, SqliteLong(result.Paths.DbPath!, "SELECT is_first_field FROM field_record WHERE field_id = 1"));
        AssertEqual(300L, SqliteLong(result.Paths.DbPath!, "SELECT file_loc FROM field_record WHERE field_id = 1"));
        AssertEqual(2L, SqliteLong(result.Paths.DbPath!, "SELECT COUNT(*) FROM vits_metrics"));
        AssertClose(12.5, SqliteDouble(result.Paths.DbPath!, "SELECT w_snr FROM vits_metrics WHERE field_id = 0"), 1e-12);
        AssertClose(9.75, SqliteDouble(result.Paths.DbPath!, "SELECT b_psnr FROM vits_metrics WHERE field_id = 0"), 1e-12);
        AssertEqual(1L, SqliteLong(result.Paths.DbPath!, "SELECT COUNT(*) FROM drop_outs"));
        AssertEqual(20L, SqliteLong(result.Paths.DbPath!, "SELECT startx FROM drop_outs WHERE field_id = 0"));
        AssertEqual(0L, SqliteLong(result.Paths.DbPath!, "SELECT COUNT(*) FROM vbi"));

        string emptyMetricsJsonPath = Path.Combine(tempDirectory, "empty-metrics.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            session,
            [BuildSyntheticTbcField(startSample: 0, samples: Array.Empty<ushort>())],
            emptyMetricsJsonPath);
        using JsonDocument emptyMetricsDocument = JsonDocument.Parse(File.ReadAllText(emptyMetricsJsonPath));
        JsonElement emptyMetrics = emptyMetricsDocument.RootElement.GetProperty("fields")[0].GetProperty("vitsMetrics");
        AssertEqual(JsonValueKind.Object, emptyMetrics.ValueKind);
        AssertEqual(0, JsonPropertyCount(emptyMetrics));

        string zeroNoiseJsonPath = Path.Combine(tempDirectory, "zero-noise.tbc.json");
        ushort tapeBlack = session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(0.0));
        TbcOutputMetadataWriter.WriteJson(
            session,
            [BuildSyntheticTbcField(
                startSample: 0,
                samples: Enumerable.Repeat(tapeBlack, session.TbcFrameSpec.FieldSampleCount).ToArray())],
            zeroNoiseJsonPath);
        using JsonDocument zeroNoiseDocument = JsonDocument.Parse(File.ReadAllText(zeroNoiseJsonPath));
        JsonElement zeroNoiseMetrics = zeroNoiseDocument.RootElement.GetProperty("fields")[0].GetProperty("vitsMetrics");
        AssertClose(0.0, JsonDouble(zeroNoiseMetrics, "bPSNR"), 0.0);

        DecodeSession noDodSession = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--noDOD",
            "input.u8",
            Path.Combine(tempDirectory, "no-dod")
        ]));
        string noDodDbPath = Path.Combine(tempDirectory, "no-dod.tbc.db");
        TbcSqliteMetadataWriter.Write(
            noDodSession,
            [BuildSyntheticTbcField(startSample: 0, samples: Array.Empty<ushort>())],
            noDodDbPath);
        AssertEqual(1L, SqliteLong(noDodDbPath, "SELECT capture_id FROM capture"));
        AssertEqual(0L, SqliteLong(noDodDbPath, "SELECT capture_id FROM field_record WHERE field_id = 0"));
        AssertEqual(0L, SqliteLong(noDodDbPath, "SELECT capture_id FROM vits_metrics WHERE field_id = 0"));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC SQLite schema is checkout-line-ending independent")]
public void TbcSqliteSchemaIsCheckoutLineEndingIndependent()
{
    const string checkoutSchema = "CREATE TABLE first (id INTEGER);\r\nCREATE TABLE second (id INTEGER);\r\n";
    const string upstreamSchema = "CREATE TABLE first (id INTEGER);\nCREATE TABLE second (id INTEGER);\n";

    AssertEqual(upstreamSchema, TbcSqliteMetadataWriter.NormalizeSchemaSql(checkoutSchema));
}

[Fact(DisplayName = "TBC field sequence engine honors decoded next-field offsets")]
public void TbcFieldSequenceEngineHonorsDecodedNextFieldOffsets()
{
    DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["input.u8", "out"]));
    var readBegins = new List<long>();
    ushort[] samples = new ushort[session.TbcFrameSpec.FieldSampleCount];

    TbcDecodedField? ReadSyntheticField(
        DecodeSession _,
        Stream __,
        long begin,
        int ___,
        int fieldNumber)
    {
        readBegins.Add(begin);
        return BuildSyntheticTbcField(
                startSample: begin,
                samples: samples,
                detectedFirstField: (fieldNumber & 1) == 0)
            with
            {
                NextFieldOffsetSamples = 125.0,
                NominalFieldLengthSamples = 125.0
            };
    }

    var engine = new TbcFieldSequenceDecodeEngine(readField: ReadSyntheticField);
    IReadOnlyList<TbcDecodedField> fields = engine.DecodeFields(session, Stream.Null, maxFields: 3);

    AssertEqual(3, fields.Count);
    AssertSequence([0.0, 125.0, 250.0], readBegins.Select(value => (double)value).ToArray());
    AssertEqual(375L, TbcFieldSequenceDecodeEngine.EstimateNextFieldStart(session, fields[^1]));
}

[Fact(DisplayName = "CVBS output deferral covers serial and worker auto-sync paths")]
public void CvbsOutputDeferralCoversSerialAndWorkerAutoSyncPaths()
{
    using DecodeSession serial = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--threads", "0", "input.s16", "serial"
    ]));
    using DecodeSession worker = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--threads", "1", "input.s16", "worker"
    ]));
    using DecodeSession staticLevels = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--threads", "0", "--no_auto_sync", "input.s16", "static"
    ]));
    using DecodeSession clamp = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--threads", "0", "--clamp_agc", "input.s16", "clamp"
    ]));

    AssertTrue(TbcFieldSequenceDecodeEngine.ShouldDeferCvbsOutputConversion(serial));
    AssertTrue(TbcFieldSequenceDecodeEngine.ShouldDeferCvbsOutputConversion(worker));
    AssertFalse(TbcFieldSequenceDecodeEngine.ShouldDeferCvbsOutputConversion(staticLevels));
    AssertFalse(TbcFieldSequenceDecodeEngine.ShouldDeferCvbsOutputConversion(clamp));
}

[Fact(DisplayName = "CVBS and LD session reads use Release 4.0 fields-written numbering")]
public void CvbsAndLdSessionReadsUseReleaseFourFieldsWrittenNumbering()
{
    int[] writtenFieldCounts = [0, 0, 0, 1];
    int[] sessionFieldNumbers = writtenFieldCounts
        .Select((writtenFieldCount, decodedFieldNumber) =>
            TbcFieldSequenceDecodeEngine.ResolveReadFieldNumber(
                usesSessionReader: true,
                decoderName: "cvbs",
                decodedFieldNumber,
                writtenFieldCount))
        .ToArray();

    AssertTrue(sessionFieldNumbers.SequenceEqual([0, 0, 0, 1]));
    AssertEqual(
        1,
        TbcFieldSequenceDecodeEngine.ResolveReadFieldNumber(
            usesSessionReader: true,
            decoderName: "ld",
            decodedFieldNumber: 3,
            writtenFieldCount: 1));
    AssertEqual(
        3,
        TbcFieldSequenceDecodeEngine.ResolveReadFieldNumber(
            usesSessionReader: false,
            decoderName: "cvbs",
            decodedFieldNumber: 3,
            writtenFieldCount: 1));
    AssertEqual(
        3,
        TbcFieldSequenceDecodeEngine.ResolveReadFieldNumber(
            usesSessionReader: true,
            decoderName: "vhs",
            decodedFieldNumber: 3,
            writtenFieldCount: 1));
}

[Fact(DisplayName = "CVBS worker prefetch exposes next-field levels before current conversion")]
public void CvbsWorkerPrefetchExposesNextFieldLevelsBeforeCurrentConversion()
{
    using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--pal", "--threads", "1", "input.s16", "out"
    ]));
    VideoOutputConverter firstConverter = BuildCvbsTestConverter(session, ire0: 10.0);
    VideoOutputConverter secondConverter = BuildCvbsTestConverter(session, ire0: 20.0);
    TbcDecodedField[] sourceFields =
    [
        BuildDeferredCvbsField(session, 0, 0, 50.0, firstConverter, true),
        BuildDeferredCvbsField(session, 100, 1, 60.0, secondConverter, false)
    ];
    ushort firstOwnLevel = RenderDeferredCvbsFirstSample(session, sourceFields[0], firstConverter);
    ushort firstNextLevel = RenderDeferredCvbsFirstSample(session, sourceFields[0], secondConverter);
    int callingThread = Environment.CurrentManagedThreadId;
    int secondReaderThread = 0;
    int reads = 0;

    TbcDecodedField? ReadField(DecodeSession activeSession, Stream _, long begin, int __, int fieldNumber)
    {
        Interlocked.Increment(ref reads);
        VideoOutputConverter converter = fieldNumber == 0 ? firstConverter : secondConverter;
        activeSession.TbcFieldDecoder.CurrentCvbsOutputConverter = converter;
        if (fieldNumber == 1)
        {
            Volatile.Write(ref secondReaderThread, Environment.CurrentManagedThreadId);
        }

        return fieldNumber < sourceFields.Length
            ? sourceFields[fieldNumber] with { StartSample = begin }
            : null;
    }

    var engine = new TbcFieldSequenceDecodeEngine(readField: ReadField)
    {
        EnableWorkerPrefetchForCustomReader = true
    };
    IReadOnlyList<TbcDecodedField> fields = engine.DecodeFields(session, Stream.Null, maxFields: 2);

    AssertEqual(2, reads);
    AssertEqual(2, fields.Count);
    AssertEqual(firstNextLevel, fields[0].Samples[0]);
    AssertTrue(firstOwnLevel != fields[0].Samples[0]);
    AssertClose(secondConverter.Ire0, fields[0].OutputConverter!.Ire0, 0.0);
    AssertClose(secondConverter.Ire0, fields[1].OutputConverter!.Ire0, 0.0);
    AssertTrue(Volatile.Read(ref secondReaderThread) != callingThread);
    AssertTrue(fields.All(field => field.DeferredRenderSource is null));
}

[Fact(DisplayName = "CVBS serial max-fields conversion uses the next field and flushes the tail")]
public void CvbsSerialMaxFieldsConversionUsesNextFieldAndFlushesTail()
{
    using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--pal", "--threads", "0", "input.s16", "out"
    ]));
    VideoOutputConverter firstConverter = BuildCvbsTestConverter(session, ire0: 10.0);
    VideoOutputConverter secondConverter = BuildCvbsTestConverter(session, ire0: 20.0);
    TbcDecodedField[] sourceFields =
    [
        BuildDeferredCvbsField(session, 0, 0, 50.0, firstConverter, true),
        BuildDeferredCvbsField(session, 100, 1, 60.0, secondConverter, false)
    ];
    ushort firstOwnLevel = RenderDeferredCvbsFirstSample(session, sourceFields[0], firstConverter);
    ushort firstNextLevel = RenderDeferredCvbsFirstSample(session, sourceFields[0], secondConverter);
    ushort secondOwnLevel = RenderDeferredCvbsFirstSample(session, sourceFields[1], secondConverter);
    int reads = 0;

    TbcDecodedField? ReadField(DecodeSession _, Stream __, long begin, int ___, int fieldNumber)
    {
        reads++;
        return fieldNumber < sourceFields.Length
            ? sourceFields[fieldNumber] with { StartSample = begin }
            : null;
    }

    IReadOnlyList<TbcDecodedField> fields = new TbcFieldSequenceDecodeEngine(
        readField: ReadField).DecodeFields(session, Stream.Null, maxFields: 2);

    AssertEqual(2, reads);
    AssertEqual(2, fields.Count);
    AssertEqual(firstNextLevel, fields[0].Samples[0]);
    AssertEqual(secondOwnLevel, fields[1].Samples[0]);
    AssertTrue(firstOwnLevel != fields[0].Samples[0]);
    AssertClose(secondConverter.Ire0, fields[0].OutputConverter!.Ire0, 0.0);
    AssertClose(secondConverter.Ire0, fields[1].OutputConverter!.Ire0, 0.0);
    AssertTrue(fields.All(field => field.DeferredRenderSource is null));
}

[Fact(DisplayName = "CVBS serial length lookahead is decoded but not written")]
public void CvbsSerialLengthLookaheadIsDecodedButNotWritten()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "cvbs-prefetch");
        using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
            "--pal",
            "--threads", "0",
            "--length", "1",
            "input.s16",
            outputBase
        ]));
        session.RuntimeReporter = new DecodeRuntimeReporter(
            TextWriter.Null,
            TextWriter.Null,
            () => 0.0);
        VideoOutputConverter[] converters =
        [
            BuildCvbsTestConverter(session, ire0: 10.0),
            BuildCvbsTestConverter(session, ire0: 20.0),
            BuildCvbsTestConverter(session, ire0: 30.0)
        ];
        TbcDecodedField[] sourceFields = converters
            .Select((converter, fieldNumber) => BuildDeferredCvbsField(
                session,
                fieldNumber * 100L,
                fieldNumber,
                50.0 + (fieldNumber * 10.0),
                converter,
                detectedFirstField: (fieldNumber & 1) == 0))
            .ToArray();
        sourceFields[0] = sourceFields[0] with { FieldPhaseId = 5 };
        sourceFields[1] = sourceFields[1] with { FieldPhaseId = 8 };
        sourceFields[2] = sourceFields[2] with { FieldPhaseId = 1 };
        ushort firstExpected = RenderDeferredCvbsFirstSample(session, sourceFields[0], converters[1]);
        ushort secondExpected = RenderDeferredCvbsFirstSample(session, sourceFields[1], converters[2]);
        int reads = 0;

        TbcDecodedField? ReadField(DecodeSession _, Stream __, long begin, int ___, int fieldNumber)
        {
            reads++;
            return fieldNumber < sourceFields.Length
                ? sourceFields[fieldNumber] with { StartSample = begin }
                : null;
        }

        var diskGuard = new VhsDiskSpaceGuard(
            _ => throw new Exception("CVBS recovery snapshots must not query free disk space."));
        TbcFieldSequenceDecodeResult result = new TbcFieldSequenceDecodeEngine(
            readField: ReadField,
            vhsDiskSpaceGuard: diskGuard).TryDecodeAndWrite(session, Stream.Null);

        AssertTrue(result.Success);
        AssertEqual(3, reads);
        AssertEqual(2, result.WrittenFieldCount);
        byte[] bytes = File.ReadAllBytes(result.Paths!.TbcPath);
        AssertEqual(session.TbcFrameSpec.FieldSampleCount * 2 * sizeof(ushort), bytes.Length);
        AssertFieldFirstSample(
            bytes,
            session.TbcFrameSpec.FieldSampleCount,
            fieldIndex: 0,
            firstExpected);
        AssertFieldFirstSample(
            bytes,
            session.TbcFrameSpec.FieldSampleCount,
            fieldIndex: 1,
            secondExpected);
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(result.Paths.JsonPath));
        AssertEqual(2, document.RootElement.GetProperty("fields").GetArrayLength());
        string[] logLines = File.ReadAllLines(session.OutputBase + ".log");
        AssertEqual(2, logLines.Length);
        AssertTrue(logLines[0].Contains(
            "WARNING - At field #1, Field phaseID sequence mismatch (5->8)",
            StringComparison.Ordinal));
        AssertTrue(logLines[1].EndsWith(
            "DEBUG - File Frame 0: CAV Pulldown/Telecine Frame",
            StringComparison.Ordinal));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "CVBS dropped initial second field does not report a file frame")]
public void CvbsDroppedInitialSecondFieldDoesNotReportAFileFrame()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "cvbs-start-fileloc");
        using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
            "--pal",
            "--threads", "0",
            "--length", "1",
            "input.s16",
            outputBase
        ]));
        session.RuntimeReporter = new DecodeRuntimeReporter(
            TextWriter.Null,
            TextWriter.Null,
            () => 0.0);
        int sampleCount = session.TbcFrameSpec.FieldSampleCount;
        TbcDecodedField[] sourceFields =
        [
            BuildSyntheticTbcField(
                    0,
                    new ushort[sampleCount],
                    BuildLineLocationsForAdvance(session, 300.0),
                    detectedFirstField: false)
                with { DiskLocation = 1.0, FieldPhaseId = 8 },
            BuildSyntheticTbcField(
                    300,
                    new ushort[sampleCount],
                    BuildLineLocationsForAdvance(session, 300.0),
                    detectedFirstField: true)
                with { DiskLocation = 2.0, FieldPhaseId = 1 },
            BuildSyntheticTbcField(
                    600,
                    new ushort[sampleCount],
                    BuildLineLocationsForAdvance(session, 300.0),
                    detectedFirstField: false)
                with { DiskLocation = 3.0, FieldPhaseId = 8 }
        ];
        int reads = 0;

        TbcDecodedField? ReadField(DecodeSession _, Stream __, long ___, int ____, int fieldNumber)
        {
            reads++;
            return fieldNumber < sourceFields.Length ? sourceFields[fieldNumber] : null;
        }

        TbcFieldSequenceDecodeResult result = new TbcFieldSequenceDecodeEngine(readField: ReadField)
            .TryDecodeAndWrite(session, Stream.Null);

        AssertTrue(result.Success);
        AssertEqual(3, reads);
        AssertEqual(2, result.WrittenFieldCount);
        string log = File.ReadAllText(outputBase + ".log");
        AssertFalse(log.Contains("File Frame 0:", StringComparison.Ordinal));
        AssertTrue(log.Contains("File Frame 1: CAV Pulldown/Telecine Frame", StringComparison.Ordinal));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "CVBS worker length lookahead completes without being written")]
public void CvbsWorkerLengthLookaheadCompletesWithoutBeingWritten()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
            "--pal",
            "--threads", "1",
            "--length", "1",
            "input.s16",
            Path.Combine(tempDirectory, "cvbs-worker-prefetch")
        ]));
        VideoOutputConverter[] converters =
        [
            BuildCvbsTestConverter(session, ire0: 10.0),
            BuildCvbsTestConverter(session, ire0: 20.0),
            BuildCvbsTestConverter(session, ire0: 30.0)
        ];
        TbcDecodedField[] sourceFields = converters
            .Select((converter, fieldNumber) => BuildDeferredCvbsField(
                session,
                fieldNumber * 100L,
                fieldNumber,
                50.0 + (fieldNumber * 10.0),
                converter,
                detectedFirstField: (fieldNumber & 1) == 0))
            .ToArray();
        int reads = 0;

        TbcDecodedField? ReadField(DecodeSession activeSession, Stream _, long begin, int __, int fieldNumber)
        {
            Interlocked.Increment(ref reads);
            if (fieldNumber >= sourceFields.Length)
            {
                return null;
            }

            activeSession.TbcFieldDecoder.CurrentCvbsOutputConverter = converters[fieldNumber];
            return sourceFields[fieldNumber] with { StartSample = begin };
        }

        var engine = new TbcFieldSequenceDecodeEngine(readField: ReadField)
        {
            EnableWorkerPrefetchForCustomReader = true
        };
        TbcFieldSequenceDecodeResult result = engine.TryDecodeAndWrite(session, Stream.Null);

        AssertTrue(result.Success);
        AssertEqual(3, reads);
        AssertEqual(2, result.WrittenFieldCount);
        AssertEqual(
            session.TbcFrameSpec.FieldSampleCount * 2 * sizeof(ushort),
            File.ReadAllBytes(result.Paths!.TbcPath).Length);
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(result.Paths.JsonPath));
        AssertEqual(2, document.RootElement.GetProperty("fields").GetArrayLength());
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine recovers with upstream field advances")]
public void TbcFieldSequenceEngineRecoversWithUpstreamFieldAdvances()
{
    DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["input.u8", "out"]));
    var readBegins = new List<long>();
    int attempts = 0;
    TbcDecodedField? ReadRecoveringField(
        DecodeSession activeSession,
        Stream _,
        long begin,
        int __,
        int fieldNumber)
    {
        readBegins.Add(begin);
        attempts++;
        return attempts switch
        {
            1 => throw new TbcFieldDecodeRecoveryException(
                TbcFieldDecodeRecoveryKind.NoSyncPulses,
                4_000_000,
                "jump 100 ms"),
            3 => throw new TbcFieldDecodeRecoveryException(
                TbcFieldDecodeRecoveryKind.InsufficientData,
                2_542,
                "skip a tiny bit"),
            _ => BuildSyntheticTbcField(
                    begin,
                    new ushort[activeSession.TbcFrameSpec.FieldSampleCount],
                    detectedFirstField: (fieldNumber & 1) == 0)
                with
                {
                    NextFieldOffsetSamples = 100.0,
                    NominalFieldLengthSamples = 100.0
                }
        };
    }

    IReadOnlyList<TbcDecodedField> fields = new TbcFieldSequenceDecodeEngine(
        readField: ReadRecoveringField).DecodeFields(session, Stream.Null, maxFields: 2);
    AssertEqual(2, fields.Count);
    AssertSequence([0.0, 4_000_000.0, 4_000_100.0, 4_002_642.0], readBegins.Select(value => (double)value).ToArray());

    DecodeSession cvbs = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, ["input.u8", "out"]));
    int cvbsAttempts = 0;
    TbcDecodedField? ReadCvbsField(DecodeSession activeSession, Stream _, long begin, int __, int fieldNumber)
    {
        cvbsAttempts++;
        if (cvbsAttempts == 1)
        {
            return BuildSyntheticTbcField(
                    begin,
                    new ushort[activeSession.TbcFrameSpec.FieldSampleCount],
                    detectedFirstField: true)
                with { NextFieldOffsetSamples = 100.0 };
        }

        if (cvbsAttempts == 2)
        {
            throw new TbcFieldDecodeRecoveryException(
                TbcFieldDecodeRecoveryKind.NoSyncPulses,
                40_000_000,
                "recover after written fields",
                stopAfterDecodedFields: true);
        }

        return null;
    }

    IReadOnlyList<TbcDecodedField> cvbsFields = new TbcFieldSequenceDecodeEngine(
        readField: ReadCvbsField).DecodeFields(cvbs, Stream.Null, maxFields: 2);
    AssertEqual(1, cvbsFields.Count);
    AssertEqual(3, cvbsAttempts);

    TbcFieldDecodeRecoveryException noPulses = CaptureException<TbcFieldDecodeRecoveryException>(() =>
        session.TbcFieldDecoder.Decode(new RfDecodedSpan(0, [], [0.0, 0.0, 0.0], [])));
    AssertEqual(TbcFieldDecodeRecoveryKind.NoSyncPulses, noPulses.Kind);
    AssertEqual(4_000_000L, noPulses.SuggestedOffsetSamples);
    AssertFalse(noPulses.StopAfterDecodedFields);

    TbcFieldDecodeRecoveryException cvbsNoPulses = CaptureException<TbcFieldDecodeRecoveryException>(() =>
        cvbs.TbcFieldDecoder.Decode(new RfDecodedSpan(0, [], [0.0, 0.0, 0.0], [])));
    AssertEqual(40_000_000L, cvbsNoPulses.SuggestedOffsetSamples);
    AssertTrue(cvbsNoPulses.StopAfterDecodedFields);

    var analyzer = (SyncAnalyzer)PrivateFieldValue(session.TbcFieldDecoder, "_syncAnalyzer")!;
    int equalizingLength = (int)Math.Round(analyzer.UsecToSamples(analyzer.EqualizingPulseUs));
    double[] equalizingOnly = new double[10_000];
    for (int pulse = 0; pulse < 6; pulse++)
    {
        PaintPulse(equalizingOnly, 100 + (pulse * 1_271), equalizingLength, -40.0);
    }

    TbcFieldDecodeRecoveryException noFirstHSync = CaptureException<TbcFieldDecodeRecoveryException>(() =>
        session.TbcFieldDecoder.Decode(
            new RfDecodedSpan(0, equalizingOnly, equalizingOnly, equalizingOnly),
            syncThresholdHz: -20.0));
    AssertEqual(TbcFieldDecodeRecoveryKind.NoFirstHSync, noFirstHSync.Kind);
    AssertEqual((long)(analyzer.NominalLineLength * 100.0), noFirstHSync.SuggestedOffsetSamples);

    TbcFieldDecodeRecoveryException noPulsesAfterPulseSearch = CaptureException<TbcFieldDecodeRecoveryException>(() =>
        session.TbcFieldDecoder.Decode(new RfDecodedSpan(0, [], [0.0, 0.0, 0.0], [])));
    AssertEqual(TbcFieldDecodeRecoveryKind.NoFirstHSync, noPulsesAfterPulseSearch.Kind);
    AssertEqual(
        (long)(analyzer.NominalLineLength * 100.0),
        noPulsesAfterPulseSearch.SuggestedOffsetSamples);

    DecodeSession fallbackVsyncSession = DecodeSessionFactory.Create(Parse(
        CliSpecs.Vhs,
        ["--fallback_vsync", "input.u8", "out"]));
    fallbackVsyncSession.TbcFieldDecoder.FieldSynchronizer.Tracking.VhsPulseSearchInitialized = true;
    TbcFieldDecodeRecoveryException fallbackNoPulses = CaptureException<TbcFieldDecodeRecoveryException>(() =>
        fallbackVsyncSession.TbcFieldDecoder.Decode(new RfDecodedSpan(0, [], [0.0, 0.0, 0.0], [])));
    AssertEqual(TbcFieldDecodeRecoveryKind.NoSyncPulses, fallbackNoPulses.Kind);
    AssertEqual(4_000_000L, fallbackNoPulses.SuggestedOffsetSamples);

    int lineLength = (int)Math.Round(analyzer.NominalLineLength);
    int hsyncLength = (int)Math.Round(analyzer.UsecToSamples(analyzer.HSyncPulseUs));
    double[] hsyncOnly = new double[lineLength * 16];
    for (int line = 0; line < 15; line++)
    {
        PaintPulse(hsyncOnly, 10 + (line * lineLength), hsyncLength, -40.0);
    }

    TbcFieldDecodeRecoveryException unanchoredHSync = CaptureException<TbcFieldDecodeRecoveryException>(() =>
        session.TbcFieldDecoder.Decode(
            new RfDecodedSpan(0, hsyncOnly, hsyncOnly, hsyncOnly),
            syncThresholdHz: -20.0));
    AssertEqual(TbcFieldDecodeRecoveryKind.NoFirstHSync, unanchoredHSync.Kind);
    AssertEqual((long)(analyzer.NominalLineLength * 100.0), unanchoredHSync.SuggestedOffsetSamples);

    int equalizingPulseLength = (int)Math.Round(analyzer.UsecToSamples(analyzer.EqualizingPulseUs));
    int vSyncPulseLength = (int)Math.Round(analyzer.UsecToSamples(analyzer.VSyncPulseUs));
    int halfLineLength = (int)Math.Round(analyzer.NominalLineLength / 2.0);
    int line0 = (2 * lineLength) + 10;
    double[] shortField = new double[lineLength * 18];
    PaintPulse(shortField, line0 - (2 * lineLength), hsyncLength, -40.0);
    PaintPulse(shortField, line0 - lineLength, hsyncLength, -40.0);
    PaintPulse(shortField, line0, hsyncLength, -40.0);
    int equalizing1Start = line0 + lineLength;
    for (int pulse = 0; pulse < analyzer.NumPulses; pulse++)
    {
        PaintPulse(shortField, equalizing1Start + (pulse * halfLineLength), equalizingPulseLength, -40.0);
    }

    int vSyncStart = equalizing1Start + (3 * lineLength);
    for (int pulse = 0; pulse < analyzer.NumPulses; pulse++)
    {
        PaintPulse(shortField, vSyncStart + (pulse * halfLineLength), vSyncPulseLength, -40.0);
    }

    int equalizing2Start = vSyncStart + (3 * lineLength);
    for (int pulse = 0; pulse < analyzer.NumPulses; pulse++)
    {
        PaintPulse(shortField, equalizing2Start + (pulse * halfLineLength), equalizingPulseLength, -40.0);
    }

    PaintPulse(shortField, line0 + (10 * lineLength), hsyncLength, -40.0);
    TbcFieldDecodeRecoveryException insufficient = CaptureException<TbcFieldDecodeRecoveryException>(() =>
        session.TbcFieldDecoder.Decode(
            new RfDecodedSpan(0, shortField, shortField, shortField),
            syncThresholdHz: -20.0));
    AssertEqual(TbcFieldDecodeRecoveryKind.InsufficientData, insufficient.Kind);
    AssertEqual((long)analyzer.NominalLineLength, insufficient.SuggestedOffsetSamples);

    DecodeSession ld = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--noEFM",
        "--disable_analog_audio",
        "input.s16",
        "out"
    ]));
    var ldAnalyzer = (SyncAnalyzer)PrivateFieldValue(ld.TbcFieldDecoder, "_syncAnalyzer")!;
    int ldLineLength = (int)Math.Round(ldAnalyzer.NominalLineLength);
    int ldHsyncLength = (int)Math.Round(ldAnalyzer.UsecToSamples(ldAnalyzer.HSyncPulseUs));
    double[] ldHSyncOnly = new double[ldLineLength * 4];
    for (int line = 0; line < 4; line++)
    {
        PaintPulse(ldHSyncOnly, 10 + (line * ldLineLength), ldHsyncLength, -40.0);
    }

    TbcFieldDecodeRecoveryException ldNoVSync = CaptureException<TbcFieldDecodeRecoveryException>(() =>
        ld.TbcFieldDecoder.Decode(
            new RfDecodedSpan(0, ldHSyncOnly, ldHSyncOnly, ldHSyncOnly),
            syncThresholdHz: -20.0));
    AssertEqual(TbcFieldDecodeRecoveryKind.NoSyncPulses, ldNoVSync.Kind);

    int ldLine0 = (2 * ldLineLength) + 10;
    double[] shortLdField = new double[ldLineLength * 18];
    PaintPulse(shortLdField, ldLine0 - (2 * ldLineLength), ldHsyncLength, -40.0);
    PaintPulse(shortLdField, ldLine0 - ldLineLength, ldHsyncLength, -40.0);
    PaintNativeVBlank(shortLdField, ldAnalyzer, ldLine0, isFirstField: true, system: "NTSC");
    TbcFieldDecodeRecoveryException ldInsufficient = CaptureException<TbcFieldDecodeRecoveryException>(() =>
        ld.TbcFieldDecoder.Decode(
            new RfDecodedSpan(0, shortLdField, shortLdField, shortLdField),
            syncThresholdHz: -20.0));
    AssertEqual(TbcFieldDecodeRecoveryKind.InsufficientData, ldInsufficient.Kind);
    AssertTrue(ldInsufficient.SuggestedOffsetSamples < 0);
}

[Fact(DisplayName = "TBC field sequence engine writes LD EFM sidecars")]
public void TbcFieldSequenceEngineWritesLdEfmSidecars()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "capture");
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--PAL",
            "--preEFM",
            "--disable_analog_audio",
            "input.s16",
            outputBase
        ]));

        ushort[] samples = new ushort[session.TbcFrameSpec.FieldSampleCount];
        samples[0] = 0x3456;
        short[] efm = BuildEfmSquareWave(2048, halfPeriodSamples: 9, amplitude: 12_000);
        TbcDecodedField field = BuildSyntheticTbcField(
                startSample: 0,
                samples: samples,
                lineLocations: BuildLineLocationsForAdvance(session, 300.0),
                rawPulseCount: 3,
                classifiedPulseCount: 3)
            with
            {
                DetectedFirstField = true,
                DetectedFirstFieldConfidence = 100,
                Efm = efm
            };

        var engine = new TbcFieldSequenceDecodeEngine();
        TbcFieldSequenceDecodeResult result = engine.WriteDecodedFields(session, [field]);

        AssertTrue(result.Success);
        string efmPath = outputBase + ".efm";
        string preEfmPath = outputBase + ".prefm";
        AssertTrue(File.Exists(efmPath));
        AssertTrue(File.Exists(preEfmPath));
        byte[] efmBytes = File.ReadAllBytes(efmPath);
        AssertTrue(efmBytes.Length > 20);
        foreach (byte value in efmBytes)
        {
            AssertTrue(value >= 3 && value <= 11);
        }

        AssertEqual(efm.Length * 2L, new FileInfo(preEfmPath).Length);
        AssertSequence(efm.Select(value => (double)value).ToArray(), ReadInt16Samples(File.ReadAllBytes(preEfmPath)));

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(outputBase + ".tbc.json"));
        JsonElement fieldInfo = document.RootElement.GetProperty("fields")[0];
        AssertEqual(0, JsonInt(fieldInfo, "audioSamples"));
        AssertEqual(efmBytes.Length, JsonInt(fieldInfo, "efmTValues"));

        string noEfmBase = Path.Combine(tempDirectory, "noefm");
        DecodeSession noEfmSession = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--PAL",
            "--noEFM",
            "--preEFM",
            "--disable_analog_audio",
            "input.s16",
            noEfmBase
        ]));
        TbcDecodedField noEfmField = field with { Efm = null };
        TbcFieldSequenceDecodeResult noEfmResult = engine.WriteDecodedFields(noEfmSession, [noEfmField]);
        AssertTrue(noEfmResult.Success);
        AssertFalse(File.Exists(noEfmBase + ".efm"));
        AssertFalse(File.Exists(noEfmBase + ".prefm"));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine streams LD sidecars with preserved state")]
public void TbcFieldSequenceEngineStreamsLdSidecarsWithPreservedState()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string batchBase = Path.Combine(tempDirectory, "batch");
        string streamingBase = Path.Combine(tempDirectory, "streaming");
        using DecodeSession batchSession = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--PAL",
            "--preEFM",
            "--verboseVITS",
            "--disable_analog_audio",
            "input.s16",
            batchBase
        ]));
        using DecodeSession streamingSession = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--PAL",
            "--preEFM",
            "--verboseVITS",
            "--disable_analog_audio",
            "input.s16",
            streamingBase
        ]));

        int sampleCount = batchSession.TbcFrameSpec.FieldSampleCount;
        TbcDecodedField[] fields =
        [
            BuildSyntheticTbcField(
                    0,
                    new ushort[sampleCount],
                    BuildLineLocationsForAdvance(batchSession, 300.0),
                    detectedFirstField: true)
                with
                {
                    Efm = BuildEfmSquareWave(2048, halfPeriodSamples: 9, amplitude: 12_000),
                    FieldPhaseId = 1
                },
            BuildSyntheticTbcField(
                    300,
                    new ushort[sampleCount],
                    BuildLineLocationsForAdvance(batchSession, 300.0),
                    detectedFirstField: false)
                with
                {
                    Efm = BuildEfmSquareWave(2048, halfPeriodSamples: 11, amplitude: 10_000),
                    FieldPhaseId = 2
                }
        ];

        var batchEngine = new TbcFieldSequenceDecodeEngine();
        TbcFieldSequenceDecodeResult batch = batchEngine.WriteDecodedFields(batchSession, fields);
        TbcDecodedField? ReadField(DecodeSession _, Stream __, long ___, int ____, int fieldNumber)
            => fields[fieldNumber];
        var streamingEngine = new TbcFieldSequenceDecodeEngine(readField: ReadField);
        TbcFieldSequenceDecodeResult streaming = streamingEngine.TryDecodeAndWrite(
            streamingSession,
            Stream.Null,
            maxFields: fields.Length);

        AssertTrue(streaming.Success);
        AssertTrue(File.ReadAllBytes(batch.Paths!.TbcPath).SequenceEqual(File.ReadAllBytes(streaming.Paths!.TbcPath)));
        AssertTrue(File.ReadAllBytes(batchBase + ".efm").SequenceEqual(File.ReadAllBytes(streamingBase + ".efm")));
        AssertTrue(File.ReadAllBytes(batchBase + ".prefm").SequenceEqual(File.ReadAllBytes(streamingBase + ".prefm")));
        AssertEqual(File.ReadAllText(batch.Paths.JsonPath), File.ReadAllText(streaming.Paths.JsonPath));
        AssertFalse(File.Exists(streaming.Paths.JsonPath + ".fields.tmp"));
        AssertFalse(File.Exists(streaming.Paths.JsonPath + ".tmp"));
        AssertEqual(
            SqliteLong(batch.Paths.DbPath!, "SELECT SUM(efm_t_values) FROM field_record"),
            SqliteLong(streaming.Paths.DbPath!, "SELECT SUM(efm_t_values) FROM field_record"));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine writes LD analog audio sidecars")]
public void TbcFieldSequenceEngineWritesLdAnalogAudioSidecars()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "capture");
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--PAL",
            "--noEFM",
            "input.s16",
            outputBase
        ]));

        short[] audio = [100, -100, 200, -200, 300, -300];
        TbcDecodedField field = BuildSyntheticTbcField(
                startSample: 0,
                samples: new ushort[session.TbcFrameSpec.FieldSampleCount],
                lineLocations: BuildLineLocationsForAdvance(session, 300.0),
                rawPulseCount: 3,
                classifiedPulseCount: 3)
            with
            {
                DetectedFirstField = true,
                DetectedFirstFieldConfidence = 100,
                AudioPcm = audio
            };

        var engine = new TbcFieldSequenceDecodeEngine();
        TbcFieldSequenceDecodeResult result = engine.WriteDecodedFields(session, [field]);

        AssertTrue(result.Success);
        string pcmPath = outputBase + ".pcm";
        AssertTrue(File.Exists(pcmPath));
        AssertFalse(File.Exists(outputBase + ".efm"));
        AssertSequence(audio.Select(value => (double)value).ToArray(), ReadInt16Samples(File.ReadAllBytes(pcmPath)));

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(outputBase + ".tbc.json"));
        JsonElement fieldInfo = document.RootElement.GetProperty("fields")[0];
        AssertEqual(audio.Length / 2, JsonInt(fieldInfo, "audioSamples"));
        AssertEqual(0, JsonInt(fieldInfo, "efmTValues"));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine writes LD RF TBC sidecars")]
public void TbcFieldSequenceEngineWritesLdRfTbcSidecars()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "capture");
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--PAL",
            "--noEFM",
            "--disable_analog_audio",
            "--RF_TBC",
            "input.s16",
            outputBase
        ]));

        short[] rfTbc = [1, -2, 3, -4];
        TbcDecodedField field = BuildSyntheticTbcField(
                startSample: 0,
                samples: new ushort[session.TbcFrameSpec.FieldSampleCount],
                lineLocations: BuildLineLocationsForAdvance(session, 300.0),
                rawPulseCount: 3,
                classifiedPulseCount: 3)
            with
            {
                DetectedFirstField = true,
                DetectedFirstFieldConfidence = 100,
                RfTbc = rfTbc
            };

        var engine = new TbcFieldSequenceDecodeEngine(
            efmOutputWriter: new LaserDiscEfmOutputWriter(path => File.Create(path)));
        TbcFieldSequenceDecodeResult result = engine.WriteDecodedFields(session, [field]);

        AssertTrue(result.Success);
        string rfTbcPath = outputBase + ".tbc.ldf";
        AssertTrue(File.Exists(rfTbcPath));
        AssertFalse(File.Exists(outputBase + ".efm"));
        AssertFalse(File.Exists(outputBase + ".pcm"));
        AssertSequence(rfTbc.Select(value => (double)value).ToArray(), ReadInt16Samples(File.ReadAllBytes(rfTbcPath)));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine writes LD AC3 sidecars")]
public void TbcFieldSequenceEngineWritesLdAc3Sidecars()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string outputBase = Path.Combine(tempDirectory, "capture");
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--NTSC",
            "--noEFM",
            "--disable_analog_audio",
            "--AC3",
            "input.s16",
            outputBase
        ]));

        short[] rfTbc = new short[session.Filters.LdAc3!.Length];
        TbcDecodedField field = BuildSyntheticTbcField(
                startSample: 0,
                samples: new ushort[session.TbcFrameSpec.FieldSampleCount],
                lineLocations: BuildLineLocationsForAdvance(session, 300.0),
                rawPulseCount: 3,
                classifiedPulseCount: 3)
            with
            {
                DetectedFirstField = true,
                DetectedFirstFieldConfidence = 100,
                RfTbc = rfTbc
            };

        var engine = new TbcFieldSequenceDecodeEngine(
            efmOutputWriter: new LaserDiscEfmOutputWriter(path => File.Create(path)));
        TbcFieldSequenceDecodeResult result = engine.WriteDecodedFields(session, [field]);

        AssertTrue(result.Success);
        string ac3Path = outputBase + ".ac3";
        AssertTrue(File.Exists(ac3Path));
        AssertEqual(session.Filters.LdAc3.Length - 1024L, new FileInfo(ac3Path).Length);
        AssertFalse(File.Exists(outputBase + ".efm"));
        AssertFalse(File.Exists(outputBase + ".pcm"));
        AssertFalse(File.Exists(outputBase + ".tbc.ldf"));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine honors LD lead-out")]
public void TbcFieldSequenceEngineHonorsLdLeadOut()
{
    const int leadOutCode = 0x80EEEE;
    int cavCode = EncodeLaserDiscCavFrameCode(12);
    LaserDiscVbiInterpretation cavBeforeLeadOut = LaserDiscVbiInterpreter.Interpret(
        [cavCode, leadOutCode, leadOutCode],
        30);
    AssertEqual<int?>(12, cavBeforeLeadOut.FrameNumber);
    AssertFalse(cavBeforeLeadOut.LeadOut);
    AssertTrue(LaserDiscVbiInterpreter.Interpret([leadOutCode, leadOutCode], 30).LeadOut);

    int[]?[] vbiByField =
    [
        [cavCode, leadOutCode, leadOutCode],
        [],
        null,
        [leadOutCode],
        [leadOutCode],
        [leadOutCode],
        [],
        []
    ];

    using DecodeSession ld = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--noEFM",
        "--disable_analog_audio",
        "input.s16",
        "out"
    ]));

    (IReadOnlyList<TbcDecodedField> stoppedFields, int stoppedReads) = Decode(ld);
    AssertEqual(6, stoppedReads);
    AssertEqual(6, stoppedFields.Count);

    using DecodeSession ignoreLeadOut = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--ignoreleadout",
        "--noEFM",
        "--disable_analog_audio",
        "input.s16",
        "out"
    ]));
    (IReadOnlyList<TbcDecodedField> ignoredFields, int ignoredReads) = Decode(ignoreLeadOut);
    AssertEqual(vbiByField.Length, ignoredReads);
    AssertEqual(vbiByField.Length, ignoredFields.Count);

    (IReadOnlyList<TbcDecodedField> Fields, int Reads) Decode(DecodeSession session)
    {
        int reads = 0;
        TbcDecodedField? ReadField(DecodeSession _, Stream __, long begin, int ___, int fieldNumber)
        {
            reads++;
            return BuildSyntheticTbcField(
                    startSample: begin,
                    samples: [],
                    detectedFirstField: (fieldNumber & 1) == 0)
                with
                {
                    NextFieldOffsetSamples = 100.0,
                    VbiData = vbiByField[fieldNumber]
                };
        }

        IReadOnlyList<TbcDecodedField> fields = new TbcFieldSequenceDecodeEngine(
            readField: ReadField).DecodeFields(
                session,
                Stream.Null,
                maxFields: vbiByField.Length);
        return (fields, reads);
    }
}

[Fact(DisplayName = "TBC field sequence engine ignores LD VBI state from skipped fields")]
public void TbcFieldSequenceEngineIgnoresLdVbiStateFromSkippedFields()
{
    const int leadOutCode = 0x80EEEE;
    double[] diskLocations = [0.0, 1.0, 4.0, 5.0];
    bool[] firstFields = [true, false, false, true];
    int reads = 0;
    var statusOutput = new StringWriter();
    using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--noEFM",
        "--disable_analog_audio",
        "input.s16",
        "out"
    ]));
    session.RuntimeReporter = new DecodeRuntimeReporter(
        statusOutput,
        new StringWriter(),
        () => 0.0);

    TbcDecodedField? ReadField(
        DecodeSession _,
        Stream __,
        long begin,
        int ___,
        int fieldNumber)
    {
        reads++;
        return BuildSyntheticTbcField(
                begin,
                [],
                detectedFirstField: firstFields[fieldNumber])
            with
            {
                DiskLocation = diskLocations[fieldNumber],
                NextFieldOffsetSamples = 100.0,
                VbiData = fieldNumber == 2 ? [leadOutCode, leadOutCode] : []
            };
    }

    IReadOnlyList<TbcDecodedField> fields = new TbcFieldSequenceDecodeEngine(
        readField: ReadField).DecodeFields(
            session,
            Stream.Null,
            maxFields: diskLocations.Length);

    AssertEqual(diskLocations.Length, reads);
    AssertEqual(diskLocations.Length, fields.Count);
    AssertFalse(statusOutput.ToString().Contains("Lead Out", StringComparison.Ordinal));
}

[Fact(DisplayName = "TBC field sequence engine rejects CVBS seek")]
public void TbcFieldSequenceEngineRejectsCvbsSeek()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string inputPath = Path.Combine(tempDirectory, "input.u8");
        File.WriteAllBytes(inputPath, [0, 1, 2, 3]);
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
            "--seek",
            "12",
            "--length",
            "1",
            inputPath,
            Path.Combine(tempDirectory, "out")
        ]));

        AssertThrows<InvalidOperationException>(() => new TbcFieldSequenceDecodeEngine().DecodeFields(session, Stream.Null));
        TbcFieldSequenceDecodeResult result = new TbcFieldSequenceDecodeEngine().TryDecodeAndWrite(session);
        AssertFalse(result.Success);
        AssertEqual("ERROR: Seeking failed", result.Message);
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine applies LD seek")]
public void TbcFieldSequenceEngineAppliesLdSeek()
{
    DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--seek",
        "12",
        "--length",
        "1",
        "--noEFM",
        "--disable_analog_audio",
        "input.s16",
        "out"
    ]));
    long nominalFieldSamples = session.TbcFieldDecoder.EstimateNominalFieldSampleCount();
    long initialProbe = 12L * 2L * nominalFieldSamples;
    long targetProbe = initialProbe + (3L * nominalFieldSamples);
    long targetDecodeStart = targetProbe + nominalFieldSamples;
    var readBegins = new List<long>();
    TbcDecodedField? ReadSyntheticField(DecodeSession activeSession, Stream _, long begin, int __, int fieldNumber)
    {
        readBegins.Add(begin);
        int frameNumber = begin >= targetProbe ? 12 : 10;
        int[] vbi = fieldNumber == 1 ? [EncodeLaserDiscCavFrameCode(frameNumber)] : [];
        ushort[] samples = new ushort[activeSession.TbcFrameSpec.FieldSampleCount];
        samples[0] = (ushort)(begin == targetDecodeStart ? 0x2222 : 0x1111);
        return BuildSyntheticTbcField(
                begin,
                samples,
                lineLocations: BuildLineLocationsForAdvance(activeSession, nominalFieldSamples),
                detectedFirstField: fieldNumber == 0)
            with
            {
                VbiData = vbi
            };
    }

    var engine = new TbcFieldSequenceDecodeEngine(readField: ReadSyntheticField);
    IReadOnlyList<TbcDecodedField> fields = engine.DecodeFields(session, Stream.Null, maxFields: 1);

    AssertEqual(1, fields.Count);
    AssertEqual(targetDecodeStart, fields[0].StartSample);
    AssertEqual((ushort)0x2222, fields[0].Samples[0]);
    AssertSequence(
        [initialProbe, initialProbe + nominalFieldSamples, targetProbe, targetDecodeStart, targetDecodeStart],
        readBegins.Select(value => (double)value).ToArray());
}
}
