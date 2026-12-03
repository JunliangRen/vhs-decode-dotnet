using System.Runtime.InteropServices;

namespace VHSDecode.Core.Dsp.CudaFast;

internal sealed partial class CudaFastNativeRuntime
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint GetAbiVersionDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetRuntimeInfoDelegate(int deviceId, ref NativeRuntimeInfo info);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RunDelegate(
        ref NativeConfiguration configuration,
        ref NativeResult result);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PreviewCreateDelegate(
        ref NativePreviewConfiguration configuration,
        out nint context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PreviewDecodeWindowDelegate(
        nint context,
        ref NativePreviewWindow window,
        ref NativePreviewResult result);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PreviewDestroyDelegate(nint context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint GetLastErrorDelegate();

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct NativeRuntimeInfo
    {
        public uint StructSize;
        public uint AbiVersion;
        public int DeviceId;
        public int ComputeMajor;
        public int ComputeMinor;
        public int MultiprocessorCount;
        public ulong TotalVramBytes;
        public ulong FreeVramBytes;
        public fixed byte DeviceName[DeviceNameCapacity];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeConfiguration
    {
        public uint StructSize;
        public uint Profile;
        public uint TapeSpeed;
        public int DeviceId;
        public double SampleRateMhz;
        public ulong TotalSamples;
        public nint OutputBaseUtf8;
        public int Overwrite;
        public uint InputSampleFormat;
        public uint MaximumOutputFields;
        public uint DeviceDecimationFactor;
        public nint ReadCallback;
        public nint CancelCallback;
        public nint UserData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeResult
    {
        public uint StructSize;
        public uint FieldsWritten;
        public uint OutputLineLength;
        public uint OutputFieldLines;
        public double ElapsedSeconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePreviewConfiguration
    {
        public uint StructSize;
        public uint Profile;
        public uint TapeSpeed;
        public int DeviceId;
        public double SourceSampleRateMhz;
        public double DecodeSampleRateMhz;
        public uint OutputWidth;
        public uint OutputHeight;
        public uint FrameRateNumerator;
        public uint FrameRateDenominator;
        public uint ConstantQp;
        public uint GopLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePreviewWindow
    {
        public uint StructSize;
        public uint InputSampleFormat;
        public ulong TotalSourceSamples;
        public ulong TargetSourceSample;
        public uint RequestedOutputFrames;
        public uint Reserved;
        public nint ReadCallback;
        public nint CancelCallback;
        public nint BitstreamCallback;
        public nint UserData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePreviewResult
    {
        public uint StructSize;
        public uint FramesEncoded;
        public uint FieldsScanned;
        public uint Reserved;
        public ulong EncodedBytes;
        public double ElapsedSeconds;
    }
}
