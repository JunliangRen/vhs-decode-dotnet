using System.Runtime.InteropServices;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.Ipp;
using Xunit;

namespace VHSDecode.Tests.Ipp;

public sealed class IppUnixLoaderTests
{
    [Fact(DisplayName = "Required IPP test runs load and initialize the real native runtime")]
    public void RequiredRunsInitializeRealRuntime()
    {
        if (!IppTestRuntime.IsRequired)
        {
            return;
        }

        IppRuntimeInfo info = IppRuntime.ProbeRequired();
        Assert.Equal(0x0001_0004U, info.AbiVersion);
        Assert.NotEmpty(info.IppVersion);
        if (OperatingSystem.IsMacOS())
        {
            Assert.StartsWith("2021.9.1", info.IppVersion, StringComparison.Ordinal);
            Assert.Equal(2021, info.IppMajor);
            Assert.Equal(9, info.IppMinor);
            Assert.Equal(1, info.IppUpdate);
            Assert.True(info.SupportsAtan2);
        }
        using var fft = new IppRealFft(8);
        Assert.Equal(5, fft.SpectrumLength);
    }

    [Theory(DisplayName = "Unix IPP loader distinguishes export, ABI, layout, and initialization failures")]
    [InlineData("missing_export", IppBackendFailureKind.MissingExport, "vhsdecode_ipp_fft32_create")]
    [InlineData("wrong_abi", IppBackendFailureKind.AbiVersionMismatch, "0x00010005")]
    [InlineData("wrong_info_abi", IppBackendFailureKind.AbiVersionMismatch, "runtime-info reports ABI")]
    [InlineData("wrong_size", IppBackendFailureKind.AbiVersionMismatch, "239")]
    [InlineData("runtime_rejected", IppBackendFailureKind.RuntimeRejected, "fixture runtime rejected")]
    [InlineData("init_rejected", IppBackendFailureKind.RuntimeRejected, "initialization failed")]
    public void LoaderReportsSpecificFailure(string fixture, IppBackendFailureKind kind, string diagnostic)
    {
        RequireUnixX64();
        IppBackendUnavailableException error = Assert.Throws<IppBackendUnavailableException>(
            () => IppRuntime.ProbeRequiredForLibraryName(FixturePath(fixture)));
        Assert.Equal(kind, error.FailureKind);
        Assert.Contains(diagnostic, error.Detail, StringComparison.Ordinal);
    }

    [Theory(DisplayName = "Unix IPP probes accept success and nonfatal CPU warnings without poisoning the real probe")]
    [InlineData("valid")]
    [InlineData("warning")]
    public void LoaderAcceptsValidRuntimeAndWarnings(string fixture)
    {
        RequireUnixX64();
        IppRuntimeInfo info = IppRuntime.ProbeRequiredForLibraryName(FixturePath(fixture));
        Assert.Equal("loader-fixture", info.IppName);
        Assert.Equal(0x0001_0004U, info.AbiVersion);
        if (IppTestRuntime.IsRequired)
        {
            Assert.NotEqual(info.IppName, IppRuntime.ProbeRequired().IppName);
        }
    }

    [Fact(DisplayName = "An invalid native IPP library produces a controlled loader failure")]
    public void InvalidLibraryFailsWithoutNativeCrash()
    {
        RequireUnixX64();
        string path = Path.Combine(Path.GetTempPath(), $"vhsdecode-invalid-ipp-{Guid.NewGuid():N}{LibraryExtension}");
        try
        {
            File.WriteAllText(path, "Invalid native library.\r\n");
            IppBackendUnavailableException error = Assert.Throws<IppBackendUnavailableException>(
                () => IppRuntime.ProbeRequiredForLibraryName(path));
            Assert.Equal(IppBackendFailureKind.NativeLibraryNotFound, error.FailureKind);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void RequireUnixX64()
    {
        Assert.SkipUnless((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            && RuntimeInformation.ProcessArchitecture == Architecture.X64,
            "The IPP loader fixtures require Linux or macOS x64.");
        Assert.SkipUnless(!OperatingSystem.IsMacOS() || IppTestRuntime.IsRequired,
            "Build the Intel macOS IPP fixtures and set VHSDECODE_REQUIRE_IPP=1.");
    }

    private static string LibraryExtension => OperatingSystem.IsMacOS() ? ".dylib" : ".so";

    private static string FixturePath(string name)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "ipp-probe-fixtures", $"libipp_probe_{name}{LibraryExtension}");
        Assert.True(File.Exists(path), $"Missing native loader fixture: {path}");
        return path;
    }
}
