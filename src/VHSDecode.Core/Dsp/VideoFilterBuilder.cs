using System.Numerics;
using System.Text.Json;
using VHSDecode.Core.Formats;
using static VHSDecode.Core.Dsp.RfFilterParameters;
using static VHSDecode.Core.Dsp.RfFilterResponse;

namespace VHSDecode.Core.Dsp;

internal static class VideoFilterBuilder
{
    internal static Complex[] BuildVideoLowPass(
        JsonElement rfParams,
        DecodeFilterOptions options,
        double nyquistHz,
        int blockLength,
        bool zeroPhaseMagnitude)
    {
        double corner = JsonDouble(rfParams, "video_lpf_freq");
        int order = JsonInt(rfParams, "video_lpf_order", defaultValue: 1) ?? 1;

        Complex[] response;
        if (JsonBool(rfParams, "video_lpf_supergauss", defaultValue: false))
        {
            double[] half = FrequencyDomainFilter.LowPassSuperGaussianHalf(
                corner,
                order,
                nyquistHz,
                blockLength);
            response = FrequencyDomainFilter.MirrorHalfToFull(half)
                .Select(value => new Complex(value, 0.0))
                .ToArray();
        }
        else
        {
            response = zeroPhaseMagnitude && (order & 1) == 0
                ? IirFilterDesign.FrequencyResponse(
                    IirFilterDesign.ButterworthLowPassScipySos(order, corner / nyquistHz),
                    blockLength)
                : IirFilterDesign.FrequencyResponse(
                    IirFilterDesign.ButterworthLowPassTransferFunction(order, corner / nyquistHz),
                    blockLength);
            if (zeroPhaseMagnitude)
            {
                for (int i = 0; i < response.Length; i++)
                {
                    response[i] = new Complex(NumpyComplexMagnitude(response[i]), 0.0);
                }
            }
        }

        ApplyLdNtscColorNotchIfPresent(response, options, corner, nyquistHz, blockLength);
        return response;
    }

    internal static Complex[] BuildVideo(
        string system,
        JsonElement rfParams,
        bool useLaserDiscGroupDelayEqualizer,
        Complex[] videoLowPass,
        double sampleRateHz,
        int blockLength,
        DecodeFilterOptions options)
    {
        Complex[] video = videoLowPass.ToArray();
        ApplyVideoDeemphasis(video, rfParams, sampleRateHz, blockLength, useConfiguredStrength: true);

        if (useLaserDiscGroupDelayEqualizer && options.LdVideoGroupDelayEqualizer)
        {
            Complex[] groupDelayEqualizer = BuildLdGroupDelayEqualizer(
                system,
                rfParams,
                videoLowPass,
                sampleRateHz,
                blockLength);
            for (int i = 0; i < video.Length; i++)
            {
                video[i] = NumpyVectorComplexMultiply(video[i], groupDelayEqualizer[i]);
            }
        }

        RfCustomFilterResponse.ApplyCustomVideoFilters(video, rfParams, sampleRateHz, blockLength, options.UseCurrentVhsFilters);
        return video;
    }

    internal static Complex[] BuildVideoReference(
        JsonElement rfParams,
        Complex[] videoLowPass,
        double sampleRateHz,
        int blockLength)
    {
        Complex[] video = videoLowPass.ToArray();
        ApplyVideoDeemphasis(video, rfParams, sampleRateHz, blockLength, useConfiguredStrength: false);
        return video;
    }

    internal static Complex[] BuildVideoLowPass05(Complex[] video, double nyquistHz, int blockLength)
    {
        if (500_000.0 >= nyquistHz)
        {
            return video.ToArray();
        }

        Complex[] halfMegahertzLowPass = IirFilterDesign.FrequencyResponse(
            new TransferFunction(
                HammingFirDesign.FirWinLowPass(
                    numTaps: 65,
                    normalizedCutoff: 0.5 / (nyquistHz / 1_000_000.0)),
                [1.0]),
            blockLength);
        return Multiply(video, halfMegahertzLowPass);
    }

    internal static Complex[]? BuildLdVideoBurst(
        FormatParameterSet parameters,
        Complex[] videoReference,
        double nyquistHz,
        int blockLength)
    {
        if (parameters.TapeFormat != "LD")
        {
            return null;
        }

        double fscMhz = JsonDouble(parameters.SysParams, "fsc_mhz");
        Complex[] burst = BuildFirBandPassResponse(
            fscMhz,
            halfWidth: 0.2,
            numTaps: 81,
            nyquist: nyquistHz / 1_000_000.0,
            blockLength);
        return Multiply(videoReference, burst);
    }

    internal static Complex[]? BuildCvbsVideoBurst(
        FormatParameterSet parameters,
        double nyquistHz,
        int blockLength)
    {
        if (parameters.TapeFormat != "CVBS")
        {
            return null;
        }

        double fscMhz = JsonDouble(parameters.SysParams, "fsc_mhz");
        return BuildFirBandPassResponse(
            fscMhz,
            halfWidth: 0.2,
            numTaps: 81,
            nyquist: nyquistHz / 1_000_000.0,
            blockLength);
    }

    internal static Complex[]? BuildLdVideoPilot(
        FormatParameterSet parameters,
        Complex[] videoReference,
        double nyquistHz,
        int blockLength)
    {
        if (parameters.TapeFormat != "LD" || FormatCatalog.ParentSystem(parameters.System) != "PAL")
        {
            return null;
        }

        double pilotMhz = JsonDouble(parameters.SysParams, "pilot_mhz");
        double nyquistMhz = nyquistHz / 1_000_000.0;
        Complex[] pilot = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthBandPass(
                order: 1,
                normalizedLowCutoff: (pilotMhz - 0.1) / nyquistMhz,
                normalizedHighCutoff: (pilotMhz + 0.1) / nyquistMhz),
            blockLength);
        return Multiply(videoReference, pilot);
    }

    private static void ApplyVideoDeemphasis(
        Complex[] video,
        JsonElement rfParams,
        double sampleRateHz,
        int blockLength,
        bool useConfiguredStrength)
    {
        if (rfParams.TryGetProperty("deemph_gain", out JsonElement gainElement)
            && gainElement.ValueKind != JsonValueKind.Null
            && rfParams.TryGetProperty("deemph_mid", out JsonElement midpointElement)
            && midpointElement.ValueKind != JsonValueKind.Null)
        {
            double q = JsonDoubleOrDefault(rfParams, "deemph_q", 0.5);
            Complex[] deemphasis = IirFilterDesign.FrequencyResponse(
                IirFilterDesign.VideoDeEmphasisShelf(
                    sampleRateHz,
                    gainElement.GetDouble(),
                    midpointElement.GetDouble(),
                    q),
                blockLength);

            for (int i = 0; i < video.Length; i++)
            {
                video[i] = NumpyVectorComplexMultiply(video[i], deemphasis[i]);
            }
        }
        else if (rfParams.TryGetProperty("video_deemp", out JsonElement timeConstantsElement)
            && timeConstantsElement.ValueKind == JsonValueKind.Array
            && timeConstantsElement.GetArrayLength() >= 2)
        {
            Complex[] deemphasis = IirFilterDesign.FrequencyResponse(
                IirFilterDesign.EmphasisIir(
                    timeConstantsElement[0].GetDouble(),
                    timeConstantsElement[1].GetDouble(),
                    sampleRateHz),
                blockLength);
            double strength = useConfiguredStrength
                ? JsonDoubleOrDefault(rfParams, "video_deemp_strength", 1.0)
                : 1.0;

            for (int i = 0; i < video.Length; i++)
            {
                Complex factor = strength == 1.0
                    ? deemphasis[i]
                    : NumpyComplexMath.Pow(deemphasis[i], strength);
                video[i] = NumpyVectorComplexMultiply(video[i], factor);
            }
        }
    }

    private static Complex[] BuildLdGroupDelayEqualizer(
        string system,
        JsonElement rfParams,
        Complex[] videoLowPass,
        double sampleRateHz,
        int blockLength)
    {
        double[] frequencies;
        double[] targetDelays;
        if (FormatCatalog.ParentSystem(system) == "PAL")
        {
            frequencies = [0.0, 0.5e6, 2.0e6, 3.0e6, 4.0e6, 4.4336e6, 4.8e6, 5.5e6];
            targetDelays = [0.0, 0.0, 10e-9, 35e-9, 85e-9, 135e-9, 200e-9, 200e-9];
        }
        else
        {
            frequencies = [0.0, 0.5e6, 2.0e6, 3.0e6, 3.58e6, 4.0e6, 4.2e6, 4.8e6];
            targetDelays = [0.0, 0.0, 15e-9, 45e-9, 80e-9, 135e-9, 200e-9, 200e-9];
        }

        var binFrequencies = new double[blockLength];
        for (int i = 0; i < binFrequencies.Length; i++)
        {
            binFrequencies[i] = i <= blockLength / 2
                ? i * sampleRateHz / blockLength
                : (blockLength - i) * sampleRateHz / blockLength;
        }

        double[] target = InterpolatePiecewiseLinear(frequencies, targetDelays, binFrequencies);
        double[] phase = PortedMath.UnwrapAngles(videoLowPass.Select(value => value.Phase).ToArray());
        var lpfGroupDelay = new double[blockLength];
        double binWidthHz = sampleRateHz / blockLength;
        for (int i = 0; i < blockLength; i++)
        {
            double derivative;
            if (i == 0)
            {
                derivative = phase[1] - phase[0];
            }
            else if (i == blockLength - 1)
            {
                derivative = phase[^1] - phase[^2];
            }
            else
            {
                derivative = (phase[i + 1] - phase[i - 1]) / 2.0;
            }

            lpfGroupDelay[i] = -derivative / (Math.Tau * binWidthHz);
        }

        int half = blockLength / 2;
        int halfMegahertzBin = 0;
        double bestDistance = double.PositiveInfinity;
        for (int i = 0; i < binFrequencies.Length; i++)
        {
            double distance = Math.Abs(binFrequencies[i] - 500_000.0);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                halfMegahertzBin = i;
            }
        }

        double lpfFrequency = JsonDouble(rfParams, "video_lpf_freq");
        double taperStart = lpfFrequency + 300_000.0;
        double taperEnd = lpfFrequency + 1_300_000.0;
        var equalizer = new Complex[blockLength];
        double cumulative = 0.0;
        for (int i = 0; i <= half; i++)
        {
            double residual = target[i] - (lpfGroupDelay[i] - lpfGroupDelay[halfMegahertzBin]);
            double taper = Math.Clamp((taperEnd - binFrequencies[i]) / (taperEnd - taperStart), 0.0, 1.0);
            residual *= taper;
            if (binFrequencies[i] < 400_000.0)
            {
                residual = 0.0;
            }

            cumulative += residual;
            double phaseRadians = -Math.Tau * cumulative * binWidthHz;
            equalizer[i] = Complex.FromPolarCoordinates(1.0, phaseRadians);
        }

        for (int i = 1; i < half; i++)
        {
            equalizer[blockLength - i] = Complex.Conjugate(equalizer[i]);
        }

        equalizer[0] = Complex.One;
        equalizer[half] = Complex.One;
        return equalizer;
    }

    private static Complex[] BuildFirBandPassResponse(
        double centerFrequency,
        double halfWidth,
        int numTaps,
        double nyquist,
        int blockLength)
    {
        if (centerFrequency - halfWidth <= 0.0 || centerFrequency + halfWidth >= nyquist)
        {
            throw new ArgumentOutOfRangeException(nameof(centerFrequency), "Band-pass frequencies must be inside the Nyquist range.");
        }

        double[] taps = HammingFirDesign.FirWinBandPass(
            numTaps,
            (centerFrequency - halfWidth) / nyquist,
            (centerFrequency + halfWidth) / nyquist);
        return IirFilterDesign.FrequencyResponse(new TransferFunction(taps, [1.0]), blockLength);
    }

    private static double[] InterpolatePiecewiseLinear(
        ReadOnlySpan<double> x,
        ReadOnlySpan<double> y,
        ReadOnlySpan<double> values)
    {
        if (x.Length != y.Length || x.Length < 2)
        {
            throw new ArgumentException("Linear interpolation requires matching x/y arrays.");
        }

        var output = new double[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            double value = values[i];
            if (value <= x[0])
            {
                output[i] = y[0];
                continue;
            }

            if (value >= x[^1])
            {
                output[i] = y[^1];
                continue;
            }

            int high = 1;
            while (high < x.Length - 1 && x[high] < value)
            {
                high++;
            }

            int low = high - 1;
            double fraction = (value - x[low]) / (x[high] - x[low]);
            output[i] = y[low] + ((y[high] - y[low]) * fraction);
        }

        return output;
    }

    private static void ApplyLdNtscColorNotchIfPresent(
        Complex[] target,
        DecodeFilterOptions options,
        double videoLowPassHz,
        double nyquistHz,
        int blockLength)
    {
        if (!options.LdNtscColorNotch)
        {
            return;
        }

        const double highCutHz = 5_000_000.0;
        if (videoLowPassHz <= 0.0 || videoLowPassHz >= highCutHz || highCutHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "LD NTSC color notch requires a valid band between video_lpf_freq and 5 MHz.");
        }

        Complex[] colorNotch = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthBandStop(order: 3, videoLowPassHz / nyquistHz, highCutHz / nyquistHz),
            blockLength);

        for (int i = 0; i < target.Length; i++)
        {
            target[i] *= colorNotch[i];
        }
    }
}
