namespace VHSDecode.Core.Dsp.CudaFast;

internal readonly record struct CudaFastRuntimeBinding<TRuntime>(
    TRuntime Runtime, string CuFftPath, int CuFftVersion)
    where TRuntime : class;

internal delegate bool TryLoadCudaFastRuntime<TRuntime>(
    string cuFftPath,
    IReadOnlyList<string> bridgeCandidates,
    out CudaFastRuntimeBinding<TRuntime> binding,
    out string failure)
    where TRuntime : class;

internal static class CudaFastRuntimeResolver
{
    internal const string AutoDownloadEnvironmentVariable = "VHSDECODE_CUDA_AUTO_DOWNLOAD";

    internal static bool IsAutoDownloadEnabled(string? value)
        => value is null
            || !(value.Equals("0", StringComparison.OrdinalIgnoreCase)
                || value.Equals("false", StringComparison.OrdinalIgnoreCase)
                || value.Equals("no", StringComparison.OrdinalIgnoreCase)
                || value.Equals("off", StringComparison.OrdinalIgnoreCase));

    internal static TRuntime Resolve<TRuntime>(
        IReadOnlyList<string> bridgeCandidates,
        Func<CudaFastRuntimeInstaller> createInstaller,
        Func<string, IReadOnlyList<string>> findCuFftCandidates,
        Func<string?> readAutoDownloadSetting,
        TryLoadCudaFastRuntime<TRuntime> tryLoad,
        TextWriter output,
        CancellationToken cancellationToken,
        bool allowDownload)
        where TRuntime : class
    {
        if (!bridgeCandidates.Any(File.Exists))
        {
            string searchedBridges = string.Join(
                Environment.NewLine,
                bridgeCandidates.Select(path => "  " + path));
            throw new CudaFastBackendUnavailableException(
                $"'{CudaFastNativeRuntime.NativeLibraryName}' was not found. Searched:{Environment.NewLine}{searchedBridges}");
        }

        CudaFastRuntimeInstaller installer = createInstaller();
        IReadOnlyList<string> cuFftCandidates = findCuFftCandidates(installer.CacheLibraryPath);
        List<string> loadFailures = [];
        foreach (string candidate in cuFftCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(candidate))
            {
                continue;
            }

            if (Path.GetFullPath(candidate).Equals(
                    Path.GetFullPath(installer.CacheLibraryPath),
                    StringComparison.OrdinalIgnoreCase)
                && !installer.IsPinnedLibraryValid(candidate))
            {
                loadFailures.Add($"{candidate}: cached runtime failed pinned size or SHA-256 validation.");
                continue;
            }

            if (tryLoad(
                    candidate,
                    bridgeCandidates,
                    out CudaFastRuntimeBinding<TRuntime> binding,
                    out string failure))
            {
                return ReportLoaded(output, binding);
            }

            loadFailures.Add($"{candidate}: {failure}");
        }

        bool downloadEnabled = allowDownload && IsAutoDownloadEnabled(readAutoDownloadSetting());
        if (downloadEnabled)
        {
            string downloadedPath;
            try
            {
                downloadedPath = installer.EnsureDownloadedAsync(output, cancellationToken)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (CudaFastBackendUnavailableException)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException
                or InvalidDataException
                or IOException
                or UnauthorizedAccessException)
            {
                throw new CudaFastBackendUnavailableException(
                    $"the pinned cuFFT runtime could not be downloaded from NVIDIA. "
                    + $"Download '{CudaFastRuntimePackage.Pinned.DownloadUri}' manually or set "
                    + $"{CudaFastRuntimePaths.RuntimePathEnvironmentVariable} to a compatible runtime directory. {ex.Message}",
                    ex);
            }

            if (tryLoad(
                    downloadedPath,
                    bridgeCandidates,
                    out CudaFastRuntimeBinding<TRuntime> binding,
                    out string failure))
            {
                return ReportLoaded(output, binding);
            }

            loadFailures.Add($"{downloadedPath}: {failure}");
        }

        string searched = string.Join(
            Environment.NewLine,
            cuFftCandidates.Select(path => "  " + path));
        string failures = loadFailures.Count == 0
            ? string.Empty
            : Environment.NewLine + "Load failures:" + Environment.NewLine
                + string.Join(Environment.NewLine, loadFailures.Select(message => "  " + message));
        string downloadStatus = allowDownload && !downloadEnabled
            ? Environment.NewLine
                + $"Automatic download is disabled by {AutoDownloadEnvironmentVariable}."
            : string.Empty;
        throw new CudaFastBackendUnavailableException(
            $"'{CudaFastRuntimePackage.CuFftLibraryName}' could not be loaded for '{CudaFastNativeRuntime.NativeLibraryName}'. "
            + $"Searched:{Environment.NewLine}{searched}{failures}{downloadStatus}{Environment.NewLine}"
            + $"Pinned NVIDIA package: {CudaFastRuntimePackage.Pinned.DownloadUri}");
    }

    private static TRuntime ReportLoaded<TRuntime>(TextWriter output, CudaFastRuntimeBinding<TRuntime> binding)
        where TRuntime : class
    {
        output.WriteLine(
            $"CUDA-fast cuFFT {FormatCuFftVersion(binding.CuFftVersion)} loaded from '{binding.CuFftPath}'.");
        return binding.Runtime;
    }

    private static string FormatCuFftVersion(int version)
        => $"{version / 1000}.{(version % 1000) / 100}.{version % 100}";
}
