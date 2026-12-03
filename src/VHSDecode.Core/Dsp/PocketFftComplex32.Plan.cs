// Float32 mixed-radix complex FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftComplex32
{
    private readonly record struct Factor(int Radix, Value[] Twiddles);

    private sealed partial class Plan
    {
        private readonly Factor[] _factors;
        private readonly int _length;

        internal Plan(int length, int rootLength)
        {
            _length = length;
            if (rootLength < length || rootLength % length != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rootLength));
            }

            _factors = BuildFactors(
                length,
                Factorize(length),
                Roots.GetOrAdd(
                    rootLength,
                    static value => new SinCos2PiByN(value)),
                rootLength / length);
        }

        internal Complex32[] Transform(ReadOnlySpan<Complex32> input)
            => Transform(
                input,
                permitPass3Avx: true,
                permitPass5Avx: true,
                permitPass11Avx: true);

        internal Complex32[] Transform(
            ReadOnlySpan<Complex32> input,
            bool permitPass3Avx,
            bool permitPass5Avx,
            bool permitPass11Avx)
        {
            Value[] values =
                EnsureCapacity(ref _planValues, _length);
            for (int i = 0; i < _length; i++)
            {
                values[i] = new Value(input[i].Real, input[i].Imaginary);
            }

            Value[] transformed = Execute(
                values,
                permitPass3Avx,
                permitPass5Avx,
                permitPass11Avx);
            var output = new Complex32[_length];
            for (int i = 0; i < output.Length; i++)
            {
                output[i] = new Complex32(
                    transformed[i].Real,
                    transformed[i].Imaginary);
            }

            return output;
        }

        internal void TransformInPlace(Span<Complex32> values)
        {
            Value[] planValues =
                EnsureCapacity(ref _planValues, _length);
            for (int i = 0; i < _length; i++)
            {
                planValues[i] = new Value(
                    values[i].Real,
                    values[i].Imaginary);
            }

            Value[] transformed = Execute(
                planValues,
                permitPass3Avx: true,
                permitPass5Avx: true,
                permitPass11Avx: true);
            for (int i = 0; i < _length; i++)
            {
                values[i] = new Complex32(
                    transformed[i].Real,
                    transformed[i].Imaginary);
            }
        }

        internal static Complex32[] TransformInitialRadix4(
            ReadOnlySpan<Complex32> input)
        {
            var values = new Value[input.Length];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = new Value(input[i].Real, input[i].Imaginary);
            }

            Factor factor = BuildFactors(
                input.Length,
                [4],
                Roots.GetOrAdd(
                    input.Length,
                    static length => new SinCos2PiByN(length)),
                rootFactor: 1)[0];
            var outputValues = new Value[input.Length];
            Pass4(
                input.Length / 4,
                l1: 1,
                values,
                outputValues,
                factor.Twiddles);
            var output = new Complex32[input.Length];
            for (int i = 0; i < output.Length; i++)
            {
                output[i] = new Complex32(
                    outputValues[i].Real,
                    outputValues[i].Imaginary);
            }

            return output;
        }

        private Value[] Execute(
            Value[] data,
            bool permitPass3Avx,
            bool permitPass5Avx,
            bool permitPass11Avx)
        {
            Value[] scratch =
                EnsureCapacity(ref _planScratch, _length);
            Value[] source = data;
            Value[] destination = scratch;
            int l1 = 1;
            foreach (Factor factor in _factors)
            {
                int ido = _length / (factor.Radix * l1);
                switch (factor.Radix)
                {
                    case 2:
                        Pass2(ido, l1, source, destination, factor.Twiddles);
                        break;
                    case 4:
                        Pass4(ido, l1, source, destination, factor.Twiddles);
                        break;
                    case 8:
                        Pass8(ido, l1, source, destination, factor.Twiddles);
                        break;
                    case 3:
                        Pass3(
                            ido,
                            l1,
                            source,
                            destination,
                            factor.Twiddles,
                            permitPass3Avx);
                        break;
                    case 5:
                        Pass5(
                            ido,
                            l1,
                            source,
                            destination,
                            factor.Twiddles,
                            permitPass5Avx);
                        break;
                    case 7:
                        Pass7(ido, l1, source, destination, factor.Twiddles);
                        break;
                    case 11:
                        Pass11(
                            ido,
                            l1,
                            source,
                            destination,
                            factor.Twiddles,
                            permitPass11Avx);
                        break;
                    default:
                        throw new InvalidOperationException($"Unsupported complex FFT radix {factor.Radix}.");
                }

                (source, destination) = (destination, source);
                l1 *= factor.Radix;
            }

            return source;
        }

        private static int[] Factorize(int length)
        {
            var factors = new List<int>();
            int remaining = length;
            while ((remaining & 7) == 0)
            {
                factors.Add(8);
                remaining >>= 3;
            }

            while ((remaining & 3) == 0)
            {
                factors.Add(4);
                remaining >>= 2;
            }

            if ((remaining & 1) == 0)
            {
                remaining >>= 1;
                factors.Add(2);
                (factors[0], factors[^1]) = (factors[^1], factors[0]);
            }

            for (int divisor = 3;
                divisor <= remaining / divisor;
                divisor += 2)
            {
                while (remaining % divisor == 0)
                {
                    if (divisor > 11)
                    {
                        throw new ArgumentException(
                            "Only complex FFT radices up to 11 are supported.",
                            nameof(length));
                    }

                    factors.Add(divisor);
                    remaining /= divisor;
                }
            }

            if (remaining > 1)
            {
                if (remaining > 11)
                {
                    throw new ArgumentException(
                        "Only complex FFT radices up to 11 are supported.",
                        nameof(length));
                }

                factors.Add(remaining);
            }

            return factors.ToArray();
        }

        private static Factor[] BuildFactors(
            int length,
            int[] radices,
            SinCos2PiByN twiddle,
            int rootFactor)
        {
            var factors = new Factor[radices.Length];
            int l1 = 1;
            for (int factorIndex = 0; factorIndex < factors.Length; factorIndex++)
            {
                int radix = radices[factorIndex];
                int ido = length / (l1 * radix);
                var values = new Value[(radix - 1) * (ido - 1)];
                for (int j = 1; j < radix; j++)
                {
                    for (int i = 1; i < ido; i++)
                    {
                        values[((j - 1) * (ido - 1)) + i - 1] = twiddle.Get(rootFactor * j * l1 * i);
                    }
                }

                factors[factorIndex] = new Factor(radix, values);
                l1 *= radix;
            }

            return factors;
        }

        private static Value Twiddle(Value[] values, int x, int i, int ido)
            => values[(i - 1) + (x * (ido - 1))];

        private static int InputIndex(int a, int b, int c, int ido, int radix)
            => a + (ido * (b + (radix * c)));

        private static int OutputIndex(int a, int b, int c, int ido, int l1)
            => a + (ido * (b + (l1 * c)));
    }
}
