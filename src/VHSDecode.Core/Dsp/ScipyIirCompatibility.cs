using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace VHSDecode.Core.Dsp;

internal static partial class ScipyIirCompatibility
{
    internal static Complex NumpyComplexMultiply(Complex left, Complex right)
    {
        double realLeft = left.Real * right.Real;
        double realRight = left.Imaginary * right.Imaginary;
        double imaginaryLeft = left.Real * right.Imaginary;
        double imaginaryRight = left.Imaginary * right.Real;
        return new Complex(realLeft - realRight, imaginaryLeft + imaginaryRight);
    }

    internal static Complex NumpySimdComplexMultiply(Complex left, Complex right)
    {
        return new Complex(
            Math.FusedMultiplyAdd(
                left.Real,
                right.Real,
                -(left.Imaginary * right.Imaginary)),
            Math.FusedMultiplyAdd(
                left.Imaginary,
                right.Real,
                left.Real * right.Imaginary));
    }

    internal static Complex NumpyComplexDivide(Complex left, Complex right)
    {
        double realAbsolute = Math.Abs(right.Real);
        double imaginaryAbsolute = Math.Abs(right.Imaginary);
        if (realAbsolute >= imaginaryAbsolute)
        {
            if (realAbsolute == 0.0 && imaginaryAbsolute == 0.0)
            {
                return new Complex(left.Real / realAbsolute, left.Imaginary / imaginaryAbsolute);
            }

            double ratio = right.Imaginary / right.Real;
            double scaledDenominator = 1.0 / (right.Real + (right.Imaginary * ratio));
            double real = (left.Real + (left.Imaginary * ratio)) * scaledDenominator;
            double imaginary = (left.Imaginary - (left.Real * ratio)) * scaledDenominator;
            return new Complex(real, imaginary);
        }

        double alternateRatio = right.Real / right.Imaginary;
        double alternateScale = 1.0 / (right.Imaginary + (right.Real * alternateRatio));
        double alternateReal = ((left.Real * alternateRatio) + left.Imaginary) * alternateScale;
        double alternateImaginary = ((left.Imaginary * alternateRatio) - left.Real) * alternateScale;
        return new Complex(alternateReal, alternateImaginary);
    }

    internal static Complex NumpyComplexSinh(double real, double imaginary)
    {
        // NumPy's Windows complex ufunc uses UCRT csinh; its last-bit rounding decides symmetric SOS ties.
        if (OperatingSystem.IsWindows())
        {
            NativeComplex result = NativeMethods.ComplexSinh(new NativeComplex(real, imaginary));
            return new Complex(result.Real, result.Imaginary);
        }

        return new Complex(
            Math.Sinh(real) * Math.Cos(imaginary),
            Math.Cosh(real) * Math.Sin(imaginary));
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

    internal static double NumpyComplexAbs(Complex value)
    {
        double larger = Math.Abs(value.Real);
        double smaller = Math.Abs(value.Imaginary);
        if (larger < smaller)
        {
            (larger, smaller) = (smaller, larger);
        }

        if (larger == 0.0)
        {
            return 0.0;
        }

        double ratio = smaller / larger;
        return larger * Math.Sqrt(Math.FusedMultiplyAdd(ratio, ratio, 1.0));
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeComplex(double real, double imaginary)
    {
        public readonly double Real = real;

        public readonly double Imaginary = imaginary;
    }

    private static partial class NativeMethods
    {
        [LibraryImport("ucrtbase.dll", EntryPoint = "csinh")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial NativeComplex ComplexSinh(NativeComplex value);
    }

    internal static Complex[] PolynomialFromRootsNumpy(IReadOnlyList<Complex> roots)
    {
        return PolynomialFromRootsOpenBlasDot(roots);
    }

    internal static Complex[] PolynomialFromRootsOpenBlasDot(IReadOnlyList<Complex> roots)
    {
        Complex[] coefficients = [Complex.One];
        foreach (Complex root in roots)
        {
            var next = new Complex[coefficients.Length + 1];
            next[0] = coefficients[0];
            Complex negativeRoot = -root;
            for (int i = 1; i < coefficients.Length; i++)
            {
                next[i] = OpenBlasTwoElementDot(
                    coefficients[i - 1],
                    negativeRoot,
                    coefficients[i]);
            }

            next[^1] = OpenBlasTwoElementDot(
                coefficients[^1],
                negativeRoot,
                Complex.Zero);
            coefficients = next;
        }

        return coefficients;
    }

    private static Complex OpenBlasTwoElementDot(Complex left, Complex right, Complex add)
    {
        double realReal = (left.Real * right.Real) + add.Real;
        double imaginaryImaginary = left.Imaginary * right.Imaginary;
        double realImaginary = left.Real * right.Imaginary;
        double imaginaryReal = (left.Imaginary * right.Real) + add.Imaginary;
        return new Complex(
            realReal - imaginaryImaginary,
            realImaginary + imaginaryReal);
    }
}
