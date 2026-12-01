using System.Numerics;

namespace VHSDecode.Core.Dsp;

internal static class RfSpectrumFilter
{
    internal static Complex[] ApplyFrequencyFilter(ReadOnlySpan<Complex> spectrum, ReadOnlySpan<Complex> filter)
    {
        var output = new Complex[spectrum.Length];
        ApplyFrequencyFilter(spectrum, filter, output);
        return output;
    }

    internal static void ApplyFrequencyFilter(
        ReadOnlySpan<Complex> spectrum,
        ReadOnlySpan<Complex> filter,
        Span<Complex> output)
    {
        if (output.Length != spectrum.Length)
        {
            throw new ArgumentException("Frequency output length must match input block length.", nameof(output));
        }

        if (filter.IsEmpty)
        {
            spectrum.CopyTo(output);
            return;
        }

        if (filter.Length != spectrum.Length)
        {
            throw new ArgumentException("Frequency filter length must match input block length.", nameof(filter));
        }

        NumpyComplexMultiply.Apply(spectrum, filter, output);
    }

    internal static Complex[] ApplyNumpyRealFrequencyFilter(
        ReadOnlySpan<Complex> spectrum,
        ReadOnlySpan<Complex> filter,
        int realLength)
    {
        var output = new Complex[spectrum.Length];
        ApplyNumpyRealFrequencyFilter(spectrum, filter, realLength, output);
        return output;
    }

    internal static void ApplyNumpyRealFrequencyFilter(
        ReadOnlySpan<Complex> spectrum,
        ReadOnlySpan<Complex> filter,
        int realLength,
        Span<Complex> output,
        VhsRealFftWorkspace? workspace = null)
    {
        if (output.Length != spectrum.Length)
        {
            throw new ArgumentException(
                "Output length must match the real half-spectrum length.",
                nameof(output));
        }

        if (filter.IsEmpty)
        {
            spectrum.CopyTo(output);
            return;
        }

        if (filter.Length != spectrum.Length && filter.Length != realLength)
        {
            throw new ArgumentException(
                "Frequency filter length must match the real block or half-spectrum length.",
                nameof(filter));
        }

        if (workspace is null)
        {
            NumpyComplexMultiply.Apply(spectrum, filter[..spectrum.Length], output);
        }
        else
        {
            workspace.Multiply(spectrum, filter[..spectrum.Length], output);
        }
    }
}
