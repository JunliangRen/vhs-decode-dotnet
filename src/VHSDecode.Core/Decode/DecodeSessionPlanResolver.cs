using System.Runtime.InteropServices;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.Ipp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Rf;
using static VHSDecode.Core.Decode.DecodeExecutionOptionPolicy;
using static VHSDecode.Core.Decode.DecodeFormatOptionPolicy;
using static VHSDecode.Core.Decode.DecodeOptionValues;
using static VHSDecode.Core.Decode.DecodeSessionOptions;

namespace VHSDecode.Core.Decode;

internal static class DecodeSessionPlanResolver
{
    internal static DecodeSessionPlan Resolve(
        FileDecodeRequest request,
        int blockLength,
        bool enforceVhsFieldClass,
        ApproxProviderSelection? pinnedApproxProviderSelection,
        bool verifyExactLaserDiscRfSixInput, bool usesVhsCudaFft)
    {
        ParsedCommand command = request.Options;
        bool previewServer = IsPreviewServer(command);
        if (command.Positionals.Count < (previewServer ? 1 : 2))
        {
            throw new ArgumentException(previewServer
                ? "the following argument is required: infile"
                : "the following arguments are required: infile, outfile");
        }

        if (blockLength <= 0 || blockLength % 2 != 0)
        {
            throw new ArgumentException("Block length must be a positive even value.", nameof(blockLength));
        }

        DspBackend dspBackend = request.Backend;
        DspBackendSupport.EnsureCommandSupported(dspBackend, command.Spec.Name);
        bool approxProviderIsExplicit =
            command.GetSource("approx_provider") != ParsedOptionSource.Default;
        bool approxResamplerIsExplicit =
            command.GetSource("approx_resampler") != ParsedOptionSource.Default;
        bool approxPrecisionIsExplicit =
            command.GetSource("approx_precision") != ParsedOptionSource.Default;
        ApproxProviderResolver.EnsureOptionCompatible(
            dspBackend,
            approxProviderIsExplicit);
        ApproxResamplerResolver.EnsureOptionCompatible(
            dspBackend,
            approxResamplerIsExplicit);
        ApproxPrecisionResolver.EnsureOptionCompatible(
            dspBackend,
            approxPrecisionIsExplicit);
        if (pinnedApproxProviderSelection is { } pinnedSelection)
        {
            if (dspBackend != DspBackend.ApproxFast)
            {
                throw new ArgumentException(
                    "A pinned Approx provider selection requires the approx-fast DSP backend.",
                    nameof(pinnedApproxProviderSelection));
            }

            if (!Enum.IsDefined(pinnedSelection.Provider))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(pinnedApproxProviderSelection),
                    pinnedSelection.Provider,
                    "The pinned Approx provider is invalid.");
            }

            if (approxProviderIsExplicit
                && ApproxProviderParser.Parse(command.Get<string>("approx_provider"))
                    != pinnedSelection.Provider)
            {
                throw new ArgumentException(
                    "The pinned Approx provider does not match the explicit command-line provider.",
                    nameof(pinnedApproxProviderSelection));
            }
        }

        ApproxProviderSelection? approxProviderSelection =
            dspBackend == DspBackend.ApproxFast
                ? pinnedApproxProviderSelection ?? ApproxProviderResolver.Resolve(
                    command.Get<string>("approx_provider"),
                    approxProviderIsExplicit,
                    RuntimeInformation.ProcessArchitecture)
                : null;
        ApproxResampler? approxResampler =
            dspBackend == DspBackend.ApproxFast
                ? ApproxResamplerResolver.Resolve(
                    command.Get<string>("approx_resampler"),
                    approxResamplerIsExplicit)
                : null;
        ApproxPrecision? approxPrecision =
            dspBackend == DspBackend.ApproxFast
                ? ApproxPrecisionResolver.Resolve(
                    command.Get<string>("approx_precision"),
                    approxPrecisionIsExplicit)
                : null;
        if (approxResampler is { } resolvedResampler
            && approxPrecision is { } resolvedPrecision)
        {
            ApproxPrecisionResolver.EnsureSelectionSupported(
                resolvedResampler,
                resolvedPrecision,
                SelectedUpstreamBehaviorProfile(command));
        }
        if (dspBackend == DspBackend.IppFast)
        {
            _ = IppRuntime.RequireAvailable();
        }
        else if (dspBackend == DspBackend.VdspFast)
        {
            VdspVhsRealFftPlan.RequireAvailable();
        }
        else if (dspBackend == DspBackend.ArmPlFast)
        {
            ArmPlVhsRealFftPlan.RequireAvailable();
        }

        return command.Spec.Name switch
        {
            "vhs" => ResolveVhs(
                request,
                blockLength,
                enforceVhsFieldClass,
                approxProviderSelection,
                approxResampler,
                approxPrecision,
                usesVhsCudaFft),
            "cvbs" => ResolveCvbs(request, blockLength),
            "ld" => ResolveLaserDisc(request, blockLength, verifyExactLaserDiscRfSixInput),
            _ => throw new NotSupportedException($"Unsupported decode command '{command.Spec.Name}'.")
        };
    }

    private static DecodeSessionPlan ResolveVhs(
        FileDecodeRequest request,
        int blockLength,
        bool enforceFieldClass,
        ApproxProviderSelection? approxProviderSelection,
        ApproxResampler? approxResampler,
        ApproxPrecision? approxPrecision,
        bool usesVhsCudaFft)
    {
        ParsedCommand command = request.Options;
        string system = VideoSystemSelector.Select(command);
        double selectedSampleRateMHz = SelectCommonSampleFrequencyMHz(command);
        bool noResample = command.Get<bool>("no_resample");
        bool decodeAt20Msps = BoolValueOrDefault(
            command,
            CliSpecs.DecodeAt20MspsDestination);
        DspBackend dspBackend = request.Backend;
        if (decodeAt20Msps)
        {
            ValidateTwentyMspsVhsMode(command, selectedSampleRateMHz,
                usesVhsCudaFft ? DspBackend.CudaFast : dspBackend);
        }

        bool halfRateInput = decodeAt20Msps
            && Math.Abs(selectedSampleRateMHz - FrequencyParser.DddMHz) <= 1e-9;
        double decodeSampleRateMHz = decodeAt20Msps
            ? FrequencyParser.DddMHz / 2.0
            : noResample
                ? selectedSampleRateMHz
                : FrequencyParser.DddMHz;
        if (approxPrecision == ApproxPrecision.Aggressive
            && Math.Abs(decodeSampleRateMHz - FrequencyParser.DddMHz) > 1e-9)
        {
            throw new NotSupportedException(
                "The aggressive Approx precision contract currently requires a 40 MSPS decode rate; no partial fallback was performed.");
        }
        bool nativeFortyMegahertzContainer = Math.Abs(selectedSampleRateMHz - FrequencyParser.DddMHz) <= 1e-9
            && (command.InputFile.EndsWith(".lds", StringComparison.Ordinal)
                || command.InputFile.EndsWith(".ldf", StringComparison.Ordinal));
        bool useFfmpegInputPath = !noResample && !nativeFortyMegahertzContainer;
        UpstreamBehaviorProfile profile = SelectedUpstreamBehaviorProfile(command);
        if (command.Get<bool>("skip_vbi_dod") && profile != UpstreamBehaviorProfile.Current)
        {
            throw new NotSupportedException("--skip_vbi_dod requires --compat-version current.");
        }

        bool scaleSigned8ToPcm16 = profile == UpstreamBehaviorProfile.Current;
        DecodeSessionInputPlan input;
        if (decodeAt20Msps)
        {
            input = new DecodeSessionInputPlan(
                halfRateInput ? DecodeSessionInputKind.HalfRateVhs : DecodeSessionInputKind.NativeVhs,
                selectedSampleRateMHz,
                FastContainerSeeking: IsPreviewServer(command),
                ScaleSigned8ToPcm16: scaleSigned8ToPcm16);
        }
        else if (scaleSigned8ToPcm16 && !useFfmpegInputPath
            && command.InputFile.EndsWith(".s8", StringComparison.Ordinal))
        {
            input = new DecodeSessionInputPlan(DecodeSessionInputKind.ScaledSigned8, selectedSampleRateMHz);
        }
        else
        {
            input = new DecodeSessionInputPlan(
                useFfmpegInputPath ? DecodeSessionInputKind.Resampling : DecodeSessionInputKind.Native,
                selectedSampleRateMHz,
                FastContainerSeeking: IsPreviewServer(command),
                PreferPyAvMappedRawFlacSeeking: ShouldUseParallelMappedRawFlacSeeking(command));
        }
        ValidateInputRoute(command.InputFile, input);
        FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters(
            system,
            command.Get<string>("tape_format"),
            command.Get<string>("tape_speed"));
        parameters = ApplyUpstreamBehaviorFormatDefaults(parameters, profile);
        VhsParamsFileOverrideResult paramsOverride = VhsParamsFileOverride.ApplyWithDiagnostics(
            parameters,
            NullableString(command, "params_file"));
        return BuildPlan(
            request,
            system,
            paramsOverride.Parameters,
            new DecodeSessionRfPlan(input, decodeSampleRateMHz, blockLength, BlockCut: 1024, BlockCutEnd: 1024),
            approxProviderSelection,
            approxResampler,
            approxPrecision,
            useVhsCudaFft: usesVhsCudaFft,
            enforceVhsFieldClass: enforceFieldClass,
            vhsParamsFileDiagnostics: paramsOverride.Diagnostics);
    }

    private static DecodeSessionPlan ResolveCvbs(FileDecodeRequest request, int blockLength)
    {
        ParsedCommand command = request.Options;
        string system = VideoSystemSelector.Select(command);
        bool vhd = command.Get<string?>("cvbs_tape_format") == "VHD";
        bool receiver = vhd || BoolValueOrDefault(command, "cvbs_50ohms");
        if (receiver && (BoolValueOrDefault(command, "no_auto_sync")
            || BoolValueOrDefault(command, "clamp_agc")))
        {
            throw new ArgumentException("The CVBS receiver supplies sync and clamp; omit --no_auto_sync and --clamp_agc.");
        }
        if (receiver && system is not ("NTSC" or "PAL"))
        {
            throw new ArgumentException("--50ohms supports NTSC and PAL CVBS.");
        }
        if (vhd && system != "NTSC")
        {
            throw new ArgumentException("CVBS --tf VHD requires NTSC.");
        }
        double selectedSampleRateMHz = SelectCommonSampleFrequencyMHz(command);
        var input = new DecodeSessionInputPlan(DecodeSessionInputKind.Resampling, selectedSampleRateMHz);
        ValidateInputRoute(command.InputFile, input);
        FormatParameterSet parameters = FormatCatalog.Default.GetCvbsParameters(system);
        return BuildPlan(request, system, parameters,
            new DecodeSessionRfPlan(input, FrequencyParser.DddMHz, blockLength, BlockCut: 1024, BlockCutEnd: 1024));
    }

    private static DecodeSessionPlan ResolveLaserDisc(
        FileDecodeRequest request, int blockLength, bool verifyExactLaserDiscRfSixInput)
    {
        ParsedCommand command = request.Options;
        bool pal = command.Get<bool>("pal");
        bool ntsc = command.Get<bool>("ntsc");
        bool ntscj = command.Get<bool>("ntscj");
        if (pal && (ntsc || ntscj))
        {
            throw new ArgumentException("ERROR: Can only be PAL or NTSC");
        }

        if (pal && command.Get<bool>("AC3"))
        {
            throw new ArgumentException("ERROR: AC3 audio decoding is only supported for NTSC");
        }

        double? inputFrequencyMHz = NullableDouble(command, "inputfreq");
        var input = new DecodeSessionInputPlan(
            verifyExactLaserDiscRfSixInput && !pal && !inputFrequencyMHz.HasValue
                ? DecodeSessionInputKind.VerifiedWrappedLaserDisc
                : inputFrequencyMHz.HasValue ? DecodeSessionInputKind.Resampling : DecodeSessionInputKind.Native,
            inputFrequencyMHz ?? FrequencyParser.DddMHz,
            FastContainerSeeking: IsPreviewServer(command),
            PreferPyAvMappedRawFlacSeeking: IsPreviewServer(command),
            PreferIndexedStaleRawFlacFallback: true);
        ValidateInputRoute(command.InputFile, input);
        string system = pal ? "PAL" : "NTSC";
        FormatParameterSet parameters = FormatCatalog.Default.GetLaserDiscParameters(system, command.Get<bool>("lowband"));
        parameters = ApplyLaserDiscOverrides(parameters, command);
        return BuildPlan(request, system, parameters,
            new DecodeSessionRfPlan(input, FrequencyParser.DddMHz, blockLength, BlockCut: 1024, BlockCutEnd: 32));
    }

    private static void ValidateInputRoute(string inputFile, DecodeSessionInputPlan input)
    {
        if (input.Kind == DecodeSessionInputKind.Resampling)
        {
            // Keep the input-route error ahead of the later decode-option checks.
            _ = RfLoaderFactory.GetValidatedResamplingFormat(inputFile);
        }
    }

    internal static void ValidateTwentyMspsVhsMode(
        ParsedCommand command,
        double selectedSampleRateMHz,
        DspBackend dspBackend)
    {
        if (!string.Equals(
                command.Get<string>("tape_format"),
                "VHS",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                "--decode-at-20msps currently supports the VHS tape format only.");
        }

        if (!IsPreviewServer(command)
            && dspBackend is not (DspBackend.IppFast
                or DspBackend.VdspFast
                or DspBackend.ArmPlFast
                or DspBackend.CudaFast
                or DspBackend.ApproxFast))
        {
            throw new NotSupportedException(
                "--decode-at-20msps is available for complete ipp-fast, vdsp-fast, armpl-fast, cuda-fast, and approx-fast VHS decode; Exact complete decode was not changed.");
        }

        bool supportedInputRate = Math.Abs(
                selectedSampleRateMHz - FrequencyParser.DddMHz) <= 1e-9
            || Math.Abs(
                selectedSampleRateMHz - (FrequencyParser.DddMHz / 2.0)) <= 1e-9;
        if (!supportedInputRate)
        {
            throw new NotSupportedException(
                $"--decode-at-20msps requires 40 or native 20 MSPS VHS input; selected input rate was {selectedSampleRateMHz:R} MSPS.");
        }
    }
}
