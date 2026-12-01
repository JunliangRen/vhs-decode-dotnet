using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VHSDecode.Core.Dsp;

internal static class VhsSyncRadixHistogram
{
    internal const int ParallelRadixFirstShift = 21;
    internal const int ParallelRadixSecondShift = 10;
    internal const int ParallelRadixFirstWidth = 1 << 11;
    internal const int ParallelRadixSecondWidth = 1 << 11;
    internal const int ParallelRadixThirdWidth = 1 << 10;
    internal const int MaximumParallelRadixHistogramLength = ParallelRadixSecondWidth * 2;

    internal const int RadixHistogramWidth = 1 << 16;

    internal static bool FillHighHistogramSequential(
        ReadOnlySpan<double> values,
        int[] highHistogram)
    {
        Array.Clear(highHistogram, 0, RadixHistogramWidth);
        for (int index = 0; index < values.Length; index++)
        {
            double value = values[index];
            if (!double.IsFinite(value) || value == 0.0)
            {
                return false;
            }

            uint prefix = SortablePrefix(value);
            highHistogram[prefix >> 16]++;
        }

        return true;
    }

    internal static unsafe bool FillFirstHistogramSequentialFloat32(
        ReadOnlySpan<float> values,
        int[] firstHistogram)
    {
        Array.Clear(firstHistogram, 0, ParallelRadixFirstWidth);
        fixed (float* valuesPointer = values)
        fixed (int* histogramPointer = firstHistogram)
        {
            float* end = valuesPointer + values.Length;
            for (float* valuePointer = valuesPointer;
                valuePointer < end;
                valuePointer++)
            {
                uint bits = *(uint*)valuePointer;
                uint absoluteBits = bits & 0x7FFF_FFFFU;
                if (absoluteBits - 1U >= 0x7F7F_FFFFU)
                {
                    return false;
                }

                histogramPointer[
                    SortableKey(bits) >> ParallelRadixFirstShift]++;
            }
        }

        return true;
    }

    internal static unsafe void FillSecondHistogramsSequentialFloat32(
        ReadOnlySpan<float> values,
        int[] childHistograms,
        int firstParentBucket,
        int secondParentBucket,
        int secondHistogramOffset,
        int histogramLength)
    {
        const uint ParentSignBit = 1U << (31 - ParallelRadixFirstShift);
        const uint ParentMask = ParallelRadixFirstWidth - 1;
        const uint ChildMask = ParallelRadixSecondWidth - 1;
        uint firstSortableParent = (uint)firstParentBucket;
        uint secondSortableParent = (uint)secondParentBucket;
        uint firstRawParent = (firstSortableParent & ParentSignBit) != 0
            ? firstSortableParent ^ ParentSignBit
            : ~firstSortableParent & ParentMask;
        uint secondRawParent = (secondSortableParent & ParentSignBit) != 0
            ? secondSortableParent ^ ParentSignBit
            : ~secondSortableParent & ParentMask;
        uint firstChildXor = (firstSortableParent & ParentSignBit) == 0
            ? ChildMask
            : 0U;
        uint secondChildXor = (secondSortableParent & ParentSignBit) == 0
            ? ChildMask
            : 0U;

        Array.Clear(childHistograms, 0, histogramLength);
        fixed (float* valuesPointer = values)
        fixed (int* histogramPointer = childHistograms)
        {
            float* end = valuesPointer + values.Length;
            for (float* valuePointer = valuesPointer;
                valuePointer < end;
                valuePointer++)
            {
                uint bits = *(uint*)valuePointer;
                uint parent = bits >> ParallelRadixFirstShift;
                if (parent == firstRawParent)
                {
                    int child = (int)(
                        ((bits >> ParallelRadixSecondShift) & ChildMask)
                        ^ firstChildXor);
                    histogramPointer[child]++;
                }
                else if (parent == secondRawParent)
                {
                    int child = (int)(
                        ((bits >> ParallelRadixSecondShift) & ChildMask)
                        ^ secondChildXor);
                    histogramPointer[secondHistogramOffset + child]++;
                }
            }
        }
    }

    internal static unsafe void FillThirdHistogramsSequentialFloat32(
        ReadOnlySpan<float> values,
        int[] childHistograms,
        int firstParentBucket,
        int secondParentBucket,
        int secondHistogramOffset,
        int histogramLength)
    {
        const uint ParentSignBit = 1U << (31 - ParallelRadixSecondShift);
        const uint ParentMask = (1U << (32 - ParallelRadixSecondShift)) - 1U;
        const uint ChildMask = ParallelRadixThirdWidth - 1;
        uint firstSortableParent = (uint)firstParentBucket;
        uint secondSortableParent = (uint)secondParentBucket;
        uint firstRawParent = (firstSortableParent & ParentSignBit) != 0
            ? firstSortableParent ^ ParentSignBit
            : ~firstSortableParent & ParentMask;
        uint secondRawParent = (secondSortableParent & ParentSignBit) != 0
            ? secondSortableParent ^ ParentSignBit
            : ~secondSortableParent & ParentMask;
        uint firstChildXor = (firstSortableParent & ParentSignBit) == 0
            ? ChildMask
            : 0U;
        uint secondChildXor = (secondSortableParent & ParentSignBit) == 0
            ? ChildMask
            : 0U;

        Array.Clear(childHistograms, 0, histogramLength);
        fixed (float* valuesPointer = values)
        fixed (int* histogramPointer = childHistograms)
        {
            float* end = valuesPointer + values.Length;
            for (float* valuePointer = valuesPointer;
                valuePointer < end;
                valuePointer++)
            {
                uint bits = *(uint*)valuePointer;
                uint parent = bits >> ParallelRadixSecondShift;
                if (parent == firstRawParent)
                {
                    int child = (int)((bits & ChildMask) ^ firstChildXor);
                    histogramPointer[child]++;
                }
                else if (parent == secondRawParent)
                {
                    int child = (int)((bits & ChildMask) ^ secondChildXor);
                    histogramPointer[secondHistogramOffset + child]++;
                }
            }
        }
    }

    internal static bool FillParallelFirstHistogram(
        double[] values,
        int valueCount,
        int[] firstHistogram,
        int[] workerHistograms,
        int[] workerFlags,
        int workerThreads)
    {
        int workerHistogramLength = checked(
            workerThreads * ParallelRadixFirstWidth);
        if (workerHistograms.Length < workerHistogramLength
            || workerFlags.Length < workerThreads)
        {
            throw new ArgumentException(
                "The parallel radix workspaces are too small.");
        }

        Array.Clear(workerHistograms, 0, workerHistogramLength);
        Array.Clear(workerFlags, 0, workerThreads);
        Parallel.For(
            fromInclusive: 0,
            toExclusive: workerThreads,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = workerThreads
            },
            worker =>
            {
                int start = (int)(((long)valueCount * worker) / workerThreads);
                int end = (int)(((long)valueCount * (worker + 1)) / workerThreads);
                int histogramOffset = worker * ParallelRadixFirstWidth;
                if (FillFirstHistogramRange(
                        values,
                        start,
                        end,
                        workerHistograms,
                        histogramOffset))
                {
                    workerFlags[worker] = 1;
                }
            });

        for (int worker = 0; worker < workerThreads; worker++)
        {
            if (workerFlags[worker] != 0)
            {
                return false;
            }
        }

        MergeWorkerHistograms(
            workerHistograms,
            workerThreads,
            ParallelRadixFirstWidth,
            firstHistogram);

        return true;
    }

    private static unsafe bool FillFirstHistogramRange(
        double[] values,
        int start,
        int end,
        int[] workerHistograms,
        int histogramOffset)
    {
        bool exceptionalValueFound = false;
        fixed (double* valuesPointer = values)
        fixed (int* histogramPointer = workerHistograms)
        {
            int* workerHistogram = histogramPointer + histogramOffset;
            for (double* valuePointer = valuesPointer + start;
                valuePointer < valuesPointer + end;
                valuePointer++)
            {
                double value = *valuePointer;
                if (!double.IsFinite(value) || value == 0.0)
                {
                    exceptionalValueFound = true;
                    continue;
                }

                uint prefix = SortablePrefix(value);
                workerHistogram[prefix >> ParallelRadixFirstShift]++;
            }
        }

        return exceptionalValueFound;
    }

    internal static bool FillParallelFirstHistogramFloat32(
        float[] values,
        int valueCount,
        int[] firstHistogram,
        int[] workerHistograms,
        int[] workerFlags,
        int workerThreads)
    {
        int workerHistogramLength = checked(
            workerThreads * ParallelRadixFirstWidth);
        if (workerHistograms.Length < workerHistogramLength
            || workerFlags.Length < workerThreads)
        {
            throw new ArgumentException(
                "The parallel float32 radix workspaces are too small.");
        }

        Array.Clear(workerHistograms, 0, workerHistogramLength);
        Array.Clear(workerFlags, 0, workerThreads);
        Parallel.For(
            fromInclusive: 0,
            toExclusive: workerThreads,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = workerThreads
            },
            worker =>
            {
                int start = (int)(((long)valueCount * worker) / workerThreads);
                int end = (int)(((long)valueCount * (worker + 1)) / workerThreads);
                int histogramOffset = worker * ParallelRadixFirstWidth;
                if (FillFirstHistogramRangeFloat32(
                        values,
                        start,
                        end,
                        workerHistograms,
                        histogramOffset))
                {
                    workerFlags[worker] = 1;
                }
            });

        for (int worker = 0; worker < workerThreads; worker++)
        {
            if (workerFlags[worker] != 0)
            {
                return false;
            }
        }

        MergeWorkerHistograms(
            workerHistograms,
            workerThreads,
            ParallelRadixFirstWidth,
            firstHistogram);
        return true;
    }

    private static unsafe bool FillFirstHistogramRangeFloat32(
        float[] values,
        int start,
        int end,
        int[] workerHistograms,
        int histogramOffset)
    {
        bool exceptionalValueFound = false;
        fixed (float* valuesPointer = values)
        fixed (int* histogramPointer = workerHistograms)
        {
            int* workerHistogram = histogramPointer + histogramOffset;
            for (float* valuePointer = valuesPointer + start;
                valuePointer < valuesPointer + end;
                valuePointer++)
            {
                float value = *valuePointer;
                if (!float.IsFinite(value) || value == 0.0f)
                {
                    exceptionalValueFound = true;
                    continue;
                }

                uint key = SortableKey(value);
                workerHistogram[key >> ParallelRadixFirstShift]++;
            }
        }

        return exceptionalValueFound;
    }

    internal static bool FillParallelHighHistogramTwoStage(
        double[] values,
        int valueCount,
        int[] highHistogram,
        int[] workerHistograms,
        int[] workerFlags,
        int workerThreads)
    {
        int workerHistogramLength = checked(
            workerThreads * RadixHistogramWidth);
        if (workerHistograms.Length < workerHistogramLength
            || workerFlags.Length < workerThreads)
        {
            throw new ArgumentException(
                "The parallel radix workspaces are too small.");
        }

        Array.Clear(workerHistograms, 0, workerHistogramLength);
        Array.Clear(workerFlags, 0, workerThreads);
        Parallel.For(
            fromInclusive: 0,
            toExclusive: workerThreads,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = workerThreads
            },
            worker =>
            {
                int start = (int)(((long)valueCount * worker) / workerThreads);
                int end = (int)(((long)valueCount * (worker + 1)) / workerThreads);
                int histogramOffset = worker * RadixHistogramWidth;
                for (int index = start; index < end; index++)
                {
                    double value = values[index];
                    if (!double.IsFinite(value) || value == 0.0)
                    {
                        workerFlags[worker] = 1;
                        continue;
                    }

                    uint prefix = SortablePrefix(value);
                    workerHistograms[histogramOffset + (prefix >> 16)]++;
                }
            });

        for (int worker = 0; worker < workerThreads; worker++)
        {
            if (workerFlags[worker] != 0)
            {
                return false;
            }
        }

        MergeWorkerHistograms(
            workerHistograms,
            workerThreads,
            RadixHistogramWidth,
            highHistogram);

        return true;
    }

    internal static void FillMiddleHistogramsSequential(
        ReadOnlySpan<double> values,
        int[] middleHistograms,
        int syncHighBucket,
        int blankingHighBucket,
        int blankingHistogramOffset,
        int middleHistogramLength)
    {
        Array.Clear(middleHistograms, 0, middleHistogramLength);
        for (int index = 0; index < values.Length; index++)
        {
            uint prefix = SortablePrefix(values[index]);
            int high = (int)(prefix >> 16);
            int middle = (int)(prefix & 0xFFFF);
            if (high == syncHighBucket)
            {
                middleHistograms[middle]++;
            }
            else if (high == blankingHighBucket)
            {
                middleHistograms[blankingHistogramOffset + middle]++;
            }
        }
    }

    internal static void FillParallelMiddleHistogramsTwoStage(
        double[] values,
        int valueCount,
        int[] middleHistograms,
        int[] workerHistograms,
        int syncHighBucket,
        int blankingHighBucket,
        int blankingHistogramOffset,
        int middleHistogramLength,
        int workerThreads)
    {
        int workerHistogramLength = checked(
            workerThreads * middleHistogramLength);
        if (workerHistograms.Length < workerHistogramLength)
        {
            throw new ArgumentException(
                "The parallel radix histogram workspace is too small.",
                nameof(workerHistograms));
        }

        Array.Clear(workerHistograms, 0, workerHistogramLength);
        Parallel.For(
            fromInclusive: 0,
            toExclusive: workerThreads,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = workerThreads
            },
            worker =>
            {
                int start = (int)(((long)valueCount * worker) / workerThreads);
                int end = (int)(((long)valueCount * (worker + 1)) / workerThreads);
                int workerOffset = worker * middleHistogramLength;
                for (int index = start; index < end; index++)
                {
                    uint prefix = SortablePrefix(values[index]);
                    int high = (int)(prefix >> 16);
                    int middle = (int)(prefix & 0xFFFF);
                    if (high == syncHighBucket)
                    {
                        workerHistograms[workerOffset + middle]++;
                    }
                    else if (high == blankingHighBucket)
                    {
                        workerHistograms[
                            workerOffset + blankingHistogramOffset + middle]++;
                    }
                }
            });

        MergeWorkerHistograms(
            workerHistograms,
            workerThreads,
            middleHistogramLength,
            middleHistograms);
    }

    internal static void FillParallelChildHistograms(
        double[] values,
        int valueCount,
        int[] histograms,
        int[] workerHistograms,
        int firstParentBucket,
        int secondParentBucket,
        int secondHistogramOffset,
        int histogramLength,
        int parentShift,
        int childShift,
        int childMask,
        int workerThreads)
    {
        int workerHistogramLength = checked(
            workerThreads * histogramLength);
        if (workerHistograms.Length < workerHistogramLength)
        {
            throw new ArgumentException(
                "The parallel radix histogram workspace is too small.",
                nameof(workerHistograms));
        }

        Array.Clear(workerHistograms, 0, workerHistogramLength);
        Parallel.For(
            fromInclusive: 0,
            toExclusive: workerThreads,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = workerThreads
            },
            worker =>
            {
                int start = (int)(((long)valueCount * worker) / workerThreads);
                int end = (int)(((long)valueCount * (worker + 1)) / workerThreads);
                int workerOffset = worker * histogramLength;
                FillChildHistogramRange(
                    values,
                    start,
                    end,
                    workerHistograms,
                    workerOffset,
                    firstParentBucket,
                    secondParentBucket,
                    secondHistogramOffset,
                    parentShift,
                    childShift,
                    childMask);
            });

        MergeWorkerHistograms(
            workerHistograms,
            workerThreads,
            histogramLength,
            histograms);
    }

    private static unsafe void FillChildHistogramRange(
        double[] values,
        int start,
        int end,
        int[] workerHistograms,
        int workerOffset,
        int firstParentBucket,
        int secondParentBucket,
        int secondHistogramOffset,
        int parentShift,
        int childShift,
        int childMask)
    {
        fixed (double* valuesPointer = values)
        fixed (int* histogramPointer = workerHistograms)
        {
            int* workerHistogram = histogramPointer + workerOffset;
            for (double* valuePointer = valuesPointer + start;
                valuePointer < valuesPointer + end;
                valuePointer++)
            {
                uint prefix = SortablePrefix(*valuePointer);
                int parent = (int)(prefix >> parentShift);
                int child = (int)((prefix >> childShift) & (uint)childMask);
                if (parent == firstParentBucket)
                {
                    workerHistogram[child]++;
                }
                else if (parent == secondParentBucket)
                {
                    workerHistogram[secondHistogramOffset + child]++;
                }
            }
        }
    }

    internal static void FillParallelChildHistogramsFloat32(
        float[] values,
        int valueCount,
        int[] histograms,
        int[] workerHistograms,
        int firstParentBucket,
        int secondParentBucket,
        int secondHistogramOffset,
        int histogramLength,
        int parentShift,
        int childShift,
        int childMask,
        int workerThreads)
    {
        int workerHistogramLength = checked(workerThreads * histogramLength);
        if (workerHistograms.Length < workerHistogramLength)
        {
            throw new ArgumentException(
                "The parallel float32 radix histogram workspace is too small.",
                nameof(workerHistograms));
        }

        Array.Clear(workerHistograms, 0, workerHistogramLength);
        Parallel.For(
            fromInclusive: 0,
            toExclusive: workerThreads,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = workerThreads
            },
            worker =>
            {
                int start = (int)(((long)valueCount * worker) / workerThreads);
                int end = (int)(((long)valueCount * (worker + 1)) / workerThreads);
                FillChildHistogramRangeFloat32(
                    values,
                    start,
                    end,
                    workerHistograms,
                    worker * histogramLength,
                    firstParentBucket,
                    secondParentBucket,
                    secondHistogramOffset,
                    parentShift,
                    childShift,
                    childMask);
            });

        MergeWorkerHistograms(
            workerHistograms,
            workerThreads,
            histogramLength,
            histograms);
    }

    private static unsafe void FillChildHistogramRangeFloat32(
        float[] values,
        int start,
        int end,
        int[] workerHistograms,
        int workerOffset,
        int firstParentBucket,
        int secondParentBucket,
        int secondHistogramOffset,
        int parentShift,
        int childShift,
        int childMask)
    {
        fixed (float* valuesPointer = values)
        fixed (int* histogramPointer = workerHistograms)
        {
            int* workerHistogram = histogramPointer + workerOffset;
            for (float* valuePointer = valuesPointer + start;
                valuePointer < valuesPointer + end;
                valuePointer++)
            {
                uint key = SortableKey(*valuePointer);
                int parent = (int)(key >> parentShift);
                int child = (int)((key >> childShift) & (uint)childMask);
                if (parent == firstParentBucket)
                {
                    workerHistogram[child]++;
                }
                else if (parent == secondParentBucket)
                {
                    workerHistogram[secondHistogramOffset + child]++;
                }
            }
        }
    }

    private static unsafe void MergeWorkerHistograms(
        int[] workerHistograms,
        int workerCount,
        int histogramLength,
        int[] destination)
    {
        ArgumentNullException.ThrowIfNull(workerHistograms);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerCount);
        ArgumentOutOfRangeException.ThrowIfNegative(histogramLength);
        if (destination.Length < histogramLength
            || workerHistograms.Length < checked(workerCount * histogramLength))
        {
            throw new ArgumentException("The histogram merge buffers are too small.");
        }

        workerHistograms.AsSpan(0, histogramLength).CopyTo(destination);
        fixed (int* workerHistogramPointer = workerHistograms)
        fixed (int* destinationPointer = destination)
        {
            for (int worker = 1; worker < workerCount; worker++)
            {
                int workerOffset = worker * histogramLength;
                int bucket = 0;
                if (Avx2.IsSupported)
                {
                    int vectorEnd = histogramLength & ~7;
                    for (; bucket < vectorEnd; bucket += 8)
                    {
                        Vector256<int> merged = Avx2.Add(
                            Avx.LoadVector256(destinationPointer + bucket),
                            Avx.LoadVector256(workerHistogramPointer + workerOffset + bucket));
                        Avx.Store(destinationPointer + bucket, merged);
                    }
                }

                for (; bucket < histogramLength; bucket++)
                {
                    destinationPointer[bucket] += workerHistogramPointer[workerOffset + bucket];
                }
            }
        }
    }

    internal static uint SortablePrefix(double value)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(value);
        ulong key = (bits & 0x8000_0000_0000_0000UL) != 0
            ? ~bits
            : bits ^ 0x8000_0000_0000_0000UL;
        return (uint)(key >> 32);
    }

    private static uint SortableKey(float value)
    {
        uint bits = BitConverter.SingleToUInt32Bits(value);
        return SortableKey(bits);
    }

    private static uint SortableKey(uint bits)
        => bits ^ ((uint)((int)bits >> 31) | 0x8000_0000U);

    internal static float SortableKeyToFloat32(uint key)
    {
        uint bits = (key & 0x8000_0000U) != 0
            ? key ^ 0x8000_0000U
            : ~key;
        return BitConverter.UInt32BitsToSingle(bits);
    }
}
