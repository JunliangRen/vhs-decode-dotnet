using System.Collections.Concurrent;

namespace VHSDecode.Core.Rf;

internal sealed class RawFlacFrameIndex
{
    private const int ProbeRadiusBytes = 2 * 1024 * 1024;
    private const int TailScanBytes = 16 * 1024 * 1024;
    private const int MaximumProbeCount = 24;

    private static readonly ConcurrentDictionary<CacheKey, RawFlacFrameIndex> Cache = new();

    private readonly string _path;
    private readonly object _gate = new();
    private readonly SortedDictionary<long, FramePoint> _pointsBySample = new();

    private RawFlacFrameIndex(
        string path,
        byte[] metadata,
        long fileLength,
        FlacStreamInfo streamInfo,
        FramePoint firstFrame,
        FramePoint lastFrame)
    {
        _path = path;
        Metadata = metadata;
        FileLength = fileLength;
        StreamInfo = streamInfo;
        FirstFrame = firstFrame;
        LastFrame = lastFrame;
        TotalSamples = Math.Max(
            streamInfo.HeaderTotalSamples,
            checked(lastFrame.StartSample + lastFrame.BlockSize));
        _pointsBySample[firstFrame.StartSample] = firstFrame;
        _pointsBySample[lastFrame.StartSample] = lastFrame;
    }

    internal byte[] Metadata { get; }

    internal long FileLength { get; }

    internal FlacStreamInfo StreamInfo { get; }

    internal FramePoint FirstFrame { get; }

    internal FramePoint LastFrame { get; }

    internal long TotalSamples { get; }

    internal static bool TryOpen(string path, out RawFlacFrameIndex? index)
    {
        index = null;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                return false;
            }

            var key = new CacheKey(
                Path.GetFullPath(path),
                file.Length,
                file.LastWriteTimeUtc.Ticks);
            if (Cache.TryGetValue(key, out index))
            {
                return true;
            }

            index = Create(key.Path);
            if (index is null)
            {
                return false;
            }

            index = Cache.GetOrAdd(key, index);
            return true;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or OverflowException)
        {
            return false;
        }
    }

    internal FramePoint LocateFrameAtOrBefore(long targetSample)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(targetSample);
        long clampedTarget = Math.Min(targetSample, TotalSamples - 1);
        lock (_gate)
        {
            FramePoint low = FirstFrame;
            FramePoint high = LastFrame;
            foreach ((long sample, FramePoint point) in _pointsBySample)
            {
                if (sample <= clampedTarget)
                {
                    low = point;
                }
                else
                {
                    high = point;
                    break;
                }
            }

            if (clampedTarget < high.StartSample
                && high.StartSample - low.StartSample <= StreamInfo.MaximumBlockSize)
            {
                return low;
            }

            for (int probe = 0; probe < MaximumProbeCount; probe++)
            {
                long predictedOffset = InterpolateOffset(low, high, clampedTarget);
                if (!TryProbeAround(predictedOffset, clampedTarget, out ProbeResult result))
                {
                    predictedOffset = low.ByteOffset + ((high.ByteOffset - low.ByteOffset) / 2);
                    if (!TryProbeAround(predictedOffset, clampedTarget, out result))
                    {
                        break;
                    }
                }

                foreach (FramePoint point in result.Points)
                {
                    _pointsBySample[point.StartSample] = point;
                }

                if (result.TargetPredecessor is { } predecessor
                    && result.TargetSuccessor is { } successor)
                {
                    if (successor.StartSample - predecessor.StartSample
                        <= StreamInfo.MaximumBlockSize)
                    {
                        return predecessor;
                    }
                }

                FramePoint previousLow = low;
                FramePoint previousHigh = high;
                foreach (FramePoint point in result.Points)
                {
                    if (point.StartSample <= clampedTarget
                        && point.StartSample > low.StartSample)
                    {
                        low = point;
                    }
                    else if (point.StartSample > clampedTarget
                        && point.StartSample < high.StartSample)
                    {
                        high = point;
                    }
                }

                if (clampedTarget < high.StartSample
                    && high.StartSample - low.StartSample <= StreamInfo.MaximumBlockSize)
                {
                    return low;
                }

                if (low == previousLow && high == previousHigh)
                {
                    break;
                }
            }

            return low;
        }
    }

    // A borrowed handle is independent of a current lookup of the path.
    // Never publish an index from this optional probe to the path cache.
    internal static RawFlacFrameIndex? ProbeOpened(
        string path,
        FileStream input,
        int maximumMetadataBytes,
        int sampleRateHz = FfmpegPcm16SampleLoader.ContainerAudioSampleRateHz)
        => CreateFromStream(path, input, maximumMetadataBytes, sampleRateHz);

    private static RawFlacFrameIndex? Create(string path)
    {
        using var input = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1024 * 1024,
            FileOptions.RandomAccess);
        return CreateFromStream(path, input, int.MaxValue, FfmpegPcm16SampleLoader.ContainerAudioSampleRateHz);
    }

    private static RawFlacFrameIndex? CreateFromStream(
        string path, FileStream input, int maximumMetadataBytes, int sampleRateHz)
    {
        if (!TryReadMetadata(input, out FlacStreamInfo streamInfo, out byte[] metadata, maximumMetadataBytes)
            || streamInfo.MinimumBlockSize != streamInfo.MaximumBlockSize
            || streamInfo.SampleRate != sampleRateHz
            || streamInfo.Channels != 1
            || streamInfo.BitsPerSample != 16
            || input.Length <= metadata.Length)
        {
            return null;
        }

        long audioOffset = metadata.Length;
        if (!TryScan(
                input,
                audioOffset,
                Math.Min(input.Length, audioOffset + ProbeRadiusBytes),
                streamInfo,
                out IReadOnlyList<FramePoint> firstPoints)
            || firstPoints.Count == 0)
        {
            return null;
        }

        long tailStart = Math.Max(audioOffset, input.Length - TailScanBytes);
        if (!TryScan(
                input,
                tailStart,
                input.Length,
                streamInfo,
                out IReadOnlyList<FramePoint> lastPoints)
            || lastPoints.Count == 0)
        {
            return null;
        }

        FramePoint first = firstPoints.MinBy(static point => point.StartSample);
        if (!TrySelectLastSequentialFrame(
                lastPoints,
                streamInfo.MinimumBlockSize,
                out FramePoint last))
        {
            return null;
        }
        if (first.StartSample != 0
            || last.StartSample <= first.StartSample
            || last.ByteOffset <= first.ByteOffset)
        {
            return null;
        }

        return new RawFlacFrameIndex(
            path,
            metadata,
            input.Length,
            streamInfo,
            first,
            last);
    }

    private static bool TrySelectLastSequentialFrame(
        IReadOnlyList<FramePoint> points,
        int fixedBlockSize,
        out FramePoint last)
    {
        last = default;
        if (points.Count < 3 || fixedBlockSize <= 0)
        {
            return false;
        }

        FramePoint previous = points[0];
        int runLength = 1;
        bool found = false;
        for (int index = 1; index < points.Count; index++)
        {
            FramePoint current = points[index];
            bool sequential = previous.StartSample <= long.MaxValue - fixedBlockSize
                && current.ByteOffset > previous.ByteOffset
                && current.BlockSize == fixedBlockSize
                && current.StartSample == previous.StartSample + fixedBlockSize;
            runLength = sequential ? runLength + 1 : 1;
            if (runLength >= 3)
            {
                last = current;
                found = true;
            }
            previous = current;
        }

        return found;
    }

    private bool TryProbeAround(
        long byteOffset,
        long targetSample,
        out ProbeResult result)
    {
        long start = Math.Max(Metadata.Length, byteOffset - ProbeRadiusBytes);
        long end = Math.Min(FileLength, byteOffset + ProbeRadiusBytes);
        using var input = new FileStream(
            _path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1024 * 1024,
            FileOptions.RandomAccess);
        if (!TryScan(input, start, end, StreamInfo, out IReadOnlyList<FramePoint> points)
            || points.Count == 0)
        {
            result = default;
            return false;
        }

        FramePoint? predecessor = null;
        FramePoint? successor = null;
        foreach (FramePoint point in points)
        {
            if (point.StartSample <= targetSample)
            {
                if (!predecessor.HasValue
                    || point.StartSample > predecessor.Value.StartSample)
                {
                    predecessor = point;
                }
            }
            else if (!successor.HasValue
                || point.StartSample < successor.Value.StartSample)
            {
                successor = point;
            }
        }

        result = new ProbeResult(points, predecessor, successor);
        return true;
    }

    private static long InterpolateOffset(
        FramePoint low,
        FramePoint high,
        long targetSample)
    {
        long sampleSpan = high.StartSample - low.StartSample;
        long byteSpan = high.ByteOffset - low.ByteOffset;
        if (sampleSpan <= 0 || byteSpan <= 0)
        {
            return low.ByteOffset;
        }

        long sampleOffset = Math.Clamp(targetSample - low.StartSample, 0, sampleSpan);
        UInt128 scaled = (UInt128)(ulong)sampleOffset * (ulong)byteSpan;
        long relative = checked((long)(scaled / (ulong)sampleSpan));
        return checked(low.ByteOffset + relative);
    }

    private static bool TryReadMetadata(
        FileStream input,
        out FlacStreamInfo info,
        out byte[] metadata,
        int maximumMetadataBytes)
    {
        info = default;
        metadata = [];
        input.Position = 0;
        if (!RawFlacMetadata.TryReadStreamInfo(input, out info, out bool isLast))
        {
            return false;
        }

        if (info.MinimumBlockSize <= 0
            || info.MaximumBlockSize <= 0
            || info.SampleRate <= 0)
        {
            return false;
        }

        while (!isLast)
        {
            if (!RawFlacMetadata.TryReadBlockHeader(input, out FlacMetadataBlock block)
                || input.Position > input.Length - block.Length
                || input.Position > maximumMetadataBytes - block.Length)
            {
                return false;
            }

            isLast = block.IsLast;
            input.Position += block.Length;
        }

        if (input.Position > maximumMetadataBytes)
        {
            return false;
        }

        int metadataLength = checked((int)input.Position);
        metadata = new byte[metadataLength];
        input.Position = 0;
        input.ReadExactly(metadata);
        return true;
    }

    private static bool TryScan(
        FileStream input,
        long start,
        long end,
        FlacStreamInfo info,
        out IReadOnlyList<FramePoint> points)
    {
        points = [];
        if (start < 0 || end <= start || end > input.Length)
        {
            return false;
        }

        int length = checked((int)(end - start));
        var buffer = GC.AllocateUninitializedArray<byte>(length);
        input.Position = start;
        input.ReadExactly(buffer);
        var found = new List<FramePoint>();
        ReadOnlySpan<byte> data = buffer;
        for (int offset = 0; offset <= data.Length - 6; offset++)
        {
            if (data[offset] != 0xff
                || (data[offset + 1] & 0xfc) != 0xf8
                || !RawFlacFrameHeader.TryReadIndexedFixedBlock(
                    data[offset..],
                    info,
                    out long startSample,
                    out int blockSize))
            {
                continue;
            }

            found.Add(new FramePoint(
                startSample,
                checked(start + offset),
                blockSize));
        }

        points = found;
        return true;
    }

    internal readonly record struct FramePoint(
        long StartSample,
        long ByteOffset,
        int BlockSize);

    private readonly record struct CacheKey(
        string Path,
        long Length,
        long LastWriteTicks);

    private readonly record struct ProbeResult(
        IReadOnlyList<FramePoint> Points,
        FramePoint? TargetPredecessor,
        FramePoint? TargetSuccessor);
}
