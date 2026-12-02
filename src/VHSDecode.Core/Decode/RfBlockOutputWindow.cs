using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

/// <summary>Projects the usable part of an overlap-save block into the caller's sample window.</summary>
internal readonly struct RfBlockOutputWindow(int blockLength, int blockCut, int blockStride)
{
    internal int BlockCut => blockCut;
    internal int BlockStride => blockStride;

    private (int Start, int End) Clip(int blockStart, int windowOffset, int destinationLength)
        => (Math.Max(blockStart, windowOffset),
            Math.Min(checked(blockStart + blockStride), checked(windowOffset + destinationLength)));

    internal void CopyVideoWindow(
        RfDemodulatedBlock source,
        double[] destination,
        int blockDestinationOffset,
        int windowOffset)
    {
        if (source.VideoFloat32 is { } compactSource)
        {
            CopyTrimmedWindow(
                compactSource,
                destination,
                blockDestinationOffset,
                windowOffset);
            return;
        }

        CopyTrimmedWindow(
            source.Video,
            destination,
            blockDestinationOffset,
            windowOffset);
    }

    internal void CopyVideoLowPassWindow(
        RfDemodulatedBlock source,
        double[] destination,
        int blockDestinationOffset,
        int windowOffset)
    {
        if (source.VideoLowPassFloat32 is { } compactSource)
        {
            CopyTrimmedWindow(
                compactSource,
                destination,
                blockDestinationOffset,
                windowOffset);
            return;
        }

        CopyTrimmedWindow(
            source.VideoLowPass,
            destination,
            blockDestinationOffset,
            windowOffset);
    }

    internal static bool HasVideoBurst(RfDemodulatedBlock block) =>
        block.VideoBurst is not null || block.LdVideoBurstFloat32 is not null;

    internal void CopyVideoBurstWindow(
        RfDemodulatedBlock source,
        double[] destination,
        int blockDestinationOffset,
        int windowOffset)
    {
        if (source.VideoBurst is { } wideSource)
        {
            CopyTrimmedWindow(wideSource, destination, blockDestinationOffset, windowOffset);
        }
        else if (source.LdVideoBurstFloat32 is { } compactSource)
        {
            CopyTrimmedWindow(compactSource, destination, blockDestinationOffset, windowOffset);
        }
    }

    internal void CopyEnvelopeWindow(
        RfDemodulatedBlock source,
        double[] destination,
        int blockDestinationOffset,
        int windowOffset,
        bool includeOutput = true)
    {
        CopyTrimmedWindow(
            source.Envelope,
            destination,
            blockDestinationOffset,
            windowOffset,
            copyOutput: includeOutput);
    }

    internal void CopyVideoWindow(
        RfDemodulatedBlock source,
        float[] destination,
        int blockDestinationOffset,
        int windowOffset)
    {
        float[] compactSource = source.VideoFloat32
            ?? throw new InvalidOperationException(
                "The aggressive Approx field payload contract did not provide a float32 video block; no down-conversion fallback was performed.");
        CopyTrimmedWindow(
            compactSource,
            destination,
            blockDestinationOffset,
            windowOffset);
    }

    internal void CopyVideoLowPassWindow(
        RfDemodulatedBlock source,
        float[] destination,
        int blockDestinationOffset,
        int windowOffset)
    {
        if (source.VideoLowPassFloat32 is { } compactSource)
        {
            CopyTrimmedWindow(
                compactSource,
                destination,
                blockDestinationOffset,
                windowOffset);
            return;
        }

        CopyTrimmedWindow(
            source.VideoLowPass,
            destination,
            blockDestinationOffset,
            windowOffset);
    }

    internal void CopyTrimmedWindow(
        double[] source,
        double[] destination,
        int blockDestinationOffset,
        int windowOffset,
        int? sourceOffset = null,
        bool copyOutput = true)
    {
        if (source.Length != blockLength)
        {
            throw new ArgumentException("Decoded block length did not match the configured block length.", nameof(source));
        }

        int actualSourceOffset = sourceOffset ?? blockCut;
        if (actualSourceOffset < 0 || actualSourceOffset + blockStride > source.Length)
        {
            throw new InvalidOperationException("RF high-pass delay exceeds the overlap-save block cuts.");
        }

        (int copyStart, int copyEnd) = Clip(blockDestinationOffset, windowOffset, destination.Length);
        if (copyStart >= copyEnd)
        {
            return;
        }

        if (!copyOutput)
        {
            int sourceIndex = actualSourceOffset + (copyStart - blockDestinationOffset);
            int destinationIndex = copyStart - windowOffset;
            int count = copyEnd - copyStart;
            if ((uint)sourceIndex <= (uint)source.Length
                && (uint)destinationIndex <= (uint)destination.Length
                && (uint)count <= (uint)(source.Length - sourceIndex)
                && (uint)count <= (uint)(destination.Length - destinationIndex))
            {
                return;
            }

            // Invalid ranges still use Array.Copy's original validation and errors.
        }

        Array.Copy(
            source,
            actualSourceOffset + (copyStart - blockDestinationOffset),
            destination,
            copyStart - windowOffset,
            copyEnd - copyStart);
    }

    internal unsafe void CopyTrimmedWindow(
        float[] source,
        double[] destination,
        int blockDestinationOffset,
        int windowOffset)
    {
        if (source.Length != blockLength)
        {
            throw new ArgumentException("Decoded block length did not match the configured block length.", nameof(source));
        }

        (int copyStart, int copyEnd) = Clip(blockDestinationOffset, windowOffset, destination.Length);
        if (copyStart >= copyEnd)
        {
            return;
        }

        int sourceStart = blockCut + (copyStart - blockDestinationOffset);
        int destinationStart = copyStart - windowOffset;
        int count = copyEnd - copyStart;
        int index = 0;
        if (Avx.IsSupported)
        {
            fixed (float* sourcePointer = source)
            fixed (double* destinationPointer = destination)
            {
                int vectorizedEnd = count - (count % 4);
                for (; index < vectorizedEnd; index += 4)
                {
                    Avx.Store(
                        destinationPointer + destinationStart + index,
                        Avx.ConvertToVector256Double(
                            Sse.LoadVector128(sourcePointer + sourceStart + index)));
                }
            }
        }

        for (; index < count; index++)
        {
            destination[destinationStart + index] = source[sourceStart + index];
        }
    }

    internal void CopyTrimmedWindow(
        float[] source,
        float[] destination,
        int blockDestinationOffset,
        int windowOffset,
        int? sourceOffset = null)
    {
        if (source.Length != blockLength)
        {
            throw new ArgumentException("Decoded block length did not match the configured block length.", nameof(source));
        }

        int actualSourceOffset = sourceOffset ?? blockCut;
        if (sourceOffset.HasValue && (actualSourceOffset < 0 || actualSourceOffset + blockStride > source.Length))
        {
            throw new InvalidOperationException("RF high-pass delay exceeds the overlap-save block cuts.");
        }

        (int copyStart, int copyEnd) = Clip(blockDestinationOffset, windowOffset, destination.Length);
        if (copyStart >= copyEnd)
        {
            return;
        }

        Array.Copy(
            source,
            actualSourceOffset + (copyStart - blockDestinationOffset),
            destination,
            copyStart - windowOffset,
            copyEnd - copyStart);
    }

    internal void CopyTrimmedWindow(
        double[] source,
        float[] destination,
        int blockDestinationOffset,
        int windowOffset)
    {
        if (source.Length != blockLength)
        {
            throw new ArgumentException("Decoded block length did not match the configured block length.", nameof(source));
        }

        (int copyStart, int copyEnd) = Clip(blockDestinationOffset, windowOffset, destination.Length);
        if (copyStart >= copyEnd)
        {
            return;
        }

        int sourceStart = blockCut + (copyStart - blockDestinationOffset);
        int destinationStart = copyStart - windowOffset;
        for (int index = 0; index < copyEnd - copyStart; index++)
        {
            destination[destinationStart + index] = (float)source[sourceStart + index];
        }
    }

    internal void CopyTrimmedWindow(
        short[] source,
        short[] destination,
        int blockDestinationOffset,
        int windowOffset)
    {
        if (source.Length != blockLength)
        {
            throw new ArgumentException("Decoded block length did not match the configured block length.", nameof(source));
        }

        (int copyStart, int copyEnd) = Clip(blockDestinationOffset, windowOffset, destination.Length);
        if (copyStart >= copyEnd)
        {
            return;
        }

        Array.Copy(
            source,
            blockCut + (copyStart - blockDestinationOffset),
            destination,
            copyStart - windowOffset,
            copyEnd - copyStart);
    }

    internal void CopyTrimmedMaskWindow(byte[] source, byte[] destination, int blockDestination, int offset)
    {
        if (source.Length != blockLength)
        {
            throw new ArgumentException("Decoded block length did not match the configured block length.", nameof(source));
        }

        (int copyStart, int copyEnd) = Clip(blockDestination, offset, destination.Length);
        if (copyStart < copyEnd)
        {
            Array.Copy(source, blockCut + (copyStart - blockDestination), destination,
                copyStart - offset, copyEnd - copyStart);
        }
    }

    internal void CopyTrimmed(
        LaserDiscAnalogAudioBlock source,
        double[] leftDestination,
        double[] rightDestination,
        int destinationOffset)
    {
        if (source.Left.Length != source.Right.Length)
        {
            throw new ArgumentException("LD analog audio channel lengths did not match.", nameof(source));
        }

        int expectedLength = blockLength / source.DecimationFactor;
        if (source.Left.Length != expectedLength)
        {
            throw new ArgumentException("LD analog audio block length did not match the configured block length.", nameof(source));
        }

        int audioBlockCut = blockCut / source.DecimationFactor;
        int audioStride = AudioBlockStride(source.DecimationFactor);
        Array.Copy(source.Left, audioBlockCut, leftDestination, destinationOffset, audioStride);
        Array.Copy(source.Right, audioBlockCut, rightDestination, destinationOffset, audioStride);
    }

    internal int AudioBlockStride(int decimationFactor)
    {
        if (decimationFactor <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(decimationFactor));
        }

        return blockStride / decimationFactor;
    }
}

internal readonly struct RfReadWindow
{
    private readonly int _blockStride;

    internal RfReadWindow(long start, int length, int blockStride)
    {
        Start = start;
        Length = length;
        _blockStride = blockStride;
        long endExclusive = checked(start + length);
        FirstBlock = start / blockStride;
        LastBlock = (endExclusive - 1) / blockStride;
    }

    internal long Start { get; }
    internal int Length { get; }
    internal long FirstBlock { get; }
    internal long LastBlock { get; }

    internal int DecodedSampleCount => checked((int)((LastBlock - FirstBlock + 1) * _blockStride));
    internal int Offset => checked((int)(Start - (FirstBlock * _blockStride)));
}
