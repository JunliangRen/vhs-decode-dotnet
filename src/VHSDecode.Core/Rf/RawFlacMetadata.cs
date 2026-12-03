using System.Buffers.Binary;

namespace VHSDecode.Core.Rf;

internal readonly record struct FlacStreamInfo(
    int MinimumBlockSize,
    int MaximumBlockSize,
    int SampleRate,
    int Channels,
    int BitsPerSample,
    long HeaderTotalSamples);

internal readonly record struct FlacMetadataBlock(bool IsLast, int Type, int Length);

internal static class RawFlacMetadata
{
    internal const int StreamInfoType = 0;
    private const int StreamInfoLength = 34;

    internal static bool TryReadStreamInfo(Stream input, out FlacStreamInfo info, out bool isLast)
    {
        info = default;
        isLast = false;
        Span<byte> signature = stackalloc byte[4];
        Span<byte> streamInfo = stackalloc byte[StreamInfoLength];
        if (!TryReadExactly(input, signature)
            || !signature.SequenceEqual("fLaC"u8)
            || !TryReadBlockHeader(input, out FlacMetadataBlock block)
            || block.Type != StreamInfoType
            || block.Length != StreamInfoLength
            || !TryReadExactly(input, streamInfo))
        {
            return false;
        }

        ulong packed = BinaryPrimitives.ReadUInt64BigEndian(streamInfo[10..]);
        info = new FlacStreamInfo(
            BinaryPrimitives.ReadUInt16BigEndian(streamInfo),
            BinaryPrimitives.ReadUInt16BigEndian(streamInfo[2..]),
            checked((int)(packed >> 44)),
            checked((int)((packed >> 41) & 0x07)) + 1,
            checked((int)((packed >> 36) & 0x1f)) + 1,
            checked((long)(packed & 0x0000000fffffffffUL)));
        isLast = block.IsLast;
        return true;
    }

    internal static bool TryReadBlockHeader(Stream input, out FlacMetadataBlock block)
    {
        Span<byte> header = stackalloc byte[4];
        if (!TryReadExactly(input, header))
        {
            block = default;
            return false;
        }

        block = new FlacMetadataBlock(
            (header[0] & 0x80) != 0,
            header[0] & 0x7f,
            (header[1] << 16) | (header[2] << 8) | header[3]);
        return true;
    }

    internal static bool TryReadExactly(Stream input, Span<byte> destination)
    {
        int read = 0;
        while (read < destination.Length)
        {
            int count = input.Read(destination[read..]);
            if (count == 0)
            {
                return false;
            }

            read += count;
        }

        return true;
    }
}
