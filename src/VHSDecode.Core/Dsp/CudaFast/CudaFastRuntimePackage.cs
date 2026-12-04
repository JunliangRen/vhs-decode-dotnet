namespace VHSDecode.Core.Dsp.CudaFast;

internal sealed record CudaFastRuntimePackage(
    string Version,
    Uri DownloadUri,
    long ArchiveSizeBytes,
    string ArchiveSha256,
    long LibrarySizeBytes,
    string LibrarySha256)
{
    internal const string CuFftLibraryName = "cufft64_12.dll";
    internal const string CuFftLicenseName = "LICENSE.txt";

    internal static readonly CudaFastRuntimePackage Pinned = new(
        Version: "12.0.0.15",
        DownloadUri: new Uri(
            "https://developer.download.nvidia.com/compute/cuda/redist/libcufft/windows-x86_64/libcufft-windows-x86_64-12.0.0.15-archive.zip"),
        ArchiveSizeBytes: 212_026_240,
        ArchiveSha256: "4F0E0C019E1B53166BDEAF52C91C333450AE9DD05FBADC77CFFB70A702501B67",
        LibrarySizeBytes: 284_331_040,
        LibrarySha256: "611BA7E40DFAB64B9B5BD35F4AD3593E00A8E93785FBF53160D9398AACD5AC14");
}
