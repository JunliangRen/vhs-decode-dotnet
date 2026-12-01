using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VHSDecode.Core.Dsp;

internal static class VhsSyncBoxcar
{
    internal static void ConvolveBoxcarSameParallel(
        double[] values,
        int windowSize,
        double[] output,
        int outputLength,
        int workerThreads)
    {
        if ((uint)outputLength > (uint)output.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(outputLength),
                outputLength,
                "The output length must fit within the destination array.");
        }

        int workerCount = Math.Min(workerThreads, outputLength);
        Parallel.For(
            fromInclusive: 0,
            toExclusive: workerCount,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = workerCount
            },
            worker =>
            {
                int start = (int)(
                    ((long)outputLength * worker)
                    / workerCount);
                int end = (int)(
                    ((long)outputLength * (worker + 1))
                    / workerCount);
                ConvolveBoxcarRange(
                    values,
                    windowSize,
                    output,
                    start,
                    end);
            });
    }

    internal static void ConvolveBoxcarSameParallelFloat32(
        float[] values,
        int windowSize,
        float[] output,
        int outputLength,
        int workerThreads,
        bool allowAvx)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(output);
        if ((uint)outputLength > (uint)output.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(outputLength),
                outputLength,
                "The output length must fit within the destination array.");
        }

        int workerCount = Math.Min(workerThreads, outputLength);
        Parallel.For(
            fromInclusive: 0,
            toExclusive: workerCount,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = workerCount
            },
            worker =>
            {
                int start = (int)(
                    ((long)outputLength * worker)
                    / workerCount);
                int end = (int)(
                    ((long)outputLength * (worker + 1))
                    / workerCount);
                ConvolveBoxcarRangeFloat32(
                    values,
                    windowSize,
                    output,
                    start,
                    end,
                    allowAvx);
            });
    }

    private static void ConvolveBoxcarRange(
        double[] values,
        int windowSize,
        double[] output,
        int start,
        int end)
    {
        if (windowSize == 9 && values.Length >= 9)
        {
            ConvolveBoxcarRange9(values, output, start, end);
            return;
        }

        int firstFullIndex =
            (Math.Min(values.Length, windowSize) - 1) / 2;
        double scale = 1.0 / windowSize;
        for (int outputIndex = start;
            outputIndex < end;
            outputIndex++)
        {
            int fullIndex = firstFullIndex + outputIndex;
            int sourceStart = Math.Max(
                0,
                fullIndex - (windowSize - 1));
            int sourceEnd = Math.Min(values.Length - 1, fullIndex);
            double sum = 0.0;
            for (int sourceIndex = sourceStart;
                sourceIndex <= sourceEnd;
                sourceIndex++)
            {
                sum += values[sourceIndex] * scale;
            }

            output[outputIndex] = sum;
        }
    }

    private static void ConvolveBoxcarRangeFloat32(
        float[] values,
        int windowSize,
        float[] output,
        int start,
        int end,
        bool allowAvx)
    {
        if (windowSize == 9 && values.Length >= 9)
        {
            ConvolveBoxcarRange9Float32(values, output, start, end, allowAvx);
            return;
        }

        int firstFullIndex =
            (Math.Min(values.Length, windowSize) - 1) / 2;
        float scale = 1.0f / windowSize;
        for (int outputIndex = start; outputIndex < end; outputIndex++)
        {
            int fullIndex = firstFullIndex + outputIndex;
            int sourceStart = Math.Max(
                0,
                fullIndex - (windowSize - 1));
            int sourceEnd = Math.Min(values.Length - 1, fullIndex);
            float sum = 0.0f;
            for (int sourceIndex = sourceStart;
                sourceIndex <= sourceEnd;
                sourceIndex++)
            {
                sum += values[sourceIndex] * scale;
            }

            output[outputIndex] = sum;
        }
    }

    private static unsafe void ConvolveBoxcarRange9(
        ReadOnlySpan<double> values,
        Span<double> output,
        int start,
        int end)
    {
        const int HalfWindow = 4;
        const double Scale = 1.0 / 9.0;
        int interiorStart = Math.Max(start, HalfWindow);
        int interiorEnd = Math.Min(end, values.Length - HalfWindow);
        ConvolveBoxcarRangeEdge9(values, output, start, Math.Min(end, interiorStart));

        fixed (double* valuesPointer = values)
        fixed (double* outputPointer = output)
        {
            int outputIndex = interiorStart;
            if (Avx.IsSupported)
            {
                Vector256<double> scale = Vector256.Create(Scale);
                int vectorEnd = interiorEnd - ((interiorEnd - outputIndex) & 3);
                for (; outputIndex < vectorEnd; outputIndex += 4)
                {
                    double* source = valuesPointer + outputIndex - HalfWindow;
                    Vector256<double> sum = Vector256<double>.Zero;
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 1), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 2), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 3), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 4), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 5), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 6), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 7), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 8), scale));
                    Vector256<double> unordered = Avx.Compare(
                        sum,
                        sum,
                        FloatComparisonMode.UnorderedNotEqualNonSignaling);
                    if (Avx.MoveMask(unordered) == 0)
                    {
                        Avx.Store(outputPointer + outputIndex, sum);
                    }
                    else
                    {
                        // SIMD NaN propagation can select a different payload than the
                        // scalar upstream order. Recompute only the affected quartet;
                        // finite RF data remains on the vector path.
                        ConvolveBoxcarRangeEdge9(
                            values,
                            output,
                            outputIndex,
                            outputIndex + 4);
                    }
                }
            }

            ConvolveBoxcarRangeEdge9(values, output, outputIndex, interiorEnd);
        }

        ConvolveBoxcarRangeEdge9(values, output, Math.Max(start, interiorEnd), end);
    }

    private static void ConvolveBoxcarRangeEdge9(
        ReadOnlySpan<double> values,
        Span<double> output,
        int start,
        int end)
    {
        const int HalfWindow = 4;
        const double Scale = 1.0 / 9.0;
        for (int outputIndex = start; outputIndex < end; outputIndex++)
        {
            int sourceStart = Math.Max(0, outputIndex - HalfWindow);
            int sourceEnd = Math.Min(values.Length - 1, outputIndex + HalfWindow);
            double sum = 0.0;
            for (int sourceIndex = sourceStart; sourceIndex <= sourceEnd; sourceIndex++)
            {
                sum += values[sourceIndex] * Scale;
            }

            output[outputIndex] = sum;
        }
    }

    internal static double[] ConvolveBoxcarSame(ReadOnlySpan<double> values, int windowSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(windowSize);
        if ((windowSize & 1) == 0)
        {
            throw new ArgumentException("The boxcar window must have odd length.", nameof(windowSize));
        }

        if (values.IsEmpty)
        {
            return [];
        }

        var output = new double[Math.Max(values.Length, windowSize)];
        ConvolveBoxcarSame(values, windowSize, output);
        return output;
    }

    internal static float[] ConvolveBoxcarSameFloat32(
        ReadOnlySpan<float> values,
        int windowSize,
        bool allowAvx)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(windowSize);
        if ((windowSize & 1) == 0)
        {
            throw new ArgumentException(
                "The boxcar window must have odd length.",
                nameof(windowSize));
        }

        if (values.IsEmpty)
        {
            return [];
        }

        var output = new float[Math.Max(values.Length, windowSize)];
        ConvolveBoxcarSameFloat32(values, windowSize, output, allowAvx);
        return output;
    }

    internal static void ConvolveBoxcarSameFloat32(
        ReadOnlySpan<float> values,
        int windowSize,
        Span<float> output,
        bool allowAvx)
    {
        int outputLength = Math.Max(values.Length, windowSize);
        if (output.Length != outputLength)
        {
            throw new ArgumentException(
                "The output length must match NumPy same-mode convolution.",
                nameof(output));
        }

        if (windowSize == 9 && values.Length >= 9)
        {
            ConvolveBoxcarRange9Float32(values, output, 0, outputLength, allowAvx);
            return;
        }

        int firstFullIndex = (Math.Min(values.Length, windowSize) - 1) / 2;
        float scale = 1.0f / windowSize;
        for (int outputIndex = 0; outputIndex < outputLength; outputIndex++)
        {
            int fullIndex = firstFullIndex + outputIndex;
            int sourceStart = Math.Max(0, fullIndex - (windowSize - 1));
            int sourceEnd = Math.Min(values.Length - 1, fullIndex);
            float sum = 0.0f;
            for (int sourceIndex = sourceStart; sourceIndex <= sourceEnd; sourceIndex++)
            {
                sum += values[sourceIndex] * scale;
            }

            output[outputIndex] = sum;
        }
    }

    private static unsafe void ConvolveBoxcarRange9Float32(
        ReadOnlySpan<float> values,
        Span<float> output,
        int start,
        int end,
        bool allowAvx)
    {
        const int HalfWindow = 4;
        const float Scale = 1.0f / 9.0f;
        int interiorStart = Math.Max(start, HalfWindow);
        int interiorEnd = Math.Min(end, values.Length - HalfWindow);
        ConvolveBoxcarRangeEdge9Float32(
            values,
            output,
            start,
            Math.Min(end, interiorStart));

        fixed (float* valuesPointer = values)
        fixed (float* outputPointer = output)
        {
            int outputIndex = interiorStart;
            if (allowAvx && Avx.IsSupported)
            {
                Vector256<float> scale = Vector256.Create(Scale);
                int vectorEnd = interiorEnd - ((interiorEnd - outputIndex) & 7);
                for (; outputIndex < vectorEnd; outputIndex += 8)
                {
                    float* source = valuesPointer + outputIndex - HalfWindow;
                    Vector256<float> sum = Vector256<float>.Zero;
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 1), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 2), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 3), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 4), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 5), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 6), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 7), scale));
                    sum = Avx.Add(sum, Avx.Multiply(Avx.LoadVector256(source + 8), scale));
                    Vector256<float> unordered = Avx.Compare(
                        sum,
                        sum,
                        FloatComparisonMode.UnorderedNotEqualNonSignaling);
                    if (Avx.MoveMask(unordered) == 0)
                    {
                        Avx.Store(outputPointer + outputIndex, sum);
                    }
                    else
                    {
                        ConvolveBoxcarRangeEdge9Float32(
                            values,
                            output,
                            outputIndex,
                            outputIndex + 8);
                    }
                }
            }

            ConvolveBoxcarRangeEdge9Float32(
                values,
                output,
                outputIndex,
                interiorEnd);
        }

        ConvolveBoxcarRangeEdge9Float32(
            values,
            output,
            Math.Max(start, interiorEnd),
            end);
    }

    private static void ConvolveBoxcarRangeEdge9Float32(
        ReadOnlySpan<float> values,
        Span<float> output,
        int start,
        int end)
    {
        const int HalfWindow = 4;
        const float Scale = 1.0f / 9.0f;
        for (int outputIndex = start; outputIndex < end; outputIndex++)
        {
            int sourceStart = Math.Max(0, outputIndex - HalfWindow);
            int sourceEnd = Math.Min(values.Length - 1, outputIndex + HalfWindow);
            float sum = 0.0f;
            for (int sourceIndex = sourceStart; sourceIndex <= sourceEnd; sourceIndex++)
            {
                sum += values[sourceIndex] * Scale;
            }

            output[outputIndex] = sum;
        }
    }

    internal static void ConvolveBoxcarSame(
        ReadOnlySpan<double> values,
        int windowSize,
        Span<double> output)
    {
        int outputLength = Math.Max(values.Length, windowSize);
        if (output.Length != outputLength)
        {
            throw new ArgumentException(
                "The output length must match NumPy same-mode convolution.",
                nameof(output));
        }

        if (windowSize == 9 && values.Length >= 9)
        {
            ConvolveBoxcarRange9(values, output, 0, outputLength);
            return;
        }

        int firstFullIndex = (Math.Min(values.Length, windowSize) - 1) / 2;
        double scale = 1.0 / windowSize;
        for (int outputIndex = 0; outputIndex < outputLength; outputIndex++)
        {
            int fullIndex = firstFullIndex + outputIndex;
            int sourceStart = Math.Max(0, fullIndex - (windowSize - 1));
            int sourceEnd = Math.Min(values.Length - 1, fullIndex);
            double sum = 0.0;
            for (int sourceIndex = sourceStart; sourceIndex <= sourceEnd; sourceIndex++)
            {
                sum += values[sourceIndex] * scale;
            }

            output[outputIndex] = sum;
        }
    }
}
