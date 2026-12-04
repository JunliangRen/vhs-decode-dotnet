namespace VHSDecode.Core.Dsp.CudaFast;

internal sealed record CudaFastRuntimeSearchEnvironment(
    string AppBaseDirectory,
    string? AssemblyDirectory,
    string? ConfiguredBridgePath,
    string? ConfiguredRuntimePath,
    string? CudaPathV13,
    string? CudaPath,
    IReadOnlyList<string> ToolkitRoots,
    IReadOnlyList<string> PathDirectories,
    string CacheLibraryPath);

internal static class CudaFastRuntimePaths
{
    private const string BridgePathEnvironmentVariable = "VHSDECODE_CUDA_FAST_PATH";
    internal const string CachePathEnvironmentVariable = "VHSDECODE_CUDA_CACHE_PATH";
    internal const string RuntimePathEnvironmentVariable = "VHSDECODE_CUDA_RUNTIME_PATH";

    internal static IReadOnlyList<string> BuildBridgeCandidates()
        => BuildBridgeCandidates(
            Environment.GetEnvironmentVariable(BridgePathEnvironmentVariable),
            AppContext.BaseDirectory,
            Path.GetDirectoryName(typeof(CudaFastNativeRuntime).Assembly.Location));

    internal static IReadOnlyList<string> BuildBridgeCandidates(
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

    internal static string GetPinnedCacheDirectory()
    {
        string? configured = Environment.GetEnvironmentVariable(CachePathEnvironmentVariable);
        string root;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            root = Path.GetFullPath(configured);
        }
        else
        {
            string localApplicationData = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localApplicationData))
            {
                throw new CudaFastBackendUnavailableException(
                    $"the per-user CUDA runtime cache could not be located; set {CachePathEnvironmentVariable} to a writable directory.");
            }

            root = Path.Combine(localApplicationData, "vhs-decode-dotnet", "cuda");
        }

        return Path.Combine(root, "cufft", CudaFastRuntimePackage.Pinned.Version);
    }

    internal static CudaFastRuntimeSearchEnvironment CaptureSearchEnvironment(
        string cacheLibraryPath)
    {
        var toolkitRoots = new List<string>();
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            string cudaRoot = Path.Combine(
                programFiles,
                "NVIDIA GPU Computing Toolkit",
                "CUDA");
            try
            {
                toolkitRoots.AddRange(
                    Directory.EnumerateDirectories(cudaRoot, "v13.*")
                        .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException
                or IOException
                or UnauthorizedAccessException)
            {
                // Environment variables and explicit paths remain available.
            }
        }

        string? pathValue = Environment.GetEnvironmentVariable("PATH");
        string[] pathDirectories = string.IsNullOrWhiteSpace(pathValue)
            ? []
            : pathValue.Split(
                Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return new CudaFastRuntimeSearchEnvironment(
            AppContext.BaseDirectory,
            Path.GetDirectoryName(typeof(CudaFastNativeRuntime).Assembly.Location),
            Environment.GetEnvironmentVariable(BridgePathEnvironmentVariable),
            Environment.GetEnvironmentVariable(RuntimePathEnvironmentVariable),
            Environment.GetEnvironmentVariable("CUDA_PATH_V13_0"),
            Environment.GetEnvironmentVariable("CUDA_PATH"),
            toolkitRoots,
            pathDirectories,
            cacheLibraryPath);
    }

    internal static IReadOnlyList<string> FindCuFftCandidates(string cacheLibraryPath)
        => BuildCuFftCandidates(CaptureSearchEnvironment(cacheLibraryPath));

    internal static IReadOnlyList<string> BuildCuFftCandidates(
        CudaFastRuntimeSearchEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var paths = new List<string>();

        AddConfiguredRuntimePath(paths, environment.ConfiguredRuntimePath);
        AddBridgeSiblingPath(paths, environment.ConfiguredBridgePath);
        AddDirectoryCandidate(paths, environment.AppBaseDirectory);
        AddDirectoryCandidate(paths, environment.AssemblyDirectory);
        AddToolkitRoot(paths, environment.CudaPathV13);
        AddToolkitRoot(paths, environment.CudaPath);
        foreach (string root in environment.ToolkitRoots)
        {
            AddToolkitRoot(paths, root);
        }
        foreach (string directory in environment.PathDirectories)
        {
            AddDirectoryCandidate(paths, directory);
        }
        AddFileCandidate(paths, environment.CacheLibraryPath);

        return paths
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void AddConfiguredRuntimePath(List<string> paths, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (Path.GetExtension(value).Equals(".dll", StringComparison.OrdinalIgnoreCase))
        {
            AddFileCandidate(paths, value);
        }
        else
        {
            AddDirectoryCandidate(paths, value);
        }
    }

    private static void AddBridgeSiblingPath(List<string> paths, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        string? directory = Path.GetExtension(value).Equals(".dll", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(value)
            : value;
        AddDirectoryCandidate(paths, directory);
    }

    private static void AddToolkitRoot(List<string> paths, string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        AddDirectoryCandidate(paths, Path.Combine(root, "bin", "x64"));
    }

    private static void AddDirectoryCandidate(List<string> paths, string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        AddFileCandidate(paths, Path.Combine(directory, CudaFastRuntimePackage.CuFftLibraryName));
    }

    private static void AddFileCandidate(List<string> paths, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            paths.Add(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            // Ignore malformed optional environment entries.
        }
    }
}
