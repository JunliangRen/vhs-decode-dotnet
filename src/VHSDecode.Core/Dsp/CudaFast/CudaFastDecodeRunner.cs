using System.Globalization;
using System.Text.Json;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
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
            CudaFastFileRunPlan plan = CudaFastFileRunPlan.Create(command);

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
                plan.SourceStart,
                plan.AvailableSourceSamples,
                cancellationToken);
            WriteDiagnostic(
                output,
                logPath,
                callbackContext.InputSampleFormat == CudaFastInputSampleFormat.Int16
                    ? "CUDA-fast RF input: PCM16 direct upload with GPU FP32 conversion."
                    : "CUDA-fast RF input: managed FP32 upload.");
            if (plan.DecodeAt20Msps)
            {
                WriteDiagnostic(
                    output,
                    logPath,
                    plan.DeviceDecimationFactor == 2
                        ? "CUDA-fast decode rate: GPU anti-aliased 40-to-20 MSPS."
                        : "CUDA-fast decode rate: native 20 MSPS input.");
            }
            var callbacks = new CudaFastRfCallbacks(callbackContext);
            using var callbackLease = new CudaFastRfCallbackLease(callbacks);
            CudaFastNativeResult nativeResult = runtime.Run(
                new CudaFastNativeRunConfiguration(
                    plan.Profile,
                    plan.TapeSpeed,
                    DeviceId,
                    plan.DecodeSampleRateMhz,
                    checked((ulong)plan.AvailableSourceSamples),
                    checked((uint)plan.RequestedFields.GetValueOrDefault()),
                    plan.DeviceDecimationFactor,
                    command.OutputBase,
                    command.Get<bool>("overwrite"),
                    callbackContext.InputSampleFormat,
                    CudaFastRfCallbacks.Read,
                    CudaFastRfCallbacks.Cancel,
                    callbackLease.UserData));
            callbackContext.ThrowIfFailed();
            cancellationToken.ThrowIfCancellationRequested();

            CudaFastFileOutput.Summary summary = CudaFastFileOutput.Complete(
                command.OutputBase,
                plan.SourceStart,
                plan.RequestedFields,
                nativeResult,
                checked((int)plan.DeviceDecimationFactor));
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

    internal static bool TryGetInputSampleCount(string path, out long sampleCount)
        => RfInputFile.TryGetCudaPhysicalSampleCount(path, out sampleCount);

    private static void WriteDiagnostic(
        TextWriter output,
        string logPath,
        string message)
    {
        output.WriteLine(message);
        DecodeSessionLogWriter.Append(logPath, "INFO", message);
    }
}
