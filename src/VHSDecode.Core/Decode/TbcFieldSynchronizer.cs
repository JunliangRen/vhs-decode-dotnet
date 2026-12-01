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

internal sealed partial class TbcFieldSynchronizer(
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
    private const int LineLocationLookahead = 10;
    private readonly List<ClassifiedSyncPulse> _classifiedPulseWorkspace = [];
    private readonly List<ClassifiedSyncPulse> _refinedPulseWorkspace = [];
    private readonly ExactLengthDoubleWorkspaceCache _dcOffsetLowPassWorkspaces = new(2);

    private readonly VideoOutputConverter _videoOutput = videoOutput;
    private VideoOutputConverter _currentCvbsOutputConverter = videoOutput;

    internal (double SyncLevel, double BlankLevel)? LastDetectedSyncLevels { get; set; }
    internal bool VhsLineLocationIssues { get; set; }
    internal (double SyncLevel, double BlankLevel)? DelayedCvbsSyncLevels { get; set; }
    internal VideoOutputConverter CurrentVhsVideoOutput { get; set; } = videoOutput;
    internal VideoOutputConverter? LaserDiscSyncConverter { get; set; }
    internal bool VhsPulseSearchInitialized { get; set; }
    internal VsyncSerrationDetector? SerrationDetector => serrationDetector;
    internal VhsFieldLevelState? FieldLevelState => fieldLevelState;
    internal bool CurrentVhsVSyncLevelRefinementEnabled
        => vhsVSyncLevelRefiner is not null && !settings.SyncDetection.UseSavedLevels;

    internal VideoOutputConverter CurrentCvbsOutputConverter
    {
        get => Volatile.Read(ref _currentCvbsOutputConverter);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            Volatile.Write(ref _currentCvbsOutputConverter, value);
        }
    }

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
        bool isVhs = string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal);
        FieldPulses collected = CollectPulses(
            prepared, isVhs, fieldNumber, laserDiscAgcConverter);
        double threshold = collected.Threshold;
        VideoOutputConverter activeVideoOutput = collected.VideoOutput;
        IReadOnlyList<Pulse> rawPulses = collected.RawPulses;
        VhsSyncDetectionResult? currentVhsSync = collected.VhsSync;
        double? trackedCvbsLineZero = collected.CvbsLineZero;

        SyncTiming timing = syncAnalyzer.EstimateTiming(
            rawPulses,
            preserveVhsEmptyHSyncMedianUnits: isVhs);
        IReadOnlyList<ClassifiedSyncPulse> classified = syncAnalyzer.ClassifyPulses(
            rawPulses,
            timing,
            _classifiedPulseWorkspace);
        if (classified.Count == 0 && !isVhs && !trackedCvbsLineZero.HasValue)
        {
            throw recovery.CreateFailure(
                TbcFieldDecodeRecoveryKind.NoFirstHSync,
                "No classified sync pulses were detected in the decoded span.");
        }

        // v0.4.0 still advances VHS field cadence when raw pulses exist but
        // refinement rejects every pulse, then recovers from the missing line zero.
        IReadOnlyList<Pulse> fallbackRawPulses = rawPulses;
        IReadOnlyList<ClassifiedSyncPulse> refinedPulses;
        if (isVhs
            && (vhsSyncDetector is null || prepared.ExplicitThreshold))
        {
            refinedPulses = syncAnalyzer.RefinePulses(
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
            refinedPulses = syncAnalyzer.RefinePulses(
                rawPulses,
                timing,
                _refinedPulseWorkspace);
        }

        double meanLineLength = trackedCvbsLineZero.HasValue ? syncAnalyzer.NominalLineLength
            : syncAnalyzer.ComputeMeanLineLength(refinedPulses);
        (FieldParityDetection parity, Line0Resolution line0) = recovery.LocateField(
            span, refinedPulses, fallbackRawPulses, timing, meanLineLength,
            trackedCvbsLineZero, collected.CvbsCadence, previousLaserDiscSkipCheckScore, diagnosticLogger);

        int currentFieldLineCount = recovery.History.FieldLineCount(parity.IsFirstField);
        int processedLines = settings.DecodeLaserDiscVbi
            ? LaserDiscProcessedLineCount(parity.IsFirstField)
            : NonLaserDiscProcessedLineCount(
                settings.DecodeType,
                settings.System,
                settings.OutputLineCount);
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
        else if (settings.DecodeLaserDiscVbi)
        {
            double? nextVBlankLocation = FindNextVBlankEqualizing1(refinedPulses, line0.Location, meanLineLength);
            lineLocations = LaserDiscLineLocationBuilder.Build(
                refinedPulses,
                line0.Location,
                nextVBlankLocation,
                meanLineLength,
                syncAnalyzer.NominalLineLength,
                currentFieldLineCount,
                processedLines,
                settings.OutputLineCount).LineLocations;
        }
        else
        {
            // PAL CVBS passes line0 directly to valid_pulses_to_linelocs and
            // keeps NumPy's earlier pulse when a half-line is exactly tied.
            bool usePalCvbsLine0Anchor = settings.DecodeType == "cvbs"
                && FormatCatalog.ParentSystem(settings.System) == "PAL";
            double firstHSyncLine = VBlankSyncResolver.FirstHSyncLine(
                settings.System,
                syncAnalyzer.NumPulses,
                parity.IsFirstField);
            lineLocations = syncAnalyzer.BuildUpstreamLineLocations(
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
                || settings.PreserveRawMetricSources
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
                    Video = AddDcOffset(span.Video, prepared.DeferredVideoDcOffset)
                };
            }
        }

        if (currentVhsSync is not null
            && CurrentVhsVSyncLevelRefinementEnabled
            && !prepared.ExplicitThreshold)
        {
            VhsVSyncLevelRefinementResult refinedLevels =
                settings.UseApproxFloat32FieldPayloads
                    ? vhsVSyncLevelRefiner!.RefineField(
                        span.RequireFloat32Video(),
                        line0.Location,
                        meanLineLength,
                        currentVhsSync.SyncTipLevel,
                        currentVhsSync.BlankLevel)
                    : vhsVSyncLevelRefiner!.RefineField(
                        span.Video,
                        line0.Location,
                        meanLineLength,
                        currentVhsSync.SyncTipLevel,
                        currentVhsSync.BlankLevel);
            activeVideoOutput = ApplyCurrentVhsVSyncLevels(
                refinedLevels,
                activeVideoOutput);
            threshold = activeVideoOutput.IreToHz(activeVideoOutput.VSyncIre / 2.0);
        }

        if (string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal))
        {
            CompleteVhsLineLocationComputation(lineLocations.Filled, diagnosticLogger);
        }

        double nextFieldOffsetSamples = ComputeNextFieldOffsetSamples(
            refinedPulses,
            lineLocations.Locations,
            line0.FirstHSyncLocation,
            line0.Location,
            meanLineLength,
            currentFieldLineCount,
            parity.IsFirstField);
        if (settings.DecodeLaserDiscVbi)
        {
            lineLocations = LaserDiscLineLocationRepair.MarkDerivativeErrors(lineLocations);
        }

        if (settings.UseCvbsReceiver && hSyncRefiner.Enabled)
        {
            lineLocations = lineLocations with
            {
                Locations = CvbsReceiver.RefineHSync(collected.PulseReference, lineLocations.Locations, syncAnalyzer.SampleRateHz)
            };
        }
        else
        {
            lineLocations = hSyncRefiner.Refine(
                span, lineLocations, activeVideoOutput, threshold, parallelizeLaserDiscLines);
        }
        if (settings.DecodeLaserDiscVbi)
        {
            lineLocations = LaserDiscLineLocationRepair.MarkDerivativeErrors(lineLocations);
        }

        LineLocationResult laserDiscHSyncLineLocations = lineLocations;
        if (palPilotRefiner is { } pilotRefiner
            && FormatCatalog.ParentSystem(settings.System) == "PAL"
            && span.VideoPilot is { Length: > 0 } pilot
            && pilot.Length == span.Video.Length)
        {
            lineLocations = pilotRefiner.Refine(pilot, lineLocations);
        }
        if (settings.DecodeVbiData && FormatCatalog.ParentSystem(settings.System) == "PAL")
        {
            lineLocations = LaserDiscLineLocationRepair.FixBadLines(
                lineLocations,
                settings.System,
                markDerivativeErrors: settings.DecodeLaserDiscVbi);
        }

        return new TbcReconstructedField(
            span, activeVideoOutput, parity, line0, lineLocations, laserDiscHSyncLineLocations,
            timing, threshold, meanLineLength, nextFieldOffsetSamples, currentFieldLineCount,
            rawPulses.Count, classified.Count);
    }

    private readonly record struct FieldPulses(
        double[] PulseReference,
        IReadOnlyList<Pulse> RawPulses,
        VhsSyncDetectionResult? VhsSync,
        VideoOutputConverter VideoOutput,
        double Threshold,
        double? CvbsLineZero,
        FieldParityDetection? CvbsCadence);

    private FieldPulses CollectPulses(
        SyncPreparedSpan prepared,
        bool isVhs,
        int fieldNumber,
        VideoOutputConverter? laserDiscAgcConverter)
    {
        RfDecodedSpan span = prepared.Span;
        if (isVhs)
        {
            // Upstream leaves this set when field processing exits before a
            // trustworthy line-location result is produced.
            VhsLineLocationIssues = true;
        }

        double threshold = prepared.Threshold;
        if (settings.UseApproxFloat32Sync && prepared.ExplicitThreshold)
        {
            throw new NotSupportedException(
                "The aggressive Approx float32 sync path does not support an explicit sync threshold; no partial fallback was performed.");
        }
        VideoOutputConverter activeVideoOutput = prepared.ConverterOverride
            ?? laserDiscAgcConverter
            ?? LaserDiscSyncConverter
            ?? _videoOutput;
        double[] pulseReference = span.VideoLowPass ?? span.Video;
        VhsSyncDetectionResult? currentVhsSync = null;
        IReadOnlyList<Pulse> rawPulses;
        if (prepared.ReceiverSync is { } receiverSync)
        {
            rawPulses = receiverSync.Pulses;
        }
        else if (vhsSyncDetector is not null && !prepared.ExplicitThreshold)
        {
            if (settings.UseApproxFloat32Sync)
            {
                float[] float32PulseReference = span.VideoLowPassFloat32
                    ?? throw new InvalidOperationException(
                        "The aggressive Approx sync contract did not provide a float32 low-pass field buffer.");
                if (float32PulseReference.Length != span.SampleCount)
                {
                    throw new InvalidOperationException(
                        "The aggressive Approx float32 sync buffer length did not match the decoded field span.");
                }

                currentVhsSync = vhsSyncDetector.DetectApproxFloat32(
                    float32PulseReference,
                    detectLevels: !prepared.UsedSavedLevels,
                    syncTipEstimate: activeVideoOutput.Ire0,
                    blankingEstimate: activeVideoOutput.IreToHz(activeVideoOutput.VSyncIre));
            }
            else
            {
                currentVhsSync = vhsSyncDetector.Detect(
                    pulseReference,
                    detectLevels: !prepared.UsedSavedLevels,
                    syncTipEstimate: activeVideoOutput.Ire0,
                    blankingEstimate: activeVideoOutput.IreToHz(activeVideoOutput.VSyncIre));
            }
            rawPulses = currentVhsSync.Pulses
                .Select(static pulse => new Pulse(pulse.Start, pulse.Length))
                .ToArray();
            activeVideoOutput = ApplyCurrentVhsLevels(currentVhsSync, activeVideoOutput);
            threshold = activeVideoOutput.IreToHz(activeVideoOutput.VSyncIre / 2.0);
        }
        else
        {
            rawPulses = FindRawPulses(pulseReference, threshold);
        }

        if (string.Equals(settings.DecodeType, "ld", StringComparison.Ordinal)
            && rawPulses.Count == 0
            && fieldNumber == 0
            && !prepared.ExplicitThreshold)
        {
            double ire0 = LaserDiscFieldLevels.Percentile(pulseReference, 15.0);
            LaserDiscSyncConverter = new VideoOutputConverter(
                ire0,
                activeVideoOutput.HzIre,
                activeVideoOutput.OutputZero,
                activeVideoOutput.VSyncIre,
                activeVideoOutput.OutputScale);
            activeVideoOutput = LaserDiscSyncConverter;
            threshold = activeVideoOutput.IreToHz(-20.0);
            rawPulses = FindRawPulses(pulseReference, threshold);
        }

        CvbsReceiver.VBlankAcquisition? acquisition = prepared.ReceiverSync?.Acquisition;
        double? trackedCvbsLineZero = acquisition?.LineZero;
        bool? trackedParity = acquisition?.IsFirstField;
        if (settings.UseCvbsReceiver && recovery.History.PreviousCvbsEndLineAbsoluteSample is { } expected
            && recovery.History.PreviousDetectedFirstField is { } previousParity)
        {
            double syncSpan = prepared.ReceiverSync is { } receiverLevels ? receiverLevels.Blank - receiverLevels.Tip : 0;
            trackedCvbsLineZero = CvbsReceiver.TrackLineZero(pulseReference, expected - span.StartSample,
                syncAnalyzer.NominalLineLength, syncAnalyzer.SampleRateHz, recovery.History.FieldLineCount(!previousParity), syncSpan);
            if (trackedCvbsLineZero.HasValue)
            {
                trackedParity = !previousParity;
            }
            else if (CvbsReceiver.AcquireSync(pulseReference, syncAnalyzer.SampleRateHz, syncAnalyzer.NominalLineLength,
                FirstCvbsBlanking, RecoverCvbsBlanking) is { } reacquired)
            {
                // Once the horizontal clock loses lock, select the separator
                // for vertical acquisition instead of trusting the last field.
                rawPulses = reacquired.Pulses;
                threshold = reacquired.Threshold;
                acquisition = reacquired.Acquisition;
                trackedCvbsLineZero = acquisition?.LineZero;
                trackedParity = acquisition?.IsFirstField;
            }
        }

        if (string.Equals(settings.DecodeType, "cvbs", StringComparison.Ordinal) && prepared.ReceiverSync is null
            && !trackedCvbsLineZero.HasValue)
        {
            CvbsPulseDetectionResult? cvbsPulses = CvbsPulseDetector.Refine(
                pulseReference,
                rawPulses,
                threshold,
                syncAnalyzer,
                activeVideoOutput);
            rawPulses = cvbsPulses?.Pulses ?? [];
            threshold = cvbsPulses?.Threshold ?? threshold;
        }
        else if (string.Equals(settings.DecodeType, "ld", StringComparison.Ordinal))
        {
            CvbsPulseDetectionResult? laserDiscPulses = CvbsPulseDetector.RefineLaserDisc(
                pulseReference,
                rawPulses,
                threshold,
                syncAnalyzer,
                activeVideoOutput);
            rawPulses = laserDiscPulses?.Pulses ?? [];
            threshold = laserDiscPulses?.Threshold ?? threshold;
        }

        if (rawPulses.Count == 0 && !trackedCvbsLineZero.HasValue)
        {
            bool recoverAsMissingFieldStart = string.Equals(
                    settings.DecodeType,
                    "vhs",
                    StringComparison.Ordinal)
                && VhsPulseSearchInitialized
                && !settings.SyncDetection.UseFallbackVSync;
            throw recovery.CreateFailure(
                recoverAsMissingFieldStart
                    ? TbcFieldDecodeRecoveryKind.NoFirstHSync
                    : TbcFieldDecodeRecoveryKind.NoSyncPulses,
                recoverAsMissingFieldStart
                    ? "No field start was detected after VHS pulse search initialization."
                    : "No sync pulses were detected in the decoded span.");
        }

        if (string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal))
        {
            VhsPulseSearchInitialized = true;
        }

        FieldParityDetection? cvbsCadence = trackedParity is { } tracked
            ? new FieldParityDetection(tracked, 100,
                acquisition is null ? "CVBS horizontal cadence" : "CVBS vertical pulse cadence")
            : null;
        return new FieldPulses(
            pulseReference, rawPulses, currentVhsSync, activeVideoOutput,
            threshold, trackedCvbsLineZero, cvbsCadence);
    }

    private double ComputeNextFieldOffsetSamples(
        IReadOnlyList<ClassifiedSyncPulse> classified,
        IReadOnlyList<double> lineLocations,
        double firstHSyncLocation,
        double line0Location,
        double meanLineLength,
        int currentFieldLines,
        bool isFirstField)
    {
        if (settings.UseCvbsReceiver)
        {
            // Leave a consistent lead-in for the following vertical interval.
            // A spurious broad pulse later in this span must not move the read.
            return Math.Max(1, line0Location + (currentFieldLines - 13) * meanLineLength + settings.InputBlockCutSamples);
        }
        if (string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal)
            && double.IsFinite(firstHSyncLocation))
        {
            double fromResolvedVBlank = ComputeVhsNextFieldOffsetSamples(
                settings.System,
                syncAnalyzer.NumPulses,
                isFirstField,
                currentFieldLines,
                meanLineLength,
                firstHSyncLocation,
                syncAnalyzer.NominalLineLength,
                settings.InputBlockCutSamples);
            if (double.IsFinite(fromResolvedVBlank) && fromResolvedVBlank > 0.0)
            {
                return fromResolvedVBlank;
            }
        }

        double? nextVBlankLine0 = FindNextVBlankLine0(classified, line0Location, meanLineLength);
        if (nextVBlankLine0.HasValue)
        {
            double fromVBlank = nextVBlankLine0.Value
                - (8.0 * syncAnalyzer.NominalLineLength)
                + settings.InputBlockCutSamples;
            if (double.IsFinite(fromVBlank) && fromVBlank > 0.0)
            {
                return fromVBlank;
            }
        }

        int fallbackLine = Math.Max(0, settings.OutputLineCount - 7);
        if (lineLocations.Count > fallbackLine)
        {
            double fromLineLocations = lineLocations[fallbackLine];
            if (double.IsFinite(fromLineLocations) && fromLineLocations > 0.0)
            {
                return fromLineLocations + settings.InputBlockCutSamples;
            }
        }

        return Math.Max(
            1.0,
            line0Location + (fallbackLine * meanLineLength) + settings.InputBlockCutSamples);
    }

    internal static double ComputeVhsNextFieldOffsetSamples(
        string system,
        int numEqualizingPulses,
        bool isFirstField,
        int currentFieldLines,
        double meanLineLength,
        double firstHSyncLocation,
        double nominalLineLength,
        int inputBlockCutSamples)
    {
        if (!double.IsFinite(nominalLineLength) || nominalLineLength <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(nominalLineLength));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(inputBlockCutSamples);
        double nextFieldLocation = VBlankSyncResolver.NextFieldLocation(
            system,
            numEqualizingPulses,
            isFirstField,
            currentFieldLines,
            meanLineLength,
            firstHSyncLocation);
        return nextFieldLocation
            - (8.0 * nominalLineLength)
            + inputBlockCutSamples;
    }

    private double? FindNextVBlankLine0(
        IReadOnlyList<ClassifiedSyncPulse> classified,
        double line0Location,
        double meanLineLength)
    {
        VBlankPulseGroup? group = recovery.FindValidVBlankGroup(
            classified,
            meanLineLength,
            line0Location + (40.0 * meanLineLength));
        if (group is null)
        {
            return null;
        }

        double firstLocation;
        int pulseType;
        if (group.VSyncStart.HasValue)
        {
            firstLocation = group.VSyncStart.Value;
            pulseType = (int)SyncPulseKind.VSync;
        }
        else
        {
            firstLocation = group.Equalizing1Start;
            pulseType = (int)SyncPulseKind.Equalizing;
        }

        double inputLineLength = syncAnalyzer.NominalLineLength;
        double distanceFromLine1 = ((pulseType - 1) * syncAnalyzer.NumPulses) * 0.5;
        double distanceFromPreviousHSync = (firstLocation - group.PreviousHSync) / inputLineLength;
        long halfLineDistance = checked((long)Math.Round(
            distanceFromPreviousHSync * 2.0,
            MidpointRounding.ToEven));

        bool isPal = FormatCatalog.ParentSystem(settings.System) == "PAL";
        bool firstField = (halfLineDistance & 1L) == (isPal ? 1L : 0L);
        if ((((long)(distanceFromLine1 * 2.0)) & 1L) != 0L)
        {
            firstField = !firstField;
        }

        double equalizingGap = isPal
            ? firstField ? 0.5 : 1.0
            : firstField ? 1.0 : 0.5;
        return Math.Truncate(
            firstLocation - ((equalizingGap + distanceFromLine1) * inputLineLength));
    }

    private IReadOnlyList<Pulse> FindRawPulses(ReadOnlySpan<double> syncReference, double threshold)
    {
        if (string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal))
        {
            return PulseDetection.FindPulses(
                syncReference,
                threshold,
                minimumSyncLength: Math.Max(0, (int)Math.Ceiling(syncAnalyzer.UsecToSamples(syncAnalyzer.EqualizingPulseUs) / 8.0)),
                maximumSyncLength: Math.Max(1, (int)(syncAnalyzer.NominalLineLength * 5.0)));
        }

        if (settings.DecodeType is "cvbs" or "ld")
        {
            return PulseDetection.FindPulses(
                syncReference,
                threshold,
                minimumSyncLength: 0,
                maximumSyncLength: 5000);
        }

        return syncAnalyzer.FindRawPulses(
            syncReference,
            threshold,
            minimumPulseUs: Math.Max(0.1, syncAnalyzer.EqualizingPulseUs - 1.0),
            maximumPulseUs: syncAnalyzer.VSyncPulseUs + 2.0);
    }

    private double? FindNextVBlankEqualizing1(
        IReadOnlyList<ClassifiedSyncPulse> classified,
        double line0Location,
        double meanLineLength)
    {
        return recovery.FindValidVBlankGroup(
            classified,
            meanLineLength,
            line0Location + (40.0 * meanLineLength))?.Equalizing1Start;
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
        if (settings.DecodeType is null || meanLineLength <= 0.0)
        {
            return;
        }

        bool tape = string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal);
        double availableEnd = tape || settings.UseCvbsReceiver
            ? span.AvailableSampleCountOverride ?? span.Input.Length
            : rawPulses[^1].Start;
        double lastLine = tape
            ? ((availableEnd - line0Location) / meanLineLength) - 1.0
            : (availableEnd - line0Location) / meanLineLength;
        if (lastLine >= processedLines)
        {
            return;
        }

        if (settings.UseCvbsReceiver && settings.Debug)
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
        if (!string.Equals(settings.DecodeType, "ld", StringComparison.Ordinal))
        {
            suggested = Math.Max(suggested, syncAnalyzer.NominalLineLength);
        }
        throw recovery.CreateFailure(
            TbcFieldDecodeRecoveryKind.InsufficientData,
            "Missing data at the end of the decoded field.",
            suggested);
    }

    private int LaserDiscLineOffset(bool? isFirstField)
        => LaserDiscLineTiming.FieldLineOffset(FormatCatalog.ParentSystem(settings.System) == "PAL", isFirstField);

    private int LaserDiscProcessedLineCount(bool? isFirstField)
    {
        int palLookahead = FormatCatalog.ParentSystem(settings.System) == "PAL" ? 3 : 0;
        return checked(
            settings.OutputLineCount
            + LaserDiscLineOffset(isFirstField)
            + LineLocationLookahead
            + palLookahead);
    }

    internal static int NonLaserDiscProcessedLineCount(
        string? decodeType,
        string system,
        int outputLineCount)
    {
        int palCvbsLookahead = string.Equals(decodeType, "cvbs", StringComparison.Ordinal)
            && FormatCatalog.ParentSystem(system) == "PAL"
                ? 3
                : 0;
        return checked(outputLineCount + LineLocationLookahead + palCvbsLookahead);
    }
}
