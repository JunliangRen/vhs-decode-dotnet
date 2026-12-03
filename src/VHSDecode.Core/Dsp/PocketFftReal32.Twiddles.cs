// Float32 mixed-radix real FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftReal32
{
    private sealed record Factor(
        int Radix,
        float[] Twiddles,
        float[] GenericTwiddles);

    private readonly record struct DoubleTwiddle(double Real, double Imaginary);

    private readonly record struct FloatTwiddle(float Real, float Imaginary);

    private sealed class UnityRoots
    {
        private readonly DoubleTwiddle[] _first;
        private readonly int _length;
        private readonly int _mask;
        private readonly DoubleTwiddle[] _second;
        private readonly int _shift;

        internal UnityRoots(int length)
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
            _first = new DoubleTwiddle[_mask + 1];
            _first[0] = new DoubleTwiddle(1.0, 0.0);
            for (int i = 1; i < _first.Length; i++)
            {
                _first[i] = Calculate(i, length, angle);
            }

            _second = new DoubleTwiddle[(nValue + _mask) / (_mask + 1)];
            _second[0] = new DoubleTwiddle(1.0, 0.0);
            for (int i = 1; i < _second.Length; i++)
            {
                _second[i] = Calculate(i * (_mask + 1), length, angle);
            }
        }

        internal FloatTwiddle Get(int index)
        {
            bool conjugate = 2 * index > _length;
            if (conjugate)
            {
                index = _length - index;
            }

            DoubleTwiddle left = _first[index & _mask];
            DoubleTwiddle right = _second[index >> _shift];
            double real = (left.Real * right.Real)
                - (left.Imaginary * right.Imaginary);
            double imaginary = (left.Real * right.Imaginary)
                + (left.Imaginary * right.Real);
            return new FloatTwiddle(
                (float)real,
                (float)(conjugate ? -imaginary : imaginary));
        }

        private static DoubleTwiddle Calculate(
            int index,
            int length,
            double angle)
        {
            int x = index << 3;
            if (x < 4 * length)
            {
                if (x < 2 * length)
                {
                    if (x < length)
                    {
                        return new DoubleTwiddle(
                            Math.Cos(x * angle),
                            Math.Sin(x * angle));
                    }

                    return new DoubleTwiddle(
                        Math.Sin((2 * length - x) * angle),
                        Math.Cos((2 * length - x) * angle));
                }

                x -= 2 * length;
                if (x < length)
                {
                    return new DoubleTwiddle(
                        -Math.Sin(x * angle),
                        Math.Cos(x * angle));
                }

                return new DoubleTwiddle(
                    -Math.Cos((2 * length - x) * angle),
                    Math.Sin((2 * length - x) * angle));
            }

            x = 8 * length - x;
            if (x < 2 * length)
            {
                if (x < length)
                {
                    return new DoubleTwiddle(
                        Math.Cos(x * angle),
                        -Math.Sin(x * angle));
                }

                return new DoubleTwiddle(
                    Math.Sin((2 * length - x) * angle),
                    -Math.Cos((2 * length - x) * angle));
            }

            x -= 2 * length;
            if (x < length)
            {
                return new DoubleTwiddle(
                    -Math.Sin(x * angle),
                    -Math.Cos(x * angle));
            }

            return new DoubleTwiddle(
                -Math.Cos((2 * length - x) * angle),
                -Math.Sin((2 * length - x) * angle));
        }
    }
}
