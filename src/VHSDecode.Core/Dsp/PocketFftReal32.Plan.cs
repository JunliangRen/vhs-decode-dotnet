// Float32 mixed-radix real FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.
using System.Buffers;

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftReal32
{
    private sealed partial class Plan
    {
        private readonly Factor[] _factors;
        private readonly int _length;
        private readonly UnityRoots _roots;

        internal Plan(int length)
        {
            _length = length;
            _roots = new UnityRoots(length);
            int[] radices = Factorize(length);
            _factors = BuildFactors(length, radices, _roots);
        }

        internal Complex32[] Forward(ReadOnlySpan<float> input)
        {
            float[] packed = ArrayPool<float>.Shared.Rent(_length);
            try
            {
                input.CopyTo(packed);
                ExecuteForward(packed);
                var output = new Complex32[(_length / 2) + 1];
                output[0] = new Complex32(packed[0], 0.0f);
                for (int i = 1; i < output.Length - 1; i++)
                {
                    output[i] = new Complex32(
                        packed[(2 * i) - 1],
                        packed[2 * i]);
                }

                output[^1] = new Complex32(packed[_length - 1], 0.0f);
                return output;
            }
            finally
            {
                ArrayPool<float>.Shared.Return(packed);
            }
        }

        internal void Forward(
            ReadOnlySpan<float> input,
            float[] packed,
            Span<Complex32> output)
        {
            input.CopyTo(packed);
            ExecuteForward(packed);
            output[0] = new Complex32(packed[0], 0.0f);
            for (int i = 1; i < output.Length - 1; i++)
            {
                output[i] = new Complex32(
                    packed[(2 * i) - 1],
                    packed[2 * i]);
            }

            output[^1] = new Complex32(packed[_length - 1], 0.0f);
        }

        internal Complex32[] ForwardDucc(
            ReadOnlySpan<float> input,
            int workerThreads = 1)
            => _length > 1000
                ? ForwardComplexified(input, workerThreads)
                : Forward(input);

        internal void ForwardDucc(
            ReadOnlySpan<float> input,
            Complex32[] complexInput,
            Complex32[] transformScratch,
            Span<Complex32> output,
            int workerThreads)
        {
            if (_length > 1000)
            {
                ForwardComplexified(
                    input,
                    complexInput,
                    transformScratch,
                    output,
                    workerThreads);
                return;
            }

            Forward(input).CopyTo(output);
        }

        internal float[] Inverse(ReadOnlySpan<Complex32> input)
        {
            var packed = new float[_length];
            packed[0] = input[0].Real;
            for (int i = 1; i < input.Length - 1; i++)
            {
                packed[(2 * i) - 1] = input[i].Real;
                packed[2 * i] = input[i].Imaginary;
            }

            packed[^1] = input[^1].Real;
            ExecuteBackward(packed, 1.0f / _length);
            return packed;
        }

        internal void Inverse(
            ReadOnlySpan<Complex32> input,
            float[] output)
        {
            output[0] = input[0].Real;
            for (int i = 1; i < input.Length - 1; i++)
            {
                output[(2 * i) - 1] = input[i].Real;
                output[2 * i] = input[i].Imaginary;
            }

            output[^1] = input[^1].Real;
            ExecuteBackward(output, 1.0f / _length);
        }

        internal float[] InverseDucc(
            ReadOnlySpan<Complex32> input,
            int workerThreads = 1)
            => _length > 1000
                ? InverseComplexified(input, workerThreads)
                : Inverse(input);

        internal void InverseDucc(
            Complex32[] input,
            Complex32[] complexInput,
            Complex32[] transformScratch,
            Span<float> output,
            int workerThreads)
        {
            if (_length > 1000)
            {
                InverseComplexified(
                    input,
                    complexInput,
                    transformScratch,
                    output,
                    workerThreads);
                return;
            }

            Inverse(input).CopyTo(output);
        }

        private void ExecuteForward(float[] data)
        {
            float[] scratch = ArrayPool<float>.Shared.Rent(_length);
            try
            {
                float[] source = data;
                float[] destination = scratch;
                int l1 = _length;
                for (int pass = 0; pass < _factors.Length; pass++)
                {
                    Factor factor = _factors[_factors.Length - pass - 1];
                    int ido = _length / l1;
                    l1 /= factor.Radix;
                    bool generic = false;
                    if (factor.Radix == 4)
                    {
                        Radix4Forward(
                            ido,
                            l1,
                            source,
                            destination,
                            factor.Twiddles);
                    }
                    else if (factor.Radix == 2)
                    {
                        Radix2Forward(
                            ido,
                            l1,
                            source,
                            destination,
                            factor.Twiddles);
                    }
                    else if (factor.Radix == 3)
                    {
                        Radix3Forward(
                            ido,
                            l1,
                            source,
                            destination,
                            factor.Twiddles);
                    }
                    else if (factor.Radix == 5)
                    {
                        Radix5Forward(
                            ido,
                            l1,
                            source,
                            destination,
                            factor.Twiddles);
                    }
                    else
                    {
                        RadixGenericForward(
                            ido,
                            factor.Radix,
                            l1,
                            source,
                            destination,
                            factor.Twiddles,
                            factor.GenericTwiddles);
                        generic = true;
                    }

                    if (!generic)
                    {
                        (source, destination) = (destination, source);
                    }
                }

                if (!ReferenceEquals(source, data))
                {
                    source.AsSpan(0, _length).CopyTo(data);
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(scratch);
            }
        }

        private void ExecuteBackward(float[] data, float normalization)
        {
            float[] scratch = ArrayPool<float>.Shared.Rent(_length);
            try
            {
                float[] source = data;
                float[] destination = scratch;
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
                            factor.Twiddles);
                    }
                    else if (factor.Radix == 2)
                    {
                        Radix2Backward(
                            ido,
                            l1,
                            source,
                            destination,
                            factor.Twiddles);
                    }
                    else if (factor.Radix == 3)
                    {
                        Radix3Backward(
                            ido,
                            l1,
                            source,
                            destination,
                            factor.Twiddles);
                    }
                    else if (factor.Radix == 5)
                    {
                        Radix5Backward(
                            ido,
                            l1,
                            source,
                            destination,
                            factor.Twiddles);
                    }
                    else
                    {
                        RadixGenericBackward(
                            ido,
                            factor.Radix,
                            l1,
                            source,
                            destination,
                            factor.Twiddles,
                            factor.GenericTwiddles);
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
                ArrayPool<float>.Shared.Return(scratch);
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

            for (int divisor = 3;
                divisor <= remaining / divisor;
                divisor += 2)
            {
                while (remaining % divisor == 0)
                {
                    if (divisor > 11)
                    {
                        throw new ArgumentException(
                            "Only real FFT radices up to 11 are supported.",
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
                        "Only real FFT radices up to 11 are supported.",
                        nameof(length));
                }

                factors.Add(remaining);
            }

            return factors.ToArray();
        }

        private static Factor[] BuildFactors(
            int length,
            int[] radices,
            UnityRoots roots)
        {
            var factors = new Factor[radices.Length];
            int l1 = 1;
            for (int factorIndex = 0;
                factorIndex < factors.Length;
                factorIndex++)
            {
                int radix = radices[factorIndex];
                int ido = length / (radix * l1);
                float[] twiddles = factorIndex == radices.Length - 1
                    ? []
                    : new float[(radix - 1) * (ido - 1)];
                for (int j = 1; j < radix; j++)
                {
                    for (int i = 1; i <= (ido - 1) / 2; i++)
                    {
                        FloatTwiddle value = roots.Get(j * l1 * i);
                        int offset = ((j - 1) * (ido - 1))
                            + (2 * i)
                            - 2;
                        twiddles[offset] = value.Real;
                        twiddles[offset + 1] = value.Imaginary;
                    }
                }

                float[] genericTwiddles = radix > 5
                    ? new float[2 * radix]
                    : [];
                if (radix > 5)
                {
                    genericTwiddles[0] = 1.0f;
                    genericTwiddles[1] = 0.0f;
                    for (int i = 2, inverse = (2 * radix) - 2;
                        i <= inverse;
                        i += 2, inverse -= 2)
                    {
                        FloatTwiddle value = roots.Get(
                            (i / 2) * (length / radix));
                        genericTwiddles[i] = value.Real;
                        genericTwiddles[i + 1] = value.Imaginary;
                        genericTwiddles[inverse] = value.Real;
                        genericTwiddles[inverse + 1] =
                            -value.Imaginary;
                    }
                }

                factors[factorIndex] = new Factor(
                    radix,
                    twiddles,
                    genericTwiddles);
                l1 *= radix;
            }

            return factors;
        }

        private static void MultiplyConjugate(
            float c,
            float d,
            float e,
            float f,
            out float real,
            out float imaginary)
        {
            real = (c * e) + (d * f);
            imaginary = (c * f) - (d * e);
        }

        private static void Pair(
            out float sum,
            out float difference,
            float left,
            float right)
        {
            sum = left + right;
            difference = left - right;
        }

        private static void Rearrange(
            ref float firstReal,
            ref float firstImaginary,
            ref float secondReal,
            ref float secondImaginary)
        {
            float sumReal = firstReal + secondReal;
            float differenceReal = secondReal - firstReal;
            float sumImaginary = firstImaginary + secondImaginary;
            float differenceImaginary =
                firstImaginary - secondImaginary;
            firstReal = sumReal;
            firstImaginary = sumImaginary;
            secondReal = differenceImaginary;
            secondImaginary = differenceReal;
        }

        private static void MinusPlusInPlace(
            ref float left,
            ref float right)
        {
            float originalLeft = left;
            left -= right;
            right = originalLeft + right;
        }

        private static int GenericPacked(
            int a,
            int b,
            int c,
            int ido,
            int radix)
            => a + (ido * (b + (radix * c)));

        private static int GenericC1(
            int a,
            int b,
            int c,
            int ido,
            int l1)
            => a + (ido * (b + (l1 * c)));

        private static int GenericC2(
            int a,
            int b,
            int flattenedLength)
            => a + (flattenedLength * b);

        private static int ForwardInput(
            int a,
            int b,
            int c,
            int ido,
            int l1)
            => a + (ido * (b + (l1 * c)));

        private static int ForwardOutput(int a, int b, int c, int ido)
            => a + (ido * (b + (4 * c)));

        private static int ForwardOutput(
            int a,
            int b,
            int c,
            int ido,
            int radix)
            => a + (ido * (b + (radix * c)));

        private static int BackwardInput(int a, int b, int c, int ido)
            => a + (ido * (b + (4 * c)));

        private static int BackwardInput(
            int a,
            int b,
            int c,
            int ido,
            int radix)
            => a + (ido * (b + (radix * c)));

        private static int BackwardOutput(
            int a,
            int b,
            int c,
            int ido,
            int l1)
            => a + (ido * (b + (l1 * c)));
    }
}
