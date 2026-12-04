using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace VHSDecode.Core.Dsp.CudaFast;

internal sealed class CudaFastRuntimeInstaller
{
    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    private readonly HttpClient _httpClient;
    private readonly CudaFastRuntimePackage _package;
    private readonly string _cacheDirectory;
    private readonly Func<CudaFastDriverProbeResult> _driverProbe;

    internal CudaFastRuntimeInstaller(
        HttpClient httpClient,
        CudaFastRuntimePackage package,
        string cacheDirectory,
        Func<CudaFastDriverProbeResult> driverProbe)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _package = package ?? throw new ArgumentNullException(nameof(package));
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        _cacheDirectory = Path.GetFullPath(cacheDirectory);
        _driverProbe = driverProbe ?? throw new ArgumentNullException(nameof(driverProbe));
    }

    internal string CacheLibraryPath => Path.Combine(_cacheDirectory, CudaFastRuntimePackage.CuFftLibraryName);

    internal string CacheLicensePath => Path.Combine(_cacheDirectory, CudaFastRuntimePackage.CuFftLicenseName);

    internal static CudaFastRuntimeInstaller CreateProduction()
        => new(
            SharedHttpClient,
            CudaFastRuntimePackage.Pinned,
            CudaFastRuntimePaths.GetPinnedCacheDirectory(),
            CudaFastDriverProbe.Probe);

    internal bool IsPinnedLibraryValid(string path)
    {
        try
        {
            if (!File.Exists(path) || !File.Exists(CacheLicensePath))
            {
                return false;
            }

            var info = new FileInfo(path);
            if (info.Length != _package.LibrarySizeBytes)
            {
                return false;
            }

            using FileStream stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream))
                .Equals(_package.LibrarySha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal async Task<string> EnsureDownloadedAsync(
        TextWriter output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_cacheDirectory);

        string lockPath = Path.Combine(_cacheDirectory, "install.lock");
        await using FileStream installLock = await AcquireInstallLockAsync(
            lockPath,
            cancellationToken).ConfigureAwait(false);

        if (await IsPinnedLibraryValidAsync(CacheLibraryPath, cancellationToken)
            .ConfigureAwait(false))
        {
            return CacheLibraryPath;
        }

        CudaFastDriverProbeResult driver = _driverProbe();
        if (!driver.IsAvailable)
        {
            throw new CudaFastBackendUnavailableException(
                $"cuFFT was not found and the CUDA 13 driver preflight failed: {driver.Diagnostic} No runtime was downloaded.");
        }

        string uniqueSuffix = Guid.NewGuid().ToString("N");
        string archivePath = Path.Combine(_cacheDirectory, $"cufft-{uniqueSuffix}.download");
        string libraryPath = Path.Combine(_cacheDirectory, $"{CudaFastRuntimePackage.CuFftLibraryName}.{uniqueSuffix}.tmp");
        string licensePath = Path.Combine(_cacheDirectory, $"{CudaFastRuntimePackage.CuFftLicenseName}.{uniqueSuffix}.tmp");
        string metadataPath = Path.Combine(_cacheDirectory, $"install.{uniqueSuffix}.tmp");
        try
        {
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"CUDA-fast cuFFT runtime was not found. Downloading {_package.ArchiveSizeBytes / (1024.0 * 1024.0):F1} MiB from NVIDIA..."));
            await DownloadArchiveAsync(archivePath, output, cancellationToken)
                .ConfigureAwait(false);
            await ValidateFileAsync(
                    archivePath,
                    _package.ArchiveSizeBytes,
                    _package.ArchiveSha256,
                    "downloaded cuFFT archive",
                    cancellationToken)
                .ConfigureAwait(false);
            await ExtractPackageAsync(
                    archivePath,
                    libraryPath,
                    licensePath,
                    cancellationToken)
                .ConfigureAwait(false);
            await ValidateFileAsync(
                    libraryPath,
                    _package.LibrarySizeBytes,
                    _package.LibrarySha256,
                    "extracted cuFFT runtime",
                    cancellationToken)
                .ConfigureAwait(false);

            File.Move(licensePath, CacheLicensePath, overwrite: true);
            File.Move(libraryPath, CacheLibraryPath, overwrite: true);
            var metadata = new
            {
                packageVersion = _package.Version,
                source = _package.DownloadUri.AbsoluteUri,
                archiveSha256 = _package.ArchiveSha256,
                librarySha256 = _package.LibrarySha256,
                installedAtUtc = DateTimeOffset.UtcNow
            };
            await File.WriteAllTextAsync(
                    metadataPath,
                    JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }),
                    cancellationToken)
                .ConfigureAwait(false);
            File.Move(
                metadataPath,
                Path.Combine(_cacheDirectory, "install.json"),
                overwrite: true);
            output.WriteLine($"CUDA-fast cuFFT runtime installed in '{_cacheDirectory}'.");
            return CacheLibraryPath;
        }
        finally
        {
            DeleteTemporaryFile(archivePath);
            DeleteTemporaryFile(libraryPath);
            DeleteTemporaryFile(licensePath);
            DeleteTemporaryFile(metadataPath);
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(30)
        };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("vhs-decode-dotnet", "2"));
        return client;
    }

    private static async Task<FileStream> AcquireInstallLockAsync(
        string path,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous);
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> IsPinnedLibraryValidAsync(
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(path) || !File.Exists(CacheLicensePath))
            {
                return false;
            }

            var info = new FileInfo(path);
            if (info.Length != _package.LibrarySizeBytes)
            {
                return false;
            }

            await using FileStream stream = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken)
                .ConfigureAwait(false);
            return Convert.ToHexString(hash)
                .Equals(_package.LibrarySha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task DownloadArchiveAsync(
        string destinationPath,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _package.DownloadUri);
        using HttpResponseMessage response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long contentLength
            && contentLength != _package.ArchiveSizeBytes)
        {
            throw new InvalidDataException(
                $"NVIDIA cuFFT response length {contentLength} did not match the pinned {_package.ArchiveSizeBytes} bytes.");
        }

        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        await using FileStream destination = new(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        long total = 0;
        int lastReportedPercent = -10;
        try
        {
            while (true)
            {
                int read = await source.ReadAsync(buffer, cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                    .ConfigureAwait(false);
                total = checked(total + read);
                int percent = _package.ArchiveSizeBytes == 0
                    ? 100
                    : checked((int)Math.Min(100, (total * 100) / _package.ArchiveSizeBytes));
                if (percent >= lastReportedPercent + 10 || percent == 100)
                {
                    output.WriteLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"CUDA-fast cuFFT download: {percent}% ({total / (1024.0 * 1024.0):F1}/{_package.ArchiveSizeBytes / (1024.0 * 1024.0):F1} MiB)"));
                    lastReportedPercent = percent;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ExtractPackageAsync(
        string archivePath,
        string destinationPath,
        string licenseDestinationPath,
        CancellationToken cancellationToken)
    {
        await using FileStream archiveStream = new(
            archivePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
        ZipArchiveEntry[] entries = archive.Entries
            .Where(entry => entry.Name.Equals(CudaFastRuntimePackage.CuFftLibraryName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (entries.Length != 1)
        {
            throw new InvalidDataException(
                $"The pinned NVIDIA archive contained {entries.Length} '{CudaFastRuntimePackage.CuFftLibraryName}' entries instead of one.");
        }
        if (entries[0].Length != _package.LibrarySizeBytes)
        {
            throw new InvalidDataException(
                $"The archived cuFFT runtime length {entries[0].Length} did not match the pinned {_package.LibrarySizeBytes} bytes.");
        }

        ZipArchiveEntry[] licenseEntries = archive.Entries
            .Where(entry => entry.Name.Equals("LICENSE", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (licenseEntries.Length != 1
            || licenseEntries[0].Length <= 0
            || licenseEntries[0].Length > 1024 * 1024)
        {
            throw new InvalidDataException(
                "The pinned NVIDIA archive did not contain exactly one bounded LICENSE file.");
        }

        await CopyArchiveEntryAsync(entries[0], destinationPath, cancellationToken)
            .ConfigureAwait(false);
        await CopyArchiveEntryAsync(
                licenseEntries[0],
                licenseDestinationPath,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task CopyArchiveEntryAsync(
        ZipArchiveEntry entry,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        await using Stream source = entry.Open();
        await using FileStream destination = new(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(destination, 1024 * 1024, cancellationToken)
            .ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ValidateFileAsync(
        string path,
        long expectedLength,
        string expectedSha256,
        string description,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (info.Length != expectedLength)
        {
            throw new InvalidDataException(
                $"The {description} was {info.Length} bytes; expected {expectedLength} bytes.");
        }

        await using FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        string actual = Convert.ToHexString(
            await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"The {description} failed SHA-256 validation ({actual}); expected {expectedSha256}.");
        }
    }

    private static void DeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next versioned installation uses unique temporary names.
        }
    }
}
