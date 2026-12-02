using System.Numerics;

namespace VHSDecode.Core.Dsp;

internal static class RfSpectrumSlice
{
    internal static Complex[] Slice(ReadOnlySpan<Complex> spectrum, int lowBin, int binCount, int blockLength)
    {
        if (spectrum.Length != blockLength)
        {
            throw new ArgumentException("Spectrum length must match the source block length.", nameof(spectrum));
        }

        if (binCount <= 0 || (binCount % 2) != 0)
        {
            throw new ArgumentException("FFT slice bin count must be positive and even.", nameof(binCount));
        }

        int half = binCount / 2;
        if (lowBin < 0 || lowBin + half > blockLength || blockLength - lowBin < half)
        {
            throw new ArgumentOutOfRangeException(nameof(lowBin));
        }

        var output = new Complex[binCount];
        for (int i = 0; i < half; i++)
        {
            output[i] = spectrum[lowBin + i];
            output[half + i] = spectrum[blockLength - lowBin - half + i];
        }

        return output;
    }
}
