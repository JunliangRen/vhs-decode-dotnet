using System.Numerics;
using System.Text.Json;
using VHSDecode.Core.Formats;
using static VHSDecode.Core.Dsp.RfFilterParameters;
using static VHSDecode.Core.Dsp.RfFilterResponse;

namespace VHSDecode.Core.Dsp;

internal static class LaserDiscRfFilterBuilder
{
    internal static Complex[] BuildLaserDiscMtf(
        FormatParameterSet parameters,
        DecodeFilterOptions options,
        double targetMtf,
        double sampleRateHz,
        int blockLength)
    {
        if (!double.IsFinite(targetMtf))
        {
            throw new ArgumentOutOfRangeException(nameof(targetMtf));
        }

        if (sampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        if (blockLength <= 0 || blockLength % 2 != 0)
        {
            throw new ArgumentException("Block length must be a positive even value.", nameof(blockLength));
        }

        double mtfMultiplier = options.LdMtfLevel ?? 1.0;
        DecodeFilterOptions effectiveOptions = options with
        {
            LdMtfLevel = targetMtf * mtfMultiplier
        };
        return BuildLdMtf(
            parameters.RfParams,
            parameters.TapeFormat == "LD",
            effectiveOptions,
            sampleRateHz / 2.0,
            blockLength);
    }

    internal static Complex[] BuildLdMtf(
        JsonElement rfParams,
        bool useLaserDiscMtf,
        DecodeFilterOptions options,
        double nyquistHz,
        int blockLength)
    {
        if (!useLaserDiscMtf || options.LdMtfLevel is not { } mtfLevel)
        {
            return Ones(blockLength);
        }

        double effectiveLevel = (mtfLevel + options.LdMtfOffset) * JsonDoubleOrDefault(rfParams, "MTF_basemult", 1.0);
        if (effectiveLevel == 0.0)
        {
            return Ones(blockLength);
        }

        double poleDistance = JsonDouble(rfParams, "MTF_poledist");
        double poleFrequency = JsonDouble(rfParams, "MTF_freq") * 1_000_000.0;
        if (poleDistance <= 0.0 || poleDistance >= 1.0 || poleFrequency <= 0.0 || poleFrequency >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "LD MTF parameters must describe stable poles inside the Nyquist range.");
        }

        Complex lowPole = Complex.FromPolarCoordinates(poleDistance, Math.PI * (poleFrequency / nyquistHz));
        Complex highPole = Complex.FromPolarCoordinates(poleDistance, Math.PI * (2.0 - (poleFrequency / nyquistHz)));
        double a1 = -(lowPole + highPole).Real;
        double a2 = (lowPole * highPole).Real;
        Complex[] response = IirFilterDesign.FrequencyResponse(
            new TransferFunction([1.0], [1.0, a1, a2]),
            blockLength);

        if (effectiveLevel != 1.0)
        {
            for (int i = 0; i < response.Length; i++)
            {
                response[i] = NumpyComplexMath.Pow(response[i], effectiveLevel);
            }
        }

        return response;
    }

    internal static Complex[]? BuildLdEfm(bool enabled, double sampleRateHz, double nyquistHz, int blockLength)
    {
        if (!enabled)
        {
            return null;
        }

        double[] controlFrequencies =
        [
            0.0,
            190_000.0,
            380_000.0,
            570_000.0,
            760_000.0,
            950_000.0,
            1_140_000.0,
            1_330_000.0,
            1_520_000.0,
            1_710_000.0,
            1_900_000.0
        ];
        double[] amplitudes = [0.0, 0.215, 0.41, 0.73, 0.98, 1.03, 0.99, 0.81, 0.59, 0.42, 0.0];
        double[] phases = [0.0, -0.92, -1.03, -1.11, -1.2, -1.2, -1.2, -1.2, -1.05, -0.95, -0.8];
        for (int i = 0; i < phases.Length; i++)
        {
            phases[i] *= 1.25;
        }

        var amplitudeSpline = new ScipyCubicNotAKnotInterpolator(controlFrequencies, amplitudes);
        var phaseSpline = new ScipyCubicNotAKnotInterpolator(controlFrequencies, phases);

        Complex[] output = new Complex[blockLength];
        double freqPerBin = sampleRateHz / blockLength;
        int nonzeroBins = Math.Min((int)(controlFrequencies[^1] / freqPerBin) + 1, (blockLength / 2) + 1);
        double[] bandPass = FrequencyDomainFilter.BandPassSuperGaussianHalf(
            lowFrequency: 20_000.0,
            highFrequency: 1_600_000.0,
            order: 60,
            nyquistHz,
            blockLength);
        for (int i = 0; i < nonzeroBins; i++)
        {
            double frequency = i * freqPerBin;
            double amplitude = amplitudeSpline.Evaluate(frequency);
            double phase = phaseSpline.Evaluate(frequency);
            output[i] = 8.0 * bandPass[i] * Complex.FromPolarCoordinates(amplitude, -phase);
        }

        return output;
    }

    internal static Complex[]? BuildLdAc3(FormatParameterSet parameters, double nyquistHz, int blockLength)
    {
        if (parameters.TapeFormat != "LD" || !JsonBool(parameters.SysParams, "AC3", defaultValue: false))
        {
            return null;
        }

        double ac3Carrier = JsonDouble(parameters.SysParams, "audio_rfreq_AC3");
        double passWidth = 288_000.0 * 0.5;
        Complex[] fixedPass = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthBandPass(
                order: 3,
                (2_880_000.0 - 500_000.0) / nyquistHz,
                (2_880_000.0 + 500_000.0) / nyquistHz),
            blockLength);
        Complex[] carrierPass = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthBandPass(
                order: 3,
                (ac3Carrier - passWidth) / nyquistHz,
                (ac3Carrier + passWidth) / nyquistHz),
            blockLength);
        return Multiply(fixedPass, carrierPass);
    }

    internal static LaserDiscAnalogAudioFilterSet? BuildLdAnalogAudio(
        FormatParameterSet parameters,
        DecodeFilterOptions options,
        double sampleRateHz,
        double nyquistHz,
        int blockLength)
    {
        if (parameters.TapeFormat != "LD" || !options.LdDecodeAnalogAudio)
        {
            return null;
        }

        double filterWidthHz = options.LdAudioFilterWidthHz
            ?? JsonDouble(parameters.RfParams, "audio_filterwidth");
        int filterOrder = JsonInt(parameters.RfParams, "audio_filterorder") ?? 512;
        double leftCarrier = JsonDouble(parameters.SysParams, "audio_lfreq");
        double rightCarrier = JsonDouble(parameters.SysParams, "audio_rfreq");

        LaserDiscAnalogAudioChannelFilter left = BuildLdAnalogAudioChannel(
            leftCarrier,
            filterWidthHz,
            filterOrder,
            sampleRateHz,
            nyquistHz,
            blockLength);
        LaserDiscAnalogAudioChannelFilter right = BuildLdAnalogAudioChannel(
            rightCarrier,
            filterWidthHz,
            filterOrder,
            sampleRateHz,
            nyquistHz,
            blockLength);
        int decimation = blockLength / left.BinCount;
        return new LaserDiscAnalogAudioFilterSet(left, right, decimation);
    }

    private static LaserDiscAnalogAudioChannelFilter BuildLdAnalogAudioChannel(
        double centerFrequencyHz,
        double filterWidthHz,
        int filterOrder,
        double sampleRateHz,
        double nyquistHz,
        int blockLength)
    {
        (int lowBin, int binCount, double sliceSampleRateHz) = DetermineFftSlice(
            centerFrequencyHz,
            minBandwidthHz: 200_000.0,
            sampleRateHz,
            blockLength);
        double lowFrequencyHz = sampleRateHz * lowBin / blockLength;
        double[] taps = HammingFirDesign.FirWinBandPass(
            filterOrder,
            (centerFrequencyHz - filterWidthHz) / nyquistHz,
            (centerFrequencyHz + filterWidthHz) / nyquistHz);
        Complex[] fullResponse = IirFilterDesign.FrequencyResponse(new TransferFunction(taps, [1.0]), blockLength);
        Complex[] stage1 = RfSpectrumSlice.Slice(fullResponse, lowBin, binCount, blockLength);
        double[] hilbert = PortedMath.BuildHilbertMultiplier(binCount);
        for (int i = 0; i < stage1.Length; i++)
        {
            stage1[i] *= hilbert[i];
        }

        Complex[] stage2 = BuildLdAnalogAudioStage2Filter(sliceSampleRateHz, blockLength);
        return new LaserDiscAnalogAudioChannelFilter(
            lowBin,
            binCount,
            sliceSampleRateHz,
            lowFrequencyHz,
            centerFrequencyHz,
            stage1,
            stage2);
    }

    private static Complex[] BuildLdAnalogAudioStage2Filter(double sliceSampleRateHz, int blockLength)
    {
        double nyquistHz = sliceSampleRateHz / 2.0;
        (int order, double normalizedCutoff) = IirFilterDesign.ButterworthLowPassOrder(
            normalizedPassFrequency: 20_000.0 / nyquistHz,
            normalizedStopFrequency: 24_000.0 / nyquistHz,
            passRippleDb: 1.0,
            stopAttenuationDb: 9.0);
        TransferFunction lowPassTransfer = IirFilterDesign.ButterworthLowPassTransferFunction(
            order,
            normalizedCutoff);
        Complex[] lowPass = IirFilterDesign.FrequencyResponse(lowPassTransfer, blockLength);
        TransferFunction deemphasisTransfer = IirFilterDesign.EmphasisIir(
            5.3e-6,
            75e-6,
            sliceSampleRateHz);
        Complex[] deemphasis = IirFilterDesign.FrequencyResponse(
            deemphasisTransfer,
            blockLength);
        return Multiply(lowPass, deemphasis);
    }

    private static (int LowBin, int BinCount, double SliceSampleRateHz) DetermineFftSlice(
        double centerFrequencyHz,
        double minBandwidthHz,
        double sampleRateHz,
        int blockLength)
    {
        double binWidth = sampleRateHz / blockLength;
        int centerBin = RoundToEven(centerFrequencyHz / binWidth);
        int bandwidthBins = Math.Max(1, RoundToEven(minBandwidthHz / binWidth));
        int binCount = 2 * NextPowerOfTwo(bandwidthBins * 2);
        int lowBin = centerBin - (binCount / 4);
        if (lowBin < 0 || lowBin + (binCount / 2) >= blockLength)
        {
            throw new ArgumentOutOfRangeException(nameof(centerFrequencyHz), "LD analog audio FFT slice is outside the RF block spectrum.");
        }

        return (lowBin, binCount, binWidth * binCount);
    }

    private static int RoundToEven(double value)
    {
        return (int)Math.Round(value, MidpointRounding.ToEven);
    }

    private static int NextPowerOfTwo(int value)
    {
        if (value <= 1)
        {
            return 1;
        }

        int output = 1;
        while (output < value)
        {
            output <<= 1;
        }

        return output;
    }
}
