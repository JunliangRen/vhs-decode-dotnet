using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using VHSDecode.Core.Dsp.CudaFast;
using Xunit;

namespace VHSDecode.Tests;

public sealed partial class CudaFastRuntimeTests
{
    [Fact(DisplayName = "CUDA-fast reuses a verified cached cuFFT without network access")]
    public async Task VerifiedCacheAvoidsDriverProbeAndDownload()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            byte[] library = CreateLibraryBytes();
            CudaFastRuntimePackage package = CreatePackage([1], library);
            var handler = new BytesHandler([1]);
            int driverProbeCount = 0;
            using var client = new HttpClient(handler);
            var provisioner = new CudaFastRuntimeInstaller(
                client,
                package,
                directory,
                () =>
                {
                    driverProbeCount++;
                    return new(true, "test driver");
                });
            await File.WriteAllBytesAsync(
                provisioner.CacheLibraryPath,
                library,
                TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(
                provisioner.CacheLicensePath,
                "test license",
                TestContext.Current.CancellationToken);

            string result = await provisioner.EnsureDownloadedAsync(
                TextWriter.Null,
                CancellationToken.None);

            Assert.Equal(provisioner.CacheLibraryPath, result);
            Assert.Equal(0, handler.RequestCount);
            Assert.Equal(0, driverProbeCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "CUDA-fast downloads validates and atomically installs cuFFT")]
    public async Task DownloadValidatesAndInstallsPinnedLibrary()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            byte[] library = CreateLibraryBytes();
            byte[] archive = CreateArchive(library);
            CudaFastRuntimePackage package = CreatePackage(archive, library);
            var handler = new BytesHandler(archive);
            using var client = new HttpClient(handler);
            var provisioner = new CudaFastRuntimeInstaller(
                client,
                package,
                directory,
                () => new(true, "test driver"));
            var output = new StringWriter();

            string result = await provisioner.EnsureDownloadedAsync(
                output,
                CancellationToken.None);

            Assert.Equal(provisioner.CacheLibraryPath, result);
            Assert.Equal(
                library,
                await File.ReadAllBytesAsync(result, TestContext.Current.CancellationToken));
            Assert.True(File.Exists(Path.Combine(directory, "install.json")));
            Assert.Equal(
                "test NVIDIA license",
                await File.ReadAllTextAsync(
                    provisioner.CacheLicensePath,
                    TestContext.Current.CancellationToken));
            Assert.Equal(1, handler.RequestCount);
            Assert.Contains("Downloading", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("100%", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("installed", output.ToString(), StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFiles(directory, "*.download"));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "CUDA-fast rejects a cuFFT archive with the wrong SHA-256")]
    public async Task WrongArchiveHashIsRejectedWithoutPublishingLibrary()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            byte[] library = CreateLibraryBytes();
            byte[] archive = CreateArchive(library);
            CudaFastRuntimePackage package = CreatePackage(
                archive,
                library,
                archiveSha256: new string('0', 64));
            using var client = new HttpClient(new BytesHandler(archive));
            var provisioner = new CudaFastRuntimeInstaller(
                client,
                package,
                directory,
                () => new(true, "test driver"));

            InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => provisioner.EnsureDownloadedAsync(TextWriter.Null, CancellationToken.None));

            Assert.Contains("SHA-256", exception.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(provisioner.CacheLibraryPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "CUDA-fast rejects an archive without exactly one cuFFT runtime")]
    public async Task ArchiveWithoutCuFftIsRejected()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            byte[] library = CreateLibraryBytes();
            byte[] archive = CreateArchive(library, "bin/not-cufft.dll");
            CudaFastRuntimePackage package = CreatePackage(archive, library);
            using var client = new HttpClient(new BytesHandler(archive));
            var provisioner = new CudaFastRuntimeInstaller(
                client,
                package,
                directory,
                () => new(true, "test driver"));

            InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => provisioner.EnsureDownloadedAsync(TextWriter.Null, CancellationToken.None));

            Assert.Contains("contained 0", exception.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(provisioner.CacheLibraryPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "CUDA-fast rejects an extracted cuFFT runtime with the wrong hash")]
    public async Task WrongLibraryHashIsRejectedWithoutPublishingLibrary()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            byte[] library = CreateLibraryBytes();
            byte[] archive = CreateArchive(library);
            CudaFastRuntimePackage package = CreatePackage(
                archive,
                library,
                librarySha256: new string('F', 64));
            using var client = new HttpClient(new BytesHandler(archive));
            var provisioner = new CudaFastRuntimeInstaller(
                client,
                package,
                directory,
                () => new(true, "test driver"));

            InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => provisioner.EnsureDownloadedAsync(TextWriter.Null, CancellationToken.None));

            Assert.Contains("extracted cuFFT runtime failed SHA-256", exception.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(provisioner.CacheLibraryPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "CUDA-fast does not download cuFFT when CUDA 13 driver preflight fails")]
    public async Task DriverFailurePreventsDownload()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            byte[] library = CreateLibraryBytes();
            byte[] archive = CreateArchive(library);
            CudaFastRuntimePackage package = CreatePackage(archive, library);
            var handler = new BytesHandler(archive);
            using var client = new HttpClient(handler);
            var provisioner = new CudaFastRuntimeInstaller(
                client,
                package,
                directory,
                () => new(false, "no compatible test GPU"));

            CudaFastBackendUnavailableException exception =
                await Assert.ThrowsAsync<CudaFastBackendUnavailableException>(
                    () => provisioner.EnsureDownloadedAsync(TextWriter.Null, CancellationToken.None));

            Assert.Contains("No runtime was downloaded", exception.Message, StringComparison.Ordinal);
            Assert.Equal(0, handler.RequestCount);
            Assert.False(File.Exists(provisioner.CacheLibraryPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Concurrent CUDA-fast provisioning performs one download")]
    public async Task ConcurrentProvisioningDownloadsOnce()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            byte[] library = CreateLibraryBytes();
            byte[] archive = CreateArchive(library);
            CudaFastRuntimePackage package = CreatePackage(archive, library);
            var handler = new BytesHandler(archive, TimeSpan.FromMilliseconds(100));
            using var client = new HttpClient(handler);
            var first = new CudaFastRuntimeInstaller(
                client,
                package,
                directory,
                () => new(true, "test driver"));
            var second = new CudaFastRuntimeInstaller(
                client,
                package,
                directory,
                () => new(true, "test driver"));

            string[] results = await Task.WhenAll(
                first.EnsureDownloadedAsync(TextWriter.Null, CancellationToken.None),
                second.EnsureDownloadedAsync(TextWriter.Null, CancellationToken.None));

            Assert.All(results, path => Assert.Equal(first.CacheLibraryPath, path));
            Assert.Equal(1, handler.RequestCount);
            Assert.True(first.IsPinnedLibraryValid(first.CacheLibraryPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "CUDA-fast provisioning can be cancelled while waiting for another installer")]
    public async Task WaitingForInstallLockHonorsCancellation()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            byte[] library = CreateLibraryBytes();
            byte[] archive = CreateArchive(library);
            CudaFastRuntimePackage package = CreatePackage(archive, library);
            using var client = new HttpClient(new BytesHandler(archive));
            var provisioner = new CudaFastRuntimeInstaller(
                client,
                package,
                directory,
                () => new(true, "test driver"));
            Directory.CreateDirectory(directory);
            await using FileStream heldLock = new(
                Path.Combine(directory, "install.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => provisioner.EnsureDownloadedAsync(TextWriter.Null, cancellation.Token));

            Assert.False(File.Exists(provisioner.CacheLibraryPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task InterruptedArchiveReadCleansStagingAndASecondAttemptCanInstall()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            byte[] library = CreateLibraryBytes();
            byte[] archive = CreateArchive(library);
            CudaFastRuntimePackage package = CreatePackage(archive, library);
            using var interrupted = new InterruptedArchiveRead(archive[..(archive.Length / 2)]);
            var handler = new BytesHandler(archive, firstAttemptContent: interrupted);
            using var client = new HttpClient(handler);
            var installer = new CudaFastRuntimeInstaller(
                client, package, directory, () => new(true, "test driver"));
            using var cancellation = new CancellationTokenSource();

            Task<string> attempt = installer.EnsureDownloadedAsync(TextWriter.Null, cancellation.Token);
            try
            {
                await interrupted.WaitingForRemainder.Task.WaitAsync(
                    TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.Single(Directory.EnumerateFiles(directory, "*.download"));
                Assert.False(File.Exists(installer.CacheLibraryPath));
            }
            finally
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
            }

            Assert.False(File.Exists(installer.CacheLibraryPath));
            Assert.False(File.Exists(installer.CacheLicensePath));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.download"));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
            Assert.Equal(
                installer.CacheLibraryPath,
                await installer.EnsureDownloadedAsync(TextWriter.Null, TestContext.Current.CancellationToken));
            Assert.Equal(2, handler.RequestCount);
            Assert.True(installer.IsPinnedLibraryValid(installer.CacheLibraryPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "vhsdecode-cuda-runtime-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static byte[] CreateLibraryBytes()
        => Enumerable.Range(0, 65_537).Select(index => (byte)(index * 31)).ToArray();

    private static byte[] CreateArchive(
        byte[] library,
        string entryName = "libcufft/bin/cufft64_12.dll")
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
            using (Stream destination = entry.Open())
            {
                destination.Write(library);
            }

            ZipArchiveEntry license = archive.CreateEntry(
                "libcufft/LICENSE",
                CompressionLevel.Fastest);
            using (Stream licenseDestination = license.Open())
            using (var writer = new StreamWriter(licenseDestination))
            {
                writer.Write("test NVIDIA license");
            }
        }

        return stream.ToArray();
    }

    private static CudaFastRuntimePackage CreatePackage(
        byte[] archive,
        byte[] library,
        string? archiveSha256 = null,
        string? librarySha256 = null)
        => new(
            "test-version",
            new Uri("https://example.invalid/cufft.zip"),
            archive.LongLength,
            archiveSha256 ?? Convert.ToHexString(SHA256.HashData(archive)),
            library.LongLength,
            librarySha256 ?? Convert.ToHexString(SHA256.HashData(library)));

    private sealed class InterruptedArchiveRead(byte[] prefix) : MemoryStream(prefix)
    {
        internal TaskCompletionSource WaitingForRemainder { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Position < Length
                ? base.ReadAsync(buffer, cancellationToken)
                : WaitForCancellation(cancellationToken);

        private async ValueTask<int> WaitForCancellation(CancellationToken cancellationToken)
        {
            WaitingForRemainder.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class BytesHandler(
        byte[] content,
        TimeSpan? delay = null,
        Stream? firstAttemptContent = null) : HttpMessageHandler
    {
        private int _requestCount;

        internal int RequestCount => Volatile.Read(ref _requestCount);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            int attempt = Interlocked.Increment(ref _requestCount);
            if (delay is { } wait)
            {
                await Task.Delay(wait, cancellationToken);
            }

            HttpContent body = attempt == 1 && firstAttemptContent is not null
                ? new StreamContent(firstAttemptContent)
                : new ByteArrayContent(content);
            body.Headers.ContentLength = content.LongLength;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = body };
        }
    }
}
