// Radix-2/4/8 complex FFT adapted from pocketfft's BSD-3-Clause implementation.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.InteropServices;

namespace VHSDecode.Core.Dsp;

public static partial class PocketFftComplex
{
    private interface IPass8Direction
    {
        static abstract Value SpecialMultiply(Value left, Value right);

        static abstract Vector256<double> SpecialMultiply(
            Vector256<double> left,
            Vector256<double> right);

        static abstract Value RotateX90(Value value);

        static abstract Vector256<double> RotateX90(Vector256<double> value);

        static abstract Value RotateX45(Value value);

        static abstract Vector256<double> RotateX45(Vector256<double> value);

        static abstract Value RotateX135(Value value);

        static abstract Vector256<double> RotateX135(Vector256<double> value);
    }

    private readonly struct ForwardPass8Direction : IPass8Direction
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Value SpecialMultiply(Value left, Value right)
            => new(
                (left.Real * right.Real) + (left.Imaginary * right.Imaginary),
                (left.Imaginary * right.Real) - (left.Real * right.Imaginary));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> SpecialMultiply(
            Vector256<double> left,
            Vector256<double> right)
        {
            Vector256<double> products = Avx.Multiply(left, right);
            Vector256<double> real = Avx.Add(
                products,
                Avx.Permute(products, SwapComplexComponents));
            Vector256<double> crossProducts = Avx.Multiply(
                left,
                Avx.Permute(right, SwapComplexComponents));
            Vector256<double> imaginary = Avx.Subtract(
                crossProducts,
                Avx.Permute(crossProducts, SwapComplexComponents));
            return Avx.Blend(real, imaginary, SelectImaginaryComponents);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Value RotateX90(Value value)
            => new(value.Imaginary, -value.Real);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> RotateX90(Vector256<double> value)
            => Avx.Xor(
                Avx.Permute(value, SwapComplexComponents),
                NegateOddComponents);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Value RotateX45(Value value)
        {
            return new Value(
                Pass8HalfSqrt2 * (value.Real + value.Imaginary),
                Pass8HalfSqrt2 * (value.Imaginary - value.Real));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> RotateX45(Vector256<double> value)
        {
            Vector256<double> swapped = Avx.Permute(value, SwapComplexComponents);
            return Avx.Multiply(
                Pass8HalfSqrt2Vector,
                Avx.Blend(
                    Avx.Add(value, swapped),
                    Avx.Subtract(value, swapped),
                    SelectImaginaryComponents));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Value RotateX135(Value value)
        {
            return new Value(
                Pass8HalfSqrt2 * (value.Imaginary - value.Real),
                Pass8HalfSqrt2 * (-value.Real - value.Imaginary));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> RotateX135(Vector256<double> value)
        {
            Vector256<double> swapped = Avx.Permute(value, SwapComplexComponents);
            Vector256<double> difference = Avx.Subtract(swapped, value);
            Vector256<double> negativeSum = Avx.Subtract(
                Avx.Xor(swapped, NegateAllComponents),
                value);
            return Avx.Multiply(
                Pass8HalfSqrt2Vector,
                Avx.Blend(difference, negativeSum, SelectImaginaryComponents));
        }
    }

    private readonly struct BackwardPass8Direction : IPass8Direction
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Value SpecialMultiply(Value left, Value right)
            => new(
                (left.Real * right.Real) - (left.Imaginary * right.Imaginary),
                (left.Real * right.Imaginary) + (left.Imaginary * right.Real));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> SpecialMultiply(
            Vector256<double> left,
            Vector256<double> right)
        {
            Vector256<double> products = Avx.Multiply(left, right);
            Vector256<double> real = Avx.Subtract(
                products,
                Avx.Permute(products, SwapComplexComponents));
            Vector256<double> crossProducts = Avx.Multiply(
                left,
                Avx.Permute(right, SwapComplexComponents));
            Vector256<double> crossSum = Avx.Add(
                crossProducts,
                Avx.Permute(crossProducts, SwapComplexComponents));
            Vector256<double> imaginary = Avx.Permute(
                crossSum,
                SwapComplexComponents);
            return Avx.Blend(real, imaginary, SelectImaginaryComponents);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Value RotateX90(Value value)
            => new(-value.Imaginary, value.Real);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> RotateX90(Vector256<double> value)
            => Avx.Xor(
                Avx.Permute(value, SwapComplexComponents),
                NegateEvenComponents);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Value RotateX45(Value value)
        {
            return new Value(
                Pass8HalfSqrt2 * (value.Real - value.Imaginary),
                Pass8HalfSqrt2 * (value.Imaginary + value.Real));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> RotateX45(Vector256<double> value)
        {
            Vector256<double> swapped = Avx.Permute(value, SwapComplexComponents);
            return Avx.Multiply(
                Pass8HalfSqrt2Vector,
                Avx.Blend(
                    Avx.Subtract(value, swapped),
                    Avx.Add(value, swapped),
                    SelectImaginaryComponents));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Value RotateX135(Value value)
        {
            return new Value(
                Pass8HalfSqrt2 * (-value.Real - value.Imaginary),
                Pass8HalfSqrt2 * (value.Real - value.Imaginary));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> RotateX135(Vector256<double> value)
        {
            Vector256<double> swapped = Avx.Permute(value, SwapComplexComponents);
            Vector256<double> negativeSum = Avx.Subtract(
                Avx.Xor(value, NegateAllComponents),
                swapped);
            Vector256<double> difference = Avx.Subtract(swapped, value);
            return Avx.Multiply(
                Pass8HalfSqrt2Vector,
                Avx.Blend(negativeSum, difference, SelectImaginaryComponents));
        }
    }

    private sealed partial class Plan
    {
        private static void Pass8(
            int ido,
            int l1,
            ReadOnlySpan<Value> input,
            Span<Value> output,
            Value[] twiddles,
            bool forward,
            bool allowAvx)
        {
            if (forward)
            {
                Pass8Core<ForwardPass8Direction>(
                    ido,
                    l1,
                    input,
                    output,
                    twiddles,
                    allowAvx);
            }
            else
            {
                Pass8Core<BackwardPass8Direction>(
                    ido,
                    l1,
                    input,
                    output,
                    twiddles,
                    allowAvx);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Pass8Core<TDirection>(
            int ido,
            int l1,
            ReadOnlySpan<Value> input,
            Span<Value> output,
            Value[] twiddles,
            bool allowAvx)
            where TDirection : struct, IPass8Direction
        {
            int outputStride = ido * l1;
            // Plan construction guarantees every unchecked radix-8 access is in range.
            System.Diagnostics.Debug.Assert((long)ido * l1 * 8 <= input.Length);
            System.Diagnostics.Debug.Assert((long)ido * l1 * 8 <= output.Length);
            System.Diagnostics.Debug.Assert((long)(ido - 1) * 7 <= twiddles.Length);
            System.Diagnostics.Debug.Assert(Unsafe.SizeOf<Value>() == 2 * sizeof(double));
            ref Value inputStart = ref MemoryMarshal.GetReference(input);
            ref Value outputStart = ref MemoryMarshal.GetReference(output);
            ref Value twiddleStart = ref MemoryMarshal.GetArrayDataReference(twiddles);
            for (int k = 0; k < l1; k++)
            {
                int inputBase = ido * 8 * k;
                int outputBase = ido * k;
                Pass8FirstIndex<TDirection>(
                    input,
                    output,
                    inputBase,
                    outputBase,
                    ido,
                    outputStride);
                int i = 1;
                if (allowAvx)
                {
                    int twiddleStride = ido - 1;
                    for (; i + 1 < ido; i += 2)
                    {
                        int inputIndex = inputBase + i;
                        Vector256<double> input1 =
                            LoadTwoValues(ref inputStart, inputIndex + ido);
                        Vector256<double> input5 =
                            LoadTwoValues(ref inputStart, inputIndex + (5 * ido));
                        Vector256<double> input3 =
                            LoadTwoValues(ref inputStart, inputIndex + (3 * ido));
                        Vector256<double> input7 =
                            LoadTwoValues(ref inputStart, inputIndex + (7 * ido));
                        Vector256<double> input0 =
                            LoadTwoValues(ref inputStart, inputIndex);
                        Vector256<double> input4 =
                            LoadTwoValues(ref inputStart, inputIndex + (4 * ido));
                        Vector256<double> input2 =
                            LoadTwoValues(ref inputStart, inputIndex + (2 * ido));
                        Vector256<double> input6 =
                            LoadTwoValues(ref inputStart, inputIndex + (6 * ido));
                        Pair(
                            out Vector256<double> a1,
                            out Vector256<double> a5,
                            input1,
                            input5);
                        Pair(
                            out Vector256<double> a3,
                            out Vector256<double> a7,
                            input3,
                            input7);
                        a7 = TDirection.RotateX90(a7);
                        PairInPlace(ref a1, ref a3);
                        a3 = TDirection.RotateX90(a3);
                        PairInPlace(ref a5, ref a7);
                        a5 = TDirection.RotateX45(a5);
                        a7 = TDirection.RotateX135(a7);
                        Pair(
                            out Vector256<double> a0,
                            out Vector256<double> a4,
                            input0,
                            input4);
                        Pair(
                            out Vector256<double> a2,
                            out Vector256<double> a6,
                            input2,
                            input6);
                        PairInPlace(ref a0, ref a2);

                        int outputIndex = outputBase + i;
                        int twiddleIndex = i - 1;
                        StoreTwoValues(ref outputStart, outputIndex, Avx.Add(a0, a1));
                        StoreTwoValues(
                            ref outputStart,
                            outputIndex + (4 * outputStride),
                            TDirection.SpecialMultiply(
                                Avx.Subtract(a0, a1),
                                LoadTwoValues(
                                    ref twiddleStart,
                                    twiddleIndex + (3 * twiddleStride))));
                        StoreTwoValues(
                            ref outputStart,
                            outputIndex + (2 * outputStride),
                            TDirection.SpecialMultiply(
                                Avx.Add(a2, a3),
                                LoadTwoValues(
                                    ref twiddleStart,
                                    twiddleIndex + twiddleStride)));
                        StoreTwoValues(
                            ref outputStart,
                            outputIndex + (6 * outputStride),
                            TDirection.SpecialMultiply(
                                Avx.Subtract(a2, a3),
                                LoadTwoValues(
                                    ref twiddleStart,
                                    twiddleIndex + (5 * twiddleStride))));
                        a6 = TDirection.RotateX90(a6);
                        PairInPlace(ref a4, ref a6);
                        StoreTwoValues(
                            ref outputStart,
                            outputIndex + outputStride,
                            TDirection.SpecialMultiply(
                                Avx.Add(a4, a5),
                                LoadTwoValues(ref twiddleStart, twiddleIndex)));
                        StoreTwoValues(
                            ref outputStart,
                            outputIndex + (5 * outputStride),
                            TDirection.SpecialMultiply(
                                Avx.Subtract(a4, a5),
                                LoadTwoValues(
                                    ref twiddleStart,
                                    twiddleIndex + (4 * twiddleStride))));
                        StoreTwoValues(
                            ref outputStart,
                            outputIndex + (3 * outputStride),
                            TDirection.SpecialMultiply(
                                Avx.Add(a6, a7),
                                LoadTwoValues(
                                    ref twiddleStart,
                                    twiddleIndex + (2 * twiddleStride))));
                        StoreTwoValues(
                            ref outputStart,
                            outputIndex + (7 * outputStride),
                            TDirection.SpecialMultiply(
                                Avx.Subtract(a6, a7),
                                LoadTwoValues(
                                    ref twiddleStart,
                                    twiddleIndex + (6 * twiddleStride))));
                    }
                }

                for (; i < ido; i++)
                {
                    Pass8ScalarIndex<TDirection>(
                        i,
                        inputBase,
                        outputBase,
                        ido,
                        outputStride,
                        ref inputStart,
                        ref outputStart,
                        ref twiddleStart);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Pass8ScalarIndex<TDirection>(
            int i,
            int inputBase,
            int outputBase,
            int ido,
            int outputStride,
            ref Value inputStart,
            ref Value outputStart,
            ref Value twiddleStart)
            where TDirection : struct, IPass8Direction
        {
            int inputIndex = inputBase + i;
            Pair(
                out Value a1,
                out Value a5,
                Unsafe.Add(ref inputStart, inputIndex + ido),
                Unsafe.Add(ref inputStart, inputIndex + (5 * ido)));
            Pair(
                out Value a3,
                out Value a7,
                Unsafe.Add(ref inputStart, inputIndex + (3 * ido)),
                Unsafe.Add(ref inputStart, inputIndex + (7 * ido)));
            a7 = TDirection.RotateX90(a7);
            PairInPlace(ref a1, ref a3);
            a3 = TDirection.RotateX90(a3);
            PairInPlace(ref a5, ref a7);
            a5 = TDirection.RotateX45(a5);
            a7 = TDirection.RotateX135(a7);
            Pair(
                out Value a0,
                out Value a4,
                Unsafe.Add(ref inputStart, inputIndex),
                Unsafe.Add(ref inputStart, inputIndex + (4 * ido)));
            Pair(
                out Value a2,
                out Value a6,
                Unsafe.Add(ref inputStart, inputIndex + (2 * ido)),
                Unsafe.Add(ref inputStart, inputIndex + (6 * ido)));
            PairInPlace(ref a0, ref a2);
            int outputIndex = outputBase + i;
            Unsafe.Add(ref outputStart, outputIndex) = Add(a0, a1);
            Unsafe.Add(ref outputStart, outputIndex + (4 * outputStride)) =
                TDirection.SpecialMultiply(
                    Subtract(a0, a1),
                    Unsafe.Add(ref twiddleStart, TwiddleIndex(3, i, ido)));
            Unsafe.Add(ref outputStart, outputIndex + (2 * outputStride)) =
                TDirection.SpecialMultiply(
                    Add(a2, a3),
                    Unsafe.Add(ref twiddleStart, TwiddleIndex(1, i, ido)));
            Unsafe.Add(ref outputStart, outputIndex + (6 * outputStride)) =
                TDirection.SpecialMultiply(
                    Subtract(a2, a3),
                    Unsafe.Add(ref twiddleStart, TwiddleIndex(5, i, ido)));
            a6 = TDirection.RotateX90(a6);
            PairInPlace(ref a4, ref a6);
            Unsafe.Add(ref outputStart, outputIndex + outputStride) =
                TDirection.SpecialMultiply(
                    Add(a4, a5),
                    Unsafe.Add(ref twiddleStart, TwiddleIndex(0, i, ido)));
            Unsafe.Add(ref outputStart, outputIndex + (5 * outputStride)) =
                TDirection.SpecialMultiply(
                    Subtract(a4, a5),
                    Unsafe.Add(ref twiddleStart, TwiddleIndex(4, i, ido)));
            Unsafe.Add(ref outputStart, outputIndex + (3 * outputStride)) =
                TDirection.SpecialMultiply(
                    Add(a6, a7),
                    Unsafe.Add(ref twiddleStart, TwiddleIndex(2, i, ido)));
            Unsafe.Add(ref outputStart, outputIndex + (7 * outputStride)) =
                TDirection.SpecialMultiply(
                    Subtract(a6, a7),
                    Unsafe.Add(ref twiddleStart, TwiddleIndex(6, i, ido)));
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Pass8Terminal128<TDirection>(
            ReadOnlySpan<Value> input,
            Span<Value> output)
            where TDirection : struct, IPass8Direction
        {
            System.Diagnostics.Debug.Assert(input.Length == 128 && output.Length == 128);
            ref Value inputStart = ref MemoryMarshal.GetReference(input);
            ref Value outputStart = ref MemoryMarshal.GetReference(output);
            for (int k = 0; k < 16; k += 2)
            {
                int inputBase = 8 * k;
                // Keep the scalar Pass8FirstIndex arithmetic sequence. Independent
                // butterflies occupy the two128-bit halves; ido1 has no twiddles.
                Pair(
                    out Vector256<double> a1,
                    out Vector256<double> a5,
                    LoadAcrossButterflies(ref inputStart, inputBase + 1),
                    LoadAcrossButterflies(ref inputStart, inputBase + 5));
                Pair(
                    out Vector256<double> a3,
                    out Vector256<double> a7,
                    LoadAcrossButterflies(ref inputStart, inputBase + 3),
                    LoadAcrossButterflies(ref inputStart, inputBase + 7));
                PairInPlace(ref a1, ref a3);
                a3 = TDirection.RotateX90(a3);
                a7 = TDirection.RotateX90(a7);
                PairInPlace(ref a5, ref a7);
                a5 = TDirection.RotateX45(a5);
                a7 = TDirection.RotateX135(a7);
                Pair(
                    out Vector256<double> a0,
                    out Vector256<double> a4,
                    LoadAcrossButterflies(ref inputStart, inputBase),
                    LoadAcrossButterflies(ref inputStart, inputBase + 4));
                Pair(
                    out Vector256<double> a2,
                    out Vector256<double> a6,
                    LoadAcrossButterflies(ref inputStart, inputBase + 2),
                    LoadAcrossButterflies(ref inputStart, inputBase + 6));
                Pair(out Vector256<double> output0, out Vector256<double> output4, Avx.Add(a0, a2), a1);
                Pair(out Vector256<double> output2, out Vector256<double> output6, Avx.Subtract(a0, a2), a3);
                a6 = TDirection.RotateX90(a6);
                Pair(out Vector256<double> output1, out Vector256<double> output5, Avx.Add(a4, a6), a5);
                Pair(out Vector256<double> output3, out Vector256<double> output7, Avx.Subtract(a4, a6), a7);
                StoreTwoValues(ref outputStart, k, output0);
                StoreTwoValues(ref outputStart, k + 16, output1);
                StoreTwoValues(ref outputStart, k + 32, output2);
                StoreTwoValues(ref outputStart, k + 48, output3);
                StoreTwoValues(ref outputStart, k + 64, output4);
                StoreTwoValues(ref outputStart, k + 80, output5);
                StoreTwoValues(ref outputStart, k + 96, output6);
                StoreTwoValues(ref outputStart, k + 112, output7);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<double> LoadAcrossButterflies(ref Value start, int firstIndex)
        {
            ref byte lowerAddress = ref Unsafe.As<Value, byte>(ref Unsafe.Add(ref start, firstIndex));
            ref byte upperAddress = ref Unsafe.As<Value, byte>(ref Unsafe.Add(ref start, firstIndex + 8));
            Vector128<double> lower = Unsafe.ReadUnaligned<Vector128<double>>(ref lowerAddress);
            Vector128<double> upper = Unsafe.ReadUnaligned<Vector128<double>>(ref upperAddress);
            return Vector256.Create(lower, upper);
        }

        private static void Pass8FirstIndex<TDirection>(
            ReadOnlySpan<Value> input,
            Span<Value> output,
            int inputBase,
            int outputBase,
            int inputStride,
            int outputStride)
            where TDirection : struct, IPass8Direction
        {
            int input1 = inputBase + inputStride;
            int input2 = input1 + inputStride;
            int input3 = input2 + inputStride;
            int input4 = input3 + inputStride;
            int input5 = input4 + inputStride;
            int input6 = input5 + inputStride;
            int input7 = input6 + inputStride;
            Pair(
                out Value a1,
                out Value a5,
                input[input1],
                input[input5]);
            Pair(
                out Value a3,
                out Value a7,
                input[input3],
                input[input7]);
            PairInPlace(ref a1, ref a3);
            a3 = TDirection.RotateX90(a3);
            a7 = TDirection.RotateX90(a7);
            PairInPlace(ref a5, ref a7);
            a5 = TDirection.RotateX45(a5);
            a7 = TDirection.RotateX135(a7);
            Pair(
                out Value a0,
                out Value a4,
                input[inputBase],
                input[input4]);
            Pair(
                out Value a2,
                out Value a6,
                input[input2],
                input[input6]);
            Pair(out Value output0, out Value output4, Add(a0, a2), a1);
            Pair(out Value output2, out Value output6, Subtract(a0, a2), a3);
            a6 = TDirection.RotateX90(a6);
            Pair(out Value output1, out Value output5, Add(a4, a6), a5);
            Pair(out Value output3, out Value output7, Subtract(a4, a6), a7);
            output[outputBase] = output0;
            outputBase += outputStride;
            output[outputBase] = output1;
            outputBase += outputStride;
            output[outputBase] = output2;
            outputBase += outputStride;
            output[outputBase] = output3;
            outputBase += outputStride;
            output[outputBase] = output4;
            outputBase += outputStride;
            output[outputBase] = output5;
            outputBase += outputStride;
            output[outputBase] = output6;
            outputBase += outputStride;
            output[outputBase] = output7;
        }
    }
}
