using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;
using Xunit;
using Xunit.Sdk;

namespace VHSDecode.Tests;

public sealed class LaserDiscCudaRfWaveTests
{
    private const int BlockLength = 32_768;

    [Theory]
    [InlineData(19, false, true, false, 0)]
    [InlineData(20, false, true, true, 1)]
    [InlineData(20, true, true, false, 0)]
    [InlineData(21, true, true, true, 1)]
    [InlineData(22, false, false, true, 1)]
    [InlineData(23, false, true, false, 0)]
    [InlineData(23, true, true, true, 1)]
    public void VideoWaveUsesOnlyEligibleUnseededMisses(
        int missingCount, bool firstMissWasSeeded, bool canSeek, bool deferVideo, int seekProbes)
    {
        using var stream = new SeekProbeStream(canSeek);
        using var video = new NoVideoDispatch();
        int[] missing = Enumerable.Range(0, missingCount).Select(i => i * 2).ToArray();
        var inputs = new double[missingCount * 2][];
        var wave = LaserDiscCudaRfWave.Start(
            stream, null, video, CancellationToken.None, inputs, missing, firstMissWasSeeded, seedFailed: false);

        Assert.Equal(deferVideo, wave.HasDeferredWork);
        Assert.Equal(deferVideo, wave.DefersVideo);
        Assert.False(wave.DefersEfm);
        Assert.Equal(seekProbes, stream.CanSeekChecks);
        Assert.Equal(deferVideo && canSeek ? inputs.Length : 0, wave.HighPassJobs?.Length ?? 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WavesWithoutDeferredWorkAllocateNothing(bool attachVideo)
    {
        using var stream = new SeekProbeStream(canSeek: true);
        using var video = new NoVideoDispatch();
        ILaserDiscCudaVideo? provider = attachVideo ? video : null;
        var inputs = new double[6][];
        int[] ordinals = [2, 4];
        var warmup = LaserDiscCudaRfWave.Start(
            stream, null, provider, null, inputs, ordinals, firstMissWasSeeded: false, seedFailed: false);
        Assert.False(warmup.HasDeferredWork);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 128; i++)
        {
            var wave = LaserDiscCudaRfWave.Start(
                stream, null, provider, null, inputs, ordinals, firstMissWasSeeded: false, seedFailed: false);
            if (wave.HasDeferredWork)
            {
                throw new XunitException("The CPU wave should have no deferred work.");
            }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(0, stream.CanSeekChecks);
    }

    [Fact]
    public void FailedSeedDoesNotDispatchEfmOrUseVideo()
    {
        using var stream = new SeekProbeStream(canSeek: true);
        using var efm = new StubEfm((_, _) => throw new XunitException("No GPU operation should start."));
        using var video = new NoVideoDispatch();
        var wave = LaserDiscCudaRfWave.Start(stream, efm, video, CancellationToken.None,
            new double[21][], Enumerable.Range(0, 21).ToArray(), firstMissWasSeeded: true, seedFailed: true);

        Assert.False(wave.HasDeferredWork);
        Assert.False(wave.DefersEfm);
        Assert.False(wave.DefersVideo);
        Assert.Equal(0, stream.CanSeekChecks);
        wave.DrainEfm();
    }

    [Fact]
    public void EfmWavePublishesAtTheOriginalMissOrdinals()
    {
        using var stream = new SeekProbeStream(canSeek: true);
        RfPipelineBlock[] blocks = Enumerable.Range(0, 7).Select(_ => CreateBlock()).ToArray();
        short[] seedOutput = new short[BlockLength];
        blocks[1] = CreateBlock(seedOutput);
        RfPipelineBlock[] before = (RfPipelineBlock[])blocks.Clone();
        double[][] inputs = [[], [1.0], [], [3.0], [], [], [6.0]];
        short[] first = new short[BlockLength];
        short[] second = new short[BlockLength];
        using var efm = new StubEfm((providedInputs, ordinals) =>
        {
            Assert.Same(inputs, providedInputs);
            Assert.Equal([3, 6], ordinals);
            return [first, second];
        });
        var wave = LaserDiscCudaRfWave.Start(
            stream, efm, null, null, inputs, [1, 3, 6], firstMissWasSeeded: true, seedFailed: false);

        Assert.True(wave.DefersEfm);
        Assert.False(wave.DefersVideo);
        try
        {
            wave.CompleteEfm(blocks);
            Assert.Same(first, blocks[3].Demodulated.Efm);
            Assert.Same(second, blocks[6].Demodulated.Efm);
            Assert.Same(seedOutput, blocks[1].Demodulated.Efm);
            foreach (int cachedOrSeeded in new[] { 0, 1, 2, 4, 5 })
            {
                Assert.Same(before[cachedOrSeeded], blocks[cachedOrSeeded]);
            }

            RfPipelineBlock firstCompleted = blocks[3];
            wave.CompleteEfm(blocks);
            Assert.Same(firstCompleted, blocks[3]);
        }
        finally
        {
            wave.DrainEfm();
        }

        Assert.Equal(0, stream.CanSeekChecks);
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("wrong-length")]
    [InlineData("already-populated")]
    public void EfmWaveRejectsInvalidResultsBeforePublishingAnyBlock(string fault)
    {
        using var stream = new MemoryStream();
        RfPipelineBlock first = CreateBlock();
        RfPipelineBlock last = CreateBlock(fault == "already-populated" ? new short[BlockLength] : null);
        RfPipelineBlock[] blocks = [first, CreateBlock(), last];
        short[] valid = new short[BlockLength];
        short[][] results = fault switch
        {
            "incomplete" => [valid],
            "wrong-length" => [valid, new short[3]],
            _ => [valid, valid]
        };
        using var efm = new StubEfm((_, _) => results);
        var wave = LaserDiscCudaRfWave.Start(
            stream, efm, null, null, [[], [], []], [0, 2], firstMissWasSeeded: false, seedFailed: false);

        try
        {
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => wave.CompleteEfm(blocks));
            Assert.Contains(fault == "incomplete" ? "incomplete" : "invalid", error.Message, StringComparison.Ordinal);
            Assert.Same(first, blocks[0]);
            Assert.Same(last, blocks[2]);
        }
        finally
        {
            wave.DrainEfm();
        }
    }

    [Fact]
    public void EfmDrainJoinsAcceptedGpuWorkBeforeAllowingInputRelease()
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        using var stream = new MemoryStream();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var draining = new ManualResetEventSlim();
        using var returned = new ManualResetEventSlim();
        using var efm = new StubEfm((inputs, ordinals) =>
        {
            started.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5), cancellation))
            {
                throw new TimeoutException("The test did not release the simulated EFM worker.");
            }
            Assert.Equal(17.0, inputs[ordinals[0]][0]);
            throw new IOException("GPU worker failed while the caller owns a CPU fault.");
        });
        double[][] inputs = [[17.0]];
        var wave = LaserDiscCudaRfWave.Start(
            stream, efm, null, null, inputs, [0], firstMissWasSeeded: false, seedFailed: false);
        var waiter = new Thread(() =>
        {
            draining.Set();
            wave.DrainEfm();
            inputs[0][0] = -1.0;
            returned.Set();
        }) { IsBackground = true };
        waiter.Start();
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(5), cancellation));
            Assert.True(draining.Wait(TimeSpan.FromSeconds(5), cancellation));
            Assert.False(returned.Wait(TimeSpan.FromMilliseconds(80), cancellation));
            Assert.Equal(17.0, inputs[0][0]);
        }
        finally
        {
            release.Set();
            Assert.True(waiter.Join(TimeSpan.FromSeconds(5)));
        }
        Assert.True(returned.IsSet);
        Assert.Equal(-1.0, inputs[0][0]);
    }

    private static RfPipelineBlock CreateBlock(short[]? efm = null) => new([], new([], [], [], [], [], [], efm));

    private sealed class StubEfm(Func<double[][], int[], short[][]> process) : ILaserDiscCudaEfm
    {
        public long ProcessedBlocks => 0;
        public string Diagnostic => "";
        public short[][] Process(double[][] inputs, int[] ordinals, int count)
        {
            Assert.Equal(ordinals.Length, count);
            return process(inputs, ordinals);
        }
        public void Dispose() { }
    }

    private sealed class NoVideoDispatch : ILaserDiscCudaVideo
    {
        public long ProcessedBlocks => 0;
        public LaserDiscCudaVideoChannels[] Process(double[][] rawByBlock, int[] ordinals)
            => throw new XunitException("This test only checks video scheduling.");
        public void Dispose() { }
    }

    private sealed class SeekProbeStream(bool canSeek) : MemoryStream
    {
        public int CanSeekChecks { get; private set; }
        public override bool CanSeek
        {
            get
            {
                CanSeekChecks++;
                return canSeek;
            }
        }
    }
}
