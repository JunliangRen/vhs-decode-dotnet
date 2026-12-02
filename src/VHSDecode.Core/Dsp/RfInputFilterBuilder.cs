using System.Numerics;
using System.Text.Json;
using VHSDecode.Core.Formats;
using static VHSDecode.Core.Dsp.RfFilterParameters;
using static VHSDecode.Core.Dsp.RfFilterResponse;

namespace VHSDecode.Core.Dsp;

internal static class RfInputFilterBuilder
{
    private const double RfDropoutHighPassHz = 10_000_000.0;

    internal static Complex[] BuildRfHighPass(double nyquistHz, int blockLength)
    {
        if (RfDropoutHighPassHz >= nyquistHz)
        {
            return Ones(blockLength);
        }

        return IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthHighPass(
                order: 1,
                normalizedCutoff: RfDropoutHighPassHz / nyquistHz),
            blockLength);
    }

    internal static Complex[] BuildRfVideo(
        JsonElement sysParams,
        JsonElement rfParams,
        bool useLaserDiscSplitSkirts,
        bool applyUserRfNotch,
        DecodeFilterOptions options,
        double nyquistHz,
        int blockLength)
    {
        double low = JsonDouble(rfParams, "video_bpf_low");
        double high = JsonDouble(rfParams, "video_bpf_high");

        Complex[] output;
        if (JsonBool(rfParams, "video_bpf_supergauss", defaultValue: false))
        {
            double[] half = FrequencyDomainFilter.BandPassSuperGaussianHalf(
                low,
                high,
                JsonInt(rfParams, "video_bpf_order", defaultValue: 1) ?? 1,
                nyquistHz,
                blockLength);
            output = FrequencyDomainFilter.MirrorHalfToFull(half)
                .Select(value => new Complex(value, 0.0))
                .ToArray();
        }
        else
        {
            int lowOrder = JsonInt(rfParams, "video_bpf_low_order", defaultValue: -1) ?? -1;
            int highOrder = JsonInt(rfParams, "video_bpf_high_order", defaultValue: -1) ?? -1;
            int? order = JsonInt(rfParams, "video_bpf_order");
            if (!useLaserDiscSplitSkirts)
            {
                if (order is > 0)
                {
                    output = IirFilterDesign.FrequencyResponse(
                        IirFilterDesign.ButterworthBandPass(
                            order.Value,
                            low / nyquistHz,
                            high / nyquistHz),
                        blockLength);
                }
                else
                {
                    output = Ones(blockLength);
                }
            }
            else if (lowOrder > 0 && highOrder > 0)
            {
                Complex[] highPass = IirFilterDesign.FrequencyResponse(
                    IirFilterDesign.ButterworthHighPassTransferFunction(lowOrder, low / nyquistHz),
                    blockLength);
                Complex[] lowPass = IirFilterDesign.FrequencyResponse(
                    IirFilterDesign.ButterworthLowPassTransferFunction(highOrder, high / nyquistHz),
                    blockLength);
                output = Multiply(highPass, lowPass);
            }
            else if (order is > 0)
            {
                output = IirFilterDesign.FrequencyResponse(
                    IirFilterDesign.ButterworthBandPass(
                        order.Value,
                        low / nyquistHz,
                        high / nyquistHz),
                    blockLength);
            }
            else
            {
                output = Ones(blockLength);
            }
        }

        if (!useLaserDiscSplitSkirts)
        {
            for (int i = 0; i < output.Length; i++)
            {
                output[i] = new Complex(NumpyComplexMagnitude(output[i]), 0.0);
            }
        }

        MultiplyIfPresent(output, LowPassExtra(rfParams, nyquistHz, blockLength));
        MultiplyIfPresent(output, HighPassExtra(rfParams, nyquistHz, blockLength));
        ApplyPeakingIfPresent(output, rfParams, nyquistHz, blockLength);
        ApplyFmAudioNotchIfPresent(output, rfParams, options, nyquistHz, blockLength);
        ApplyLdNtscAnalogAudioNotchIfPresent(output, sysParams, rfParams, options, nyquistHz, blockLength);
        ApplyRampIfPresent(output, rfParams, nyquistHz, blockLength);
        if (applyUserRfNotch)
        {
            ApplyRfInputNotchIfPresent(output, options, nyquistHz, blockLength);
        }

        if (!useLaserDiscSplitSkirts)
        {
            for (int i = 0; i < output.Length; i++)
            {
                output[i] = new Complex(NumpyComplexMagnitude(output[i]), 0.0);
            }
        }

        return output;
    }

    internal static SosSection[]? BuildVhsEnvelopeSos(
        FormatParameterSet parameters,
        double nyquistHz)
    {
        if (parameters.TapeFormat is "LD" or "CVBS")
        {
            return null;
        }

        const double cutoffHz = 700_000.0;
        if (cutoffHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(
                nameof(parameters),
                "VHS envelope low-pass frequency must be below Nyquist.");
        }

        return IirFilterDesign.ButterworthLowPass(order: 1, cutoffHz / nyquistHz);
    }

    internal static SosSection[]? BuildVhsRfTopSos(
        FormatParameterSet parameters,
        double nyquistHz)
    {
        if (parameters.TapeFormat is "LD" or "CVBS"
            || !TryJsonDouble(parameters.RfParams, "boost_bpf_low", out double lowHz)
            || !TryJsonDouble(parameters.RfParams, "boost_bpf_high", out double highHz))
        {
            return null;
        }

        if (lowHz <= 0.0 || highHz <= lowHz || highHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(
                nameof(parameters),
                "VHS RF boost band-pass frequencies must be inside the Nyquist range.");
        }

        return IirFilterDesign.ButterworthBandPassSos(
            order: 1,
            lowHz / nyquistHz,
            highHz / nyquistHz);
    }

    internal static double[] BuildFmAudioNotchMagnitude(
        double leftFrequencyHz,
        double rightFrequencyHz,
        double q,
        double nyquistHz,
        int blockLength)
    {
        Complex[] left = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.Notch(leftFrequencyHz / nyquistHz, q),
            blockLength);
        Complex[] right = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.Notch(rightFrequencyHz / nyquistHz, q),
            blockLength);
        Complex[] combined = Multiply(left, right);
        var magnitude = new double[combined.Length];
        for (int i = 0; i < magnitude.Length; i++)
        {
            magnitude[i] = NumpyComplexMagnitude(combined[i]);
        }

        return magnitude;
    }

    private static void ApplyRfInputNotchIfPresent(Complex[] target, DecodeFilterOptions options, double nyquistHz, int blockLength)
    {
        if (options.VideoNotchHz is not { } notchHz)
        {
            return;
        }

        if (notchHz <= 0.0 || notchHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Video notch frequency must be between 0 Hz and Nyquist.");
        }

        Complex[] notch = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.Notch(notchHz / nyquistHz, options.VideoNotchQ),
            blockLength);

        for (int i = 0; i < target.Length; i++)
        {
            target[i] *= notch[i].Magnitude;
        }
    }

    private static Complex[]? LowPassExtra(JsonElement rfParams, double nyquistHz, int blockLength)
    {
        if (!rfParams.TryGetProperty("video_lpf_extra", out JsonElement cornerElement)
            || cornerElement.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        int order = JsonInt(rfParams, "video_lpf_extra_order", defaultValue: 1) ?? 1;
        return IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthLowPassScipySos(order, cornerElement.GetDouble() / nyquistHz),
            blockLength);
    }

    private static Complex[]? HighPassExtra(JsonElement rfParams, double nyquistHz, int blockLength)
    {
        if (!rfParams.TryGetProperty("video_hpf_extra", out JsonElement cornerElement)
            || cornerElement.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        int order = JsonInt(rfParams, "video_hpf_extra_order", defaultValue: 1) ?? 1;
        return IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthHighPassScipySos(order, cornerElement.GetDouble() / nyquistHz),
            blockLength);
    }

    private static void ApplyPeakingIfPresent(Complex[] target, JsonElement rfParams, double nyquistHz, int blockLength)
    {
        if (!rfParams.TryGetProperty("video_rf_peak_freq", out JsonElement frequencyElement)
            || frequencyElement.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        double frequency = frequencyElement.GetDouble();
        if (frequency <= 0)
        {
            return;
        }

        double gain = JsonDoubleOrDefault(rfParams, "video_rf_peak_gain", 3.0);
        double bandwidth = JsonDoubleOrDefault(rfParams, "video_rf_peak_bandwidth", 2_500_000.0) / nyquistHz;
        Complex[] peaking = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.PeakingConstantQ(frequency / nyquistHz, gain, bandwidth),
            blockLength);

        for (int i = 0; i < target.Length; i++)
        {
            target[i] *= NumpyComplexMagnitude(peaking[i]);
        }
    }

    private static void ApplyFmAudioNotchIfPresent(
        Complex[] target,
        JsonElement rfParams,
        DecodeFilterOptions options,
        double nyquistHz,
        int blockLength)
    {
        if (Math.Truncate(options.FmAudioNotchQ) <= 0.0)
        {
            return;
        }

        if (!TryJsonDouble(rfParams, "fm_audio_channel_0_freq", out double leftFrequency)
            || !TryJsonDouble(rfParams, "fm_audio_channel_1_freq", out double rightFrequency))
        {
            return;
        }

        double[] magnitude = BuildFmAudioNotchMagnitude(
            leftFrequency,
            rightFrequency,
            options.FmAudioNotchQ,
            nyquistHz,
            blockLength);
        for (int i = 0; i < target.Length; i++)
        {
            target[i] *= magnitude[i];
        }
    }

    private static void ApplyLdNtscAnalogAudioNotchIfPresent(
        Complex[] target,
        JsonElement sysParams,
        JsonElement rfParams,
        DecodeFilterOptions options,
        double nyquistHz,
        int blockLength)
    {
        if (!options.LdNtscAnalogAudioNotch
            || !TryJsonDouble(sysParams, "audio_lfreq", out double leftFrequency)
            || !TryJsonDouble(sysParams, "audio_rfreq", out double rightFrequency))
        {
            return;
        }

        int order = JsonInt(rfParams, "audio_notchorder", defaultValue: 2) ?? 2;
        double width = JsonDoubleOrDefault(rfParams, "audio_notchwidth", 200_000.0);
        Complex[] leftNotch = BuildBandStopResponse(
            leftFrequency,
            width,
            order,
            nyquistHz,
            blockLength);
        Complex[] rightNotch = BuildBandStopResponse(
            rightFrequency,
            width,
            order,
            nyquistHz,
            blockLength);
        for (int i = 0; i < target.Length; i++)
        {
            target[i] *= leftNotch[i] * rightNotch[i];
        }
    }

    private static Complex[] BuildBandStopResponse(
        double centerFrequencyHz,
        double widthHz,
        int order,
        double nyquistHz,
        int blockLength)
    {
        double low = centerFrequencyHz - widthHz;
        double high = centerFrequencyHz + widthHz;
        if (low <= 0.0 || high >= nyquistHz || low >= high)
        {
            throw new ArgumentOutOfRangeException(nameof(centerFrequencyHz), "Band-stop notch frequencies must be between 0 Hz and Nyquist.");
        }

        return IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthBandStop(order, low / nyquistHz, high / nyquistHz),
            blockLength);
    }

    private static void MultiplyIfPresent(Complex[] target, Complex[]? response)
    {
        if (response is null)
        {
            return;
        }

        if (target.Length != response.Length)
        {
            throw new ArgumentException("Filter response lengths must match.");
        }

        for (int i = 0; i < target.Length; i++)
        {
            target[i] *= NumpyComplexMagnitude(response[i]);
        }
    }

    private static void ApplyRampIfPresent(Complex[] target, JsonElement rfParams, double nyquistHz, int blockLength)
    {
        if (!rfParams.TryGetProperty("boost_rf_linear_0", out JsonElement boostStartElement)
            || boostStartElement.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        double start = JsonDoubleOrDefault(rfParams, "start_rf_linear", 0.0);
        double boostStart = boostStartElement.GetDouble();
        double boostMax = JsonDoubleOrDefault(rfParams, "boost_rf_linear_20", 1.0);
        double[] ramp = FrequencyDomainFilter.RampFilter(start, boostStart, boostMax, nyquistHz, blockLength);
        bool doubleRamp = JsonBool(rfParams, "boost_rf_linear_double", defaultValue: false);

        for (int i = 0; i < target.Length; i++)
        {
            target[i] *= ramp[i];
            if (doubleRamp)
            {
                target[i] *= ramp[i];
            }
        }
    }
}
