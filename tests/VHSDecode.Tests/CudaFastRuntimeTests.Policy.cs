using VHSDecode.Core.Dsp.CudaFast;
using Xunit;

namespace VHSDecode.Tests;

public sealed partial class CudaFastRuntimeTests
{
    [Fact(DisplayName = "CUDA-fast pins the official NVIDIA cuFFT redistributable")]
    public void PinnedPackageMatchesOfficialNvidiaManifest()
    {
        CudaFastRuntimePackage package = CudaFastRuntimePackage.Pinned;

        Assert.Equal("12.0.0.15", package.Version);
        Assert.Equal(
            "https://developer.download.nvidia.com/compute/cuda/redist/libcufft/windows-x86_64/libcufft-windows-x86_64-12.0.0.15-archive.zip",
            package.DownloadUri.AbsoluteUri);
        Assert.Equal(212_026_240, package.ArchiveSizeBytes);
        Assert.Equal(
            "4F0E0C019E1B53166BDEAF52C91C333450AE9DD05FBADC77CFFB70A702501B67",
            package.ArchiveSha256);
        Assert.Equal(284_331_040, package.LibrarySizeBytes);
        Assert.Equal(
            "611BA7E40DFAB64B9B5BD35F4AD3593E00A8E93785FBF53160D9398AACD5AC14",
            package.LibrarySha256);
    }

    [Fact(DisplayName = "CUDA-fast searches explicit and installed runtimes before its cache")]
    public void CandidatePathsPreferExplicitAndInstalledRuntimesBeforeCache()
    {
        string root = Path.Combine(Path.GetTempPath(), "cuda-search-" + Guid.NewGuid().ToString("N"));
        string explicitRuntime = Path.Combine(root, "explicit-runtime");
        string bridgePath = Path.Combine(root, "bridge", CudaFastNativeRuntime.NativeLibraryName);
        string app = Path.Combine(root, "app");
        string assembly = Path.Combine(root, "assembly");
        string cuda13 = Path.Combine(root, "cuda-13-env");
        string cuda = Path.Combine(root, "cuda-env");
        string toolkit = Path.Combine(root, "toolkit");
        string pathDirectory = Path.Combine(root, "path");
        string cache = Path.Combine(root, "cache", CudaFastRuntimePackage.CuFftLibraryName);
        var environment = new CudaFastRuntimeSearchEnvironment(
            app,
            assembly,
            bridgePath,
            explicitRuntime,
            cuda13,
            cuda,
            [toolkit],
            [pathDirectory],
            cache);

        IReadOnlyList<string> paths = CudaFastRuntimePaths.BuildCuFftCandidates(environment);

        string[] expected =
        [
            Path.Combine(explicitRuntime, CudaFastRuntimePackage.CuFftLibraryName),
            Path.Combine(Path.GetDirectoryName(bridgePath)!, CudaFastRuntimePackage.CuFftLibraryName),
            Path.Combine(app, CudaFastRuntimePackage.CuFftLibraryName),
            Path.Combine(assembly, CudaFastRuntimePackage.CuFftLibraryName),
            Path.Combine(cuda13, "bin", "x64", CudaFastRuntimePackage.CuFftLibraryName),
            Path.Combine(cuda, "bin", "x64", CudaFastRuntimePackage.CuFftLibraryName),
            Path.Combine(toolkit, "bin", "x64", CudaFastRuntimePackage.CuFftLibraryName),
            Path.Combine(pathDirectory, CudaFastRuntimePackage.CuFftLibraryName),
            cache
        ];
        Assert.Equal(expected.Select(Path.GetFullPath), paths);
    }

    [Fact]
    public void ExplicitDllRetainsItsNameAndDuplicateDirectoryCandidatesCollapse()
    {
        string root = Path.Combine(Path.GetTempPath(), "cuda-paths-" + Guid.NewGuid().ToString("N"));
        string runtime = Path.Combine(root, "custom-runtime.DLL");
        string firstDefault = Path.Combine(root, CudaFastRuntimePackage.CuFftLibraryName);
        string pathDirectory = Path.Combine(root, "toolkit-bin");
        string cache = Path.Combine(root, "cache", CudaFastRuntimePackage.CuFftLibraryName);
        var environment = new CudaFastRuntimeSearchEnvironment(
            root,
            root.ToUpperInvariant(),
            Path.Combine(root, "custom-bridge.dll"),
            runtime,
            null,
            null,
            [],
            [pathDirectory, pathDirectory.ToUpperInvariant(), root],
            cache);

        Assert.Equal(
            [runtime, firstDefault, Path.Combine(pathDirectory, CudaFastRuntimePackage.CuFftLibraryName), cache],
            CudaFastRuntimePaths.BuildCuFftCandidates(environment));
    }

    [Fact(DisplayName = "CUDA-fast auto-download recognizes explicit opt-out values")]
    public void AutoDownloadRecognizesOptOutValues()
    {
        Assert.True(CudaFastRuntimeResolver.IsAutoDownloadEnabled(null));
        Assert.True(CudaFastRuntimeResolver.IsAutoDownloadEnabled("1"));
        Assert.True(CudaFastRuntimeResolver.IsAutoDownloadEnabled("true"));
        Assert.False(CudaFastRuntimeResolver.IsAutoDownloadEnabled("0"));
        Assert.False(CudaFastRuntimeResolver.IsAutoDownloadEnabled("FALSE"));
        Assert.False(CudaFastRuntimeResolver.IsAutoDownloadEnabled("No"));
        Assert.False(CudaFastRuntimeResolver.IsAutoDownloadEnabled("off"));
    }

    [Theory(DisplayName = "CUDA preview preflight enforces driver, device, and compute capability")]
    [InlineData(12_900, 1, 8, 9, false, "CUDA 13")]
    [InlineData(13_000, 0, 8, 9, false, "no CUDA devices")]
    [InlineData(13_000, 1, 7, 4, false, "requires 7.5")]
    [InlineData(13_000, 1, 7, 5, true, "compute capability 7.5")]
    [InlineData(13_100, 2, 8, 9, true, "compute capability 8.9")]
    public void DriverCapabilityEvaluationRejectsUnsupportedDevices(
        int driverVersion,
        int deviceCount,
        int computeMajor,
        int computeMinor,
        bool expectedAvailable,
        string expectedDiagnostic)
    {
        CudaFastDriverProbeResult result =
            CudaFastDriverProbe.EvaluateCapabilities(
                driverVersion,
                deviceCount,
                computeMajor,
                computeMinor);

        Assert.Equal(expectedAvailable, result.IsAvailable);
        Assert.Contains(expectedDiagnostic, result.Diagnostic, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Release publishing excludes cuFFT and enforces a lean size gate")]
    public void ReleasePublishingExcludesCuFft()
    {
        string repository = RepositoryRoot();
        string project = File.ReadAllText(
            Path.Combine(repository, "src", "VHSDecode.Core", "VHSDecode.Core.csproj"));
        string workflow = File.ReadAllText(
            Path.Combine(repository, ".github", "workflows", "release-build.yml"));
        string buildScript = File.ReadAllText(
            Path.Combine(repository, "tools", "build-cuda-fast-native.ps1"));

        Assert.DoesNotContain(
            "artifacts\\native\\Release\\win-x64\\cufft64_12.dll",
            project,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Verify lean CUDA runtime packaging", workflow, StringComparison.Ordinal);
        Assert.Contains("$maximumLeanBytes = 200MB", workflow, StringComparison.Ordinal);
        Assert.Contains("cuFFT is intentionally not staged", buildScript, StringComparison.Ordinal);
        Assert.Contains(
            "Remove-Item -LiteralPath $staleCuFftArtifactPath -Force",
            buildScript,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Destination (Join-Path $artifactDirectoryFullPath $cuFftName)",
            buildScript,
            StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null
            && !File.Exists(Path.Combine(directory.FullName, "VHSDecodeDotNet.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
