using VHSDecode.Core.Dsp.CudaFast;
using Xunit;

namespace VHSDecode.Tests;

public sealed partial class CudaFastRuntimeTests
{
    [Fact]
    public void ExistingCandidatesAreTriedInOrderWithoutDownloading()
    {
        using var fixture = new ResolutionFixture();
        string invalid = fixture.CreateFile("incompatible.dll");
        string selected = fixture.CreateFile("custom-cuFFT.dll");
        string unused = fixture.CreateFile("later-cuFFT.dll");
        string firstBridge = fixture.CreateFile("first-bridge.dll");
        string secondBridge = fixture.CreateFile("second-bridge.dll");
        IReadOnlyList<string> bridges = [firstBridge, secondBridge];
        List<string> tried = [];
        using var diagnostics = new StringWriter();
        var expected = new object();

        object result = CudaFastRuntimeResolver.Resolve<object>(
            bridges,
            () => fixture.Installer,
            _ => [invalid, selected, unused],
            () => throw new InvalidOperationException("A successful binding must not read download settings."),
            TryBind,
            diagnostics,
            CancellationToken.None,
            allowDownload: true);

        Assert.Same(expected, result);
        Assert.Equal([invalid, selected], tried);
        Assert.Contains($"cuFFT 12.1.5 loaded from '{selected}'", diagnostics.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, fixture.Handler.RequestCount);
        Assert.Equal(0, fixture.DriverProbes);

        bool TryBind(
            string library,
            IReadOnlyList<string> bridgeCandidates,
            out CudaFastRuntimeBinding<object> binding,
            out string failure)
        {
            Assert.Same(bridges, bridgeCandidates);
            tried.Add(library);
            if (library == selected)
            {
                binding = new(expected, library, 12_105);
                failure = string.Empty;
                return true;
            }

            binding = default;
            failure = "incompatible candidate";
            return false;
        }
    }

    [Fact]
    public void MissingBridgeDoesNotCreateAnInstallerOrReadCuFftPaths()
    {
        using var fixture = new ResolutionFixture();
        string missing = Path.Combine(fixture.Root, "missing-bridge.dll");

        CudaFastBackendUnavailableException failure = Assert.Throws<CudaFastBackendUnavailableException>(
            () => CudaFastRuntimeResolver.Resolve<object>(
                [missing],
                () => throw new InvalidOperationException("The missing bridge must be reported first."),
                _ => throw new InvalidOperationException("The bridge check must precede cuFFT discovery."),
                () => throw new InvalidOperationException("The bridge check must precede download policy."),
                UnexpectedBind,
                TextWriter.Null,
                CancellationToken.None,
                allowDownload: true));

        Assert.Contains(CudaFastNativeRuntime.NativeLibraryName, failure.Message, StringComparison.Ordinal);
        Assert.Contains(missing, failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Handler.RequestCount);
        Assert.Equal(0, fixture.DriverProbes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfflineResolutionNeverInstallsMissingCuFft(bool callersAllowDownload)
    {
        using var fixture = new ResolutionFixture();
        string bridge = fixture.CreateFile("bridge.dll");
        string missing = Path.Combine(fixture.Root, "missing-cufft.dll");
        int policyReads = 0;

        CudaFastBackendUnavailableException failure = Assert.Throws<CudaFastBackendUnavailableException>(
            () => CudaFastRuntimeResolver.Resolve<object>(
                [bridge],
                () => fixture.Installer,
                _ => [missing],
                () =>
                {
                    policyReads++;
                    return "off";
                },
                UnexpectedBind,
                TextWriter.Null,
                CancellationToken.None,
                allowDownload: callersAllowDownload));

        Assert.Equal(callersAllowDownload ? 1 : 0, policyReads);
        Assert.Equal(
            callersAllowDownload,
            failure.Message.Contains("Automatic download is disabled", StringComparison.Ordinal));
        Assert.Contains(missing, failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.Installer.CacheLibraryPath)));
        Assert.Equal(0, fixture.Handler.RequestCount);
        Assert.Equal(0, fixture.DriverProbes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ColdResolutionInstallsAndBindsAValidatedCacheThenReusesItOffline(bool startWithCorruptCache)
    {
        using var fixture = new ResolutionFixture();
        string bridge = fixture.CreateFile("bridge.dll");
        string cache = fixture.Installer.CacheLibraryPath;
        if (startWithCorruptCache)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            byte[] invalid = (byte[])fixture.Library.Clone();
            invalid[0] ^= 1;
            File.WriteAllBytes(cache, invalid);
            File.WriteAllText(fixture.Installer.CacheLicensePath, "test license");
        }

        int bindings = 0;
        var bound = new object();
        object Resolve(bool allowDownload)
            => CudaFastRuntimeResolver.Resolve<object>(
                [bridge],
                () => fixture.Installer,
                cachePath => [cachePath],
                () => null,
                TryBind,
                TextWriter.Null,
                CancellationToken.None,
                allowDownload);

        Assert.Same(bound, Resolve(allowDownload: true));
        Assert.Same(bound, Resolve(allowDownload: false));
        Assert.Equal(2, bindings);
        Assert.Equal(1, fixture.DriverProbes);
        Assert.Equal(1, fixture.Handler.RequestCount);
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(cache)!, "install.json")));

        bool TryBind(
            string library,
            IReadOnlyList<string> bridgeCandidates,
            out CudaFastRuntimeBinding<object> binding,
            out string failure)
        {
            Assert.Equal(cache, library);
            Assert.Equal([bridge], bridgeCandidates);
            Assert.True(fixture.Installer.IsPinnedLibraryValid(library));
            Assert.Equal(fixture.Library, File.ReadAllBytes(library));
            bindings++;
            binding = new(bound, library, 12_000);
            failure = string.Empty;
            return true;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ColdResolutionKeepsDriverFailureOrWrapsArchiveFailure(bool driverAvailable)
    {
        using var fixture = new ResolutionFixture(driverAvailable, invalidArchiveHash: true);
        string bridge = fixture.CreateFile("bridge.dll");
        CudaFastBackendUnavailableException failure = Assert.Throws<CudaFastBackendUnavailableException>(
            () => CudaFastRuntimeResolver.Resolve<object>(
                [bridge],
                () => fixture.Installer,
                cachePath => [cachePath],
                () => null,
                UnexpectedBind,
                TextWriter.Null,
                CancellationToken.None,
                allowDownload: true));

        Assert.Equal(1, fixture.DriverProbes);
        Assert.Equal(driverAvailable ? 1 : 0, fixture.Handler.RequestCount);
        Assert.False(File.Exists(fixture.Installer.CacheLibraryPath));
        Assert.False(File.Exists(fixture.Installer.CacheLicensePath));
        if (driverAvailable)
        {
            Assert.IsType<InvalidDataException>(failure.InnerException);
            Assert.Contains("failed SHA-256", failure.Message, StringComparison.Ordinal);
            Assert.Contains(CudaFastRuntimePaths.RuntimePathEnvironmentVariable, failure.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(failure.InnerException);
            Assert.Contains("driver preflight failed: test driver", failure.Message, StringComparison.Ordinal);
            Assert.Contains("No runtime was downloaded", failure.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CancellationBetweenCandidatesDoesNotBindOrDownloadAnother()
    {
        using var fixture = new ResolutionFixture();
        string bridge = fixture.CreateFile("bridge.dll");
        string first = fixture.CreateFile("first-cufft.dll");
        string second = fixture.CreateFile("second-cufft.dll");
        using var cancellation = new CancellationTokenSource();
        List<string> tried = [];

        OperationCanceledException failure = Assert.Throws<OperationCanceledException>(
            () => CudaFastRuntimeResolver.Resolve<object>(
                [bridge],
                () => fixture.Installer,
                _ => [first, second],
                () => throw new InvalidOperationException("Download settings must not be read after cancellation."),
                TryBind,
                TextWriter.Null,
                cancellation.Token,
                allowDownload: true));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal([first], tried);
        Assert.Equal(0, fixture.Handler.RequestCount);
        Assert.Equal(0, fixture.DriverProbes);

        bool TryBind(
            string library,
            IReadOnlyList<string> bridgeCandidates,
            out CudaFastRuntimeBinding<object> binding,
            out string failure)
        {
            tried.Add(library);
            cancellation.Cancel();
            binding = default;
            failure = "incompatible";
            return false;
        }
    }

    [Fact]
    public void NativeLoadRejectsABadImageBeforeTryingTheBridge()
    {
        using var fixture = new ResolutionFixture();
        string library = fixture.CreateFile("invalid-image.dll");
        bool bound = CudaFastNativeLibraryLoader.TryLoad(
            library, [], out var binding, out string failure);
        Assert.False(bound);
        Assert.Null(binding.Runtime);
        Assert.NotEmpty(failure);
    }

    [Fact]
    public void NativeLoadRejectsAnExistingLibraryWithoutTheCuFftEntryPoint()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "This case opens a Windows system DLL.");
        string systemDll = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        bool bound = CudaFastNativeLibraryLoader.TryLoad(
            systemDll, [], out var binding, out string failure);
        Assert.False(bound);
        Assert.Null(binding.Runtime);
        Assert.Contains("cufftGetVersion", failure, StringComparison.Ordinal);
    }

    private static bool UnexpectedBind(
        string library,
        IReadOnlyList<string> bridgeCandidates,
        out CudaFastRuntimeBinding<object> binding,
        out string failure)
        => throw new InvalidOperationException("This case must not load a candidate.");

    private sealed class ResolutionFixture : IDisposable
    {
        private readonly HttpClient _client;

        internal ResolutionFixture(bool driverAvailable = true, bool invalidArchiveHash = false)
        {
            Root = CreateTemporaryDirectory();
            Library = CreateLibraryBytes();
            byte[] archive = CreateArchive(Library);
            Handler = new BytesHandler(archive);
            _client = new HttpClient(Handler);
            var package = CreatePackage(archive, Library, archiveSha256: invalidArchiveHash ? new string('0', 64) : null);
            Installer = new CudaFastRuntimeInstaller(
                _client, package, Path.Combine(Root, "cache"),
                () =>
                {
                    DriverProbes++;
                    return new(driverAvailable, "test driver");
                });
        }

        internal string Root { get; }
        internal byte[] Library { get; }
        internal BytesHandler Handler { get; }
        internal CudaFastRuntimeInstaller Installer { get; }
        internal int DriverProbes { get; private set; }

        internal string CreateFile(string name)
        {
            string path = Path.Combine(Root, name);
            File.WriteAllText(path, "test candidate");
            return path;
        }

        public void Dispose()
        {
            _client.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }
}
