// Float32 mixed-radix real FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftReal32
{
    private sealed partial class Plan
    {
        private static void RadixGenericBackward(
            int ido,
            int radix,
            int l1,
            float[] input,
            float[] output,
            float[] twiddles,
            float[] genericTwiddles)
        {
            int halfRadix = (radix + 1) / 2;
            int flattenedLength = ido * l1;

            for (int k = 0; k < l1; k++)
            {
                for (int i = 0; i < ido; i++)
                {
                    output[GenericC1(i, k, 0, ido, l1)] =
                        input[GenericPacked(i, 0, k, ido, radix)];
                }
            }

            for (int j = 1, inverseJ = radix - 1;
                j < halfRadix;
                j++, inverseJ--)
            {
                int packedIndex = (2 * j) - 1;
                for (int k = 0; k < l1; k++)
                {
                    output[GenericC1(0, k, j, ido, l1)] =
                        2.0f * input[GenericPacked(
                            ido - 1,
                            packedIndex,
                            k,
                            ido,
                            radix)];
                    output[GenericC1(0, k, inverseJ, ido, l1)] =
                        2.0f * input[GenericPacked(
                            0,
                            packedIndex + 1,
                            k,
                            ido,
                            radix)];
                }
            }

            if (ido != 1)
            {
                for (int j = 1, inverseJ = radix - 1;
                    j < halfRadix;
                    j++, inverseJ--)
                {
                    int packedIndex = (2 * j) - 1;
                    for (int k = 0; k < l1; k++)
                    {
                        for (int i = 1, inverse = ido - i - 2;
                            i <= ido - 2;
                            i += 2, inverse -= 2)
                        {
                            output[GenericC1(i, k, j, ido, l1)] =
                                input[GenericPacked(
                                    i,
                                    packedIndex + 1,
                                    k,
                                    ido,
                                    radix)]
                                + input[GenericPacked(
                                    inverse,
                                    packedIndex,
                                    k,
                                    ido,
                                    radix)];
                            output[GenericC1(
                                i,
                                k,
                                inverseJ,
                                ido,
                                l1)] =
                                input[GenericPacked(
                                    i,
                                    packedIndex + 1,
                                    k,
                                    ido,
                                    radix)]
                                - input[GenericPacked(
                                    inverse,
                                    packedIndex,
                                    k,
                                    ido,
                                    radix)];
                            output[GenericC1(i + 1, k, j, ido, l1)] =
                                input[GenericPacked(
                                    i + 1,
                                    packedIndex + 1,
                                    k,
                                    ido,
                                    radix)]
                                - input[GenericPacked(
                                    inverse + 1,
                                    packedIndex,
                                    k,
                                    ido,
                                    radix)];
                            output[GenericC1(
                                i + 1,
                                k,
                                inverseJ,
                                ido,
                                l1)] =
                                input[GenericPacked(
                                    i + 1,
                                    packedIndex + 1,
                                    k,
                                    ido,
                                    radix)]
                                + input[GenericPacked(
                                    inverse + 1,
                                    packedIndex,
                                    k,
                                    ido,
                                    radix)];
                        }
                    }
                }
            }

            for (int l = 1, inverseL = radix - 1;
                l < halfRadix;
                l++, inverseL--)
            {
                for (int flattened = 0;
                    flattened < flattenedLength;
                    flattened++)
                {
                    input[GenericC2(flattened, l, flattenedLength)] =
                        (output[GenericC2(flattened, 0, flattenedLength)]
                            + (genericTwiddles[2 * l]
                                * output[GenericC2(
                                    flattened,
                                    1,
                                    flattenedLength)]))
                            + (genericTwiddles[4 * l]
                                * output[GenericC2(
                                    flattened,
                                    2,
                                    flattenedLength)]);
                    input[GenericC2(
                        flattened,
                        inverseL,
                        flattenedLength)] =
                        (genericTwiddles[(2 * l) + 1]
                            * output[GenericC2(
                                flattened,
                                radix - 1,
                                flattenedLength)])
                        + (genericTwiddles[(4 * l) + 1]
                            * output[GenericC2(
                                flattened,
                                radix - 2,
                                flattenedLength)]);
                }

                int angleIndex = 2 * l;
                int j = 3;
                int inverseJ = radix - 3;
                for (;
                    j < halfRadix - 3;
                    j += 4, inverseJ -= 4)
                {
                    angleIndex += l;
                    if (angleIndex > radix)
                    {
                        angleIndex -= radix;
                    }

                    float ar1 = genericTwiddles[2 * angleIndex];
                    float ai1 = genericTwiddles[(2 * angleIndex) + 1];
                    angleIndex += l;
                    if (angleIndex > radix)
                    {
                        angleIndex -= radix;
                    }

                    float ar2 = genericTwiddles[2 * angleIndex];
                    float ai2 = genericTwiddles[(2 * angleIndex) + 1];
                    angleIndex += l;
                    if (angleIndex > radix)
                    {
                        angleIndex -= radix;
                    }

                    float ar3 = genericTwiddles[2 * angleIndex];
                    float ai3 = genericTwiddles[(2 * angleIndex) + 1];
                    angleIndex += l;
                    if (angleIndex > radix)
                    {
                        angleIndex -= radix;
                    }

                    float ar4 = genericTwiddles[2 * angleIndex];
                    float ai4 = genericTwiddles[(2 * angleIndex) + 1];
                    for (int flattened = 0;
                        flattened < flattenedLength;
                        flattened++)
                    {
                        int inputIndex =
                            GenericC2(flattened, l, flattenedLength);
                        input[inputIndex] +=
                            ((ar1 * output[GenericC2(
                                flattened,
                                j,
                                flattenedLength)])
                            + (ar2 * output[GenericC2(
                                flattened,
                                j + 1,
                                flattenedLength)]))
                            + ((ar3 * output[GenericC2(
                                flattened,
                                j + 2,
                                flattenedLength)])
                            + (ar4 * output[GenericC2(
                                flattened,
                                j + 3,
                                flattenedLength)]));
                        int inverseInputIndex = GenericC2(
                            flattened,
                            inverseL,
                            flattenedLength);
                        input[inverseInputIndex] +=
                            ((ai1 * output[GenericC2(
                                flattened,
                                inverseJ,
                                flattenedLength)])
                            + (ai2 * output[GenericC2(
                                flattened,
                                inverseJ - 1,
                                flattenedLength)]))
                            + ((ai3 * output[GenericC2(
                                flattened,
                                inverseJ - 2,
                                flattenedLength)])
                            + (ai4 * output[GenericC2(
                                flattened,
                                inverseJ - 3,
                                flattenedLength)]));
                    }
                }

                for (;
                    j < halfRadix - 1;
                    j += 2, inverseJ -= 2)
                {
                    angleIndex += l;
                    if (angleIndex > radix)
                    {
                        angleIndex -= radix;
                    }

                    float ar1 = genericTwiddles[2 * angleIndex];
                    float ai1 = genericTwiddles[(2 * angleIndex) + 1];
                    angleIndex += l;
                    if (angleIndex > radix)
                    {
                        angleIndex -= radix;
                    }

                    float ar2 = genericTwiddles[2 * angleIndex];
                    float ai2 = genericTwiddles[(2 * angleIndex) + 1];
                    for (int flattened = 0;
                        flattened < flattenedLength;
                        flattened++)
                    {
                        int inputIndex =
                            GenericC2(flattened, l, flattenedLength);
                        input[inputIndex] +=
                            (ar1 * output[GenericC2(
                                flattened,
                                j,
                                flattenedLength)])
                            + (ar2 * output[GenericC2(
                                flattened,
                                j + 1,
                                flattenedLength)]);
                        int inverseInputIndex = GenericC2(
                            flattened,
                            inverseL,
                            flattenedLength);
                        input[inverseInputIndex] +=
                            (ai1 * output[GenericC2(
                                flattened,
                                inverseJ,
                                flattenedLength)])
                            + (ai2 * output[GenericC2(
                                flattened,
                                inverseJ - 1,
                                flattenedLength)]);
                    }
                }

                for (; j < halfRadix; j++, inverseJ--)
                {
                    angleIndex += l;
                    if (angleIndex > radix)
                    {
                        angleIndex -= radix;
                    }

                    float ar = genericTwiddles[2 * angleIndex];
                    float ai = genericTwiddles[(2 * angleIndex) + 1];
                    for (int flattened = 0;
                        flattened < flattenedLength;
                        flattened++)
                    {
                        input[GenericC2(
                            flattened,
                            l,
                            flattenedLength)] +=
                            ar * output[GenericC2(
                                flattened,
                                j,
                                flattenedLength)];
                        input[GenericC2(
                            flattened,
                            inverseL,
                            flattenedLength)] +=
                            ai * output[GenericC2(
                                flattened,
                                inverseJ,
                                flattenedLength)];
                    }
                }
            }

            for (int j = 1; j < halfRadix; j++)
            {
                for (int flattened = 0;
                    flattened < flattenedLength;
                    flattened++)
                {
                    output[GenericC2(flattened, 0, flattenedLength)] +=
                        output[GenericC2(
                            flattened,
                            j,
                            flattenedLength)];
                }
            }

            for (int j = 1, inverseJ = radix - 1;
                j < halfRadix;
                j++, inverseJ--)
            {
                for (int k = 0; k < l1; k++)
                {
                    int inverseIndex =
                        GenericC1(0, k, inverseJ, ido, l1);
                    int index = GenericC1(0, k, j, ido, l1);
                    float left = input[index];
                    float right = input[inverseIndex];
                    output[inverseIndex] = left + right;
                    output[index] = left - right;
                }
            }

            if (ido == 1)
            {
                return;
            }

            for (int j = 1, inverseJ = radix - 1;
                j < halfRadix;
                j++, inverseJ--)
            {
                for (int k = 0; k < l1; k++)
                {
                    for (int i = 1; i <= ido - 2; i += 2)
                    {
                        output[GenericC1(i, k, j, ido, l1)] =
                            input[GenericC1(i, k, j, ido, l1)]
                            - input[GenericC1(
                                i + 1,
                                k,
                                inverseJ,
                                ido,
                                l1)];
                        output[GenericC1(
                            i,
                            k,
                            inverseJ,
                            ido,
                            l1)] =
                            input[GenericC1(i, k, j, ido, l1)]
                            + input[GenericC1(
                                i + 1,
                                k,
                                inverseJ,
                                ido,
                                l1)];
                        output[GenericC1(i + 1, k, j, ido, l1)] =
                            input[GenericC1(i + 1, k, j, ido, l1)]
                            + input[GenericC1(
                                i,
                                k,
                                inverseJ,
                                ido,
                                l1)];
                        output[GenericC1(
                            i + 1,
                            k,
                            inverseJ,
                            ido,
                            l1)] =
                            input[GenericC1(i + 1, k, j, ido, l1)]
                            - input[GenericC1(
                                i,
                                k,
                                inverseJ,
                                ido,
                                l1)];
                    }
                }
            }

            for (int j = 1; j < radix; j++)
            {
                int twiddleOffset = (j - 1) * (ido - 1);
                for (int k = 0; k < l1; k++)
                {
                    int currentTwiddle = twiddleOffset;
                    for (int i = 1; i <= ido - 2; i += 2)
                    {
                        int realIndex =
                            GenericC1(i, k, j, ido, l1);
                        int imaginaryIndex =
                            GenericC1(i + 1, k, j, ido, l1);
                        float real = output[realIndex];
                        float imaginary = output[imaginaryIndex];
                        output[realIndex] =
                            (twiddles[currentTwiddle] * real)
                            - (twiddles[currentTwiddle + 1]
                                * imaginary);
                        output[imaginaryIndex] =
                            (twiddles[currentTwiddle] * imaginary)
                            + (twiddles[currentTwiddle + 1] * real);
                        currentTwiddle += 2;
                    }
                }
            }
        }
    }
}
