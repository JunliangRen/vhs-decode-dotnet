using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal enum TbcVhsLevelSource
{
    Measured,
    Saved,
    Nominal
}

internal readonly record struct TbcVhsLevelSelection(
    (double SyncLevel, double BlankLevel)? Levels,
    TbcVhsLevelSource Source = TbcVhsLevelSource.Measured);

internal readonly struct TbcVhsSerrationLevels(
    SyncAnalyzer syncAnalyzer,
    SyncDetectionOptions options,
    UpstreamBehaviorProfile profile,
    VideoOutputConverter videoOutput,
    VsyncSerrationDetector? detector,
    VhsFieldLevelState? fieldLevelState)
{
    internal VsyncSerrationDetector? Detector => detector;
    internal VhsFieldLevelState? FieldLevelState => fieldLevelState;

    // A detected serration settles this field even when its levels cannot be used.
    // A cached pair without a detected serration is considered after pulse fallback.
    internal TbcVhsLevelSelection? Measure(
        ReadOnlySpan<double> syncReference,
        double referenceSyncLevel,
        Action<string, string>? diagnosticLogger,
        out (double SyncLevel, double BlankLevel)? pendingLevels)
    {
        pendingLevels = null;
        if (detector is null)
        {
            return null;
        }

        int detectorFieldCount = detector.FieldCount;
        VsyncSerrationResult serration = detector.Analyze(syncReference);
        if (serration.Diagnostic == VsyncSerrationDiagnostic.UnexpectedArbitrage)
        {
            diagnosticLogger?.Invoke("WARNING", "Unexpected vsync arbitrage");
        }
        else if (serration.Diagnostic == VsyncSerrationDiagnostic.UnexpectedVideoEnvelope)
        {
            diagnosticLogger?.Invoke("WARNING", "Unexpected video envelope");
        }

        if (serration.FoundSerration && serration.HasLevels
            && serration.SyncLevel.HasValue && serration.BlankLevel.HasValue)
        {
            diagnosticLogger?.Invoke(
                "DEBUG",
                FormattableString.Invariant(
                    $"VBI serration levels {serration.LevelCountBeforePull} - Sync tip: {serration.SyncLevel.Value / 1e3:F2} kHz, Blanking (ire0): {serration.BlankLevel.Value / 1e3:F2} kHz"));
        }
        else if (ShouldLogVhsSerrationFallback(detectorFieldCount))
        {
            diagnosticLogger?.Invoke("DEBUG", "VBI EQ serration pulses search failed (using fallback logic)");
        }

        double? syncLevel = serration.SyncLevel;
        double? blankLevel = serration.BlankLevel;
        if (serration.FoundSerration && syncLevel.HasValue && blankLevel.HasValue)
        {
            RefineAndStore(syncReference, syncLevel.Value, blankLevel.Value, referenceSyncLevel, diagnosticLogger);
            (double SyncLevel, double BlankLevel)? averaged = detector.PullLevels();
            syncLevel = averaged?.SyncLevel;
            blankLevel = averaged?.BlankLevel;
        }

        if (!(serration.FoundSerration || serration.HasLevels) || !syncLevel.HasValue || !blankLevel.HasValue)
        {
            return null;
        }

        pendingLevels = (syncLevel.Value, blankLevel.Value);
        return serration.FoundSerration
            ? SelectSerrationLevels(syncReference, referenceSyncLevel, pendingLevels.Value, diagnosticLogger)
            : null;
    }

    internal TbcVhsLevelSelection SearchFallback(
        ReadOnlySpan<double> syncReference,
        double referenceSyncLevel,
        (double SyncLevel, double BlankLevel)? pendingSerrationLevels,
        (double SyncLevel, double BlankLevel)? savedLevels,
        bool fallbackToSavedLevels,
        Action<string, string>? diagnosticLogger)
    {
        SerrationLevelRefinement? fallbackRefinement = LevelDetection.SearchFallbackSerrationLevels(
            syncReference,
            syncAnalyzer,
            options.LevelDetectDivisor,
            videoOutput.IreToHz(0.0),
            referenceSyncLevel,
            videoOutput.HzIre,
            options.UseFallbackVSync,
            out SerrationLevelFailureKind failureKind,
            out double? fallbackMeasuredSyncLevel,
            pulseEqualizingLength: detector?.OriginalRateEqualizingPulseLength,
            pulseLineLength: detector?.OriginalRateLineLength);
        PushMeasuredSyncLevel(fallbackMeasuredSyncLevel);

        (double SyncLevel, double BlankLevel)? firstPassLevels = fallbackRefinement is null
            ? null
            : (fallbackRefinement.SyncLevel, fallbackRefinement.BlankLevel);
        bool firstPassFallbackHandled = false;
        if (!firstPassLevels.HasValue)
        {
            firstPassFallbackHandled = TryResolveVhsSerrationRefinementFallback(
                failureKind, fieldLevelState, diagnosticLogger, out var fieldStateLevels);
            if (firstPassFallbackHandled)
            {
                firstPassLevels = fieldStateLevels;
            }
        }

        // The first pass is only a search. A second pass must accept its levels
        // before updating the serration detector or selecting a new threshold.
        if (firstPassLevels is { } firstPass
            && RefineAndStore(
                syncReference, firstPass.SyncLevel, firstPass.BlankLevel,
                referenceSyncLevel, diagnosticLogger)
            && SelectVhsLevelsAfterRefinement(
                syncReference, referenceSyncLevel, videoOutput.HzIre,
                detector, fieldLevelState, diagnosticLogger) is { } selectedLevels)
        {
            return new TbcVhsLevelSelection(selectedLevels);
        }

        if (!firstPassLevels.HasValue)
        {
            if (failureKind == SerrationLevelFailureKind.NonFiniteLevels && !firstPassFallbackHandled)
            {
                diagnosticLogger?.Invoke("DEBUG", "blacklevel or synclevel had a NaN!");
            }
            else if (failureKind == SerrationLevelFailureKind.LevelCheckFailed)
            {
                diagnosticLogger?.Invoke("DEBUG", "level check failed in pulses_levels!");
            }

            diagnosticLogger?.Invoke("DEBUG", "Level detection failed - sync or blank is None");
        }

        if (pendingSerrationLevels is { } pending)
        {
            TbcVhsLevelSelection serration = SelectSerrationLevels(
                syncReference, referenceSyncLevel, pending, diagnosticLogger);
            if (serration.Levels.HasValue)
            {
                return serration;
            }
        }

        (double SyncLevel, double BlankLevel)? terminal = SelectTerminalVhsLevels(fieldLevelState, savedLevels);
        return fallbackToSavedLevels && terminal.HasValue
            ? new TbcVhsLevelSelection(terminal, TbcVhsLevelSource.Saved)
            : default;
    }

    private TbcVhsLevelSelection SelectSerrationLevels(
        ReadOnlySpan<double> syncReference,
        double referenceSyncLevel,
        (double SyncLevel, double BlankLevel) levels,
        Action<string, string>? diagnosticLogger)
    {
        var usableLevels = SelectUsableVhsLevels(
            syncReference, referenceSyncLevel, levels, videoOutput.HzIre, fieldLevelState, diagnosticLogger);
        if (usableLevels.HasValue)
        {
            return new TbcVhsLevelSelection(usableLevels);
        }

        if (profile == UpstreamBehaviorProfile.V040
            && detector is { HasLevels: true }
            && fieldLevelState is not { HasLevels: true })
        {
            diagnosticLogger?.Invoke("DEBUG", "Level check failed on serration measured levels, using defaults.");
            // v0.4.0 passes these defaults in this order to its DC offset calculation.
            return new TbcVhsLevelSelection((videoOutput.Ire0, referenceSyncLevel), TbcVhsLevelSource.Nominal);
        }

        return default;
    }

    private bool RefineAndStore(
        ReadOnlySpan<double> syncReference,
        double syncLevel,
        double blankLevel,
        double referenceSyncLevel,
        Action<string, string>? diagnosticLogger)
    {
        SerrationLevelRefinement? refined = LevelDetection.RefineSerrationLevels(
            syncReference, syncLevel, blankLevel, syncAnalyzer, referenceSyncLevel, videoOutput.HzIre,
            out SerrationLevelFailureKind failure, out double? measuredSyncLevel,
            pulseEqualizingLength: detector?.OriginalRateEqualizingPulseLength,
            pulseLineLength: detector?.OriginalRateLineLength);
        PushMeasuredSyncLevel(measuredSyncLevel);

        if (refined is not null)
        {
            fieldLevelState?.PushLevels(refined.SyncLevel, refined.BlankLevel);
            detector?.PushLevels(refined.SyncLevel, refined.BlankLevel);
            return true;
        }

        bool fallbackHandled = ApplyVhsSerrationRefinementFallback(
            failure, fieldLevelState, detector, diagnosticLogger, out bool hasFallbackLevels);
        if (hasFallbackLevels)
        {
            return true;
        }

        if (!fallbackHandled && failure == SerrationLevelFailureKind.LevelCheckFailed)
        {
            diagnosticLogger?.Invoke("DEBUG", "level check failed in pulses_levels!");
        }

        diagnosticLogger?.Invoke("DEBUG", "Level detection had issues, so don't store anything in VsyncSerration.");
        return false;
    }

    private void PushMeasuredSyncLevel(double? measuredSyncLevel)
    {
        if (measuredSyncLevel.HasValue)
        {
            fieldLevelState?.PushSyncLevel(measuredSyncLevel.Value);
        }
    }

    internal static bool ApplyVhsSerrationRefinementFallback(
        SerrationLevelFailureKind failureKind,
        VhsFieldLevelState? fieldState,
        VsyncSerrationDetector? detector,
        Action<string, string>? diagnosticLogger,
        out bool hasFallbackLevels)
    {
        bool handled = TryResolveVhsSerrationRefinementFallback(
            failureKind, fieldState, diagnosticLogger, out var fallbackLevels);
        hasFallbackLevels = handled && fallbackLevels.HasValue;
        if (hasFallbackLevels && fallbackLevels is { } levels)
        {
            detector?.PushLevels(levels.SyncLevel, levels.BlankLevel);
        }

        return handled;
    }

    internal static bool ShouldLogVhsSerrationFallback(int detectorFieldCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(detectorFieldCount);
        return detectorFieldCount % 10 == 0;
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
}
