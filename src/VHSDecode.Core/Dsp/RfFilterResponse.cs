using System.Numerics;

namespace VHSDecode.Core.Dsp;

internal static class RfFilterResponse
{
    internal static void MakeZeroPhaseMagnitudeSquared(Complex[] target)
    {
        for (int i = 0; i < target.Length; i++)
        {
            double magnitude = NumpyComplexMagnitude(target[i]);
            target[i] = new Complex(magnitude * magnitude, 0.0);
        }
    }

    internal static Complex[] Multiply(Complex[] left, Complex[] right)
    {
        if (left.Length != right.Length)
        {
            throw new ArgumentException("Filter response lengths must match.");
        }

        var output = new Complex[left.Length];
        for (int i = 0; i < output.Length; i++)
        {
            output[i] = NumpyVectorComplexMultiply(left[i], right[i]);
        }

        return output;
    }

    internal static Complex NumpyVectorComplexMultiply(Complex left, Complex right)
    {
        return new Complex(
            Math.FusedMultiplyAdd(
                left.Real,
                right.Real,
                -(left.Imaginary * right.Imaginary)),
            Math.FusedMultiplyAdd(
                left.Real,
                right.Imaginary,
                left.Imaginary * right.Real));
    }

    internal static double NumpyComplexMagnitude(Complex value)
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

    internal static Complex[] Ones(int length)
    {
        var output = new Complex[length];
        Array.Fill(output, Complex.One);
        return output;
    }
}
