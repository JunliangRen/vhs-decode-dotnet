using System.Numerics;
using static VHSDecode.Core.Dsp.ScipyIirCompatibility;

namespace VHSDecode.Core.Dsp;

internal static class IirFrequencyResponse
{
    internal static Complex[] FrequencyResponse(TransferFunction filter, int length, bool whole = true)
    {
        if (length <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        if (whole
            && length >= 2
            && filter.Denominator.Length == 1
            && filter.Numerator.Length <= length
            && BitOperations.IsPow2((uint)length))
        {
            var padded = new double[length];
            filter.Numerator.CopyTo(padded, 0);
            Complex[] half = PocketFftComplex.ForwardDuccReal(padded);
            double scalarDenominator = filter.Denominator[0];
            for (int i = 0; i < half.Length; i++)
            {
                half[i] /= scalarDenominator;
            }

            var fastOutput = new Complex[length];
            half.CopyTo(fastOutput, 0);
            int mirroredCount = (length % 2) == 0 ? half.Length - 2 : half.Length - 1;
            for (int i = 0; i < mirroredCount; i++)
            {
                fastOutput[half.Length + i] = Complex.Conjugate(half[mirroredCount - i]);
            }

            return fastOutput;
        }

        var output = new Complex[length];
        double step = (whole ? Math.Tau : Math.PI) / length;
        for (int i = 0; i < output.Length; i++)
        {
            double omega = i * step;
            Complex inverseUnit = Complex.FromPolarCoordinates(1.0, -omega);
            Complex numerator = EvaluatePolynomialHorner(filter.Numerator, inverseUnit);
            Complex denominator = EvaluatePolynomialHorner(filter.Denominator, inverseUnit);
            output[i] = NumpyComplexDivide(numerator, denominator);
        }

        return output;
    }

    private static Complex EvaluatePolynomialHorner(ReadOnlySpan<double> coefficients, Complex value)
    {
        Complex result = new(coefficients[^1], 0.0);
        for (int i = coefficients.Length - 2; i >= 0; i--)
        {
            Complex product = NumpyVectorComplexMultiply(result, value);
            result = new Complex(
                coefficients[i] + product.Real,
                product.Imaginary);
        }

        return result;
    }

    internal static Complex[] FrequencyResponse(IReadOnlyList<SosSection> sections, int length, bool whole = true)
    {
        if (length <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        Complex[]? output = null;
        foreach (SosSection raw in sections)
        {
            SosSection section = raw.Normalize();
            Complex[] sectionResponse = FrequencyResponse(
                new TransferFunction(
                    [section.B0, section.B1, section.B2],
                    [section.A0, section.A1, section.A2]),
                length,
                whole);
            if (output is null)
            {
                output = sectionResponse;
                continue;
            }

            for (int i = 0; i < output.Length; i++)
            {
                output[i] = NumpyVectorComplexMultiply(output[i], sectionResponse[i]);
            }
        }

        if (output is null)
        {
            throw new ArgumentException("At least one SOS section is required.", nameof(sections));
        }

        return output;
    }

    internal static double[] MagnitudeResponse(IReadOnlyList<SosSection> sections, int length, bool whole = true)
    {
        return FrequencyResponse(sections, length, whole).Select(value => value.Magnitude).ToArray();
    }
}
