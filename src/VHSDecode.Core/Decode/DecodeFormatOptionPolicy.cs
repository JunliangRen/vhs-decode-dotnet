using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Formats;
using static VHSDecode.Core.Decode.DecodeOptionValues;

namespace VHSDecode.Core.Decode;

internal static class DecodeFormatOptionPolicy
{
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
}
