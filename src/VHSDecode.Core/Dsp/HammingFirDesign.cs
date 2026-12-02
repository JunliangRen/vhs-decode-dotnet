namespace VHSDecode.Core.Dsp;

internal static class HammingFirDesign
{
    internal static double[] FirWinLowPass(int numTaps, double normalizedCutoff)
    {
        if (numTaps <= 0 || (numTaps % 2) == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(numTaps));
        }

        if (normalizedCutoff <= 0.0 || normalizedCutoff >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(normalizedCutoff));
        }

        var taps = new double[numTaps];
        double center = (numTaps - 1) / 2.0;
        for (int n = 0; n < taps.Length; n++)
        {
            double sample = n - center;
            double ideal = normalizedCutoff * Sinc(normalizedCutoff * sample);
            double window = HammingWindowValue(n, numTaps);
            taps[n] = ideal * window;
        }

        double sum = NumpyPairwiseSum(taps);
        for (int n = 0; n < taps.Length; n++)
        {
            taps[n] /= sum;
        }

        return taps;
    }

    internal static double[] FirWinBandPass(int numTaps, double normalizedLowCutoff, double normalizedHighCutoff)
    {
        if (numTaps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(numTaps));
        }

        if (normalizedLowCutoff <= 0.0 || normalizedHighCutoff >= 1.0 || normalizedLowCutoff >= normalizedHighCutoff)
        {
            throw new ArgumentOutOfRangeException(nameof(normalizedLowCutoff));
        }

        var taps = new double[numTaps];
        double center = (numTaps - 1) / 2.0;
        for (int n = 0; n < taps.Length; n++)
        {
            double sample = n - center;
            double ideal = (normalizedHighCutoff * Sinc(normalizedHighCutoff * sample))
                - (normalizedLowCutoff * Sinc(normalizedLowCutoff * sample));
            double window = HammingWindowValue(n, numTaps);
            taps[n] = ideal * window;
        }

        double midpoint = 0.5 * (normalizedLowCutoff + normalizedHighCutoff);
        var scaleProducts = new double[taps.Length];
        for (int n = 0; n < taps.Length; n++)
        {
            double sample = n - center;
            scaleProducts[n] = taps[n] * Math.Cos(Math.PI * sample * midpoint);
        }

        double scale = NumpyPairwiseSum(scaleProducts);
        if (scale != 0.0)
        {
            for (int n = 0; n < taps.Length; n++)
            {
                taps[n] /= scale;
            }
        }

        return taps;
    }

    private static double Sinc(double value)
    {
        if (Math.Abs(value) < 1e-12)
        {
            return 1.0;
        }

        double scaled = Math.PI * value;
        return Math.Sin(scaled) / scaled;
    }

    private static double HammingWindowValue(int index, int length)
    {
        if (length == 1)
        {
            return 1.0;
        }

        double delta = Math.PI - (-Math.PI);
        double phase = index == length - 1
            ? Math.PI
            : (index * (delta / (length - 1.0))) - Math.PI;
        double value = 0.54 * Math.Cos(0.0 * phase);
        value += (1.0 - 0.54) * Math.Cos(phase);
        return value;
    }

    private static double NumpyPairwiseSum(ReadOnlySpan<double> values)
    {
        const int blockSize = 128;
        if (values.Length < 8)
        {
            double sum = -0.0;
            for (int i = 0; i < values.Length; i++)
            {
                sum += values[i];
            }

            return sum;
        }

        if (values.Length > blockSize)
        {
            int split = values.Length / 2;
            split -= split % 8;
            return NumpyPairwiseSum(values[..split]) + NumpyPairwiseSum(values[split..]);
        }

        double r0 = values[0];
        double r1 = values[1];
        double r2 = values[2];
        double r3 = values[3];
        double r4 = values[4];
        double r5 = values[5];
        double r6 = values[6];
        double r7 = values[7];
        int blockEnd = values.Length - (values.Length % 8);
        int index = 8;
        for (; index < blockEnd; index += 8)
        {
            r0 += values[index];
            r1 += values[index + 1];
            r2 += values[index + 2];
            r3 += values[index + 3];
            r4 += values[index + 4];
            r5 += values[index + 5];
            r6 += values[index + 6];
            r7 += values[index + 7];
        }

        double result = ((r0 + r1) + (r2 + r3)) + ((r4 + r5) + (r6 + r7));
        for (; index < values.Length; index++)
        {
            result += values[index];
        }

        return result;
    }
}
