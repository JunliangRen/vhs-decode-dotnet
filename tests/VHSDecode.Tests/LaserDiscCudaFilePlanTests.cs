using System.Globalization;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using Xunit;

namespace VHSDecode.Tests;

public sealed class LaserDiscCudaFilePlanTests
{
    [Theory]
    [InlineData(50, 4, true, false, false, false)]
    [InlineData(51, 4, true, false, true, true)]
    [InlineData(51, 2, true, false, false, false)]
    [InlineData(51, 4, false, false, false, false)]
    [InlineData(51, 4, false, true, true, false)]
    public void OptionalOptimizationsDoNotChangeBasicCudaEligibility(
        int frames, int workers, bool videoOnly, bool hasNativeEfm, bool standard, bool overlapHighPass)
    {
        string[] arguments =
        [
            "--NTSC", "--frequency", "40", "--length", frames.ToString(CultureInfo.InvariantCulture),
            "--threads", workers.ToString(CultureInfo.InvariantCulture), "sample.s16", "output"
        ];
        if (videoOnly)
        {
            arguments = ["--noEFM", .. arguments];
        }

        ParsedCommand command = new CommandLineParser().Parse(CliSpecs.LaserDisc, arguments);
        using DecodeSession session = DecodeSessionFactory.Create(command);
        var plan = LaserDiscCudaFilePlan.Create(session, requiresVideo: videoOnly, hasNativeEfm);

        Assert.Equal(standard, plan.StandardOutput);
        Assert.Equal(overlapHighPass, plan.OverlapHighPass);
        Assert.False(plan.AllowsFirstReadPreparation(session, command, useDefaultEngine: false));
    }

    [Fact]
    public void WritePreEfmKeepsTheOrdinaryFirstRead()
    {
        ParsedCommand command = new CommandLineParser().Parse(CliSpecs.LaserDisc,
            ["--NTSC", "--preEFM", "--length", "51", "--threads", "4", "sample.s16", "output"]);
        using DecodeSession session = DecodeSessionFactory.Create(command);

        var plan = LaserDiscCudaFilePlan.Create(session, requiresVideo: false, hasNativeEfm: true);

        Assert.False(plan.StandardOutput);
        Assert.False(plan.OverlapHighPass);
        Assert.False(plan.AllowsFirstReadPreparation(session, command, useDefaultEngine: true));
    }
}
