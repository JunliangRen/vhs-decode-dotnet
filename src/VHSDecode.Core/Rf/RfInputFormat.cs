namespace VHSDecode.Core.Rf;

internal enum RfInputFormat
{
    Other,
    PackedLds,
    PackedR30,
    Float32,
    S16,
    S16Le,
    R16,
    U16,
    Raw,
    S8,
    U8,
    Tbc,
    Flac,
    Wave,
    Vhs,
    RawOgg
}

internal static class RfInputFile
{
    internal static RfInputFormat Classify(string path, bool ignoreExtensionCase = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (ignoreExtensionCase)
        {
            path = path.ToLowerInvariant();
        }

        // The native loader has historically recognized the suffix "raw.oga",
        // including names with no period before "raw".
        if (path.EndsWith("raw.oga", StringComparison.Ordinal))
        {
            return RfInputFormat.RawOgg;
        }

        return Path.GetExtension(path) switch
        {
            ".lds" => RfInputFormat.PackedLds,
            ".r30" => RfInputFormat.PackedR30,
            ".rf" => RfInputFormat.Float32,
            ".s16" => RfInputFormat.S16,
            ".s16le" => RfInputFormat.S16Le,
            ".r16" => RfInputFormat.R16,
            ".u16" => RfInputFormat.U16,
            ".raw" => RfInputFormat.Raw,
            ".s8" => RfInputFormat.S8,
            ".r8" or ".u8" => RfInputFormat.U8,
            ".tbc" => RfInputFormat.Tbc,
            ".flac" or ".ldf" => RfInputFormat.Flac,
            ".wav" => RfInputFormat.Wave,
            ".vhs" => RfInputFormat.Vhs,
            _ => RfInputFormat.Other
        };
    }

    internal static double? GetPreviewRawSampleCount(RfInputFormat format, long length)
        => format switch
        {
            RfInputFormat.PackedLds => (length / 5L) * 4.0,
            RfInputFormat.PackedR30 => (length / 4L) * 3.0,
            _ => GetUnpackedSampleSize(format) is > 0 and int bytesPerSample
                ? length / (double)bytesPerSample
                : null
        };

    internal static bool TryGetCudaPhysicalSampleCount(string path, out long sampleCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        RfInputFormat format = Classify(path, ignoreExtensionCase: true);
        if (format == RfInputFormat.Flac)
        {
            if (TryGetIndexedFlacSampleCount(path, out sampleCount))
            {
                return true;
            }
            if (RawFlacStreamInfo.TryRead(path, out RawFlacStreamInfo info)
                && info.TotalSamples is > 0 and long headerTotalSamples)
            {
                sampleCount = headerTotalSamples;
                return true;
            }
        }

        int bytesPerSample = GetUnpackedSampleSize(format);
        sampleCount = bytesPerSample == 0 ? 0 : new FileInfo(path).Length / bytesPerSample;
        return sampleCount > 0;
    }

    internal static bool TryGetIndexedFlacSampleCount(string path, out long sampleCount)
    {
        if (RawFlacFrameIndex.TryOpen(path, out RawFlacFrameIndex? index) && index is not null)
        {
            sampleCount = index.TotalSamples;
            return true;
        }

        sampleCount = 0;
        return false;
    }

    private static int GetUnpackedSampleSize(RfInputFormat format)
        => format switch
        {
            RfInputFormat.S16 or RfInputFormat.R16 or RfInputFormat.U16 or RfInputFormat.Raw => 2,
            RfInputFormat.Float32 => 4,
            RfInputFormat.S8 or RfInputFormat.U8 => 1,
            _ => 0
        };
}
