using System.Diagnostics.CodeAnalysis;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.Ipp;
using Xunit;

namespace VHSDecode.Tests;

internal static class IppTestRuntime
{
    internal static bool IsRequired
        => Environment.GetEnvironmentVariable("VHSDECODE_REQUIRE_IPP") == "1";

    internal static IppRuntimeInfo Require()
    {
        Assert.SkipUnless(TryProbe(out IppRuntimeInfo? info), "Intel IPP runtime is unavailable.");
        return info!;
    }

    internal static bool TryProbe([NotNullWhen(true)] out IppRuntimeInfo? info)
    {
        if (IsRequired)
        {
            info = IppRuntime.ProbeRequired();
            return true;
        }

        return IppRuntime.TryProbe(out info);
    }
}
