using System.Numerics;
using static VHSDecode.Core.Dsp.IirPoleZeroDesign;
using static VHSDecode.Core.Dsp.ScipyIirCompatibility;

namespace VHSDecode.Core.Dsp;

internal static class ChebyshevIirDesign
{
    internal static SosSection[] ChebyshevTypeIIBandPassSos(
        int order,
        double stopAttenuationDb,
        double lowCutoffHz,
        double highCutoffHz,
        double sampleRateHz)
    {
        if (order <= 0 || (order & 1) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(order), "HiFi Chebyshev-II order must be positive and even.");
        }

        if (!double.IsFinite(stopAttenuationDb) || stopAttenuationDb <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(stopAttenuationDb));
        }

        if (!double.IsFinite(sampleRateHz) || sampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        if (!double.IsFinite(lowCutoffHz)
            || !double.IsFinite(highCutoffHz)
            || lowCutoffHz <= 0.0
            || lowCutoffHz >= highCutoffHz
            || highCutoffHz >= sampleRateHz / 2.0)
        {
            throw new ArgumentException("Band-pass frequencies must satisfy 0 < low < high < Nyquist.");
        }

        (Complex[] zeros, Complex[] poles, double gain) = BuildChebyshevTypeIIPrototype(
            order,
            stopAttenuationDb);
        double nyquist = sampleRateHz / 2.0;
        double normalizedLow = lowCutoffHz / nyquist;
        double normalizedHigh = highCutoffHz / nyquist;
        const double designSampleRate = 2.0;
        double warpedLow = 2.0 * designSampleRate
            * Math.Tan(Math.PI * normalizedLow / designSampleRate);
        double warpedHigh = 2.0 * designSampleRate
            * Math.Tan(Math.PI * normalizedHigh / designSampleRate);
        double bandwidth = warpedHigh - warpedLow;
        double center = Math.Sqrt(warpedLow * warpedHigh);
        (zeros, poles, gain) = LowPassToBandPassZpk(
            zeros,
            poles,
            gain,
            center,
            bandwidth);
        (zeros, poles, gain) = BilinearZpk(
            zeros,
            poles,
            gain,
            designSampleRate);
        return ZpkToConjugateNearestSos(zeros, poles, gain);
    }

    // Modified SciPy filter-design adaptation; see THIRD-PARTY-NOTICES.md.
    internal static SosSection[] ChebyshevTypeIIHighPassSos(
        int order,
        double stopAttenuationDb,
        double cutoffHz,
        double sampleRateHz)
    {
        if (order <= 0 || (order & 1) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(order), "HiFi Chebyshev-II order must be positive and even.");
        }

        if (!double.IsFinite(stopAttenuationDb) || stopAttenuationDb <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(stopAttenuationDb));
        }

        if (!double.IsFinite(sampleRateHz) || sampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        if (!double.IsFinite(cutoffHz) || cutoffHz <= 0.0 || cutoffHz >= sampleRateHz / 2.0)
        {
            throw new ArgumentOutOfRangeException(nameof(cutoffHz));
        }

        (Complex[] zeros, Complex[] poles, double gain) = BuildChebyshevTypeIIPrototype(
            order,
            stopAttenuationDb);
        const double designSampleRate = 2.0;
        double normalizedCutoff = cutoffHz / (sampleRateHz / 2.0);
        double warpedCutoff = 2.0 * designSampleRate
            * Math.Tan(Math.PI * normalizedCutoff / designSampleRate);
        (zeros, poles, gain) = LowPassToHighPassZpk(
            zeros,
            poles,
            gain,
            warpedCutoff);
        (zeros, poles, gain) = BilinearZpk(
            zeros,
            poles,
            gain,
            designSampleRate);
        return ZpkToConjugateNearestSos(zeros, poles, gain);
    }

    private static (Complex[] Zeros, Complex[] Poles, double Gain)
        BuildChebyshevTypeIIPrototype(int order, double stopAttenuationDb)
    {
        double epsilon = 1.0 / Math.Sqrt(Math.Pow(10.0, 0.1 * stopAttenuationDb) - 1.0);
        double mu = Math.Asinh(1.0 / epsilon) / order;
        int zeroCount = (order & 1) == 0 ? order : order - 1;
        var zeros = new Complex[zeroCount];
        int zeroIndex = 0;
        for (int m = -order + 1; m < order; m += 2)
        {
            if ((order & 1) != 0 && m == 0)
            {
                continue;
            }

            zeros[zeroIndex++] = new Complex(
                0.0,
                1.0 / Math.Sin(m * Math.PI / (2.0 * order)));
        }

        var poles = new Complex[order];
        for (int index = 0, m = -order + 1; index < order; index++, m += 2)
        {
            double theta = Math.PI * m / (2.0 * order);
            Complex hyperbolicSine = NumpyComplexSinh(mu, theta);
            poles[index] = NumpyComplexDivide(-Complex.One, hyperbolicSine);
        }

        Complex poleProduct = Complex.One;
        foreach (Complex pole in poles)
        {
            poleProduct = NumpyComplexMultiply(poleProduct, -pole);
        }

        Complex zeroProduct = Complex.One;
        foreach (Complex zero in zeros)
        {
            zeroProduct = NumpyComplexMultiply(zeroProduct, -zero);
        }

        double gain = NumpyComplexDivide(poleProduct, zeroProduct).Real;
        return (zeros, poles, gain);
    }
}
