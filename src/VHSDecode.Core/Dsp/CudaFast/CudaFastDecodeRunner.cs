using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Rf;

namespace VHSDecode.Core.Dsp.CudaFast;

internal interface ICudaFastDecodeRunner
{
    TbcFieldSequenceDecodeResult TryDecodeAndWrite(
        ParsedCommand command,
        TextWriter output,
        CancellationToken cancellationToken);
}

internal sealed class CudaFastDecodeRunner : ICudaFastDecodeRunner
{
    private const int DeviceId = 0;

    private static readonly HashSet<string> SupportedExplicitOptions = new(
        StringComparer.Ordinal)
    {
        "dsp_backend",
        "compat_version",
        CliSpecs.DecodeAt20MspsDestination,
        "inputfreq",
        "length",
        "no_resample",
        "ntsc",
        "overwrite",
        "pal",
        "start",
        "start_fileloc",
        "system",
        "tape_format",
        "tape_speed",
        "threads"
    };

    private readonly Func<TextWriter, CancellationToken, ICudaFastNativeRuntime> _runtimeFactory;

    internal CudaFastDecodeRunner()
    {
        _runtimeFactory = CudaFastNativeRuntime.RequireAvailable;
    }

    internal CudaFastDecodeRunner(Func<ICudaFastNativeRuntime> runtimeFactory)
    {
        ArgumentNullException.ThrowIfNull(runtimeFactory);
        _runtimeFactory = (_, _) => runtimeFactory();
    }

    public TbcFieldSequenceDecodeResult TryDecodeAndWrite(
        ParsedCommand command,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(output);

        IRfSampleLoader? loader = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            CudaFastProfile profile = ValidateCommand(command);
            double sourceSampleRateMhz = ResolveInputSampleRateMhz(command);
            bool decodeAt20Msps = command.Get<bool>(CliSpecs.DecodeAt20MspsDestination);
            double decodeSampleRateMhz = decodeAt20Msps
                ? FrequencyParser.DddMHz / 2.0
                : FrequencyParser.DddMHz;
            uint deviceDecimationFactor = checked((uint)Math.Round(
                sourceSampleRateMhz / decodeSampleRateMhz,
                MidpointRounding.AwayFromZero));
            int nominalFieldSamples = EstimateNominalFieldSampleCount(
                profile,
                sourceSampleRateMhz);
            DecodeRunBounds runBounds = DecodeRunBounds.FromCommand(
                command,
                nominalFieldSamples);
            if (!TryGetInputSampleCount(command.InputFile, out long sourceSampleCount))
            {
                throw new NotSupportedException(
                    $"'{DspBackendParser.CudaFastValue}' cannot determine the RF sample count for '{command.InputFile}'. "
                    + "The first implementation supports native-rate .ldf/.flac and unpacked .s16/.raw/.r16/.u16/.rf/.s8/.r8/.u8 inputs.");
            }

            long sourceStart = runBounds.StartPosition.ResolveForRead();
            if (sourceStart < 0 || sourceStart >= sourceSampleCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(command),
                    $"CUDA-fast start sample {sourceStart} is outside the input's {sourceSampleCount} samples.");
            }

            int? requestedFields = GetExplicitRequestedFieldCount(command, runBounds);
            long availableSamples = sourceSampleCount - sourceStart;
            long decodeSampleCount = ResolveDecodeSampleCount(
                availableSamples,
                requestedFields,
                nominalFieldSamples);
            if (decodeSampleCount <= 0)
            {
                throw new InvalidOperationException(
                    "CUDA-fast requires at least one field of RF samples after the selected start position.");
            }

            ICudaFastNativeRuntime runtime = _runtimeFactory(output, cancellationToken);
            CudaFastRuntimeInfo runtimeInfo = runtime.GetRuntimeInfo(DeviceId);
            string runtimeDiagnostic = FormatRuntimeDiagnostic(runtimeInfo);
            string logPath = command.OutputBase + ".log";
            File.WriteAllText(logPath, string.Empty);
            WriteDiagnostic(output, logPath, runtimeDiagnostic);
            if (command.GetSource("threads") != ParsedOptionSource.Default)
            {
                WriteDiagnostic(
                    output,
                    logPath,
                    "CUDA-fast owns GPU scheduling; --threads does not select CUDA kernel concurrency.");
            }

            loader = CudaFastRfInput.CreateInputLoader(command.InputFile);
            if (loader is CudaFastRfInput.Pcm16InputAdapter containerLoader
                && Path.GetExtension(command.InputFile).ToLowerInvariant()
                    is ".ldf" or ".flac")
            {
                WriteDiagnostic(
                    output,
                    logPath,
                    containerLoader.SeekMode == FfmpegPcm16SeekMode.MappedIndexedRawFlac
                        ? "CUDA-fast RF seek: PyAV-mapped indexed raw FLAC."
                        : "CUDA-fast RF seek: legacy exact container stream.");
            }
            using var callbackContext = new CudaFastRfReadContext(
                loader,
                command.InputFile,
                sourceStart,
                decodeSampleCount,
                cancellationToken);
            WriteDiagnostic(
                output,
                logPath,
                callbackContext.InputSampleFormat == CudaFastInputSampleFormat.Int16
                    ? "CUDA-fast RF input: PCM16 direct upload with GPU FP32 conversion."
                    : "CUDA-fast RF input: managed FP32 upload.");
            if (decodeAt20Msps)
            {
                WriteDiagnostic(
                    output,
                    logPath,
                    deviceDecimationFactor == 2
                        ? "CUDA-fast decode rate: GPU anti-aliased 40-to-20 MSPS."
                        : "CUDA-fast decode rate: native 20 MSPS input.");
            }
            var callbacks = new CudaFastRfCallbacks(callbackContext);
            using var callbackLease = new CudaFastRfCallbackLease(callbacks);
            CudaFastNativeResult nativeResult = runtime.Run(
                new CudaFastNativeRunConfiguration(
                    profile,
                    ResolveTapeSpeed(command.Get<string>("tape_speed")),
                    DeviceId,
                    decodeSampleRateMhz,
                    checked((ulong)decodeSampleCount),
                    requestedFields.HasValue
                        ? checked((uint)requestedFields.Value)
                        : 0U,
                    deviceDecimationFactor,
                    command.OutputBase,
                    command.Get<bool>("overwrite"),
                    callbackContext.InputSampleFormat,
                    CudaFastRfCallbacks.Read,
                    CudaFastRfCallbacks.Cancel,
                    callbackLease.UserData));
            callbackContext.ThrowIfFailed();
            cancellationToken.ThrowIfCancellationRequested();

            CudaFastOutputSummary summary = FinalizeOutputs(
                command.OutputBase,
                sourceStart,
                requestedFields,
                nativeResult,
                checked((int)deviceDecimationFactor));
            string message = string.Create(
                CultureInfo.InvariantCulture,
                $"CUDA-fast wrote {summary.WrittenFields} TBC fields in {nativeResult.ElapsedSeconds:F3} seconds.");
            return new TbcFieldSequenceDecodeResult(
                Success: true,
                Message: message,
                Paths: summary.Paths,
                Fields: [],
                WrittenFieldCount: summary.WrittenFields);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException
            or CudaFastBackendUnavailableException
            or InvalidOperationException
            or IOException
            or JsonException
            or NotSupportedException
            or OverflowException
            or UnauthorizedAccessException)
        {
            return new TbcFieldSequenceDecodeResult(
                Success: false,
                Message: ex.Message,
                Paths: null,
                Fields: []);
        }
        finally
        {
            (loader as IDisposable)?.Dispose();
        }
    }

    internal static string FormatRuntimeDiagnostic(CudaFastRuntimeInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        double gibibytes = info.TotalVramBytes / (1024.0 * 1024.0 * 1024.0);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"CUDA-fast full DSP backend: {info.DeviceName} (compute {info.ComputeMajor}.{info.ComputeMinor}, {gibibytes:F1} GiB VRAM, bridge-abi=0x{info.AbiVersion:X8})");
    }

    internal static bool IsCurrentVhsCommand(ParsedCommand command)
        => command.Spec == CliSpecs.Vhs
            && UpstreamBehaviorProfileParser.Parse(command.Get<string>("compat_version")) == UpstreamBehaviorProfile.Current;

    internal static CudaFastProfile ValidateCommand(ParsedCommand command)
    {
        if (IsCurrentVhsCommand(command))
        {
            throw new NotSupportedException("CUDA-fast VHS --compat-version current requires the managed Current file decode path.");
        }

        return ValidateSupportedVhsCommand(command);
    }

    internal static void ValidateCurrentCommand(ParsedCommand command)
    {
        if (!IsCurrentVhsCommand(command))
        {
            throw new ArgumentException("The CUDA VHS FFT route requires --compat-version current.", nameof(command));
        }

        if (command.Get<bool>("preview_server"))
        {
            throw new NotSupportedException("CUDA-fast VHS Current supports file decode only.");
        }

        _ = ResolveProfile(VideoSystemSelector.Select(command));
        string tapeFormat = command.Get<string>("tape_format").ToUpperInvariant();
        if (tapeFormat is not ("VHS" or "SVHS"))
        {
            throw new NotSupportedException("CUDA-fast Current file decode supports VHS and S-VHS tape formats.");
        }

        double inputRate = DecodeSessionFactory.SelectCommonSampleFrequencyMHz(command);
        if (!(Math.Abs(inputRate - FrequencyParser.DddMHz) <= 0.0000005
            || Math.Abs(inputRate - (FrequencyParser.DddMHz / 2.0)) <= 0.0000005))
        {
            throw new NotSupportedException("CUDA-fast Current file decode supports 20 or 40 MSPS RF input.");
        }

        if (command.Get<bool>(CliSpecs.DecodeAt20MspsDestination))
        {
            DecodeSessionFactory.ValidateTwentyMspsVhsMode(command, inputRate, DspBackend.CudaFast);
        }
    }

    private static CudaFastProfile ValidateSupportedVhsCommand(ParsedCommand command)
    {
        if (command.Spec != CliSpecs.Vhs)
        {
            throw new NotSupportedException(
                $"'{DspBackendParser.CudaFastValue}' currently supports only the vhs command.");
        }

        foreach ((string destination, ParsedOptionSource source) in command.OptionSources)
        {
            if (source != ParsedOptionSource.Default
                && !SupportedExplicitOptions.Contains(destination))
            {
                OptionSpec? option = command.Spec.Options.FirstOrDefault(
                    candidate => candidate.Destination == destination);
                string displayName = option?.DisplayName ?? destination;
                throw new NotSupportedException(
                    $"'{DspBackendParser.CudaFastValue}' does not implement the explicit {displayName} option; it was not ignored and no CPU fallback was performed.");
            }
        }

        if (!string.Equals(
                command.Get<string>("tape_format"),
                "VHS",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"'{DspBackendParser.CudaFastValue}' currently implements VHS only; tape format '{command.Get<string>("tape_format")}' was not decoded with another profile.");
        }

        CudaFastProfile profile = ResolveProfile(VideoSystemSelector.Select(command));
        _ = ResolveTapeSpeed(command.Get<string>("tape_speed"));

        double inputSampleRateMhz = ResolveInputSampleRateMhz(command);
        bool decodeAt20Msps = command.Get<bool>(CliSpecs.DecodeAt20MspsDestination);
        bool supportedInputRate = Math.Abs(inputSampleRateMhz - 40.0) <= 0.0000005
            || decodeAt20Msps
                && Math.Abs(inputSampleRateMhz - 20.0) <= 0.0000005;
        if (!supportedInputRate)
        {
            throw new NotSupportedException(
                decodeAt20Msps
                    ? $"'{DspBackendParser.CudaFastValue}' --decode-at-20msps accepts 40 or native 20 MSPS input only; selected input rate was {inputSampleRateMhz:R} MSPS."
                    : $"'{DspBackendParser.CudaFastValue}' currently accepts native-rate 40 MSPS input only; selected input rate was {inputSampleRateMhz:R} MSPS.");
        }

        return profile;
    }

    internal static bool TryGetInputSampleCount(string path, out long sampleCount)
        => RfInputFile.TryGetCudaPhysicalSampleCount(path, out sampleCount);

    internal static long ResolveDecodeSampleCount(
        long availableSamples,
        int? requestedFields,
        int nominalFieldSamples)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(availableSamples);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(nominalFieldSamples);
        // The native pipeline stops after MaximumOutputFields valid fields.
        // Keep the remaining source visible so it can scan past leader/noise
        // instead of fabricating nominal fields to satisfy a short --length.
        return availableSamples;
    }

    internal static CudaFastOutputSummary FinalizeOutputs(
        string outputBase,
        long sourceStart,
        int? requestedFields,
        CudaFastNativeResult nativeResult,
        int sourceSamplesPerDecodeSample = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputBase);
        if (sourceSamplesPerDecodeSample <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceSamplesPerDecodeSample));
        }
        string lumaPath = outputBase + ".tbc";
        string chromaPath = outputBase + "_chroma.tbc";
        string jsonPath = outputBase + ".tbc.json";
        JsonObject root = JsonNode.Parse(File.ReadAllText(jsonPath))?.AsObject()
            ?? throw new JsonException("CUDA-fast metadata root was not an object.");
        JsonObject videoParameters = root["videoParameters"]?.AsObject()
            ?? throw new JsonException("CUDA-fast metadata omitted videoParameters.");
        JsonArray fields = root["fields"]?.AsArray()
            ?? throw new JsonException("CUDA-fast metadata omitted fields.");

        if (videoParameters["fieldWidth"] is not JsonValue fieldWidthNode
            || !fieldWidthNode.TryGetValue(out int metadataFieldWidth)
            || videoParameters["fieldHeight"] is not JsonValue fieldHeightNode
            || !fieldHeightNode.TryGetValue(out int metadataFieldHeight))
        {
            throw new JsonException(
                "CUDA-fast metadata omitted integer fieldWidth or fieldHeight values.");
        }
        if (metadataFieldWidth <= 0
            || metadataFieldHeight <= 0
            || nativeResult.OutputLineLength != checked((uint)metadataFieldWidth)
            || nativeResult.OutputFieldLines != checked((uint)metadataFieldHeight))
        {
            throw new InvalidOperationException(
                $"CUDA-fast native geometry {nativeResult.OutputLineLength}x{nativeResult.OutputFieldLines} did not match metadata geometry {metadataFieldWidth}x{metadataFieldHeight}.");
        }
        if (videoParameters["numberOfSequentialFields"] is not JsonValue fieldCountNode
            || !fieldCountNode.TryGetValue(out int metadataFieldCount)
            || metadataFieldCount != fields.Count)
        {
            throw new InvalidOperationException(
                "CUDA-fast metadata field count did not match its fields array.");
        }
        if (nativeResult.FieldsWritten > int.MaxValue
            || checked((int)nativeResult.FieldsWritten) != fields.Count)
        {
            throw new InvalidOperationException(
                $"CUDA-fast native field count {nativeResult.FieldsWritten} did not match metadata field count {fields.Count}.");
        }

        int writtenFields = fields.Count;
        if (requestedFields.HasValue)
        {
            writtenFields = Math.Min(writtenFields, requestedFields.Value);
        }

        if (writtenFields <= 0)
        {
            throw new InvalidOperationException(
                "CUDA-fast did not find a complete field in the selected RF range.");
        }

        while (fields.Count > writtenFields)
        {
            fields.RemoveAt(fields.Count - 1);
        }

        for (int index = 0; index < fields.Count; index++)
        {
            JsonObject field = fields[index]?.AsObject()
                ?? throw new JsonException($"CUDA-fast metadata field {index} was not an object.");
            field["seqNo"] = index + 1;
            if (field["fileLoc"] is not JsonValue fileLocation
                || !fileLocation.TryGetValue(out long relativeFileLocation))
            {
                throw new JsonException(
                    $"CUDA-fast metadata field {index} omitted an integer fileLoc.");
            }

            field["fileLoc"] = checked(
                sourceStart
                + checked(relativeFileLocation * sourceSamplesPerDecodeSample));
        }

        videoParameters["numberOfSequentialFields"] = writtenFields;
        videoParameters["dspBackend"] = DspBackendParser.CudaFastValue;

        long bytesPerField = checked(
            (long)nativeResult.OutputLineLength
            * nativeResult.OutputFieldLines
            * sizeof(ushort));
        long retainedBytes = checked(bytesPerField * writtenFields);
        TruncateOutput(lumaPath, retainedBytes);
        TruncateOutput(chromaPath, retainedBytes);
        WriteJsonAtomically(jsonPath, root);

        return new CudaFastOutputSummary(
            writtenFields,
            new TbcOutputPaths(lumaPath, jsonPath, chromaPath));
    }

    private static int? GetExplicitRequestedFieldCount(
        ParsedCommand command,
        DecodeRunBounds runBounds)
    {
        if (command.GetSource("length") == ParsedOptionSource.Default)
        {
            return null;
        }

        BigInteger fields = runBounds.RequestedFieldCount;
        if (fields <= BigInteger.Zero)
        {
            throw new NotSupportedException(
                $"'{DspBackendParser.CudaFastValue}' does not yet emit an empty output for --length 0.");
        }

        if (fields > int.MaxValue)
        {
            throw new NotSupportedException(
                $"'{DspBackendParser.CudaFastValue}' explicit field count exceeds {int.MaxValue}.");
        }

        return (int)fields;
    }

    private static double ResolveInputSampleRateMhz(ParsedCommand command)
    {
        if (!command.Values.TryGetValue("inputfreq", out object? value)
            || value is null)
        {
            return FrequencyParser.DddMHz;
        }

        return Convert.ToDouble(value, CultureInfo.InvariantCulture);
    }

    private static int EstimateNominalFieldSampleCount(
        CudaFastProfile profile,
        double sourceSampleRateMhz)
    {
        double framesPerSecond = profile switch
        {
            CudaFastProfile.Pal => 25.0,
            CudaFastProfile.Ntsc => 30_000.0 / 1_001.0,
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        };
        return checked((int)(
            (sourceSampleRateMhz * 1_000_000.0) / (framesPerSecond * 2.0)) + 1);
    }

    private static void WriteDiagnostic(
        TextWriter output,
        string logPath,
        string message)
    {
        output.WriteLine(message);
        DecodeSessionLogWriter.Append(logPath, "INFO", message);
    }

    internal static CudaFastProfile ResolveProfile(string system)
    {
        return FormatCatalog.NormalizeSystem(system) switch
        {
            "NTSC" => CudaFastProfile.Ntsc,
            "PAL" => CudaFastProfile.Pal,
            string unsupported => throw new NotSupportedException(
                $"'{DspBackendParser.CudaFastValue}' currently implements NTSC and PAL VHS only; system '{unsupported}' was not approximated.")
        };
    }

    internal static CudaFastTapeSpeed ResolveTapeSpeed(string tapeSpeed)
    {
        return FormatCatalog.NormalizeTapeSpeedName(tapeSpeed) switch
        {
            "sp" => CudaFastTapeSpeed.Sp,
            "lp" => CudaFastTapeSpeed.Lp,
            "ep" => CudaFastTapeSpeed.Ep,
            string unsupported => throw new NotSupportedException(
                $"'{DspBackendParser.CudaFastValue}' does not implement VHS tape speed '{unsupported}'.")
        };
    }

    private static void TruncateOutput(string path, long length)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Write,
            FileShare.ReadWrite);
        if (stream.Length < length)
        {
            throw new InvalidOperationException(
                $"CUDA-fast output '{path}' was shorter than its metadata contract ({stream.Length} < {length} bytes).");
        }

        stream.SetLength(length);
    }

    private static void WriteJsonAtomically(string path, JsonObject root)
    {
        string temporaryPath = path + ".cuda-fast.tmp";
        try
        {
            File.WriteAllText(
                temporaryPath,
                root.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
                    + Environment.NewLine);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    internal sealed record CudaFastOutputSummary(
        int WrittenFields,
        TbcOutputPaths Paths);
}
