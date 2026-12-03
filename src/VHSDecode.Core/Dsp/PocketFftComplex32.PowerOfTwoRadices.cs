// Float32 mixed-radix complex FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftComplex32
{
    private sealed partial class Plan
    {
        private static void Pass2(
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles)
        {
            for (int k = 0; k < l1; k++)
            {
                Value left = input[InputIndex(0, 0, k, ido, 2)];
                Value right = input[InputIndex(0, 1, k, ido, 2)];
                Pair(out Value sum, out Value difference, left, right);
                output[OutputIndex(0, k, 0, ido, l1)] = sum;
                output[OutputIndex(0, k, 1, ido, l1)] = difference;
                for (int i = 1; i < ido; i++)
                {
                    left = input[InputIndex(i, 0, k, ido, 2)];
                    right = input[InputIndex(i, 1, k, ido, 2)];
                    output[OutputIndex(i, k, 0, ido, l1)] = Add(left, right);
                    output[OutputIndex(i, k, 1, ido, l1)] = SpecialMultiply(
                        Subtract(left, right),
                        Twiddle(twiddles, 0, i, ido));
                }
            }
        }

        private static void Pass4(
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles)
        {
            for (int k = 0; k < l1; k++)
            {
                Pass4FirstIndex(ido, l1, input, output, k);
                for (int i = 1; i < ido; i++)
                {
                    Value c0 = input[InputIndex(i, 0, k, ido, 4)];
                    Value c1 = input[InputIndex(i, 1, k, ido, 4)];
                    Value c2 = input[InputIndex(i, 2, k, ido, 4)];
                    Value c3 = input[InputIndex(i, 3, k, ido, 4)];
                    Pair(out Value t2, out Value t1, c0, c2);
                    Pair(out Value t3, out Value t4, c1, c3);
                    t4 = RotateX90(t4);
                    output[OutputIndex(i, k, 0, ido, l1)] = Add(t2, t3);
                    output[OutputIndex(i, k, 1, ido, l1)] = SpecialMultiply(
                        Add(t1, t4),
                        Twiddle(twiddles, 0, i, ido));
                    output[OutputIndex(i, k, 2, ido, l1)] = SpecialMultiply(
                        Subtract(t2, t3),
                        Twiddle(twiddles, 1, i, ido));
                    output[OutputIndex(i, k, 3, ido, l1)] = SpecialMultiply(
                        Subtract(t1, t4),
                        Twiddle(twiddles, 2, i, ido));
                }
            }
        }

        private static void Pass4FirstIndex(
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            int k)
        {
            Pair(
                out Value t2,
                out Value t1,
                input[InputIndex(0, 0, k, ido, 4)],
                input[InputIndex(0, 2, k, ido, 4)]);
            Pair(
                out Value t3,
                out Value t4,
                input[InputIndex(0, 1, k, ido, 4)],
                input[InputIndex(0, 3, k, ido, 4)]);
            t4 = RotateX90(t4);
            Pair(out Value output0, out Value output2, t2, t3);
            Pair(out Value output1, out Value output3, t1, t4);
            output[OutputIndex(0, k, 0, ido, l1)] = output0;
            output[OutputIndex(0, k, 1, ido, l1)] = output1;
            output[OutputIndex(0, k, 2, ido, l1)] = output2;
            output[OutputIndex(0, k, 3, ido, l1)] = output3;
        }

        private static void Pass8(
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles)
        {
            for (int k = 0; k < l1; k++)
            {
                Pass8FirstIndex(ido, l1, input, output, k);
                int i = 1;
                if (Avx.IsSupported)
                {
                    int vectorizedEnd = 1 + ((ido - 1) & ~3);
                    for (; i < vectorizedEnd; i += 4)
                    {
                        Pass8VectorIndex(
                            ido,
                            l1,
                            input,
                            output,
                            twiddles,
                            k,
                            i);
                    }
                }

                for (; i < ido; i++)
                {
                    Pair(
                        out Value a1,
                        out Value a5,
                        input[InputIndex(i, 1, k, ido, 8)],
                        input[InputIndex(i, 5, k, ido, 8)]);
                    Pair(
                        out Value a3,
                        out Value a7,
                        input[InputIndex(i, 3, k, ido, 8)],
                        input[InputIndex(i, 7, k, ido, 8)]);
                    a7 = RotateX90(a7);
                    PairInPlace(ref a1, ref a3);
                    a3 = RotateX90(a3);
                    PairInPlace(ref a5, ref a7);
                    a5 = RotateX45(a5);
                    a7 = RotateX135(a7);
                    Pair(
                        out Value a0,
                        out Value a4,
                        input[InputIndex(i, 0, k, ido, 8)],
                        input[InputIndex(i, 4, k, ido, 8)]);
                    Pair(
                        out Value a2,
                        out Value a6,
                        input[InputIndex(i, 2, k, ido, 8)],
                        input[InputIndex(i, 6, k, ido, 8)]);
                    PairInPlace(ref a0, ref a2);
                    output[OutputIndex(i, k, 0, ido, l1)] = Add(a0, a1);
                    output[OutputIndex(i, k, 4, ido, l1)] = SpecialMultiply(
                        Subtract(a0, a1),
                        Twiddle(twiddles, 3, i, ido));
                    output[OutputIndex(i, k, 2, ido, l1)] = SpecialMultiply(
                        Add(a2, a3),
                        Twiddle(twiddles, 1, i, ido));
                    output[OutputIndex(i, k, 6, ido, l1)] = SpecialMultiply(
                        Subtract(a2, a3),
                        Twiddle(twiddles, 5, i, ido));
                    a6 = RotateX90(a6);
                    PairInPlace(ref a4, ref a6);
                    output[OutputIndex(i, k, 1, ido, l1)] = SpecialMultiply(
                        Add(a4, a5),
                        Twiddle(twiddles, 0, i, ido));
                    output[OutputIndex(i, k, 5, ido, l1)] = SpecialMultiply(
                        Subtract(a4, a5),
                        Twiddle(twiddles, 4, i, ido));
                    output[OutputIndex(i, k, 3, ido, l1)] = SpecialMultiply(
                        Add(a6, a7),
                        Twiddle(twiddles, 2, i, ido));
                    output[OutputIndex(i, k, 7, ido, l1)] = SpecialMultiply(
                        Subtract(a6, a7),
                        Twiddle(twiddles, 6, i, ido));
                }
            }
        }

        private static void Pass8VectorIndex(
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles,
            int k,
            int i)
        {
            int inputBase = i + (ido * 8 * k);
            PairVector(
                out Vector256<float> a1,
                out Vector256<float> a5,
                LoadValueVector(input, inputBase + ido),
                LoadValueVector(input, inputBase + (5 * ido)));
            PairVector(
                out Vector256<float> a3,
                out Vector256<float> a7,
                LoadValueVector(input, inputBase + (3 * ido)),
                LoadValueVector(input, inputBase + (7 * ido)));
            a7 = RotateX90Vector(a7);
            PairVectorInPlace(ref a1, ref a3);
            a3 = RotateX90Vector(a3);
            PairVectorInPlace(ref a5, ref a7);
            a5 = RotateX45Vector(a5);
            a7 = RotateX135Vector(a7);
            PairVector(
                out Vector256<float> a0,
                out Vector256<float> a4,
                LoadValueVector(input, inputBase),
                LoadValueVector(input, inputBase + (4 * ido)));
            PairVector(
                out Vector256<float> a2,
                out Vector256<float> a6,
                LoadValueVector(input, inputBase + (2 * ido)),
                LoadValueVector(input, inputBase + (6 * ido)));
            PairVectorInPlace(ref a0, ref a2);

            int outputBase = i + (ido * k);
            int outputStride = ido * l1;
            int twiddleStride = ido - 1;
            StoreValueVector(
                output,
                outputBase,
                Avx.Add(a0, a1));
            StoreValueVector(
                output,
                outputBase + (4 * outputStride),
                SpecialMultiplyVector(
                    Avx.Subtract(a0, a1),
                    LoadValueVector(
                        twiddles,
                        (i - 1) + (3 * twiddleStride))));
            StoreValueVector(
                output,
                outputBase + (2 * outputStride),
                SpecialMultiplyVector(
                    Avx.Add(a2, a3),
                    LoadValueVector(
                        twiddles,
                        (i - 1) + twiddleStride)));
            StoreValueVector(
                output,
                outputBase + (6 * outputStride),
                SpecialMultiplyVector(
                    Avx.Subtract(a2, a3),
                    LoadValueVector(
                        twiddles,
                        (i - 1) + (5 * twiddleStride))));
            a6 = RotateX90Vector(a6);
            PairVectorInPlace(ref a4, ref a6);
            StoreValueVector(
                output,
                outputBase + outputStride,
                SpecialMultiplyVector(
                    Avx.Add(a4, a5),
                    LoadValueVector(twiddles, i - 1)));
            StoreValueVector(
                output,
                outputBase + (5 * outputStride),
                SpecialMultiplyVector(
                    Avx.Subtract(a4, a5),
                    LoadValueVector(
                        twiddles,
                        (i - 1) + (4 * twiddleStride))));
            StoreValueVector(
                output,
                outputBase + (3 * outputStride),
                SpecialMultiplyVector(
                    Avx.Add(a6, a7),
                    LoadValueVector(
                        twiddles,
                        (i - 1) + (2 * twiddleStride))));
            StoreValueVector(
                output,
                outputBase + (7 * outputStride),
                SpecialMultiplyVector(
                    Avx.Subtract(a6, a7),
                    LoadValueVector(
                        twiddles,
                        (i - 1) + (6 * twiddleStride))));
        }

        private static void Pass8FirstIndex(
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            int k)
        {
            Pair(
                out Value a1,
                out Value a5,
                input[InputIndex(0, 1, k, ido, 8)],
                input[InputIndex(0, 5, k, ido, 8)]);
            Pair(
                out Value a3,
                out Value a7,
                input[InputIndex(0, 3, k, ido, 8)],
                input[InputIndex(0, 7, k, ido, 8)]);
            PairInPlace(ref a1, ref a3);
            a3 = RotateX90(a3);
            a7 = RotateX90(a7);
            PairInPlace(ref a5, ref a7);
            a5 = RotateX45(a5);
            a7 = RotateX135(a7);
            Pair(
                out Value a0,
                out Value a4,
                input[InputIndex(0, 0, k, ido, 8)],
                input[InputIndex(0, 4, k, ido, 8)]);
            Pair(
                out Value a2,
                out Value a6,
                input[InputIndex(0, 2, k, ido, 8)],
                input[InputIndex(0, 6, k, ido, 8)]);
            Pair(out Value output0, out Value output4, Add(a0, a2), a1);
            Pair(out Value output2, out Value output6, Subtract(a0, a2), a3);
            a6 = RotateX90(a6);
            Pair(out Value output1, out Value output5, Add(a4, a6), a5);
            Pair(out Value output3, out Value output7, Subtract(a4, a6), a7);
            output[OutputIndex(0, k, 0, ido, l1)] = output0;
            output[OutputIndex(0, k, 1, ido, l1)] = output1;
            output[OutputIndex(0, k, 2, ido, l1)] = output2;
            output[OutputIndex(0, k, 3, ido, l1)] = output3;
            output[OutputIndex(0, k, 4, ido, l1)] = output4;
            output[OutputIndex(0, k, 5, ido, l1)] = output5;
            output[OutputIndex(0, k, 6, ido, l1)] = output6;
            output[OutputIndex(0, k, 7, ido, l1)] = output7;
        }
    }
}
