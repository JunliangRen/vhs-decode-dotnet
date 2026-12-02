using System.Numerics;
using System.Text.Json;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;
using static VHSDecode.Core.Decode.DecodeExecutionOptionPolicy;
using static VHSDecode.Core.Decode.DecodeOptionValues;

namespace VHSDecode.Core.Decode;

internal static class DecodeRfFilterOptionPolicy
{
    internal static ChromaDecodeOptions? BuildChromaOptions(
        ParsedCommand command,
        string system,
        FormatParameterSet parameters,
        double sampleRateMHz)
    {
        if (command.Spec.Name != "vhs")
        {
            return null;
        }

        bool isColorUnder = FormatCatalog.IsColorUnder(parameters.TapeFormat);
        bool exportRawTbc = IsExportRawTbc(command);
        bool skipChroma = command.Get<bool>("skip_chroma");
        bool writeChroma = isColorUnder
            && !exportRawTbc
            && !skipChroma
            && !string.Equals(system, "405", StringComparison.OrdinalIgnoreCase);
        bool useChromaAfc = parameters.TapeFormat == "BETAMAX" && !string.Equals(system, "NTSC", StringComparison.OrdinalIgnoreCase)
            ? true
            : command.Get<bool>("cafc");
        bool disableComb = command.Get<bool>("disable_comb") || IsSecam(system);
        double chromaOffset = JsonNullableDouble(parameters.RfParams, "chroma_offset") ?? 5.0;
        double chromaAudioNotchFreq = JsonNullableDouble(parameters.RfParams, "chroma_audio_notch_freq") ?? 0.0;

        return new ChromaDecodeOptions(
            IsColorUnder: isColorUnder,
            WriteChroma: writeChroma,
            SkipChroma: skipChroma,
            UseChromaAfc: useChromaAfc,
            DisableComb: disableComb,
            ChromaDeemphasisFilter: parameters.TapeFormat is "VIDEO8" or "HI8",
            ChromaAudioNotch: chromaAudioNotchFreq > 0.0,
            ChromaOffsetSamples: (int)(chromaOffset * (sampleRateMHz / FrequencyParser.DddMHz)),
            DetectChromaTrackPhase: command.Get<bool>("detect_chroma_track_phase"),
            EnableColorKiller: command.Get<bool>("enable_color_killer"),
            DisableBurstHsync: command.Get<bool>("disable_burst_hsync"),
            DisablePhaseCorrection: command.Get<bool>("disable_phase_correction"),
            UseOldRawChromaOutput: command.Get<bool>("orc"))
        {
            CtiMix = command.Get<double>("cti_mix"),
            CtiWidth = command.Get<long>("cti_width")
        };
    }

    internal static DecodeFilterOptions BuildFilterOptions(
        ParsedCommand command,
        string system,
        FormatParameterSet parameters,
        ChromaDecodeOptions? chromaOptions)
    {
        double? notchMHz = NullableDouble(command, "notch");
        bool isLaserDisc = command.Spec.Name == "ld";
        string parentSystem = FormatCatalog.ParentSystem(system);
        return new DecodeFilterOptions(
            VideoNotchHz: notchMHz.HasValue ? notchMHz.Value * 1_000_000.0 : null,
            VideoNotchQ: NullableDouble(command, "notch_q") ?? 10.0,
            LdNtscColorNotch: isLaserDisc
                && parentSystem == "NTSC"
                && command.Values.TryGetValue("NTSC_color_notch_filter", out object? ntscNotch)
                && ntscNotch is bool ntscNotchEnabled
                && ntscNotchEnabled,
            LdPalV4300DNotch: isLaserDisc
                && parentSystem == "PAL"
                && command.Values.TryGetValue("V4300D_notch_filter", out object? v4300dNotch)
                && v4300dNotch is bool v4300dNotchEnabled
                && v4300dNotchEnabled,
            LdNtscAnalogAudioNotch: isLaserDisc && parentSystem == "NTSC",
            LdDecodeDigitalAudio: !isLaserDisc || !command.Get<bool>("noefm"),
            LdDecodeAnalogAudio: isLaserDisc && !command.Get<bool>("daa"),
            LdAudioFilterWidthHz: isLaserDisc ? JsonNullableDouble(parameters.RfParams, "audio_filterwidth") : null,
            LdMtfLevel: isLaserDisc ? command.Get<double>("MTF") : null,
            LdMtfOffset: isLaserDisc ? command.Get<double>("MTF_offset") : 0.0,
            LdClipDemodForVideo: isLaserDisc,
            FmAudioNotchQ: BuildFmAudioNotchQ(command, parameters),
            RfHighBoost: BuildRfHighBoostOptions(command, parameters),
            DiffDemodRepair: BuildDiffDemodRepairOptions(command, parameters),
            BetamaxFscNotchHz: BuildBetamaxFscNotchHz(command, parameters),
            ChromaTrap: BuildChromaTrapOptions(command, parameters),
            SharpnessEq: BuildSharpnessEqOptions(command, parameters),
            NonlinearDeemphasis: BuildNonlinearDeemphasisOptions(command, parameters),
            SubDeemphasis: BuildSubDeemphasisOptions(command, parameters),
            ExportRawTbc: IsExportRawTbc(command),
            UseChromaAfc: chromaOptions?.UseChromaAfc == true,
            FmDemodulatorMode: command.Spec.Name == "vhs"
                ? RfFmDemodulatorMode.VhsRustApproximation
                : RfFmDemodulatorMode.ConjugateProduct)
        {
            UseCurrentVhsFilters = command.Spec.Name == "vhs"
                && SelectedUpstreamBehaviorProfile(command) == UpstreamBehaviorProfile.Current
        };
    }

    private static double BuildFmAudioNotchQ(ParsedCommand command, FormatParameterSet parameters)
    {
        if (command.Spec.Name != "vhs")
        {
            return 0.0;
        }

        double configured = command.Get<double>("fm_audio_notch");
        if (configured != 0.0)
        {
            return configured;
        }

        return parameters.TapeFormat == "HI8" ? 1.0 : 0.0;
    }

    private static RfHighBoostOptions? BuildRfHighBoostOptions(ParsedCommand command, FormatParameterSet parameters)
    {
        if (command.Spec.Name != "vhs")
        {
            return null;
        }

        double? multiplier = NullableDouble(command, "high_boost")
            ?? JsonNullableDouble(parameters.RfParams, "boost_bpf_mult");
        if (!multiplier.HasValue)
        {
            return null;
        }

        double low = JsonNullableDouble(parameters.RfParams, "boost_bpf_low")
            ?? throw new ArgumentException("RF high boost requires boost_bpf_low in format parameters.");
        double high = JsonNullableDouble(parameters.RfParams, "boost_bpf_high")
            ?? throw new ArgumentException("RF high boost requires boost_bpf_high in format parameters.");
        return new RfHighBoostOptions(multiplier.Value, low, high);
    }

    private static DiffDemodRepairOptions? BuildDiffDemodRepairOptions(ParsedCommand command, FormatParameterSet parameters)
    {
        if (command.Spec.Name != "vhs" || command.Get<bool>("disable_diff_demod"))
        {
            return null;
        }

        double ire0 = JsonNullableDouble(parameters.SysParams, "ire0")
            ?? throw new ArgumentException("Diff demod repair requires ire0 in system parameters.");
        double hzIre = JsonNullableDouble(parameters.SysParams, "hz_ire")
            ?? throw new ArgumentException("Diff demod repair requires hz_ire in system parameters.");
        return new DiffDemodRepairOptions((ire0 + (hzIre * 100.0)) * 2.0);
    }

    private static double? BuildBetamaxFscNotchHz(ParsedCommand command, FormatParameterSet parameters)
    {
        if (command.Spec.Name != "vhs"
            || (parameters.TapeFormat != "BETAMAX" && parameters.TapeFormat != "BETAMAX_HIFI"))
        {
            return null;
        }

        double fscMHz = JsonNullableDouble(parameters.SysParams, "fsc_mhz")
            ?? throw new ArgumentException("Betamax fsc notch requires fsc_mhz in system parameters.");
        return fscMHz * 1_000_000.0;
    }

    private static ChromaTrapOptions? BuildChromaTrapOptions(ParsedCommand command, FormatParameterSet parameters)
    {
        if (!command.Values.TryGetValue("chroma_trap", out object? chromaTrap)
            || chromaTrap is not bool chromaTrapEnabled
            || !chromaTrapEnabled)
        {
            return null;
        }

        double fscMHz = JsonNullableDouble(parameters.SysParams, "fsc_mhz")
            ?? throw new ArgumentException("Chroma trap requires fsc_mhz in system parameters.");
        return new ChromaTrapOptions(fscMHz * 1_000_000.0);
    }

    private static SharpnessEqOptions? BuildSharpnessEqOptions(ParsedCommand command, FormatParameterSet parameters)
    {
        BigInteger? sharpness = NullableInteger(command, "sharpness");
        if (!sharpness.HasValue || sharpness.Value.IsZero)
        {
            return null;
        }

        if (!parameters.RfParams.TryGetProperty("video_eq", out JsonElement videoEq)
            || !videoEq.TryGetProperty("loband", out JsonElement lowBand))
        {
            return null;
        }

        return new SharpnessEqOptions(
            PythonNumericParser.DivideIntegerByPowerOfTen(sharpness.Value, 2),
            JsonRequiredDouble(lowBand, "corner"),
            JsonRequiredDouble(lowBand, "transition"),
            JsonRequiredInt(lowBand, "order_limit"));
    }

    private static NonlinearDeemphasisOptions? BuildNonlinearDeemphasisOptions(ParsedCommand command, FormatParameterSet parameters)
    {
        if (!command.Values.TryGetValue("nldeemp", out object? nldeemp)
            || nldeemp is not bool enabled
            || !enabled)
        {
            return null;
        }

        return new NonlinearDeemphasisOptions(
            JsonRequiredDouble(parameters.RfParams, "nonlinear_highpass_freq"),
            JsonNullableDouble(parameters.RfParams, "nonlinear_bandpass_upper"),
            JsonNullableInt(parameters.RfParams, "nonlinear_bandpass_order") ?? 1,
            JsonRequiredDouble(parameters.RfParams, "nonlinear_highpass_limit_l"),
            JsonRequiredDouble(parameters.RfParams, "nonlinear_highpass_limit_h"));
    }

    private static SubDeemphasisOptions? BuildSubDeemphasisOptions(ParsedCommand command, FormatParameterSet parameters)
    {
        bool enabledByCommand = command.Values.TryGetValue("subdeemp", out object? subdeemp)
            && subdeemp is bool commandEnabled
            && commandEnabled;
        bool enabledByFormat = JsonBool(parameters.RfParams, "use_sub_deemphasis", defaultValue: false);
        if (!enabledByCommand && !enabledByFormat)
        {
            return null;
        }

        double hzIre = JsonRequiredDouble(parameters.SysParams, "hz_ire");
        double vsyncIre = JsonRequiredDouble(parameters.SysParams, "vsync_ire");
        double deviation = JsonNullableDouble(parameters.SysParams, "nonlinear_deviation")
            ?? hzIre * (100.0 + -vsyncIre);

        return new SubDeemphasisOptions(
            JsonRequiredDouble(parameters.RfParams, "nonlinear_highpass_freq"),
            JsonNullableDouble(parameters.RfParams, "nonlinear_bandpass_upper"),
            JsonNullableInt(parameters.RfParams, "nonlinear_bandpass_order") ?? 1,
            JsonNullableDouble(parameters.RfParams, "nonlinear_amp_lpf_freq") ?? 700_000.0,
            deviation,
            JsonNullableDouble(parameters.RfParams, "nonlinear_exp_scaling") ?? 0.25,
            JsonNullableDouble(parameters.RfParams, "nonlinear_scaling_1"),
            JsonNullableDouble(parameters.RfParams, "nonlinear_scaling_2"),
            JsonNullableDouble(parameters.RfParams, "nonlinear_logistic_mid"),
            JsonNullableDouble(parameters.RfParams, "nonlinear_logistic_rate"),
            JsonNullableDouble(parameters.RfParams, "nonlinear_static_factor"));
    }
}
