using System.Numerics;
using System.Text.Json;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;
using static VHSDecode.Core.Decode.DecodeExecutionOptionPolicy;
using static VHSDecode.Core.Decode.DecodeOptionValues;

namespace VHSDecode.Core.Decode;

internal static class DecodeTbcOptionPolicy
{
    internal static DecodeSessionTbcPlan BuildTbcOptions(
        ParsedCommand command, string system, FormatParameterSet parameters,
        double sampleRateMHz, UpstreamBehaviorProfile profile)
    {
        bool isCvbs = command.Spec.Name == "cvbs";
        bool restoreVhdCvbsLuma = isCvbs && command.Get<string?>("cvbs_tape_format") == "VHD";
        return new DecodeSessionTbcPlan(
            BuildDropoutOptions(command, sampleRateMHz, parameters),
            BuildFieldOrderOptions(command, parameters, profile),
            BuildHSyncRefineOptions(command),
            BuildSyncDetectionOptions(command, system, parameters, sampleRateMHz),
            BuildYCombLimitHz(command, parameters),
            BuildIre0AdjustOptions(command, parameters),
            BuildCvbsClampAgcOptions(command),
            BuildTrackPhaseIre0OffsetOptions(command, system, parameters),
            BuildTbcInterpolationMethod(command),
            BuildWowLevelAdjustSmoothing(command, parameters),
            Math.Round(JsonRequiredDouble(parameters.SysParams, "line_period") * sampleRateMHz, MidpointRounding.ToEven),
            JsonRequiredDouble(parameters.SysParams, "FPS"),
            IsExportRawTbc(command),
            isCvbs && (BoolValueOrDefault(command, "cvbs_50ohms") || restoreVhdCvbsLuma),
            restoreVhdCvbsLuma,
            command.Spec.Name == "vhs" && profile == UpstreamBehaviorProfile.Current
                ? parameters.SysParams.GetProperty("activeVideoUS").EnumerateArray().First().GetDouble()
                : null);
    }

    private static HSyncRefineOptions BuildHSyncRefineOptions(ParsedCommand command)
    {
        if (command.Spec.Name is not ("vhs" or "cvbs"))
        {
            return HSyncRefineOptions.Disabled;
        }

        if (command.Spec.Name == "vhs" && BoolValueOrDefault(command, "skip_hsync_refine"))
        {
            return HSyncRefineOptions.Disabled;
        }

        return command.Spec.Name == "cvbs"
            ? new HSyncRefineOptions(Enabled: true, UseRightHSync: BoolValueOrDefault(command, "rhs_hsync"))
            : new HSyncRefineOptions(Enabled: true, UseRightHSync: !BoolValueOrDefault(command, "disable_right_hsync"));
    }

    private static SyncDetectionOptions BuildSyncDetectionOptions(
        ParsedCommand command,
        string system,
        FormatParameterSet parameters,
        double sampleRateMHz)
    {
        if (command.Spec.Name == "cvbs")
        {
            return new SyncDetectionOptions(
                DetectLevels: false,
                LevelDetectDivisor: 1,
                CvbsAutoSync: !BoolValueOrDefault(command, "no_auto_sync"));
        }

        if (command.Spec.Name != "vhs")
        {
            return SyncDetectionOptions.Disabled;
        }

        int divisor = IntValueOrDefault(command, "level_detect_divisor", 1);
        if (divisor < 1 || divisor > 10)
        {
            divisor = 1;
        }
        else if (sampleRateMHz / divisor < 4.0)
        {
            divisor = Math.Max(1, (int)Math.Floor(sampleRateMHz / 4.0));
        }

        bool useImplicitFallbackVSync = parameters.TapeFormat is "TYPEC" or "EIAJ"
            || system is "405" or "819";
        return new SyncDetectionOptions(
            DetectLevels: true,
            LevelDetectDivisor: divisor,
            UseSavedLevels: BoolValueOrDefault(command, "saved_levels"),
            ClampDcOffset: BoolValueOrDefault(command, "enable_dc_offset"),
            UseFallbackVSync: BoolValueOrDefault(command, "fallback_vsync") || useImplicitFallbackVSync,
            RelaxedLine0: BoolValueOrDefault(command, "relaxed_line0"));
    }

    private static CvbsClampAgcOptions? BuildCvbsClampAgcOptions(ParsedCommand command)
    {
        if (command.Spec.Name != "cvbs"
            || !command.Values.TryGetValue("clamp_agc", out object? clampValue)
            || clampValue is not bool enabled
            || !enabled)
        {
            return null;
        }

        return new CvbsClampAgcOptions(
            NullableDouble(command, "agc_speed") ?? 0.1,
            NullableDouble(command, "agc_gain_factor") ?? 1.0,
            NullableDouble(command, "agc_set_gain") ?? 0.0);
    }

    private static double BuildYCombLimitHz(ParsedCommand command, FormatParameterSet parameters)
    {
        if (command.Spec.Name != "vhs")
        {
            return 0.0;
        }

        double levelIre = command.Get<double>("y_comb");
        if (levelIre == 0.0)
        {
            return 0.0;
        }

        return levelIre * JsonRequiredDouble(parameters.SysParams, "hz_ire");
    }

    private static Ire0AdjustOptions? BuildIre0AdjustOptions(ParsedCommand command, FormatParameterSet parameters)
    {
        if (command.Spec.Name != "vhs"
            || !command.Values.TryGetValue("ire0_adjust", out object? value)
            || value is not string text
            || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string[] modes = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool backPorch = modes.Contains("backporch", StringComparer.Ordinal);
        bool hsync = modes.Contains("hsync", StringComparer.Ordinal);
        if (!backPorch && !hsync)
        {
            return null;
        }

        (int start, int end) = FormatCatalog.ParentSystem(parameters.System) == "PAL"
            ? (96, 160)
            : (74, 124);
        return new Ire0AdjustOptions(backPorch, hsync, start, end);
    }

    private static TrackPhaseIre0OffsetOptions? BuildTrackPhaseIre0OffsetOptions(
        ParsedCommand command,
        string system,
        FormatParameterSet parameters)
    {
        if (command.Spec.Name != "vhs")
        {
            return null;
        }

        BigInteger? trackPhaseValue = NullableInteger(command, "track_phase");
        if (!trackPhaseValue.HasValue)
        {
            return null;
        }

        string normalizedSystem = FormatCatalog.NormalizeSystem(system);
        if (normalizedSystem is "SECAM" or "MESECAM")
        {
            return null;
        }

        if (trackPhaseValue.Value != BigInteger.Zero
            && trackPhaseValue.Value != BigInteger.One)
        {
            throw new ArgumentException("Track phase can only be 0, 1 or None");
        }

        int trackPhase = (int)trackPhaseValue.Value;

        double offset0 = 0.0;
        double offset1 = 0.0;
        if (parameters.SysParams.TryGetProperty("track_ire0_offset", out JsonElement offsets)
            && offsets.ValueKind == JsonValueKind.Array
            && offsets.GetArrayLength() >= 2)
        {
            offset0 = offsets[0].GetDouble();
            offset1 = offsets[1].GetDouble();
        }

        return new TrackPhaseIre0OffsetOptions(trackPhase, offset0, offset1);
    }

    private static TbcLineInterpolationMethod BuildTbcInterpolationMethod(ParsedCommand command)
    {
        string method = command.Values.TryGetValue("wow_interpolation_method", out object? value) && value is string text
            ? text
            : "linear";
        return method switch
        {
            "quadratic" => TbcLineInterpolationMethod.Quadratic,
            "cubic" => TbcLineInterpolationMethod.Cubic,
            _ => TbcLineInterpolationMethod.Linear
        };
    }

    private static double BuildWowLevelAdjustSmoothing(ParsedCommand command, FormatParameterSet parameters)
    {
        if (command.Values.TryGetValue("wow_level_adjust_smoothing", out object? value))
        {
            if (value is int intValue)
            {
                return Math.Max(0.0, intValue);
            }

            if (value is BigInteger integerValue)
            {
                return integerValue.Sign <= 0 ? 0.0 : (double)integerValue;
            }

            if (value is double doubleValue)
            {
                return Math.Max(0.0, doubleValue);
            }
        }

        return command.Spec.Name == "vhs"
            ? JsonRequiredDouble(parameters.SysParams, "frame_lines") / 2.0
            : 0.0;
    }

    private static TbcFieldOrderOptions BuildFieldOrderOptions(
        ParsedCommand command,
        FormatParameterSet parameters,
        UpstreamBehaviorProfile profile)
    {
        TbcFieldOrderAction action = TbcFieldOrderOptions.Default.Action;
        int confidence = TbcFieldOrderOptions.Default.Confidence;
        if (command.Values.TryGetValue("field_order_action", out object? actionValue) && actionValue is string actionText)
        {
            action = TbcFieldOrderPlanner.ParseAction(actionText);
        }

        BigInteger? parsedConfidence = NullableInteger(command, "field_order_confidence");
        if (parsedConfidence.HasValue)
        {
            confidence = parsedConfidence.Value <= BigInteger.Zero
                ? 0
                : parsedConfidence.Value >= new BigInteger(100)
                    ? 100
                    : (int)parsedConfidence.Value;
        }

        bool isTypeC = parameters.TapeFormat == "TYPEC";
        if (isTypeC)
        {
            action = TbcFieldOrderAction.None;
        }

        return TbcFieldOrderOptions.Create(
            action,
            confidence,
            allowProgressiveFlip: !isTypeC || profile == UpstreamBehaviorProfile.Current);
    }

    private static TbcDropoutDetectionOptions BuildDropoutOptions(
        ParsedCommand command,
        double sampleRateMHz,
        FormatParameterSet parameters)
    {
        if (command.Spec.Name == "cvbs")
        {
            return TbcDropoutDetectionOptions.Disabled;
        }

        if (command.Values.TryGetValue("nodod", out object? noDodValue) && noDodValue is bool noDod && noDod)
        {
            return TbcDropoutDetectionOptions.Disabled;
        }

        if (command.Spec.Name == "ld")
        {
            return TbcDropoutDetectionOptions.LaserDisc;
        }

        double defaultFraction = SelectedUpstreamBehaviorProfile(command) == UpstreamBehaviorProfile.V040
            && Math.Floor(sampleRateMHz) == 28.0
            ? TbcDropoutDetectionOptions.DefaultCxAdc.ThresholdFraction
            : TbcDropoutDetectionOptions.DefaultDdd.ThresholdFraction;
        double thresholdFraction = NullableDouble(command, "dod_threshold_p") ?? defaultFraction;
        double? absoluteThreshold = NullableDouble(command, "dod_threshold_a");
        double hysteresis = NullableDouble(command, "dod_hysteresis") ?? TbcDropoutDetectionOptions.DefaultDdd.Hysteresis;
        return new TbcDropoutDetectionOptions(
            true,
            thresholdFraction,
            absoluteThreshold,
            hysteresis,
            TbcDropoutDetectionMode.TapeEnvelope)
        {
            FirstDetectionLine = command.Get<bool>("skip_vbi_dod")
                ? (JsonRequiredDouble(parameters.SysParams, "frame_lines") == 625.0 ? 23 : 21)
                : 1
        };
    }
}
