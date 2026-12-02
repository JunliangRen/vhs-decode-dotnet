using System.Numerics;
using static VHSDecode.Core.Dsp.RfSpectrumFilter;

namespace VHSDecode.Core.Dsp;

internal static class RfHighBoost
{
    internal static bool ApplyVhsRfHighBoostIfPresent(
        Span<Complex> rfFilteredHalfSpectrum,
        ReadOnlySpan<double> rfFiltered,
        ReadOnlySpan<double> envelope,
        RfHighBoostOptions? options,
        IReadOnlyList<SosSection> rfTopFilter,
        VhsRealFftWorkspace workspace)
    {
        if (rfFiltered.Length != envelope.Length
            || rfFilteredHalfSpectrum.Length != (rfFiltered.Length / 2) + 1)
        {
            throw new ArgumentException("VHS RF boost inputs must describe one real FFT block.");
        }

        // The filtered envelope owns its output, so this scratch is dead until demodulation.
        Span<double> highPart = workspace.RawEnvelope.AsSpan(0, rfFiltered.Length);
        if (!TryBuildVhsRfHighPart(
                rfFiltered,
                envelope,
                options,
                rfTopFilter,
                highPart))
        {
            return false;
        }

        if (workspace.First.Length < rfFilteredHalfSpectrum.Length)
        {
            throw new ArgumentException("RF high-boost spectrum buffer is too short.", nameof(workspace));
        }

        workspace.Forward(highPart, workspace.First);
        ReadOnlySpan<Complex> highPartSpectrum = workspace.First.AsSpan(0, rfFilteredHalfSpectrum.Length);
        for (int i = 0; i < rfFilteredHalfSpectrum.Length; i++)
        {
            rfFilteredHalfSpectrum[i] = new Complex(
                rfFilteredHalfSpectrum[i].Real + highPartSpectrum[i].Real,
                rfFilteredHalfSpectrum[i].Imaginary + highPartSpectrum[i].Imaginary);
        }

        return true;
    }

    internal static bool ApplyVhsComplexRfHighBoostIfPresent(
        Complex[] rfFilteredSpectrum,
        ReadOnlySpan<double> rfFiltered,
        ReadOnlySpan<double> envelope,
        RfHighBoostOptions? options,
        IReadOnlyList<SosSection> rfTopFilter,
        VhsRealFftWorkspace workspace)
    {
        if (rfFiltered.Length != envelope.Length
            || rfFilteredSpectrum.Length != rfFiltered.Length)
        {
            throw new ArgumentException("VHS RF boost inputs must describe one complex FFT block.");
        }

        // The filtered envelope owns its output, so this scratch is dead until demodulation.
        Span<double> highPart = workspace.RawEnvelope.AsSpan(0, rfFiltered.Length);
        if (!TryBuildVhsRfHighPart(
                rfFiltered,
                envelope,
                options,
                rfTopFilter,
                highPart))
        {
            return false;
        }

        Span<Complex> highPartSpectrum = workspace.FullAnalytic.AsSpan(0, highPart.Length);
        PocketFftComplex.ForwardReal(highPart, highPartSpectrum);
        for (int i = 0; i < rfFilteredSpectrum.Length; i++)
        {
            rfFilteredSpectrum[i] = new Complex(
                rfFilteredSpectrum[i].Real + highPartSpectrum[i].Real,
                rfFilteredSpectrum[i].Imaginary + highPartSpectrum[i].Imaginary);
        }

        return true;
    }

    private static bool TryBuildVhsRfHighPart(
        ReadOnlySpan<double> rfFiltered,
        ReadOnlySpan<double> envelope,
        RfHighBoostOptions? options,
        IReadOnlyList<SosSection> rfTopFilter,
        Span<double> highPart)
    {
        if (options is null || options.Multiplier == 0.0)
        {
            return false;
        }

        for (int i = 0; i < envelope.Length; i++)
        {
            if (envelope[i] == 0.0)
            {
                return false;
            }
        }

        if (highPart.Length != rfFiltered.Length)
        {
            throw new ArgumentException(
                "VHS RF high-boost output must match the filtered RF input.",
                nameof(highPart));
        }

        float envelopeMean = NumpyReduction.MeanFloat32(envelope);
        float envelopeNumerator = envelopeMean * 0.9f;
        SosFilter.ApplyForwardBackwardTo(rfTopFilter, rfFiltered, highPart);
        for (int i = 0; i < highPart.Length; i++)
        {
            float envelopeScale = envelopeNumerator / (float)envelope[i];
            highPart[i] = (highPart[i] * envelopeScale) * options.Multiplier;
        }

        return true;
    }

    internal static bool ApplyRfHighBoostIfPresent(
        Complex[] rfFilteredSpectrum,
        ReadOnlySpan<double> envelope,
        RfHighBoostOptions? options,
        double sampleRateHz)
    {
        if (options is null || options.Multiplier == 0.0)
        {
            return false;
        }

        double envelopeSum = 0.0;
        for (int i = 0; i < envelope.Length; i++)
        {
            if (envelope[i] == 0.0)
            {
                return false;
            }

            envelopeSum += envelope[i];
        }

        double envelopeMean = envelopeSum / envelope.Length;
        if (envelopeMean == 0.0)
        {
            return false;
        }

        Complex[] dataFilteredComplex = FastFourierTransform.Inverse(rfFilteredSpectrum);
        double[] dataFiltered = new double[dataFilteredComplex.Length];
        for (int i = 0; i < dataFiltered.Length; i++)
        {
            dataFiltered[i] = dataFilteredComplex[i].Real;
        }

        Complex[] rfTopFilter = BuildRfTopZeroPhaseResponse(options, dataFiltered.Length, sampleRateHz);
        Complex[] highPartSpectrum = ApplyFrequencyFilter(FastFourierTransform.Forward(dataFiltered), rfTopFilter);
        Complex[] highPartComplex = FastFourierTransform.Inverse(highPartSpectrum);
        double[] highPart = new double[highPartComplex.Length];
        for (int i = 0; i < highPart.Length; i++)
        {
            highPart[i] = highPartComplex[i].Real * ((envelopeMean * 0.9) / envelope[i]) * options.Multiplier;
        }

        Complex[] boostedSpectrum = FastFourierTransform.Forward(highPart);
        for (int i = 0; i < rfFilteredSpectrum.Length; i++)
        {
            rfFilteredSpectrum[i] += boostedSpectrum[i];
        }

        return true;
    }

    private static Complex[] BuildRfTopZeroPhaseResponse(RfHighBoostOptions options, int length, double sampleRateHz)
    {
        double nyquistHz = sampleRateHz / 2.0;
        if (options.LowHz <= 0.0 || options.LowHz >= options.HighHz || options.HighHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RF high boost band must be inside 0 Hz..Nyquist.");
        }

        Complex[] highPass = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthHighPass(order: 1, options.LowHz / nyquistHz),
            length);
        Complex[] lowPass = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthLowPass(order: 1, options.HighHz / nyquistHz),
            length);
        var response = new Complex[length];
        for (int i = 0; i < response.Length; i++)
        {
            double magnitude = (highPass[i] * lowPass[i]).Magnitude;
            response[i] = new Complex(magnitude * magnitude, 0.0);
        }

        return response;
    }
}
