using System.Buffers.Binary;
using System.Numerics;

namespace VHSDecode.Core.Rf;

internal static class RawFlacFrameHeader
{
    internal static bool TryReadIndexedFixedBlock(
        ReadOnlySpan<byte> data, FlacStreamInfo info, out long startSample, out int blockSize)
    {
        startSample = 0;
        if (!TryRead(data, info, requireIndexedFixedBlock: true, out _, out ulong codedNumber, out blockSize))
        {
            return false;
        }

        try
        {
            startSample = checked((long)(codedNumber * (ulong)info.MinimumBlockSize));
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    internal static bool TryReadPreviewEndSample(
        ReadOnlySpan<byte> data, FlacStreamInfo info, out long endSample)
    {
        endSample = 0;
        if (!TryRead(data, info, requireIndexedFixedBlock: false,
                out bool variableBlock, out ulong codedNumber, out int blockSize))
        {
            return false;
        }

        try
        {
            ulong startSample = variableBlock
                ? codedNumber
                : checked(codedNumber * (ulong)info.MinimumBlockSize);
            endSample = checked((long)(startSample + (uint)blockSize));
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool TryRead(
        ReadOnlySpan<byte> data,
        FlacStreamInfo info,
        bool requireIndexedFixedBlock,
        out bool variableBlock,
        out ulong codedNumber,
        out int blockSize)
    {
        variableBlock = false;
        codedNumber = 0;
        blockSize = 0;
        if (data.Length < 6
            || data[0] != 0xff
            || (data[1] & 0xfc) != 0xf8
            || (data[3] & 0x01) != 0)
        {
            return false;
        }

        variableBlock = (data[1] & 0x01) != 0;
        int blockSizeCode = data[2] >> 4;
        int sampleRateCode = data[2] & 0x0f;
        int channelAssignment = data[3] >> 4;
        int sampleSizeCode = (data[3] >> 1) & 0x07;
        if ((requireIndexedFixedBlock && variableBlock)
            || blockSizeCode == 0
            || sampleRateCode == 15
            || channelAssignment > 10
            || !ChannelAssignmentMatches(channelAssignment, info.Channels)
            || !SampleSizeMatches(sampleSizeCode, info.BitsPerSample))
        {
            return false;
        }

        int offset = 4;
        return TryReadUtf8Integer(data, ref offset, out codedNumber)
            && TryReadBlockSize(data, ref offset, blockSizeCode, out blockSize)
            && (!requireIndexedFixedBlock || blockSize == info.MinimumBlockSize)
            && TryReadSampleRate(data, ref offset, sampleRateCode, info.SampleRate, out int sampleRate)
            && sampleRate == info.SampleRate
            && offset < data.Length
            && CalculateCrc8(data[..offset]) == data[offset];
    }

    internal static bool TryReadFirstNativeFixedBlock(Stream input, FlacStreamInfo info)
    {
        // This native probe recognizes a preset block size and the single-byte frame number zero.
        Span<byte> header = stackalloc byte[16];
        if (!RawFlacMetadata.TryReadExactly(input, header[..4])
            || header[0] != 0xff
            || header[1] != 0xf8
            || info.MinimumBlockSize <= 0
            || GetPresetBlockSize(header[2] >> 4) != info.MinimumBlockSize
            || (header[3] >> 4) != info.Channels - 1
            || (header[3] & 0x01) != 0)
        {
            return false;
        }

        int sampleSizeCode = (header[3] >> 1) & 0x07;
        if (info.BitsPerSample != 16 || sampleSizeCode is not (0 or 4))
        {
            return false;
        }

        int length = 4;
        if (!TryAppendByte(input, header, ref length) || header[length - 1] != 0)
        {
            return false;
        }

        int code = header[2] & 0x0f;
        int offset = length;
        int rateBytes = code switch { 12 => 1, 13 or 14 => 2, _ => 0 };
        for (int read = 0; read < rateBytes; read++)
        {
            if (!TryAppendByte(input, header, ref length))
            {
                return false;
            }
        }

        if (!TryReadSampleRate(header[..length], ref offset, code, info.SampleRate, out int sampleRate)
            || sampleRate != info.SampleRate
            || !TryAppendByte(input, header, ref length))
        {
            return false;
        }

        return CalculateCrc8(header[..(length - 1)]) == header[length - 1];
    }

    private static bool TryReadUtf8Integer(
        ReadOnlySpan<byte> data,
        ref int offset,
        out ulong value)
    {
        value = 0;
        if (offset >= data.Length)
        {
            return false;
        }

        byte first = data[offset++];
        if ((first & 0x80) == 0)
        {
            value = first;
            return true;
        }

        int leadingOnes = BitOperations.LeadingZeroCount((uint)(~first & 0xff)) - 24;
        if (leadingOnes is < 2 or > 7 || offset + leadingOnes - 1 > data.Length)
        {
            return false;
        }

        int payloadBits = 7 - leadingOnes;
        value = payloadBits == 0 ? 0UL : (ulong)(first & ((1 << payloadBits) - 1));
        for (int i = 1; i < leadingOnes; i++)
        {
            byte continuation = data[offset++];
            if ((continuation & 0xc0) != 0x80)
            {
                return false;
            }

            value = (value << 6) | (uint)(continuation & 0x3f);
        }

        return true;
    }

    private static bool TryReadBlockSize(
        ReadOnlySpan<byte> data,
        ref int offset,
        int code,
        out int blockSize)
    {
        blockSize = GetPresetBlockSize(code);
        if (code == 6)
        {
            if (offset >= data.Length)
            {
                return false;
            }

            blockSize = data[offset++] + 1;
        }
        else if (code == 7)
        {
            if (offset + 2 > data.Length)
            {
                return false;
            }

            blockSize = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]) + 1;
            offset += 2;
        }

        return blockSize > 0;
    }

    private static int GetPresetBlockSize(int code)
        => code switch
        {
            1 => 192,
            >= 2 and <= 5 => 576 << (code - 2),
            >= 8 and <= 15 => 256 << (code - 8),
            _ => 0,
        };

    private static bool TryReadSampleRate(
        ReadOnlySpan<byte> data,
        ref int offset,
        int code,
        int streamInfoSampleRate,
        out int sampleRate)
    {
        sampleRate = code switch
        {
            0 => streamInfoSampleRate,
            1 => 88_200,
            2 => 176_400,
            3 => 192_000,
            4 => 8_000,
            5 => 16_000,
            6 => 22_050,
            7 => 24_000,
            8 => 32_000,
            9 => 44_100,
            10 => 48_000,
            11 => 96_000,
            _ => 0
        };
        if (code == 12)
        {
            if (offset >= data.Length)
            {
                return false;
            }

            sampleRate = data[offset++] * 1_000;
        }
        else if (code is 13 or 14)
        {
            if (offset + 2 > data.Length)
            {
                return false;
            }

            sampleRate = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
            offset += 2;
            if (code == 14)
            {
                sampleRate *= 10;
            }
        }

        return sampleRate > 0;
    }

    private static bool ChannelAssignmentMatches(int assignment, int channels)
        => assignment <= 7
            ? assignment + 1 == channels
            : channels == 2;

    private static bool SampleSizeMatches(int code, int bitsPerSample)
        => code switch
        {
            0 => true,
            1 => bitsPerSample == 8,
            2 => bitsPerSample == 12,
            4 => bitsPerSample == 16,
            5 => bitsPerSample == 20,
            6 => bitsPerSample == 24,
            _ => false
        };

    private static byte CalculateCrc8(ReadOnlySpan<byte> data)
    {
        byte crc = 0;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x80) != 0
                    ? (byte)((crc << 1) ^ 0x07)
                    : (byte)(crc << 1);
            }
        }

        return crc;
    }

    private static bool TryAppendByte(Stream input, Span<byte> buffer, ref int length)
    {
        if (length >= buffer.Length)
        {
            return false;
        }

        int value = input.ReadByte();
        if (value < 0)
        {
            return false;
        }

        buffer[length++] = checked((byte)value);
        return true;
    }
}
