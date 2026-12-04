using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

public sealed record SyncDetectionOptions(
    bool DetectLevels,
    int LevelDetectDivisor,
    bool UseSavedLevels = false,
    bool ClampDcOffset = false,
    bool UseFallbackVSync = false,
    bool RelaxedLine0 = false,
    bool CvbsAutoSync = false)
{
    public static SyncDetectionOptions Disabled { get; } = new(false, 1);
}

internal sealed record SyncPreparedSpan(
    RfDecodedSpan Span,
    double Threshold,
    bool UsedSavedLevels = false,
    VideoOutputConverter? ConverterOverride = null,
    bool ExplicitThreshold = false,
    double DeferredVideoDcOffset = 0.0)
{
    internal CvbsReceiver.Sync? ReceiverSync { get; init; }
}

internal readonly record struct TbcFieldSyncSettings(
    string? DecodeType,
    string System,
    UpstreamBehaviorProfile UpstreamBehaviorProfile,
    SyncDetectionOptions SyncDetection,
    int OutputLineCount,
    int InputBlockCutSamples,
    bool UseCvbsReceiver,
    bool CanDeferCvbsOutputConversion,
    bool DecodeLaserDiscVbi,
    bool DecodeVbiData,
    bool PreserveRawMetricSources,
    bool UseApproxFloat32Sync,
    bool UseApproxFloat32FieldPayloads,
    bool Debug);

internal readonly record struct TbcReconstructedField(
    RfDecodedSpan Span,
    VideoOutputConverter ActiveVideoOutput,
    FieldParityDetection Parity,
    Line0Resolution Line0,
    LineLocationResult LineLocations,
    LineLocationResult HSyncLineLocations,
    SyncTiming Timing,
    double Threshold,
    double MeanLineLength,
    double NextFieldOffsetSamples,
    int LineCount,
    int RawPulseCount,
    int ClassifiedPulseCount);


internal sealed class TbcFieldSynchronizer
{
    private readonly SyncAnalyzer _syncAnalyzer;
    private readonly TbcFieldSyncRecovery _recovery;
    private readonly TbcHSyncRefiner _hSyncRefiner;
    private readonly TbcFieldSyncSettings _settings;
    private readonly VideoOutputConverter _videoOutput;
    private readonly bool _useCurrentVhsDetector;
    private readonly VhsVSyncLevelRefiner? _vhsVSyncLevelRefiner;
    private readonly LaserDiscPalPilotRefiner? _palPilotRefiner;
    private readonly TbcFieldReadPosition _fieldReadPosition;
    private readonly TbcFieldSyncPulseSearch _pulseSearch;
    private readonly List<ClassifiedSyncPulse> _classifiedPulseWorkspace = [];
    private readonly List<ClassifiedSyncPulse> _refinedPulseWorkspace = [];

    internal TbcFieldSynchronizer(
        SyncAnalyzer syncAnalyzer,
        TbcFieldSyncRecovery recovery,
        TbcHSyncRefiner hSyncRefiner,
        TbcFieldSyncSettings settings,
        VideoOutputConverter videoOutput,
        Ire0AdjustOptions? ire0Adjust,
        VhsSyncDetector? vhsSyncDetector,
        VhsVSyncLevelRefiner? vhsVSyncLevelRefiner,
        VsyncSerrationDetector? serrationDetector,
        VhsFieldLevelState? fieldLevelState,
        LaserDiscPalPilotRefiner? palPilotRefiner)
    {
        _syncAnalyzer = syncAnalyzer;
        _recovery = recovery;
        _hSyncRefiner = hSyncRefiner;
        _settings = settings;
        _videoOutput = videoOutput;
        _useCurrentVhsDetector = vhsSyncDetector is not null;
        _vhsVSyncLevelRefiner = vhsVSyncLevelRefiner;
        _palPilotRefiner = palPilotRefiner;
        _fieldReadPosition = new TbcFieldReadPosition(
            recovery.Geometry, syncAnalyzer.NominalLineLength, settings.InputBlockCutSamples, settings.UseCvbsReceiver);
        Tracking = new TbcFieldSyncTracking(videoOutput, ire0Adjust, settings.SyncDetection.UseSavedLevels);
        _pulseSearch = new TbcFieldSyncPulseSearch(syncAnalyzer, recovery, settings, videoOutput, Tracking, vhsSyncDetector);
        LevelAcquisition = new TbcFieldSyncLevelAcquisition(
            syncAnalyzer, settings, videoOutput, Tracking, _pulseSearch, _useCurrentVhsDetector, serrationDetector, fieldLevelState);
    }

    internal TbcFieldSyncTracking Tracking { get; }
    internal TbcFieldSyncLevelAcquisition LevelAcquisition { get; }

    internal bool CurrentVhsVSyncLevelRefinementEnabled
        => _vhsVSyncLevelRefiner is not null && !_settings.SyncDetection.UseSavedLevels;

    internal TbcReconstructedField Reconstruct(
        SyncPreparedSpan prepared,
        int fieldNumber,
        bool parallelizeLaserDiscLines,
        VideoOutputConverter? laserDiscAgcConverter,
        int previousLaserDiscSkipCheckScore,
        bool hasPreviousVhsFieldNumber,
        Action<string, string>? diagnosticLogger)
    {
        RfDecodedSpan span = prepared.Span;
        bool isVhs = string.Equals(_settings.DecodeType, "vhs", StringComparison.Ordinal);
        TbcFieldSyncPulses collected = _pulseSearch.Search(prepared, fieldNumber, laserDiscAgcConverter);
        double threshold = collected.Threshold;
        VideoOutputConverter activeVideoOutput = collected.VideoOutput;
        IReadOnlyList<Pulse> rawPulses = collected.RawPulses;
        VhsSyncDetectionResult? currentVhsSync = collected.VhsSync;
        double? trackedCvbsLineZero = collected.CvbsLineZero;

        SyncTiming timing = _syncAnalyzer.EstimateTiming(
            rawPulses,
            preserveVhsEmptyHSyncMedianUnits: isVhs);
        IReadOnlyList<ClassifiedSyncPulse> classified = _syncAnalyzer.ClassifyPulses(
            rawPulses,
            timing,
            _classifiedPulseWorkspace);
        if (classified.Count == 0 && !isVhs && !trackedCvbsLineZero.HasValue)
        {
            throw _recovery.CreateFailure(
                TbcFieldDecodeRecoveryKind.NoFirstHSync,
                "No classified sync pulses were detected in the decoded span.");
        }

        // v0.4.0 still advances VHS field cadence when raw pulses exist but
        // refinement rejects every pulse, then recovers from the missing line zero.
        IReadOnlyList<Pulse> fallbackRawPulses = rawPulses;
        IReadOnlyList<ClassifiedSyncPulse> refinedPulses;
        if (isVhs
            && (!_useCurrentVhsDetector || prepared.ExplicitThreshold))
        {
            refinedPulses = _syncAnalyzer.RefinePulses(
                rawPulses,
                timing,
                span.VideoLowPass ?? span.Video,
                10.0 * _videoOutput.HzIre,
                _refinedPulseWorkspace,
                out Pulse[] updatedRawPulses);
            // v0.4.0 mutates overlong HSync pulses during rescue, and its
            // fallback VSync search observes those replacements.
            fallbackRawPulses = updatedRawPulses;
        }
        else
        {
            refinedPulses = _syncAnalyzer.RefinePulses(
                rawPulses,
                timing,
                _refinedPulseWorkspace);
        }

        double meanLineLength = trackedCvbsLineZero.HasValue ? _syncAnalyzer.NominalLineLength
            : _syncAnalyzer.ComputeMeanLineLength(refinedPulses);
        (FieldParityDetection parity, Line0Resolution line0) = _recovery.LocateField(
            span, refinedPulses, fallbackRawPulses, timing, meanLineLength,
            trackedCvbsLineZero, collected.CvbsCadence, previousLaserDiscSkipCheckScore, diagnosticLogger);

        int currentFieldLineCount = _recovery.Geometry.FieldLineCount(parity.IsFirstField);
        int processedLines = _recovery.Geometry.ProcessedLineCount(parity.IsFirstField, _settings.DecodeLaserDiscVbi);
        ThrowIfInsufficientFieldData(
            span, rawPulses, line0.Location, meanLineLength, processedLines,
            hasPreviousVhsFieldNumber, diagnosticLogger);
        LineLocationResult lineLocations;
        if (trackedCvbsLineZero.HasValue)
        {
            lineLocations = new LineLocationResult(
                Enumerable.Range(0, processedLines).Select(i => line0.Location + i * meanLineLength).ToArray(),
                new bool[processedLines]);
        }
        else if (_settings.DecodeLaserDiscVbi)
        {
            double? nextVBlankLocation = _fieldReadPosition.FindNextVBlankEqualizing1(refinedPulses, line0.Location, meanLineLength);
            lineLocations = LaserDiscLineLocationBuilder.Build(
                refinedPulses,
                line0.Location,
                nextVBlankLocation,
                meanLineLength,
                _syncAnalyzer.NominalLineLength,
                currentFieldLineCount,
                processedLines,
                _settings.OutputLineCount).LineLocations;
        }
        else
        {
            // PAL CVBS passes line0 directly to valid_pulses_to_linelocs and
            // keeps NumPy's earlier pulse when a half-line is exactly tied.
            bool usePalCvbsLine0Anchor = _settings.DecodeType == "cvbs"
                && FormatCatalog.ParentSystem(_settings.System) == "PAL";
            double firstHSyncLine = VBlankSyncResolver.FirstHSyncLine(
                _settings.System,
                _syncAnalyzer.NumPulses,
                parity.IsFirstField);
            lineLocations = _syncAnalyzer.BuildUpstreamLineLocations(
                refinedPulses,
                referencePulse: usePalCvbsLine0Anchor
                    ? line0.Location
                    : Math.Truncate(line0.FirstHSyncLocation),
                referenceLine: usePalCvbsLine0Anchor ? 0 : checked((int)firstHSyncLine),
                meanLineLength,
                processedLines,
                preferEarlierPulseOnEqualDistance: usePalCvbsLine0Anchor);
        }

        if (span.DeferredVhsPayload is { } deferredVhsPayload)
        {
            int requiredPayloadSampleCount = prepared.DeferredVideoDcOffset != 0.0
                || _settings.PreserveRawMetricSources
                || !deferredVhsPayload.UsesSegmentedEnvelope
                    ? span.SampleCount
                    : RequiredVhsPayloadSampleCount(
                        span.SampleCount,
                        line0.Location,
                        lineLocations.Locations,
                        meanLineLength,
                        processedLines);
            deferredVhsPayload.EnsurePayloadMaterializedThrough(requiredPayloadSampleCount);
            if (prepared.DeferredVideoDcOffset != 0.0)
            {
                span = span with
                {
                    Video = TbcFieldSyncLevelAcquisition.AddDcOffset(span.Video, prepared.DeferredVideoDcOffset)
                };
            }
        }

        if (currentVhsSync is not null
            && CurrentVhsVSyncLevelRefinementEnabled
            && !prepared.ExplicitThreshold)
        {
            VhsVSyncLevelRefinementResult refinedLevels =
                _settings.UseApproxFloat32FieldPayloads
                    ? _vhsVSyncLevelRefiner!.RefineField(
                        span.RequireFloat32Video(),
                        line0.Location,
                        meanLineLength,
                        currentVhsSync.SyncTipLevel,
                        currentVhsSync.BlankLevel)
                    : _vhsVSyncLevelRefiner!.RefineField(
                        span.Video,
                        line0.Location,
                        meanLineLength,
                        currentVhsSync.SyncTipLevel,
                        currentVhsSync.BlankLevel);
            activeVideoOutput = Tracking.ApplyCurrentVhsVSyncLevels(
                refinedLevels,
                activeVideoOutput);
            threshold = activeVideoOutput.IreToHz(activeVideoOutput.VSyncIre / 2.0);
        }

        if (string.Equals(_settings.DecodeType, "vhs", StringComparison.Ordinal))
        {
            Tracking.CompleteVhsLineLocationComputation(lineLocations.Filled, diagnosticLogger);
        }

        // The next read uses the original line clock, before HSync or pilot refinement.
        double nextFieldOffsetSamples = _fieldReadPosition.NextOffsetSamples(
            refinedPulses,
            lineLocations.Locations,
            line0.FirstHSyncLocation,
            line0.Location,
            meanLineLength,
            currentFieldLineCount,
            parity.IsFirstField);
        if (_settings.DecodeLaserDiscVbi)
        {
            lineLocations = LaserDiscLineLocationRepair.MarkDerivativeErrors(lineLocations);
        }

        if (_settings.UseCvbsReceiver && _hSyncRefiner.Enabled)
        {
            lineLocations = lineLocations with
            {
                Locations = CvbsReceiver.RefineHSync(collected.PulseReference, lineLocations.Locations, _syncAnalyzer.SampleRateHz)
            };
        }
        else
        {
            lineLocations = _hSyncRefiner.Refine(
                span, lineLocations, activeVideoOutput, threshold, parallelizeLaserDiscLines);
        }
        if (_settings.DecodeLaserDiscVbi)
        {
            lineLocations = LaserDiscLineLocationRepair.MarkDerivativeErrors(lineLocations);
        }

        LineLocationResult laserDiscHSyncLineLocations = lineLocations;
        if (_palPilotRefiner is { } pilotRefiner
            && FormatCatalog.ParentSystem(_settings.System) == "PAL"
            && span.VideoPilot is { Length: > 0 } pilot
            && pilot.Length == span.Video.Length)
        {
            lineLocations = pilotRefiner.Refine(pilot, lineLocations);
        }
        if (_settings.DecodeVbiData && FormatCatalog.ParentSystem(_settings.System) == "PAL")
        {
            lineLocations = LaserDiscLineLocationRepair.FixBadLines(
                lineLocations,
                _settings.System,
                markDerivativeErrors: _settings.DecodeLaserDiscVbi);
        }

        return new TbcReconstructedField(
            span, activeVideoOutput, parity, line0, lineLocations, laserDiscHSyncLineLocations,
            timing, threshold, meanLineLength, nextFieldOffsetSamples, currentFieldLineCount,
            rawPulses.Count, classified.Count);
    }

    internal static int RequiredVhsPayloadSampleCount(
        int availableSampleCount,
        double line0Location,
        ReadOnlySpan<double> lineLocations,
        double meanLineLength,
        int processedLines)
    {
        if (!double.IsFinite(line0Location)
            || !double.IsFinite(meanLineLength)
            || meanLineLength <= 0.0
            || line0Location < 0.0)
        {
            return availableSampleCount;
        }

        double requiredEnd = line0Location + ((processedLines + 2.0) * meanLineLength);
        for (int i = 0; i < lineLocations.Length; i++)
        {
            double location = lineLocations[i];
            if (double.IsFinite(location))
            {
                if (location < 0.0)
                {
                    return availableSampleCount;
                }

                requiredEnd = Math.Max(requiredEnd, location + meanLineLength);
            }
        }

        if (!double.IsFinite(requiredEnd) || requiredEnd >= availableSampleCount)
        {
            return availableSampleCount;
        }

        return Math.Clamp((int)Math.Ceiling(requiredEnd), 0, availableSampleCount);
    }

    internal void ThrowIfInsufficientFieldData(
        RfDecodedSpan span,
        IReadOnlyList<Pulse> rawPulses,
        double line0Location,
        double meanLineLength,
        int processedLines,
        bool hasPreviousVhsFieldNumber,
        Action<string, string>? diagnosticLogger)
    {
        if (_settings.DecodeType is null || meanLineLength <= 0.0)
        {
            return;
        }

        bool tape = string.Equals(_settings.DecodeType, "vhs", StringComparison.Ordinal);
        double availableEnd = tape || _settings.UseCvbsReceiver
            ? span.AvailableSampleCountOverride ?? span.Input.Length
            : rawPulses[^1].Start;
        double lastLine = tape
            ? ((availableEnd - line0Location) / meanLineLength) - 1.0
            : (availableEnd - line0Location) / meanLineLength;
        if (lastLine >= processedLines)
        {
            return;
        }

        if (_settings.UseCvbsReceiver && _settings.Debug)
        {
            diagnosticLogger?.Invoke("DEBUG", FormattableString.Invariant(
                $"CVBS short field window at {span.StartSample}: line zero {line0Location:F1}, available samples {availableEnd:F0}, required lines {processedLines}, available lines {lastLine:F1}."));
        }

        if (tape && hasPreviousVhsFieldNumber)
        {
            diagnosticLogger?.Invoke(
                "INFO",
                "lastline = " + PythonNamespaceFormatter.FormatValue(lastLine)
                + ", proclines = " + processedLines
                + ", meanlinelen = " + PythonNamespaceFormatter.FormatValue(meanLineLength)
                + ", line0loc = " + PythonNamespaceFormatter.FormatValue(line0Location)
                + ")");
            diagnosticLogger?.Invoke(
                "INFO",
                "Did not find the expected number of lines (lastline < proclines) , skipping a tiny bit");
        }

        double suggested = line0Location - (meanLineLength * 20.0);
        if (!string.Equals(_settings.DecodeType, "ld", StringComparison.Ordinal))
        {
            suggested = Math.Max(suggested, _syncAnalyzer.NominalLineLength);
        }
        throw _recovery.CreateFailure(
            TbcFieldDecodeRecoveryKind.InsufficientData,
            "Missing data at the end of the decoded field.",
            suggested);
    }
}
