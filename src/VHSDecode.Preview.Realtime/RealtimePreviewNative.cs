using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VHSDecode.Preview;

internal static class RealtimePreviewNative
{
    private const string LibraryName = "vhsdecode_realtime_preview";

    internal static string? LibraryFileName => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 or Architecture.Arm64 when OperatingSystem.IsLinux()
            && !RuntimeInformation.RuntimeIdentifier.StartsWith("linux-musl-", StringComparison.Ordinal)
            => "libvhsdecode_realtime_preview.so",
        Architecture.X64 or Architecture.Arm64 when OperatingSystem.IsWindows() => "vhsdecode_realtime_preview.dll",
        Architecture.X64 or Architecture.Arm64 when OperatingSystem.IsMacOSVersionAtLeast(15)
            => "libvhsdecode_realtime_preview.dylib",
        _ => null
    };

    internal static NativeDecoder Open(RealtimePreviewSessionPlan plan)
    {
        RealtimePreviewOptions options = plan.Options;
        NativeDecoder decoder;
        try
        {
            if (options.AudioTrack == PreviewAudioTrack.LaserDiscDts && NativeHasDts() == 0)
                throw new NotSupportedException("LaserDisc DTS requires a native preview built with FFmpeg DCA support (-FfmpegPrefix).");
            int pal = options.Standard == PreviewVideoStandard.Pal ? 1 : 0;
            int full = options.Region == PreviewRegion.FullRaster ? 1 : 0;
            uint inputRate = (uint)options.InputSampleRateHz;
            decoder = plan.IsCvbs
                ? NativeOpenCvbs(pal, full, inputRate, options.Cvbs50Ohms ? 1 : 0)
                : NativeOpen((int)plan.NativeSource, pal, full, inputRate, (int)options.AudioTrack);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new NotSupportedException(
                "Realtime preview requires an up-to-date native library. Build it with tools/build-realtime-preview-native.ps1.", ex);
        }

        try
        {
            if (decoder.IsInvalid || (options.DecodeThreads > 1 && NativeSetThreads(decoder, options.DecodeThreads) != 1))
                throw new InvalidOperationException("Could not initialize the Realtime preview decoder.");
            if (options.IncludeSignalScopes && NativeEnableScope(decoder) != 1)
                throw new InvalidOperationException("Could not allocate the signal scope buffer.");
            // Check the lock API before the first block can invoke a host callback.
            try { _ = NativeLockFlags(decoder); }
            catch (EntryPointNotFoundException ex)
            {
                throw new NotSupportedException("The native Realtime preview library does not support receiver lock status.", ex);
            }
            return decoder;
        }
        catch
        {
            decoder.Dispose();
            throw;
        }
    }

    internal sealed class NativeDecoder : SafeHandleZeroOrMinusOneIsInvalid
    {
        public NativeDecoder() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle()
        {
            NativeClose(handle);
            return true;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void NativeFieldCallback(nint context, nint rgba, int width, int rows, int parity,
        ulong start, int activeX, int activeY, int activeWidth, int activeHeight);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void NativeAudioCallback(nint context, nint samples, nuint frames, ulong end, int locked);

    [DllImport(LibraryName, EntryPoint = "realtime_lock_flags", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int NativeLockFlags(NativeDecoder decoder);

    [DllImport(LibraryName, EntryPoint = "realtime_has_dts", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NativeHasDts();

    [DllImport(LibraryName, EntryPoint = "realtime_open_cvbs", CallingConvention = CallingConvention.Cdecl)]
    private static extern NativeDecoder NativeOpenCvbs(int pal, int full, uint rate, int restore);

    [DllImport(LibraryName, EntryPoint = "realtime_enable_signal", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NativeEnableScope(NativeDecoder decoder);

    [DllImport(LibraryName, EntryPoint = "realtime_signal", CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint NativeScope(NativeDecoder decoder);

    [DllImport(LibraryName, EntryPoint = "realtime_open_v9", CallingConvention = CallingConvention.Cdecl)]
    private static extern NativeDecoder NativeOpen(int source, int pal, int full, uint inputRate, int audioTrack);

    [DllImport(LibraryName, EntryPoint = "realtime_set_threads", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NativeSetThreads(NativeDecoder handle, int threads);

    [DllImport(LibraryName, EntryPoint = "realtime_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern void NativeClose(nint handle);

    [DllImport(LibraryName, EntryPoint = "realtime_finish", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeFinish(NativeDecoder handle, NativeAudioCallback callback, nint context);

    [DllImport(LibraryName, EntryPoint = "realtime_reset", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeReset(NativeDecoder handle);

    [DllImport(LibraryName, EntryPoint = "realtime_process", CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int NativeProcess(NativeDecoder handle, short* samples, nuint count,
        ulong position, NativeFieldCallback fieldCallback, NativeAudioCallback audioCallback, nint context);
}
