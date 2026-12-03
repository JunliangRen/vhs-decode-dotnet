// Radix-2/4/8 complex FFT adapted from pocketfft's BSD-3-Clause implementation.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.InteropServices;

namespace VHSDecode.Core.Dsp;

public static partial class PocketFftComplex
{
    private readonly record struct Factor(int Radix, Value[] Twiddles);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Value(double Real, double Imaginary);

    private sealed partial class Plan
    {
        private readonly int _length;
        private readonly Factor[] _factors;
        private readonly bool _hasVectorizedPass8;
        private readonly double _maximumPass8AvxInputMagnitude;

        public Plan(int length)
            : this(length, length)
        {
        }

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
                new SinCos2PiByN(rootLength),
                rootLength / length);
            int l1 = 1;
            bool hasVectorizedPass8 = false;
            double maximumPass8AvxInputMagnitude = double.MaxValue;
            foreach (Factor factor in _factors)
            {
                int ido = length / (factor.Radix * l1);
                hasVectorizedPass8 |= factor.Radix == 8 && ido >= 3;
                maximumPass8AvxInputMagnitude /= 4.0 * factor.Radix;
                l1 *= factor.Radix;
            }

            _hasVectorizedPass8 = hasVectorizedPass8;
            _maximumPass8AvxInputMagnitude = maximumPass8AvxInputMagnitude;
        }

        public Complex[] Transform(ReadOnlySpan<Complex> input, bool forward)
            => Transform(input, forward, permitAvx: true);

        public Complex[] Transform(
            ReadOnlySpan<Complex> input,
            bool forward,
            bool permitAvx)
        {
            var output = new Complex[_length];
            Transform(input, output, forward, permitAvx);
            return output;
        }

        public void Transform(ReadOnlySpan<Complex> input, Span<Complex> output, bool forward)
            => Transform(input, output, forward, permitAvx: true);

        public Complex[] TransformOwned(
            Complex[] input,
            Complex[] scratch,
            bool forward)
        {
            if (input.Length != _length)
            {
                throw new ArgumentException(
                    "FFT input length does not match the plan length.",
                    nameof(input));
            }

            if (scratch.Length != _length)
            {
                throw new ArgumentException(
                    "FFT scratch length does not match the plan length.",
                    nameof(scratch));
            }

            System.Diagnostics.Debug.Assert(
                Unsafe.SizeOf<Complex>() == Unsafe.SizeOf<Value>());
            Span<Value> inputValues = MemoryMarshal.Cast<Complex, Value>(input);
            Span<Value> scratchValues = MemoryMarshal.Cast<Complex, Value>(scratch);
            Span<Value> transformed = Execute(
                inputValues,
                scratchValues,
                forward,
                forward ? 1.0 : 1.0 / _length,
                permitAvx: true);
            if (transformed.Overlaps(inputValues, out int inputOffset)
                && inputOffset == 0)
            {
                return input;
            }

            System.Diagnostics.Debug.Assert(
                transformed.Overlaps(scratchValues, out int scratchOffset)
                && scratchOffset == 0
                && transformed.Length == scratchValues.Length);
            return scratch;
        }

        private void Transform(
            ReadOnlySpan<Complex> input,
            Span<Complex> output,
            bool forward,
            bool permitAvx)
        {
            if (input.Length != _length)
            {
                throw new ArgumentException("FFT input length does not match the plan length.", nameof(input));
            }

            if (output.Length != _length)
            {
                throw new ArgumentException("FFT output length does not match the plan length.", nameof(output));
            }

            Value[] scratchBuffer = EnsureCapacity(ref _planScratch, _length);
            System.Diagnostics.Debug.Assert(
                Unsafe.SizeOf<Complex>() == Unsafe.SizeOf<Value>());
            Span<Value> outputValues = MemoryMarshal.Cast<Complex, Value>(output);
            Span<Value> scratch = scratchBuffer.AsSpan(0, _length);
            bool evenPassCount = (_factors.Length & 1) == 0;
            Span<Value> source = evenPassCount ? outputValues : scratch;
            Span<Value> destination = evenPassCount ? scratch : outputValues;
            MemoryMarshal.Cast<Complex, Value>(input).CopyTo(source);

            Span<Value> transformed = Execute(
                source,
                destination,
                forward,
                forward ? 1.0 : 1.0 / _length,
                permitAvx);
            System.Diagnostics.Debug.Assert(
                transformed.Overlaps(outputValues, out int outputOffset)
                && outputOffset == 0
                && transformed.Length == outputValues.Length);
        }

        public void TransformReal(ReadOnlySpan<double> input, Span<Complex> output)
            => TransformReal(
                input,
                output,
                permitStagingAvx: true,
                permitTransformAvx: true);

        public void TransformReal(
            ReadOnlySpan<double> input,
            Span<Complex> output,
            bool permitStagingAvx,
            bool permitTransformAvx)
        {
            if (input.Length != _length)
            {
                throw new ArgumentException("FFT input length does not match the plan length.", nameof(input));
            }

            if (output.Length != _length)
            {
                throw new ArgumentException("FFT output length does not match the plan length.", nameof(output));
            }

            Value[] scratchBuffer = EnsureCapacity(ref _planScratch, _length);
            System.Diagnostics.Debug.Assert(
                Unsafe.SizeOf<Complex>() == Unsafe.SizeOf<Value>());
            Span<Value> outputValues = MemoryMarshal.Cast<Complex, Value>(output);
            Span<Value> scratch = scratchBuffer.AsSpan(0, _length);
            bool evenPassCount = (_factors.Length & 1) == 0;
            bool overlappingRealStorage = evenPassCount
                && MemoryMarshal.AsBytes(input).Overlaps(MemoryMarshal.AsBytes(output));
            Span<Value> source = evenPassCount && !overlappingRealStorage
                ? outputValues
                : scratch;
            Span<Value> destination = source.Overlaps(outputValues)
                ? scratch
                : outputValues;
            StageRealInput(input, source, permitStagingAvx);

            Span<Value> transformed = Execute(
                source,
                destination,
                forward: true,
                normalization: 1.0,
                permitTransformAvx);
            if (overlappingRealStorage)
            {
                transformed.CopyTo(outputValues);
            }
            else
            {
                System.Diagnostics.Debug.Assert(
                    transformed.Overlaps(outputValues, out int outputOffset)
                    && outputOffset == 0
                    && transformed.Length == outputValues.Length);
            }
        }

        private static unsafe void StageRealInput(
            ReadOnlySpan<double> input,
            Span<Value> output,
            bool permitAvx)
        {
            int index = 0;
            if (permitAvx && Avx.IsSupported)
            {
                Span<double> outputComponents = MemoryMarshal.Cast<Value, double>(output);
                fixed (double* inputPointer = input)
                fixed (double* outputPointer = outputComponents)
                {
                    Vector256<double> zero = Vector256<double>.Zero;
                    for (; index <= input.Length - 4; index += 4)
                    {
                        Vector256<double> values = Avx.LoadVector256(inputPointer + index);
                        Vector256<double> low = Avx.UnpackLow(values, zero);
                        Vector256<double> high = Avx.UnpackHigh(values, zero);
                        int outputIndex = 2 * index;
                        Avx.Store(
                            outputPointer + outputIndex,
                            Avx.Permute2x128(low, high, 0x20));
                        Avx.Store(
                            outputPointer + outputIndex + 4,
                            Avx.Permute2x128(low, high, 0x31));
                    }
                }
            }

            for (; index < input.Length; index++)
            {
                output[index] = new Value(input[index], 0.0);
            }
        }

        private Span<Value> Execute(
            Span<Value> data,
            Span<Value> scratch,
            bool forward,
            double normalization,
            bool permitAvx)
        {
            System.Diagnostics.Debug.Assert(data.Length == _length);
            System.Diagnostics.Debug.Assert(scratch.Length == _length);
            System.Diagnostics.Debug.Assert(!data.Overlaps(scratch));
            Span<Value> source = data;
            Span<Value> destination = scratch;
            bool allowPass8Avx = permitAvx && CanUsePass8Avx(data);
            int l1 = 1;
            foreach (Factor factor in _factors)
            {
                int ido = _length / (factor.Radix * l1);
                switch (factor.Radix)
                {
                    case 2:
                        Pass2(ido, l1, source, destination, factor.Twiddles, forward);
                        break;
                    case 4:
                        Pass4(ido, l1, source, destination, factor.Twiddles, forward);
                        break;
                    case 8:
                        Pass8(
                            ido,
                            l1,
                            source,
                            destination,
                            factor.Twiddles,
                            forward,
                            allowPass8Avx);
                        break;
                    default:
                        throw new InvalidOperationException($"Unsupported complex FFT radix {factor.Radix}.");
                }

                Span<Value> previousSource = source;
                source = destination;
                destination = previousSource;
                l1 *= factor.Radix;
            }

            if (normalization != 1.0)
            {
                ScaleInPlace(source, normalization, permitAvx);
            }

            return source;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void ScaleInPlace(
            Span<Value> values,
            double scale,
            bool permitAvx)
        {
            ref Value valueStart = ref MemoryMarshal.GetReference(values);
            int index = 0;
            if (permitAvx && Avx.IsSupported)
            {
                Vector256<double> scaleVector = Vector256.Create(scale);
                int vectorizedEnd = values.Length & ~1;
                for (; index < vectorizedEnd; index += 2)
                {
                    StoreTwoValues(
                        ref valueStart,
                        index,
                        Avx.Multiply(
                            LoadTwoValues(ref valueStart, index),
                            scaleVector));
                }
            }

            for (; index < values.Length; index++)
            {
                ref Value value = ref Unsafe.Add(ref valueStart, index);
                value = Scale(value, scale);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private bool CanUsePass8Avx(ReadOnlySpan<Value> input)
        {
            if (!Avx.IsSupported || !_hasVectorizedPass8)
            {
                return false;
            }

            ReadOnlySpan<double> components = MemoryMarshal.Cast<Value, double>(input);
            ref double componentStart = ref MemoryMarshal.GetReference(components);
            Vector256<double> maximumMagnitude =
                Vector256.Create(_maximumPass8AvxInputMagnitude);
            int index = 0;
            for (; index + 15 < components.Length; index += 16)
            {
                Vector256<double> finite0 = Avx.Compare(
                    Avx.And(
                        Vector256.LoadUnsafe(ref componentStart, (nuint)index),
                        DoubleAbsoluteValueMask),
                    maximumMagnitude,
                    FloatComparisonMode.OrderedLessThanOrEqualNonSignaling);
                Vector256<double> finite1 = Avx.Compare(
                    Avx.And(
                        Vector256.LoadUnsafe(ref componentStart, (nuint)(index + 4)),
                        DoubleAbsoluteValueMask),
                    maximumMagnitude,
                    FloatComparisonMode.OrderedLessThanOrEqualNonSignaling);
                Vector256<double> finite2 = Avx.Compare(
                    Avx.And(
                        Vector256.LoadUnsafe(ref componentStart, (nuint)(index + 8)),
                        DoubleAbsoluteValueMask),
                    maximumMagnitude,
                    FloatComparisonMode.OrderedLessThanOrEqualNonSignaling);
                Vector256<double> finite3 = Avx.Compare(
                    Avx.And(
                        Vector256.LoadUnsafe(ref componentStart, (nuint)(index + 12)),
                        DoubleAbsoluteValueMask),
                    maximumMagnitude,
                    FloatComparisonMode.OrderedLessThanOrEqualNonSignaling);
                if (Avx.MoveMask(
                        Avx.And(Avx.And(finite0, finite1), Avx.And(finite2, finite3)))
                    != 0b1111)
                {
                    return false;
                }
            }

            for (; index < components.Length; index++)
            {
                if (!(Math.Abs(components[index]) <= _maximumPass8AvxInputMagnitude))
                {
                    return false;
                }
            }

            return true;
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

            if (remaining != 1)
            {
                throw new ArgumentException("Only power-of-two complex FFT lengths are supported.", nameof(length));
            }

            return factors.ToArray();
        }

        private static Factor[] BuildFactors(int length, int[] radices)
        {
            return BuildFactors(
                length,
                radices,
                new SinCos2PiByN(length),
                rootFactor: 1);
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
            => values[TwiddleIndex(x, i, ido)];

        private static int TwiddleIndex(int x, int i, int ido)
            => (i - 1) + (x * (ido - 1));

        private static int InputIndex(int a, int b, int c, int ido, int radix)
            => a + (ido * (b + (radix * c)));

        private static int OutputIndex(int a, int b, int c, int ido, int l1)
            => a + (ido * (b + (l1 * c)));
    }
}
