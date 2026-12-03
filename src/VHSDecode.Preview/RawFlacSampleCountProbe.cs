using VHSDecode.Core.Rf;

namespace VHSDecode.Preview;

internal static class RawFlacSampleCountProbe
{
    private const int TailScanBytes = 16 * 1024 * 1024;

    internal static bool TryGetTotalSamples(string path, out long totalSamples)
    {
        totalSamples = 0;
        try
        {
            using var input = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (!TryReadStreamInfo(input, out FlacStreamInfo info, out long audioOffset)
                || input.Length <= audioOffset)
            {
                return false;
            }

            long scanStart = Math.Max(audioOffset, input.Length - TailScanBytes);
            int length = checked((int)(input.Length - scanStart));
            var buffer = new byte[length];
            input.Position = scanStart;
            input.ReadExactly(buffer);

            long maximumEndSample = 0;
            int validHeaders = 0;
            ReadOnlySpan<byte> data = buffer;
            for (int offset = 0; offset <= data.Length - 6; offset++)
            {
                if (data[offset] != 0xff
                    || (data[offset + 1] & 0xfc) != 0xf8
                    || !RawFlacFrameHeader.TryReadPreviewEndSample(
                        data[offset..],
                        info,
                        out long endSample))
                {
                    continue;
                }

                validHeaders++;
                maximumEndSample = Math.Max(maximumEndSample, endSample);
            }

            if (validHeaders == 0 || maximumEndSample <= 0)
            {
                return false;
            }

            totalSamples = Math.Max(maximumEndSample, info.HeaderTotalSamples);
            return totalSamples > 0;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or OverflowException)
        {
            totalSamples = 0;
            return false;
        }
    }

    private static bool TryReadStreamInfo(
        Stream input,
        out FlacStreamInfo info,
        out long audioOffset)
    {
        info = default;
        audioOffset = 0;
        if (!RawFlacMetadata.TryReadStreamInfo(input, out FlacStreamInfo header, out bool isLast)
            || header.MinimumBlockSize <= 0
            || header.MaximumBlockSize <= 0
            || header.SampleRate <= 0
            || header.Channels is < 1 or > 8
            || header.BitsPerSample is < 4 or > 32)
        {
            return false;
        }

        info = header;
        while (!isLast)
        {
            if (!RawFlacMetadata.TryReadBlockHeader(input, out FlacMetadataBlock block))
            {
                return false;
            }

            isLast = block.IsLast;
            input.Seek(block.Length, SeekOrigin.Current);
        }

        audioOffset = input.Position;
        return true;
    }
}
