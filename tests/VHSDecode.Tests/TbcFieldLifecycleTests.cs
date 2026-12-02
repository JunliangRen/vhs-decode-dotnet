using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcFieldLifecycleTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("vhs-field-lifecycle-");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DroppedFieldConsumesOnlyDecodedBudget(bool limitByDecodedFields)
    {
        using DecodeSession session = CreateSession(CliSpecs.Vhs);
        using var acceptance = new TbcSequenceFieldAcceptance(session, retainFields: true,
            requestedFields: 1, limitByDecodedFields);
        TbcDecodedField openingSecond = Field(0, first: false);

        acceptance.CountDecodedField();
        TbcFieldEmissionPlan emission = acceptance.Plan(openingSecond);

        Assert.Empty(emission.Writes);
        Assert.Equal(0, emission.PlannedCountBefore);
        Assert.False(emission.AcceptsLaserDiscState);
        Assert.Equal(1, acceptance.DecodedFieldCount);
        Assert.Equal(0, acceptance.PlannedFieldCount);
        Assert.Equal(!limitByDecodedFields, acceptance.HasFieldBudget);
        Assert.Same(openingSecond, Assert.Single(acceptance.Fields));
    }

    [Fact]
    public void LaserDiscGapAdvancesPlannedOutputWithoutAcceptingDuplicatePhaseState()
    {
        using DecodeSession session = CreateSession(CliSpecs.LaserDisc);
        using var acceptance = new TbcSequenceFieldAcceptance(session, retainFields: false,
            requestedFields: 4, limitByDecodedFields: false);
        TbcDecodedField first = Field(0, first: true);
        TbcDecodedField second = Field(1, first: false);
        TbcDecodedField gap = Field(3, first: false);

        acceptance.CountDecodedField();
        TbcFieldEmissionPlan firstPlan = acceptance.Plan(first);
        acceptance.CountDecodedField();
        TbcFieldEmissionPlan secondPlan = acceptance.Plan(second);
        Assert.True(acceptance.HasFieldBudget);
        acceptance.CountDecodedField();
        TbcFieldEmissionPlan gapPlan = acceptance.Plan(gap);

        Assert.True(firstPlan.AcceptsLaserDiscState);
        Assert.True(secondPlan.AcceptsLaserDiscState);
        Assert.False(gapPlan.AcceptsLaserDiscState);
        Assert.Equal(2, gapPlan.PlannedCountBefore);
        Assert.Collection(gapPlan.Writes,
            fill => Assert.Same(first, fill.Field),
            current =>
            {
                Assert.Same(gap, current.Field);
                Assert.True(current.Decision.IsDuplicateField);
            });
        Assert.Equal(3, acceptance.DecodedFieldCount);
        Assert.Equal(4, acceptance.PlannedFieldCount);
        Assert.False(acceptance.HasFieldBudget);
        Assert.Empty(acceptance.Fields);
    }

    [Fact]
    public void RenderGeometryOwnsItsCoordinatesAndRetainsLookahead()
    {
        using DecodeSession session = CreateSession(CliSpecs.Vhs);
        const int outputFirstLine = 3;
        int required = session.TbcFrameSpec.OutputLineCount + outputFirstLine + 1;
        double[] locations = Enumerable.Range(0, required + 2).Select(line => line * 2560.0).ToArray();
        var measured = new LineLocationResult(locations, new bool[locations.Length]);

        double[] geometry = session.TbcFieldDecoder.RenderLineLocations(measured, outputFirstLine);

        Assert.NotSame(locations, geometry);
        Assert.Equal(locations, geometry);
        measured.Locations[0] = -2;
        Assert.Equal(0, geometry[0]);
        var shortMeasurement = new LineLocationResult(new double[required - 1], new bool[required - 1]);
        Assert.Throws<InvalidOperationException>(() =>
            session.TbcFieldDecoder.RenderLineLocations(shortMeasurement, outputFirstLine));
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private DecodeSession CreateSession(DecodeCommandSpec spec)
        => DecodeSessionFactory.Create(new CommandLineParser().Parse(
            spec, ["--pal", "--threads", "1", "--dsp-backend", "exact", "input.s16",
                Path.Combine(_directory.FullName, "output")]));

    private static TbcDecodedField Field(double diskLocation, bool first)
    {
        var range = new SyncRange(0, 0);
        return new TbcDecodedField(
            StartSample: 0,
            Samples: [],
            LineLocations: new LineLocationResult([], []),
            Timing: new SyncTiming(0, 0, 0, range, range, range),
            SyncThresholdHz: 0,
            MeanLineLength: 0,
            RawPulseCount: 0,
            ClassifiedPulseCount: 0,
            DetectedFirstField: first,
            DetectedFirstFieldConfidence: 100,
            DiskLocation: diskLocation);
    }
}
