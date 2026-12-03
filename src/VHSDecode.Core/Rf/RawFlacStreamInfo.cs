namespace VHSDecode.Core.Rf;

internal readonly record struct RawFlacStreamInfo(
    int SampleRateHz,
    int Channels,
    int BitsPerSample,
    long? TotalSamples,
    int MinimumBlockSize = 0,
    int MaximumBlockSize = 0,
    bool HasSeekTable = false,
    bool MetadataChainComplete = false,
    bool UsesFixedBlockingStrategy = false)
{
    private const int SeekTableBlockType = 3;
    private const int InvalidMetadataBlockType = 127;
    private const int MinimumFlacBlockSize = 16;
    private const int MaximumFlacBlockSize = 65_535;

    internal bool IsNativeRfPcm16
        => SampleRateHz == FfmpegPcm16SampleLoader.ContainerAudioSampleRateHz
            && Channels == 1
            && BitsPerSample == 16
            && TotalSamples is > 0;

    internal bool SupportsExactLibsndfileSeeking
        => IsNativeRfPcm16 && TotalSamples <= int.MaxValue;

    internal int? FixedBlockSize
        => MinimumBlockSize is >= MinimumFlacBlockSize and <= MaximumFlacBlockSize
            && MinimumBlockSize == MaximumBlockSize
            ? MinimumBlockSize
            : null;

    internal bool SupportsPyAvMappedLibsndfileSeeking
        => IsNativeRfPcm16
            && TotalSamples > int.MaxValue
            && FixedBlockSize.HasValue
            && MetadataChainComplete
            && UsesFixedBlockingStrategy
            && !HasSeekTable;

    internal static bool TryRead(string path, out RawFlacStreamInfo info)
        => TryReadWithWrappedProbe(path, verifyWrappedInput: false, out info, out _);

    internal static bool TryReadWithWrappedProbe(
        string path, bool verifyWrappedInput, out RawFlacStreamInfo info, out bool verifiedWrappedInput)
    {
        verifiedWrappedInput = false;
        try
        {
            using var input = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            bool read = TryRead(input, out info);
            verifiedWrappedInput = read && verifyWrappedInput
                && StaleRawFlacFallbackSampleLoader.HasVerifiedWrappedIndex(path, info, input);
            return read;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            info = default;
            return false;
        }
    }

    internal static bool TryRead(Stream input, out RawFlacStreamInfo info)
    {
        info = default;
        if (!RawFlacMetadata.TryReadStreamInfo(input, out FlacStreamInfo header, out bool isLastMetadataBlock))
        {
            return false;
        }

        bool hasSeekTable = false;
        bool metadataChainComplete = isLastMetadataBlock
            || TryScanRemainingMetadata(input, ref hasSeekTable);
        bool usesFixedBlockingStrategy = metadataChainComplete
            && header.MinimumBlockSize is >= MinimumFlacBlockSize and <= MaximumFlacBlockSize
            && header.MinimumBlockSize == header.MaximumBlockSize
            && RawFlacFrameHeader.TryReadFirstNativeFixedBlock(input, header);
        info = new RawFlacStreamInfo(
            header.SampleRate,
            header.Channels,
            header.BitsPerSample,
            header.HeaderTotalSamples == 0 ? null : header.HeaderTotalSamples,
            header.MinimumBlockSize,
            header.MaximumBlockSize,
            hasSeekTable,
            metadataChainComplete,
            usesFixedBlockingStrategy);
        return true;
    }

    private static bool TryScanRemainingMetadata(Stream input, ref bool hasSeekTable)
    {
        Span<byte> skipBuffer = stackalloc byte[512];
        while (RawFlacMetadata.TryReadBlockHeader(input, out FlacMetadataBlock block))
        {
            if (block.Type is RawFlacMetadata.StreamInfoType or InvalidMetadataBlockType)
            {
                return false;
            }

            hasSeekTable |= block.Type == SeekTableBlockType;
            if (!TrySkipExactly(input, block.Length, skipBuffer))
            {
                return false;
            }

            if (block.IsLast)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TrySkipExactly(Stream input, int count, Span<byte> buffer)
    {
        while (count > 0)
        {
            int readLength = Math.Min(count, buffer.Length);
            if (!RawFlacMetadata.TryReadExactly(input, buffer[..readLength]))
            {
                return false;
            }

            count -= readLength;
        }

        return true;
    }
}
