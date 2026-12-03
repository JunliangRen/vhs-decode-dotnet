using System.Text.Json;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal static class VhsChromaFieldOptionsBuilder
{
    internal static VhsChromaFieldOptions? Build(
        string system,
        FormatParameterSet parameters,
        TbcFrameSpec frameSpec,
        ChromaDecodeOptions? chromaOptions,
        DecodeFilterOptions? filterOptions = null,
        double decodeSampleRateHz = 40_000_000.0,
        int? initialChromaRotationIndex = null,
        int workerThreads = 1,
        UpstreamBehaviorProfile upstreamBehaviorProfile =
            UpstreamBehaviorProfile.V040,
        DspBackend dspBackend = DspBackend.Exact,
        ApproxProvider? approxProvider = null,
        bool useApproximateBurstFit = false,
        Func<int, double, double, DspBackend, ApproxProvider?, ChromaSuperGaussianFinalFilter>? createSuperGaussian = null)
    {
        if (chromaOptions?.WriteChroma != true
            || !parameters.SysParams.TryGetProperty("colorBurstUS", out JsonElement colorBurstRange)
            || colorBurstRange.ValueKind != JsonValueKind.Array
            || colorBurstRange.GetArrayLength() < 2)
        {
            return null;
        }

        double outputSamplesPerUsec = JsonDouble(parameters.SysParams, "outfreq");
        double chromaSampleRateHz = JsonDouble(parameters.SysParams, "fsc_mhz") * 4_000_000.0;
        bool useCurrentChromaProcessing =
            upstreamBehaviorProfile == UpstreamBehaviorProfile.Current
            && chromaOptions.IsColorUnder;
        int nominalBurstStart = checked(
            (int)Math.Floor(
                colorBurstRange[0].GetDouble() * outputSamplesPerUsec));
        int nominalBurstEnd = checked(
            (int)Math.Ceiling(
                colorBurstRange[1].GetDouble() * outputSamplesPerUsec));
        int adjustedBurstStart;
        int adjustedBurstEnd;
        if (useCurrentChromaProcessing)
        {
            adjustedBurstStart = checked(nominalBurstStart - 4);
            adjustedBurstEnd = checked(nominalBurstEnd + 8);
            int alignmentRemainder =
                (adjustedBurstEnd - adjustedBurstStart) % 4;
            adjustedBurstEnd -= alignmentRemainder < 0
                ? alignmentRemainder + 4
                : alignmentRemainder;
        }
        else
        {
            adjustedBurstStart = checked(nominalBurstStart - 5);
            adjustedBurstEnd = checked(nominalBurstEnd + 10);
        }

        int burstStart = Math.Clamp(
            adjustedBurstStart,
            0,
            frameSpec.OutputLineLength);
        int burstEnd = Math.Clamp(
            adjustedBurstEnd,
            burstStart,
            frameSpec.OutputLineLength);
        filterOptions ??= new DecodeFilterOptions();
        ChromaSuperGaussianFinalFilter? superGaussian = null;
        try
        {
            return new VhsChromaFieldOptions(
                system,
                frameSpec.OutputLineLength,
                frameSpec.OutputLineCount,
                frameSpec.OutputSampleRateHz,
                JsonDouble(parameters.SysParams, "fsc_mhz"),
                JsonDouble(parameters.RfParams, "color_under_carrier"),
                burstStart,
                burstEnd,
                JsonDouble(parameters.SysParams, "burst_abs_ref"),
                ReadIntArrayOrNull(parameters.RfParams, "chroma_rotation"),
                chromaOptions.DisableComb,
                chromaOptions.DisablePhaseCorrection,
                chromaOptions.EnableColorKiller,
                chromaOptions.DetectChromaTrackPhase)
            {
                FinalFilter = VhsChromaFilterBuilder.BuildChromaFinalFilter(parameters, chromaSampleRateHz, chromaOptions.IsColorUnder),
                FinalSosFilter = VhsChromaFilterBuilder.BuildChromaFinalSosFilter(parameters, chromaSampleRateHz, chromaOptions.IsColorUnder),
                SuperGaussianFinalFilter =
                    useCurrentChromaProcessing
                        ? superGaussian = (createSuperGaussian ?? CreateSuperGaussian)(
                            checked(
                                frameSpec.OutputLineLength
                                * frameSpec.OutputLineCount),
                            frameSpec.OutputSampleRateHz / 4.0,
                            JsonDouble(
                                parameters.RfParams,
                                "color_under_carrier"),
                            dspBackend,
                            approxProvider)
                        : null,
                ChromaDeemphasisFilter = chromaOptions.ChromaDeemphasisFilter
                    ? VhsChromaFilterBuilder.BuildChromaDeemphasisFilter(parameters, chromaSampleRateHz)
                    : null,
                ChromaPreFilter = chromaOptions.UseChromaAfc
                    ? VhsChromaFilterBuilder.BuildChromaAfcBandPassFilter(parameters, decodeSampleRateHz)
                    : null,
                ChromaPreSosFilter = chromaOptions.UseChromaAfc
                    ? VhsChromaFilterBuilder.BuildChromaAfcBandPassSosFilter(parameters, decodeSampleRateHz)
                    : null,
                ChromaAudioNotchFilter = chromaOptions.UseChromaAfc && chromaOptions.ChromaAudioNotch
                    ? VhsChromaFilterBuilder.BuildChromaAudioNotchFilter(parameters, chromaSampleRateHz)
                    : null,
                ChromaVideoNotchFilter = chromaOptions.UseChromaAfc
                    ? VhsChromaFilterBuilder.BuildChromaVideoNotchFilter(filterOptions, chromaSampleRateHz)
                    : null,
                ChromaPreFilterMoveSamples = chromaOptions.UseChromaAfc
                    ? (int)(10.0 * (frameSpec.OutputSampleRateHz / 40_000_000.0))
                    : 0,
                ChromaAfcTrackCarrier = chromaOptions.UseChromaAfc,
                ChromaAfcLineFrequencyHz = chromaOptions.UseChromaAfc
                    ? JsonDouble(parameters.SysParams, "FPS") * JsonInt(parameters.SysParams, "frame_lines")
                    : 0.0,
                ChromaAfcFineTuneStepHz = chromaOptions.UseChromaAfc
                    ? ChromaAfcFineTuneStepHz(parameters)
                    : 0.0,
                ChromaAfcMeasurementFilters = chromaOptions.UseChromaAfc
                    ? VhsChromaFilterBuilder.BuildChromaAfcMeasurementFilters(parameters, chromaSampleRateHz)
                    : null,
                ChromaAfcPreFilterLowHz = chromaOptions.UseChromaAfc
                    ? JsonDoubleOrDefault(parameters.RfParams, "chroma_bpf_lower", 60_000.0)
                    : 0.0,
                ChromaAfcPreFilterUpperRatio = chromaOptions.UseChromaAfc
                    ? JsonDouble(parameters.RfParams, "chroma_bpf_upper") / JsonDouble(parameters.RfParams, "color_under_carrier")
                    : 0.0,
                ChromaAfcPreFilterOrder = chromaOptions.UseChromaAfc
                    ? JsonIntOrDefault(parameters.RfParams, "chroma_bpf_order", 4)
                    : 0,
                ChromaAfcDecodeSampleRateHz = chromaOptions.UseChromaAfc ? decodeSampleRateHz : 0.0,
                DisableBurstHsync = chromaOptions.DisableBurstHsync,
                InitialChromaRotationIndex = initialChromaRotationIndex,
                WorkerThreads = Math.Max(0, workerThreads),
                UseCurrentChromaProcessing = useCurrentChromaProcessing,
                ChromaBurstFitMaximumIterations = useApproximateBurstFit
                    ? 0
                    : CurrentChromaBurstFitter.DefaultMaximumIterations,
                SyncTipLength = checked((int)Math.Floor(
                    JsonDouble(parameters.SysParams, "hsyncPulseUS")
                    * outputSamplesPerUsec)),
                CtiMix = chromaOptions.CtiMix,
                CtiWidth = chromaOptions.CtiWidth
            };
        }
        catch
        {
            DisposeFinalFilterAfterFailure(superGaussian);
            throw;
        }
    }

    internal static void DisposeFinalFilterAfterFailure(ChromaSuperGaussianFinalFilter? filter)
    {
        try
        {
            filter?.Dispose();
        }
        catch
        {
            // Preserve the original setup failure.
        }
    }

    private static ChromaSuperGaussianFinalFilter CreateSuperGaussian(
        int length, double fscHz, double carrierHz, DspBackend backend, ApproxProvider? provider)
        => new(length, fscHz, carrierHz, backend, provider);

    private static double ChromaAfcFineTuneStepHz(FormatParameterSet parameters)
    {
        double lineFrequency = JsonDouble(parameters.SysParams, "FPS") * JsonInt(parameters.SysParams, "frame_lines");
        return parameters.TapeFormat switch
        {
            "UMATIC" => lineFrequency,
            "BETAMAX" => lineFrequency / 2.0,
            _ => lineFrequency / 4.0
        };
    }

    private static double JsonDouble(JsonElement element, string propertyName)
    {
        return element.GetProperty(propertyName).GetDouble();
    }

    private static int JsonInt(JsonElement element, string propertyName)
    {
        return element.GetProperty(propertyName).GetInt32();
    }

    private static double JsonDoubleOrDefault(JsonElement element, string propertyName, double defaultValue)
    {
        return element.TryGetProperty(propertyName, out JsonElement property)
            && property.ValueKind == JsonValueKind.Number
            ? property.GetDouble()
            : defaultValue;
    }

    private static int JsonIntOrDefault(JsonElement element, string propertyName, int defaultValue)
    {
        return element.TryGetProperty(propertyName, out JsonElement property)
            && property.ValueKind == JsonValueKind.Number
            ? property.GetInt32()
            : defaultValue;
    }

    private static int[]? ReadIntArrayOrNull(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement property)
            || property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException($"Expected {propertyName} to be an integer array.");
        }

        var values = new int[property.GetArrayLength()];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = property[i].GetInt32();
        }

        return values;
    }
}
