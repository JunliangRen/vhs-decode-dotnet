using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal sealed record Line0Resolution(
    double Location,
    bool UsedFallback,
    bool? ExpectedFirstField,
    int ExpectedFirstFieldConfidence,
    bool UsedPreviousEstimate = false,
    double FirstHSyncLocation = double.NaN,
    double UnalignedFirstHSyncLocation = double.NaN,
    int InitialSyncConfidence = 100);

internal sealed record Line0FallbackCandidate(
    double ExpectedLocation,
    double Location,
    bool? ExpectedFirstField,
    int ExpectedFirstFieldConfidence);

internal sealed class TbcFieldSyncRecovery(
    SyncAnalyzer syncAnalyzer,
    string? decodeType,
    string system,
    int outputLineCount,
    bool useCvbsReceiver,
    bool decodeLaserDiscVbi,
    int fieldOrderConfidence,
    SyncDetectionOptions syncOptions)
{
    internal TbcFieldSyncHistory History { get; } = new(decodeType, system, syncAnalyzer.NumPulses, outputLineCount);

    internal (FieldParityDetection Parity, Line0Resolution Line0) LocateField(
        RfDecodedSpan span,
        IReadOnlyList<ClassifiedSyncPulse> pulses,
        IReadOnlyList<Pulse> fallbackRawPulses,
        SyncTiming timing,
        double meanLineLength,
        double? trackedLine0,
        FieldParityDetection? trackedParity,
        int previousSkipCheckScore,
        Action<string, string>? diagnosticLogger)
    {
        Line0FallbackCandidate? fallback = TryResolveFallbackLine0(
            pulses, fallbackRawPulses, span.VideoLowPass ?? span.Video, timing,
            span.StartSample, meanLineLength, diagnosticLogger);
        FieldParityDetection parity = trackedParity ?? FieldParityDetector.ResolveCadence(
            pulses, meanLineLength, system, History.FieldLines, History.PreviousDetectedFirstField,
            fieldOrderConfidence, History.PreviousFirstHSyncLocation.HasValue, fallback is not null,
            fallback?.ExpectedFirstField, fallback?.ExpectedFirstFieldConfidence ?? -1);

        // Cadence advances even if line-zero recovery rejects this span.
        History.PreviousDetectedFirstField = parity.IsFirstField;
        Line0Resolution line0 = trackedLine0 is { } tracked
            ? new Line0Resolution(tracked, false, parity.IsFirstField, parity.Confidence)
            : ResolveLine0Location(
                pulses, span.StartSample, meanLineLength, parity.IsFirstField, fallback, previousSkipCheckScore);
        if (decodeType == "vhs")
        {
            // VHS keeps this anchor even if its end-of-field check rejects the span.
            History.Update(span.StartSample, line0, meanLineLength, parity);
        }

        return (parity, line0);
    }

    private Line0Resolution ResolveLine0Location(
        IReadOnlyList<ClassifiedSyncPulse> refinedPulses,
        long spanStartSample,
        double meanLineLength,
        bool estimatedFirstField,
        Line0FallbackCandidate? fallback,
        int previousSkipCheckScore)
    {
        int currentFieldLines = History.FieldLineCount(estimatedFirstField);
        VBlankPulseGroup? firstVBlank = FindValidVBlankGroup(refinedPulses, meanLineLength);
        if (firstVBlank is not null
            && decodeLaserDiscVbi
            && !LaserDiscPlayerSkipDetector.IsFirstVBlankWithinPulseLimit(
                refinedPulses,
                firstVBlank.Equalizing1Start,
                previousSkipCheckScore))
        {
            firstVBlank = null;
        }

        // With no prevfield, v0.4.0 trusts the decoder-specific PAL VSync
        // formula before considering the generic local/next consensus.
        Line0Resolution? initialPalSecondField = TbcLine0Consensus.TryResolveInitialPalSecondFieldLine0(
            decodeType,
            system,
            History.PreviousFirstHSyncLocation.HasValue,
            firstVBlank,
            syncAnalyzer.NumPulses,
            syncAnalyzer.NominalLineLength,
            estimatedFirstField);
        if (initialPalSecondField is not null)
        {
            return initialPalSecondField;
        }

        VBlankPulseGroup? lastVBlank = firstVBlank is null
            ? null
            : FindValidVBlankGroup(
                refinedPulses,
                meanLineLength,
                firstVBlank.Equalizing1Start + ((currentFieldLines - 2.0) * meanLineLength));
        VBlankSyncConsensus? vBlankConsensus = firstVBlank is null
            ? null
            : VBlankSyncResolver.EstimateLine0FromGroups(
                refinedPulses,
                firstVBlank,
                lastVBlank,
                meanLineLength,
                system,
                syncAnalyzer.NumPulses,
                estimatedFirstField,
                currentFieldLines);
        if (TbcLine0Consensus.UsesTransitionVBlankConsensus(decodeType)
            || vBlankConsensus is null
            || (vBlankConsensus.First is null
                && vBlankConsensus.Last is null
                && vBlankConsensus.Combined is null))
        {
            IReadOnlyList<int> fieldLines = History.FieldLines;
            vBlankConsensus = VBlankSyncResolver.EstimateLine0FromTransitions(
                refinedPulses,
                meanLineLength,
                system,
                syncAnalyzer.NumPulses,
                estimatedFirstField,
                currentFieldLines,
                fieldLines[0]);
        }

        VBlankSyncEstimate? palDirectLocalEstimate = TbcLine0Consensus.TryResolvePalDirectLocalVBlankEstimate(
            decodeType,
            system,
            firstVBlank,
            syncAnalyzer.NumPulses,
            syncAnalyzer.NominalLineLength,
            estimatedFirstField);
        if (palDirectLocalEstimate is not null)
        {
            vBlankConsensus = vBlankConsensus is null
                ? new VBlankSyncConsensus(palDirectLocalEstimate, null, null)
                : vBlankConsensus with { First = palDirectLocalEstimate };
        }

        VBlankSyncEstimate? palLaserDiscNextEstimate = TbcLine0Consensus.TryResolvePalLaserDiscNextVBlankEstimate(
            decodeType,
            system,
            lastVBlank,
            syncAnalyzer.NumPulses,
            syncAnalyzer.NominalLineLength,
            meanLineLength,
            estimatedFirstField,
            currentFieldLines);
        if (palLaserDiscNextEstimate is not null)
        {
            vBlankConsensus = vBlankConsensus is null
                ? new VBlankSyncConsensus(null, palLaserDiscNextEstimate, null)
                : vBlankConsensus with { Last = palLaserDiscNextEstimate, Combined = null };
        }

        // The receiver has already tested the previous line clock against the
        // waveform. A blind projection after that test fails can keep emitting
        // fields at the wrong vertical position across a source switch.
        Line0Resolution? previousEstimate = useCvbsReceiver
            ? null
            : History.TryEstimateLine0FromPrevious(
                refinedPulses,
                spanStartSample,
                meanLineLength,
                currentFieldLines,
                estimatedFirstField);
        if (TbcLine0Consensus.UsesLegacyThreeWayLine0Consensus(decodeType)
            && vBlankConsensus?.First is { } first
            && vBlankConsensus.Last is { } next
            && previousEstimate is not null)
        {
            return TbcLine0Consensus.SelectLegacyThreeWayLine0Consensus(first, next, previousEstimate);
        }

        if (vBlankConsensus?.Combined is { } combined)
        {
            return new Line0Resolution(
                combined.Line0Location,
                UsedFallback: false,
                fallback?.ExpectedFirstField,
                fallback?.ExpectedFirstFieldConfidence ?? 0,
                FirstHSyncLocation: combined.FirstHSyncLocation,
                UnalignedFirstHSyncLocation: combined.UnalignedFirstHSyncLocation,
                InitialSyncConfidence: History.InitialLine0SyncConfidence(
                    hasStrongLocalEstimate: true,
                    hasNextEstimate: true));
        }

        if (fallback is not null)
        {
            return AlignLine0Anchor(
                refinedPulses,
                fallback.Location,
                meanLineLength,
                currentFieldLines,
                estimatedFirstField,
                usedFallback: true,
                fallback.ExpectedFirstField,
                fallback.ExpectedFirstFieldConfidence);
        }

        VBlankSyncEstimate? singleVBlank = TbcLine0Consensus.SelectSingleVBlankEstimate(
            vBlankConsensus, History.PreviousFirstHSyncLocation is > 0.0);
        if (singleVBlank is not null)
        {
            return new Line0Resolution(
                singleVBlank.Line0Location,
                UsedFallback: false,
                null,
                0,
                FirstHSyncLocation: singleVBlank.FirstHSyncLocation,
                UnalignedFirstHSyncLocation: singleVBlank.UnalignedFirstHSyncLocation,
                InitialSyncConfidence: History.InitialLine0SyncConfidence(
                    hasStrongLocalEstimate: vBlankConsensus?.First is not null,
                    hasNextEstimate: vBlankConsensus?.Last is not null));
        }

        if (previousEstimate is not null)
        {
            return previousEstimate;
        }

        // The decode CLIs require a vblank, fallback, or previous-field anchor.
        // The untyped path is retained for small direct pipeline fixtures.
        double? firstHSync = decodeType is null
            ? FindFirstHSyncLocation(refinedPulses)
            : null;
        if (firstHSync.HasValue)
        {
            return AlignLine0Anchor(
                refinedPulses,
                firstHSync.Value,
                meanLineLength,
                currentFieldLines,
                estimatedFirstField,
                usedFallback: false,
                expectedFirstField: null,
                expectedFirstFieldConfidence: 0);
        }

        throw CreateFailure(
            TbcFieldDecodeRecoveryKind.NoFirstHSync,
            "No HSYNC pulse was detected in the decoded span.");
    }

    private Line0Resolution AlignLine0Anchor(
        IReadOnlyList<ClassifiedSyncPulse> classified,
        double line0Location,
        double meanLineLength,
        int currentFieldLines,
        bool isFirstField,
        bool usedFallback,
        bool? expectedFirstField,
        int expectedFirstFieldConfidence)
    {
        double firstHSyncLine = VBlankSyncResolver.FirstHSyncLine(
            system,
            syncAnalyzer.NumPulses,
            isFirstField);
        double unalignedFirstHSync = Math.Round(
            line0Location + (meanLineLength * firstHSyncLine),
            MidpointRounding.AwayFromZero);
        double firstHSync = TbcLine0Consensus.AlignFirstHSyncToValidPulses(
            classified,
            unalignedFirstHSync,
            meanLineLength,
            firstHSyncLine,
            currentFieldLines);
        return new Line0Resolution(
            firstHSync - (meanLineLength * firstHSyncLine),
            usedFallback,
            expectedFirstField,
            expectedFirstFieldConfidence,
            FirstHSyncLocation: firstHSync,
            UnalignedFirstHSyncLocation: unalignedFirstHSync);
    }

    internal VBlankPulseGroup? FindValidVBlankGroup(
        IReadOnlyList<ClassifiedSyncPulse> classified,
        double meanLineLength,
        double? minimumEqualizing1Start = null)
    {
        double? minimum = minimumEqualizing1Start;
        while (true)
        {
            int blankLengthThreshold = string.Equals(decodeType, "vhs", StringComparison.Ordinal)
                ? 9
                : 12;
            VBlankPulseGroup? group = VBlankSyncResolver.FindFirstGroup(
                classified,
                minimum,
                blankLengthThreshold);
            if (group is null)
            {
                return null;
            }

            if (ShouldRetainVBlankGroup(
                decodeType,
                group,
                meanLineLength,
                syncAnalyzer.NumPulses))
            {
                return group;
            }

            minimum = group.Equalizing1Start;
        }
    }

    internal static bool ShouldRetainVBlankGroup(
        string? decodeType,
        VBlankPulseGroup group,
        double meanLineLength,
        int numEqualizingPulses)
        => string.Equals(decodeType, "vhs", StringComparison.Ordinal)
            || VBlankSyncResolver.HasValidStateMachineTiming(
                group,
                meanLineLength,
                numEqualizingPulses);

    internal Line0FallbackCandidate? TryResolveFallbackLine0(
        IReadOnlyList<ClassifiedSyncPulse> validPulses,
        IReadOnlyList<Pulse> rawPulses,
        ReadOnlySpan<double> demodLowPass,
        SyncTiming timing,
        long spanStartSample,
        double meanLineLength,
        Action<string, string>? diagnosticLogger)
    {
        if (!syncOptions.UseFallbackVSync || meanLineLength <= 0.0)
        {
            return null;
        }

        double? expectedLine0 = null;
        bool? expectedFirstField = null;
        if (History.PreviousFirstHSyncLocation.HasValue
            && History.PreviousFirstHSyncReadLocation.HasValue)
        {
            IReadOnlyList<int> historyFieldLines = History.FieldLines;
            double linesPerField = (historyFieldLines[0] + historyFieldLines[1]) / 2.0;
            double previousAbsolute = History.PreviousFirstHSyncReadLocation.Value
                + History.PreviousFirstHSyncLocation.Value;
            double prediction = previousAbsolute
                + ((linesPerField - 8.0) * meanLineLength)
                - spanStartSample;
            if (double.IsFinite(prediction))
            {
                expectedLine0 = prediction;
                expectedFirstField = History.PreviousDetectedFirstField.HasValue
                    ? !History.PreviousDetectedFirstField.Value
                    : null;
            }
        }

        IReadOnlyList<int> fieldLines = History.FieldLines;
        FallbackVSyncResolution? resolution = FallbackVSyncResolver.Resolve(
            validPulses,
            rawPulses,
            demodLowPass,
            timing.VSync,
            syncAnalyzer.NominalLineLength,
            syncAnalyzer.NumPulses,
            fieldLines[0] + fieldLines[1],
            syncOptions.RelaxedLine0,
            expectedLine0,
            expectedFirstField);
        if (resolution?.DiagnosticMessage is { } diagnosticMessage)
        {
            diagnosticLogger?.Invoke("INFO", diagnosticMessage);
        }

        return resolution is null
            ? null
            : new Line0FallbackCandidate(
                expectedLine0 ?? resolution.Line0Location,
                resolution.Line0Location,
                resolution.IsFirstField,
                resolution.FirstFieldConfidence);
    }

    private static double? FindFirstHSyncLocation(IReadOnlyList<ClassifiedSyncPulse> classified)
    {
        foreach (ClassifiedSyncPulse pulse in classified)
        {
            if (pulse.Kind == SyncPulseKind.HSync)
            {
                return pulse.Pulse.Start;
            }
        }

        return null;
    }

    internal InvalidOperationException CreateFailure(
        TbcFieldDecodeRecoveryKind kind,
        string message,
        double? suggestedOffsetSamples = null)
    {
        if (decodeType is null)
        {
            return new InvalidOperationException(message);
        }

        bool tape = string.Equals(decodeType, "vhs", StringComparison.Ordinal);
        double suggested = suggestedOffsetSamples ?? kind switch
        {
            TbcFieldDecodeRecoveryKind.NoSyncPulses => syncAnalyzer.SampleRateHz / (tape ? 10.0 : 1.0),
            TbcFieldDecodeRecoveryKind.NoFirstHSync => syncAnalyzer.NominalLineLength * (tape ? 100.0 : 200.0),
            _ => syncAnalyzer.NominalLineLength
        };
        long offset = checked((long)suggested);
        return new TbcFieldDecodeRecoveryException(
            kind,
            offset,
            message,
            stopAfterDecodedFields: !tape && kind == TbcFieldDecodeRecoveryKind.NoSyncPulses);
    }
}
