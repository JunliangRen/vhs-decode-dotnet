using System.Globalization;

namespace VHSDecode.Core.Rf;

public static class RfLoaderFactory
{
    public static IRfSampleLoader CreateNative(string filename)
        => CreateNative(filename, preferPyAvMappedRawFlacSeeking: false);

    internal static IRfSampleLoader CreateNative(
        string filename,
        bool preferPyAvMappedRawFlacSeeking,
        bool fastContainerSeeking = false,
        bool ignoreExtensionCase = false,
        int fastContainerRewindSize = FfmpegPcm16SampleLoader.DefaultRewindSize,
        bool preferIndexedStaleRawFlacFallback = false)
        => CreateNativeWithWrappedProbe(filename, verifyWrappedInput: false, out _, preferPyAvMappedRawFlacSeeking,
            fastContainerSeeking, ignoreExtensionCase, fastContainerRewindSize, preferIndexedStaleRawFlacFallback);

    internal static IRfSampleLoader CreateNativeWithWrappedProbe(
        string filename,
        bool verifyWrappedInput,
        out bool verifiedWrappedInput,
        bool preferPyAvMappedRawFlacSeeking,
        bool fastContainerSeeking = false,
        bool ignoreExtensionCase = false,
        int fastContainerRewindSize = FfmpegPcm16SampleLoader.DefaultRewindSize,
        bool preferIndexedStaleRawFlacFallback = false)
    {
        verifiedWrappedInput = false;
        RfInputFormat format = RfInputFile.Classify(filename, ignoreExtensionCase);
        return format switch
        {
            RfInputFormat.PackedLds => new PackedDdD4To40SampleLoader(),
            RfInputFormat.PackedR30 => new Packed3To32SampleLoader(),
            RfInputFormat.Float32 => new Float32SampleLoader(),
            RfInputFormat.S16 => new Int16SampleLoader(),
            RfInputFormat.R16 or RfInputFormat.U16 => new UInt16SampleLoader(),
            RfInputFormat.U8 => new UInt8SampleLoader(),
            RfInputFormat.Flac => CreateNativeFlac(
                filename, verifyWrappedInput, out verifiedWrappedInput, preferPyAvMappedRawFlacSeeking,
                fastContainerSeeking, fastContainerRewindSize, preferIndexedStaleRawFlacFallback),
            RfInputFormat.Vhs or RfInputFormat.Wave or RfInputFormat.RawOgg
                => new FfmpegPcm16SampleLoader(filename, fastContainerSeeking, fastContainerRewindSize),
            _ => new FfmpegStreamSampleLoader([], [])
        };
    }

    private static IRfSampleLoader CreateNativeFlac(
        string filename,
        bool verifyWrappedInput,
        out bool verifiedWrappedInput,
        bool preferPyAvMappedRawFlacSeeking,
        bool fastContainerSeeking,
        int fastContainerRewindSize,
        bool preferIndexedStaleRawFlacFallback)
    {
        if (RawFlacStreamInfo.TryReadWithWrappedProbe(
                filename,
                verifyWrappedInput && preferIndexedStaleRawFlacFallback && !fastContainerSeeking,
                out RawFlacStreamInfo info,
                out verifiedWrappedInput)
            && !fastContainerSeeking)
        {
            if (info.SupportsExactLibsndfileSeeking)
            {
                return new LibsndfilePcm16SampleLoader(filename, preferIndexedStaleRawFlacFallback);
            }

            if (preferPyAvMappedRawFlacSeeking && info.SupportsPyAvMappedLibsndfileSeeking)
            {
                return new LibsndfilePcm16SampleLoader(
                    filename,
                    new PyAvRawFlacSampleMapper(info.SampleRateHz, info.FixedBlockSize!.Value));
            }

            if (preferIndexedStaleRawFlacFallback && info.IsNativeRfPcm16)
            {
                return new StaleRawFlacFallbackSampleLoader(filename);
            }
        }

        return new FfmpegPcm16SampleLoader(filename, fastContainerSeeking, fastContainerRewindSize);
    }

    internal static IRfSampleLoader CreateVhsNativeSource(
        string filename,
        bool fastContainerSeeking,
        bool scaleSigned8ToPcm16 = false)
    {
        return RfInputFile.Classify(filename, ignoreExtensionCase: true) switch
        {
            RfInputFormat.Raw => new Int16SampleLoader(),
            RfInputFormat.S8 => new Int8SampleLoader(scaleSigned8ToPcm16),
            _ => CreateNative(filename, preferPyAvMappedRawFlacSeeking: false, fastContainerSeeking,
                ignoreExtensionCase: true)
        };
    }

    internal static IRfSampleLoader CreateCudaSource(
        string filename,
        bool fastContainerSeeking,
        int rewindSize,
        bool allowMappedIndexedFlac)
    {
        RfInputFormat format = RfInputFile.Classify(filename, ignoreExtensionCase: true);
        if (format is RfInputFormat.Raw or RfInputFormat.S16)
        {
            return new DirectInt16SampleLoader();
        }
        if (format == RfInputFormat.S8)
        {
            return new Int8SampleLoader();
        }
        if (format == RfInputFormat.Flac && !fastContainerSeeking && allowMappedIndexedFlac
            && RawFlacStreamInfo.TryRead(filename, out RawFlacStreamInfo info)
            && info.SupportsPyAvMappedLibsndfileSeeking
            && info.FixedBlockSize is int blockSize
            && RawFlacFrameIndex.TryOpen(filename, out RawFlacFrameIndex? frameIndex)
            && frameIndex is not null)
        {
            // Only restart coordinates are mapped. The run still ends at physical EOF.
            return new FfmpegPcm16SampleLoader(filename, frameIndex,
                new PyAvRawFlacSampleMapper(info.SampleRateHz, blockSize), rewindSize);
        }

        return CreateNative(filename, preferPyAvMappedRawFlacSeeking: false,
            fastContainerSeeking, ignoreExtensionCase: true, fastContainerRewindSize: rewindSize);
    }

    public static IRfSampleLoader CreateResampling(string filename, double inputFrequencyMHz)
    {
        RfInputFormat format = GetValidatedResamplingFormat(filename);
        // FFmpeg's s16le-to-s16le path is bit-preserving when no rate conversion is requested.
        if (inputFrequencyMHz == 40.0 && format == RfInputFormat.S16)
        {
            return new Int16SampleLoader();
        }

        return new FfmpegStreamSampleLoader(
            BuildResamplingInputArguments(format),
            BuildResamplingOutputArguments(inputFrequencyMHz));
    }

    internal static RfInputFormat GetValidatedResamplingFormat(string filename)
    {
        RfInputFormat format = RfInputFile.Classify(filename);
        if (format is RfInputFormat.PackedLds or RfInputFormat.PackedR30)
        {
            throw new NotSupportedException("File format not supported when resampling: " + filename);
        }

        return format;
    }

    public static IReadOnlyList<string> BuildResamplingInputArguments(string filename)
        => BuildResamplingInputArguments(RfInputFile.Classify(filename));

    private static IReadOnlyList<string> BuildResamplingInputArguments(RfInputFormat format)
        => format switch
        {
            RfInputFormat.S16 or RfInputFormat.Raw => ["-f", "s16le"],
            RfInputFormat.R16 or RfInputFormat.U16 or RfInputFormat.Tbc => ["-f", "u16le"],
            RfInputFormat.Float32 => ["-f", "f32le"],
            RfInputFormat.S8 => ["-f", "s8"],
            RfInputFormat.U8 => ["-f", "u8"],
            _ => []
        };

    public static IReadOnlyList<string> BuildResamplingOutputArguments(double inputFrequencyMHz)
    {
        if (inputFrequencyMHz == 40.0)
        {
            return [];
        }

        string inputRateHz = PythonFloatString(inputFrequencyMHz * 1_000_000.0);
        return ["-filter:a", $"asetrate={inputRateHz},aresample=40000000.0"];
    }

    private static string PythonFloatString(double value)
    {
        if (double.IsNaN(value))
        {
            return "nan";
        }

        if (double.IsPositiveInfinity(value))
        {
            return "inf";
        }

        if (double.IsNegativeInfinity(value))
        {
            return "-inf";
        }

        string text = value.ToString("R", CultureInfo.InvariantCulture)
            .Replace('E', 'e');
        return text.Contains('.')
            || text.Contains('e')
            ? text
            : text + ".0";
    }
}
