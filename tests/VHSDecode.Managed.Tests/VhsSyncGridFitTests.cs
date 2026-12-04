using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class VhsSyncGridFitTests
{
    [Fact]
    public void MadFallbackKeepsTheExactBoundaryAndCompactsAllCandidateValuesInOrder()
    {
        const int candidateCount = 10;
        int[] falls = Enumerable.Range(0, candidateCount).Select(index => 20 + index * 115).ToArray();
        int[] rises = falls.Select(fall => fall + 40).ToArray();
        double[] tips = Enumerable.Repeat(-40.0, candidateCount).ToArray();
        double[] porches = Enumerable.Range(0, candidateCount).Select(index => (double)index).ToArray();
        int[] expectedFalls = falls.Where((_, index) => index != 5).ToArray();
        int[] expectedRises = rises.Where((_, index) => index != 5).ToArray();
        var workspace = new VhsSyncWorkspace();
        tips[4] = -42.5;
        tips[5] = Math.BitDecrement(-42.5);

        bool fit = VhsSyncGridFitter.TryFit(falls, rises, tips, porches, 100, workspace, out VhsSyncFittedGrid grid);

        Assert.True(fit);
        Assert.Equal(9, grid.CandidateCount);
        Assert.Equal(expectedFalls, falls[..grid.CandidateCount]);
        Assert.Equal(expectedRises, rises[..grid.CandidateCount]);
        Assert.Equal([0.0, 1.0, 2.0, 3.0, 4.0, 6.0, 7.0, 8.0, 9.0], porches[..grid.CandidateCount]);
        Assert.Equal(-42.5, tips[4]);
        Assert.Equal(
            BitConverter.DoubleToInt64Bits((-42.5 + 8 * -40.0) * (1.0 / 9.0)),
            BitConverter.DoubleToInt64Bits(grid.SyncTipLevel));
        Assert.Equal(
            BitConverter.DoubleToInt64Bits(40.0 * (1.0 / 9.0)),
            BitConverter.DoubleToInt64Bits(grid.BackPorchLevel));
        Assert.All(grid.Selection[..grid.CandidateCount], selected => Assert.True(selected));
    }

    [Fact]
    public void PositiveMadUsesTheUpperMedianAndKeepsTheExactAmplitudeLimit()
    {
        double[] tips = [0, 0, 0, 0, 0, 0, 0, 10, 10, 10, 10, 10, 35, Math.BitIncrement(35.0)];
        int[] falls = Enumerable.Range(0, tips.Length).Select(index => 20 + 115 * index).ToArray();
        int[] rises = falls.Select(fall => fall + 40).ToArray();
        double[] porches = Enumerable.Repeat(24.0, tips.Length).ToArray();

        bool fit = VhsSyncGridFitter.TryFit(
            falls, rises, tips, porches, 100, new VhsSyncWorkspace(), out VhsSyncFittedGrid grid);

        // The upper medians are 10 for the tips and 10 for the deviations.
        // 35 equals the 2.5-MAD upper limit; the next representable value is outside.
        Assert.True(fit);
        Assert.Equal(13, grid.CandidateCount);
        Assert.Equal(35.0, tips[12]);
        Assert.All(grid.Selection[..grid.CandidateCount], selected => Assert.True(selected));
        Assert.Equal(
            BitConverter.DoubleToInt64Bits(85.0 * (1.0 / 13.0)),
            BitConverter.DoubleToInt64Bits(grid.SyncTipLevel));
    }

    [Fact]
    public void ReusedWorkspaceClearsAFormerSelectionAndIgnoresPooledArrayTails()
    {
        var workspace = new VhsSyncWorkspace();
        const int candidateCount = 9;
        int[] falls = Enumerable.Range(0, candidateCount).Select(index => 20 + 115 * index).ToArray();
        int[] rises = falls.Select(fall => fall + 40).ToArray();
        var tips = workspace.EnsureCandidateSyncLevels(16);
        var porches = workspace.EnsureCandidatePorchLevels(16);
        tips.AsSpan().Fill(double.NaN);
        porches.AsSpan().Fill(double.PositiveInfinity);
        tips.AsSpan(0, candidateCount).Fill(-40.0);
        porches.AsSpan(0, candidateCount).Fill(12.0);
        Assert.True(VhsSyncGridFitter.TryFit(falls, rises, tips, porches, 100, workspace, out VhsSyncFittedGrid first));
        Assert.True(first.Selection[8]);

        falls[8] += 51;
        rises[8] += 51;
        porches[8] = 999.0;
        bool fit = VhsSyncGridFitter.TryFit(falls, rises, tips, porches, 100, workspace, out VhsSyncFittedGrid second);

        Assert.True(fit);
        Assert.Equal(candidateCount, second.CandidateCount);
        Assert.Same(first.Selection, second.Selection);
        Assert.False(second.Selection[8]);
        Assert.Equal(-40.0, second.SyncTipLevel);
        Assert.Equal(12.0, second.BackPorchLevel);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingGridReturnsNoFitForInsufficientSupportAndNonFiniteLevels(bool useNaNs)
    {
        int[] falls = Enumerable.Range(0, 7).Select(index => 20 + index * 115).ToArray();
        int[] rises = falls.Select(fall => fall + 40).ToArray();
        double[] tips = Enumerable.Repeat(useNaNs ? double.NaN : -40.0, falls.Length).ToArray();
        var workspace = new VhsSyncWorkspace();

        Assert.False(VhsSyncGridFitter.TryFit(falls, rises, tips, new double[falls.Length], 100, workspace, out _));
    }

    [Fact]
    public void OrderedPreciseScanPairsAcrossWorkerBoundariesAndIgnoresStaleRanges()
    {
        List<int>[] crossings =
        [
            [~5, 100],
            [~110, 151, ~162, 200],
            [~210, 300, 400, ~416, 500],
            [~510, 600, ~610]
        ];
        var grid = new VhsSyncFittedGrid(1, [true], 100.0, 5.0, -40.0, 0.0);
        List<int> falls = [];
        List<int> rises = [];

        Assert.True(VhsSyncEdgeDetector.TryAppendOrderedPreciseEdges(
            (crossings, WorkerCount: 3, Overflowed: false), [100], grid, falls, rises));

        Assert.Equal([100, 200, 400], falls);
        Assert.Equal([110, 210, 416], rises);
    }

    [Fact]
    public void OverflowRejectsAllBufferedEdgesBeforeTheSerialFallback()
    {
        List<int>[] crossings = [[100], [~110]];
        var grid = new VhsSyncFittedGrid(1, [true], 100.0, 5.0, -40.0, 0.0);
        List<int> falls = [0];
        List<int> rises = [10];

        Assert.False(VhsSyncEdgeDetector.TryAppendOrderedPreciseEdges(
            (crossings, WorkerCount: 2, Overflowed: true), [100], grid, falls, rises));

        Assert.Equal([0], falls);
        Assert.Equal([10], rises);
    }
}
