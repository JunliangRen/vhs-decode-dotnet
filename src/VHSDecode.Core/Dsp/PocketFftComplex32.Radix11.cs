// Float32 mixed-radix complex FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftComplex32
{
    private sealed partial class Plan
    {
        private static void Pass11(
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles,
            bool permitPass11Avx)
        {
            int k = 0;
            if (permitPass11Avx && ido == 1 && Avx2.IsSupported)
            {
                int vectorizedEnd = l1 & ~3;
                for (; k < vectorizedEnd; k += 4)
                {
                    if (!TryPass11FinalPacketVector(k, l1, input, output))
                    {
                        for (int scalar = k; scalar < k + 4; scalar++)
                        {
                            Pass11Index(
                                0,
                                scalar,
                                ido,
                                l1,
                                input,
                                output,
                                twiddles,
                                applyTwiddle: false);
                        }
                    }
                }
            }

            for (; k < l1; k++)
            {
                Pass11Index(
                    0,
                    k,
                    ido,
                    l1,
                    input,
                    output,
                    twiddles,
                    applyTwiddle: false);
                int i = 1;
                if (permitPass11Avx && Avx.IsSupported)
                {
                    int vectorizedEnd = 1 + ((ido - 1) & ~3);
                    for (; i < vectorizedEnd; i += 4)
                    {
                        if (!TryPass11IndexVector(
                                i,
                                k,
                                ido,
                                l1,
                                input,
                                output,
                                twiddles))
                        {
                            for (int scalar = i; scalar < i + 4; scalar++)
                            {
                                Pass11Index(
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
                    Pass11Index(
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

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static bool TryPass11IndexVector(
            int i,
            int k,
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles)
        {
            const float R1 = 0.8412535328311811688618116489193677f;
            const float I1 = -0.5406408174555975821076359543186917f;
            const float R2 = 0.4154150130018864255292741492296232f;
            const float I2 = -0.9096319953545183714117153830790285f;
            const float R3 = -0.1423148382732851404437926686163697f;
            const float I3 = -0.9898214418809327323760920377767188f;
            const float R4 = -0.6548607339452850640569250724662936f;
            const float I4 = -0.7557495743542582837740358439723444f;
            const float R5 = -0.9594929736144973898903680570663277f;
            const float I5 = -0.2817325568414296977114179153466169f;

            int inputBase = i + (ido * 11 * k);
            Vector256<float> t1 = LoadValueVector(input, inputBase);
            Vector256<float> safe = Pass11SafeMask(t1);
            Vector256<float> input2 = LoadValueVector(input, inputBase + ido);
            Vector256<float> input11 = LoadValueVector(input, inputBase + (10 * ido));
            safe = Avx.And(safe, Pass11SafeMask(input2));
            safe = Avx.And(safe, Pass11SafeMask(input11));
            PairVector(
                out Vector256<float> t2,
                out Vector256<float> t11,
                input2,
                input11);
            Vector256<float> input3 = LoadValueVector(input, inputBase + (2 * ido));
            Vector256<float> input10 = LoadValueVector(input, inputBase + (9 * ido));
            safe = Avx.And(safe, Pass11SafeMask(input3));
            safe = Avx.And(safe, Pass11SafeMask(input10));
            PairVector(
                out Vector256<float> t3,
                out Vector256<float> t10,
                input3,
                input10);
            Vector256<float> input4 = LoadValueVector(input, inputBase + (3 * ido));
            Vector256<float> input9 = LoadValueVector(input, inputBase + (8 * ido));
            safe = Avx.And(safe, Pass11SafeMask(input4));
            safe = Avx.And(safe, Pass11SafeMask(input9));
            PairVector(
                out Vector256<float> t4,
                out Vector256<float> t9,
                input4,
                input9);
            Vector256<float> input5 = LoadValueVector(input, inputBase + (4 * ido));
            Vector256<float> input8 = LoadValueVector(input, inputBase + (7 * ido));
            safe = Avx.And(safe, Pass11SafeMask(input5));
            safe = Avx.And(safe, Pass11SafeMask(input8));
            PairVector(
                out Vector256<float> t5,
                out Vector256<float> t8,
                input5,
                input8);
            Vector256<float> input6 = LoadValueVector(input, inputBase + (5 * ido));
            Vector256<float> input7 = LoadValueVector(input, inputBase + (6 * ido));
            safe = Avx.And(safe, Pass11SafeMask(input6));
            safe = Avx.And(safe, Pass11SafeMask(input7));
            if (Avx.MoveMask(safe) != 0xFF)
            {
                return false;
            }

            PairVector(
                out Vector256<float> t6,
                out Vector256<float> t7,
                input6,
                input7);
            int outputBase = i + (ido * k);
            int outputStride = ido * l1;
            int twiddleStride = ido - 1;
            Vector256<float> output0 = Avx.Add(t1, t2);
            output0 = Avx.Add(output0, t3);
            output0 = Avx.Add(output0, t4);
            output0 = Avx.Add(output0, t5);
            output0 = Avx.Add(output0, t6);
            StoreValueVector(output, outputBase, output0);

            StorePass11IndexPairVector(
                i, outputBase, outputStride, twiddleStride, output, twiddles,
                t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                1, 10,
                R1, R2, R3, R4, R5,
                I1, I2, I3, I4, I5);
            StorePass11IndexPairVector(
                i, outputBase, outputStride, twiddleStride, output, twiddles,
                t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                2, 9,
                R2, R4, R5, R3, R1,
                I2, I4, -I5, -I3, -I1);
            StorePass11IndexPairVector(
                i, outputBase, outputStride, twiddleStride, output, twiddles,
                t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                3, 8,
                R3, R5, R2, R1, R4,
                I3, -I5, -I2, I1, I4);
            StorePass11IndexPairVector(
                i, outputBase, outputStride, twiddleStride, output, twiddles,
                t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                4, 7,
                R4, R3, R1, R5, R2,
                I4, -I3, I1, I5, -I2);
            StorePass11IndexPairVector(
                i, outputBase, outputStride, twiddleStride, output, twiddles,
                t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                5, 6,
                R5, R1, R4, R2, R3,
                I5, -I1, I4, -I2, I3);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StorePass11IndexPairVector(
            int i,
            int outputBase,
            int outputStride,
            int twiddleStride,
            Value[] output,
            Value[] twiddles,
            Vector256<float> t1,
            Vector256<float> t2,
            Vector256<float> t3,
            Vector256<float> t4,
            Vector256<float> t5,
            Vector256<float> t6,
            Vector256<float> t7,
            Vector256<float> t8,
            Vector256<float> t9,
            Vector256<float> t10,
            Vector256<float> t11,
            int firstOutput,
            int secondOutput,
            float real1,
            float real2,
            float real3,
            float real4,
            float real5,
            float imaginary1,
            float imaginary2,
            float imaginary3,
            float imaginary4,
            float imaginary5)
        {
            Vector256<float> ca = Avx.Add(t1, Avx.Multiply(t2, Vector256.Create(real1)));
            ca = Avx.Add(ca, Avx.Multiply(t3, Vector256.Create(real2)));
            ca = Avx.Add(ca, Avx.Multiply(t4, Vector256.Create(real3)));
            ca = Avx.Add(ca, Avx.Multiply(t5, Vector256.Create(real4)));
            ca = Avx.Add(ca, Avx.Multiply(t6, Vector256.Create(real5)));

            Vector256<float> weighted = Avx.Multiply(Vector256.Create(imaginary1), t11);
            weighted = Avx.Add(
                weighted,
                Avx.Multiply(Vector256.Create(imaginary2), t10));
            weighted = Avx.Add(
                weighted,
                Avx.Multiply(Vector256.Create(imaginary3), t9));
            weighted = Avx.Add(
                weighted,
                Avx.Multiply(Vector256.Create(imaginary4), t8));
            weighted = Avx.Add(
                weighted,
                Avx.Multiply(Vector256.Create(imaginary5), t7));
            Vector256<float> cb = Avx.Xor(
                Avx.Permute(weighted, 0xB1),
                NegateEvenComponents);
            Vector256<float> first = Avx.Add(ca, cb);
            Vector256<float> second = Avx.Subtract(ca, cb);
            StoreValueVector(
                output,
                outputBase + (firstOutput * outputStride),
                SpecialMultiplyVector(
                    first,
                    LoadValueVector(
                        twiddles,
                        (i - 1) + ((firstOutput - 1) * twiddleStride))));
            StoreValueVector(
                output,
                outputBase + (secondOutput * outputStride),
                SpecialMultiplyVector(
                    second,
                    LoadValueVector(
                        twiddles,
                        (i - 1) + ((secondOutput - 1) * twiddleStride))));
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe bool TryPass11FinalPacketVector(
            int k,
            int l1,
            Value[] input,
            Value[] output)
        {
            const float R1 = 0.8412535328311811688618116489193677f;
            const float I1 = -0.5406408174555975821076359543186917f;
            const float R2 = 0.4154150130018864255292741492296232f;
            const float I2 = -0.9096319953545183714117153830790285f;
            const float R3 = -0.1423148382732851404437926686163697f;
            const float I3 = -0.9898214418809327323760920377767188f;
            const float R4 = -0.6548607339452850640569250724662936f;
            const float I4 = -0.7557495743542582837740358439723444f;
            const float R5 = -0.9594929736144973898903680570663277f;
            const float I5 = -0.2817325568414296977114179153466169f;

            fixed (Value* inputPointer = input)
            fixed (Value* outputPointer = output)
            {
                float* inputComponents = (float*)inputPointer;
                float* outputComponents = (float*)outputPointer;
                int inputBase = 11 * k;
                Vector256<float> t1 = GatherPass11Packets(inputComponents, inputBase);
                Vector256<float> safe = Pass11SafeMask(t1);
                Vector256<float> input2 =
                    GatherPass11Packets(inputComponents, inputBase + 1);
                Vector256<float> input11 =
                    GatherPass11Packets(inputComponents, inputBase + 10);
                safe = Avx.And(safe, Pass11SafeMask(input2));
                safe = Avx.And(safe, Pass11SafeMask(input11));
                PairVector(
                    out Vector256<float> t2,
                    out Vector256<float> t11,
                    input2,
                    input11);
                Vector256<float> input3 =
                    GatherPass11Packets(inputComponents, inputBase + 2);
                Vector256<float> input10 =
                    GatherPass11Packets(inputComponents, inputBase + 9);
                safe = Avx.And(safe, Pass11SafeMask(input3));
                safe = Avx.And(safe, Pass11SafeMask(input10));
                PairVector(
                    out Vector256<float> t3,
                    out Vector256<float> t10,
                    input3,
                    input10);
                Vector256<float> input4 =
                    GatherPass11Packets(inputComponents, inputBase + 3);
                Vector256<float> input9 =
                    GatherPass11Packets(inputComponents, inputBase + 8);
                safe = Avx.And(safe, Pass11SafeMask(input4));
                safe = Avx.And(safe, Pass11SafeMask(input9));
                PairVector(
                    out Vector256<float> t4,
                    out Vector256<float> t9,
                    input4,
                    input9);
                Vector256<float> input5 =
                    GatherPass11Packets(inputComponents, inputBase + 4);
                Vector256<float> input8 =
                    GatherPass11Packets(inputComponents, inputBase + 7);
                safe = Avx.And(safe, Pass11SafeMask(input5));
                safe = Avx.And(safe, Pass11SafeMask(input8));
                PairVector(
                    out Vector256<float> t5,
                    out Vector256<float> t8,
                    input5,
                    input8);
                Vector256<float> input6 =
                    GatherPass11Packets(inputComponents, inputBase + 5);
                Vector256<float> input7 =
                    GatherPass11Packets(inputComponents, inputBase + 6);
                safe = Avx.And(safe, Pass11SafeMask(input6));
                safe = Avx.And(safe, Pass11SafeMask(input7));
                if (Avx.MoveMask(safe) != 0xFF)
                {
                    return false;
                }

                PairVector(
                    out Vector256<float> t6,
                    out Vector256<float> t7,
                    input6,
                    input7);

                Vector256<float> output0 = Avx.Add(t1, t2);
                output0 = Avx.Add(output0, t3);
                output0 = Avx.Add(output0, t4);
                output0 = Avx.Add(output0, t5);
                output0 = Avx.Add(output0, t6);
                Avx.Store(outputComponents + (2 * k), output0);

                StorePass11PacketPairVector(
                    outputComponents,
                    k,
                    l1,
                    t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                    1, 10,
                    R1, R2, R3, R4, R5,
                    I1, I2, I3, I4, I5);
                StorePass11PacketPairVector(
                    outputComponents,
                    k,
                    l1,
                    t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                    2, 9,
                    R2, R4, R5, R3, R1,
                    I2, I4, -I5, -I3, -I1);
                StorePass11PacketPairVector(
                    outputComponents,
                    k,
                    l1,
                    t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                    3, 8,
                    R3, R5, R2, R1, R4,
                    I3, -I5, -I2, I1, I4);
                StorePass11PacketPairVector(
                    outputComponents,
                    k,
                    l1,
                    t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                    4, 7,
                    R4, R3, R1, R5, R2,
                    I4, -I3, I1, I5, -I2);
                StorePass11PacketPairVector(
                    outputComponents,
                    k,
                    l1,
                    t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                    5, 6,
                    R5, R1, R4, R2, R3,
                    I5, -I1, I4, -I2, I3);
                return true;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe Vector256<float> GatherPass11Packets(
            float* input,
            int valueIndex)
            => Avx2.GatherVector256(
                input + (2 * valueIndex),
                Pass11PacketGatherIndices,
                4);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<float> Pass11SafeMask(Vector256<float> value)
            => Avx.Compare(
                Avx.And(value, FloatAbsoluteValueMask),
                FloatPass11MaximumSafeMagnitude,
                FloatComparisonMode.OrderedLessThanOrEqualNonSignaling);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void StorePass11PacketPairVector(
            float* output,
            int k,
            int l1,
            Vector256<float> t1,
            Vector256<float> t2,
            Vector256<float> t3,
            Vector256<float> t4,
            Vector256<float> t5,
            Vector256<float> t6,
            Vector256<float> t7,
            Vector256<float> t8,
            Vector256<float> t9,
            Vector256<float> t10,
            Vector256<float> t11,
            int firstOutput,
            int secondOutput,
            float real1,
            float real2,
            float real3,
            float real4,
            float real5,
            float imaginary1,
            float imaginary2,
            float imaginary3,
            float imaginary4,
            float imaginary5)
        {
            Vector256<float> ca = Avx.Add(t1, Avx.Multiply(t2, Vector256.Create(real1)));
            ca = Avx.Add(ca, Avx.Multiply(t3, Vector256.Create(real2)));
            ca = Avx.Add(ca, Avx.Multiply(t4, Vector256.Create(real3)));
            ca = Avx.Add(ca, Avx.Multiply(t5, Vector256.Create(real4)));
            ca = Avx.Add(ca, Avx.Multiply(t6, Vector256.Create(real5)));

            Vector256<float> weighted = Avx.Multiply(Vector256.Create(imaginary1), t11);
            weighted = Avx.Add(
                weighted,
                Avx.Multiply(Vector256.Create(imaginary2), t10));
            weighted = Avx.Add(
                weighted,
                Avx.Multiply(Vector256.Create(imaginary3), t9));
            weighted = Avx.Add(
                weighted,
                Avx.Multiply(Vector256.Create(imaginary4), t8));
            weighted = Avx.Add(
                weighted,
                Avx.Multiply(Vector256.Create(imaginary5), t7));
            Vector256<float> cb = Avx.Xor(
                Avx.Permute(weighted, 0xB1),
                NegateEvenComponents);

            Avx.Store(
                output + (2 * (k + (l1 * firstOutput))),
                Avx.Add(ca, cb));
            Avx.Store(
                output + (2 * (k + (l1 * secondOutput))),
                Avx.Subtract(ca, cb));
        }

        private static void Pass11Index(
            int i,
            int k,
            int ido,
            int l1,
            Value[] input,
            Value[] output,
            Value[] twiddles,
            bool applyTwiddle)
        {
            const float R1 = 0.8412535328311811688618116489193677f;
            const float I1 = -0.5406408174555975821076359543186917f;
            const float R2 = 0.4154150130018864255292741492296232f;
            const float I2 = -0.9096319953545183714117153830790285f;
            const float R3 = -0.1423148382732851404437926686163697f;
            const float I3 = -0.9898214418809327323760920377767188f;
            const float R4 = -0.6548607339452850640569250724662936f;
            const float I4 = -0.7557495743542582837740358439723444f;
            const float R5 = -0.9594929736144973898903680570663277f;
            const float I5 = -0.2817325568414296977114179153466169f;

            Value t1 = input[InputIndex(i, 0, k, ido, 11)];
            Pair(
                out Value t2,
                out Value t11,
                input[InputIndex(i, 1, k, ido, 11)],
                input[InputIndex(i, 10, k, ido, 11)]);
            Pair(
                out Value t3,
                out Value t10,
                input[InputIndex(i, 2, k, ido, 11)],
                input[InputIndex(i, 9, k, ido, 11)]);
            Pair(
                out Value t4,
                out Value t9,
                input[InputIndex(i, 3, k, ido, 11)],
                input[InputIndex(i, 8, k, ido, 11)]);
            Pair(
                out Value t5,
                out Value t8,
                input[InputIndex(i, 4, k, ido, 11)],
                input[InputIndex(i, 7, k, ido, 11)]);
            Pair(
                out Value t6,
                out Value t7,
                input[InputIndex(i, 5, k, ido, 11)],
                input[InputIndex(i, 6, k, ido, 11)]);
            output[OutputIndex(i, k, 0, ido, l1)] = new Value(
                ((((t1.Real + t2.Real) + t3.Real) + t4.Real) + t5.Real)
                    + t6.Real,
                ((((t1.Imaginary + t2.Imaginary) + t3.Imaginary)
                    + t4.Imaginary) + t5.Imaginary) + t6.Imaginary);

            StorePass11Pair(
                i, k, ido, l1, output, twiddles,
                t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                1, 10,
                R1, R2, R3, R4, R5,
                I1, I2, I3, I4, I5,
                applyTwiddle);
            StorePass11Pair(
                i, k, ido, l1, output, twiddles,
                t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                2, 9,
                R2, R4, R5, R3, R1,
                I2, I4, -I5, -I3, -I1,
                applyTwiddle);
            StorePass11Pair(
                i, k, ido, l1, output, twiddles,
                t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                3, 8,
                R3, R5, R2, R1, R4,
                I3, -I5, -I2, I1, I4,
                applyTwiddle);
            StorePass11Pair(
                i, k, ido, l1, output, twiddles,
                t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                4, 7,
                R4, R3, R1, R5, R2,
                I4, -I3, I1, I5, -I2,
                applyTwiddle);
            StorePass11Pair(
                i, k, ido, l1, output, twiddles,
                t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11,
                5, 6,
                R5, R1, R4, R2, R3,
                I5, -I1, I4, -I2, I3,
                applyTwiddle);
        }

        private static void StorePass11Pair(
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
            Value t8,
            Value t9,
            Value t10,
            Value t11,
            int firstOutput,
            int secondOutput,
            float real1,
            float real2,
            float real3,
            float real4,
            float real5,
            float imaginary1,
            float imaginary2,
            float imaginary3,
            float imaginary4,
            float imaginary5,
            bool applyTwiddle)
        {
            var ca = new Value(
                ((((t1.Real + (t2.Real * real1)) + (t3.Real * real2))
                    + (t4.Real * real3)) + (t5.Real * real4))
                    + (t6.Real * real5),
                ((((t1.Imaginary + (t2.Imaginary * real1))
                    + (t3.Imaginary * real2))
                    + (t4.Imaginary * real3))
                    + (t5.Imaginary * real4))
                    + (t6.Imaginary * real5));
            var cb = new Value(
                -(((((imaginary1 * t11.Imaginary)
                    + (imaginary2 * t10.Imaginary))
                    + (imaginary3 * t9.Imaginary))
                    + (imaginary4 * t8.Imaginary))
                    + (imaginary5 * t7.Imaginary)),
                ((((imaginary1 * t11.Real) + (imaginary2 * t10.Real))
                    + (imaginary3 * t9.Real))
                    + (imaginary4 * t8.Real))
                    + (imaginary5 * t7.Real));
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
