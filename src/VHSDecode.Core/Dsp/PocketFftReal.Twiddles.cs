// Radix-2/4 real FFT adapted from pocketfft's BSD-3-Clause implementation.

namespace VHSDecode.Core.Dsp;

public static partial class PocketFftReal
{
    private sealed record Factor(int Radix, double[] Twiddles);

    private readonly record struct Twiddle(double Real, double Imaginary);

    private sealed class SinCos2PiByN
    {
        private readonly int _length;
        private readonly int _mask;
        private readonly int _shift;
        private readonly Twiddle[] _first;
        private readonly Twiddle[] _second;

        public SinCos2PiByN(int length)
        {
            _length = length;
            int nValue = (length + 2) / 2;
            int shift = 1;
            while ((1 << shift) * (1 << shift) < nValue)
            {
                shift++;
            }

            _shift = shift;
            _mask = (1 << shift) - 1;
            double angle = 0.25 * Math.PI / length;
            _first = new Twiddle[_mask + 1];
            _first[0] = new Twiddle(1.0, 0.0);
            for (int i = 1; i < _first.Length; i++)
            {
                _first[i] = Calculate(i, length, angle);
            }

            _second = new Twiddle[(nValue + _mask) / (_mask + 1)];
            _second[0] = new Twiddle(1.0, 0.0);
            for (int i = 1; i < _second.Length; i++)
            {
                _second[i] = Calculate(i * (_mask + 1), length, angle);
            }
        }

        public Twiddle Get(int index)
        {
            if (2 * index <= _length)
            {
                return Multiply(_first[index & _mask], _second[index >> _shift], conjugate: false);
            }

            index = _length - index;
            return Multiply(_first[index & _mask], _second[index >> _shift], conjugate: true);
        }

        private static Twiddle Multiply(Twiddle left, Twiddle right, bool conjugate)
        {
            double real = (left.Real * right.Real) - (left.Imaginary * right.Imaginary);
            double imaginary = (left.Real * right.Imaginary) + (left.Imaginary * right.Real);
            return new Twiddle(real, conjugate ? -imaginary : imaginary);
        }

        private static Twiddle Calculate(int index, int length, double angle)
        {
            int x = index << 3;
            if (x < 4 * length)
            {
                if (x < 2 * length)
                {
                    if (x < length)
                    {
                        return new Twiddle(Math.Cos(x * angle), Math.Sin(x * angle));
                    }

                    return new Twiddle(
                        Math.Sin((2 * length - x) * angle),
                        Math.Cos((2 * length - x) * angle));
                }

                x -= 2 * length;
                if (x < length)
                {
                    return new Twiddle(-Math.Sin(x * angle), Math.Cos(x * angle));
                }

                return new Twiddle(
                    -Math.Cos((2 * length - x) * angle),
                    Math.Sin((2 * length - x) * angle));
            }

            x = 8 * length - x;
            if (x < 2 * length)
            {
                if (x < length)
                {
                    return new Twiddle(Math.Cos(x * angle), -Math.Sin(x * angle));
                }

                return new Twiddle(
                    Math.Sin((2 * length - x) * angle),
                    -Math.Cos((2 * length - x) * angle));
            }

            x -= 2 * length;
            if (x < length)
            {
                return new Twiddle(-Math.Sin(x * angle), -Math.Cos(x * angle));
            }

            return new Twiddle(
                -Math.Cos((2 * length - x) * angle),
                -Math.Sin((2 * length - x) * angle));
        }
    }
}
