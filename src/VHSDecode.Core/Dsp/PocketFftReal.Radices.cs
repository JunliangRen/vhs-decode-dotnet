// Radix-2/4 real FFT adapted from pocketfft's BSD-3-Clause implementation.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VHSDecode.Core.Dsp;

public static partial class PocketFftReal
{
    private sealed partial class Plan
    {
        private static void Radix2Forward(
            int ido,
            int l1,
            double[] input,
            double[] output,
            double[] twiddles)
        {
            for (int k = 0; k < l1; k++)
            {
                double left = input[ForwardInput(0, k, 0, ido, l1)];
                double right = input[ForwardInput(0, k, 1, ido, l1)];
                output[ForwardOutput(0, 0, k, ido, 2)] = left + right;
                output[ForwardOutput(ido - 1, 1, k, ido, 2)] = left - right;
            }

            if ((ido & 1) == 0)
            {
                for (int k = 0; k < l1; k++)
                {
                    output[ForwardOutput(0, 1, k, ido, 2)] =
                        -input[ForwardInput(ido - 1, k, 1, ido, l1)];
                    output[ForwardOutput(ido - 1, 0, k, ido, 2)] =
                        input[ForwardInput(ido - 1, k, 0, ido, l1)];
                }
            }

            if (ido <= 2)
            {
                return;
            }

            for (int k = 0; k < l1; k++)
            {
                for (int i = 2; i < ido; i += 2)
                {
                    int ic = ido - i;
                    MultiplyConjugate(
                        twiddles[i - 2],
                        twiddles[i - 1],
                        input[ForwardInput(i - 1, k, 1, ido, l1)],
                        input[ForwardInput(i, k, 1, ido, l1)],
                        out double tr2,
                        out double ti2);
                    double real = input[ForwardInput(i - 1, k, 0, ido, l1)];
                    output[ForwardOutput(i - 1, 0, k, ido, 2)] = real + tr2;
                    output[ForwardOutput(ic - 1, 1, k, ido, 2)] = real - tr2;
                    double imaginary = input[ForwardInput(i, k, 0, ido, l1)];
                    output[ForwardOutput(i, 0, k, ido, 2)] = ti2 + imaginary;
                    output[ForwardOutput(ic, 1, k, ido, 2)] = ti2 - imaginary;
                }
            }
        }

        private static unsafe void Radix2ForwardFirstPass(
            ReadOnlySpan<double> input,
            int l1,
            double[] output)
        {
            fixed (double* inputPointer = input)
            fixed (double* outputPointer = output)
            {
                for (int k = 0; k < l1; k++)
                {
                    double left = inputPointer[k];
                    double right = inputPointer[k + l1];
                    int outputBase = 2 * k;
                    outputPointer[outputBase] = left + right;
                    outputPointer[outputBase + 1] = left - right;
                }
            }
        }

        private static unsafe void Radix4ForwardFirstPass(
            ReadOnlySpan<double> input,
            int l1,
            double[] output)
        {
            fixed (double* inputPointer = input)
            fixed (double* outputPointer = output)
            {
                for (int k = 0; k < l1; k++)
                {
                    double c3 = inputPointer[k + (3 * l1)];
                    double c1 = inputPointer[k + l1];
                    double tr1 = c3 + c1;
                    double c0 = inputPointer[k];
                    double c2 = inputPointer[k + (2 * l1)];
                    double tr2 = c0 + c2;
                    int outputBase = 4 * k;
                    outputPointer[outputBase] = tr2 + tr1;
                    outputPointer[outputBase + 1] = c0 - c2;
                    outputPointer[outputBase + 2] = c3 - c1;
                    outputPointer[outputBase + 3] = tr2 - tr1;
                }
            }
        }

        private static unsafe void Radix4Forward(
            int ido,
            int l1,
            double[] input,
            double[] output,
            double[] twiddles)
        {
            const double HalfSqrt2 = 0.707106781186547524400844362104849;
            fixed (double* inputPointer = input)
            fixed (double* outputPointer = output)
            fixed (double* twiddlePointer = twiddles)
            {
                int inputGroupStride = ido * l1;
                int outputBatchStride = 4 * ido;
                for (int k = 0; k < l1; k++)
                {
                    double* inputGroup = inputPointer + (ido * k);
                    double* outputGroup = outputPointer + (outputBatchStride * k);
                    double c3 = inputGroup[3 * inputGroupStride];
                    double c1 = inputGroup[inputGroupStride];
                    double tr1 = c3 + c1;
                    outputGroup[2 * ido] = c3 - c1;
                    double c0 = inputGroup[0];
                    double c2 = inputGroup[2 * inputGroupStride];
                    double tr2 = c0 + c2;
                    outputGroup[(2 * ido) - 1] = c0 - c2;
                    outputGroup[0] = tr2 + tr1;
                    outputGroup[outputBatchStride - 1] = tr2 - tr1;
                }

                if ((ido & 1) == 0)
                {
                    for (int k = 0; k < l1; k++)
                    {
                        double* inputGroup = inputPointer + (ido * k) + ido - 1;
                        double* outputGroup = outputPointer + (outputBatchStride * k);
                        double c1 = inputGroup[inputGroupStride];
                        double c3 = inputGroup[3 * inputGroupStride];
                        double ti1 = -HalfSqrt2 * (c1 + c3);
                        double tr1 = HalfSqrt2 * (c1 - c3);
                        double c0 = inputGroup[0];
                        outputGroup[ido - 1] = c0 + tr1;
                        outputGroup[(3 * ido) - 1] = c0 - tr1;
                        double c2 = inputGroup[2 * inputGroupStride];
                        outputGroup[3 * ido] = ti1 + c2;
                        outputGroup[ido] = ti1 - c2;
                    }
                }

                if (ido <= 2)
                {
                    return;
                }

                int stride = ido - 1;
                for (int k = 0; k < l1; k++)
                {
                    double* inputGroup = inputPointer + (ido * k);
                    double* outputGroup = outputPointer + (outputBatchStride * k);
                    int i = 2;
                    if (Avx.IsSupported)
                    {
                        for (; i + 2 < ido; i += 4)
                        {
                            int ic = ido - i;
                            Vector256<double> cr2Ci2 = MultiplyConjugatePair(
                                Avx.LoadVector256(twiddlePointer + i - 2),
                                Avx.LoadVector256(inputGroup + inputGroupStride + i - 1));
                            Vector256<double> cr3Ci3 = MultiplyConjugatePair(
                                Avx.LoadVector256(twiddlePointer + stride + i - 2),
                                Avx.LoadVector256(inputGroup + (2 * inputGroupStride) + i - 1));
                            Vector256<double> cr4Ci4 = MultiplyConjugatePair(
                                Avx.LoadVector256(twiddlePointer + (2 * stride) + i - 2),
                                Avx.LoadVector256(inputGroup + (3 * inputGroupStride) + i - 1));

                            Vector256<double> tr1Ti1 = BlendImaginaryLanes(
                                Avx.Add(cr4Ci4, cr2Ci2),
                                Avx.Add(cr2Ci2, cr4Ci4));
                            Vector256<double> tr4Ti4 = BlendImaginaryLanes(
                                Avx.Subtract(cr4Ci4, cr2Ci2),
                                Avx.Subtract(cr2Ci2, cr4Ci4));
                            Vector256<double> c0 = Avx.LoadVector256(inputGroup + i - 1);
                            Vector256<double> tr2Ti2 = Avx.Add(c0, cr3Ci3);
                            Vector256<double> tr3Ti3 = Avx.Subtract(c0, cr3Ci3);

                            Vector256<double> firstOutput = BlendImaginaryLanes(
                                Avx.Add(tr2Ti2, tr1Ti1),
                                Avx.Add(tr1Ti1, tr2Ti2));
                            Vector256<double> fourthOutput = BlendImaginaryLanes(
                                Avx.Subtract(tr2Ti2, tr1Ti1),
                                Avx.Subtract(tr1Ti1, tr2Ti2));
                            Vector256<double> ti4Tr4 = Avx.Permute(tr4Ti4, 0x5);
                            Vector256<double> thirdOutput = BlendImaginaryLanes(
                                Avx.Add(tr3Ti3, ti4Tr4),
                                Avx.Add(ti4Tr4, tr3Ti3));
                            Vector256<double> secondOutput = BlendImaginaryLanes(
                                Avx.Subtract(tr3Ti3, ti4Tr4),
                                Avx.Subtract(ti4Tr4, tr3Ti3));

                            Avx.Store(outputGroup + i - 1, firstOutput);
                            Avx.Store(outputGroup + (2 * ido) + i - 1, thirdOutput);
                            Avx.Store(
                                outputGroup + (3 * ido) + ic - 3,
                                SwapComplexPairOrder(fourthOutput));
                            Avx.Store(
                                outputGroup + ido + ic - 3,
                                SwapComplexPairOrder(secondOutput));
                        }
                    }

                    for (; i < ido; i += 2)
                    {
                        int ic = ido - i;
                        MultiplyConjugate(twiddlePointer[i - 2], twiddlePointer[i - 1],
                            inputGroup[inputGroupStride + i - 1], inputGroup[inputGroupStride + i],
                            out double cr2, out double ci2);
                        MultiplyConjugate(twiddlePointer[stride + i - 2], twiddlePointer[stride + i - 1],
                            inputGroup[(2 * inputGroupStride) + i - 1], inputGroup[(2 * inputGroupStride) + i],
                            out double cr3, out double ci3);
                        MultiplyConjugate(twiddlePointer[(2 * stride) + i - 2], twiddlePointer[(2 * stride) + i - 1],
                            inputGroup[(3 * inputGroupStride) + i - 1], inputGroup[(3 * inputGroupStride) + i],
                            out double cr4, out double ci4);

                        double tr1 = cr4 + cr2;
                        double tr4 = cr4 - cr2;
                        double ti1 = ci2 + ci4;
                        double ti4 = ci2 - ci4;
                        double c0r = inputGroup[i - 1];
                        double tr2 = c0r + cr3;
                        double tr3 = c0r - cr3;
                        double c0i = inputGroup[i];
                        double ti2 = c0i + ci3;
                        double ti3 = c0i - ci3;

                        outputGroup[i - 1] = tr2 + tr1;
                        outputGroup[(3 * ido) + ic - 1] = tr2 - tr1;
                        outputGroup[i] = ti1 + ti2;
                        outputGroup[(3 * ido) + ic] = ti1 - ti2;
                        outputGroup[(2 * ido) + i - 1] = tr3 + ti4;
                        outputGroup[ido + ic - 1] = tr3 - ti4;
                        outputGroup[(2 * ido) + i] = tr4 + ti3;
                        outputGroup[ido + ic] = tr4 - ti3;
                    }
                }
            }
        }

        private static void Radix2Backward(
            int ido,
            int l1,
            double[] input,
            double[] output,
            double[] twiddles)
        {
            for (int k = 0; k < l1; k++)
            {
                double left = input[BackwardInput(0, 0, k, ido, 2)];
                double right = input[BackwardInput(ido - 1, 1, k, ido, 2)];
                output[BackwardOutput(0, k, 0, ido, l1)] = left + right;
                output[BackwardOutput(0, k, 1, ido, l1)] = left - right;
            }

            if ((ido & 1) == 0)
            {
                for (int k = 0; k < l1; k++)
                {
                    output[BackwardOutput(ido - 1, k, 0, ido, l1)] =
                        2.0 * input[BackwardInput(ido - 1, 0, k, ido, 2)];
                    output[BackwardOutput(ido - 1, k, 1, ido, l1)] =
                        -2.0 * input[BackwardInput(0, 1, k, ido, 2)];
                }
            }

            if (ido <= 2)
            {
                return;
            }

            for (int k = 0; k < l1; k++)
            {
                for (int i = 2; i < ido; i += 2)
                {
                    int ic = ido - i;
                    double c1 = input[BackwardInput(i - 1, 0, k, ido, 2)];
                    double c2 = input[BackwardInput(ic - 1, 1, k, ido, 2)];
                    output[BackwardOutput(i - 1, k, 0, ido, l1)] = c1 + c2;
                    double tr2 = c1 - c2;
                    double c3 = input[BackwardInput(i, 0, k, ido, 2)];
                    double c4 = input[BackwardInput(ic, 1, k, ido, 2)];
                    double ti2 = c3 + c4;
                    output[BackwardOutput(i, k, 0, ido, l1)] = c3 - c4;
                    MultiplyConjugate(
                        twiddles[i - 2],
                        twiddles[i - 1],
                        ti2,
                        tr2,
                        out output[BackwardOutput(i, k, 1, ido, l1)],
                        out output[BackwardOutput(i - 1, k, 1, ido, l1)]);
                }
            }
        }

        private static unsafe void Radix4Backward(
            int ido,
            int l1,
            double[] input,
            double[] output,
            double[] twiddles,
            bool permitAvx)
        {
            const double Sqrt2 = 1.414213562373095048801688724209698;
            fixed (double* inputPointer = input)
            fixed (double* outputPointer = output)
            fixed (double* twiddlePointer = twiddles)
            {
                int inputGroupStride = 4 * ido;
                int outputGroupStride = ido * l1;
                int firstGroup = 0;
                if (ido == 1 && permitAvx && Avx.IsSupported)
                {
                    Vector256<double> two = Vector256.Create(2.0);
                    int vectorizedEnd = l1 & ~(Vector256<double>.Count - 1);
                    for (; firstGroup < vectorizedEnd; firstGroup += Vector256<double>.Count)
                    {
                        double* inputBatch = inputPointer + (4 * firstGroup);
                        Vector256<double> row0 = Avx.LoadVector256(inputBatch);
                        Vector256<double> row1 = Avx.LoadVector256(inputBatch + 4);
                        Vector256<double> row2 = Avx.LoadVector256(inputBatch + 8);
                        Vector256<double> row3 = Avx.LoadVector256(inputBatch + 12);
                        Vector256<double> even01 = Avx.UnpackLow(row0, row1);
                        Vector256<double> odd01 = Avx.UnpackHigh(row0, row1);
                        Vector256<double> even23 = Avx.UnpackLow(row2, row3);
                        Vector256<double> odd23 = Avx.UnpackHigh(row2, row3);
                        Vector256<double> c0 = Avx.Permute2x128(even01, even23, 0x20);
                        Vector256<double> c1 = Avx.Permute2x128(odd01, odd23, 0x20);
                        Vector256<double> c2 = Avx.Permute2x128(even01, even23, 0x31);
                        Vector256<double> c3 = Avx.Permute2x128(odd01, odd23, 0x31);
                        Vector256<double> tr2 = Avx.Add(c0, c3);
                        Vector256<double> tr1 = Avx.Subtract(c0, c3);
                        Vector256<double> tr3 = Avx.Multiply(two, c1);
                        Vector256<double> tr4 = Avx.Multiply(two, c2);
                        Avx.Store(outputPointer + firstGroup, Avx.Add(tr2, tr3));
                        Avx.Store(
                            outputPointer + l1 + firstGroup,
                            Avx.Subtract(tr1, tr4));
                        Avx.Store(
                            outputPointer + (2 * l1) + firstGroup,
                            Avx.Subtract(tr2, tr3));
                        Avx.Store(
                            outputPointer + (3 * l1) + firstGroup,
                            Avx.Add(tr1, tr4));
                    }
                }

                for (int k = firstGroup; k < l1; k++)
                {
                    double* inputGroup = inputPointer + (inputGroupStride * k);
                    double* outputGroup = outputPointer + (ido * k);
                    double c0 = inputGroup[0];
                    double c3 = inputGroup[inputGroupStride - 1];
                    double tr2 = c0 + c3;
                    double tr1 = c0 - c3;
                    double tr3 = 2.0 * inputGroup[(2 * ido) - 1];
                    double tr4 = 2.0 * inputGroup[2 * ido];
                    outputGroup[0] = tr2 + tr3;
                    outputGroup[2 * outputGroupStride] = tr2 - tr3;
                    outputGroup[3 * outputGroupStride] = tr1 + tr4;
                    outputGroup[outputGroupStride] = tr1 - tr4;
                }

                if ((ido & 1) == 0)
                {
                    for (int k = 0; k < l1; k++)
                    {
                        double* inputGroup = inputPointer + (inputGroupStride * k);
                        double* outputGroup = outputPointer + (ido * k) + ido - 1;
                        double c3 = inputGroup[3 * ido];
                        double c1 = inputGroup[ido];
                        double ti1 = c3 + c1;
                        double ti2 = c3 - c1;
                        double c0 = inputGroup[ido - 1];
                        double c2 = inputGroup[(3 * ido) - 1];
                        double tr2 = c0 + c2;
                        double tr1 = c0 - c2;
                        outputGroup[0] = tr2 + tr2;
                        outputGroup[outputGroupStride] = Sqrt2 * (tr1 - ti1);
                        outputGroup[2 * outputGroupStride] = ti2 + ti2;
                        outputGroup[3 * outputGroupStride] = -Sqrt2 * (tr1 + ti1);
                    }
                }

                if (ido <= 2)
                {
                    return;
                }

                int stride = ido - 1;
                for (int k = 0; k < l1; k++)
                {
                    double* inputGroup = inputPointer + (inputGroupStride * k);
                    double* outputGroup = outputPointer + (ido * k);
                    int i = 2;
                    if (permitAvx && Avx.IsSupported)
                    {
                        for (; i + 2 < ido; i += 4)
                        {
                            int ic = ido - i;
                            Vector256<double> firstInput = Avx.LoadVector256(inputGroup + i - 1);
                            Vector256<double> fourthInput = SwapComplexPairOrder(
                                Avx.LoadVector256(inputGroup + (3 * ido) + ic - 3));
                            Vector256<double> firstSum = Avx.Add(firstInput, fourthInput);
                            Vector256<double> firstDifference = Avx.Subtract(firstInput, fourthInput);

                            Vector256<double> thirdInput =
                                Avx.LoadVector256(inputGroup + (2 * ido) + i - 1);
                            Vector256<double> secondInput = SwapComplexPairOrder(
                                Avx.LoadVector256(inputGroup + ido + ic - 3));
                            Vector256<double> secondSum = Avx.Add(thirdInput, secondInput);
                            Vector256<double> secondDifference = Avx.Subtract(thirdInput, secondInput);

                            Vector256<double> directLeft =
                                BlendImaginaryLanes(firstSum, firstDifference);
                            Vector256<double> directRight =
                                BlendImaginaryLanes(secondSum, secondDifference);
                            Avx.Store(outputGroup + i - 1, Avx.Add(directLeft, directRight));

                            Vector256<double> ti1Tr1 = BlendImaginaryLanes(
                                Avx.Permute(firstSum, 0xF),
                                Avx.Permute(firstDifference, 0x0));
                            Vector256<double> ti4Tr4 = BlendImaginaryLanes(
                                Avx.Permute(secondDifference, 0x0),
                                Avx.Permute(secondSum, 0xF));
                            Vector256<double> ci2Cr2 = BlendImaginaryLanes(
                                Avx.Add(ti1Tr1, ti4Tr4),
                                Avx.Subtract(ti1Tr1, ti4Tr4));
                            Vector256<double> ci4Cr4 = BlendImaginaryLanes(
                                Avx.Subtract(ti1Tr1, ti4Tr4),
                                Avx.Add(ti1Tr1, ti4Tr4));

                            Vector256<double> ti2Tr2 = BlendImaginaryLanes(
                                Avx.Permute(firstDifference, 0xF),
                                Avx.Permute(firstSum, 0x0));
                            Vector256<double> ti3Tr3 = BlendImaginaryLanes(
                                Avx.Permute(secondDifference, 0xF),
                                Avx.Permute(secondSum, 0x0));
                            Vector256<double> ci3Cr3 = Avx.Subtract(ti2Tr2, ti3Tr3);

                            Vector256<double> secondOutput = MultiplyConjugatePair(
                                Avx.LoadVector256(twiddlePointer + i - 2),
                                ci2Cr2);
                            Vector256<double> thirdOutput = MultiplyConjugatePair(
                                Avx.LoadVector256(twiddlePointer + stride + i - 2),
                                ci3Cr3);
                            Vector256<double> fourthOutput = MultiplyConjugatePair(
                                Avx.LoadVector256(twiddlePointer + (2 * stride) + i - 2),
                                ci4Cr4);
                            Avx.Store(
                                outputGroup + outputGroupStride + i - 1,
                                Avx.Permute(secondOutput, 0x5));
                            Avx.Store(
                                outputGroup + (2 * outputGroupStride) + i - 1,
                                Avx.Permute(thirdOutput, 0x5));
                            Avx.Store(
                                outputGroup + (3 * outputGroupStride) + i - 1,
                                Avx.Permute(fourthOutput, 0x5));
                        }
                    }

                    for (; i < ido; i += 2)
                    {
                        int ic = ido - i;
                        double c10 = inputGroup[i - 1];
                        double c43 = inputGroup[(3 * ido) + ic - 1];
                        double tr2 = c10 + c43;
                        double tr1 = c10 - c43;
                        double c20 = inputGroup[i];
                        double c53 = inputGroup[(3 * ido) + ic];
                        double ti1 = c20 + c53;
                        double ti2 = c20 - c53;
                        double c32 = inputGroup[(2 * ido) + i];
                        double c61 = inputGroup[ido + ic];
                        double tr4 = c32 + c61;
                        double ti3 = c32 - c61;
                        double c42 = inputGroup[(2 * ido) + i - 1];
                        double c71 = inputGroup[ido + ic - 1];
                        double tr3 = c42 + c71;
                        double ti4 = c42 - c71;

                        outputGroup[i - 1] = tr2 + tr3;
                        double cr3 = tr2 - tr3;
                        outputGroup[i] = ti2 + ti3;
                        double ci3 = ti2 - ti3;
                        double cr4 = tr1 + tr4;
                        double cr2 = tr1 - tr4;
                        double ci2 = ti1 + ti4;
                        double ci4 = ti1 - ti4;

                        MultiplyConjugate(twiddlePointer[i - 2], twiddlePointer[i - 1], ci2, cr2,
                            out outputGroup[outputGroupStride + i],
                            out outputGroup[outputGroupStride + i - 1]);
                        MultiplyConjugate(twiddlePointer[stride + i - 2], twiddlePointer[stride + i - 1], ci3, cr3,
                            out outputGroup[(2 * outputGroupStride) + i],
                            out outputGroup[(2 * outputGroupStride) + i - 1]);
                        MultiplyConjugate(
                            twiddlePointer[(2 * stride) + i - 2],
                            twiddlePointer[(2 * stride) + i - 1],
                            ci4,
                            cr4,
                            out outputGroup[(3 * outputGroupStride) + i],
                            out outputGroup[(3 * outputGroupStride) + i - 1]);
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<double> BlendImaginaryLanes(
            Vector256<double> realLanes,
            Vector256<double> imaginaryLanes)
            => Avx.Blend(realLanes, imaginaryLanes, 0b1010);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<double> MultiplyConjugatePair(
            Vector256<double> twiddles,
            Vector256<double> values)
        {
            Vector256<double> c = Avx.Permute(twiddles, 0x0);
            Vector256<double> d = Avx.Permute(twiddles, 0xF);
            Vector256<double> swappedValues = Avx.Permute(values, 0x5);
            Vector256<double> cProduct = Avx.Multiply(c, values);
            Vector256<double> dProduct = Avx.Multiply(d, swappedValues);
            return BlendImaginaryLanes(
                Avx.Add(cProduct, dProduct),
                Avx.Subtract(cProduct, dProduct));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<double> SwapComplexPairOrder(Vector256<double> values)
            => Avx.Permute2x128(values, values, 0x01);

        private static void MultiplyConjugate(
            double c,
            double d,
            double e,
            double f,
            out double real,
            out double imaginary)
        {
            real = (c * e) + (d * f);
            imaginary = (c * f) - (d * e);
        }

        private static int ForwardInput(int a, int b, int c, int ido, int l1)
            => a + (ido * (b + (l1 * c)));

        private static int ForwardOutput(int a, int b, int c, int ido, int radix)
            => a + (ido * (b + (radix * c)));

        private static int BackwardInput(int a, int b, int c, int ido, int radix)
            => a + (ido * (b + (radix * c)));

        private static int BackwardOutput(int a, int b, int c, int ido, int l1)
            => a + (ido * (b + (l1 * c)));
    }
}
