using System.Runtime.InteropServices;

namespace VHSDecode.Core.Dsp.CudaFast;

internal enum CudaFastProfile : uint
{
    Ntsc = 0,
    Pal = 1,
    PalM = 2
}

internal enum CudaFastTapeSpeed : uint
{
    Sp = 0,
    Lp = 1,
    Ep = 2
}

internal enum CudaFastInputSampleFormat : uint
{
    Float32 = 0,
    Int16 = 1
}

internal sealed record CudaFastRuntimeInfo(
    uint AbiVersion,
    int DeviceId,
    int ComputeMajor,
    int ComputeMinor,
    int MultiprocessorCount,
    ulong TotalVramBytes,
    ulong FreeVramBytes,
    string DeviceName);

internal sealed record CudaFastNativeResult(
    uint FieldsWritten,
    uint OutputLineLength,
    uint OutputFieldLines,
    double ElapsedSeconds);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate nuint CudaFastReadCallback(
    nint userData,
    nint destination,
    ulong sampleOffset,
    nuint sampleCount);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int CudaFastCancelCallback(nint userData);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int CudaFastBitstreamCallback(
    nint userData,
    nint data,
    nuint byteCount);

internal sealed record CudaFastNativeRunConfiguration(
    CudaFastProfile Profile,
    CudaFastTapeSpeed TapeSpeed,
    int DeviceId,
    double SampleRateMhz,
    ulong TotalSamples,
    uint MaximumOutputFields,
    uint DeviceDecimationFactor,
    string OutputBase,
    bool Overwrite,
    CudaFastInputSampleFormat InputSampleFormat,
    CudaFastReadCallback ReadCallback,
    CudaFastCancelCallback CancelCallback,
    nint UserData);

internal interface ICudaFastNativeRuntime
{
    CudaFastRuntimeInfo GetRuntimeInfo(int deviceId = 0);

    CudaFastNativeResult Run(CudaFastNativeRunConfiguration configuration);
}

internal sealed record CudaFastPreviewNativeConfiguration(
    CudaFastProfile Profile,
    CudaFastTapeSpeed TapeSpeed,
    int DeviceId,
    double SourceSampleRateMhz,
    double DecodeSampleRateMhz,
    uint OutputWidth,
    uint OutputHeight,
    uint FrameRateNumerator,
    uint FrameRateDenominator,
    uint ConstantQp,
    uint GopLength);

internal sealed record CudaFastPreviewWindowConfiguration(
    CudaFastInputSampleFormat InputSampleFormat,
    ulong TotalSourceSamples,
    ulong TargetSourceSample,
    uint RequestedOutputFrames,
    CudaFastReadCallback ReadCallback,
    CudaFastCancelCallback CancelCallback,
    CudaFastBitstreamCallback BitstreamCallback,
    nint UserData);

internal sealed record CudaFastPreviewNativeResult(
    uint FramesEncoded,
    uint FieldsScanned,
    ulong EncodedBytes,
    double ElapsedSeconds);

internal interface ICudaFastPreviewNativeSession : IDisposable
{
    CudaFastPreviewNativeResult DecodeWindow(
        CudaFastPreviewWindowConfiguration configuration);
}

internal interface ICudaFastPreviewNativeRuntime
{
    CudaFastRuntimeInfo GetRuntimeInfo(int deviceId = 0);

    ICudaFastPreviewNativeSession CreatePreview(
        CudaFastPreviewNativeConfiguration configuration);
}

internal sealed class CudaFastBackendUnavailableException : NotSupportedException
{
    internal CudaFastBackendUnavailableException(string message, Exception? innerException = null)
        : base(
            $"The explicit '{DspBackendParser.CudaFastValue}' DSP backend is unavailable: {message}",
            innerException)
    {
    }
}
