using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcFieldTimingTests
{
    [Theory]
    [InlineData("PAL", 5, 313, 312, 313, 328, 329)]
    [InlineData("NTSC", 6, 263, 263, 262, 273, 273)]
    public void FieldGeometryPreservesReadAndRenderedLineCounts(
        string system, int equalizingPulses, int outputLines, int firstLines, int secondLines,
        int firstProcessedLines, int secondProcessedLines)
    {
        var geometry = new TbcFieldGeometry("ld", system, equalizingPulses, outputLines);

        Assert.Equal([firstLines, secondLines], geometry.FieldLines);
        Assert.Equal(outputLines, geometry.FieldLineCount(null));
        Assert.Equal(firstLines, geometry.FieldLineCount(true));
        Assert.Equal(secondLines, geometry.FieldLineCount(false));
        Assert.Equal(firstProcessedLines, geometry.ProcessedLineCount(true, decodeLaserDiscVbi: true));
        Assert.Equal(secondProcessedLines, geometry.ProcessedLineCount(false, decodeLaserDiscVbi: true));
    }

    [Theory]
    [InlineData("PAL", 5, 313, true, 39_525)]
    [InlineData("PAL", 5, 313, false, 39_653)]
    [InlineData("NTSC", 6, 263, true, 33_125)]
    [InlineData("NTSC", 6, 263, false, 33_253)]
    public void PriorHsyncProjectionUsesTheFormatSpecificFieldLengthAndRoundsHalfAwayFromZero(
        string system, int equalizingPulses, int lines, bool firstField, int expected)
    {
        var geometry = new TbcFieldGeometry("vhs", system, equalizingPulses, lines);
        double? projected = TbcPreviousFieldSync.EstimateFirstHSync(
            geometry, previousFirstHSyncLocation: 100.5, previousFirstHSyncReadLocation: 12_000,
            spanStartSample: 12_512, meanLineLength: 128.0, isFirstField: firstField);

        Assert.Equal((double)expected, projected);
    }

    [Theory]
    [InlineData("cvbs", 30.25)]
    [InlineData("ld", 60.75)]
    public void PriorLine0PrefersItsOwnFormatEndLineAndPreservesTheExactFraction(string decodeType, double expected)
    {
        var geometry = new TbcFieldGeometry(decodeType, "PAL", 5, 313);
        var history = new TbcFieldSyncHistory(geometry);
        TbcFieldSyncSnapshot previous = history.Capture() with
        {
            PreviousFirstHSyncLocation = 500.0,
            PreviousFirstHSyncReadLocation = 0,
            PreviousSyncConfidence = 80,
            PreviousLaserDiscPalEndLineAbsoluteSample = 100_060.75,
            PreviousCvbsEndLineAbsoluteSample = 100_030.25,
            PreviousDetectedFirstField = false,
            PreviousHSyncDifference = 0.125
        };
        history.Restore(previous);

        Line0Resolution? candidate = TbcPreviousFieldSync.TryEstimateLine0(
            geometry, history.Capture(), [], spanStartSample: 100_000, meanLineLength: 128.0,
            currentFieldLines: 312, isFirstField: true);

        Assert.NotNull(candidate);
        Assert.Equal(expected, candidate.Location);
        Assert.True(candidate.UsedPreviousEstimate);
        Assert.Equal(70, candidate.InitialSyncConfidence);
        Assert.Equal(previous, history.Capture());
    }

    [Theory]
    [InlineData("cvbs", false, true, true, false)]
    [InlineData("cvbs", true, false, true, false)]
    [InlineData("ld", false, false, false, true)]
    public void ResetClearsOnlyTheSelectedFormatContext(
        string decodeType, bool useCvbsReceiver, bool keepsCadence, bool keepsPalEnd, bool keepsCvbsEnd)
    {
        var history = new TbcFieldSyncHistory(new TbcFieldGeometry(decodeType, "PAL", 5, 313));
        var original = new TbcFieldSyncSnapshot(
            260.0, 10_000, 80, 30_000.5, 40_000.5, true, 0.125);
        history.Restore(original);

        if (decodeType == "cvbs")
        {
            history.DiscardCvbsContext(useCvbsReceiver);
        }
        else
        {
            history.DiscardLaserDiscContext();
        }

        Assert.Equal(new TbcFieldSyncSnapshot(
            null, null, null,
            keepsPalEnd ? original.PreviousLaserDiscPalEndLineAbsoluteSample : null,
            keepsCvbsEnd ? original.PreviousCvbsEndLineAbsoluteSample : null,
            keepsCadence ? original.PreviousDetectedFirstField : null,
            -1.0), history.Capture());
    }

    [Fact]
    public void ReceiverReadOffsetFollowsTheVerticalLeadInEvenWhenLineLocationsDisagree()
    {
        var geometry = new TbcFieldGeometry("cvbs", "PAL", 5, 313);
        var readPosition = new TbcFieldReadPosition(
            geometry, nominalLineLength: 128.0, inputBlockCutSamples: 7, useCvbsReceiver: true);
        double[] lineLocations = new double[313];
        lineLocations[306] = 999_999.0;

        double offset = readPosition.NextOffsetSamples(
            [], lineLocations, double.NaN, line0Location: 30.25, meanLineLength: 128.0,
            currentFieldLines: 312, isFirstField: true);

        Assert.Equal(38_309.25, offset);
    }

    [Theory]
    [InlineData(12_000.5, 12_007.5)]
    [InlineData(0.0, 38_437.25)]
    [InlineData(double.NaN, 38_437.25)]
    public void NonReceiverReadOffsetUsesTheLastUsableLineBeforeTheEstimatedFallback(
        double fallbackLineLocation, double expected)
    {
        var geometry = new TbcFieldGeometry("ld", "NTSC", 6, 307);
        var readPosition = new TbcFieldReadPosition(
            geometry, nominalLineLength: 128.0, inputBlockCutSamples: 7, useCvbsReceiver: false);
        double[] lineLocations = new double[307];
        lineLocations[300] = fallbackLineLocation;

        double offset = readPosition.NextOffsetSamples(
            [], lineLocations, double.NaN, line0Location: 30.25, meanLineLength: 128.0,
            currentFieldLines: 307, isFirstField: true);

        Assert.Equal(expected, offset);
    }
}
