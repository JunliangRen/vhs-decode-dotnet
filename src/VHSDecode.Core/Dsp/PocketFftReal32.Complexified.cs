// Float32 mixed-radix real FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftReal32
{
    private sealed partial class Plan
    {
        private Complex32[] ForwardComplexified(
            ReadOnlySpan<float> input,
            int workerThreads)
        {
            int complexLength = _length / 2;
            var complexInput = new Complex32[complexLength];
            for (int i = 0; i < complexInput.Length; i++)
            {
                complexInput[i] = new Complex32(
                    input[2 * i],
                    input[(2 * i) + 1]);
            }

            Complex32[] transformed =
                (_length & (_length - 1)) == 0
                    ? PocketFftComplex32.ForwardDuccOwned(
                        complexInput,
                        workerThreads)
                    : PocketFftComplex32.ForwardAnyLengthDuccOwned(
                        complexInput,
                        workerThreads);
            var output = new Complex32[complexLength + 1];
            output[0] = new Complex32(
                transformed[0].Real + transformed[0].Imaginary,
                0.0f);

            for (int i = 1, inverseIndex = complexLength - 1;
                i <= inverseIndex;
                i++, inverseIndex--)
            {
                Complex32 current = transformed[i];
                Complex32 inverse = transformed[inverseIndex];
                float evenReal = current.Real + inverse.Real;
                float evenImaginary = current.Imaginary - inverse.Imaginary;
                float oddReal = current.Imaginary + inverse.Imaginary;
                float oddImaginary = inverse.Real - current.Real;
                FloatTwiddle root = _roots.Get(i);
                MultiplyConjugate(
                    root.Real,
                    root.Imaginary,
                    oddReal,
                    oddImaginary,
                    out float rotatedReal,
                    out float rotatedImaginary);
                output[i] = new Complex32(
                    0.5f * (evenReal + rotatedReal),
                    0.5f * (evenImaginary + rotatedImaginary));
                output[inverseIndex] = new Complex32(
                    0.5f * (evenReal - rotatedReal),
                    0.5f * (rotatedImaginary - evenImaginary));
            }

            output[^1] = new Complex32(
                transformed[0].Real - transformed[0].Imaginary,
                0.0f);
            return output;
        }

        private void ForwardComplexified(
            ReadOnlySpan<float> input,
            Complex32[] complexInput,
            Complex32[] transformScratch,
            Span<Complex32> output,
            int workerThreads)
        {
            int complexLength = _length / 2;
            for (int i = 0; i < complexLength; i++)
            {
                complexInput[i] = new Complex32(
                    input[2 * i],
                    input[(2 * i) + 1]);
            }

            Complex32[] transformed =
                (_length & (_length - 1)) == 0
                    ? PocketFftComplex32.ForwardDuccOwned(
                        complexInput,
                        transformScratch,
                        workerThreads)
                    : PocketFftComplex32.ForwardAnyLengthDuccOwned(
                        complexInput,
                        transformScratch,
                        workerThreads);
            output[0] = new Complex32(
                transformed[0].Real + transformed[0].Imaginary,
                0.0f);

            for (int i = 1, inverseIndex = complexLength - 1;
                i <= inverseIndex;
                i++, inverseIndex--)
            {
                Complex32 current = transformed[i];
                Complex32 inverse = transformed[inverseIndex];
                float evenReal = current.Real + inverse.Real;
                float evenImaginary = current.Imaginary - inverse.Imaginary;
                float oddReal = current.Imaginary + inverse.Imaginary;
                float oddImaginary = inverse.Real - current.Real;
                FloatTwiddle root = _roots.Get(i);
                MultiplyConjugate(
                    root.Real,
                    root.Imaginary,
                    oddReal,
                    oddImaginary,
                    out float rotatedReal,
                    out float rotatedImaginary);
                output[i] = new Complex32(
                    0.5f * (evenReal + rotatedReal),
                    0.5f * (evenImaginary + rotatedImaginary));
                output[inverseIndex] = new Complex32(
                    0.5f * (evenReal - rotatedReal),
                    0.5f * (rotatedImaginary - evenImaginary));
            }

            output[^1] = new Complex32(
                transformed[0].Real - transformed[0].Imaginary,
                0.0f);
        }

        private float[] InverseComplexified(
            ReadOnlySpan<Complex32> input,
            int workerThreads)
        {
            int complexLength = _length / 2;
            var complexInput = new Complex32[complexLength];
            complexInput[0] = new Complex32(
                input[0].Real + input[^1].Real,
                input[0].Real - input[^1].Real);

            for (int i = 1, inverseIndex = complexLength - 1;
                i <= inverseIndex;
                i++, inverseIndex--)
            {
                Complex32 first = input[i];
                Complex32 second = new(
                    input[inverseIndex].Real,
                    -input[inverseIndex].Imaginary);
                float evenReal = first.Real + second.Real;
                float evenImaginary =
                    first.Imaginary + second.Imaginary;
                float oddReal = first.Real - second.Real;
                float oddImaginary =
                    first.Imaginary - second.Imaginary;
                FloatTwiddle root = _roots.Get(i);
                float rotatedReal =
                    (oddReal * root.Real)
                    - (oddImaginary * root.Imaginary);
                float rotatedImaginary =
                    (oddReal * root.Imaginary)
                    + (oddImaginary * root.Real);
                complexInput[i] = new Complex32(
                    evenReal - rotatedImaginary,
                    evenImaginary + rotatedReal);
                complexInput[inverseIndex] = new Complex32(
                    evenReal + rotatedImaginary,
                    -evenImaginary + rotatedReal);
            }

            Complex32[] transformed =
                PocketFftComplex32.BackwardAnyLengthDuccOwned(
                    complexInput,
                    workerThreads);
            float normalization = 1.0f / _length;
            var output = new float[_length];
            for (int i = 0; i < transformed.Length; i++)
            {
                output[2 * i] =
                    transformed[i].Real * normalization;
                output[(2 * i) + 1] =
                    transformed[i].Imaginary * normalization;
            }

            return output;
        }

        private void InverseComplexified(
            Complex32[] input,
            Complex32[] complexInput,
            Complex32[] transformScratch,
            Span<float> output,
            int workerThreads)
        {
            int complexLength = _length / 2;
            complexInput[0] = new Complex32(
                input[0].Real + input[^1].Real,
                input[0].Real - input[^1].Real);

            int pairEndExclusive = (complexLength / 2) + 1;
            int pairCount = pairEndExclusive - 1;
            int parallelWorkers = Math.Min(workerThreads, pairCount);
            if (parallelWorkers > 1
                && pairCount >= MinimumParallelComplexifiedPairs)
            {
                Parallel.For(
                    fromInclusive: 1,
                    toExclusive: pairEndExclusive,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = parallelWorkers
                    },
                    i => PrepareInverseComplexPair(
                        input,
                        complexInput,
                        complexLength,
                        i));
            }
            else
            {
                for (int i = 1; i < pairEndExclusive; i++)
                {
                    PrepareInverseComplexPair(
                        input,
                        complexInput,
                        complexLength,
                        i);
                }
            }

            Complex32[] transformed =
                PocketFftComplex32.BackwardAnyLengthDuccOwned(
                    complexInput,
                    transformScratch,
                    workerThreads);
            float normalization = 1.0f / _length;
            for (int i = 0; i < transformed.Length; i++)
            {
                output[2 * i] =
                    transformed[i].Real * normalization;
                output[(2 * i) + 1] =
                    transformed[i].Imaginary * normalization;
            }
        }

        private void PrepareInverseComplexPair(
            Complex32[] input,
            Complex32[] complexInput,
            int complexLength,
            int index)
        {
            int inverseIndex = complexLength - index;
            Complex32 first = input[index];
            Complex32 second = new(
                input[inverseIndex].Real,
                -input[inverseIndex].Imaginary);
            float evenReal = first.Real + second.Real;
            float evenImaginary =
                first.Imaginary + second.Imaginary;
            float oddReal = first.Real - second.Real;
            float oddImaginary =
                first.Imaginary - second.Imaginary;
            FloatTwiddle root = _roots.Get(index);
            float rotatedReal =
                (oddReal * root.Real)
                - (oddImaginary * root.Imaginary);
            float rotatedImaginary =
                (oddReal * root.Imaginary)
                + (oddImaginary * root.Real);
            complexInput[index] = new Complex32(
                evenReal - rotatedImaginary,
                evenImaginary + rotatedReal);
            complexInput[inverseIndex] = new Complex32(
                evenReal + rotatedImaginary,
                -evenImaginary + rotatedReal);
        }
    }
}
