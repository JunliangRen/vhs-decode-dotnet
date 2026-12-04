using System.Runtime.InteropServices;

namespace VHSDecode.Core.Dsp.CudaFast;

internal static class CudaFastNativeLibraryLoader
{
    private const int MinimumCuFftVersion = 12_000;
    private const int MaximumCuFftVersionExclusive = 13_000;

    internal static bool TryLoad(
        string cuFftPath,
        IReadOnlyList<string> bridgeCandidates,
        out CudaFastRuntimeBinding<CudaFastNativeRuntime> binding,
        out string failure)
    {
        binding = default;
        nint cuFftHandle = 0;
        try
        {
            cuFftHandle = NativeLibrary.Load(cuFftPath);
            var getVersion = GetExport<CuFftGetVersionDelegate>(
                cuFftHandle,
                "cufftGetVersion");
            int status = getVersion(out int version);
            if (status != 0)
            {
                failure = $"cufftGetVersion failed with cuFFT status {status}.";
                return false;
            }
            if (version < MinimumCuFftVersion || version >= MaximumCuFftVersionExclusive)
            {
                failure = $"cuFFT version {version} is outside the supported 12.x ABI range.";
                return false;
            }

            var bridgeFailures = new List<string>();
            foreach (string bridgePath in bridgeCandidates)
            {
                if (!File.Exists(bridgePath))
                {
                    continue;
                }

                nint bridgeHandle = 0;
                try
                {
                    bridgeHandle = NativeLibrary.Load(bridgePath);
                    var runtime = new CudaFastNativeRuntime(bridgeHandle, cuFftHandle);
                    binding = new CudaFastRuntimeBinding<CudaFastNativeRuntime>(
                        runtime, Path.GetFullPath(cuFftPath), version);
                    bridgeHandle = 0;
                    cuFftHandle = 0;
                    failure = string.Empty;
                    return true;
                }
                catch (Exception ex) when (ex is DllNotFoundException
                    or BadImageFormatException
                    or EntryPointNotFoundException
                    or CudaFastBackendUnavailableException)
                {
                    bridgeFailures.Add($"{bridgePath}: {ex.Message}");
                }
                finally
                {
                    if (bridgeHandle != 0)
                    {
                        NativeLibrary.Free(bridgeHandle);
                    }
                }
            }

            failure = bridgeFailures.Count == 0
                ? $"'{CudaFastNativeRuntime.NativeLibraryName}' was not found."
                : string.Join(" | ", bridgeFailures);
            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException
            or BadImageFormatException
            or EntryPointNotFoundException)
        {
            failure = ex.Message;
            return false;
        }
        finally
        {
            if (cuFftHandle != 0)
            {
                NativeLibrary.Free(cuFftHandle);
            }
        }
    }

    private static TDelegate GetExport<TDelegate>(nint libraryHandle, string name)
        where TDelegate : Delegate
        => Marshal.GetDelegateForFunctionPointer<TDelegate>(
            NativeLibrary.GetExport(libraryHandle, name));

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CuFftGetVersionDelegate(out int version);
}
