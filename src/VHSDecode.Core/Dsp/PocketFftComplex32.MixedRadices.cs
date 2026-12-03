// Float32 mixed-radix complex FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftComplex32
{
    private sealed partial class Plan
    {
        private static void Pass3(
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles,
            bool permitPass3Avx)
        {
            const float TwiddleReal = -0.5f;
            const float TwiddleImaginary =
                -0.8660254037844386467637231707529362f;
            for (int k = 0; k < l1; k++)
            {
                Pass3Index(
                    0,
                    k,
                    ido,
                    l1,
                    input,
                    output,
                    twiddles,
                    TwiddleReal,
                    TwiddleImaginary,
                    applyTwiddle: false);
                int i = 1;
                if (permitPass3Avx && Avx.IsSupported)
                {
                    int vectorizedEnd = 1 + ((ido - 1) & ~3);
                    for (; i < vectorizedEnd; i += 4)
                    {
                        if (!Pass3VectorIndex(
                                ido,
                                l1,
                                input,
                                output,
                                twiddles,
                                k,
                                i))
                        {
                            for (int scalar = i; scalar < i + 4; scalar++)
                            {
                                Pass3Index(
                                    scalar,
                                    k,
                                    ido,
                                    l1,
                                    input,
                                    output,
                                    twiddles,
                                    TwiddleReal,
                                    TwiddleImaginary,
                                    applyTwiddle: true);
                            }
                        }
                    }
                }

                for (; i < ido; i++)
                {
                    Pass3Index(
                        i,
                        k,
                        ido,
                        l1,
                        input,
                        output,
                        twiddles,
                        TwiddleReal,
                        TwiddleImaginary,
                        applyTwiddle: true);
                }
            }
        }

        private static bool Pass3VectorIndex(
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles,
            int k,
            int i)
        {
            const float TwiddleReal = -0.5f;
            const float TwiddleImaginary =
                -0.8660254037844386467637231707529362f;

            int inputBase = i + (ido * 3 * k);
            Vector256<float> t0 = LoadValueVector(input, inputBase);
            Vector256<float> input1 =
                LoadValueVector(input, inputBase + ido);
            Vector256<float> input2 =
                LoadValueVector(input, inputBase + (2 * ido));
            if (!AreSafeForPass3Vector(t0, input1, input2))
            {
                return false;
            }

            PairVector(
                out Vector256<float> t1,
                out Vector256<float> t2,
                input1,
                input2);
            int outputBase = i + (ido * k);
            int outputStride = ido * l1;
            int twiddleStride = ido - 1;
            StoreValueVector(
                output,
                outputBase,
                Avx.Add(t0, t1));

            Vector256<float> ca = Avx.Add(
                t0,
                Avx.Multiply(t1, Vector256.Create(TwiddleReal)));
            Vector256<float> cb = Avx.Multiply(
                Avx.Xor(
                    Avx.Permute(t2, 0xB1),
                    Vector256.Create(
                        -0.0f, 0.0f,
                        -0.0f, 0.0f,
                        -0.0f, 0.0f,
                        -0.0f, 0.0f)),
                Vector256.Create(TwiddleImaginary));
            Vector256<float> first = Avx.Add(ca, cb);
            Vector256<float> second = Avx.Subtract(ca, cb);
            StoreValueVector(
                output,
                outputBase + outputStride,
                SpecialMultiplyVector(
                    first,
                    LoadValueVector(twiddles, i - 1)));
            StoreValueVector(
                output,
                outputBase + (2 * outputStride),
                SpecialMultiplyVector(
                    second,
                    LoadValueVector(twiddles, (i - 1) + twiddleStride)));
            return true;
        }

        private static void Pass3Index(
            int i,
            int k,
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles,
            float twiddleReal,
            float twiddleImaginary,
            bool applyTwiddle)
        {
            Value t0 = input[InputIndex(i, 0, k, ido, 3)];
            Pair(
                out Value t1,
                out Value t2,
                input[InputIndex(i, 1, k, ido, 3)],
                input[InputIndex(i, 2, k, ido, 3)]);
            output[OutputIndex(i, k, 0, ido, l1)] = Add(t0, t1);
            var ca = new Value(
                t0.Real + (t1.Real * twiddleReal),
                t0.Imaginary + (t1.Imaginary * twiddleReal));
            var cb = new Value(
                -t2.Imaginary * twiddleImaginary,
                t2.Real * twiddleImaginary);
            Value first = Add(ca, cb);
            Value second = Subtract(ca, cb);
            output[OutputIndex(i, k, 1, ido, l1)] = applyTwiddle
                ? SpecialMultiply(first, Twiddle(twiddles, 0, i, ido))
                : first;
            output[OutputIndex(i, k, 2, ido, l1)] = applyTwiddle
                ? SpecialMultiply(second, Twiddle(twiddles, 1, i, ido))
                : second;
        }

        private static void Pass5(
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles,
            bool permitPass5Avx)
        {
            int k = 0;
            if (permitPass5Avx && ido == 1 && Avx2.IsSupported)
            {
                int vectorizedEnd = l1 & ~3;
                for (; k < vectorizedEnd; k += 4)
                {
                    if (!Pass5VectorIndex(ido, l1, input, output, twiddles, k, i: 0))
                    {
                        for (int scalar = k; scalar < k + 4; scalar++)
                        {
                            Pass5Index(0, scalar, ido, l1, input, output, twiddles, applyTwiddle: false);
                        }
                    }
                }
            }

            for (; k < l1; k++)
            {
                Pass5Index(
                    0,
                    k,
                    ido,
                    l1,
                    input,
                    output,
                    twiddles,
                    applyTwiddle: false);
                int i = 1;
                if (permitPass5Avx && Avx.IsSupported)
                {
                    int vectorizedEnd = 1 + ((ido - 1) & ~3);
                    for (; i < vectorizedEnd; i += 4)
                    {
                        if (!Pass5VectorIndex(
                                ido,
                                l1,
                                input,
                                output,
                                twiddles,
                                k,
                                i))
                        {
                            for (int scalar = i; scalar < i + 4; scalar++)
                            {
                                Pass5Index(
                                    scalar,
                                    k,
                                    ido,
                                    l1,
                                    input,
                                    output,
                                    twiddles,
                                    applyTwiddle: true);
                            }
                        }
                    }
                }

                for (; i < ido; i++)
                {
                    Pass5Index(
                        i,
                        k,
                        ido,
                        l1,
                        input,
                        output,
                        twiddles,
                        applyTwiddle: true);
                }
            }
        }

        private static unsafe bool Pass5VectorIndex(
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles,
            int k,
            int i)
        {
            const float Twiddle1Real =
                0.3090169943749474241022934171828191f;
            const float Twiddle1Imaginary =
                -0.9510565162951535721164393333793821f;
            const float Twiddle2Real =
                -0.8090169943749474241022934171828191f;
            const float Twiddle2Imaginary =
                -0.5877852522924731291687059546390728f;

            int inputBase = i + (ido * 5 * k);
            Vector256<float> t0;
            Vector256<float> input1;
            Vector256<float> input4;
            Vector256<float> input2;
            Vector256<float> input3;
            if (ido == 1)
            {
                fixed (Value* inputPointer = input)
                {
                    float* components = (float*)(inputPointer + inputBase);
                    t0 = Avx2.GatherVector256(components, Pass5PacketGatherIndices, 4);
                    input1 = Avx2.GatherVector256(components + 2, Pass5PacketGatherIndices, 4);
                    input4 = Avx2.GatherVector256(components + 8, Pass5PacketGatherIndices, 4);
                    input2 = Avx2.GatherVector256(components + 4, Pass5PacketGatherIndices, 4);
                    input3 = Avx2.GatherVector256(components + 6, Pass5PacketGatherIndices, 4);
                }
            }
            else
            {
                t0 = LoadValueVector(input, inputBase);
                input1 = LoadValueVector(input, inputBase + ido);
                input4 = LoadValueVector(input, inputBase + (4 * ido));
                input2 = LoadValueVector(input, inputBase + (2 * ido));
                input3 = LoadValueVector(input, inputBase + (3 * ido));
            }

            if (!AreSafeForPass5Vector(t0, input1, input2, input3, input4))
            {
                return false;
            }

            PairVector(
                out Vector256<float> t1,
                out Vector256<float> t4,
                input1,
                input4);
            PairVector(
                out Vector256<float> t2,
                out Vector256<float> t3,
                input2,
                input3);

            int outputBase = i + (ido * k);
            int outputStride = ido * l1;
            int twiddleStride = ido - 1;
            Value[]? appliedTwiddles = ido == 1 ? null : twiddles;
            StoreValueVector(
                output,
                outputBase,
                Avx.Add(Avx.Add(t0, t1), t2));
            StorePass5VectorPair(
                output,
                appliedTwiddles,
                outputBase,
                outputStride,
                twiddleStride,
                i,
                t0,
                t1,
                t2,
                t3,
                t4,
                1,
                4,
                Twiddle1Real,
                Twiddle2Real,
                Twiddle1Imaginary,
                Twiddle2Imaginary);
            StorePass5VectorPair(
                output,
                appliedTwiddles,
                outputBase,
                outputStride,
                twiddleStride,
                i,
                t0,
                t1,
                t2,
                t3,
                t4,
                2,
                3,
                Twiddle2Real,
                Twiddle1Real,
                Twiddle2Imaginary,
                -Twiddle1Imaginary);
            return true;
        }

        private static void StorePass5VectorPair(
            Value[] output,
            Value[]? twiddles,
            int outputBase,
            int outputStride,
            int twiddleStride,
            int i,
            Vector256<float> t0,
            Vector256<float> t1,
            Vector256<float> t2,
            Vector256<float> t3,
            Vector256<float> t4,
            int firstOutput,
            int secondOutput,
            float firstRealCoefficient,
            float secondRealCoefficient,
            float firstImaginaryCoefficient,
            float secondImaginaryCoefficient)
        {
            Vector256<float> ca = Avx.Add(
                Avx.Add(
                    t0,
                    Avx.Multiply(
                        Vector256.Create(firstRealCoefficient),
                        t1)),
                Avx.Multiply(
                    Vector256.Create(secondRealCoefficient),
                    t2));
            Vector256<float> imaginarySum = Avx.Add(
                Avx.Multiply(
                    Vector256.Create(firstImaginaryCoefficient),
                    t4),
                Avx.Multiply(
                    Vector256.Create(secondImaginaryCoefficient),
                    t3));
            Vector256<float> cb = Avx.Xor(
                Avx.Permute(imaginarySum, 0xB1),
                NegateEvenComponents);
            Vector256<float> first = Avx.Add(ca, cb);
            Vector256<float> second = Avx.Subtract(ca, cb);
            if (twiddles is not null)
            {
                first = SpecialMultiplyVector(
                    first,
                    LoadValueVector(
                        twiddles,
                        (i - 1) + ((firstOutput - 1) * twiddleStride)));
                second = SpecialMultiplyVector(
                    second,
                    LoadValueVector(
                        twiddles,
                        (i - 1) + ((secondOutput - 1) * twiddleStride)));
            }

            StoreValueVector(output, outputBase + (firstOutput * outputStride), first);
            StoreValueVector(output, outputBase + (secondOutput * outputStride), second);
        }

        private static void Pass5Index(
            int i,
            int k,
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles,
            bool applyTwiddle)
        {
            const float Twiddle1Real =
                0.3090169943749474241022934171828191f;
            const float Twiddle1Imaginary =
                -0.9510565162951535721164393333793821f;
            const float Twiddle2Real =
                -0.8090169943749474241022934171828191f;
            const float Twiddle2Imaginary =
                -0.5877852522924731291687059546390728f;

            Value t0 = input[InputIndex(i, 0, k, ido, 5)];
            Pair(
                out Value t1,
                out Value t4,
                input[InputIndex(i, 1, k, ido, 5)],
                input[InputIndex(i, 4, k, ido, 5)]);
            Pair(
                out Value t2,
                out Value t3,
                input[InputIndex(i, 2, k, ido, 5)],
                input[InputIndex(i, 3, k, ido, 5)]);
            output[OutputIndex(i, k, 0, ido, l1)] = new Value(
                (t0.Real + t1.Real) + t2.Real,
                (t0.Imaginary + t1.Imaginary) + t2.Imaginary);

            StorePass5Pair(
                i,
                k,
                ido,
                l1,
                output,
                twiddles,
                t0,
                t1,
                t2,
                t3,
                t4,
                1,
                4,
                Twiddle1Real,
                Twiddle2Real,
                Twiddle1Imaginary,
                Twiddle2Imaginary,
                applyTwiddle);
            StorePass5Pair(
                i,
                k,
                ido,
                l1,
                output,
                twiddles,
                t0,
                t1,
                t2,
                t3,
                t4,
                2,
                3,
                Twiddle2Real,
                Twiddle1Real,
                Twiddle2Imaginary,
                -Twiddle1Imaginary,
                applyTwiddle);
        }

        private static void StorePass5Pair(
            int i,
            int k,
            int ido,
            int l1,
            Value[] output,
            Value[] twiddles,
            Value t0,
            Value t1,
            Value t2,
            Value t3,
            Value t4,
            int firstOutput,
            int secondOutput,
            float firstRealCoefficient,
            float secondRealCoefficient,
            float firstImaginaryCoefficient,
            float secondImaginaryCoefficient,
            bool applyTwiddle)
        {
            var ca = new Value(
                (t0.Real + (firstRealCoefficient * t1.Real))
                    + (secondRealCoefficient * t2.Real),
                (t0.Imaginary + (firstRealCoefficient * t1.Imaginary))
                    + (secondRealCoefficient * t2.Imaginary));
            var cb = new Value(
                -((firstImaginaryCoefficient * t4.Imaginary)
                    + (secondImaginaryCoefficient * t3.Imaginary)),
                (firstImaginaryCoefficient * t4.Real)
                    + (secondImaginaryCoefficient * t3.Real));
            Value first = Add(ca, cb);
            Value second = Subtract(ca, cb);
            output[OutputIndex(i, k, firstOutput, ido, l1)] = applyTwiddle
                ? SpecialMultiply(
                    first,
                    Twiddle(twiddles, firstOutput - 1, i, ido))
                : first;
            output[OutputIndex(i, k, secondOutput, ido, l1)] = applyTwiddle
                ? SpecialMultiply(
                    second,
                    Twiddle(twiddles, secondOutput - 1, i, ido))
                : second;
        }

        private static void Pass7(
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles)
        {
            for (int k = 0; k < l1; k++)
            {
                Pass7Index(
                    0,
                    k,
                    ido,
                    l1,
                    input,
                    output,
                    twiddles,
                    applyTwiddle: false);
                for (int i = 1; i < ido; i++)
                {
                    Pass7Index(
                        i,
                        k,
                        ido,
                        l1,
                        input,
                        output,
                        twiddles,
                        applyTwiddle: true);
                }
            }
        }

        private static void Pass7Index(
            int i,
            int k,
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles,
            bool applyTwiddle)
        {
            const float Twiddle1Real =
                0.6234898018587335305250048840042398f;
            const float Twiddle1Imaginary =
                -0.7818314824680298087084445266740578f;
            const float Twiddle2Real =
                -0.2225209339563144042889025644967948f;
            const float Twiddle2Imaginary =
                -0.9749279121818236070181316829939312f;
            const float Twiddle3Real =
                -0.9009688679024191262361023195074451f;
            const float Twiddle3Imaginary =
                -0.433883739117558120475768332848359f;

            Value t1 = input[InputIndex(i, 0, k, ido, 7)];
            Pair(
                out Value t2,
                out Value t7,
                input[InputIndex(i, 1, k, ido, 7)],
                input[InputIndex(i, 6, k, ido, 7)]);
            Pair(
                out Value t3,
                out Value t6,
                input[InputIndex(i, 2, k, ido, 7)],
                input[InputIndex(i, 5, k, ido, 7)]);
            Pair(
                out Value t4,
                out Value t5,
                input[InputIndex(i, 3, k, ido, 7)],
                input[InputIndex(i, 4, k, ido, 7)]);
            output[OutputIndex(i, k, 0, ido, l1)] = new Value(
                ((t1.Real + t2.Real) + t3.Real) + t4.Real,
                ((t1.Imaginary + t2.Imaginary) + t3.Imaginary)
                    + t4.Imaginary);

            StorePass7Pair(
                i, k, ido, l1, output, twiddles,
                t1, t2, t3, t4, t5, t6, t7,
                1, 6,
                Twiddle1Real, Twiddle2Real, Twiddle3Real,
                Twiddle1Imaginary, Twiddle2Imaginary, Twiddle3Imaginary,
                applyTwiddle);
            StorePass7Pair(
                i, k, ido, l1, output, twiddles,
                t1, t2, t3, t4, t5, t6, t7,
                2, 5,
                Twiddle2Real, Twiddle3Real, Twiddle1Real,
                Twiddle2Imaginary, -Twiddle3Imaginary, -Twiddle1Imaginary,
                applyTwiddle);
            StorePass7Pair(
                i, k, ido, l1, output, twiddles,
                t1, t2, t3, t4, t5, t6, t7,
                3, 4,
                Twiddle3Real, Twiddle1Real, Twiddle2Real,
                Twiddle3Imaginary, -Twiddle1Imaginary, Twiddle2Imaginary,
                applyTwiddle);
        }

        private static void StorePass7Pair(
            int i,
            int k,
            int ido,
            int l1,
            Value[] output,
            Value[] twiddles,
            Value t1,
            Value t2,
            Value t3,
            Value t4,
            Value t5,
            Value t6,
            Value t7,
            int firstOutput,
            int secondOutput,
            float real1,
            float real2,
            float real3,
            float imaginary1,
            float imaginary2,
            float imaginary3,
            bool applyTwiddle)
        {
            var ca = new Value(
                ((t1.Real + (real1 * t2.Real)) + (real2 * t3.Real))
                    + (real3 * t4.Real),
                ((t1.Imaginary + (real1 * t2.Imaginary))
                    + (real2 * t3.Imaginary))
                    + (real3 * t4.Imaginary));
            var cb = new Value(
                -(((imaginary1 * t7.Imaginary)
                    + (imaginary2 * t6.Imaginary))
                    + (imaginary3 * t5.Imaginary)),
                ((imaginary1 * t7.Real)
                    + (imaginary2 * t6.Real))
                    + (imaginary3 * t5.Real));
            Value first = Add(ca, cb);
            Value second = Subtract(ca, cb);
            output[OutputIndex(i, k, firstOutput, ido, l1)] = applyTwiddle
                ? SpecialMultiply(
                    first,
                    Twiddle(twiddles, firstOutput - 1, i, ido))
                : first;
            output[OutputIndex(i, k, secondOutput, ido, l1)] = applyTwiddle
                ? SpecialMultiply(
                    second,
                    Twiddle(twiddles, secondOutput - 1, i, ido))
                : second;
        }
    }
}
