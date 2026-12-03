// Radix-2/4 real FFT adapted from pocketfft's BSD-3-Clause implementation.
using System.Buffers;
using System.Numerics;

namespace VHSDecode.Core.Dsp;

public static partial class PocketFftReal
{
    private sealed partial class Plan
    {
        private readonly int _length;
        private readonly Factor[] _factors;

        public Plan(int length)
        {
            _length = length;
            int[] radices = Factorize(length);
            _factors = BuildFactors(length, radices);
        }

        public void Forward(ReadOnlySpan<double> input, Complex[] output)
        {
            double[] first = ArrayPool<double>.Shared.Rent(_length);
            double[] second;
            try
            {
                second = ArrayPool<double>.Shared.Rent(_length);
            }
            catch
            {
                ArrayPool<double>.Shared.Return(first);
                throw;
            }

            double[]? packed = null;
            try
            {
                packed = ExecuteForward(input, first, second);
                WriteForwardOutput(packed, output);
            }
            finally
            {
                // Return the final, recently read buffer last to preserve the prior pool/cache order.
                if (ReferenceEquals(packed, second))
                {
                    ArrayPool<double>.Shared.Return(first);
                    ArrayPool<double>.Shared.Return(second);
                }
                else
                {
                    ArrayPool<double>.Shared.Return(second);
                    ArrayPool<double>.Shared.Return(first);
                }
            }
        }

        public void ForwardOwned(double[] input, Complex[] output)
            => ForwardOwnedCore(input, output);

        private void ForwardOwnedCore(double[] packed, Complex[] output)
        {
            ExecuteForward(packed);
            WriteForwardOutput(packed, output);
        }

        private void WriteForwardOutput(ReadOnlySpan<double> packed, Complex[] output)
        {
            output[0] = new Complex(packed[0], 0.0);
            int outputLength = (_length / 2) + 1;
            for (int i = 1; i < outputLength - 1; i++)
            {
                output[i] = new Complex(packed[(2 * i) - 1], packed[2 * i]);
            }

            output[outputLength - 1] = new Complex(packed[_length - 1], 0.0);
        }

        private double[] ExecuteForward(
            ReadOnlySpan<double> input,
            double[] first,
            double[] second)
        {
            int l1 = _length;
            Factor firstFactor = _factors[^1];
            l1 /= firstFactor.Radix;
            if (firstFactor.Radix == 4)
            {
                Radix4ForwardFirstPass(input, l1, first);
            }
            else
            {
                Radix2ForwardFirstPass(input, l1, first);
            }

            double[] source = first;
            double[] destination = second;
            for (int pass = 1; pass < _factors.Length; pass++)
            {
                Factor factor = _factors[_factors.Length - pass - 1];
                int ido = _length / l1;
                l1 /= factor.Radix;
                if (factor.Radix == 4)
                {
                    Radix4Forward(ido, l1, source, destination, factor.Twiddles);
                }
                else
                {
                    Radix2Forward(ido, l1, source, destination, factor.Twiddles);
                }

                (source, destination) = (destination, source);
            }

            return source;
        }

        public void Inverse(ReadOnlySpan<Complex> input, double[] output)
            => Inverse(input, output, permitAvx: true);

        public void Inverse(
            ReadOnlySpan<Complex> input,
            double[] output,
            bool permitAvx)
        {
            output[0] = input[0].Real;
            for (int i = 1; i < input.Length - 1; i++)
            {
                output[(2 * i) - 1] = input[i].Real;
                output[2 * i] = input[i].Imaginary;
            }

            output[_length - 1] = input[^1].Real;
            ExecuteBackward(output, 1.0 / _length, permitAvx);
        }

        private void ExecuteForward(double[] data)
        {
            double[] scratch = ArrayPool<double>.Shared.Rent(_length);
            try
            {
                double[] source = data;
                double[] destination = scratch;
                int l1 = _length;
                for (int pass = 0; pass < _factors.Length; pass++)
                {
                    Factor factor = _factors[_factors.Length - pass - 1];
                    int ido = _length / l1;
                    l1 /= factor.Radix;
                    if (factor.Radix == 4)
                    {
                        Radix4Forward(ido, l1, source, destination, factor.Twiddles);
                    }
                    else
                    {
                        Radix2Forward(ido, l1, source, destination, factor.Twiddles);
                    }

                    (source, destination) = (destination, source);
                }

                if (!ReferenceEquals(source, data))
                {
                    source.AsSpan(0, _length).CopyTo(data);
                }
            }
            finally
            {
                ArrayPool<double>.Shared.Return(scratch);
            }
        }

        private void ExecuteBackward(
            double[] data,
            double normalization,
            bool permitAvx)
        {
            double[] scratch = ArrayPool<double>.Shared.Rent(_length);
            try
            {
                double[] source = data;
                double[] destination = scratch;
                int l1 = 1;
                foreach (Factor factor in _factors)
                {
                    int ido = _length / (factor.Radix * l1);
                    if (factor.Radix == 4)
                    {
                        Radix4Backward(
                            ido,
                            l1,
                            source,
                            destination,
                            factor.Twiddles,
                            permitAvx);
                    }
                    else
                    {
                        Radix2Backward(ido, l1, source, destination, factor.Twiddles);
                    }

                    (source, destination) = (destination, source);
                    l1 *= factor.Radix;
                }

                for (int i = 0; i < _length; i++)
                {
                    data[i] = normalization * source[i];
                }
            }
            finally
            {
                ArrayPool<double>.Shared.Return(scratch);
            }
        }

        private static int[] Factorize(int length)
        {
            var factors = new List<int>();
            int remaining = length;
            while (remaining % 4 == 0)
            {
                factors.Add(4);
                remaining >>= 2;
            }

            if (remaining % 2 == 0)
            {
                remaining >>= 1;
                factors.Add(2);
                (factors[0], factors[^1]) = (factors[^1], factors[0]);
            }

            if (remaining != 1)
            {
                throw new ArgumentException("Only power-of-two real FFT lengths are supported.", nameof(length));
            }

            return factors.ToArray();
        }

        private static Factor[] BuildFactors(int length, int[] radices)
        {
            var factors = new Factor[radices.Length];
            var twiddle = new SinCos2PiByN(length);
            int l1 = 1;
            for (int k = 0; k < radices.Length; k++)
            {
                int radix = radices[k];
                int ido = length / (l1 * radix);
                double[] values = k == radices.Length - 1
                    ? []
                    : new double[(radix - 1) * (ido - 1)];
                for (int j = 1; j < radix; j++)
                {
                    for (int i = 1; i <= (ido - 1) / 2; i++)
                    {
                        Twiddle value = twiddle.Get(j * l1 * i);
                        int offset = ((j - 1) * (ido - 1)) + (2 * i) - 2;
                        values[offset] = value.Real;
                        values[offset + 1] = value.Imaginary;
                    }
                }

                factors[k] = new Factor(radix, values);
                l1 *= radix;
            }

            return factors;
        }
    }
}
