// Float32 mixed-radix complex FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftComplex32
{
    private sealed class SinCos2PiByN
    {
        private readonly DoubleValue[] _first;
        private readonly int _length;
        private readonly int _mask;
        private readonly DoubleValue[] _second;
        private readonly int _shift;

        internal SinCos2PiByN(int length)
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
            _first = new DoubleValue[_mask + 1];
            _first[0] = new DoubleValue(1.0, 0.0);
            for (int i = 1; i < _first.Length; i++)
            {
                _first[i] = Calculate(i, length, angle);
            }

            _second = new DoubleValue[(nValue + _mask) / (_mask + 1)];
            _second[0] = new DoubleValue(1.0, 0.0);
            for (int i = 1; i < _second.Length; i++)
            {
                _second[i] = Calculate(i * (_mask + 1), length, angle);
            }
        }

        internal Value Get(int index)
        {
            bool conjugate = 2 * index > _length;
            if (conjugate)
            {
                index = _length - index;
            }

            DoubleValue left = _first[index & _mask];
            DoubleValue right = _second[index >> _shift];
            double real = (left.Real * right.Real) - (left.Imaginary * right.Imaginary);
            double imaginary = (left.Real * right.Imaginary) + (left.Imaginary * right.Real);
            return new Value(
                (float)real,
                (float)(conjugate ? -imaginary : imaginary));
        }

        private static DoubleValue Calculate(int index, int length, double angle)
        {
            int x = index << 3;
            if (x < 4 * length)
            {
                if (x < 2 * length)
                {
                    if (x < length)
                    {
                        return new DoubleValue(Math.Cos(x * angle), Math.Sin(x * angle));
                    }

                    return new DoubleValue(
                        Math.Sin((2 * length - x) * angle),
                        Math.Cos((2 * length - x) * angle));
                }

                x -= 2 * length;
                if (x < length)
                {
                    return new DoubleValue(-Math.Sin(x * angle), Math.Cos(x * angle));
                }

                return new DoubleValue(
                    -Math.Cos((2 * length - x) * angle),
                    Math.Sin((2 * length - x) * angle));
            }

            x = 8 * length - x;
            if (x < 2 * length)
            {
                if (x < length)
                {
                    return new DoubleValue(Math.Cos(x * angle), -Math.Sin(x * angle));
                }

                return new DoubleValue(
                    Math.Sin((2 * length - x) * angle),
                    -Math.Cos((2 * length - x) * angle));
            }

            x -= 2 * length;
            if (x < length)
            {
                return new DoubleValue(-Math.Sin(x * angle), -Math.Cos(x * angle));
            }

            return new DoubleValue(
                -Math.Cos((2 * length - x) * angle),
                -Math.Sin((2 * length - x) * angle));
        }
    }

    private readonly record struct DoubleValue(double Real, double Imaginary);
}
