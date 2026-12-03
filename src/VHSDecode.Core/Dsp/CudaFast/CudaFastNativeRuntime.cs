using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using VHSDecode.Core.Decode;

namespace VHSDecode.Core.Dsp.CudaFast;

internal sealed partial class CudaFastNativeRuntime : ICudaFastNativeRuntime, ICudaFastPreviewNativeRuntime
{
    internal const uint AbiVersion = 0x00060000;
    internal const string NativeLibraryName = "vhsdecode_cuda_fast.dll";
    private const int StatusOk = 0;
    private const int StatusCudaUnavailable = -20002;
    private const int StatusCancelled = -20006;
    private const int DeviceNameCapacity = 128;
    private readonly nint _libraryHandle;
    private readonly nint _cuFftHandle;
    private readonly GetAbiVersionDelegate _getAbiVersion;
    private readonly GetRuntimeInfoDelegate _getRuntimeInfo;
    private readonly RunDelegate _run;
    private readonly PreviewCreateDelegate _previewCreate;
    private readonly PreviewDecodeWindowDelegate _previewDecodeWindow;
    private readonly PreviewDestroyDelegate _previewDestroy;
    private readonly GetLastErrorDelegate _getLastError;

    internal CudaFastNativeRuntime(nint libraryHandle, nint cuFftHandle)
    {
        _libraryHandle = libraryHandle;
        _cuFftHandle = cuFftHandle;
        _getAbiVersion = GetExport<GetAbiVersionDelegate>(
            libraryHandle,
            "vhsdecode_cuda_fast_get_abi_version");
        _getRuntimeInfo = GetExport<GetRuntimeInfoDelegate>(
            libraryHandle,
            "vhsdecode_cuda_fast_get_runtime_info");
        _run = GetExport<RunDelegate>(libraryHandle, "vhsdecode_cuda_fast_run");
        _previewCreate = GetExport<PreviewCreateDelegate>(
            libraryHandle,
            "vhsdecode_cuda_fast_preview_create");
        _previewDecodeWindow = GetExport<PreviewDecodeWindowDelegate>(
            libraryHandle,
            "vhsdecode_cuda_fast_preview_decode_window");
        _previewDestroy = GetExport<PreviewDestroyDelegate>(
            libraryHandle,
            "vhsdecode_cuda_fast_preview_destroy");
        _getLastError = GetExport<GetLastErrorDelegate>(
            libraryHandle,
            "vhsdecode_cuda_fast_get_last_error");

        uint abiVersion = _getAbiVersion();
        if (abiVersion != AbiVersion)
        {
            throw new CudaFastBackendUnavailableException(
                $"native bridge ABI 0x{abiVersion:X8} does not match managed ABI 0x{AbiVersion:X8}.");
        }
    }

    internal static ICudaFastNativeRuntime RequireAvailable()
        => CudaFastRuntimeLoader.RequireAvailable(
            TextWriter.Null,
            CancellationToken.None,
            allowDownload: false);

    internal static ICudaFastNativeRuntime RequireAvailable(
        TextWriter output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        return CudaFastRuntimeLoader.RequireAvailable(output, cancellationToken, allowDownload: true);
    }

    internal static ILaserDiscCudaEfm CreateLaserDiscEfm(
        Complex[] filter, TextWriter output, CancellationToken cancellationToken)
    {
        CudaFastNativeRuntime runtime = CudaFastRuntimeLoader.RequireAvailable(output, cancellationToken, allowDownload: true);
        return LaserDiscCudaEfm.Create(runtime._libraryHandle, filter, runtime.GetRuntimeInfo(), cancellationToken);
    }

    internal static ILaserDiscCudaVideo CreateLaserDiscVideo(
        DecodeFilterSet filters, TextWriter output, CancellationToken cancellationToken)
    {
        CudaFastNativeRuntime runtime = CudaFastRuntimeLoader.RequireAvailable(output, cancellationToken, allowDownload: true);
        return LaserDiscCudaVideo.Create(runtime._libraryHandle, filters, cancellationToken);
    }

    internal static IVhsCudaRealFft CreateVhsRealFft(
        int length, TextWriter output, CancellationToken cancellationToken)
    {
        CudaFastNativeRuntime runtime = CudaFastRuntimeLoader.RequireAvailable(output, cancellationToken, allowDownload: true);
        _ = runtime.GetRuntimeInfo();
        return VhsCudaRealFft.Create(runtime._libraryHandle, length, cancellationToken);
    }

    internal static ICudaFastPreviewNativeRuntime RequirePreviewAvailable(
        TextWriter output,
        CancellationToken cancellationToken)
        => CudaFastRuntimeLoader.RequireAvailable(
            output,
            cancellationToken,
            allowDownload: true);

    internal static unsafe int RuntimeInfoStructureSize => sizeof(NativeRuntimeInfo);

    internal static unsafe int ConfigurationStructureSize => sizeof(NativeConfiguration);

    internal static unsafe int ResultStructureSize => sizeof(NativeResult);

    internal static unsafe int PreviewConfigurationStructureSize
        => sizeof(NativePreviewConfiguration);

    internal static unsafe int PreviewWindowStructureSize
        => sizeof(NativePreviewWindow);

    internal static unsafe int PreviewResultStructureSize
        => sizeof(NativePreviewResult);

    public unsafe CudaFastRuntimeInfo GetRuntimeInfo(int deviceId = 0)
    {
        var nativeInfo = new NativeRuntimeInfo
        {
            StructSize = checked((uint)sizeof(NativeRuntimeInfo))
        };
        int status = _getRuntimeInfo(deviceId, ref nativeInfo);
        ThrowForStatus(status, "CUDA device probe");

        byte* name = nativeInfo.DeviceName;
        int length = 0;
        while (length < DeviceNameCapacity && name[length] != 0)
        {
            length++;
        }
        string deviceName = Encoding.UTF8.GetString(name, length);

        return new CudaFastRuntimeInfo(
            nativeInfo.AbiVersion,
            nativeInfo.DeviceId,
            nativeInfo.ComputeMajor,
            nativeInfo.ComputeMinor,
            nativeInfo.MultiprocessorCount,
            nativeInfo.TotalVramBytes,
            nativeInfo.FreeVramBytes,
            deviceName);
    }

    public unsafe CudaFastNativeResult Run(CudaFastNativeRunConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration.OutputBase);
        ArgumentNullException.ThrowIfNull(configuration.ReadCallback);
        ArgumentNullException.ThrowIfNull(configuration.CancelCallback);

        nint outputBaseUtf8 = Marshal.StringToCoTaskMemUTF8(configuration.OutputBase);
        try
        {
            var nativeConfiguration = new NativeConfiguration
            {
                StructSize = checked((uint)sizeof(NativeConfiguration)),
                Profile = (uint)configuration.Profile,
                TapeSpeed = (uint)configuration.TapeSpeed,
                DeviceId = configuration.DeviceId,
                SampleRateMhz = configuration.SampleRateMhz,
                TotalSamples = configuration.TotalSamples,
                OutputBaseUtf8 = outputBaseUtf8,
                Overwrite = configuration.Overwrite ? 1 : 0,
                InputSampleFormat = (uint)configuration.InputSampleFormat,
                MaximumOutputFields = configuration.MaximumOutputFields,
                DeviceDecimationFactor = configuration.DeviceDecimationFactor,
                ReadCallback = Marshal.GetFunctionPointerForDelegate(configuration.ReadCallback),
                CancelCallback = Marshal.GetFunctionPointerForDelegate(configuration.CancelCallback),
                UserData = configuration.UserData
            };
            var nativeResult = new NativeResult
            {
                StructSize = checked((uint)sizeof(NativeResult))
            };

            int status = _run(ref nativeConfiguration, ref nativeResult);
            GC.KeepAlive(configuration.ReadCallback);
            GC.KeepAlive(configuration.CancelCallback);
            ThrowForStatus(status, "full CUDA signal decode");
            return new CudaFastNativeResult(
                nativeResult.FieldsWritten,
                nativeResult.OutputLineLength,
                nativeResult.OutputFieldLines,
                nativeResult.ElapsedSeconds);
        }
        finally
        {
            Marshal.FreeCoTaskMem(outputBaseUtf8);
        }
    }

    public unsafe ICudaFastPreviewNativeSession CreatePreview(
        CudaFastPreviewNativeConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var nativeConfiguration = new NativePreviewConfiguration
        {
            StructSize = checked((uint)sizeof(NativePreviewConfiguration)),
            Profile = (uint)configuration.Profile,
            TapeSpeed = (uint)configuration.TapeSpeed,
            DeviceId = configuration.DeviceId,
            SourceSampleRateMhz = configuration.SourceSampleRateMhz,
            DecodeSampleRateMhz = configuration.DecodeSampleRateMhz,
            OutputWidth = configuration.OutputWidth,
            OutputHeight = configuration.OutputHeight,
            FrameRateNumerator = configuration.FrameRateNumerator,
            FrameRateDenominator = configuration.FrameRateDenominator,
            ConstantQp = configuration.ConstantQp,
            GopLength = configuration.GopLength
        };
        int status = _previewCreate(ref nativeConfiguration, out nint context);
        ThrowForStatus(status, "preview initialization");
        if (context == 0)
        {
            throw new InvalidOperationException(
                "CUDA-fast preview initialization returned a null native context.");
        }

        return new NativePreviewSession(this, context);
    }

    private void ThrowForStatus(int status, string operation)
    {
        if (status == StatusOk)
        {
            return;
        }

        string detail = Marshal.PtrToStringUTF8(_getLastError())
            ?? $"native status {status}";
        if (status == StatusCancelled)
        {
            throw new OperationCanceledException(detail);
        }

        if (status == StatusCudaUnavailable)
        {
            throw new CudaFastBackendUnavailableException(detail);
        }

        throw new InvalidOperationException(
            $"CUDA-fast {operation} failed (native status {status}): {detail}");
    }

    private static TDelegate GetExport<TDelegate>(nint libraryHandle, string name)
        where TDelegate : Delegate
        => Marshal.GetDelegateForFunctionPointer<TDelegate>(
            NativeLibrary.GetExport(libraryHandle, name));

    internal string CuFftPath { get; init; } = string.Empty;

    internal int CuFftVersion { get; init; }

    private sealed class NativePreviewSession(
        CudaFastNativeRuntime runtime,
        nint context) : ICudaFastPreviewNativeSession
    {
        private readonly CudaFastNativeRuntime _runtime = runtime;
        private nint _context = context;

        public unsafe CudaFastPreviewNativeResult DecodeWindow(
            CudaFastPreviewWindowConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentNullException.ThrowIfNull(configuration.ReadCallback);
            ArgumentNullException.ThrowIfNull(configuration.CancelCallback);
            ArgumentNullException.ThrowIfNull(configuration.BitstreamCallback);
            nint current = Volatile.Read(ref _context);
            ObjectDisposedException.ThrowIf(current == 0, this);
            var nativeWindow = new NativePreviewWindow
            {
                StructSize = checked((uint)sizeof(NativePreviewWindow)),
                InputSampleFormat = (uint)configuration.InputSampleFormat,
                TotalSourceSamples = configuration.TotalSourceSamples,
                TargetSourceSample = configuration.TargetSourceSample,
                RequestedOutputFrames = configuration.RequestedOutputFrames,
                ReadCallback = Marshal.GetFunctionPointerForDelegate(configuration.ReadCallback),
                CancelCallback = Marshal.GetFunctionPointerForDelegate(configuration.CancelCallback),
                BitstreamCallback = Marshal.GetFunctionPointerForDelegate(configuration.BitstreamCallback),
                UserData = configuration.UserData
            };
            var nativeResult = new NativePreviewResult
            {
                StructSize = checked((uint)sizeof(NativePreviewResult))
            };
            int status = _runtime._previewDecodeWindow(
                current,
                ref nativeWindow,
                ref nativeResult);
            GC.KeepAlive(configuration.ReadCallback);
            GC.KeepAlive(configuration.CancelCallback);
            GC.KeepAlive(configuration.BitstreamCallback);
            _runtime.ThrowForStatus(status, "preview window decode");
            return new CudaFastPreviewNativeResult(
                nativeResult.FramesEncoded,
                nativeResult.FieldsScanned,
                nativeResult.EncodedBytes,
                nativeResult.ElapsedSeconds);
        }

        public void Dispose()
        {
            nint current = Interlocked.Exchange(ref _context, 0);
            if (current != 0)
            {
                _runtime._previewDestroy(current);
            }
        }
    }
}
