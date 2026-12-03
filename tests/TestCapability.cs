using Xunit;

namespace VHSDecode.Tests;

internal static class TestCapability
{
    internal static void Require(bool available, bool isRequired, string reason)
    {
        if (isRequired)
            Assert.True(available, reason);
        else
            Assert.SkipUnless(available, reason);
    }
}
