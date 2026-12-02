using System.ComponentModel;

namespace VHSDecode.Core.HiFi;

internal static class HiFiInputReader
{
    private static readonly IReadOnlyDictionary<string, HiFiRawSampleFormat> RawFormats =
        new Dictionary<string, HiFiRawSampleFormat>(StringComparer.Ordinal)
        {
            ["u8"] = HiFiRawSampleFormat.U8,
            ["u10le"] = HiFiRawSampleFormat.U10Le,
            ["u12le"] = HiFiRawSampleFormat.U12Le,
            ["u16le"] = HiFiRawSampleFormat.U16Le,
            ["s8"] = HiFiRawSampleFormat.S8,
            ["s10le"] = HiFiRawSampleFormat.S10Le,
            ["s12le"] = HiFiRawSampleFormat.S12Le,
            ["s16le"] = HiFiRawSampleFormat.S16Le,
            ["raw"] = HiFiRawSampleFormat.S16Le,
            ["f32le"] = HiFiRawSampleFormat.F32Le
        };

    public static IHiFiSampleReader Open(HiFiDecodeOptions options, TextWriter output)
        => Open(options, output, SystemHiFiInputProcessHost.Instance);

    internal static IHiFiSampleReader Open(
        HiFiDecodeOptions options,
        TextWriter output,
        IHiFiInputProcessHost processHost)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(processHost);

        string inputPath = options.InputFile;
        string extension = Path.GetExtension(inputPath).TrimStart('.').ToLowerInvariant();
        bool isRaw = RawFormats.TryGetValue(NormalizeRawExtension(inputPath), out HiFiRawSampleFormat extensionFormat);
        HiFiRawSampleFormat? overrideFormat = options.InputFormatOverride is null
            ? null
            : HiFiSampleNormalizer.ParseFormat(options.InputFormatOverride);

        // Beta RF FLAC can carry an .ldf suffix. Route it before the video LDF
        // readers and keep FFmpeg buffered so it emits the start of the RF.
        if (options.TapeFormat == "betamax" && inputPath != "-" && !isRaw
            && HiFiFlacInputMetadata.TryReadBetaHeader(inputPath, options.InputRateHz, out long? betaSamples))
        {
            if (overrideFormat is not null and not (HiFiRawSampleFormat.S10Le
                or HiFiRawSampleFormat.S12Le or HiFiRawSampleFormat.S16Le))
            {
                throw new ArgumentException("Beta RF FLAC precision overrides must use signed 16-bit storage (s10le, s12le or s16le).");
            }

            return OpenFfmpeg(processHost, inputPath, overrideFormat ?? HiFiRawSampleFormat.S16Le,
                useNoBuffer: false, totalSamples: betaSamples);
        }

        if (isRaw || inputPath == "-")
        {
            return OpenRaw(inputPath, overrideFormat, extensionFormat);
        }

        HiFiRawSampleFormat format = overrideFormat ?? HiFiRawSampleFormat.S16Le;
        return extension switch
        {
            "lds" => OpenLds(processHost, inputPath, format, output),
            "ldf" => OpenLdf(processHost, inputPath, format, output),
            "flac" => OpenFlacInput(processHost, inputPath, format, options.InputRateHz),
            _ => OpenUnknown(processHost, inputPath, format, extension, output)
        };
    }

    private static IHiFiSampleReader OpenRaw(
        string path,
        HiFiRawSampleFormat? overrideFormat,
        HiFiRawSampleFormat extensionFormat)
    {
        bool standardInput = path == "-";
        if (standardInput && !overrideFormat.HasValue)
        {
            throw new ArgumentException("`--raw_format <format>` is required for stdin input");
        }

        Stream stream = standardInput
            ? Console.OpenStandardInput()
            : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return new HiFiNormalizedInputReader(stream, overrideFormat ?? extensionFormat, ownsStream: !standardInput);
    }

    private static IHiFiSampleReader OpenLds(
        IHiFiInputProcessHost processHost,
        string path,
        HiFiRawSampleFormat format,
        TextWriter output)
    {
        if (ProbeLdTool(processHost, "ld-lds-reader", output))
        {
            return processHost.Open("ld-lds-reader", [path], format, totalSamples: null);
        }

        if (ProbeLdTool(processHost, "ld-lds-converter", output))
        {
            return processHost.Open("ld-lds-converter", ["-i", path], format, totalSamples: null);
        }

        throw new NotSupportedException(
            "ERROR: Unable to decode LDS without ld-lds-reader or ld-lds-converter. "
            + "Please install one of them and try again.");
    }

    private static IHiFiSampleReader OpenLdf(
        IHiFiInputProcessHost processHost,
        string path,
        HiFiRawSampleFormat format,
        TextWriter output)
    {
        try
        {
            foreach (string tool in new[] { "ld-ldf-reader", "ld-ldf-reader-py" })
            {
                if (ProbeLdTool(processHost, tool, output))
                {
                    return processHost.Open(tool, [path], format, totalSamples: null);
                }
            }

            output.WriteLine(
                "WARN: ld-ldf-reader/ld-ldf-reader-py not installed. "
                + "LDF file format may not decode correctly");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            output.WriteLine(
                "WARN: Unexpected error opening LDF reader tool, "
                + $"LDF file format may not decode correctly {ex.Message}");
        }

        try
        {
            if (ProbeVersionedTool(processHost, "flac", "-version", output))
            {
                return OpenFlac(processHost, path, format);
            }

            if (ProbeVersionedTool(processHost, "ffmpeg", "-version", output))
            {
                return OpenFfmpeg(processHost, path, format, useNoBuffer: true, totalSamples: null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        throw new NotSupportedException(
            "Unable to decode LDF input with the available LD, FLAC, FFmpeg, or SoundFile paths.");
    }

    private static IHiFiSampleReader OpenFlacInput(
        IHiFiInputProcessHost processHost,
        string path,
        HiFiRawSampleFormat format,
        double inputRateHz)
    {
        try
        {
            return OpenFfmpeg(processHost, path, format,
                useNoBuffer: false, HiFiFlacInputMetadata.TryReadTotalSamples(path, inputRateHz));
        }
        catch (Win32Exception ex)
        {
            throw new NotSupportedException(
                "ffmpeg is not installed (or not in PATH), cannot decode this input format.",
                ex);
        }
    }

    private static IHiFiSampleReader OpenUnknown(
        IHiFiInputProcessHost processHost,
        string path,
        HiFiRawSampleFormat format,
        string extension,
        TextWriter output)
    {
        output.WriteLine("WARN: Unknown file format.");
        output.WriteLine("WARN: Attempting to decode with ffmpeg");

        try
        {
            if (ProbeVersionedTool(processHost, "ffmpeg", "-version", output))
            {
                return OpenFfmpeg(processHost, path, format, useNoBuffer: true, totalSamples: null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        output.WriteLine("WARN: Attempting to decode with SoundFile");
        if (extension == "wav")
        {
            return HiFiNormalizedInputReader.OpenWave(path, format);
        }

        throw new NotSupportedException(
            "ffmpeg is not installed (or not in PATH), cannot decode this input format.");
    }

    internal static string NormalizeRawExtension(string path)
    {
        string extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return extension
            .Replace("16", "16le", StringComparison.Ordinal)
            .Replace("32", "32le", StringComparison.Ordinal);
    }

    private static IHiFiSampleReader OpenFfmpeg(
        IHiFiInputProcessHost processHost,
        string path,
        HiFiRawSampleFormat format,
        bool useNoBuffer,
        long? totalSamples)
    {
        var arguments = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-ignore_unknown"
        };
        if (useNoBuffer)
        {
            arguments.Add("-fflags");
            arguments.Add("nobuffer");
        }

        arguments.AddRange(
        [
            "-i", path,
            "-f", "s16le",
            "-acodec", "pcm_s16le",
            "-avoid_negative_ts", "disabled",
            "-"
        ]);
        return processHost.Open("ffmpeg", arguments, format, totalSamples);
    }

    private static IHiFiSampleReader OpenFlac(
        IHiFiInputProcessHost processHost,
        string path,
        HiFiRawSampleFormat format)
        => processHost.Open(
            "flac",
            [
                "-d",
                "-c",
                "-s",
                "-F",
                "--force-raw-format",
                "--endian", "little",
                "--sign", "signed",
                path
            ],
            format,
            totalSamples: null);

    private static bool ProbeLdTool(
        IHiFiInputProcessHost processHost,
        string fileName,
        TextWriter output)
    {
        HiFiToolProbeResult result = processHost.Probe(fileName, ["--help"]);
        if (result.Found)
        {
            output.WriteLine($"Found {fileName}");
            return true;
        }

        output.WriteLine($"WARN: {fileName} not installed (or not in PATH)");
        return false;
    }

    private static bool ProbeVersionedTool(
        IHiFiInputProcessHost processHost,
        string fileName,
        string versionArgument,
        TextWriter output)
    {
        HiFiToolProbeResult result = processHost.Probe(fileName, [versionArgument]);
        if (result.Found)
        {
            output.WriteLine($"Found {result.FirstOutputLine}");
            return true;
        }

        output.WriteLine($"WARN: {fileName} not installed (or not in PATH)");
        return false;
    }
}
