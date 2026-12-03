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
[Fact(DisplayName = "pulse detection calculates zero crossings")]
public void PulseDetectionCalculatesZeroCrossings()
{
    double[] data = [8.0, 4.0, 1.0, 8.0, 1.0, 4.0, 8.0];
    AssertClose(4.0 / 3.0, PulseDetection.CalculateZeroCrossing(data, 0, 3.0, edge: -1, count: data.Length)!.Value, 1e-12);
    AssertClose(2.0 + (2.0 / 7.0), PulseDetection.CalculateZeroCrossing(data, 2, 3.0, edge: 1, count: data.Length)!.Value, 1e-12);
    AssertClose(4.0 + (2.0 / 3.0), PulseDetection.CalculateZeroCrossing(data, 6, 3.0, edge: -1, count: data.Length, reverse: true)!.Value, 1e-12);

    double[] noCrossing = [8.0, 4.0, 4.0, 8.0, 30.0, 99.0, 8.0];
    AssertEqual<double?>(null, PulseDetection.CalculateZeroCrossing(noCrossing, 0, 3.0, edge: 1, count: noCrossing.Length));
}

[Fact(DisplayName = "pulse detection finds threshold pulses")]
public void PulseDetectionFindsThresholdPulses()
{
    double[] sync = [0, 0, 5, 4, 1, 1, 1, 5, 5, 1, 1, 5, 1, 1];
    IReadOnlyList<Pulse> pulses = PulseDetection.FindPulses(sync, high: 2.0, minimumSyncLength: 2, maximumSyncLength: 3);
    AssertEqual(2, pulses.Count);
    AssertEqual(new Pulse(4, 3), pulses[0]);
    AssertEqual(new Pulse(9, 2), pulses[1]);
    AssertTrue(PulseDetection.InRange(2, 2, 3));
    AssertFalse(PulseDetection.InRange(4, 2, 3));
}

[Fact(DisplayName = "level detection computes fallback vsync means")]
public void LevelDetectionComputesFallbackVsyncMeans()
{
    double[] demod = Enumerable.Range(0, 40).Select(i => (double)i).ToArray();
    Pulse[] pulses = [new Pulse(0, 2), new Pulse(10, 10), new Pulse(20, 20)];
    (int[] locations, double[] means) = LevelDetection.FallbackVsyncLocationMeans(
        demod,
        pulses,
        sampleFrequencyMHz: 2.0,
        minimumLength: 5.0,
        maximumLength: 15.0);

    AssertEqual(1, locations.Length);
    AssertEqual(1, locations[0]);
    AssertSequence([14.5], means);
    AssertThrows<ArgumentException>(() => LevelDetection.FallbackVsyncLocationMeans(
        demod,
        [new Pulse(38, 4)],
        sampleFrequencyMHz: 2.0,
        minimumLength: 1.0,
        maximumLength: 10.0));
}

[Fact(DisplayName = "level detection finds sync and blank levels")]
public void LevelDetectionFindsSyncAndBlankLevels()
{
    double[] data = [10, 10, 0, 0, 10, 10, 10, 10, 10, 10];
    (double sync, double blank)? levels = LevelDetection.FindSyncLevels(data, lineFrequency: 2.0);
    if (!levels.HasValue)
    {
        throw new Exception("Expected sync levels.");
    }

    (double sync, double blank) = levels.Value;
    AssertClose(0.0, sync, 1e-12);
    AssertClose(10.0, blank, 1e-12);
    AssertEqual<(double, double)?>(null, LevelDetection.FindSyncLevels([1, 1, 1], lineFrequency: 1.0));

    double[] decimated = [100, 10, 0, 0, 10, 10, 50, 10, 10, 10, 10, 10];
    (double sync, double blank)? reducedLevels = LevelDetection.FindSyncLevels(decimated, lineFrequency: 2.0, divisor: 2);
    if (!reducedLevels.HasValue)
    {
        throw new Exception("Expected decimated sync levels.");
    }

    AssertClose(0.0, reducedLevels.Value.sync, 1e-12);
    AssertClose(50.0, reducedLevels.Value.blank, 1e-12);
    AssertThrows<ArgumentOutOfRangeException>(() => LevelDetection.FindSyncLevels(decimated, lineFrequency: 2.0, divisor: 0));
}

[Fact(DisplayName = "VBI serration detector matches v0.4.0 rules")]
public void VsyncSerrationDetectorMatchesV04Rules()
{
    AssertIntSequence([1, 4], VsyncSerrationDetector.LocalMinimaIndices([3.0, 1.0, 1.0, 2.0, 0.0, 1.0]));
    AssertIntSequence(
        [10, 30],
        VsyncSerrationDetector.ArbitrateVsync(
            vsyncLength: 20,
            envelopeMinima: [10],
            serrations: [],
            dataLength: 100));
    AssertIntSequence(
        [40, 20],
        VsyncSerrationDetector.ArbitrateVsync(
            vsyncLength: 20,
            envelopeMinima: [40],
            serrations: [],
            dataLength: 50));
    AssertIntSequence(
        [20, 20, 60],
        VsyncSerrationDetector.ArbitrateVsync(
            vsyncLength: 10,
            envelopeMinima: [25, 35, 65],
            serrations: [20, 60, 90],
            dataLength: 120));
    AssertEqual(
        VsyncSerrationDiagnostic.UnexpectedVideoEnvelope,
        VsyncSerrationDetector.ClassifyDiagnostic(0, 0));
    AssertEqual(
        VsyncSerrationDiagnostic.UnexpectedArbitrage,
        VsyncSerrationDetector.ClassifyDiagnostic(2, 0));
    AssertEqual(
        VsyncSerrationDiagnostic.None,
        VsyncSerrationDetector.ClassifyDiagnostic(2, 1));

    var detector = new VsyncSerrationDetector(
        sampleRateHz: 4_000_000.0,
        framesPerSecond: 25.0,
        frameLines: 625.0,
        equalizingPulseUs: 2.35);
    AssertEqual(9, detector.EqualizingPulseLength);
    AssertEqual(256, detector.LineLength);
    AssertEqual(80_000, detector.VsyncLength);
    AssertEqual(9, detector.OriginalRateEqualizingPulseLength);
    AssertEqual(256, detector.OriginalRateLineLength);

    double[] field = Enumerable.Repeat(100.0, detector.LineLength * 400).ToArray();
    int firstPulse = detector.LineLength * 20;
    for (int pulse = 0; pulse < 11; pulse++)
    {
        int start = firstPulse + (pulse * detector.LineLength / 2);
        Array.Fill(field, 60.0, start, detector.EqualizingPulseLength);
    }

    AssertTrue(VsyncSerrationDetector.TryMeasureSerration(
        field,
        firstPulse + (detector.LineLength * 2),
        detector.LineLength,
        detector.EqualizingPulseLength,
        detector.MinimumVbiLength,
        detector.MaximumVbiLength,
        out VsyncSerrationMeasurement? measurement));
    AssertTrue(measurement is not null);
    AssertClose(60.0, measurement!.SyncLevel, 1e-12);
    AssertClose(100.0, measurement.BlankLevel, 1e-12);
    AssertTrue(measurement.End - measurement.Start > detector.MinimumVbiLength);
    AssertTrue(measurement.End - measurement.Start < detector.MaximumVbiLength);

    long allocationBefore = GC.GetAllocatedBytesForCurrentThread();
    AssertTrue(VsyncSerrationDetector.TryMeasureSerration(
        field,
        firstPulse + (detector.LineLength * 2),
        detector.LineLength,
        detector.EqualizingPulseLength,
        detector.MinimumVbiLength,
        detector.MaximumVbiLength,
        out _));
    long allocated = GC.GetAllocatedBytesForCurrentThread() - allocationBefore;
    AssertTrue(allocated < 200_000);

    var automatic = new VsyncSerrationDetector(
        sampleRateHz: 4_000_000.0,
        framesPerSecond: 25.0,
        frameLines: 625.0,
        equalizingPulseUs: 2.35);
    VsyncSerrationResult automaticResult = automatic.Analyze(field);
    if (!automaticResult.FoundSerration)
    {
        throw new Exception(
            $"Serration search failed: envelope minima={automaticResult.EnvelopeMinima.Count}, "
            + $"harmonic minima={automaticResult.HarmonicMinima.Count}, candidates={automaticResult.Candidates.Count}; "
            + $"envelope=[{string.Join(',', automaticResult.EnvelopeMinima)}], "
            + $"harmonic=[{string.Join(',', automaticResult.HarmonicMinima.Take(40))}].");
    }
    AssertTrue(automaticResult.Measurements.Count > 0);
    AssertEqual(
        "CC6947AF46193D608AC14F4492D501D9A5BE483B6AABECD1565DDBF413978565",
        DoubleBitsSha256(automaticResult.EnvelopeMinima.Select(value => (double)value).ToArray()));
    AssertEqual(
        "D401171B6B66B19EF53CBFC26ECABE3243E43FA67F7DBADD197FDC7A04CD0291",
        DoubleBitsSha256(automaticResult.HarmonicMinima.Select(value => (double)value).ToArray()));
    AssertIntSequence([2993, 89773], automaticResult.Candidates.ToArray());
    AssertEqual(automaticResult.Measurements.Count, automaticResult.LevelCountBeforePull);
    AssertClose(60.0, automaticResult.Measurements[0].SyncLevel, 1e-12);
    AssertClose(100.0, automaticResult.Measurements[0].BlankLevel, 1e-12);
    VsyncSerrationResult tooShort = new VsyncSerrationDetector(
        4_000_000.0,
        25.0,
        625.0,
        2.35).Analyze([60.0, 100.0, 60.0]);
    AssertFalse(tooShort.FoundSerration);
    AssertEqual(0, tooShort.Candidates.Count);

    detector.PushLevels(60.0, 100.0);
    detector.PushLevels(62.0, 102.0);
    AssertTrue(detector.HasLevels);
    (double sync, double blank) = detector.PullLevels()!.Value;
    AssertClose(61.0, sync, 1e-12);
    AssertClose(101.0, blank, 1e-12);

    AssertTrue(VsyncSerrationDetector.CheckLevels(
        field,
        oldSync: 60.0,
        newSync: 62.0,
        newBlank: 102.0,
        referenceSync: 60.0,
        hzIre: 1.0));
    AssertFalse(VsyncSerrationDetector.CheckLevels(
        field,
        oldSync: 60.0,
        newSync: 20.0,
        newBlank: 100.0,
        referenceSync: 60.0,
        hzIre: 1.0));

    var fortyMegahertzAnalyzer = new SyncAnalyzer(
        sampleRateHz: 40_000_000.0,
        linePeriodUs: 64.0,
        hsyncPulseUs: 4.7,
        equalizingPulseUs: 2.35,
        vsyncPulseUs: 27.3);
    const int halfLine = 1280;
    int eqLength = (int)Math.Round(fortyMegahertzAnalyzer.UsecToSamples(2.35), MidpointRounding.ToEven);
    int vsyncLength = (int)Math.Round(fortyMegahertzAnalyzer.UsecToSamples(27.3), MidpointRounding.ToEven);
    double[] refinementField = Enumerable.Repeat(100.0, 30 * halfLine).ToArray();
    int pulseStart = 1000;
    for (int pulse = 0; pulse < 18; pulse++)
    {
        int length = pulse is >= 6 and < 12 ? vsyncLength : eqLength;
        Array.Fill(refinementField, 60.0, pulseStart + (pulse * halfLine), length);
    }

    SerrationLevelRefinement refinement = LevelDetection.RefineSerrationLevels(
        refinementField,
        initialSyncLevel: 60.0,
        initialBlankLevel: 100.0,
        fortyMegahertzAnalyzer,
        referenceSyncLevel: 60.0,
        hzIre: 1.0,
        out SerrationLevelFailureKind refinementFailure)
        ?? throw new Exception("Expected VBI pulse-level refinement.");
    AssertEqual(SerrationLevelFailureKind.None, refinementFailure);
    AssertClose(60.0, refinement.SyncLevel, 1e-12);
    AssertClose(100.0, refinement.BlankLevel, 1e-12);
    AssertEqual(6, refinement.VsyncPulseCount);
    AssertEqual(18, refinement.PulseCount);

    AssertEqual<SerrationLevelRefinement?>(null, LevelDetection.RefineSerrationLevels(
        [],
        initialSyncLevel: 60.0,
        initialBlankLevel: 100.0,
        fortyMegahertzAnalyzer,
        referenceSyncLevel: 60.0,
        hzIre: 1.0,
        out SerrationLevelFailureKind missingFailure));
    AssertEqual(SerrationLevelFailureKind.MissingLevels, missingFailure);

    double[] vsyncOnly = Enumerable.Repeat(100.0, 12 * halfLine).ToArray();
    for (int pulse = 0; pulse < 6; pulse++)
    {
        Array.Fill(vsyncOnly, 60.0, 1000 + (pulse * halfLine), vsyncLength);
    }

    AssertEqual<SerrationLevelRefinement?>(null, LevelDetection.RefineSerrationLevels(
        vsyncOnly,
        initialSyncLevel: 60.0,
        initialBlankLevel: 100.0,
        fortyMegahertzAnalyzer,
        referenceSyncLevel: 60.0,
        hzIre: 1.0,
        out SerrationLevelFailureKind nonFiniteFailure,
        out double? nonFiniteMeasuredSync));
    AssertEqual(SerrationLevelFailureKind.NonFiniteLevels, nonFiniteFailure);
    AssertEqual(60.0, nonFiniteMeasuredSync);

    AssertEqual<SerrationLevelRefinement?>(null, LevelDetection.RefineSerrationLevels(
        refinementField,
        initialSyncLevel: 60.0,
        initialBlankLevel: 100.0,
        fortyMegahertzAnalyzer,
        referenceSyncLevel: 60.0,
        hzIre: 0.5,
        out SerrationLevelFailureKind checkFailure));
    AssertEqual(SerrationLevelFailureKind.LevelCheckFailed, checkFailure);

    double[] fallbackField = Enumerable.Repeat(100.0, 322 * 2560).ToArray();
    for (int line = 0; line < 240; line++)
    {
        Array.Fill(fallbackField, 60.0, 100 + (line * 2560), 188);
    }

    int fallbackVbiStart = 250 * 2560;
    for (int pulse = 0; pulse < 18; pulse++)
    {
        int length = pulse is >= 6 and < 12 ? vsyncLength : eqLength;
        Array.Fill(fallbackField, 60.0, fallbackVbiStart + (pulse * halfLine), length);
    }

    SerrationLevelRefinement fallbackRefinement = LevelDetection.SearchFallbackSerrationLevels(
        fallbackField,
        fortyMegahertzAnalyzer,
        divisor: 3,
        blankLevel: 100.0,
        referenceSyncLevel: 60.0,
        hzIre: 1.0,
        checkLongPulses: false,
        out SerrationLevelFailureKind fallbackFailure)
        ?? throw new Exception("Expected iterative VBI level search.");
    AssertEqual(SerrationLevelFailureKind.None, fallbackFailure);
    AssertClose(60.0, fallbackRefinement.SyncLevel, 1e-12);
    AssertClose(100.0, fallbackRefinement.BlankLevel, 1e-12);
    AssertEqual(6, fallbackRefinement.VsyncPulseCount);
    AssertTrue(fallbackRefinement.PulseCount > 200);

    double[] exhaustedFallbackField = Enumerable.Repeat(100.0, 30 * halfLine).ToArray();
    exhaustedFallbackField[0] = -100.0;
    for (int pulse = 0; pulse < 18; pulse++)
    {
        int length = pulse is >= 6 and < 12 ? vsyncLength : eqLength;
        Array.Fill(exhaustedFallbackField, 74.0, 1000 + (pulse * halfLine), length);
    }

    AssertEqual<SerrationLevelRefinement?>(null, LevelDetection.SearchFallbackSerrationLevels(
        exhaustedFallbackField,
        fortyMegahertzAnalyzer,
        divisor: 3,
        blankLevel: 100.0,
        referenceSyncLevel: 60.0,
        hzIre: 1.0,
        checkLongPulses: false,
        out SerrationLevelFailureKind exhaustedFallbackFailure,
        out double? exhaustedFallbackMeasuredSync));
    AssertEqual(SerrationLevelFailureKind.MissingLevels, exhaustedFallbackFailure);
    AssertEqual<double?>(null, exhaustedFallbackMeasuredSync);

    var syncAnalyzer = new SyncAnalyzer(
        sampleRateHz: 4_000_000.0,
        linePeriodUs: 64.0,
        hsyncPulseUs: 4.7,
        equalizingPulseUs: 2.35,
        vsyncPulseUs: 27.3);
    var frameSpec = new TbcFrameSpec(
        "PAL",
        OutputLineLength: 4,
        OutputLineCount: 2,
        OutputSampleRateHz: 4_000_000.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 100.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var syncPipeline = new TbcFieldDecodePipeline(
        syncAnalyzer,
        new TbcFieldRenderer(frameSpec, converter),
        converter,
        "PAL",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: new SyncDetectionOptions(DetectLevels: true, LevelDetectDivisor: 1),
        decodeType: "vhs",
        vsyncSerrationDetector: new VsyncSerrationDetector(
            4_000_000.0,
            25.0,
            625.0,
            2.35));
    SyncPreparedSpan prepared = syncPipeline.PrepareSyncSpan(
        new RfDecodedSpan(0, field, field, field, VideoLowPass: field), explicitThreshold: null);
    AssertClose(80.0, prepared.Threshold, 1e-12);
}

[Theory(DisplayName = "VHS serration fallback diagnostics follow v0.4.0 detector cadence")]
[InlineData(0, true)]
[InlineData(1, false)]
[InlineData(9, false)]
[InlineData(10, true)]
[InlineData(19, false)]
[InlineData(20, true)]
[InlineData(29, false)]
[InlineData(30, true)]
public void VhsSerrationFallbackDiagnosticMatchesDetectorCadence(
    int detectorFieldCount,
    bool expected)
{
    AssertEqual(
        expected,
        TbcVhsSerrationLevels.ShouldLogVhsSerrationFallback(detectorFieldCount));
}

[Fact(DisplayName = "VBI serration span minimum preserves float64 bit semantics")]
public void VsyncSerrationSpanMinimumPreservesFloat64BitSemantics()
{
    double firstNan = BitConverter.UInt64BitsToDouble(0x7FF8000000000123UL);
    double secondNan = BitConverter.UInt64BitsToDouble(0xFFF8000000000456UL);
    double[][] inputs =
    [
        [3.0, 1.0, 2.0],
        [-0.0, 0.0],
        [0.0, -0.0],
        [1.0, firstNan, secondNan],
        [secondNan, firstNan]
    ];

    foreach (double[] values in inputs)
    {
        AssertEqual(
            BitConverter.DoubleToUInt64Bits(values.Min()),
            BitConverter.DoubleToUInt64Bits(VsyncSerrationDetector.MinimumFloat64(values)));
    }
}

[Fact(DisplayName = "VHS sync DC offset reuses an exact low-pass workspace")]
public void VhsSyncDcOffsetReusesExactLowPassWorkspace()
{
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 4_000_000.0,
        linePeriodUs: 64.0,
        hsyncPulseUs: 4.7,
        equalizingPulseUs: 2.35,
        vsyncPulseUs: 27.3);
    var frameSpec = new TbcFrameSpec(
        "PAL",
        OutputLineLength: 4,
        OutputLineCount: 2,
        OutputSampleRateHz: 4_000_000.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 100.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(frameSpec, converter),
        converter,
        "PAL",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: new SyncDetectionOptions(DetectLevels: true, LevelDetectDivisor: 1),
        decodeType: "vhs");

    double[] firstLowPass = [90.0, 130.0, 150.0];
    RfDecodedSpan firstSpan = pipeline.FieldSynchronizer.LevelAcquisition.PrepareSyncSpanFromLevels(
        new RfDecodedSpan(0, [], firstLowPass, firstLowPass, VideoLowPass: firstLowPass),
        (90.0, 130.0),
        usedSavedLevels: false).Span;
    AssertSequence([60.0, 100.0, 120.0], firstSpan.VideoLowPass!);
    AssertSequence([90.0, 130.0, 150.0], firstLowPass);
    AssertTrue(ReferenceEquals(firstLowPass, firstSpan.Video));
    double[] workspace = firstSpan.VideoLowPass!;

    double[] secondLowPass = [80.0, 120.0, 160.0];
    RfDecodedSpan secondSpan = pipeline.FieldSynchronizer.LevelAcquisition.PrepareSyncSpanFromLevels(
        new RfDecodedSpan(0, [], secondLowPass, secondLowPass, VideoLowPass: secondLowPass),
        (80.0, 120.0),
        usedSavedLevels: false).Span;
    AssertTrue(ReferenceEquals(workspace, secondSpan.VideoLowPass));
    AssertSequence([60.0, 100.0, 140.0], secondSpan.VideoLowPass!);
    AssertSequence([80.0, 120.0, 160.0], secondLowPass);
}

[Fact(DisplayName = "VHS debug mode hashes sync references")]
public void VhsDebugModeHashesSyncReferences()
{
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 4_000_000.0,
        linePeriodUs: 64.0,
        hsyncPulseUs: 4.7,
        equalizingPulseUs: 2.35,
        vsyncPulseUs: 27.3);
    var frameSpec = new TbcFrameSpec(
        "PAL",
        OutputLineLength: 4,
        OutputLineCount: 2,
        OutputSampleRateHz: 4_000_000.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var converter = new VideoOutputConverter(
        ire0: 100.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var diagnostics = new List<(string Level, string Message)>();
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(frameSpec, converter),
        converter,
        "PAL",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: new SyncDetectionOptions(DetectLevels: true, LevelDetectDivisor: 1),
        decodeType: "vhs",
        diagnosticLogger: (level, message) => diagnostics.Add((level, message)),
        debug: true);

    _ = CaptureException<TbcFieldDecodeRecoveryException>(() => pipeline.Decode(
        new RfDecodedSpan(0, [], [1.0, 2.0], [], VideoLowPass: [1.0, 2.0])));

    AssertEqual("DEBUG", diagnostics[0].Level);
    AssertEqual(
        "Hashed field sync reference a0e3efbd7ed4640a5e23bba9321a926d",
        diagnostics[0].Message);
}

[Fact(DisplayName = "CVBS auto-sync detects and applies field levels")]
public void CvbsAutoSyncDetectsAndAppliesFieldLevels()
{
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0);
    double[] video = Enumerable.Repeat(100.0, 320).ToArray();
    PaintPulse(video, 10, 10, -40.0);
    PaintPulse(video, 110, 10, -40.0);
    PaintPulse(video, 210, 10, -40.0);

    CvbsSyncLevels levels = CvbsSyncLevelDetector.Find(video, analyzer)
        ?? throw new InvalidOperationException("CVBS sync levels were not detected.");
    AssertClose(-40.0, levels.SyncLevel, 1e-12);
    AssertClose(100.0, levels.BlankLevel, 1e-12);

    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 4,
        OutputLineCount: 2,
        OutputSampleRateHz: 4_000_000.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var staticConverter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec, staticConverter),
        staticConverter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: new SyncDetectionOptions(
            DetectLevels: false,
            LevelDetectDivisor: 1,
            CvbsAutoSync: true));
    TbcDecodedField field = pipeline.Decode(new RfDecodedSpan(
        0,
        video,
        video,
        video,
        VideoLowPass: video));
    AssertTrue(field.OutputConverter is not null);
    AssertClose(100.0, field.OutputConverter!.Ire0, 1e-12);
    AssertClose(3.5, field.OutputConverter.HzIre, 1e-12);
    AssertEqual((ushort)256, field.Samples[0]);

    var noAutoPipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec, staticConverter),
        staticConverter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: SyncDetectionOptions.Disabled);
    TbcDecodedField staticField = noAutoPipeline.Decode(new RfDecodedSpan(0, video, video, video));
    AssertTrue(staticField.OutputConverter is null);

    double[] shiftedSync = new double[180];
    PaintPulse(shiftedSync, 20, 2, -20.0);
    PaintPulse(shiftedSync, 40, 2, -20.0);
    PaintPulse(shiftedSync, 60, 20, -20.0);
    PaintPulse(shiftedSync, 100, 2, -20.0);
    PaintPulse(shiftedSync, 120, 2, -20.0);
    IReadOnlyList<Pulse> initialPulses = PulseDetection.FindPulses(
        shiftedSync,
        high: -20.0,
        minimumSyncLength: 0,
        maximumSyncLength: 5000);
    CvbsPulseDetectionResult recalibrated = CvbsPulseDetector.Refine(
        shiftedSync,
        initialPulses,
        initialThreshold: -20.0,
        analyzer,
        staticConverter)
        ?? throw new InvalidOperationException("CVBS pulses were not recalibrated.");
    AssertTrue(recalibrated.Recalibrated);
    AssertClose(-10.0, recalibrated.Threshold, 1e-12);
    AssertEqual(5, recalibrated.Pulses.Count);

    const int clampLineLength = 200;
    const int clampLineCount = 20;
    var clampSpec = new TbcFrameSpec(
        "NTSC",
        clampLineLength,
        clampLineCount,
        OutputSampleRateHz: 4_000_000.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var measuredRenderer = new TbcFieldRenderer(
        clampSpec,
        staticConverter,
        cvbsClampAgc: new CvbsClampAgcOptions(Speed: 1.0, GainFactor: 1.0, SetGain: 1.0));
    double[] measuredVideo = Enumerable.Repeat(200.0, clampLineLength * clampLineCount).ToArray();
    for (int line = 0; line < clampLineCount; line++)
    {
        int lineBase = line * clampLineLength;
        for (int sample = lineBase + 12; sample < lineBase + 72; sample++)
        {
            measuredVideo[sample] = 60.0;
        }

        for (int sample = lineBase + 96; sample < lineBase + 164; sample++)
        {
            measuredVideo[sample] = 100.0;
        }
    }

    double[] measuredLocations = Enumerable.Range(0, clampLineCount + 1)
        .Select(line => line * (double)clampLineLength)
        .ToArray();
    measuredRenderer.RenderField(measuredVideo, measuredLocations);
    AssertTrue(measuredRenderer.LastCvbsSyncLevels.HasValue);
    AssertClose(60.0, measuredRenderer.LastCvbsSyncLevels!.Value.SyncLevel, 1e-12);
    AssertClose(100.0, measuredRenderer.LastCvbsSyncLevels.Value.BlankLevel, 1e-12);

    var measuredPipeline = new TbcFieldDecodePipeline(
        analyzer,
        measuredRenderer,
        staticConverter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: new SyncDetectionOptions(
            DetectLevels: false,
            LevelDetectDivisor: 1,
            CvbsAutoSync: true),
        decodeType: "cvbs");
    double[] nextField = Enumerable.Repeat(100.0, 5_000).ToArray();
    PaintPulse(nextField, 10, 10, 0.0);
    PaintPulse(nextField, 110, 10, 60.0);
    PaintPulse(nextField, 210, 10, 60.0);
    PaintTestVBlank(nextField, line0: 310, isFirstField: true, system: "NTSC");
    for (int sample = 0; sample < nextField.Length; sample++)
    {
        if (nextField[sample] == -40.0)
        {
            nextField[sample] = 60.0;
        }
    }

    for (int line = 11; line <= 34; line++)
    {
        PaintPulse(nextField, 310 + (line * 100), 10, 60.0);
    }

    CvbsSyncLevels crudeNextLevels = CvbsSyncLevelDetector.Find(nextField, analyzer)
        ?? throw new InvalidOperationException("Expected crude CVBS levels for the next field.");
    AssertClose(0.0, crudeNextLevels.SyncLevel, 1e-12);
    TbcDecodedField measuredField = measuredPipeline.Decode(new RfDecodedSpan(
        0,
        nextField,
        nextField,
        nextField,
        VideoLowPass: nextField));
    AssertTrue(measuredField.OutputConverter is not null);
    AssertClose(100.0, measuredField.OutputConverter!.Ire0, 1e-12);
    AssertClose(1.0, measuredField.OutputConverter.HzIre, 1e-12);
    AssertEqual(90, measuredField.SyncConfidence);
    AssertEqual<int?>(90, measuredPipeline.CaptureState().SyncHistory.PreviousSyncConfidence);
}

[Fact(DisplayName = "CVBS clamp AGC levels follow upstream speculative decode delay")]
public void CvbsClampAgcLevelsFollowSpeculativeDecodeDelay()
{
    const int lineLength = 200;
    const int lineCount = 20;
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0);
    var frameSpec = new TbcFrameSpec(
        "NTSC",
        lineLength,
        lineCount,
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
    var renderer = new TbcFieldRenderer(
        frameSpec,
        converter,
        cvbsClampAgc: new CvbsClampAgcOptions(Speed: 1.0, GainFactor: 1.0, SetGain: 1.0));
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        renderer,
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        syncDetectionOptions: new SyncDetectionOptions(
            DetectLevels: false,
            LevelDetectDivisor: 1,
            CvbsAutoSync: true),
        decodeType: "cvbs");
    double[] lineLocations = Enumerable.Range(0, lineCount + 1)
        .Select(line => line * (double)lineLength)
        .ToArray();

    static double[] BuildClampField(double syncLevel, double blankLevel)
    {
        double[] samples = Enumerable.Repeat(200.0, lineLength * lineCount).ToArray();
        for (int line = 0; line < lineCount; line++)
        {
            int lineBase = line * lineLength;
            Array.Fill(samples, syncLevel, lineBase + 12, 60);
            Array.Fill(samples, blankLevel, lineBase + 96, 68);
        }

        return samples;
    }

    double[] decodeVideo = Enumerable.Repeat(100.0, 5_000).ToArray();
    PaintPulse(decodeVideo, 10, 10, -40.0);
    PaintPulse(decodeVideo, 110, 10, -40.0);
    PaintPulse(decodeVideo, 210, 10, -40.0);
    PaintTestVBlank(decodeVideo, line0: 310, isFirstField: true, system: "NTSC");
    for (int line = 11; line <= 34; line++)
    {
        PaintPulse(decodeVideo, 310 + (line * 100), 10, -40.0);
    }

    CvbsSyncLevels detected = CvbsSyncLevelDetector.Find(decodeVideo, analyzer)
        ?? throw new InvalidOperationException("Expected CVBS levels for the speculative field.");
    renderer.RenderField(BuildClampField(syncLevel: 60.0, blankLevel: 100.0), lineLocations);

    TbcDecodedField first = pipeline.Decode(new RfDecodedSpan(
        0,
        decodeVideo,
        decodeVideo,
        decodeVideo,
        VideoLowPass: decodeVideo));
    AssertTrue(first.OutputConverter is not null);
    AssertClose(detected.BlankLevel, first.OutputConverter!.Ire0, 1e-12);
    AssertClose(
        (detected.BlankLevel - detected.SyncLevel) / 40.0,
        first.OutputConverter.HzIre,
        1e-12);
    TbcFieldDecodeState afterFirst = pipeline.CaptureState();
    AssertClose(60.0, afterFirst.DelayedCvbsSyncLevels!.Value.SyncLevel, 1e-12);
    AssertClose(100.0, afterFirst.DelayedCvbsSyncLevels.Value.BlankLevel, 1e-12);

    renderer.RenderField(BuildClampField(syncLevel: 20.0, blankLevel: 180.0), lineLocations);
    SyncPreparedSpan preparedSecond = pipeline.PrepareSyncSpan(
        new RfDecodedSpan(
            0,
            decodeVideo,
            decodeVideo,
            decodeVideo,
            VideoLowPass: decodeVideo),
        explicitThreshold: null);
    VideoOutputConverter? delayedConverter = preparedSecond.ConverterOverride;
    AssertTrue(delayedConverter is not null);
    AssertClose(100.0, delayedConverter!.Ire0, 1e-12);
    AssertClose(1.0, delayedConverter.HzIre, 1e-12);
    AssertClose(20.0, renderer.LastCvbsSyncLevels!.Value.SyncLevel, 1e-12);
    AssertEqual(afterFirst.DelayedCvbsSyncLevels, pipeline.CaptureState().DelayedCvbsSyncLevels);

    pipeline.FieldSynchronizer.Tracking.DelayedCvbsSyncLevels = (20.0, 180.0);
    pipeline.SyncRecovery.History.CommitSyncConfidence(12);
    pipeline.RestoreStateForRetry(afterFirst);
    AssertEqual(afterFirst.DelayedCvbsSyncLevels, pipeline.CaptureState().DelayedCvbsSyncLevels);
    AssertEqual(afterFirst.SyncHistory.PreviousSyncConfidence, pipeline.CaptureState().SyncHistory.PreviousSyncConfidence);
}

[Fact(DisplayName = "LD sync calibration matches upstream retry and pulse windows")]
public void LaserDiscSyncCalibrationMatchesUpstream()
{
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 2.0,
        vsyncPulseUs: 20.0);
    var converter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);

    double[] shiftedSync = new double[180];
    PaintPulse(shiftedSync, 20, 2, -20.0);
    PaintPulse(shiftedSync, 40, 2, -20.0);
    PaintPulse(shiftedSync, 60, 20, -20.0);
    PaintPulse(shiftedSync, 100, 2, -20.0);
    PaintPulse(shiftedSync, 120, 2, -20.0);
    IReadOnlyList<Pulse> initialPulses = PulseDetection.FindPulses(
        shiftedSync,
        high: -20.0,
        minimumSyncLength: 0,
        maximumSyncLength: 5000);
    CvbsPulseDetectionResult laserDiscPulses = CvbsPulseDetector.RefineLaserDisc(
        shiftedSync,
        initialPulses,
        initialThreshold: -20.0,
        analyzer,
        converter)
        ?? throw new InvalidOperationException("LD pulses were not recalibrated.");
    AssertTrue(laserDiscPulses.Recalibrated);
    AssertClose(-10.0, laserDiscPulses.Threshold, 1e-12);
    AssertEqual(5, laserDiscPulses.Pulses.Count);

    double[] threeMicrosecondEqualizing = new double[180];
    PaintPulse(threeMicrosecondEqualizing, 20, 3, -20.0);
    PaintPulse(threeMicrosecondEqualizing, 40, 3, -20.0);
    PaintPulse(threeMicrosecondEqualizing, 60, 20, -20.0);
    PaintPulse(threeMicrosecondEqualizing, 100, 3, -20.0);
    PaintPulse(threeMicrosecondEqualizing, 120, 3, -20.0);
    IReadOnlyList<Pulse> wideEqualizingPulses = PulseDetection.FindPulses(
        threeMicrosecondEqualizing,
        high: -20.0,
        minimumSyncLength: 0,
        maximumSyncLength: 5000);
    CvbsPulseDetectionResult cvbsWide = CvbsPulseDetector.Refine(
        threeMicrosecondEqualizing,
        wideEqualizingPulses,
        initialThreshold: -20.0,
        analyzer,
        converter)!;
    CvbsPulseDetectionResult ldWide = CvbsPulseDetector.RefineLaserDisc(
        threeMicrosecondEqualizing,
        wideEqualizingPulses,
        initialThreshold: -20.0,
        analyzer,
        converter)!;
    AssertEqual(5, cvbsWide.Pulses.Count);
    AssertTrue(double.IsNaN(ldWide.Threshold));
    AssertEqual(0, ldWide.Pulses.Count);

    var retryConverter = new VideoOutputConverter(
        ire0: 100.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var pipelineAnalyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0);
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 4,
        OutputLineCount: 20,
        OutputSampleRateHz: 4_000_000.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var pipeline = new TbcFieldDecodePipeline(
        pipelineAnalyzer,
        new TbcFieldRenderer(spec, retryConverter),
        retryConverter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        decodeLaserDiscVbi: true,
        decodeType: "ld");
    double[] video = new double[4_000];
    PaintPulse(video, 10, 10, -40.0);
    PaintPulse(video, 110, 10, -40.0);
    PaintTestVBlank(video, line0: 210, isFirstField: true, system: "NTSC");
    for (int line = 11; line <= 34; line++)
    {
        PaintPulse(video, 210 + (line * 100), 10, -40.0);
    }

    TbcDecodedField field = pipeline.Decode(new RfDecodedSpan(
        0,
        video,
        video,
        video,
        VideoLowPass: video));
    AssertTrue(field.OutputConverter is not null);
    AssertClose(0.0, field.OutputConverter!.Ire0, 1e-12);
    AssertClose(-20.0, field.SyncThresholdHz, 1e-12);
}

[Fact(DisplayName = "LD HSync refinement matches the legacy v0.4.0 field path")]
public void LaserDiscHSyncRefinementMatchesLegacyFieldPath()
{
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 4.0,
        equalizingPulseUs: 2.0,
        vsyncPulseUs: 20.0);
    var converter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 4,
        OutputLineCount: 7,
        OutputSampleRateHz: 4_000_000.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec, converter),
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        hSyncRefineOptions: HSyncRefineOptions.Disabled,
        decodeLaserDiscVbi: true,
        decodeType: "ld");

    double[] lowPass = new double[800];
    for (int line = 0; line < 8; line++)
    {
        PaintPulse(lowPass, 20 + (line * 100), 4, -40.0);
    }

    lowPass[225] = 100.0;
    var locations = new LineLocationResult(
        Enumerable.Range(0, 8).Select(line => 20.0 + (line * 100.0)).ToArray(),
        new bool[8]);
    var span = new RfDecodedSpan(0, [], lowPass, lowPass, VideoLowPass: lowPass);
    LineLocationResult refined = pipeline.HSyncRefiner.Refine(span, locations, converter, -20.0);

    AssertClose(19.5, refined.Locations[0], 1e-12);
    AssertClose(119.5, refined.Locations[1], 1e-12);
    AssertClose(220.0, refined.Locations[2], 1e-12);
    AssertTrue(refined.Filled[2]);
    for (int line = 3; line <= 6; line++)
    {
        AssertClose(locations.Locations[line], refined.Locations[line], 1e-12);
        AssertTrue(refined.Filled[line]);
    }

    AssertClose(719.5, refined.Locations[7], 1e-12);
}

[Fact(DisplayName = "VHS right HSync refinement validates dynamically but preserves the initial crossing")]
public void VhsRightHSyncRefinementPreservesInitialCrossing()
{
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 10_000_000.0,
        linePeriodUs: 10.0,
        hsyncPulseUs: 5.0,
        equalizingPulseUs: 2.5,
        vsyncPulseUs: 8.0);
    var converter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 4,
        OutputLineCount: 7,
        OutputSampleRateHz: 4_000_000.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec, converter),
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        hSyncRefineOptions: HSyncRefineOptions.Default,
        decodeType: "vhs");

    double[] lowPass = Enumerable.Repeat(20.0, 900).ToArray();
    for (int line = 0; line < 8; line++)
    {
        PaintPulse(lowPass, 101 + (line * 100), 50, -40.0);
    }

    var locations = new LineLocationResult(
        Enumerable.Range(0, 8).Select(line => 101.0 + (line * 100.0)).ToArray(),
        new bool[8]);
    var span = new RfDecodedSpan(0, [], lowPass, lowPass, VideoLowPass: lowPass);
    LineLocationResult refined = pipeline.HSyncRefiner.Refine(span, locations, converter, -20.0);

    // Release 4.0 validates against the measured -10 midpoint crossing at 150.5,
    // but computes the recovered line from the initial -20 crossing at 150 1/3.
    AssertClose(100.89583333333333, refined.Locations[0], 1e-12);
}

[Fact(DisplayName = "VHS right HSync validates against a failed provisional left crossing")]
public void VhsRightHSyncUsesFailedProvisionalLeftCrossingAsReference()
{
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 10_000_000.0,
        linePeriodUs: 10.0,
        hsyncPulseUs: 5.0,
        equalizingPulseUs: 2.5,
        vsyncPulseUs: 8.0);
    var converter = new VideoOutputConverter(
        ire0: 0.0,
        hzIre: 1.0,
        outputZero: 256,
        vsyncIre: -40.0,
        outputScale: 10.0);
    var spec = new TbcFrameSpec(
        "NTSC",
        OutputLineLength: 4,
        OutputLineCount: 7,
        OutputSampleRateHz: 4_000_000.0,
        ColourBurstStart: null,
        ColourBurstEnd: null,
        ActiveVideoStart: null,
        ActiveVideoEnd: null);
    var pipeline = new TbcFieldDecodePipeline(
        analyzer,
        new TbcFieldRenderer(spec, converter),
        converter,
        "NTSC",
        TbcDropoutDetectionOptions.Disabled,
        hSyncRefineOptions: HSyncRefineOptions.Default,
        decodeType: "vhs");

    double[] lowPass = Enumerable.Repeat(20.0, 900).ToArray();
    for (int line = 0; line < 8; line++)
    {
        int lineOffset = line * 100;
        Array.Fill(lowPass, -40.0, 91 + lineOffset, 34);
        Array.Fill(lowPass, -10.0, 125 + lineOffset, 6);
        Array.Fill(lowPass, -40.0, 131 + lineOffset, 3);
        Array.Fill(lowPass, 40.0, 134 + lineOffset, 16);
    }

    var locations = new LineLocationResult(
        Enumerable.Range(0, 8).Select(line => 101.0 + (line * 100.0)).ToArray(),
        new bool[8]);
    var span = new RfDecodedSpan(0, [], lowPass, lowPass, VideoLowPass: lowPass);
    LineLocationResult refined = pipeline.HSyncRefiner.Refine(span, locations, converter, -20.0);

    AssertClose(locations.Locations[0], refined.Locations[0], 1e-12);
    AssertTrue(refined.Filled[0]);
}

[Fact(DisplayName = "sync analyzer classifies pulses and builds line locations")]
public void SyncAnalyzerClassifiesPulsesAndBuildsLineLocations()
{
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 10_000_000.0,
        linePeriodUs: 10.0,
        hsyncPulseUs: 4.0,
        equalizingPulseUs: 2.0,
        vsyncPulseUs: 8.0);
    AssertClose(100.0, analyzer.NominalLineLength, 1e-12);

    double[] reference = Enumerable.Repeat(10.0, 800).ToArray();
    PaintPulse(reference, 100, 40, -10.0);
    PaintPulse(reference, 200, 40, -10.0);
    PaintPulse(reference, 300, 20, -10.0);
    PaintPulse(reference, 350, 80, -10.0);
    PaintPulse(reference, 500, 40, -10.0);
    PaintPulse(reference, 600, 40, -10.0);
    PaintPulse(reference, 700, 40, -10.0);

    IReadOnlyList<Pulse> rawPulses = analyzer.FindRawPulses(reference, threshold: 0.0, minimumPulseUs: 1.0, maximumPulseUs: 10.0);
    AssertEqual(7, rawPulses.Count);
    AssertEqual(new Pulse(100, 40), rawPulses[0]);
    AssertEqual(new Pulse(350, 80), rawPulses[3]);

    SyncTiming timing = analyzer.EstimateTiming(rawPulses);
    AssertClose(40.0, timing.HSyncMedian, 1e-12);
    AssertTrue(timing.HSync.Contains(40));
    AssertTrue(timing.Equalizing.Contains(20));
    AssertTrue(timing.VSync.Contains(80));

    var tapeAnalyzer = new SyncAnalyzer(
        sampleRateHz: 10_000_000.0,
        linePeriodUs: 10.0,
        hsyncPulseUs: 4.0,
        equalizingPulseUs: 2.0,
        vsyncPulseUs: 8.0,
        hsyncToleranceUs: 0.7,
        equalizingToleranceUs: 0.9);
    SyncTiming tapeTiming = tapeAnalyzer.EstimateTiming(rawPulses);
    AssertFalse(timing.HSync.Contains(34));
    AssertTrue(tapeTiming.HSync.Contains(34));
    AssertFalse(timing.Equalizing.Contains(12));
    AssertTrue(tapeTiming.Equalizing.Contains(12));
    AssertClose(0.7, tapeAnalyzer.HSyncToleranceUs, 1e-12);
    AssertClose(0.9, tapeAnalyzer.EqualizingToleranceUs, 1e-12);

    IReadOnlyList<ClassifiedSyncPulse> classified = analyzer.ClassifyPulses(rawPulses, timing);
    AssertEqual(7, classified.Count);
    AssertEqual(SyncPulseKind.HSync, classified[0].Kind);
    AssertEqual(SyncPulseKind.Equalizing, classified[2].Kind);
    AssertEqual(SyncPulseKind.VSync, classified[3].Kind);
    AssertClose(100.0, analyzer.ComputeMeanLineLength(classified), 1e-12);

    ClassifiedSyncPulse[] sparse =
    [
        new(SyncPulseKind.HSync, new Pulse(100, 40), false),
        new(SyncPulseKind.HSync, new Pulse(200, 40), true),
        new(SyncPulseKind.HSync, new Pulse(500, 40), true),
        new(SyncPulseKind.HSync, new Pulse(700, 40), true)
    ];
    LineLocationResult locations = analyzer.BuildLineLocations(
        sparse,
        line0Location: 100.0,
        meanLineLength: 100.0,
        processedLines: 7,
        hsyncToleranceLines: 0.1);
    AssertSequence([100, 200, 300, 400, 500, 600, 700], locations.Locations);
    AssertFalse(locations.Filled[0]);
    AssertTrue(locations.Filled[2]);
    AssertTrue(locations.Filled[5]);

    ClassifiedSyncPulse[] nearestFit =
    [
        new(SyncPulseKind.HSync, new Pulse(100, 40), false),
        new(SyncPulseKind.HSync, new Pulse(190, 40), true),
        new(SyncPulseKind.HSync, new Pulse(310, 40), true),
        new(SyncPulseKind.HSync, new Pulse(410, 40), true)
    ];
    LineLocationResult upstreamLocations = analyzer.BuildUpstreamLineLocations(
        nearestFit,
        referencePulse: 100.0,
        referenceLine: 0,
        meanLineLength: 100.0,
        processedLines: 4);
    AssertSequence([100, 190, 310, 400], upstreamLocations.Locations);
    AssertTrue(upstreamLocations.Filled.All(filled => !filled));

    ClassifiedSyncPulse[] equalDistancePulses =
    [
        new(SyncPulseKind.HSync, new Pulse(90, 40), true),
        new(SyncPulseKind.HSync, new Pulse(110, 40), true),
        new(SyncPulseKind.HSync, new Pulse(300, 40), true)
    ];
    LineLocationResult equalDistanceLocations = analyzer.BuildUpstreamLineLocations(
        equalDistancePulses,
        referencePulse: 100.0,
        referenceLine: 0,
        meanLineLength: 100.0,
        processedLines: 1,
        preferEarlierPulseOnEqualDistance: true);
    AssertSequence([90], equalDistanceLocations.Locations);

    FormatParameterSet palVhs = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    SyncAnalyzer fromParams = SyncAnalyzer.FromParameters(palVhs, sampleRateHz: 40_000_000.0);
    AssertClose(2560.0, fromParams.NominalLineLength, 1e-12);
    AssertEqual(5, fromParams.NumPulses);
    FormatParameterSet ntscLd = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: false);
    SyncAnalyzer ntscLdFromParams = SyncAnalyzer.FromParameters(ntscLd, sampleRateHz: 40_000_000.0);
    AssertClose(2542.0, ntscLdFromParams.NominalLineLength, 1e-12);
    AssertClose(2542.0 / 40.0, ntscLdFromParams.LinePeriodUs, 1e-12);
    SyncAnalyzer tapeFromParams = SyncAnalyzer.FromParameters(
        palVhs,
        sampleRateHz: 40_000_000.0,
        hsyncToleranceUs: 0.7,
        equalizingToleranceUs: 0.9);
    AssertClose(0.7, tapeFromParams.HSyncToleranceUs, 1e-12);
    AssertClose(0.9, tapeFromParams.EqualizingToleranceUs, 1e-12);
}

[Fact(DisplayName = "VHS timing preserves v0.4.0 empty HSync median units")]
public void VhsTimingPreservesV040EmptyHSyncMedianUnits()
{
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 40_000_000.0,
        linePeriodUs: 63.55,
        hsyncPulseUs: 4.7,
        equalizingPulseUs: 2.3,
        vsyncPulseUs: 27.1,
        hsyncToleranceUs: 0.7,
        equalizingToleranceUs: 0.9);
    Pulse[] noisePulses =
    [
        new(100, 17),
        new(200, 23),
        new(300, 294),
        new(700, 50),
        new(900, 12)
    ];

    SyncTiming standard = analyzer.EstimateTiming(noisePulses);
    SyncTiming v040 = analyzer.EstimateTiming(
        noisePulses,
        preserveVhsEmptyHSyncMedianUnits: true);

    AssertClose(188.0, standard.HSyncMedian, 1e-12);
    AssertClose(4.7, v040.HSyncMedian, 1e-12);
    AssertFalse(standard.HSync.Contains(17));
    AssertTrue(v040.HSync.Contains(17));
    AssertTrue(v040.HSync.Contains(23));
    AssertTrue(v040.HSync.Contains(12));
    AssertFalse(v040.HSync.Contains(50));
}

[Fact(DisplayName = "VHS file frame status uses unrounded v0.4.0 read location")]
public void VhsFileFrameStatusUsesUnroundedV040ReadLocation()
{
    const double sampleRateHz = 40_000_000.0;
    const double framesPerSecond = 30_000.0 / 1_001.0;
    double samplesPerField = ((int)(sampleRateHz / (framesPerSecond * 2.0))) + 1;
    long startSample = checked((long)Math.Floor(209.96 * samplesPerField));
    double roundedDiskLocation = Math.Round(
        (startSample / samplesPerField) * 10.0,
        MidpointRounding.ToEven) / 10.0;

    AssertEqual(210.0, roundedDiskLocation);
    AssertEqual(105, checked((int)Math.Floor(roundedDiskLocation / 2.0)));
    AssertEqual(
        104,
        TbcFieldSequenceDecodeEngine.ComputeRawFileFrame(
            startSample,
            sampleRateHz,
            framesPerSecond));
}

[Fact(DisplayName = "vblank sync resolver matches upstream distance consensus")]
public void VBlankSyncResolverMatchesUpstreamDistanceConsensus()
{
    var pulses = new List<ClassifiedSyncPulse>
    {
        Sync(SyncPulseKind.HSync, 0),
        Sync(SyncPulseKind.HSync, 100)
    };
    for (int sample = 200; sample <= 450; sample += 50)
    {
        pulses.Add(Sync(SyncPulseKind.Equalizing, sample));
    }

    for (int sample = 500; sample <= 750; sample += 50)
    {
        pulses.Add(Sync(SyncPulseKind.VSync, sample));
    }

    for (int sample = 800; sample <= 1_050; sample += 50)
    {
        pulses.Add(Sync(SyncPulseKind.Equalizing, sample));
    }

    pulses.Add(Sync(SyncPulseKind.HSync, 1_100));
    pulses.Add(Sync(SyncPulseKind.HSync, 1_200));

    VBlankPulseGroup group = VBlankSyncResolver.FindFirstGroup(pulses)!;
    AssertClose(100.0, group.PreviousHSync, 1e-12);
    AssertClose(200.0, group.Equalizing1Start, 1e-12);
    AssertClose(500.0, group.VSyncStart!.Value, 1e-12);
    AssertClose(800.0, group.Equalizing2Start, 1e-12);
    AssertClose(1_050.0, group.Equalizing2End, 1e-12);
    AssertClose(1_100.0, group.FollowingHSync, 1e-12);
    AssertTrue(VBlankSyncResolver.HasValidStateMachineTiming(group, 100.0, 6));

    VBlankSyncEstimate estimate = VBlankSyncResolver.EstimateLine0(
        pulses,
        group,
        meanLineLength: 100.0,
        system: "NTSC",
        numEqualizingPulses: 6,
        isFirstField: true,
        currentFieldLines: 263)!;
    AssertClose(100.0, estimate.Line0Location, 1e-12);
    AssertClose(1_100.0, estimate.FirstHSyncLocation, 1e-12);
    AssertClose(10.0, estimate.FirstHSyncLine, 1e-12);
    AssertEqual(6, estimate.ValidDistanceCount);

    AssertClose(
        26_450.0,
        VBlankSyncResolver.NextFieldLocation(
            system: "NTSC",
            numEqualizingPulses: 6,
            isFirstField: true,
            currentFieldLines: 263,
            meanLineLength: 100.0,
            firstHSyncLocation: 1_100.0),
        1e-12);
    AssertClose(
        26_500.0,
        VBlankSyncResolver.NextFieldLocation(
            system: "NTSC",
            numEqualizingPulses: 6,
            isFirstField: false,
            currentFieldLines: 263,
            meanLineLength: 100.0,
            firstHSyncLocation: 1_100.0),
        1e-12);
    AssertClose(
        31_400.0,
        VBlankSyncResolver.NextFieldLocation(
            system: "PAL",
            numEqualizingPulses: 5,
            isFirstField: true,
            currentFieldLines: 312,
            meanLineLength: 100.0,
            firstHSyncLocation: 900.0),
        1e-12);
    AssertClose(
        31_350.0,
        VBlankSyncResolver.NextFieldLocation(
            system: "PAL",
            numEqualizingPulses: 5,
            isFirstField: false,
            currentFieldLines: 313,
            meanLineLength: 100.0,
            firstHSyncLocation: 900.0),
        1e-12);

    double criticalOffset = TbcFieldReadPosition.ComputeVhsNextFieldOffsetSamples(
        system: "PAL",
        numEqualizingPulses: 5,
        isFirstField: true,
        currentFieldLines: 312,
        meanLineLength: 2555.079207920792,
        firstHSyncLocation: 83716.87187144942,
        nominalLineLength: 2560.0,
        inputBlockCutSamples: 1024);
    AssertClose(843560.030287291, criticalOffset, 1e-9);
    long criticalNextStart = 290_826_240
        + (long)Math.Round(criticalOffset, MidpointRounding.AwayFromZero);
    AssertEqual(291_669_800L, criticalNextStart);
    DecodeSession criticalSession = DecodeSessionFactory.Create(Parse(
        CliSpecs.Vhs,
        ["--system", "pal", "--frequency", "40", "input.lds", "out"]));
    DecodeReadWindow criticalWindow = DecodeReadWindowPlanner.Resolve(
        criticalSession,
        criticalNextStart,
        criticalSession.BlockLength);
    AssertEqual(291_655_680L, criticalWindow.StartSample);

    VBlankPulseGroup lastGroup = new(
        PreviousHSync: 26_400,
        Equalizing1Start: 26_450,
        VSyncStart: 26_750,
        Equalizing2Start: 27_050,
        Equalizing2End: 27_300,
        FollowingHSync: 27_400);
    VBlankSyncConsensus consensus = VBlankSyncResolver.EstimateLine0FromGroups(
        pulses,
        group,
        lastGroup,
        meanLineLength: 100.0,
        system: "NTSC",
        numEqualizingPulses: 6,
        isFirstField: true,
        currentFieldLines: 263);
    AssertTrue(consensus.First is not null);
    AssertTrue(consensus.Last is not null);
    AssertTrue(consensus.Combined is not null);
    AssertClose(100.0, consensus.Combined!.Line0Location, 1e-12);
    AssertClose(1_100.0, consensus.Combined.FirstHSyncLocation, 1e-12);
    AssertEqual(28, consensus.Combined.ValidDistanceCount);

    VBlankPulseGroup conflictingLast = lastGroup with
    {
        PreviousHSync = lastGroup.PreviousHSync + 60,
        Equalizing1Start = lastGroup.Equalizing1Start + 60,
        VSyncStart = lastGroup.VSyncStart + 60,
        Equalizing2Start = lastGroup.Equalizing2Start + 60,
        Equalizing2End = lastGroup.Equalizing2End + 60,
        FollowingHSync = lastGroup.FollowingHSync + 60
    };
    VBlankSyncConsensus conflict = VBlankSyncResolver.EstimateLine0FromGroups(
        pulses,
        group,
        conflictingLast,
        meanLineLength: 100.0,
        system: "NTSC",
        numEqualizingPulses: 6,
        isFirstField: true,
        currentFieldLines: 263);
    AssertTrue(conflict.First is not null);
    AssertTrue(conflict.Last is not null);
    AssertEqual<VBlankSyncEstimate?>(null, conflict.Combined);

    ClassifiedSyncPulse[] partialLastVBlank =
    [
        Sync(SyncPulseKind.HSync, 0),
        Sync(SyncPulseKind.Equalizing, 26_350, inOrder: false),
        Sync(SyncPulseKind.VSync, 26_650),
        Sync(SyncPulseKind.EqualizingSecond, 26_950, inOrder: false),
        Sync(SyncPulseKind.EqualizingSecond, 27_200, inOrder: false),
        Sync(SyncPulseKind.HSync, 27_250)
    ];
    VBlankSyncConsensus partialConsensus = VBlankSyncResolver.EstimateLine0FromTransitions(
        partialLastVBlank,
        meanLineLength: 100.0,
        system: "NTSC",
        numEqualizingPulses: 6,
        isFirstField: true,
        currentFieldLines: 263,
        firstFieldLines: 263);
    AssertEqual<VBlankSyncEstimate?>(null, partialConsensus.First);
    AssertTrue(partialConsensus.Last is not null);
    AssertClose(0.0, partialConsensus.Last!.Line0Location, 1e-12);
    AssertClose(1_000.0, partialConsensus.Last.FirstHSyncLocation, 1e-12);
    AssertEqual(1, partialConsensus.Last.ValidDistanceCount);

    ClassifiedSyncPulse[] incomplete =
    [
        Sync(SyncPulseKind.HSync, 0),
        Sync(SyncPulseKind.Equalizing, 50),
        Sync(SyncPulseKind.VSync, 100),
        Sync(SyncPulseKind.HSync, 150)
    ];
    AssertEqual<VBlankPulseGroup?>(null, VBlankSyncResolver.FindFirstGroup(incomplete));

    ClassifiedSyncPulse[] partialFirstCompleteLast =
    [
        Sync(SyncPulseKind.HSync, 50_000),
        Sync(SyncPulseKind.Equalizing, 60_394, inOrder: false),
        Sync(SyncPulseKind.VSync, 61_673),
        Sync(SyncPulseKind.EqualizingSecond, 68_067),
        Sync(SyncPulseKind.EqualizingSecond, 73_182),
        Sync(SyncPulseKind.HSync, 75_725),
        Sync(SyncPulseKind.HSync, 853_847),
        Sync(SyncPulseKind.Equalizing, 855_126),
        Sync(SyncPulseKind.VSync, 861_522),
        Sync(SyncPulseKind.EqualizingSecond, 867_915),
        Sync(SyncPulseKind.EqualizingSecond, 873_032),
        Sync(SyncPulseKind.HSync, 874_310)
    ];
    VBlankSyncConsensus partialFirstConsensus = VBlankSyncResolver.EstimateLine0FromTransitions(
        partialFirstCompleteLast,
        meanLineLength: 2_558.3311258278145,
        system: "PAL",
        numEqualizingPulses: 5,
        isFirstField: false,
        currentFieldLines: 313,
        firstFieldLines: 312);
    AssertTrue(TbcLine0Consensus.UsesTransitionVBlankConsensus("vhs"));
    AssertFalse(TbcLine0Consensus.UsesTransitionVBlankConsensus("cvbs"));
    AssertFalse(TbcLine0Consensus.UsesTransitionVBlankConsensus("ld"));
    AssertEqual(3, partialFirstConsensus.First!.ValidDistanceCount);
    AssertEqual(6, partialFirstConsensus.Last!.ValidDistanceCount);
    AssertTrue(partialFirstConsensus.Combined is not null);
    AssertTrue(partialFirstConsensus.Combined!.Line0Location < 100_000.0);

    var shortTapeBlank = new List<ClassifiedSyncPulse> { Sync(SyncPulseKind.HSync, 0) };
    for (int pulse = 0; pulse < 5; pulse++)
    {
        shortTapeBlank.Add(Sync(SyncPulseKind.Equalizing, 50 + (pulse * 50)));
    }

    shortTapeBlank.Add(Sync(SyncPulseKind.VSync, 300));
    for (int pulse = 0; pulse < 5; pulse++)
    {
        shortTapeBlank.Add(Sync(SyncPulseKind.Equalizing, 350 + (pulse * 50)));
    }

    shortTapeBlank.Add(Sync(SyncPulseKind.HSync, 600));
    AssertTrue(VBlankSyncResolver.FindFirstGroup(shortTapeBlank, blankLengthThreshold: 9) is not null);
    AssertEqual<VBlankPulseGroup?>(null, VBlankSyncResolver.FindFirstGroup(shortTapeBlank, blankLengthThreshold: 12));
    AssertThrows<ArgumentOutOfRangeException>(() => VBlankSyncResolver.FindFirstGroup(shortTapeBlank, blankLengthThreshold: -1));

    VBlankPulseGroup compressed = new(
        PreviousHSync: 0,
        Equalizing1Start: 50,
        VSyncStart: 100,
        Equalizing2Start: 150,
        Equalizing2End: 150,
        FollowingHSync: 200);
    AssertFalse(VBlankSyncResolver.HasValidStateMachineTiming(compressed, 100.0, 6));
    AssertTrue(TbcLine0Consensus.ShouldRetainVBlankGroup("vhs", compressed, 100.0, 6));
    AssertFalse(TbcLine0Consensus.ShouldRetainVBlankGroup("cvbs", compressed, 100.0, 6));
    AssertFalse(TbcLine0Consensus.ShouldRetainVBlankGroup("ld", compressed, 100.0, 6));
}

[Fact(DisplayName = "PAL CVBS initial second field uses Release 4.0 local vblank anchor")]
public void PalCvbsInitialSecondFieldUsesReleaseFourLocalVblankAnchor()
{
    var group = new VBlankPulseGroup(
        PreviousHSync: 88_577,
        Equalizing1Start: 89_857,
        VSyncStart: 96_257,
        Equalizing2Start: 102_657,
        Equalizing2End: 107_777,
        FollowingHSync: 110_337);

    Line0Resolution resolution = TbcLine0Consensus.TryResolveInitialPalSecondFieldLine0(
        decodeType: "cvbs",
        system: "PAL",
        hasPreviousSync: false,
        firstVBlank: group,
        numEqualizingPulses: 5,
        nominalLineLength: 2_560.0,
        estimatedFirstField: false)!;
    AssertClose(87_297.0, resolution.Location, 0.0);
    AssertClose(110_337.0, resolution.FirstHSyncLocation, 0.0);
    AssertEqual(90, resolution.InitialSyncConfidence);

    VBlankSyncEstimate firstField = TbcLine0Consensus.TryResolvePalDirectLocalVBlankEstimate(
        decodeType: "cvbs",
        system: "PAL",
        firstVBlank: group with { VSyncStart = 32_256 },
        numEqualizingPulses: 5,
        nominalLineLength: 2_560.0,
        isFirstField: true)!;
    AssertClose(24_576.0, firstField.Line0Location, 0.0);
    AssertClose(45_056.0, firstField.FirstHSyncLocation, 0.0);
    AssertEqual<Line0Resolution?>(
        null,
        TbcLine0Consensus.TryResolveInitialPalSecondFieldLine0(
            decodeType: "cvbs",
            system: "PAL",
            hasPreviousSync: true,
            firstVBlank: group,
            numEqualizingPulses: 5,
            nominalLineLength: 2_560.0,
            estimatedFirstField: false));
}

[Fact(DisplayName = "PAL LD initial second field uses Release 4.0 firstFieldH anchor")]
public void PalLaserDiscInitialSecondFieldUsesReleaseFourFirstFieldHAnchor()
{
    var group = new VBlankPulseGroup(
        PreviousHSync: 88_577,
        Equalizing1Start: 89_857,
        VSyncStart: 96_257,
        Equalizing2Start: 102_657,
        Equalizing2End: 107_777,
        FollowingHSync: 110_337);

    Line0Resolution resolution = TbcLine0Consensus.TryResolveInitialPalSecondFieldLine0(
        decodeType: "ld",
        system: "PAL",
        hasPreviousSync: false,
        firstVBlank: group,
        numEqualizingPulses: 5,
        nominalLineLength: 2_560.0,
        estimatedFirstField: false)!;

    AssertClose(87_297.0, resolution.Location, 0.0);
    AssertClose(110_337.0, resolution.FirstHSyncLocation, 0.0);
    AssertEqual(90, resolution.InitialSyncConfidence);

    VBlankSyncEstimate projected = TbcLine0Consensus.TryResolvePalLaserDiscNextVBlankEstimate(
        decodeType: "ld",
        system: "PAL",
        nextVBlank: group with { VSyncStart = 879_662 },
        numEqualizingPulses: 5,
        nominalLineLength: 2_560.0,
        meanLineLength: 2_560.0,
        isFirstField: true,
        currentFieldLines: 312)!;
    AssertClose(71_982.0, projected.Line0Location, 0.0);
    AssertClose(92_462.0, projected.FirstHSyncLocation, 0.0);

    double? previousProjection = TbcPreviousFieldSync.TryProjectPalLaserDiscPreviousLine0(
        decodeType: "ld",
        system: "PAL",
        previousEndLineAbsoluteSample: 1_553_888 + 870_718.2733659535,
        spanStartSample: 2_378_400);
    AssertClose(46_206.27336595347, previousProjection!.Value, 1e-9);

    AssertEqual<Line0Resolution?>(
        null,
        TbcLine0Consensus.TryResolveInitialPalSecondFieldLine0(
            decodeType: "ld",
            system: "PAL",
            hasPreviousSync: true,
            firstVBlank: group,
            numEqualizingPulses: 5,
            nominalLineLength: 2_560.0,
            estimatedFirstField: false));
}

[Fact(DisplayName = "LD line-zero consensus matches Release 4.0 three-way median")]
public void LaserDiscLineZeroConsensusMatchesRelease40ThreeWayMedian()
{
    AssertTrue(TbcLine0Consensus.UsesLegacyThreeWayLine0Consensus("ld"));
    AssertTrue(TbcLine0Consensus.UsesLegacyThreeWayLine0Consensus("cvbs"));
    AssertFalse(TbcLine0Consensus.UsesLegacyThreeWayLine0Consensus("vhs"));

    var first = new VBlankSyncEstimate(
        Line0Location: 100.0,
        FirstHSyncLocation: 1_100.0,
        FirstHSyncLine: 10.0,
        ValidDistanceCount: 6,
        UnalignedFirstHSyncLocation: 1_099.0);
    var next = new VBlankSyncEstimate(
        Line0Location: 300.0,
        FirstHSyncLocation: 1_300.0,
        FirstHSyncLine: 10.0,
        ValidDistanceCount: 6,
        UnalignedFirstHSyncLocation: 1_299.0);
    var previous = new Line0Resolution(
        Location: 305.0,
        UsedFallback: false,
        ExpectedFirstField: null,
        ExpectedFirstFieldConfidence: 0,
        UsedPreviousEstimate: true,
        FirstHSyncLocation: 1_305.0,
        UnalignedFirstHSyncLocation: 1_304.0,
        InitialSyncConfidence: 90);

    Line0Resolution selected = TbcLine0Consensus.SelectLegacyThreeWayLine0Consensus(
        first,
        next,
        previous);

    AssertClose(300.0, selected.Location, 1e-12);
    AssertClose(1_300.0, selected.FirstHSyncLocation, 1e-12);
    AssertClose(1_299.0, selected.UnalignedFirstHSyncLocation, 1e-12);
    AssertFalse(selected.UsedFallback);
    AssertFalse(selected.UsedPreviousEstimate);
    AssertEqual(100, selected.InitialSyncConfidence);

    Line0Resolution tied = TbcLine0Consensus.SelectLegacyThreeWayLine0Consensus(
        first,
        next with { Line0Location = first.Line0Location },
        previous);
    AssertClose(first.Line0Location, tied.Location, 1e-12);
    AssertClose(next.FirstHSyncLocation, tied.FirstHSyncLocation, 1e-12);
}

[Fact(DisplayName = "fallback vsync resolver matches upstream pulse priorities")]
public void FallbackVSyncResolverMatchesUpstreamPulsePriorities()
{
    AssertEqual(2, Convert.ToInt32(InvokePrivateStaticMethod(
        typeof(FallbackVSyncResolver),
        "DominantPhase",
        1,
        1,
        3)));
    AssertEqual(0, Convert.ToInt32(InvokePrivateStaticMethod(
        typeof(FallbackVSyncResolver),
        "DominantPhase",
        2,
        2,
        1)));
    AssertEqual(8, Convert.ToInt32(InvokePrivateStaticMethod(
        typeof(FallbackVSyncResolver),
        "NormalizeNumpySliceIndex",
        -2,
        10)));
    AssertEqual(0, Convert.ToInt32(InvokePrivateStaticMethod(
        typeof(FallbackVSyncResolver),
        "NormalizeNumpySliceIndex",
        -20,
        10)));

    Pulse[] beginningOfBlanking =
    [
        new(100, 10),
        new(200, 10),
        new(300, 4),
        new(350, 4),
        new(400, 4),
        new(450, 4)
    ];
    ClassifiedSyncPulse[] beginningValid = beginningOfBlanking
        .Select((pulse, index) => new ClassifiedSyncPulse(
            index < 2 ? SyncPulseKind.HSync : SyncPulseKind.Equalizing,
            pulse,
            index != 0))
        .ToArray();
    FallbackVSyncResolution beginning = FallbackVSyncResolver.Resolve(
        beginningValid,
        beginningOfBlanking,
        new double[600],
        new SyncRange(35.0, 60.0),
        meanLineLength: 100.0,
        numEqualizingPulses: 6,
        frameLines: 525)!;
    AssertClose(200.0, beginning.Line0Location, 1e-12);
    AssertEqual<bool?>(true, beginning.IsFirstField);
    AssertEqual(60, beginning.FirstFieldConfidence);
    AssertEqual<double?>(null, beginning.LastLineLocation);

    Pulse[] predictionPulses = [new(100, 10), new(260, 10), new(400, 10)];
    ClassifiedSyncPulse[] predictionValid = predictionPulses
        .Select((pulse, index) => new ClassifiedSyncPulse(SyncPulseKind.HSync, pulse, index != 0))
        .ToArray();
    FallbackVSyncResolution predicted = FallbackVSyncResolver.Resolve(
        predictionValid,
        predictionPulses,
        new double[500],
        new SyncRange(35.0, 60.0),
        meanLineLength: 100.0,
        numEqualizingPulses: 6,
        frameLines: 525,
        expectedLine0: 250.0,
        expectedFirstField: false)!;
    AssertClose(260.0, predicted.Line0Location, 1e-12);
    AssertEqual<bool?>(false, predicted.IsFirstField);
    AssertEqual(50, predicted.FirstFieldConfidence);

    Pulse[] longBlockPulses = [new(100, 10), new(200, 40)];
    ClassifiedSyncPulse[] longBlockValid =
    [
        new(SyncPulseKind.HSync, longBlockPulses[0], false),
        new(SyncPulseKind.VSync, longBlockPulses[1], true)
    ];
    FallbackVSyncResolution longBlock = FallbackVSyncResolver.Resolve(
        longBlockValid,
        longBlockPulses,
        new double[300],
        new SyncRange(35.0, 60.0),
        meanLineLength: 100.0,
        numEqualizingPulses: 6,
        frameLines: 525)!;
    AssertClose(100.0, longBlock.Line0Location, 1e-12);
    AssertEqual<bool?>(null, longBlock.IsFirstField);
    AssertEqual(-1, longBlock.FirstFieldConfidence);
}

[Fact(DisplayName = "sync analyzer refines upstream vblank states")]
public void SyncAnalyzerRefinesUpstreamVBlankStates()
{
    var analyzer = new SyncAnalyzer(
        sampleRateHz: 1_000_000.0,
        linePeriodUs: 100.0,
        hsyncPulseUs: 10.0,
        equalizingPulseUs: 5.0,
        vsyncPulseUs: 20.0,
        numPulses: 6);
    var raw = new List<Pulse>
    {
        new(0, 10),
        new(100, 10),
        new(200, 10)
    };
    for (int sample = 300; sample <= 550; sample += 50)
    {
        raw.Add(new Pulse(sample, 5));
    }

    for (int sample = 600; sample <= 850; sample += 50)
    {
        raw.Add(new Pulse(sample, 20));
    }

    for (int sample = 900; sample <= 1_150; sample += 50)
    {
        raw.Add(new Pulse(sample, 5));
    }

    raw.Add(new Pulse(1_200, 10));
    raw.Add(new Pulse(1_300, 10));
    SyncTiming timing = analyzer.EstimateTiming(raw);
    IReadOnlyList<ClassifiedSyncPulse> refined = analyzer.RefinePulses(raw, timing);
    AssertEqual(23, refined.Count);
    AssertEqual(SyncPulseKind.Equalizing, refined[3].Kind);
    AssertEqual(SyncPulseKind.VSync, refined[9].Kind);
    AssertEqual(SyncPulseKind.EqualizingSecond, refined[15].Kind);
    AssertEqual(SyncPulseKind.HSync, refined[21].Kind);
    AssertTrue(refined[21].InOrder);

    Pulse[] compressed =
    [
        new(0, 10),
        new(100, 10),
        new(200, 10),
        new(300, 5),
        new(350, 20),
        new(400, 5),
        new(450, 10)
    ];
    IReadOnlyList<ClassifiedSyncPulse> rejected = analyzer.RefinePulses(compressed, timing);
    AssertTrue(rejected.All(pulse => pulse.Kind == SyncPulseKind.HSync));

    Pulse[] porchMerged = [new(0, 10), new(100, 20), new(200, 10)];
    double[] porchMergedSignal = new double[240];
    Array.Fill(porchMergedSignal, -20.0, 100, 20);
    Array.Fill(porchMergedSignal, -40.0, 104, 10);
    IReadOnlyList<ClassifiedSyncPulse> rescued = analyzer.RefinePulses(
        porchMerged,
        timing,
        porchMergedSignal,
        hsyncRescueStepHz: 10.0);
    AssertEqual(3, rescued.Count);
    AssertEqual(104, rescued[1].Pulse.Start);
    AssertEqual(10, rescued[1].Pulse.Length);

    Pulse[] earlyFinalHSync =
    [
        new(0, 10),
        new(100, 10),
        new(150, 5),
        new(200, 5),
        new(250, 5),
        new(300, 20),
        new(450, 20),
        new(500, 20),
        new(550, 20),
        new(600, 20),
        new(650, 20),
        new(700, 20),
        new(750, 5),
        new(800, 5),
        new(850, 5),
        new(900, 10),
        new(1_000, 10)
    ];
    IReadOnlyList<ClassifiedSyncPulse> reprocessed = analyzer.RefinePulses(earlyFinalHSync, timing);
    AssertTrue(reprocessed.Any(pulse => pulse.Kind == SyncPulseKind.HSync && pulse.Pulse.Start == 900));
}

[Fact(DisplayName = "sync confidence calculator matches upstream line-difference rule")]
public void SyncConfidenceCalculatorMatchesUpstreamRule()
{
    AssertEqual(100, SyncConfidenceCalculator.Compute([0.0, 10.0, 20.0, 30.0], 4));
    AssertEqual(45, SyncConfidenceCalculator.Compute([0.0, 10.0, 25.0, 40.0], 4));
    AssertEqual(100, SyncConfidenceCalculator.Compute([0.0, 15.0, 25.0, 35.0], 4));
    AssertEqual(10, SyncConfidenceCalculator.Compute([0.0, 10.0, 25.0, 40.0], 4, initialConfidence: 10));
    double[] palLocations = Enumerable.Range(0, 316)
        .Select(line => (line * 100.0) + (line >= 312 ? 50.0 : 0.0))
        .ToArray();
    AssertEqual(100, SyncConfidenceCalculator.Compute(palLocations, 312));
    AssertEqual(45, SyncConfidenceCalculator.Compute(palLocations, 312, lineOffset: 2));
    AssertThrows<ArgumentOutOfRangeException>(() => SyncConfidenceCalculator.Compute(palLocations, 312, lineOffset: -1));
}

[Fact(DisplayName = "LD and CVBS line-zero sync confidence follows upstream anchor priority")]
public void LegacyLineZeroSyncConfidenceFollowsUpstreamAnchorPriority()
{
    AssertEqual(100, TbcPreviousFieldSync.ResolveLegacyLine0SyncConfidence(
        hasStrongLocalEstimate: true,
        hasNextEstimate: true,
        hasPreviousEstimate: true,
        previousConfidence: 45));
    AssertEqual(90, TbcPreviousFieldSync.ResolveLegacyLine0SyncConfidence(
        hasStrongLocalEstimate: true,
        hasNextEstimate: true,
        hasPreviousEstimate: false,
        previousConfidence: 100));
    AssertEqual(90, TbcPreviousFieldSync.ResolveLegacyLine0SyncConfidence(
        hasStrongLocalEstimate: true,
        hasNextEstimate: false,
        hasPreviousEstimate: true,
        previousConfidence: 45));
    AssertEqual(35, TbcPreviousFieldSync.ResolveLegacyLine0SyncConfidence(
        hasStrongLocalEstimate: false,
        hasNextEstimate: false,
        hasPreviousEstimate: true,
        previousConfidence: 45));
    AssertEqual(10, TbcPreviousFieldSync.ResolveLegacyLine0SyncConfidence(
        hasStrongLocalEstimate: false,
        hasNextEstimate: false,
        hasPreviousEstimate: true,
        previousConfidence: 5));
    AssertEqual(50, TbcPreviousFieldSync.ResolveLegacyLine0SyncConfidence(
        hasStrongLocalEstimate: false,
        hasNextEstimate: true,
        hasPreviousEstimate: false,
        previousConfidence: 100,
        nextConfidence: 50));
    AssertEqual(100, TbcPreviousFieldSync.ResolveLegacyLine0SyncConfidence(
        hasStrongLocalEstimate: false,
        hasNextEstimate: false,
        hasPreviousEstimate: false,
        previousConfidence: 100));
}

[Fact(DisplayName = "LD line location repair matches upstream bad-line rules")]
public void LaserDiscLineLocationRepairMatchesUpstreamRules()
{
    var source = new LineLocationResult(
        [0.0, 100.0, 205.0, 305.0, 405.0, 505.0],
        new bool[6]);
    LineLocationResult marked = LaserDiscLineLocationRepair.MarkDerivativeErrors(source);
    bool[] expectedErrors = [false, true, true, true, false, false];
    AssertEqual(expectedErrors.Length, marked.Filled.Length);
    for (int line = 0; line < expectedErrors.Length; line++)
    {
        AssertEqual(expectedErrors[line], marked.Filled[line]);
    }

    var repairSource = new LineLocationResult(
        [0.0, 100.0, 200.0, 350.0, 500.0, 650.0],
        new bool[6]);
    LineLocationResult repaired = LaserDiscLineLocationRepair.FixBadLines(
        repairSource,
        system: "NTSC");
    AssertClose(700.0 / 3.0, repaired.Locations[2], 1e-12);
    AssertClose(1100.0 / 3.0, repaired.Locations[3], 1e-12);

    var noNtscLineZeroAnchor = new LineLocationResult(
        [0.0, 150.0, 300.0],
        [false, true, false]);
    LineLocationResult notRepaired = LaserDiscLineLocationRepair.FixBadLines(
        noNtscLineZeroAnchor,
        system: "NTSC");
    AssertClose(150.0, notRepaired.Locations[1], 1e-12);
}

[Fact(DisplayName = "CVBS line location repair preserves its overridden derivative mask")]
public void CvbsLineLocationRepairPreservesOverriddenDerivativeMask()
{
    var source = new LineLocationResult(
        [0.0, 100.0, 205.0, 360.0, 405.0, 505.0],
        [false, false, false, true, false, false]);

    LineLocationResult repaired = LaserDiscLineLocationRepair.FixBadLines(
        source,
        system: "PAL",
        markDerivativeErrors: false);

    bool[] expectedErrors = [false, false, false, true, false, false];
    for (int line = 0; line < expectedErrors.Length; line++)
    {
        AssertEqual(expectedErrors[line], repaired.Filled[line]);
    }

    AssertClose(305.0, repaired.Locations[3], 1e-12);
    AssertClose(205.0, repaired.Locations[2], 1e-12);
    AssertClose(405.0, repaired.Locations[4], 1e-12);
}

[Fact(DisplayName = "PAL CVBS retains Release 4.0 cubic interpolation lookahead")]
public void PalCvbsRetainsRelease40CubicInterpolationLookahead()
{
    AssertEqual(326, TbcFieldGeometry.NonLaserDiscProcessedLineCount("cvbs", "PAL", 313));
    AssertEqual(323, TbcFieldGeometry.NonLaserDiscProcessedLineCount("vhs", "PAL", 313));
    AssertEqual(273, TbcFieldGeometry.NonLaserDiscProcessedLineCount("cvbs", "NTSC", 263));
}

[Fact(DisplayName = "LD line location builder repairs player skips from field end")]
public void LaserDiscLineLocationBuilderRepairsPlayerSkipsFromFieldEnd()
{
    ClassifiedSyncPulse[] pulses =
    [
        new(SyncPulseKind.HSync, new Pulse(1_000, 100), true),
        new(SyncPulseKind.HSync, new Pulse(11_035, 100), true),
        new(SyncPulseKind.HSync, new Pulse(27_200, 100), true)
    ];

    LaserDiscLineLocationBuildResult normal = LaserDiscLineLocationBuilder.Build(
        pulses,
        line0Location: 1_000.0,
        nextVBlankLocation: null,
        meanLineLength: 100.0,
        nominalLineLength: 100.0,
        fieldLineCount: 263,
        processedLines: 274,
        outputLineCount: 263);
    AssertFalse(normal.SkipDetected);
    AssertClose(11_035.0, normal.LineLocations.Locations[100], 1e-12);
    AssertFalse(normal.LineLocations.Filled[100]);

    LaserDiscLineLocationBuildResult skipped = LaserDiscLineLocationBuilder.Build(
        pulses,
        line0Location: 1_000.0,
        nextVBlankLocation: 26_350.0,
        meanLineLength: 100.0,
        nominalLineLength: 100.0,
        fieldLineCount: 263,
        processedLines: 274,
        outputLineCount: 263);
    AssertTrue(skipped.SkipDetected);
    AssertClose(11_035.0, skipped.LineLocations.Locations[110], 1e-12);
    AssertFalse(skipped.LineLocations.Filled[110]);
    AssertTrue(skipped.LineLocations.Filled[100]);
    AssertClose(10_122.727272727272, skipped.LineLocations.Locations[100], 1e-9);

    AssertThrows<InvalidOperationException>(() => LaserDiscLineLocationBuilder.Build(
        [new(SyncPulseKind.HSync, new Pulse(50, 10), true)],
        line0Location: 0.0,
        nextVBlankLocation: null,
        meanLineLength: 100.0,
        nominalLineLength: 100.0,
        fieldLineCount: 263,
        processedLines: 274,
        outputLineCount: 263));
}

[Fact(DisplayName = "LD player skip detector scores field ends and limits vblank")]
public void LaserDiscPlayerSkipDetectorScoresFieldEndsAndLimitsVBlank()
{
    var converter = new VideoOutputConverter(
        ire0: 1_000_000.0,
        hzIre: 10_000.0,
        outputZero: 1024,
        vsyncIre: -40.0,
        outputScale: 1.0);
    double[] lineLocations = Enumerable.Range(0, 13).Select(line => line * 100.0).ToArray();

    double[] twoVSyncLines = Enumerable.Repeat(converter.IreToHz(0.0), 1_300).ToArray();
    Array.Fill(twoVSyncLines, converter.IreToHz(-40.0), 300, 201);
    AssertEqual(100, LaserDiscPlayerSkipDetector.ScorePreviousFieldEnd(
        twoVSyncLines,
        lineLocations,
        outputLineCount: 3,
        lineOffset: 0,
        nominalLineLength: 100.0,
        converter));

    double[] oneVSyncLine = Enumerable.Repeat(converter.IreToHz(0.0), 1_300).ToArray();
    Array.Fill(oneVSyncLine, converter.IreToHz(-40.0), 300, 101);
    AssertEqual(50, LaserDiscPlayerSkipDetector.ScorePreviousFieldEnd(
        oneVSyncLine,
        lineLocations,
        outputLineCount: 3,
        lineOffset: 0,
        nominalLineLength: 100.0,
        converter));

    double[] mostlyBlank = Enumerable.Repeat(converter.IreToHz(100.0), 1_300).ToArray();
    Array.Fill(mostlyBlank, converter.IreToHz(0.0), 300, 501);
    AssertEqual(25, LaserDiscPlayerSkipDetector.ScorePreviousFieldEnd(
        mostlyBlank,
        lineLocations,
        outputLineCount: 3,
        lineOffset: 0,
        nominalLineLength: 100.0,
        converter));

    double[] splitBlank = Enumerable.Repeat(converter.IreToHz(100.0), 1_300).ToArray();
    Array.Fill(splitBlank, converter.IreToHz(0.0), 300, 401);
    AssertEqual(0, LaserDiscPlayerSkipDetector.ScorePreviousFieldEnd(
        splitBlank,
        lineLocations,
        outputLineCount: 3,
        lineOffset: 0,
        nominalLineLength: 100.0,
        converter));

    ClassifiedSyncPulse[] pulses = Enumerable.Range(0, 102)
        .Select(index => new ClassifiedSyncPulse(SyncPulseKind.HSync, new Pulse(index * 100, 10), true))
        .ToArray();
    AssertTrue(LaserDiscPlayerSkipDetector.IsFirstVBlankWithinPulseLimit(pulses, pulses[100].Pulse.Start, 50));
    AssertFalse(LaserDiscPlayerSkipDetector.IsFirstVBlankWithinPulseLimit(pulses, pulses[101].Pulse.Start, 50));
    AssertTrue(LaserDiscPlayerSkipDetector.IsFirstVBlankWithinPulseLimit(pulses, pulses[101].Pulse.Start, 25));
}

[Fact(DisplayName = "field parity detector uses vsync boundary gaps")]
public void FieldParityDetectorUsesVsyncBoundaryGaps()
{
    ClassifiedSyncPulse[] palFirst =
    [
        new(SyncPulseKind.Equalizing, new Pulse(0, 5), true),
        new(SyncPulseKind.VSync, new Pulse(50, 20), true),
        new(SyncPulseKind.VSync, new Pulse(100, 20), true),
        new(SyncPulseKind.Equalizing, new Pulse(150, 5), true)
    ];
    FieldParityDetection palFirstResult = FieldParityDetector.Detect(palFirst, meanLineLength: 100.0, "PAL")!;
    AssertTrue(palFirstResult.IsFirstField);
    AssertEqual("vsync-boundary-gaps", palFirstResult.Method);
    AssertTrue(palFirstResult.Confidence > 80);

    ClassifiedSyncPulse[] palSecond =
    [
        new(SyncPulseKind.Equalizing, new Pulse(0, 5), true),
        new(SyncPulseKind.VSync, new Pulse(100, 20), true),
        new(SyncPulseKind.VSync, new Pulse(200, 20), true),
        new(SyncPulseKind.Equalizing, new Pulse(300, 5), true)
    ];
    FieldParityDetection palSecondResult = FieldParityDetector.Detect(palSecond, meanLineLength: 100.0, "PAL")!;
    AssertFalse(palSecondResult.IsFirstField);

    FieldParityDetection ntscFirstResult = FieldParityDetector.Detect(palSecond, meanLineLength: 100.0, "NTSC")!;
    AssertTrue(ntscFirstResult.IsFirstField);

    ClassifiedSyncPulse[] ambiguous =
    [
        new(SyncPulseKind.Equalizing, new Pulse(0, 5), true),
        new(SyncPulseKind.VSync, new Pulse(75, 20), true),
        new(SyncPulseKind.Equalizing, new Pulse(150, 5), true)
    ];
    AssertEqual<FieldParityDetection?>(null, FieldParityDetector.Detect(ambiguous, meanLineLength: 100.0, "PAL"));
}

[Fact(DisplayName = "field parity detector uses vblank boundary consensus")]
public void FieldParityDetectorUsesVBlankBoundaryConsensus()
{
    ClassifiedSyncPulse[] palFirst =
    [
        Sync(SyncPulseKind.HSync, 0),
        Sync(SyncPulseKind.Equalizing, 50),
        Sync(SyncPulseKind.VSync, 200),
        Sync(SyncPulseKind.Equalizing, 350),
        Sync(SyncPulseKind.HSync, 400),
        Sync(SyncPulseKind.HSync, 500),
        Sync(SyncPulseKind.Equalizing, 600),
        Sync(SyncPulseKind.VSync, 750),
        Sync(SyncPulseKind.Equalizing, 900),
        Sync(SyncPulseKind.HSync, 1000)
    ];
    FieldParityDetection palFirstResult = FieldParityDetector.Detect(
        palFirst,
        meanLineLength: 100.0,
        "PAL",
        minimumConfidence: 100,
        fieldLines: [4, 5])!;
    AssertTrue(palFirstResult.IsFirstField);
    AssertEqual("vblank-boundary-consensus", palFirstResult.Method);
    AssertEqual(100, palFirstResult.Confidence);

    ClassifiedSyncPulse[] palSecond =
    [
        Sync(SyncPulseKind.HSync, 0),
        Sync(SyncPulseKind.Equalizing, 100),
        Sync(SyncPulseKind.VSync, 200),
        Sync(SyncPulseKind.Equalizing, 300),
        Sync(SyncPulseKind.HSync, 400),
        Sync(SyncPulseKind.HSync, 500),
        Sync(SyncPulseKind.Equalizing, 550),
        Sync(SyncPulseKind.VSync, 700),
        Sync(SyncPulseKind.Equalizing, 850),
        Sync(SyncPulseKind.HSync, 900)
    ];
    FieldParityDetection palSecondResult = FieldParityDetector.Detect(
        palSecond,
        meanLineLength: 100.0,
        "PAL",
        minimumConfidence: 100,
        fieldLines: [4, 5])!;
    AssertFalse(palSecondResult.IsFirstField);
    AssertEqual(100, palSecondResult.Confidence);
}

[Fact(DisplayName = "field parity detector honors confidence threshold")]
public void FieldParityDetectorHonorsConfidenceThreshold()
{
    ClassifiedSyncPulse[] slightlyNoisyPalFirst =
    [
        new(SyncPulseKind.Equalizing, new Pulse(0, 5), true),
        new(SyncPulseKind.VSync, new Pulse(55, 20), true),
        new(SyncPulseKind.VSync, new Pulse(105, 20), true),
        new(SyncPulseKind.Equalizing, new Pulse(155, 5), true)
    ];

    FieldParityDetection relaxed = FieldParityDetector.Detect(
        slightlyNoisyPalFirst,
        meanLineLength: 100.0,
        "PAL",
        minimumConfidence: 95)!;
    AssertTrue(relaxed.IsFirstField);
    AssertEqual(95, relaxed.Confidence);

    AssertEqual<FieldParityDetection?>(null, FieldParityDetector.Detect(
        slightlyNoisyPalFirst,
        meanLineLength: 100.0,
        "PAL",
        minimumConfidence: 96));
    AssertEqual<FieldParityDetection?>(null, FieldParityDetector.Detect(
        slightlyNoisyPalFirst,
        meanLineLength: 100.0,
        "PAL",
        minimumConfidence: 101));
    AssertTrue(FieldParityDetector.Detect(
        slightlyNoisyPalFirst,
        meanLineLength: 100.0,
        "PAL",
        minimumConfidence: -1) is not null);
}

[Fact(DisplayName = "field parity resolver matches v0.4.0 cadence priorities")]
public void FieldParityResolverMatchesV04CadencePriorities()
{
    ClassifiedSyncPulse[] fullPalFirst =
    [
        Sync(SyncPulseKind.HSync, 0),
        Sync(SyncPulseKind.Equalizing, 50),
        Sync(SyncPulseKind.VSync, 200),
        Sync(SyncPulseKind.EqualizingSecond, 350),
        Sync(SyncPulseKind.HSync, 400),
        Sync(SyncPulseKind.HSync, 500),
        Sync(SyncPulseKind.Equalizing, 600),
        Sync(SyncPulseKind.VSync, 750),
        Sync(SyncPulseKind.EqualizingSecond, 900),
        Sync(SyncPulseKind.HSync, 1000)
    ];

    FieldParityDetection retainedCadence = FieldParityDetector.ResolveCadence(
        fullPalFirst,
        100.0,
        "PAL",
        [4, 5],
        previousFirstField: true,
        minimumConfidence: 125,
        hasPreviousHSync: true,
        fallbackFirstField: true,
        fallbackConfidence: 80);
    AssertFalse(retainedCadence.IsFirstField);
    AssertEqual("previous-cadence", retainedCadence.Method);

    FieldParityDetection strongFallback = FieldParityDetector.ResolveCadence(
        fullPalFirst,
        100.0,
        "PAL",
        [4, 5],
        previousFirstField: true,
        minimumConfidence: 125,
        hasPreviousHSync: true,
        fallbackFirstField: true,
        fallbackConfidence: 101);
    AssertTrue(strongFallback.IsFirstField);
    AssertEqual("fallback-vsync", strongFallback.Method);

    FieldParityDetection firstFieldThresholdReduction = FieldParityDetector.ResolveCadence(
        fullPalFirst,
        100.0,
        "PAL",
        [4, 5],
        previousFirstField: null,
        minimumConfidence: 125,
        hasPreviousHSync: false);
    AssertTrue(firstFieldThresholdReduction.IsFirstField);
    AssertEqual(100, firstFieldThresholdReduction.Confidence);

    FieldParityDetection fallbackLinePreventsThresholdReduction = FieldParityDetector.ResolveCadence(
        fullPalFirst,
        100.0,
        "PAL",
        [4, 5],
        previousFirstField: true,
        minimumConfidence: 125,
        hasPreviousHSync: false,
        hasFallbackLine: true);
    AssertFalse(fallbackLinePreventsThresholdReduction.IsFirstField);
    AssertEqual("previous-cadence", fallbackLinePreventsThresholdReduction.Method);

    ClassifiedSyncPulse[] tiedBoundaries =
    [
        Sync(SyncPulseKind.HSync, 0),
        Sync(SyncPulseKind.Equalizing, 50),
        Sync(SyncPulseKind.VSync, 175),
        Sync(SyncPulseKind.EqualizingSecond, 300),
        Sync(SyncPulseKind.HSync, 400)
    ];
    FieldParityDetection initialTie = FieldParityDetector.ResolveCadence(
        tiedBoundaries,
        100.0,
        "PAL",
        [4, 5],
        previousFirstField: null,
        minimumConfidence: 100,
        hasPreviousHSync: true);
    AssertTrue(initialTie.IsFirstField);
    AssertEqual("initial-cadence", initialTie.Method);

    FieldParityDetection negativeOneFallback = FieldParityDetector.ResolveCadence(
        tiedBoundaries,
        100.0,
        "PAL",
        [4, 5],
        previousFirstField: false,
        minimumConfidence: 100,
        hasPreviousHSync: true,
        hasFallbackLine: true,
        fallbackFirstField: null,
        fallbackConfidence: 101);
    AssertFalse(negativeOneFallback.IsFirstField);
    AssertEqual("fallback-vsync", negativeOneFallback.Method);

    ClassifiedSyncPulse[] quarterLineBoundary =
    [
        Sync(SyncPulseKind.HSync, 0),
        Sync(SyncPulseKind.Equalizing, 25),
        Sync(SyncPulseKind.VSync, 175),
        Sync(SyncPulseKind.EqualizingSecond, 350),
        Sync(SyncPulseKind.HSync, 400)
    ];
    FieldParityDetection quarterRoundedAway = FieldParityDetector.ResolveCadence(
        quarterLineBoundary,
        100.0,
        "PAL",
        [4, 5],
        previousFirstField: true,
        minimumConfidence: 50,
        hasPreviousHSync: true);
    AssertTrue(quarterRoundedAway.IsFirstField);
    AssertEqual(50, quarterRoundedAway.Confidence);
}
}
