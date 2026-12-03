using System.Runtime.InteropServices;

namespace VHSDecode.Core.Dsp.CudaFast;

internal static class CudaFastRuntimeLoader
{
    private const int MinimumCuFftVersion = 12_000;
    private const int MaximumCuFftVersionExclusive = 13_000;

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

        IReadOnlyList<string> bridgeCandidates = BuildCandidatePaths();
        if (!bridgeCandidates.Any(File.Exists))
        {
            string searchedBridges = string.Join(
                Environment.NewLine,
                bridgeCandidates.Select(path => "  " + path));
            throw new CudaFastBackendUnavailableException(
                $"'{CudaFastNativeRuntime.NativeLibraryName}' was not found. Searched:{Environment.NewLine}{searchedBridges}");
        }

        CudaFastRuntimeProvisioner provisioner = CudaFastRuntimeProvisioner.CreateProduction();
        IReadOnlyList<string> cuFftCandidates = CudaFastRuntimeProvisioner.BuildCandidatePaths(
            CudaFastRuntimeProvisioner.CaptureSearchEnvironment(
                provisioner.CacheLibraryPath));
        List<string> loadFailures = [];
        foreach (string candidate in cuFftCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(candidate))
            {
                continue;
            }

            if (Path.GetFullPath(candidate).Equals(
                    Path.GetFullPath(provisioner.CacheLibraryPath),
                    StringComparison.OrdinalIgnoreCase)
                && !provisioner.IsPinnedLibraryValid(candidate))
            {
                loadFailures.Add($"{candidate}: cached runtime failed pinned size or SHA-256 validation.");
                continue;
            }

            if (TryLoadWithCuFft(
                    candidate,
                    bridgeCandidates,
                    out CudaFastNativeRuntime? runtime,
                    out string failure))
            {
                output.WriteLine(
                    $"CUDA-fast cuFFT {FormatCuFftVersion(runtime!.CuFftVersion)} loaded from '{runtime.CuFftPath}'.");
                return runtime;
            }

            loadFailures.Add($"{candidate}: {failure}");
        }

        bool downloadEnabled = allowDownload
            && CudaFastRuntimeProvisioner.IsAutoDownloadEnabled(
                Environment.GetEnvironmentVariable(
                    CudaFastRuntimeProvisioner.AutoDownloadEnvironmentVariable));
        if (downloadEnabled)
        {
            string downloadedPath;
            try
            {
                downloadedPath = provisioner.EnsureDownloadedAsync(output, cancellationToken)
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
                    + $"Download '{CudaFastRuntimeProvisioner.PinnedPackage.DownloadUri}' manually or set "
                    + $"{CudaFastRuntimeProvisioner.RuntimePathEnvironmentVariable} to a compatible runtime directory. {ex.Message}",
                    ex);
            }

            if (TryLoadWithCuFft(
                    downloadedPath,
                    bridgeCandidates,
                    out CudaFastNativeRuntime? runtime,
                    out string failure))
            {
                output.WriteLine(
                    $"CUDA-fast cuFFT {FormatCuFftVersion(runtime!.CuFftVersion)} loaded from '{runtime.CuFftPath}'.");
                return runtime;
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
                + $"Automatic download is disabled by {CudaFastRuntimeProvisioner.AutoDownloadEnvironmentVariable}."
            : string.Empty;
        throw new CudaFastBackendUnavailableException(
            $"'{CudaFastRuntimeProvisioner.CuFftLibraryName}' could not be loaded for '{CudaFastNativeRuntime.NativeLibraryName}'. "
            + $"Searched:{Environment.NewLine}{searched}{failures}{downloadStatus}{Environment.NewLine}"
            + $"Pinned NVIDIA package: {CudaFastRuntimeProvisioner.PinnedPackage.DownloadUri}");
    }

    private static bool TryLoadWithCuFft(
        string cuFftPath,
        IReadOnlyList<string> bridgeCandidates,
        out CudaFastNativeRuntime? runtime,
        out string failure)
    {
        runtime = null;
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
                    runtime = new CudaFastNativeRuntime(bridgeHandle, cuFftHandle)
                    {
                        CuFftPath = Path.GetFullPath(cuFftPath),
                        CuFftVersion = version
                    };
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

    private static string FormatCuFftVersion(int version)
        => $"{version / 1000}.{(version % 1000) / 100}.{version % 100}";

    internal static IReadOnlyList<string> BuildCandidatePaths()
        => BuildCandidatePaths(
            Environment.GetEnvironmentVariable("VHSDECODE_CUDA_FAST_PATH"),
            AppContext.BaseDirectory,
            Path.GetDirectoryName(typeof(CudaFastRuntimeLoader).Assembly.Location));

    internal static IReadOnlyList<string> BuildCandidatePaths(
        string? configured,
        string baseDirectory,
        string? assemblyDirectory)
    {
        var paths = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            string fullConfiguredPath = Path.GetFullPath(configured);
            paths.Add(Directory.Exists(fullConfiguredPath)
                ? Path.Combine(fullConfiguredPath, CudaFastNativeRuntime.NativeLibraryName)
                : fullConfiguredPath);
        }

        paths.Add(Path.Combine(baseDirectory, CudaFastNativeRuntime.NativeLibraryName));
        if (!string.IsNullOrWhiteSpace(assemblyDirectory))
        {
            paths.Add(Path.Combine(assemblyDirectory, CudaFastNativeRuntime.NativeLibraryName));
        }

        return paths
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static TDelegate GetExport<TDelegate>(nint libraryHandle, string name)
        where TDelegate : Delegate
        => Marshal.GetDelegateForFunctionPointer<TDelegate>(
            NativeLibrary.GetExport(libraryHandle, name));

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CuFftGetVersionDelegate(out int version);
}
