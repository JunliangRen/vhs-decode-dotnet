using System.Numerics;
using System.Text.Json;
using VHSDecode.Core.Formats;
using static VHSDecode.Core.Dsp.RfFilterParameters;
using static VHSDecode.Core.Dsp.RfFilterResponse;

namespace VHSDecode.Core.Dsp;

internal static class VhsChromaFilterBuilder
{
    internal static SosSection[]? BuildChromaBurstSos(
        FormatParameterSet parameters,
        double nyquistHz)
    {
        if (parameters.TapeFormat == "LD")
        {
            return null;
        }

        JsonElement rfParams = parameters.RfParams;
        if (!FormatCatalog.IsColorUnder(parameters.TapeFormat))
        {
            double fscMHz = JsonDouble(parameters.SysParams, "fsc_mhz");
            double outputNyquistMHz = fscMHz * 2.0;
            return IirFilterDesign.ButterworthBandPassSos(
                order: 4,
                normalizedLowCutoff: (fscMHz - 0.1) / outputNyquistMHz,
                normalizedHighCutoff: (fscMHz + 0.1) / outputNyquistMHz);
        }

        if (!TryJsonDouble(rfParams, "color_under_carrier", out _)
            || !TryJsonDouble(rfParams, "chroma_bpf_upper", out double highCutHz))
        {
            return null;
        }

        double lowCutHz = JsonDoubleOrDefault(rfParams, "chroma_bpf_lower", 60_000.0);
        int order = JsonInt(rfParams, "chroma_bpf_order", defaultValue: 4) ?? 4;
        if (lowCutHz <= 0.0 || highCutHz <= lowCutHz || highCutHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(parameters), "Chroma burst band-pass frequencies must be inside the Nyquist range.");
        }

        return IirFilterDesign.ButterworthBandPassSos(
            order,
            lowCutHz / nyquistHz,
            highCutHz / nyquistHz);
    }

    internal static Complex[]? BuildChromaBurst(
        IReadOnlyList<SosSection>? sos,
        DecodeFilterOptions options,
        double nyquistHz,
        int blockLength)
    {
        if (sos is null)
        {
            return null;
        }

        Complex[] response = IirFilterDesign.FrequencyResponse(sos, blockLength);
        MakeZeroPhaseMagnitudeSquared(response);

        return response;
    }

    internal static Complex[] CombineChromaBlockGain(
        Complex[] burstGain,
        TransferFunction? audioNotch,
        TransferFunction? videoNotch)
    {
        if (audioNotch is null && videoNotch is null)
        {
            return burstGain;
        }

        Complex[] gain = burstGain.ToArray();
        foreach (TransferFunction? notch in new[] { audioNotch, videoNotch })
        {
            if (notch is null)
            {
                continue;
            }

            Complex[] response = IirFilterDesign.FrequencyResponse(notch, gain.Length);
            MakeZeroPhaseMagnitudeSquared(response);
            for (int i = 0; i < gain.Length; i++)
            {
                gain[i] = new Complex(gain[i].Real * response[i].Real, 0.0);
            }
        }

        return gain;
    }

    internal static TransferFunction? BuildChromaFinalFilter(
        FormatParameterSet parameters,
        double outputSampleRateHz,
        bool colorUnderFormat = true)
    {
        if (GetFinalBandPassCutoffs(parameters, outputSampleRateHz, colorUnderFormat) is not { } cutoffs)
        {
            return null;
        }

        return IirFilterDesign.ButterworthBandPass(order: 4, cutoffs.Low, cutoffs.High);
    }

    internal static SosSection[]? BuildChromaFinalSosFilter(
        FormatParameterSet parameters,
        double outputSampleRateHz,
        bool colorUnderFormat = true)
    {
        if (GetFinalBandPassCutoffs(parameters, outputSampleRateHz, colorUnderFormat) is not { } cutoffs)
        {
            return null;
        }

        return IirFilterDesign.ButterworthBandPassSos(order: 4, cutoffs.Low, cutoffs.High);
    }

    internal static TransferFunction BuildChromaDeemphasisFilter(FormatParameterSet parameters, double outputSampleRateHz)
    {
        if (outputSampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(outputSampleRateHz));
        }

        double nyquistHz = outputSampleRateHz / 2.0;
        double fscHz = JsonDouble(parameters.SysParams, "fsc_mhz") * 1_000_000.0;
        if (fscHz <= 0.0 || fscHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(parameters), "Chroma deemphasis center frequency must be inside the TBC output Nyquist range.");
        }

        return IirFilterDesign.PeakingConstantQ(
            normalizedFrequency: fscHz / nyquistHz,
            gainDb: 3.4,
            bandwidthOctaves: 500_000.0 / nyquistHz);
    }

    internal static TransferFunction BuildChromaAfcBandPassFilter(FormatParameterSet parameters, double decodeSampleRateHz)
    {
        (double lowCutHz, double highCutHz, int order) = ReadAfcBandPassParameters(parameters);
        return BuildChromaAfcBandPassFilter(lowCutHz, highCutHz, order, decodeSampleRateHz);
    }

    internal static TransferFunction BuildChromaAfcBandPassFilter(
        double lowCutHz,
        double highCutHz,
        int order,
        double decodeSampleRateHz)
    {
        (double low, double high) = NormalizeAfcBandPassCutoffs(lowCutHz, highCutHz, decodeSampleRateHz);
        return IirFilterDesign.ButterworthBandPass(order, low, high);
    }

    internal static SosSection[] BuildChromaAfcBandPassSosFilter(
        FormatParameterSet parameters,
        double decodeSampleRateHz)
    {
        (double lowCutHz, double highCutHz, int order) = ReadAfcBandPassParameters(parameters);
        return BuildChromaAfcBandPassSosFilter(lowCutHz, highCutHz, order, decodeSampleRateHz);
    }

    internal static SosSection[] BuildChromaAfcBandPassSosFilter(
        double lowCutHz,
        double highCutHz,
        int order,
        double decodeSampleRateHz)
    {
        (double low, double high) = NormalizeAfcBandPassCutoffs(lowCutHz, highCutHz, decodeSampleRateHz);
        return IirFilterDesign.ButterworthBandPassSos(order, low, high);
    }

    internal static ChromaAfcMeasurementFilterSet BuildChromaAfcMeasurementFilters(
        FormatParameterSet parameters,
        double outputSampleRateHz)
    {
        if (outputSampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(outputSampleRateHz));
        }

        double nyquistHz = outputSampleRateHz / 2.0;
        double carrierHz = JsonDouble(parameters.RfParams, "color_under_carrier");
        double lineFrequencyHz = JsonDouble(parameters.SysParams, "FPS")
            * JsonDouble(parameters.SysParams, "frame_lines");
        double stopFrequencyHz = carrierHz + (24.0 * lineFrequencyHz);
        if (carrierHz <= 0.0 || stopFrequencyHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(
                nameof(parameters),
                "Chroma AFC measurement filters must fit inside the TBC output Nyquist range.");
        }

        (int order, double normalizedCutoff) = IirFilterDesign.ButterworthLowPassOrder(
            carrierHz / nyquistHz,
            stopFrequencyHz / nyquistHz,
            passRippleDb: 3.0,
            stopAttenuationDb: 30.0);
        order = Math.Min(order, 200);
        return new ChromaAfcMeasurementFilterSet(
            IirFilterDesign.ButterworthHighPass(order, normalizedCutoff),
            IirFilterDesign.ButterworthLowPass(order, normalizedCutoff));
    }

    internal static TransferFunction? BuildChromaAudioNotchFilter(FormatParameterSet parameters, double outputSampleRateHz)
    {
        if (outputSampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(outputSampleRateHz));
        }

        double notchHz = JsonDoubleOrDefault(parameters.RfParams, "chroma_audio_notch_freq", 0.0);
        if (notchHz <= 0.0)
        {
            return null;
        }

        double nyquistHz = outputSampleRateHz / 2.0;
        if (notchHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(parameters), "Chroma audio notch frequency must be inside the TBC output Nyquist range.");
        }

        return IirFilterDesign.Notch(notchHz / nyquistHz, q: 10.0);
    }

    internal static TransferFunction? BuildChromaVideoNotchFilter(DecodeFilterOptions filterOptions, double outputSampleRateHz)
    {
        if (outputSampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(outputSampleRateHz));
        }

        if (filterOptions.VideoNotchHz is not { } notchHz || notchHz <= 0.0)
        {
            return null;
        }

        double nyquistHz = outputSampleRateHz / 2.0;
        if (notchHz >= nyquistHz)
        {
            return null;
        }

        return IirFilterDesign.Notch(notchHz / nyquistHz, filterOptions.VideoNotchQ);
    }

    private static (double Low, double High)? GetFinalBandPassCutoffs(
        FormatParameterSet parameters,
        double outputSampleRateHz,
        bool colorUnderFormat)
    {
        if (outputSampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(outputSampleRateHz));
        }

        if (parameters.TapeFormat == "LD" || !FormatCatalog.IsColorUnder(parameters.TapeFormat))
        {
            return null;
        }

        if (!TryJsonDouble(parameters.SysParams, "fsc_mhz", out double fscMHz)
            || !TryJsonDouble(parameters.RfParams, "color_under_carrier", out double colorUnderHz))
        {
            return null;
        }

        double nyquistMHz = (fscMHz * 4.0) / 2.0;
        double colorUnderMHz = colorUnderHz / 1_000_000.0;
        double lowerMHz;
        double upperMHz;
        if (colorUnderFormat)
        {
            lowerMHz = fscMHz - (colorUnderMHz * 0.9);
            upperMHz = fscMHz + (colorUnderMHz * 0.75);
        }
        else
        {
            lowerMHz = fscMHz - 0.1;
            upperMHz = fscMHz + 0.1;
        }

        if (lowerMHz <= 0.0 || upperMHz <= lowerMHz || upperMHz >= nyquistMHz)
        {
            throw new ArgumentOutOfRangeException(nameof(parameters), "Final chroma band-pass frequencies must be inside the TBC output Nyquist range.");
        }

        return (lowerMHz / nyquistMHz, upperMHz / nyquistMHz);
    }

    private static (double LowCutHz, double HighCutHz, int Order) ReadAfcBandPassParameters(
        FormatParameterSet parameters)
    {
        double lowCutHz = JsonDoubleOrDefault(parameters.RfParams, "chroma_bpf_lower", 60_000.0);
        double highCutHz = JsonDouble(parameters.RfParams, "chroma_bpf_upper");
        int order = JsonInt(parameters.RfParams, "chroma_bpf_order", defaultValue: 4) ?? 4;
        return (lowCutHz, highCutHz, order);
    }

    private static (double Low, double High) NormalizeAfcBandPassCutoffs(
        double lowCutHz,
        double highCutHz,
        double decodeSampleRateHz)
    {
        if (decodeSampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(decodeSampleRateHz));
        }

        double nyquistHz = decodeSampleRateHz / 2.0;
        if (lowCutHz <= 0.0 || highCutHz <= lowCutHz || highCutHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(highCutHz), "Chroma AFC band-pass frequencies must be inside the decode Nyquist range.");
        }

        return (lowCutHz / nyquistHz, highCutHz / nyquistHz);
    }
}
