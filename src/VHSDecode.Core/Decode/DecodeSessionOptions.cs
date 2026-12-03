using System.Numerics;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;
using static VHSDecode.Core.Decode.DecodeExecutionOptionPolicy;
using static VHSDecode.Core.Decode.DecodeRfFilterOptionPolicy;
using static VHSDecode.Core.Decode.DecodeTbcOptionPolicy;
using static VHSDecode.Core.Decode.DecodeOptionValues;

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
        DecodeSessionTbcPlan tbc = BuildTbcOptions(
            command, system, parameters, sampleRateMHz, execution.UpstreamBehaviorProfile);
        var source = new DecodeSessionSourceSettings(
            command, system, parameters,
            rf with
            {
                FilterOptions = filterOptions,
                CvbsAutoSync = ResolveCvbsAutoSync(command),
                UseGnuRadioAfe = command.Spec.Name == "vhs" && BoolValueOrDefault(command, "gnrc_afe")
            },
            tbc, videoOutput, execution, chromaOptions, BuildLaserDiscAudioOptions(command, system),
            ComputeBlackIre(command, system), BuildLevelAdjust(command),
            NullableString(command, "write_test_ldf"),
            vhsParamsFileDiagnostics ?? [], enforceVhsFieldClass, useVhsCudaFft);
        return new DecodeSessionPlan(source, filters, request.Window);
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

    private static double ComputeBlackIre(ParsedCommand command, string system)
    {
        bool ntscJapan = command.Values.TryGetValue("ntscj", out object? value) && value is bool boolValue && boolValue;
        return string.Equals(system, "NTSC", StringComparison.Ordinal) && !ntscJapan ? 7.5 : 0.0;
    }
}
