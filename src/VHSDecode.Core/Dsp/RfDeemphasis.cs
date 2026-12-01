using System.Numerics;
using static VHSDecode.Core.Dsp.RfDeemphasisFilterPlans;
using static VHSDecode.Core.Dsp.RfSpectrumFilter;

namespace VHSDecode.Core.Dsp;

internal sealed class RfDeemphasis(double sampleRateHz)
{
    private readonly RfDeemphasisFilterPlans _plans = new(sampleRateHz);

    internal int NonlinearDeemphasisFilterPlanBuildCount => _plans.NonlinearDeemphasisFilterPlanBuildCount;

    internal int SubDeemphasisFilterPlanBuildCount => _plans.SubDeemphasisFilterPlanBuildCount;

    internal void ApplyNonlinearDeemphasisIfPresent(
        double[] video,
        ReadOnlySpan<Complex> videoSpectrum,
        NonlinearDeemphasisOptions? options,
        bool useVhsRealFft)
    {
        if (options is null)
        {
            return;
        }

        if (useVhsRealFft)
        {
            if (videoSpectrum.Length != (video.Length / 2) + 1)
            {
                throw new ArgumentException(
                    "Video half-spectrum length does not match video length.",
                    nameof(videoSpectrum));
            }

            ReadOnlySpan<Complex> highPass = _plans.GetNonlinearDeemphasisFilter(video.Length, options);
            ApplyNonlinearDeemphasisRealCore(video, videoSpectrum, options, highPass, video);
        }
        else
        {
            if (video.Length != videoSpectrum.Length)
            {
                throw new ArgumentException(
                    "Video spectrum length must match video length.",
                    nameof(videoSpectrum));
            }

            ReadOnlySpan<Complex> highPass = _plans.GetNonlinearDeemphasisFilter(video.Length, options);
            ApplyNonlinearDeemphasisCore(video, videoSpectrum, options, highPass, video);
        }
    }

    internal void ApplySubDeemphasisIfPresent(
        double[] video,
        ReadOnlySpan<Complex> videoSpectrum,
        SubDeemphasisOptions? options,
        bool useVhsRealFft,
        VhsRealFftWorkspace? workspace)
    {
        if (options is null)
        {
            return;
        }

        if (useVhsRealFft)
        {
            if (videoSpectrum.Length != (video.Length / 2) + 1)
            {
                throw new ArgumentException(
                    "Video half-spectrum length does not match video length.",
                    nameof(videoSpectrum));
            }

            ValidateSubDeemphasisOptions(options);
            ReadOnlySpan<Complex> highPass = _plans.GetSubDeemphasisFilter(video.Length, options);
            ApplySubDeemphasisRealCore(
                video,
                videoSpectrum,
                sampleRateHz,
                options,
                highPass,
                video,
                workspace ?? throw new InvalidOperationException("VHS real FFT workspace is unavailable."));
        }
        else
        {
            if (video.Length != videoSpectrum.Length)
            {
                throw new ArgumentException(
                    "Video spectrum length must match video length.",
                    nameof(videoSpectrum));
            }

            ValidateSubDeemphasisOptions(options);
            ReadOnlySpan<Complex> highPass = _plans.GetSubDeemphasisFilter(video.Length, options);
            ApplySubDeemphasisCore(
                video,
                videoSpectrum,
                sampleRateHz,
                options,
                highPass,
                video);
        }
    }

    internal static double[] ApplyNonlinearDeemphasisReal(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        double sampleRateHz,
        NonlinearDeemphasisOptions options)
    {
        if (videoSpectrum.Length != (video.Length / 2) + 1)
        {
            throw new ArgumentException("Video half-spectrum length does not match video length.", nameof(videoSpectrum));
        }

        Complex[] highPass = BuildNonlinearHighPassFilter(sampleRateHz, video.Length, options);
        return ApplyNonlinearDeemphasisRealCore(video, videoSpectrum, options, highPass);
    }

    private static double[] ApplyNonlinearDeemphasisRealCore(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        NonlinearDeemphasisOptions options,
        ReadOnlySpan<Complex> highPass)
    {
        var output = new double[video.Length];
        ApplyNonlinearDeemphasisRealCore(video, videoSpectrum, options, highPass, output);
        return output;
    }

    private static void ApplyNonlinearDeemphasisRealCore(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        NonlinearDeemphasisOptions options,
        ReadOnlySpan<Complex> highPass,
        double[] output)
    {
        Complex[] highSpectrum = ApplyNumpyRealFrequencyFilter(videoSpectrum, highPass, video.Length);
        double[] highPart = PocketFftReal.Inverse(highSpectrum, video.Length);
        InitializeDeemphasisOutput(video, output);
        for (int i = 0; i < output.Length; i++)
        {
            output[i] -= Math.Clamp(highPart[i], options.LimitLow, options.LimitHigh);
        }
    }

    internal static double[] ApplySubDeemphasisReal(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        double sampleRateHz,
        SubDeemphasisOptions options)
    {
        if (videoSpectrum.Length != (video.Length / 2) + 1)
        {
            throw new ArgumentException("Video half-spectrum length does not match video length.", nameof(videoSpectrum));
        }

        if (options.Deviation <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Sub-deemphasis deviation must be positive.");
        }

        double nyquistHz = sampleRateHz / 2.0;
        if (options.AmplitudeLowPassHz <= 0.0 || options.AmplitudeLowPassHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Sub-deemphasis amplitude low-pass frequency must be between 0 Hz and Nyquist.");
        }

        Complex[] highPass = BuildNonlinearHighPassFilter(
            sampleRateHz,
            video.Length,
            options.HighPassHz,
            options.BandPassUpperHz,
            options.Order);
        return ApplySubDeemphasisRealCore(video, videoSpectrum, sampleRateHz, options, highPass);
    }

    private static double[] ApplySubDeemphasisRealCore(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        double sampleRateHz,
        SubDeemphasisOptions options,
        ReadOnlySpan<Complex> highPass)
    {
        var output = new double[video.Length];
        ApplySubDeemphasisRealCore(video, videoSpectrum, sampleRateHz, options, highPass, output);
        return output;
    }

    private static void ApplySubDeemphasisRealCore(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        double sampleRateHz,
        SubDeemphasisOptions options,
        ReadOnlySpan<Complex> highPass,
        double[] output,
        VhsRealFftWorkspace? workspace = null)
    {
        double nyquistHz = sampleRateHz / 2.0;
        Complex[] highSpectrum;
        double[] highPart;
        double[] amplitude;
        if (workspace is null)
        {
            highSpectrum = ApplyNumpyRealFrequencyFilter(videoSpectrum, highPass, video.Length);
            highPart = PocketFftReal.Inverse(highSpectrum, video.Length);
            amplitude = BuildAnalyticMagnitude(highPart);
        }
        else
        {
            if (workspace.RealLength != video.Length)
            {
                throw new ArgumentException(
                    "VHS FFT workspace length does not match sub-deemphasis input.",
                    nameof(workspace));
            }

            highSpectrum = workspace.Third;
            ApplyNumpyRealFrequencyFilter(
                videoSpectrum,
                highPass,
                video.Length,
                highSpectrum);
            highPart = workspace.Real;
            PocketFftReal.Inverse(highSpectrum, video.Length, highPart);
            amplitude = workspace.Imaginary;
            BuildAnalyticMagnitudeWithWorkspace(
                highPart,
                amplitude,
                workspace.FullAnalytic,
                workspace.DiffedAnalytic);
        }

        double deviation = options.Deviation / 2.0;
        for (int i = 0; i < amplitude.Length; i++)
        {
            amplitude[i] /= deviation;
        }

        SosSection[] amplitudeLowPass = IirFilterDesign.ButterworthLowPass(
            order: 1,
            options.AmplitudeLowPassHz / nyquistHz);
        int defaultPadLength = SosFilter.DefaultPadLength(amplitudeLowPass);
        int? padLength = amplitude.Length > defaultPadLength ? null : 0;
        if (workspace is null)
        {
            amplitude = SosFilter.ApplyForwardBackward(
                amplitudeLowPass,
                amplitude,
                padLength);
        }
        else
        {
            // The caller has already transformed demodRaw into demodSpectrum, so
            // RawEnvelope no longer carries observable data at this stage.
            SosFilter.ApplyForwardBackwardTo(
                amplitudeLowPass,
                amplitude,
                workspace.RawEnvelope,
                padLength);
            amplitude = workspace.RawEnvelope;
        }

        for (int i = 0; i < amplitude.Length; i++)
        {
            amplitude[i] = Math.Max(0.0, amplitude[i]);
            if (options.Scaling1 is { } scaling1)
            {
                amplitude[i] *= scaling1;
            }

            amplitude[i] = Math.Pow(amplitude[i], options.ExponentialScaling);
            if (options.Scaling2 is { } scaling2)
            {
                amplitude[i] *= scaling2;
            }

            if (options.LogisticRate is { } logisticRate && logisticRate > 0.0)
            {
                double logisticMid = options.LogisticMid ?? 0.0;
                amplitude[i] *= 1.0 / (1.0 + Math.Exp(-logisticRate * (amplitude[i] - logisticMid)));
            }
        }

        InitializeDeemphasisOutput(video, output);
        double staticFactor = options.StaticFactor ?? 0.0;
        for (int i = 0; i < output.Length; i++)
        {
            double staticPart = highPart[i] * staticFactor;
            output[i] -= (highPart[i] * (1.0 - amplitude[i])) + staticPart;
        }
    }

    private static void InitializeDeemphasisOutput(
        ReadOnlySpan<double> video,
        double[] output)
    {
        if (video.Length != output.Length)
        {
            throw new ArgumentException("Deemphasis output length must match video length.", nameof(output));
        }

        if (!video.Overlaps(output, out int elementOffset) || elementOffset != 0)
        {
            video.CopyTo(output);
        }
    }

    private void ValidateSubDeemphasisOptions(SubDeemphasisOptions options)
    {
        if (options.Deviation <= 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Sub-deemphasis deviation must be positive.");
        }

        double nyquistHz = sampleRateHz / 2.0;
        if (options.AmplitudeLowPassHz <= 0.0 || options.AmplitudeLowPassHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Sub-deemphasis amplitude low-pass frequency must be between 0 Hz and Nyquist.");
        }
    }

    internal static double[] BuildAnalyticMagnitude(ReadOnlySpan<double> input)
    {
        var magnitude = new double[input.Length];
        BuildAnalyticMagnitude(input, magnitude);
        return magnitude;
    }

    private static void BuildAnalyticMagnitude(
        ReadOnlySpan<double> input,
        double[] magnitude)
    {
        if (magnitude.Length != input.Length)
        {
            throw new ArgumentException(
                "Analytic-magnitude output length must match the input length.",
                nameof(magnitude));
        }

        Complex[] spectrum = PocketFftComplex.ForwardDuccRealFull(input);
        int nyquist = spectrum.Length / 2;
        for (int i = 1; i < nyquist; i++)
        {
            spectrum[i] *= 2.0;
        }

        for (int i = nyquist + 1; i < spectrum.Length; i++)
        {
            spectrum[i] = Complex.Zero;
        }

        PocketFftComplex.InverseDuccInPlace(spectrum);
        for (int i = 0; i < magnitude.Length; i++)
        {
            magnitude[i] = NumpyComplexMagnitude(spectrum[i]);
        }
    }

    internal static void BuildAnalyticMagnitudeWithWorkspace(
        ReadOnlySpan<double> input,
        double[] magnitude,
        Complex[] spectrum,
        Complex[] transformScratch)
    {
        if (magnitude.Length != input.Length)
        {
            throw new ArgumentException(
                "Analytic-magnitude output length must match the input length.",
                nameof(magnitude));
        }

        if (spectrum.Length != input.Length)
        {
            throw new ArgumentException(
                "Analytic-magnitude spectrum length must match the input length.",
                nameof(spectrum));
        }

        PocketFftComplex.ForwardDuccRealFull(input, spectrum, transformScratch);
        int nyquist = spectrum.Length / 2;
        for (int i = 1; i < nyquist; i++)
        {
            spectrum[i] *= 2.0;
        }

        for (int i = nyquist + 1; i < spectrum.Length; i++)
        {
            spectrum[i] = Complex.Zero;
        }

        PocketFftComplex.InverseDuccInPlace(spectrum);
        for (int i = 0; i < magnitude.Length; i++)
        {
            magnitude[i] = NumpyComplexMagnitude(spectrum[i]);
        }
    }

    private static double NumpyComplexMagnitude(Complex value)
    {
        double real = Math.Abs(value.Real);
        double imaginary = Math.Abs(value.Imaginary);
        if (double.IsInfinity(real) || double.IsInfinity(imaginary))
        {
            return double.PositiveInfinity;
        }

        if (double.IsNaN(real) || double.IsNaN(imaginary))
        {
            return double.NaN;
        }

        double larger = Math.Max(real, imaginary);
        double smaller = Math.Min(real, imaginary);
        if (larger == 0.0)
        {
            return 0.0;
        }

        double ratio = smaller / larger;
        return Math.Sqrt(Math.FusedMultiplyAdd(ratio, ratio, 1.0)) * larger;
    }

    internal static double[] ApplyNonlinearDeemphasis(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        double sampleRateHz,
        NonlinearDeemphasisOptions options)
    {
        if (video.Length != videoSpectrum.Length)
        {
            throw new ArgumentException("Video spectrum length must match video length.", nameof(videoSpectrum));
        }

        Complex[] highPass = BuildNonlinearHighPassFilter(sampleRateHz, video.Length, options);
        return ApplyNonlinearDeemphasisCore(video, videoSpectrum, options, highPass);
    }

    private static double[] ApplyNonlinearDeemphasisCore(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        NonlinearDeemphasisOptions options,
        ReadOnlySpan<Complex> highPass)
    {
        var output = new double[video.Length];
        ApplyNonlinearDeemphasisCore(video, videoSpectrum, options, highPass, output);
        return output;
    }

    private static void ApplyNonlinearDeemphasisCore(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        NonlinearDeemphasisOptions options,
        ReadOnlySpan<Complex> highPass,
        double[] output)
    {
        Complex[] highSpectrum = ApplyFrequencyFilter(videoSpectrum, highPass);
        Complex[] highComplex = FastFourierTransform.Inverse(highSpectrum);
        InitializeDeemphasisOutput(video, output);
        for (int i = 0; i < output.Length; i++)
        {
            output[i] -= Math.Clamp(highComplex[i].Real, options.LimitLow, options.LimitHigh);
        }
    }

    internal static double[] ApplySubDeemphasis(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        double sampleRateHz,
        SubDeemphasisOptions options)
    {
        if (video.Length != videoSpectrum.Length)
        {
            throw new ArgumentException("Video spectrum length must match video length.", nameof(videoSpectrum));
        }

        if (options.Deviation <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Sub-deemphasis deviation must be positive.");
        }

        double nyquistHz = sampleRateHz / 2.0;
        if (options.AmplitudeLowPassHz <= 0.0 || options.AmplitudeLowPassHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Sub-deemphasis amplitude low-pass frequency must be between 0 Hz and Nyquist.");
        }

        Complex[] highPass = BuildNonlinearHighPassFilter(
            sampleRateHz,
            video.Length,
            options.HighPassHz,
            options.BandPassUpperHz,
            options.Order);
        return ApplySubDeemphasisCore(video, videoSpectrum, sampleRateHz, options, highPass);
    }

    private static double[] ApplySubDeemphasisCore(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        double sampleRateHz,
        SubDeemphasisOptions options,
        ReadOnlySpan<Complex> highPass)
    {
        var output = new double[video.Length];
        ApplySubDeemphasisCore(video, videoSpectrum, sampleRateHz, options, highPass, output);
        return output;
    }

    private static void ApplySubDeemphasisCore(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        double sampleRateHz,
        SubDeemphasisOptions options,
        ReadOnlySpan<Complex> highPass,
        double[] output)
    {
        double nyquistHz = sampleRateHz / 2.0;
        Complex[] highSpectrum = ApplyFrequencyFilter(videoSpectrum, highPass);
        Complex[] highComplex = FastFourierTransform.Inverse(highSpectrum);
        double[] highPart = new double[highComplex.Length];
        for (int i = 0; i < highPart.Length; i++)
        {
            highPart[i] = highComplex[i].Real;
        }

        double[] amplitude = BuildAnalyticMagnitude(highPart);
        double deviation = options.Deviation / 2.0;
        for (int i = 0; i < amplitude.Length; i++)
        {
            amplitude[i] /= deviation;
        }

        SosSection[] amplitudeLowPass = IirFilterDesign.ButterworthLowPass(order: 1, options.AmplitudeLowPassHz / nyquistHz);
        int defaultPadLength = SosFilter.DefaultPadLength(amplitudeLowPass);
        amplitude = amplitude.Length > defaultPadLength
            ? SosFilter.ApplyForwardBackward(amplitudeLowPass, amplitude)
            : SosFilter.ApplyForwardBackward(amplitudeLowPass, amplitude, padLength: 0);
        for (int i = 0; i < amplitude.Length; i++)
        {
            amplitude[i] = Math.Max(0.0, amplitude[i]);
            if (options.Scaling1 is { } scaling1)
            {
                amplitude[i] *= scaling1;
            }

            amplitude[i] = Math.Pow(amplitude[i], options.ExponentialScaling);
            if (options.Scaling2 is { } scaling2)
            {
                amplitude[i] *= scaling2;
            }

            if (options.LogisticRate is { } logisticRate && logisticRate > 0.0)
            {
                double logisticMid = options.LogisticMid ?? 0.0;
                amplitude[i] *= 1.0 / (1.0 + Math.Exp(-logisticRate * (amplitude[i] - logisticMid)));
            }
        }

        InitializeDeemphasisOutput(video, output);
        double staticFactor = options.StaticFactor ?? 0.0;
        for (int i = 0; i < output.Length; i++)
        {
            double staticPart = highPart[i] * staticFactor;
            output[i] -= (highPart[i] * (1.0 - amplitude[i])) + staticPart;
        }
    }
}
