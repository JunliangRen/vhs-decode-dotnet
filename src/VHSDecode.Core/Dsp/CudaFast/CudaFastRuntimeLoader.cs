namespace VHSDecode.Core.Dsp.CudaFast;

internal static class CudaFastRuntimeLoader
{
    private static readonly SemaphoreSlim LoadGate = new(1, 1);
    private static CudaFastNativeRuntime? _shared;

    internal static CudaFastNativeRuntime RequireAvailable(
        TextWriter output,
        CancellationToken cancellationToken,
        bool allowDownload)
    {
        CudaFastNativeRuntime? existing = Volatile.Read(ref _shared);
        if (existing is not null)
        {
            return existing;
        }

        LoadGate.Wait(cancellationToken);
        try
        {
            existing = _shared;
            if (existing is not null)
            {
                return existing;
            }

            existing = Load(output, cancellationToken, allowDownload);
            Volatile.Write(ref _shared, existing);
            return existing;
        }
        finally
        {
            LoadGate.Release();
        }
    }

    private static CudaFastNativeRuntime Load(
        TextWriter output,
        CancellationToken cancellationToken,
        bool allowDownload)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new CudaFastBackendUnavailableException(
                "the first CUDA-full implementation currently supports win-x64 only.");
        }

        return CudaFastRuntimeResolver.Resolve<CudaFastNativeRuntime>(
            CudaFastRuntimePaths.BuildBridgeCandidates(),
            CudaFastRuntimeInstaller.CreateProduction,
            CudaFastRuntimePaths.FindCuFftCandidates,
            () => Environment.GetEnvironmentVariable(CudaFastRuntimeResolver.AutoDownloadEnvironmentVariable),
            CudaFastNativeLibraryLoader.TryLoad,
            output,
            cancellationToken,
            allowDownload);
    }
}
