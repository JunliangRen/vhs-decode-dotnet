using System.Buffers.Binary;
using VHSDecode.Core.Rf;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RawFlacHeaderTests
{
    private static readonly FlacStreamInfo FixedRf = new(4_096, 4_096, 40_000, 1, 16, 0);

    [Theory]
    [InlineData("fff8c00800af", 0L, 4_096L, true)]
    [InlineData("fff8c008c28204", 532_480L, 536_576L, false)]
    [InlineData("fff87008000fff2a", 0L, 4_096L, false)]
    [InlineData("fff8c008c08020", 0L, 4_096L, false)]
    [InlineData("fff8cc08002874", 0L, 4_096L, true)]
    [InlineData("fff8cd08009c40f5", 0L, 4_096L, true)]
    [InlineData("fff8ce08000fa023", 0L, 4_096L, true)]
    public void FrameCoordinatesAndNativeFirstHeaderHaveSeparateRules(
        string hex, long start, long end, bool native)
    {
        byte[] frame = Convert.FromHexString(hex);
        Assert.True(RawFlacFrameHeader.TryReadIndexedFixedBlock(frame, FixedRf, out long actualStart, out int length));
        Assert.Equal(start, actualStart);
        Assert.Equal(end - start, length);
        Assert.True(RawFlacFrameHeader.TryReadPreviewEndSample(frame, FixedRf, out long actualEnd));
        Assert.Equal(end, actualEnd);
        using var input = new MemoryStream(frame);
        Assert.Equal(native, RawFlacFrameHeader.TryReadFirstNativeFixedBlock(input, FixedRf));
    }

    [Theory]
    [InlineData("fff9c008c28266", 4_226L)]
    [InlineData("fff96008c2821f9b", 162L)]
    [InlineData("fff86008031fd9", 12_320L)]
    public void PreviewCountsHeadersOutsideTheFixedBlockIndex(string hex, long end)
    {
        byte[] frame = Convert.FromHexString(hex);
        Assert.False(RawFlacFrameHeader.TryReadIndexedFixedBlock(frame, FixedRf, out _, out _));
        Assert.True(RawFlacFrameHeader.TryReadPreviewEndSample(frame, FixedRf, out long actualEnd));
        Assert.Equal(end, actualEnd);
    }

    [Theory]
    [InlineData("fff8c00800ae")]
    [InlineData("fff8c008c282")]
    [InlineData("fff8c008c2424a")]
    [InlineData("fff8c00900ba")]
    [InlineData("fff8cf0800e8")]
    [InlineData("fff8cc08002973")]
    [InlineData("fff8c01800f8")]
    [InlineData("fff8c0040053")]
    public void MalformedOrMismatchedHeadersFailBothSpanProbes(string hex)
    {
        byte[] frame = Convert.FromHexString(hex);
        Assert.False(RawFlacFrameHeader.TryReadIndexedFixedBlock(frame, FixedRf, out _, out _));
        Assert.False(RawFlacFrameHeader.TryReadPreviewEndSample(frame, FixedRf, out _));
    }

    [Fact]
    public void StreamInfoAndNextBlockReadAcrossShortReadsWithoutLosingHighSampleBits()
    {
        const long total = (1L << 35) + 99;
        byte[] streamInfo = CreateStreamInfo(total);
        byte[] block = Convert.FromHexString("83765432");
        using var input = new ShortReadStream([.. streamInfo, .. block]);
        Assert.True(RawFlacMetadata.TryReadStreamInfo(input, out FlacStreamInfo header, out bool isLast));
        Assert.Equal(FixedRf with { HeaderTotalSamples = total }, header);
        Assert.False(isLast);
        Assert.True(RawFlacMetadata.TryReadBlockHeader(input, out FlacMetadataBlock next));
        Assert.Equal(new FlacMetadataBlock(true, 3, 0x76_54_32), next);
        Assert.False(RawFlacMetadata.TryReadBlockHeader(input, out _));
    }

    [Theory]
    [InlineData("83000000", true, true, true, false)]
    [InlineData("81000000", true, true, false, true)]
    [InlineData("ff000000", false, false, false, false)]
    [InlineData("83010000", false, false, true, false)]
    public void NativeMappingRequiresCompleteMetadataAndNoSeekTable(
        string metadataHex, bool complete, bool fixedBlocking, bool hasSeekTable, bool canMap)
    {
        const long total = (long)int.MaxValue + 1;
        using var input = new ShortReadStream(
            [.. CreateStreamInfo(total), .. Convert.FromHexString(metadataHex + "fff8c00800af")]);
        Assert.True(RawFlacStreamInfo.TryRead(input, out RawFlacStreamInfo info));
        Assert.Equal(total, info.TotalSamples);
        Assert.Equal(complete, info.MetadataChainComplete);
        Assert.Equal(fixedBlocking, info.UsesFixedBlockingStrategy);
        Assert.Equal(hasSeekTable, info.HasSeekTable);
        Assert.Equal(canMap, info.SupportsPyAvMappedLibsndfileSeeking);
    }

    private static byte[] CreateStreamInfo(long total)
    {
        var buffer = new byte[42];
        "fLaC"u8.CopyTo(buffer);
        buffer[7] = 34;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(8), 4_096);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(10), 4_096);
        BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(18),
            (40_000UL << 44) | (15UL << 36) | (ulong)total);
        return buffer;
    }

    private sealed class ShortReadStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 2)]);
    }
}
