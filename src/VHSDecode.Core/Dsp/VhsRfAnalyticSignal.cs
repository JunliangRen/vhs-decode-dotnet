using System.Numerics;

namespace VHSDecode.Core.Dsp;

internal static class VhsRfAnalyticSignal
{
    // Arrays are immutable after construction and shared process-wide. The
    // no-eviction lifetime matches the PocketFFT plan caches.
    private static readonly SingleCreationCache<int, double[]>
        VhsHilbertMultipliers = new();

    internal static ReadOnlySpan<double> GetVhsHilbertMultiplier(int fftSize)
        => VhsHilbertMultipliers.GetOrAdd(
            fftSize,
            static size => PortedMath.BuildHilbertMultiplier(size));

    internal static void BuildVhsAnalyticImaginary(
        ReadOnlySpan<Complex> filteredHalfSpectrum,
        int realLength,
        VhsRealFftWorkspace workspace)
    {
        PrepareVhsAnalyticImaginarySpectrum(
            filteredHalfSpectrum,
            realLength,
            workspace);
        workspace.Inverse(
            workspace.HilbertHalf.AsSpan(0, filteredHalfSpectrum.Length),
            workspace.Imaginary);
    }

    internal static void PrepareVhsAnalyticImaginarySpectrum(
        ReadOnlySpan<Complex> filteredHalfSpectrum,
        int realLength,
        VhsRealFftWorkspace workspace)
    {
        if (filteredHalfSpectrum.Length != (realLength / 2) + 1)
        {
            throw new ArgumentException(
                "Filtered half-spectrum length does not match the real block length.",
                nameof(filteredHalfSpectrum));
        }

        if (workspace.RealLength != realLength)
        {
            throw new ArgumentException("VHS FFT workspace length does not match the RF block.", nameof(workspace));
        }

        Span<Complex> hilbertHalfSpectrum = workspace.HilbertHalf.AsSpan(0, filteredHalfSpectrum.Length);
        hilbertHalfSpectrum[0] = Complex.Zero;
        for (int i = 1; i < hilbertHalfSpectrum.Length - 1; i++)
        {
            hilbertHalfSpectrum[i] = new Complex(
                filteredHalfSpectrum[i].Imaginary,
                -filteredHalfSpectrum[i].Real);
        }

        hilbertHalfSpectrum[^1] = Complex.Zero;
    }

    internal static Complex[] MaterializeVhsAnalyticSignal(
        ReadOnlySpan<double> real,
        ReadOnlySpan<double> imaginary)
    {
        if (imaginary.Length != real.Length)
        {
            throw new ArgumentException(
                "Precomputed real and imaginary signals must have matching lengths.",
                nameof(imaginary));
        }

        var output = new Complex[real.Length];
        for (int i = 0; i < output.Length; i++)
        {
            output[i] = new Complex(real[i], imaginary[i]);
        }

        return output;
    }

    internal static void BuildVhsComplexAnalyticSignal(
        ReadOnlySpan<Complex> filteredSpectrum,
        ReadOnlySpan<double> hilbertMultiplier,
        VhsRealFftWorkspace workspace)
    {
        Span<Complex> analyticSpectrum = workspace.DiffedAnalytic.AsSpan(0, filteredSpectrum.Length);
        filteredSpectrum.CopyTo(analyticSpectrum);
        for (int i = 0; i < analyticSpectrum.Length; i++)
        {
            analyticSpectrum[i] *= hilbertMultiplier[i];
        }

        PocketFftComplex.Inverse(
            analyticSpectrum,
            workspace.FullAnalytic.AsSpan(0, filteredSpectrum.Length));
    }

    internal static void BuildNumpyVhsComplexAnalyticSignal(
        ReadOnlySpan<double> input,
        ReadOnlySpan<Complex> rfVideoFilter,
        ReadOnlySpan<Complex> rfMtfFilter,
        VhsRealFftWorkspace workspace)
    {
        PrepareNumpyVhsComplexAnalyticSpectrum(
            input,
            rfVideoFilter,
            rfMtfFilter,
            workspace);
        CompleteNumpyVhsComplexAnalyticSignal(workspace, input.Length);
    }

    internal static void PrepareNumpyVhsComplexAnalyticSpectrum(
        ReadOnlySpan<double> input,
        ReadOnlySpan<Complex> rfVideoFilter,
        ReadOnlySpan<Complex> rfMtfFilter,
        VhsRealFftWorkspace workspace)
    {
        Span<Complex> spectrum = workspace.DiffedAnalytic.AsSpan(0, input.Length);
        PocketFftComplex.ForwardReal(input, spectrum);
        bool hasRfVideoFilter = !rfVideoFilter.IsEmpty;
        if (hasRfVideoFilter)
        {
            if (rfVideoFilter.Length != input.Length)
            {
                throw new ArgumentException(
                    "RF video filter length must match the RF block length.",
                    nameof(rfVideoFilter));
            }
        }

        bool hasRfMtfFilter = !rfMtfFilter.IsEmpty;
        if (hasRfMtfFilter)
        {
            if (rfMtfFilter.Length != input.Length)
            {
                throw new ArgumentException(
                    "RF MTF filter length must match the RF block length.",
                    nameof(rfMtfFilter));
            }
        }

        ReadOnlySpan<double> hilbertMultiplier = GetVhsHilbertMultiplier(input.Length);
        if (hasRfVideoFilter && hasRfMtfFilter)
        {
            NumpyComplexMultiply.ApplyTwoComplexAndRealInPlace(
                spectrum,
                rfVideoFilter,
                rfMtfFilter,
                hilbertMultiplier);
            return;
        }

        if (hasRfVideoFilter)
        {
            NumpyComplexMultiply.ApplyInPlace(spectrum, rfVideoFilter);
        }

        if (hasRfMtfFilter)
        {
            NumpyComplexMultiply.ApplyInPlace(spectrum, rfMtfFilter);
        }

        ApplyHilbertMultiplierInPlace(spectrum, hilbertMultiplier);
    }

    internal static void CompleteNumpyVhsComplexAnalyticSignal(
        VhsRealFftWorkspace workspace,
        int inputLength)
    {
        workspace.CompleteNumpyAnalyticInverse(inputLength);
    }

    internal static void ApplyHilbertMultiplierInPlace(
        Span<Complex> spectrum,
        ReadOnlySpan<double> hilbertMultiplier)
        => NumpyComplexMultiply.ApplyRealInPlace(spectrum, hilbertMultiplier);
}
