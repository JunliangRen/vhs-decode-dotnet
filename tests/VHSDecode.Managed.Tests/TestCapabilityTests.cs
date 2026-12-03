using Xunit;
using Xunit.Sdk;

namespace VHSDecode.Tests;

public sealed class TestCapabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AvailableCapabilityRunsRegardlessOfPolicy(bool isRequired)
    {
        TestCapability.Require(available: true, isRequired, "available");
    }

    [Fact]
    public void UnavailableOptionalCapabilityReportsASkip()
    {
        SkipException? skip = null;
        try
        {
            TestCapability.Require(available: false, isRequired: false, "test fixture is missing");
        }
        catch (SkipException exception)
        {
            skip = exception;
        }

        Assert.NotNull(skip);
        Assert.Contains("test fixture is missing", skip.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnavailableRequiredCapabilityFailsWithTheReason()
    {
        var failure = Assert.Throws<TrueException>(
            () => TestCapability.Require(available: false, isRequired: true, "test fixture is missing"));

        Assert.Contains("test fixture is missing", failure.Message, StringComparison.Ordinal);
    }
}
