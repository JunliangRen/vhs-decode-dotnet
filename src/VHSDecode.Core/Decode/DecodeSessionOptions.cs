using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal static class DecodeSessionOptions
{
    internal static DecodeSessionPlan BuildPlan(
        FileDecodeRequest request,
        string system,
        FormatParameterSet parameters,
        DecodeSessionRfPlan rf,
        ApproxProviderSelection? approxProviderSelection = null,
        ApproxResampler? approxResampler = null,
        ApproxPrecision? approxPrecision = null,
        bool useVhsCudaFft = false,
        bool enforceVhsFieldClass = false,
        IReadOnlyList<DecodeInitializationDiagnostic>? vhsParamsFileDiagnostics = null)
    {
        ParsedCommand command = request.Options;
        double sampleRateMHz = rf.DecodeRateMHz;
        ChromaDecodeOptions? chromaOptions = BuildChromaOptions(command, system, parameters, sampleRateMHz);
        DecodeFilterOptions filterOptions = BuildFilterOptions(command, system, parameters, chromaOptions);
        if (approxProviderSelection is not null
            && filterOptions.RfHighBoost is { Multiplier: not 0.0 })
        {
            throw new NotSupportedException(
                "The approx-fast contract does not yet support non-zero VHS RF high boost because that option requires the full-spectrum complex RF path. "
                + "Use '--high_boost 0', or select an Exact/ipp-fast backend; no partial Approx fallback was performed.");
        }

        // Match the file decoder's setup order if both the RF and execution options are invalid.
        DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(
            parameters, sampleRateMHz * 1_000_000.0, rf.BlockLength, filterOptions);
        VideoOutputConverter videoOutput = VideoOutputConverter.FromParameters(parameters);
        DecodeExecutionOptions execution = BuildExecutionOptions(
            command, approxProviderSelection, approxResampler, approxPrecision);
        bool isCvbs = command.Spec.Name == "cvbs";
        bool restoreVhdCvbsLuma = isCvbs && command.Get<string?>("cvbs_tape_format") == "VHD";
        var tbc = new DecodeSessionTbcPlan(
            BuildDropoutOptions(command, sampleRateMHz, parameters),
            BuildFieldOrderOptions(command, parameters, execution.UpstreamBehaviorProfile),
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
            command.Spec.Name == "vhs" && execution.UpstreamBehaviorProfile == UpstreamBehaviorProfile.Current
                ? parameters.SysParams.GetProperty("activeVideoUS").EnumerateArray().First().GetDouble()
                : null);
        return new DecodeSessionPlan(
            request, system, parameters,
            rf with
            {
                FilterOptions = filterOptions,
                CvbsAutoSync = ResolveCvbsAutoSync(command),
                UseGnuRadioAfe = command.Spec.Name == "vhs" && BoolValueOrDefault(command, "gnrc_afe")
            },
            tbc, filters, videoOutput, execution, chromaOptions, BuildLaserDiscAudioOptions(command, system),
            ComputeBlackIre(command, system), BuildLevelAdjust(command),
            NullableString(command, "write_test_ldf"),
            vhsParamsFileDiagnostics ?? [], enforceVhsFieldClass, useVhsCudaFft);
    }

    private static double BuildLevelAdjust(ParsedCommand command)
    {
        return command.Spec.Name switch
        {
            "vhs" => NullableDouble(command, "level_adjust") ?? 0.1,
            "cvbs" => 0.2,
            _ => 0.0
        };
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

    private static ChromaDecodeOptions? BuildChromaOptions(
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

    private static DecodeExecutionOptions BuildExecutionOptions(
        ParsedCommand command,
        ApproxProviderSelection? approxProviderSelection,
        ApproxResampler? approxResampler,
        ApproxPrecision? approxPrecision)
    {
        BigInteger requestedThreadsInteger = command.Get<BigInteger>("threads");
        string? debugPlotPath = NullableString(command, "debug_plot");
        bool threadsIgnored = command.Spec.Name == "vhs" && debugPlotPath is not null;
        if (!threadsIgnored && command.Spec.Name == "vhs" && requestedThreadsInteger < BigInteger.Zero)
        {
            throw new DecodeThreadInitializationException("max_workers must be greater than 0");
        }

        if (!threadsIgnored && requestedThreadsInteger > int.MaxValue)
        {
            // v0.4.0 eagerly starts this many DemodCache workers and eventually
            // surfaces threading.Thread.start()'s platform failure.
            throw new DecodeThreadInitializationException("can't start new thread");
        }

        int requestedThreads = requestedThreadsInteger > int.MaxValue
            ? int.MaxValue
            : requestedThreadsInteger < int.MinValue
                ? int.MinValue
                : (int)requestedThreadsInteger;
        int workerThreads = threadsIgnored || requestedThreadsInteger < BigInteger.Zero
            ? 0
            : requestedThreads;

        return new DecodeExecutionOptions(
            RequestedThreads: requestedThreads,
            WorkerThreads: workerThreads,
            SeekFrame: NullableInteger(command, "seek") ?? -BigInteger.One,
            WriteDebugData: BoolValueOrDefault(command, "write_db"),
            Debug: BoolValueOrDefault(command, "debug"),
            DebugPlotPath: debugPlotPath,
            IgnoreLeadOut: BoolValueOrDefault(command, "ignoreleadout"),
            VerboseVits: command.Spec.Name == "ld"
                ? command.Get<bool>("verboseVITS")
                : BoolValueOrDefault(command, "verboseVITS"),
            UseProfiler: BoolValueOrDefault(command, "use_profiler"),
            CxAdcCompatibilityMode: command.Spec.Name == "vhs" && command.Get<bool>("cxadc"),
            DspBackend: DspBackendParser.Parse(command.Get<string>("dsp_backend")),
            UpstreamBehaviorProfile: SelectedUpstreamBehaviorProfile(command))
        {
            RequestedThreadsInteger = requestedThreadsInteger,
            SuppressFileOutputs = IsPreviewServer(command),
            ApproxProvider = approxProviderSelection?.Provider,
            ApproxResampler = approxResampler,
            ApproxPrecision = approxPrecision,
            ApproxPrecisionIsExplicit =
                command.GetSource("approx_precision") != ParsedOptionSource.Default,
            ApproxProviderIsExplicit = approxProviderSelection?.IsExplicit ?? false,
            ApproxProviderFellBackFromIpp =
                approxProviderSelection?.FellBackFromIpp ?? false,
            ApproxProviderProcessArchitecture =
                approxProviderSelection?.ProcessArchitecture,
            ApproxProviderDiagnostic = approxProviderSelection?.Diagnostic
        };
    }

    internal static bool IsPreviewServer(ParsedCommand command)
        => command.Spec.Name is "vhs" or "ld"
            && BoolValueOrDefault(command, "preview_server");

    internal static UpstreamBehaviorProfile SelectedUpstreamBehaviorProfile(
        ParsedCommand command)
    {
        return UpstreamBehaviorProfileParser.Parse(
            command.Values.TryGetValue("compat_version", out object? compatibilityVersion)
                && compatibilityVersion is string profileValue
                    ? profileValue
                    : UpstreamBehaviorProfileParser.V040Value);
    }

    internal static FormatParameterSet ApplyUpstreamBehaviorFormatDefaults(
        FormatParameterSet parameters,
        UpstreamBehaviorProfile profile)
    {
        if (profile != UpstreamBehaviorProfile.Current)
        {
            return parameters;
        }

        JsonElement rfParams = parameters.RfParams;
        if (parameters.TapeFormat is "SVHS" or "SVHS_ET")
        {
            JsonObject rf = JsonNode.Parse(rfParams.GetRawText())!.AsObject();
            if (rf["video_custom_luma_filters"] is JsonArray filters)
            {
                for (int index = 0; index < filters.Count; index++)
                {
                    if (filters[index]?["filename"]?.GetValue<string>() == "svhs-sp-linear-subdeemphasis")
                    {
                        filters[index] = new JsonObject
                        {
                            ["type"] = "analog",
                            ["zeros_tau"] = new JsonArray(JsonValue.Create(1.305e-6), JsonValue.Create(63.83e-9)),
                            ["poles_tau"] = new JsonArray(JsonValue.Create(882.5e-9), JsonValue.Create(88.76e-9), JsonValue.Create(17.18e-9))
                        };
                    }
                }
            }

            rfParams = JsonSerializer.SerializeToElement(rf);
        }

        string tapeSpeed = FormatCatalog.NormalizeTapeSpeedName(
            parameters.TapeSpeed ?? "sp");
        JsonNode? burstAbsRef = FormatCatalog.NormalizeSystem(parameters.System) != "NTSC"
            ? null
            : parameters.TapeFormat.ToUpperInvariant() switch
        {
            "VHS" or "VHSHQ" => tapeSpeed switch
            {
                "sp" or "ep" => JsonValue.Create(5_730),
                "lp" => JsonValue.Create(2_865.0),
                _ => null
            },
            "SVHS" or "SVHS_ET" => JsonValue.Create(5_730),
            _ => null
        };
        JsonElement sysParams = parameters.SysParams;
        if (burstAbsRef is not null)
        {
            JsonObject sys = JsonNode.Parse(sysParams.GetRawText())!.AsObject();
            sys["burst_abs_ref"] = burstAbsRef;
            sysParams = JsonSerializer.SerializeToElement(sys);
        }

        return new FormatParameterSet(
            parameters.System,
            parameters.TapeFormat,
            parameters.TapeSpeed,
            sysParams,
            rfParams,
            parameters.Warnings);
    }

    private static LaserDiscAudioOptions? BuildLaserDiscAudioOptions(ParsedCommand command, string system)
    {
        if (command.Spec.Name != "ld")
        {
            return null;
        }

        bool useNtscAudioRate = command.Get<bool>("ntsc_audio_rate");
        bool decodeAnalogAudio = !command.Get<bool>("daa");
        double analogAudioFrequency;
        BigInteger? analogAudioFrequencyInteger;
        if (!decodeAnalogAudio)
        {
            analogAudioFrequency = 0.0;
            analogAudioFrequencyInteger = BigInteger.Zero;
        }
        else if (useNtscAudioRate && string.Equals(system, "NTSC", StringComparison.OrdinalIgnoreCase))
        {
            analogAudioFrequency = -2.8;
            analogAudioFrequencyInteger = null;
        }
        else
        {
            BigInteger parsedAudioFrequency = command.Get<BigInteger>("analog_audio_freq");
            analogAudioFrequency = (double)parsedAudioFrequency;
            analogAudioFrequencyInteger = parsedAudioFrequency;
        }

        double? parsedAudioFilterWidth = NullableDouble(command, "audio_filterwidth");
        double? audioFilterWidthHz = parsedAudioFilterWidth.HasValue && parsedAudioFilterWidth.Value > 0.0
            ? parsedAudioFilterWidth.Value
            : null;

        return new LaserDiscAudioOptions(
            DecodeDigitalAudio: !command.Get<bool>("noefm"),
            WritePreEfm: command.Get<bool>("prefm"),
            DecodeAnalogAudio: decodeAnalogAudio,
            AnalogAudioFrequency: analogAudioFrequency,
            UseNtscAudioRate: useNtscAudioRate,
            Ac3: command.Get<bool>("AC3"),
            WriteRfTbc: command.Get<bool>("RF_TBC"),
            UseAgc: !command.Get<bool>("noAGC"),
            AudioFilterWidthHz: audioFilterWidthHz)
        {
            AnalogAudioFrequencyInteger = analogAudioFrequencyInteger
        };
    }

    private static bool? ResolveCvbsAutoSync(ParsedCommand command)
        => command.Spec.Name == "cvbs" ? !BoolValueOrDefault(command, "no_auto_sync") : null;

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

    internal static bool ShouldUseParallelMappedRawFlacSeeking(ParsedCommand command)
    {
        if (NullableString(command, "debug_plot") is not null
            || BoolValueOrDefault(command, "gnrc_afe")
            || !command.Get<BigInteger>("sharpness").IsZero)
        {
            return false;
        }

        BigInteger requestedThreads = command.Get<BigInteger>("threads");
        return requestedThreads > BigInteger.One
            && requestedThreads <= int.MaxValue
            && Environment.ProcessorCount > 1;
    }

    internal static double SelectCommonSampleFrequencyMHz(ParsedCommand command)
    {
        if (command.Get<bool>("cxadc"))
        {
            return FrequencyParser.CxAdcMHz;
        }

        return NullableDouble(command, "inputfreq") ?? FrequencyParser.DddMHz;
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

    private static DecodeFilterOptions BuildFilterOptions(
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

    private static bool IsExportRawTbc(ParsedCommand command)
    {
        return command.Spec.Name == "vhs"
            && command.Values.TryGetValue("export_raw_tbc", out object? value)
            && value is bool enabled
            && enabled;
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

    private static double ComputeBlackIre(ParsedCommand command, string system)
    {
        bool ntscJapan = command.Values.TryGetValue("ntscj", out object? value) && value is bool boolValue && boolValue;
        return string.Equals(system, "NTSC", StringComparison.Ordinal) && !ntscJapan ? 7.5 : 0.0;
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

    internal static FormatParameterSet ApplyLaserDiscOverrides(FormatParameterSet parameters, ParsedCommand command)
    {
        JsonObject sysParams = JsonNode.Parse(parameters.SysParams.GetRawText())!.AsObject();
        JsonObject rfParams = JsonNode.Parse(parameters.RfParams.GetRawText())!.AsObject();
        SetFrequencyOverride(rfParams, command, "vbpf_low", "video_bpf_low");
        SetFrequencyOverride(rfParams, command, "vbpf_high", "video_bpf_high");
        SetFrequencyOverride(rfParams, command, "vlpf", "video_lpf_freq");

        bool ac3 = command.Get<bool>("AC3");
        bool decodeAnalogAudio = !command.Get<bool>("daa");
        sysParams["analog_audio"] = parameters.System == "PAL" ? decodeAnalogAudio : true;
        sysParams["AC3"] = ac3;

        if (ac3)
        {
            double ac3RightCarrier = sysParams["audio_rfreq_AC3"]?.GetValue<double>()
                ?? throw new FormatParameterException("LaserDisc parameters did not contain audio_rfreq_AC3.");
            sysParams["audio_rfreq"] = ac3RightCarrier;
            sysParams["AC3"] = true;
        }

        double? parsedAudioFilterWidth = NullableDouble(command, "audio_filterwidth");
        if (parsedAudioFilterWidth.HasValue && parsedAudioFilterWidth.Value > 0.0)
        {
            rfParams["audio_filterwidth"] = parsedAudioFilterWidth.Value;
        }

        BigInteger vlpfOrder = command.Get<BigInteger>("vlpf_order");
        if (vlpfOrder >= BigInteger.One)
        {
            rfParams["video_lpf_order"] = command.Get<int>("vlpf_order");
        }

        double deempLow = command.Get<double>("deemp_low");
        double deempHigh = command.Get<double>("deemp_high");
        if (deempLow > 0 || deempHigh > 0)
        {
            JsonArray deemp = rfParams["video_deemp"]?.AsArray()
                ?? throw new FormatParameterException("LaserDisc parameters did not contain video_deemp.");
            double highTimeConstant = deemp[0]!.GetValue<double>();
            double lowTimeConstant = deemp[1]!.GetValue<double>();
            if (deempLow > 0)
            {
                lowTimeConstant = 1.0 / (deempLow * 1_000_000.0);
            }

            if (deempHigh > 0)
            {
                highTimeConstant = 1.0 / (deempHigh * 1_000_000.0);
            }

            rfParams["video_deemp"] = new JsonArray(highTimeConstant, lowTimeConstant);
        }

        double strength = command.Get<double>("deemp_strength");
        rfParams["video_deemp_strength"] = strength;

        return new FormatParameterSet(
            parameters.System,
            parameters.TapeFormat,
            parameters.TapeSpeed,
            ToJsonElement(sysParams),
            ToJsonElement(rfParams),
            parameters.Warnings);
    }

    private static JsonElement ToJsonElement(JsonObject value)
    {
        using JsonDocument document = JsonDocument.Parse(value.ToJsonString());
        return document.RootElement.Clone();
    }

    private static void SetFrequencyOverride(JsonObject rfParams, ParsedCommand command, string cliName, string parameterName)
    {
        double? valueMHz = NullableDouble(command, cliName);
        if (valueMHz.HasValue)
        {
            rfParams[parameterName] = valueMHz.Value * 1_000_000.0;
        }
    }

    internal static double? NullableDouble(ParsedCommand command, string name)
    {
        return command.Values.TryGetValue(name, out object? value) && value is double doubleValue
            ? doubleValue
            : null;
    }

    private static BigInteger? NullableInteger(ParsedCommand command, string name)
    {
        if (!command.Values.TryGetValue(name, out object? value))
        {
            return null;
        }

        return value switch
        {
            int intValue => new BigInteger(intValue),
            BigInteger integerValue => integerValue,
            _ => null
        };
    }

    private static int IntValueOrDefault(ParsedCommand command, string name, int defaultValue)
    {
        return command.Values.TryGetValue(name, out object? value) && value is int intValue
            ? intValue
            : defaultValue;
    }

    internal static bool BoolValueOrDefault(ParsedCommand command, string name, bool defaultValue = false)
    {
        return command.Values.TryGetValue(name, out object? value) && value is bool boolValue
            ? boolValue
            : defaultValue;
    }

    private static bool IsSecam(string system)
    {
        return string.Equals(system, "SECAM", StringComparison.OrdinalIgnoreCase)
            || string.Equals(system, "MESECAM", StringComparison.OrdinalIgnoreCase);
    }

    private static double? JsonNullableDouble(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind != JsonValueKind.Null
            ? property.GetDouble()
            : null;
    }

    private static int? JsonNullableInt(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind != JsonValueKind.Null
            ? property.GetInt32()
            : null;
    }

    private static bool JsonBool(JsonElement element, string propertyName, bool defaultValue)
    {
        return element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? property.GetBoolean()
            : defaultValue;
    }

    private static double JsonRequiredDouble(JsonElement element, string propertyName)
    {
        return element.GetProperty(propertyName).GetDouble();
    }

    private static int JsonRequiredInt(JsonElement element, string propertyName)
    {
        return element.GetProperty(propertyName).GetInt32();
    }

    internal static string? NullableString(ParsedCommand command, string name)
    {
        return command.Values.TryGetValue(name, out object? value) && value is string text && text.Length > 0
            ? text
            : null;
    }
}
