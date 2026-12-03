using System.Runtime.InteropServices;
using System.Security.Cryptography;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed partial class TbcFieldSynchronizer
{
    internal SyncPreparedSpan PrepareSpan(
        RfDecodedSpan span,
        double? explicitThreshold,
        VideoOutputConverter? laserDiscAgcConverter,
        Action<string, string>? diagnosticLogger,
        bool allowSavedLevels = true,
        bool fallbackToSavedLevels = true)
    {
        if (explicitThreshold.HasValue)
        {
            return new SyncPreparedSpan(span, explicitThreshold.Value, ExplicitThreshold: true);
        }

        if (settings.UseCvbsReceiver && CvbsReceiver.AcquireSync(span.VideoLowPass ?? span.Video,
            syncAnalyzer.SampleRateHz, syncAnalyzer.NominalLineLength,
            recovery.History.PreviousCvbsEndLineAbsoluteSample is null ? FirstCvbsBlanking : null,
            recovery.History.PreviousCvbsEndLineAbsoluteSample is null ? RecoverCvbsBlanking : null) is { } receiverSync)
        {
            var converter = new VideoOutputConverter(receiverSync.Blank,
                (receiverSync.Blank - receiverSync.Tip) / -_videoOutput.VSyncIre,
                _videoOutput.OutputZero, _videoOutput.VSyncIre, _videoOutput.OutputScale);
            return new SyncPreparedSpan(span, receiverSync.Threshold, ConverterOverride: converter)
            {
                ReceiverSync = receiverSync
            };
        }

        VideoOutputConverter? converterOverride = null;
        if (settings.SyncDetection.CvbsAutoSync)
        {
            ReadOnlySpan<double> cvbsSyncReference = span.VideoLowPass is { Length: > 0 } cvbsLowPass
                ? cvbsLowPass
                : span.Video;
            CvbsSyncLevels? cvbsLevels = DelayedCvbsSyncLevels is { } measured
                ? new CvbsSyncLevels(measured.SyncLevel, measured.BlankLevel)
                : CvbsSyncLevelDetector.Find(cvbsSyncReference, syncAnalyzer);
            if (cvbsLevels.HasValue)
            {
                double hzIre = (cvbsLevels.Value.BlankLevel - cvbsLevels.Value.SyncLevel) / -_videoOutput.VSyncIre;
                if (double.IsFinite(hzIre) && hzIre != 0.0)
                {
                    converterOverride = new VideoOutputConverter(
                        cvbsLevels.Value.BlankLevel,
                        hzIre,
                        _videoOutput.OutputZero,
                        _videoOutput.VSyncIre,
                        _videoOutput.OutputScale);
                    if (settings.CanDeferCvbsOutputConversion)
                    {
                        CurrentCvbsOutputConverter = converterOverride;
                    }
                }
            }
        }

        VideoOutputConverter thresholdConverter = converterOverride
            ?? laserDiscAgcConverter
            ?? LaserDiscSyncConverter
            ?? _videoOutput;
        double defaultThreshold = thresholdConverter.IreToHz(
            string.Equals(settings.DecodeType, "ld", StringComparison.Ordinal)
                ? -20.0
                : thresholdConverter.VSyncIre / 2.0);

        if (vhsSyncDetector is not null)
        {
            bool usedSavedLevels = allowSavedLevels
                && settings.SyncDetection.UseSavedLevels
                && !VhsLineLocationIssues;
            return new SyncPreparedSpan(
                span,
                defaultThreshold,
                UsedSavedLevels: usedSavedLevels,
                ConverterOverride: CurrentVhsVideoOutput);
        }

        if (!settings.SyncDetection.DetectLevels)
        {
            return new SyncPreparedSpan(span, defaultThreshold, ConverterOverride: converterOverride);
        }

        ReadOnlySpan<double> syncReference = span.VideoLowPass is { Length: > 0 } lowPass
            ? lowPass
            : span.Video;
        if (settings.Debug && string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal))
        {
            string hash = Convert.ToHexString(MD5.HashData(MemoryMarshal.AsBytes(syncReference))).ToLowerInvariant();
            diagnosticLogger?.Invoke("DEBUG", "Hashed field sync reference " + hash);
        }

        if (allowSavedLevels
            && settings.SyncDetection.UseSavedLevels
            && LastDetectedSyncLevels.HasValue
            && !VhsLineLocationIssues)
        {
            return PrepareSyncSpanFromLevels(span, LastDetectedSyncLevels.Value, usedSavedLevels: true);
        }

        double referenceSyncLevel = _videoOutput.IreToHz(_videoOutput.VSyncIre);
        (double SyncLevel, double BlankLevel)? pendingSerrationLevels = null;
        if (serrationDetector is not null)
        {
            int serrationFieldNumber = serrationDetector.FieldCount;
            VsyncSerrationResult serration = serrationDetector.Analyze(syncReference);
            if (serration.Diagnostic == VsyncSerrationDiagnostic.UnexpectedArbitrage)
            {
                diagnosticLogger?.Invoke("WARNING", "Unexpected vsync arbitrage");
            }
            else if (serration.Diagnostic == VsyncSerrationDiagnostic.UnexpectedVideoEnvelope)
            {
                diagnosticLogger?.Invoke("WARNING", "Unexpected video envelope");
            }

            if (serration.FoundSerration
                && serration.HasLevels
                && serration.SyncLevel.HasValue
                && serration.BlankLevel.HasValue)
            {
                diagnosticLogger?.Invoke(
                    "DEBUG",
                    FormattableString.Invariant(
                        $"VBI serration levels {serration.LevelCountBeforePull} - Sync tip: {serration.SyncLevel.Value / 1e3:F2} kHz, Blanking (ire0): {serration.BlankLevel.Value / 1e3:F2} kHz"));
            }
            else if (ShouldLogVhsSerrationFallback(serrationFieldNumber))
            {
                diagnosticLogger?.Invoke(
                    "DEBUG",
                    "VBI EQ serration pulses search failed (using fallback logic)");
            }

            double? serrationSyncLevel = serration.SyncLevel;
            double? serrationBlankLevel = serration.BlankLevel;
            if (serration.FoundSerration
                && serrationSyncLevel.HasValue
                && serrationBlankLevel.HasValue)
            {
                SerrationLevelRefinement? refined = LevelDetection.RefineSerrationLevels(
                    syncReference,
                    serrationSyncLevel.Value,
                    serrationBlankLevel.Value,
                    syncAnalyzer,
                    referenceSyncLevel,
                    _videoOutput.HzIre,
                    out SerrationLevelFailureKind refinementFailure,
                    out double? measuredSyncLevel,
                    pulseEqualizingLength:
                        serrationDetector.OriginalRateEqualizingPulseLength,
                    pulseLineLength:
                        serrationDetector.OriginalRateLineLength);
                if (measuredSyncLevel.HasValue)
                {
                    fieldLevelState?.PushSyncLevel(measuredSyncLevel.Value);
                }

                if (refined is not null)
                {
                    fieldLevelState?.PushLevels(refined.SyncLevel, refined.BlankLevel);
                    serrationDetector.PushLevels(refined.SyncLevel, refined.BlankLevel);
                }
                else
                {
                    bool refinementFallbackHandled = TryResolveVhsSerrationRefinementFallback(
                        refinementFailure,
                        fieldLevelState,
                        diagnosticLogger,
                        out (double SyncLevel, double BlankLevel)? refinementFieldStateLevels);
                    if (refinementFieldStateLevels.HasValue)
                    {
                        serrationDetector.PushLevels(
                            refinementFieldStateLevels.Value.SyncLevel,
                            refinementFieldStateLevels.Value.BlankLevel);
                    }
                    else
                    {
                        if (!refinementFallbackHandled
                            && refinementFailure == SerrationLevelFailureKind.LevelCheckFailed)
                        {
                            diagnosticLogger?.Invoke("DEBUG", "level check failed in pulses_levels!");
                        }

                        diagnosticLogger?.Invoke(
                            "DEBUG",
                            "Level detection had issues, so don't store anything in VsyncSerration.");
                    }
                }

                (double SyncLevel, double BlankLevel)? averaged = serrationDetector.PullLevels();
                serrationSyncLevel = averaged?.SyncLevel;
                serrationBlankLevel = averaged?.BlankLevel;
            }

            if ((serration.FoundSerration || serration.HasLevels)
                && serrationSyncLevel.HasValue
                && serrationBlankLevel.HasValue)
            {
                pendingSerrationLevels = (serrationSyncLevel.Value, serrationBlankLevel.Value);

                if (serration.FoundSerration)
                {
                    (double SyncLevel, double BlankLevel)? selectedSerrationLevels =
                        SelectUsableVhsLevels(
                            syncReference,
                            referenceSyncLevel,
                            pendingSerrationLevels,
                            _videoOutput.HzIre,
                            fieldLevelState,
                            diagnosticLogger);
                    if (selectedSerrationLevels.HasValue)
                    {
                        LastDetectedSyncLevels = selectedSerrationLevels;
                        return PrepareSyncSpanFromLevels(
                            span,
                            LastDetectedSyncLevels.Value,
                            usedSavedLevels: false);
                    }

                    if (settings.UpstreamBehaviorProfile == UpstreamBehaviorProfile.V040
                        && serrationDetector.HasLevels
                        && fieldLevelState is not { HasLevels: true })
                    {
                        diagnosticLogger?.Invoke(
                            "DEBUG",
                            "Level check failed on serration measured levels, using defaults.");
                        return PrepareSyncSpanFromLevels(
                            span,
                            (_videoOutput.Ire0, referenceSyncLevel),
                            usedSavedLevels: false);
                    }

                    return new SyncPreparedSpan(span, defaultThreshold);
                }
            }
        }

        if (string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal))
        {
            SerrationLevelRefinement? fallbackRefinement = LevelDetection.SearchFallbackSerrationLevels(
                syncReference,
                syncAnalyzer,
                settings.SyncDetection.LevelDetectDivisor,
                _videoOutput.IreToHz(0.0),
                referenceSyncLevel,
                _videoOutput.HzIre,
                settings.SyncDetection.UseFallbackVSync,
                out SerrationLevelFailureKind failureKind,
                out double? fallbackMeasuredSyncLevel,
                pulseEqualizingLength:
                    serrationDetector?.OriginalRateEqualizingPulseLength,
                pulseLineLength:
                    serrationDetector?.OriginalRateLineLength);
            if (fallbackMeasuredSyncLevel.HasValue)
            {
                fieldLevelState?.PushSyncLevel(fallbackMeasuredSyncLevel.Value);
            }

            (double SyncLevel, double BlankLevel)? firstPassLevels = fallbackRefinement is null
                ? null
                : (fallbackRefinement.SyncLevel, fallbackRefinement.BlankLevel);
            bool firstPassFallbackHandled = false;
            if (!firstPassLevels.HasValue)
            {
                firstPassFallbackHandled = TryResolveVhsSerrationRefinementFallback(
                    failureKind,
                    fieldLevelState,
                    diagnosticLogger,
                    out (double SyncLevel, double BlankLevel)? fieldStateLevels);
                if (firstPassFallbackHandled)
                {
                    firstPassLevels = fieldStateLevels;
                }
            }

            bool pushedSecondPassLevels = false;
            if (firstPassLevels.HasValue)
            {
                SerrationLevelRefinement? selectedRefinement = LevelDetection.RefineSerrationLevels(
                    syncReference,
                    firstPassLevels.Value.SyncLevel,
                    firstPassLevels.Value.BlankLevel,
                    syncAnalyzer,
                    referenceSyncLevel,
                    _videoOutput.HzIre,
                    out SerrationLevelFailureKind selectedFailureKind,
                    out double? selectedMeasuredSyncLevel,
                    pulseEqualizingLength:
                        serrationDetector?.OriginalRateEqualizingPulseLength,
                    pulseLineLength:
                        serrationDetector?.OriginalRateLineLength);
                if (selectedMeasuredSyncLevel.HasValue)
                {
                    fieldLevelState?.PushSyncLevel(selectedMeasuredSyncLevel.Value);
                }

                if (selectedRefinement is not null)
                {
                    fieldLevelState?.PushLevels(
                        selectedRefinement.SyncLevel,
                        selectedRefinement.BlankLevel);
                    serrationDetector?.PushLevels(
                        selectedRefinement.SyncLevel,
                        selectedRefinement.BlankLevel);
                    pushedSecondPassLevels = true;
                }
                else if (TryResolveVhsSerrationRefinementFallback(
                             selectedFailureKind,
                             fieldLevelState,
                             diagnosticLogger,
                             out (double SyncLevel, double BlankLevel)? selectedFieldStateLevels))
                {
                    if (selectedFieldStateLevels.HasValue)
                    {
                        serrationDetector?.PushLevels(
                            selectedFieldStateLevels.Value.SyncLevel,
                            selectedFieldStateLevels.Value.BlankLevel);
                        pushedSecondPassLevels = true;
                    }
                }
                else if (selectedFailureKind == SerrationLevelFailureKind.LevelCheckFailed)
                {
                    diagnosticLogger?.Invoke("DEBUG", "level check failed in pulses_levels!");
                }

                if (!pushedSecondPassLevels)
                {
                    diagnosticLogger?.Invoke(
                        "DEBUG",
                        "Level detection had issues, so don't store anything in VsyncSerration.");
                }
            }

            if (pushedSecondPassLevels)
            {
                (double SyncLevel, double BlankLevel)? selectedLevels =
                    SelectVhsLevelsAfterRefinement(
                    syncReference,
                    referenceSyncLevel,
                    _videoOutput.HzIre,
                    serrationDetector,
                    fieldLevelState,
                    diagnosticLogger);
                if (selectedLevels.HasValue)
                {
                    LastDetectedSyncLevels = selectedLevels.Value;
                    return PrepareSyncSpanFromLevels(
                        span,
                        selectedLevels.Value,
                        usedSavedLevels: false);
                }
            }

            if (!firstPassLevels.HasValue
                && failureKind == SerrationLevelFailureKind.NonFiniteLevels
                && !firstPassFallbackHandled)
            {
                diagnosticLogger?.Invoke("DEBUG", "blacklevel or synclevel had a NaN!");
            }
            else if (!firstPassLevels.HasValue
                     && failureKind == SerrationLevelFailureKind.LevelCheckFailed)
            {
                diagnosticLogger?.Invoke("DEBUG", "level check failed in pulses_levels!");
            }

            if (!firstPassLevels.HasValue)
            {
                diagnosticLogger?.Invoke("DEBUG", "Level detection failed - sync or blank is None");
            }

            if (pendingSerrationLevels.HasValue)
            {
                (double SyncLevel, double BlankLevel)? selectedSerrationLevels =
                    SelectUsableVhsLevels(
                        syncReference,
                        referenceSyncLevel,
                        pendingSerrationLevels,
                        _videoOutput.HzIre,
                        fieldLevelState,
                        diagnosticLogger);
                if (selectedSerrationLevels.HasValue)
                {
                    LastDetectedSyncLevels = selectedSerrationLevels.Value;
                    return PrepareSyncSpanFromLevels(
                        span,
                        selectedSerrationLevels.Value,
                        usedSavedLevels: false);
                }

                if (settings.UpstreamBehaviorProfile == UpstreamBehaviorProfile.V040
                    && serrationDetector is { HasLevels: true }
                    && fieldLevelState is not { HasLevels: true })
                {
                    diagnosticLogger?.Invoke(
                        "DEBUG",
                        "Level check failed on serration measured levels, using defaults.");
                    return PrepareSyncSpanFromLevels(
                        span,
                        (_videoOutput.Ire0, referenceSyncLevel),
                        usedSavedLevels: false);
                }
            }

            (double SyncLevel, double BlankLevel)? terminalLevels =
                SelectTerminalVhsLevels(
                    fieldLevelState,
                    LastDetectedSyncLevels);
            if (fallbackToSavedLevels && terminalLevels.HasValue)
            {
                LastDetectedSyncLevels = terminalLevels;
                return PrepareSyncSpanFromLevels(
                    span,
                    terminalLevels.Value,
                    usedSavedLevels: true);
            }

            return new SyncPreparedSpan(span, defaultThreshold);
        }

        (double syncLevel, double blankLevel)? levels = LevelDetection.FindSyncLevels(
            syncReference,
            syncAnalyzer.NominalLineLength,
            settings.SyncDetection.LevelDetectDivisor);
        if (levels.HasValue)
        {
            LastDetectedSyncLevels = levels.Value;
            return PrepareSyncSpanFromLevels(span, levels.Value, usedSavedLevels: false);
        }

        return fallbackToSavedLevels && LastDetectedSyncLevels.HasValue
            ? PrepareSyncSpanFromLevels(span, LastDetectedSyncLevels.Value, usedSavedLevels: true)
            : new SyncPreparedSpan(span, defaultThreshold);
    }

    private CvbsReceiver.VBlankAcquisition? RecoverCvbsBlanking(IReadOnlyList<Pulse> pulses)
        => CvbsReceiver.RecoverBlanking(pulses, syncAnalyzer, settings.System);

    private double? FirstCvbsBlanking(IReadOnlyList<Pulse> pulses)
    {
        SyncTiming timing = syncAnalyzer.EstimateTiming(pulses);
        IReadOnlyList<ClassifiedSyncPulse> refined = syncAnalyzer.RefinePulses(pulses, timing);
        return TbcLine0Consensus.FindValidVBlankGroup(
            recovery.Geometry, refined, syncAnalyzer.NominalLineLength)?.Equalizing1Start;
    }

    internal static bool ShouldLogVhsSerrationFallback(int detectorFieldCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(detectorFieldCount);
        return detectorFieldCount % 10 == 0;
    }

    internal SyncPreparedSpan PrepareSyncSpanFromLevels(
        RfDecodedSpan span,
        (double SyncLevel, double BlankLevel) levels,
        bool usedSavedLevels)
    {
        bool normalizeTapeSyncReference = string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal);
        if (!settings.SyncDetection.ClampDcOffset && !normalizeTapeSyncReference)
        {
            return new SyncPreparedSpan(span, SyncThresholdFromLevels(levels), usedSavedLevels);
        }

        double dcOffset = _videoOutput.Ire0 - levels.BlankLevel;
        if (!double.IsFinite(dcOffset) || dcOffset == 0.0)
        {
            return new SyncPreparedSpan(span, SyncThresholdFromLevels(levels), usedSavedLevels);
        }

        var adjustedLevels = (levels.SyncLevel + dcOffset, levels.BlankLevel + dcOffset);
        bool deferVideoDcOffset = settings.SyncDetection.ClampDcOffset
            && span.DeferredVhsPayload is not null;
        return new SyncPreparedSpan(
            span with
            {
                Video = settings.SyncDetection.ClampDcOffset
                    ? deferVideoDcOffset
                        ? span.Video
                        : AddDcOffset(span.Video, dcOffset)
                    : span.Video,
                VideoLowPass = normalizeTapeSyncReference
                    ? AddDcOffsetToLowPass(span.VideoLowPass ?? span.Video, dcOffset)
                    : span.VideoLowPass is null
                        ? null
                        : AddDcOffsetToLowPass(span.VideoLowPass, dcOffset)
            },
            SyncThresholdFromLevels(adjustedLevels),
            usedSavedLevels,
            DeferredVideoDcOffset: deferVideoDcOffset ? dcOffset : 0.0);
    }

    internal void CompleteVhsLineLocationComputation(
        ReadOnlySpan<bool> lineLocationErrors,
        Action<string, string>? diagnosticLogger)
    {
        int errorCount = 0;
        foreach (bool error in lineLocationErrors)
        {
            if (error)
            {
                errorCount++;
            }
        }

        VhsLineLocationIssues = errorCount >= 30;
        if (VhsLineLocationIssues && settings.SyncDetection.UseSavedLevels)
        {
            diagnosticLogger?.Invoke(
                "DEBUG",
                "Possible sync issues, re-running level detection on next field!");
        }
    }

    private static double[] AddDcOffset(double[] input, double offset)
    {
        double[] output = new double[input.Length];
        for (int i = 0; i < output.Length; i++)
        {
            output[i] = input[i] + offset;
        }

        return output;
    }

    private double[] AddDcOffsetToLowPass(double[] input, double offset)
    {
        double[] output = _dcOffsetLowPassWorkspaces.Get(input.Length);
        for (int i = 0; i < output.Length; i++)
        {
            output[i] = input[i] + offset;
        }

        return output;
    }

    internal VideoOutputConverter ApplyCurrentVhsLevels(
        VhsSyncDetectionResult detection,
        VideoOutputConverter current)
    {
        Ire0AdjustOptions? adjustment = ire0Adjust;
        if (adjustment is null || detection.Pulses.Count == 0)
        {
            return current;
        }

        double ire0 = adjustment.BackPorch
            ? detection.BlankLevel
            : current.Ire0;
        double hzIre = adjustment.HSync
            ? (detection.BlankLevel - detection.SyncTipLevel) / -current.VSyncIre
            : current.HzIre;
        CurrentVhsVideoOutput = new VideoOutputConverter(
            ire0,
            hzIre,
            current.OutputZero,
            current.VSyncIre,
            current.OutputScale);
        return CurrentVhsVideoOutput;
    }

    internal VideoOutputConverter ApplyCurrentVhsVSyncLevels(
        VhsVSyncLevelRefinementResult refinement,
        VideoOutputConverter current)
    {
        Ire0AdjustOptions? adjustment = ire0Adjust;
        if (adjustment is null)
        {
            return current;
        }

        double ire0 = adjustment.BackPorch
            ? refinement.BlankLevel
            : current.Ire0;
        double hzIre = adjustment.HSync
            ? (refinement.BlankLevel - refinement.SyncTipLevel) / -current.VSyncIre
            : current.HzIre;
        CurrentVhsVideoOutput = new VideoOutputConverter(
            ire0,
            hzIre,
            current.OutputZero,
            current.VSyncIre,
            current.OutputScale);
        return CurrentVhsVideoOutput;
    }

    internal static bool ApplyVhsSerrationRefinementFallback(
        SerrationLevelFailureKind failureKind,
        VhsFieldLevelState? fieldState,
        VsyncSerrationDetector detector,
        Action<string, string>? diagnosticLogger)
    {
        ArgumentNullException.ThrowIfNull(detector);
        if (!TryResolveVhsSerrationRefinementFallback(
                failureKind,
                fieldState,
                diagnosticLogger,
                out (double SyncLevel, double BlankLevel)? fieldStateLevels))
        {
            return false;
        }

        if (fieldStateLevels.HasValue)
        {
            detector.PushLevels(
                fieldStateLevels.Value.SyncLevel,
                fieldStateLevels.Value.BlankLevel);
        }

        return true;
    }

    internal static bool TryResolveVhsSerrationRefinementFallback(
        SerrationLevelFailureKind failureKind,
        VhsFieldLevelState? fieldState,
        Action<string, string>? diagnosticLogger,
        out (double SyncLevel, double BlankLevel)? fieldStateLevels)
    {
        fieldStateLevels = null;
        if (failureKind is not (SerrationLevelFailureKind.NonFiniteLevels
            or SerrationLevelFailureKind.MissingLevels))
        {
            return false;
        }

        double? fieldStateSyncLevel = failureKind == SerrationLevelFailureKind.MissingLevels
            ? fieldState?.PullSyncLevel()
            : null;
        fieldStateLevels = fieldState?.PullLevels();
        if (failureKind == SerrationLevelFailureKind.MissingLevels
            && !fieldStateSyncLevel.HasValue)
        {
            return false;
        }

        diagnosticLogger?.Invoke("DEBUG", "blacklevel or synclevel had a NaN!");
        return true;
    }

    internal static (double SyncLevel, double BlankLevel)? SelectUsableVhsLevels(
        ReadOnlySpan<double> syncReference,
        double referenceSyncLevel,
        (double SyncLevel, double BlankLevel)? levels,
        double hzIre,
        VhsFieldLevelState? fieldState,
        Action<string, string>? diagnosticLogger)
    {
        if (!levels.HasValue)
        {
            return null;
        }

        if (VsyncSerrationDetector.CheckLevels(
                syncReference,
                referenceSyncLevel,
                levels.Value.SyncLevel,
                levels.Value.BlankLevel,
                referenceSyncLevel,
                hzIre))
        {
            return levels;
        }

        if (fieldState?.PullLevels() is not { } fieldStateLevels)
        {
            return null;
        }

        diagnosticLogger?.Invoke(
            "DEBUG",
            "Level check failed on serration measured levels [new_sync: "
            + PythonNamespaceFormatter.FormatValue(levels.Value.SyncLevel)
            + ", new_blank: "
            + PythonNamespaceFormatter.FormatValue(levels.Value.BlankLevel)
            + "], falling back to levels from FieldState [sync "
            + PythonNamespaceFormatter.FormatValue(fieldStateLevels.SyncLevel)
            + ", blank "
            + PythonNamespaceFormatter.FormatValue(fieldStateLevels.BlankLevel)
            + "].");
        return fieldStateLevels;
    }

    internal static (double SyncLevel, double BlankLevel)? SelectTerminalVhsLevels(
        VhsFieldLevelState? fieldState,
        (double SyncLevel, double BlankLevel)? savedLevels)
    {
        if (fieldState is { HasLevels: true }
            && fieldState.PullLevels() is { } fieldStateLevels)
        {
            return fieldStateLevels;
        }

        return savedLevels;
    }

    internal static (double SyncLevel, double BlankLevel)? SelectVhsLevelsAfterRefinement(
        ReadOnlySpan<double> syncReference,
        double referenceSyncLevel,
        double hzIre,
        VsyncSerrationDetector? detector,
        VhsFieldLevelState? fieldState,
        Action<string, string>? diagnosticLogger)
    {
        if (detector is { HasLevels: true })
        {
            return SelectUsableVhsLevels(
                syncReference,
                referenceSyncLevel,
                detector.PullLevels(),
                hzIre,
                fieldState,
                diagnosticLogger);
        }

        return fieldState?.PullLevels();
    }

    private static double SyncThresholdFromLevels((double SyncLevel, double BlankLevel) levels)
        => (levels.SyncLevel + levels.BlankLevel) / 2.0;
}
