// Float32 mixed-radix real FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftReal32
{
    private sealed partial class Plan
    {
        private static void Radix2Backward(
            int ido,
            int l1,
            float[] input,
            float[] output,
            float[] twiddles)
        {
            for (int k = 0; k < l1; k++)
            {
                float left = input[BackwardInput(0, 0, k, ido, 2)];
                float right = input[BackwardInput(ido - 1, 1, k, ido, 2)];
                output[BackwardOutput(0, k, 0, ido, l1)] = left + right;
                output[BackwardOutput(0, k, 1, ido, l1)] = left - right;
            }

            if ((ido & 1) == 0)
            {
                for (int k = 0; k < l1; k++)
                {
                    output[BackwardOutput(ido - 1, k, 0, ido, l1)] =
                        2.0f * input[BackwardInput(ido - 1, 0, k, ido, 2)];
                    output[BackwardOutput(ido - 1, k, 1, ido, l1)] =
                        -2.0f * input[BackwardInput(0, 1, k, ido, 2)];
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
                    float c1 = input[BackwardInput(i - 1, 0, k, ido, 2)];
                    float c2 = input[BackwardInput(ic - 1, 1, k, ido, 2)];
                    output[BackwardOutput(i - 1, k, 0, ido, l1)] = c1 + c2;
                    float tr2 = c1 - c2;
                    float c3 = input[BackwardInput(i, 0, k, ido, 2)];
                    float c4 = input[BackwardInput(ic, 1, k, ido, 2)];
                    float ti2 = c3 + c4;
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

        private static void Radix3Backward(
            int ido,
            int l1,
            float[] input,
            float[] output,
            float[] twiddles)
        {
            const float TauReal = -0.5f;
            const float TauImaginary =
                0.8660254037844386467637231707529362f;
            for (int k = 0; k < l1; k++)
            {
                float tr2 =
                    2.0f * input[BackwardInput(ido - 1, 1, k, ido, 3)];
                float cr2 = input[BackwardInput(0, 0, k, ido, 3)]
                    + (TauReal * tr2);
                output[BackwardOutput(0, k, 0, ido, l1)] =
                    input[BackwardInput(0, 0, k, ido, 3)] + tr2;
                float ci3 =
                    2.0f * TauImaginary
                    * input[BackwardInput(0, 2, k, ido, 3)];
                output[BackwardOutput(0, k, 2, ido, l1)] =
                    cr2 + ci3;
                output[BackwardOutput(0, k, 1, ido, l1)] =
                    cr2 - ci3;
            }

            if (ido == 1)
            {
                return;
            }

            int stride = ido - 1;
            for (int k = 0; k < l1; k++)
            {
                for (int i = 2, inverse = ido - 2;
                    i < ido;
                    i += 2, inverse -= 2)
                {
                    float tr2 =
                        input[BackwardInput(i - 1, 2, k, ido, 3)]
                        + input[BackwardInput(
                            inverse - 1,
                            1,
                            k,
                            ido,
                            3)];
                    float ti2 =
                        input[BackwardInput(i, 2, k, ido, 3)]
                        - input[BackwardInput(inverse, 1, k, ido, 3)];
                    float c0Real =
                        input[BackwardInput(i - 1, 0, k, ido, 3)];
                    float c0Imaginary =
                        input[BackwardInput(i, 0, k, ido, 3)];
                    float cr2 = c0Real + (TauReal * tr2);
                    float ci2 = c0Imaginary + (TauReal * ti2);
                    output[BackwardOutput(i - 1, k, 0, ido, l1)] =
                        c0Real + tr2;
                    output[BackwardOutput(i, k, 0, ido, l1)] =
                        c0Imaginary + ti2;
                    float cr3 = TauImaginary
                        * (input[BackwardInput(i - 1, 2, k, ido, 3)]
                            - input[BackwardInput(
                                inverse - 1,
                                1,
                                k,
                                ido,
                                3)]);
                    float ci3 = TauImaginary
                        * (input[BackwardInput(i, 2, k, ido, 3)]
                            + input[BackwardInput(
                                inverse,
                                1,
                                k,
                                ido,
                                3)]);
                    Pair(out float dr3, out float dr2, cr2, ci3);
                    Pair(out float di2, out float di3, ci2, cr3);
                    MultiplyConjugate(
                        twiddles[i - 2],
                        twiddles[i - 1],
                        di2,
                        dr2,
                        out output[BackwardOutput(i, k, 1, ido, l1)],
                        out output[BackwardOutput(i - 1, k, 1, ido, l1)]);
                    MultiplyConjugate(
                        twiddles[stride + i - 2],
                        twiddles[stride + i - 1],
                        di3,
                        dr3,
                        out output[BackwardOutput(i, k, 2, ido, l1)],
                        out output[BackwardOutput(i - 1, k, 2, ido, l1)]);
                }
            }
        }

        private static void Radix5Backward(
            int ido,
            int l1,
            float[] input,
            float[] output,
            float[] twiddles)
        {
            const float Tr11 =
                0.3090169943749474241022934171828191f;
            const float Ti11 =
                0.9510565162951535721164393333793821f;
            const float Tr12 =
                -0.8090169943749474241022934171828191f;
            const float Ti12 =
                0.5877852522924731291687059546390728f;
            for (int k = 0; k < l1; k++)
            {
                float ti5 =
                    2.0f * input[BackwardInput(0, 2, k, ido, 5)];
                float ti4 =
                    2.0f * input[BackwardInput(0, 4, k, ido, 5)];
                float tr2 =
                    2.0f * input[BackwardInput(ido - 1, 1, k, ido, 5)];
                float tr3 =
                    2.0f * input[BackwardInput(ido - 1, 3, k, ido, 5)];
                float c0 = input[BackwardInput(0, 0, k, ido, 5)];
                output[BackwardOutput(0, k, 0, ido, l1)] =
                    (c0 + tr2) + tr3;
                float cr2 = (c0 + (Tr11 * tr2)) + (Tr12 * tr3);
                float cr3 = (c0 + (Tr12 * tr2)) + (Tr11 * tr3);
                MultiplyConjugate(
                    Ti11,
                    Ti12,
                    ti5,
                    ti4,
                    out float ci5,
                    out float ci4);
                output[BackwardOutput(0, k, 4, ido, l1)] =
                    cr2 + ci5;
                output[BackwardOutput(0, k, 1, ido, l1)] =
                    cr2 - ci5;
                output[BackwardOutput(0, k, 3, ido, l1)] =
                    cr3 + ci4;
                output[BackwardOutput(0, k, 2, ido, l1)] =
                    cr3 - ci4;
            }

            if (ido == 1)
            {
                return;
            }

            int stride = ido - 1;
            for (int k = 0; k < l1; k++)
            {
                for (int i = 2, inverse = ido - 2;
                    i < ido;
                    i += 2, inverse -= 2)
                {
                    Pair(
                        out float tr2,
                        out float tr5,
                        input[BackwardInput(i - 1, 2, k, ido, 5)],
                        input[BackwardInput(
                            inverse - 1,
                            1,
                            k,
                            ido,
                            5)]);
                    Pair(
                        out float ti5,
                        out float ti2,
                        input[BackwardInput(i, 2, k, ido, 5)],
                        input[BackwardInput(inverse, 1, k, ido, 5)]);
                    Pair(
                        out float tr3,
                        out float tr4,
                        input[BackwardInput(i - 1, 4, k, ido, 5)],
                        input[BackwardInput(
                            inverse - 1,
                            3,
                            k,
                            ido,
                            5)]);
                    Pair(
                        out float ti4,
                        out float ti3,
                        input[BackwardInput(i, 4, k, ido, 5)],
                        input[BackwardInput(inverse, 3, k, ido, 5)]);
                    float c0Real =
                        input[BackwardInput(i - 1, 0, k, ido, 5)];
                    float c0Imaginary =
                        input[BackwardInput(i, 0, k, ido, 5)];
                    output[BackwardOutput(i - 1, k, 0, ido, l1)] =
                        (c0Real + tr2) + tr3;
                    output[BackwardOutput(i, k, 0, ido, l1)] =
                        (c0Imaginary + ti2) + ti3;
                    float cr2 =
                        (c0Real + (Tr11 * tr2)) + (Tr12 * tr3);
                    float ci2 =
                        (c0Imaginary + (Tr11 * ti2)) + (Tr12 * ti3);
                    float cr3 =
                        (c0Real + (Tr12 * tr2)) + (Tr11 * tr3);
                    float ci3 =
                        (c0Imaginary + (Tr12 * ti2)) + (Tr11 * ti3);
                    MultiplyConjugate(
                        Ti11,
                        Ti12,
                        tr5,
                        tr4,
                        out float cr5,
                        out float cr4);
                    MultiplyConjugate(
                        Ti11,
                        Ti12,
                        ti5,
                        ti4,
                        out float ci5,
                        out float ci4);
                    Pair(out float dr4, out float dr3, cr3, ci4);
                    Pair(out float di3, out float di4, ci3, cr4);
                    Pair(out float dr5, out float dr2, cr2, ci5);
                    Pair(out float di2, out float di5, ci2, cr5);
                    MultiplyConjugate(
                        twiddles[i - 2],
                        twiddles[i - 1],
                        di2,
                        dr2,
                        out output[BackwardOutput(i, k, 1, ido, l1)],
                        out output[BackwardOutput(i - 1, k, 1, ido, l1)]);
                    MultiplyConjugate(
                        twiddles[stride + i - 2],
                        twiddles[stride + i - 1],
                        di3,
                        dr3,
                        out output[BackwardOutput(i, k, 2, ido, l1)],
                        out output[BackwardOutput(i - 1, k, 2, ido, l1)]);
                    MultiplyConjugate(
                        twiddles[(2 * stride) + i - 2],
                        twiddles[(2 * stride) + i - 1],
                        di4,
                        dr4,
                        out output[BackwardOutput(i, k, 3, ido, l1)],
                        out output[BackwardOutput(i - 1, k, 3, ido, l1)]);
                    MultiplyConjugate(
                        twiddles[(3 * stride) + i - 2],
                        twiddles[(3 * stride) + i - 1],
                        di5,
                        dr5,
                        out output[BackwardOutput(i, k, 4, ido, l1)],
                        out output[BackwardOutput(i - 1, k, 4, ido, l1)]);
                }
            }
        }

        private static void Radix4Backward(
            int ido,
            int l1,
            float[] input,
            float[] output,
            float[] twiddles)
        {
            const float Sqrt2 = 1.414213562373095048801688724209698f;
            for (int k = 0; k < l1; k++)
            {
                float c0 = input[BackwardInput(0, 0, k, ido)];
                float c3 = input[BackwardInput(ido - 1, 3, k, ido)];
                float tr2 = c0 + c3;
                float tr1 = c0 - c3;
                float tr3 = 2.0f * input[BackwardInput(ido - 1, 1, k, ido)];
                float tr4 = 2.0f * input[BackwardInput(0, 2, k, ido)];
                output[BackwardOutput(0, k, 0, ido, l1)] = tr2 + tr3;
                output[BackwardOutput(0, k, 2, ido, l1)] = tr2 - tr3;
                output[BackwardOutput(0, k, 3, ido, l1)] = tr1 + tr4;
                output[BackwardOutput(0, k, 1, ido, l1)] = tr1 - tr4;
            }

            if ((ido & 1) == 0)
            {
                for (int k = 0; k < l1; k++)
                {
                    float c3 = input[BackwardInput(0, 3, k, ido)];
                    float c1 = input[BackwardInput(0, 1, k, ido)];
                    float ti1 = c3 + c1;
                    float ti2 = c3 - c1;
                    float c0 = input[BackwardInput(ido - 1, 0, k, ido)];
                    float c2 = input[BackwardInput(ido - 1, 2, k, ido)];
                    float tr2 = c0 + c2;
                    float tr1 = c0 - c2;
                    output[BackwardOutput(ido - 1, k, 0, ido, l1)] = tr2 + tr2;
                    output[BackwardOutput(ido - 1, k, 1, ido, l1)] =
                        Sqrt2 * (tr1 - ti1);
                    output[BackwardOutput(ido - 1, k, 2, ido, l1)] = ti2 + ti2;
                    output[BackwardOutput(ido - 1, k, 3, ido, l1)] =
                        -Sqrt2 * (tr1 + ti1);
                }
            }

            if (ido <= 2)
            {
                return;
            }

            int stride = ido - 1;
            for (int k = 0; k < l1; k++)
            {
                for (int i = 2; i < ido; i += 2)
                {
                    int ic = ido - i;
                    float c10 = input[BackwardInput(i - 1, 0, k, ido)];
                    float c43 = input[BackwardInput(ic - 1, 3, k, ido)];
                    float tr2 = c10 + c43;
                    float tr1 = c10 - c43;
                    float c20 = input[BackwardInput(i, 0, k, ido)];
                    float c53 = input[BackwardInput(ic, 3, k, ido)];
                    float ti1 = c20 + c53;
                    float ti2 = c20 - c53;
                    float c32 = input[BackwardInput(i, 2, k, ido)];
                    float c61 = input[BackwardInput(ic, 1, k, ido)];
                    float tr4 = c32 + c61;
                    float ti3 = c32 - c61;
                    float c42 = input[BackwardInput(i - 1, 2, k, ido)];
                    float c71 = input[BackwardInput(ic - 1, 1, k, ido)];
                    float tr3 = c42 + c71;
                    float ti4 = c42 - c71;

                    output[BackwardOutput(i - 1, k, 0, ido, l1)] = tr2 + tr3;
                    float cr3 = tr2 - tr3;
                    output[BackwardOutput(i, k, 0, ido, l1)] = ti2 + ti3;
                    float ci3 = ti2 - ti3;
                    float cr4 = tr1 + tr4;
                    float cr2 = tr1 - tr4;
                    float ci2 = ti1 + ti4;
                    float ci4 = ti1 - ti4;

                    MultiplyConjugate(
                        twiddles[i - 2],
                        twiddles[i - 1],
                        ci2,
                        cr2,
                        out output[BackwardOutput(i, k, 1, ido, l1)],
                        out output[BackwardOutput(i - 1, k, 1, ido, l1)]);
                    MultiplyConjugate(
                        twiddles[stride + i - 2],
                        twiddles[stride + i - 1],
                        ci3,
                        cr3,
                        out output[BackwardOutput(i, k, 2, ido, l1)],
                        out output[BackwardOutput(i - 1, k, 2, ido, l1)]);
                    MultiplyConjugate(
                        twiddles[(2 * stride) + i - 2],
                        twiddles[(2 * stride) + i - 1],
                        ci4,
                        cr4,
                        out output[BackwardOutput(i, k, 3, ido, l1)],
                        out output[BackwardOutput(i - 1, k, 3, ido, l1)]);
                }
            }
        }
    }
}
