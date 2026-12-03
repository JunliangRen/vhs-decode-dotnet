using System.Numerics;
using static VHSDecode.Core.Dsp.ScipyIirCompatibility;

namespace VHSDecode.Core.Dsp;

internal static class IirPoleZeroDesign
{
    internal static (Complex[] Zeros, Complex[] Poles, double Gain) LowPassToBandPassZpk(
        IReadOnlyList<Complex> zeros,
        IReadOnlyList<Complex> poles,
        double gain,
        double center,
        double bandwidth)
    {
        int degree = poles.Count - zeros.Count;
        double scale = bandwidth / 2.0;
        double centerSquared = center * center;
        var positiveZeros = new Complex[zeros.Count];
        var negativeZeros = new Complex[zeros.Count];
        for (int i = 0; i < zeros.Count; i++)
        {
            Complex scaled = new(zeros[i].Real * scale, zeros[i].Imaginary * scale);
            Complex squared = NumpySimdComplexMultiply(scaled, scaled);
            Complex root = NumpyComplexMath.Sqrt(new Complex(squared.Real - centerSquared, squared.Imaginary));
            positiveZeros[i] = scaled + root;
            negativeZeros[i] = scaled - root;
        }

        var positivePoles = new Complex[poles.Count];
        var negativePoles = new Complex[poles.Count];
        for (int i = 0; i < poles.Count; i++)
        {
            Complex scaled = new(poles[i].Real * scale, poles[i].Imaginary * scale);
            Complex squared = NumpySimdComplexMultiply(scaled, scaled);
            Complex root = NumpyComplexMath.Sqrt(new Complex(squared.Real - centerSquared, squared.Imaginary));
            positivePoles[i] = scaled + root;
            negativePoles[i] = scaled - root;
        }

        Complex[] bandPassZeros =
        [
            .. positiveZeros,
            .. negativeZeros,
            .. Enumerable.Repeat(Complex.Zero, degree)
        ];
        Complex[] bandPassPoles = [.. positivePoles, .. negativePoles];
        return (bandPassZeros, bandPassPoles, gain * Math.Pow(bandwidth, degree));
    }

    internal static (Complex[] Zeros, Complex[] Poles, double Gain) LowPassToHighPassZpk(
        IReadOnlyList<Complex> zeros,
        IReadOnlyList<Complex> poles,
        double gain,
        double cutoff)
    {
        int degree = poles.Count - zeros.Count;
        var highPassZeros = new Complex[zeros.Count + degree];
        Complex zeroProduct = Complex.One;
        for (int i = 0; i < zeros.Count; i++)
        {
            highPassZeros[i] = NumpyComplexDivide(new Complex(cutoff, 0.0), zeros[i]);
            zeroProduct = NumpyComplexMultiply(zeroProduct, -zeros[i]);
        }

        for (int i = zeros.Count; i < highPassZeros.Length; i++)
        {
            highPassZeros[i] = Complex.Zero;
        }

        var highPassPoles = new Complex[poles.Count];
        Complex poleProduct = Complex.One;
        for (int i = 0; i < poles.Count; i++)
        {
            highPassPoles[i] = NumpyComplexDivide(new Complex(cutoff, 0.0), poles[i]);
            poleProduct = NumpyComplexMultiply(poleProduct, -poles[i]);
        }

        double highPassGain = gain * NumpyComplexDivide(zeroProduct, poleProduct).Real;
        return (highPassZeros, highPassPoles, highPassGain);
    }

    internal static (Complex[] Zeros, Complex[] Poles, double Gain) BilinearZpk(
        IReadOnlyList<Complex> zeros,
        IReadOnlyList<Complex> poles,
        double gain,
        double sampleRate)
    {
        int degree = poles.Count - zeros.Count;
        double scale = 2.0 * sampleRate;
        var digitalZeros = new Complex[zeros.Count + degree];
        Complex zeroProduct = Complex.One;
        for (int i = 0; i < zeros.Count; i++)
        {
            Complex numerator = new(scale + zeros[i].Real, zeros[i].Imaginary);
            Complex denominator = new(scale - zeros[i].Real, -zeros[i].Imaginary);
            digitalZeros[i] = NumpyComplexDivide(numerator, denominator);
            zeroProduct = NumpySimdComplexMultiply(zeroProduct, denominator);
        }

        for (int i = zeros.Count; i < digitalZeros.Length; i++)
        {
            digitalZeros[i] = -Complex.One;
        }

        var digitalPoles = new Complex[poles.Count];
        Complex poleProduct = Complex.One;
        for (int i = 0; i < poles.Count; i++)
        {
            Complex numerator = new(scale + poles[i].Real, poles[i].Imaginary);
            Complex denominator = new(scale - poles[i].Real, -poles[i].Imaginary);
            digitalPoles[i] = NumpyComplexDivide(numerator, denominator);
            poleProduct = NumpySimdComplexMultiply(poleProduct, denominator);
        }

        double digitalGain = gain * NumpyComplexDivide(zeroProduct, poleProduct).Real;
        return (digitalZeros, digitalPoles, digitalGain);
    }

    internal static SosSection[] ZpkToNearestSos(
        IReadOnlyCollection<Complex> zeros,
        IReadOnlyCollection<Complex> poles,
        double gain)
    {
        if (zeros.Count != poles.Count || (poles.Count & 1) != 0)
        {
            throw new ArgumentException("Digital SOS conversion requires an equal, even number of zeros and poles.");
        }

        var remainingPoles = poles.ToList();
        var polePairs = new List<(Complex First, Complex Second, double Radius)>();
        while (remainingPoles.Count > 0)
        {
            int firstIndex = remainingPoles.FindIndex(value => value.Imaginary > 1e-12);
            if (firstIndex < 0)
            {
                firstIndex = 0;
            }

            Complex first = remainingPoles[firstIndex];
            remainingPoles.RemoveAt(firstIndex);
            Complex target = Complex.Conjugate(first);
            int secondIndex = 0;
            double closest = double.PositiveInfinity;
            for (int i = 0; i < remainingPoles.Count; i++)
            {
                double distance = Complex.Abs(remainingPoles[i] - target);
                if (distance < closest)
                {
                    closest = distance;
                    secondIndex = i;
                }
            }

            Complex second = remainingPoles[secondIndex];
            remainingPoles.RemoveAt(secondIndex);
            polePairs.Add((first, second, Math.Max(first.Magnitude, second.Magnitude)));
        }

        var remainingZeros = zeros.ToList();
        var assigned = new List<(Complex Pole1, Complex Pole2, Complex Zero1, Complex Zero2, double Radius)>();
        foreach ((Complex first, Complex second, double radius) in polePairs.OrderByDescending(pair => pair.Radius))
        {
            int zero1Index = IndexOfNearest(remainingZeros, first);
            Complex zero1 = remainingZeros[zero1Index];
            remainingZeros.RemoveAt(zero1Index);
            int zero2Index = IndexOfNearest(remainingZeros, first);
            Complex zero2 = remainingZeros[zero2Index];
            remainingZeros.RemoveAt(zero2Index);
            assigned.Add((first, second, zero1, zero2, radius));
        }

        var sections = new List<SosSection>(assigned.Count);
        foreach (var pair in assigned.OrderBy(pair => pair.Radius))
        {
            sections.Add(new SosSection(
                1.0,
                -(pair.Zero1 + pair.Zero2).Real,
                (pair.Zero1 * pair.Zero2).Real,
                1.0,
                -(pair.Pole1 + pair.Pole2).Real,
                (pair.Pole1 * pair.Pole2).Real));
        }

        if (sections.Count > 0)
        {
            SosSection first = sections[0];
            sections[0] = first with
            {
                B0 = first.B0 * gain,
                B1 = first.B1 * gain,
                B2 = first.B2 * gain
            };
        }

        return sections.ToArray();
    }

    internal static SosSection[] ZpkToConjugateNearestSos(
        IReadOnlyCollection<Complex> zeros,
        IReadOnlyCollection<Complex> poles,
        double gain)
    {
        if (zeros.Count != poles.Count || (poles.Count & 1) != 0)
        {
            throw new ArgumentException("Digital SOS conversion requires an equal, even number of zeros and poles.");
        }

        List<Complex> remainingZeros = CombineConjugatePairs(zeros, nameof(zeros));
        List<Complex> remainingPoles = CombineConjugatePairs(poles, nameof(poles));
        if (remainingZeros.Count != remainingPoles.Count)
        {
            throw new ArgumentException("Conjugate SOS conversion requires matching complex pairs.");
        }

        var sections = new SosSection[remainingPoles.Count];
        for (int sectionIndex = sections.Length - 1; sectionIndex >= 0; sectionIndex--)
        {
            int poleIndex = IndexOfClosestToUnitCircle(remainingPoles);
            Complex pole = remainingPoles[poleIndex];
            remainingPoles.RemoveAt(poleIndex);

            int zeroIndex = IndexOfNearest(remainingZeros, pole);
            Complex zero = remainingZeros[zeroIndex];
            remainingZeros.RemoveAt(zeroIndex);
            Complex conjugateZero = Complex.Conjugate(zero);
            Complex conjugatePole = Complex.Conjugate(pole);
            sections[sectionIndex] = new SosSection(
                1.0,
                -(zero + conjugateZero).Real,
                NumpyComplexMultiply(zero, conjugateZero).Real,
                1.0,
                -(pole + conjugatePole).Real,
                NumpyComplexMultiply(pole, conjugatePole).Real);
        }

        SosSection firstSection = sections[0];
        sections[0] = firstSection with
        {
            B0 = firstSection.B0 * gain,
            B1 = firstSection.B1 * gain,
            B2 = firstSection.B2 * gain
        };
        return sections;
    }

    private static List<Complex> CombineConjugatePairs(
        IReadOnlyCollection<Complex> values,
        string parameterName)
    {
        const double tolerance = 100.0 * 2.2204460492503131e-16;
        Complex[] ordered = values
            .OrderBy(value => value.Real)
            .ThenBy(value => Math.Abs(value.Imaginary))
            .ToArray();
        if (ordered.Any(value => Math.Abs(value.Imaginary) <= tolerance * NumpyComplexAbs(value)))
        {
            throw new ArgumentException("Conjugate SOS conversion requires complex pairs.", parameterName);
        }

        Complex[] positive = ordered.Where(value => value.Imaginary > 0.0).ToArray();
        Complex[] negative = ordered.Where(value => value.Imaginary < 0.0).ToArray();
        if (positive.Length != negative.Length)
        {
            throw new ArgumentException("Conjugate SOS conversion requires complex pairs.", parameterName);
        }

        for (int start = 0; start < positive.Length;)
        {
            int stop = start + 1;
            while (stop < positive.Length
                   && positive[stop].Real - positive[stop - 1].Real
                   <= tolerance * NumpyComplexAbs(positive[stop - 1]))
            {
                stop++;
            }

            SortByAbsoluteImaginary(positive, start, stop);
            SortByAbsoluteImaginary(negative, start, stop);
            start = stop;
        }

        var combined = new List<Complex>(positive.Length);
        for (int i = 0; i < positive.Length; i++)
        {
            if (NumpyComplexAbs(positive[i] - Complex.Conjugate(negative[i]))
                > tolerance * NumpyComplexAbs(negative[i]))
            {
                throw new ArgumentException("Conjugate SOS conversion requires complex pairs.", parameterName);
            }

            combined.Add((positive[i] + Complex.Conjugate(negative[i])) / 2.0);
        }

        return combined;
    }

    private static void SortByAbsoluteImaginary(Complex[] values, int start, int stop)
    {
        Complex[] sorted = values[start..stop]
            .OrderBy(value => Math.Abs(value.Imaginary))
            .ToArray();
        sorted.CopyTo(values, start);
    }

    private static int IndexOfClosestToUnitCircle(IReadOnlyList<Complex> values)
    {
        int selected = 0;
        double closest = double.PositiveInfinity;
        for (int i = 0; i < values.Count; i++)
        {
            double distance = Math.Abs(1.0 - NumpyComplexAbs(values[i]));
            if (distance < closest)
            {
                closest = distance;
                selected = i;
            }
        }

        return selected;
    }

    internal static int IndexOfNearest(IReadOnlyList<Complex> values, Complex target)
    {
        int selected = 0;
        double closest = double.PositiveInfinity;
        for (int i = 0; i < values.Count; i++)
        {
            double distance = NumpyComplexAbs(values[i] - target);
            if (distance < closest)
            {
                closest = distance;
                selected = i;
            }
        }

        return selected;
    }
}
