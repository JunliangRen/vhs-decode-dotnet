using System.Buffers.Binary;
using VHSDecode.Core.Rf;

namespace VHSDecode.Core.HiFi;

internal static class HiFiFlacInputMetadata
{
    internal static long? TryReadTotalSamples(string path, double inputRateHz = 0)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> signature = stackalloc byte[4];
            stream.ReadExactly(signature);
            if (!signature.SequenceEqual("fLaC"u8))
            {
                return null;
            }

            bool lastBlock = false;
            Span<byte> header = stackalloc byte[4];
            while (!lastBlock)
            {
                stream.ReadExactly(header);
                lastBlock = (header[0] & 0x80) != 0;
                int blockType = header[0] & 0x7f;
                int blockLength = (header[1] << 16) | (header[2] << 8) | header[3];
                if (blockType == 0 && blockLength >= 18)
                {
                    Span<byte> streamInfo = stackalloc byte[18];
                    stream.ReadExactly(streamInfo);
                    ulong packed = BinaryPrimitives.ReadUInt64BigEndian(streamInfo[10..]);
                    return GetFlacProgressTotal(path, stream, packed, inputRateHz);
                }

                stream.Seek(blockLength, SeekOrigin.Current);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    internal static bool TryReadBetaHeader(string path, double inputRateHz, out long? totalSamples)
    {
        totalSamples = null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> signature = stackalloc byte[4];
        if (stream.Read(signature) != 4 || !signature.SequenceEqual("fLaC"u8))
            return false;
        Span<byte> header = stackalloc byte[4];
        stream.ReadExactly(header);
        int length = (header[1] << 16) | (header[2] << 8) | header[3];
        if ((header[0] & 0x7f) != 0 || length != 34)
            throw new InvalidDataException("Beta RF FLAC has no valid STREAMINFO header.");
        Span<byte> info = stackalloc byte[34];
        stream.ReadExactly(info);
        ulong packed = BinaryPrimitives.ReadUInt64BigEndian(info[10..]);
        int channels = checked((int)((packed >> 41) & 7)) + 1;
        if (channels != 1)
            throw new InvalidDataException("Betamax HiFi input must contain one RF channel, not multichannel audio.");
        totalSamples = GetFlacProgressTotal(path, stream, packed, inputRateHz);
        return true;
    }

    private static long? GetFlacProgressTotal(string path, FileStream input, ulong streamInfo, double inputRateHz)
    {
        long totalSamples = (long)(streamInfo & 0x0000000FFFFFFFFFUL);
        if (totalSamples == 0)
        {
            return null;
        }

        int containerRate = (int)(streamInfo >> 44);
        const int rateScale = 1_000;
        const int metadataAllowance = 1024 * 1024;
        const int maximumMetadataBytes = 8 * 1024 * 1024;
        const ulong pcm16MonoFlags = 15UL << 36;
        const ulong channelAndDepthMask = 0xffUL << 36;
        if (containerRate == 0 || inputRateHz != containerRate * (double)rateScale
            || (streamInfo & channelAndDepthMask) != pcm16MonoFlags
            || input.Length <= totalSamples * (2L * sizeof(short)) + metadataAllowance)
        {
            return totalSamples;
        }

        // Some DdD files store the RF rate in kHz and also divide STREAMINFO's
        // sample total by 1,000. Trust the correction only if the frames confirm it.
        long correctedTotal = totalSamples * rateScale;
        RawFlacFrameIndex? index = RawFlacFrameIndex.ProbeOpened(path, input, maximumMetadataBytes, containerRate);
        return index is not null && index.TotalSamples == correctedTotal
            && StaleRawFlacFallbackSampleLoader.HasValidTailChecksum(path, index)
            ? correctedTotal
            : null;
    }
}
