using System.Numerics;
using System.Reflection;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RfForegroundInterruptionTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InterruptionWindow = TimeSpan.FromMilliseconds(150);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedOwnedLaserDiscReadWaitsForSeedAndPreservesLaterReadOutcome(bool failLaterRead)
    {
        const int blockLength = 32_768;
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var loaderFailure = new IOException("later RF read failed");
        using var loader = new LaterBlockLoader(failLaterRead ? loaderFailure : null);
        using RfBlockDecodePipeline pipeline = CreatePipeline(loader, blockLength, ownedLaserDisc: true);
        using var decoder = new RfBlockStreamDecoder(pipeline, blockLength, 2, 2, workerThreads: 4);
        int readLength = decoder.BlockStride + 1;
        using var input = new MemoryStream();
        var ownedReader = Assert.IsType<RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader>(
            decoder.TryCreateOwnedImmediateLaserDiscFieldReader());

        // A cold per-instance plan blocks the actual Exact LD seed, without changing
        // the loader or scheduling policy of any other decoder.
        RfDemodulator demodulator = GetPrivateField<RfDemodulator>(pipeline, "_demodulator");
        RfDeemphasis deemphasis = GetPrivateField<RfDeemphasis>(demodulator, "_deemphasis");
        RfDeemphasisFilterPlans plans = GetPrivateField<RfDeemphasisFilterPlans>(deemphasis, "_plans");
        object filterGate = GetPrivateField<object>(plans, "_nonlinearDeemphasisFilterPlanLock");
        using var returned = new ManualResetEventSlim();
        Exception? failure = null;
        bool endOfInput = false;
        var caller = new Thread(() =>
        {
            try
            {
                using RfBlockStreamDecoder.RfDecodedSpanLease? result = ownedReader.Read(
                    input, begin: 0, length: readLength);
                endOfInput = result is null;
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                returned.Set();
            }
        }) { IsBackground = true };

        try
        {
            lock (filterGate)
            {
                caller.Start();
                Assert.True(loader.LaterRead.Wait(WaitLimit, cancellationToken));
                InterruptWhileWaiting(caller);
                Assert.False(returned.Wait(InterruptionWindow, cancellationToken));
                Assert.Equal(0, demodulator.NonlinearDeemphasisFilterPlanBuildCount);
                Assert.Equal(0, decoder.CachedReusableSpanBufferSetCount);
                Assert.Throws<InvalidOperationException>(decoder.InvalidateCachedBlocks);
            }
        }
        finally
        {
            Assert.True(caller.Join(WaitLimit));
            // Let the seed leave its held monitor on the old implementation too.
            Assert.True(SpinWait.SpinUntil(() => demodulator.NonlinearDeemphasisFilterPlanBuildCount == 1, WaitLimit));
        }

        if (failLaterRead)
        {
            Assert.Same(loaderFailure, failure);
        }
        else
        {
            Assert.Null(failure);
            Assert.True(endOfInput);
        }

        Assert.Empty(decoder.BlockCache.RetainedDecodedBlocks);
        Assert.Equal(1, decoder.CachedReusableSpanBufferSetCount);
        loader.AllowLaterBlocks = true;
        using var retry = Assert.IsType<RfBlockStreamDecoder.RfDecodedSpanLease>(ownedReader.Read(input, 0, readLength));
        Assert.Equal(readLength, retry.Span.SampleCount);
        Assert.Equal(0, decoder.CachedReusableSpanBufferSetCount);
        Assert.Equal(2, decoder.BlockCache.RetainedDecodedBlocks.Count());
        retry.Dispose();
        Assert.Equal(1, decoder.CachedReusableSpanBufferSetCount);
    }

    [Fact]
    public async Task InterruptedStagedVhsDisposalRetainsBlocksAndSpanUntilMaterializationFinishes()
    {
        const int blockLength = 16;
        const int stagedBlockCount = 20;
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using var input = new MemoryStream();
        using RfBlockDecodePipeline pipeline = CreatePipeline(new SampleLoader(), blockLength, ownedLaserDisc: false);
        using var decoder = new RfBlockStreamDecoder(pipeline, blockLength, 2, 2, workerThreads: 4);
        using var lease = Assert.IsType<RfBlockStreamDecoder.RfDecodedSpanLease>(
            decoder.ReadVhsStagedLeased(input, 0, stagedBlockCount * decoder.BlockStride));
        var materializer = Assert.IsType<RfBlockStreamDecoder.VhsPayloadMaterializer>(lease.Span.DeferredVhsPayload);
        int createdBlockBuffers = pipeline.CreatedStreamOutputBufferSetCount;
        int cachedBlocks = decoder.BlockCache.RetainedDecodedBlocks.Count();
        Assert.True(createdBlockBuffers > cachedBlocks);
        Array.Fill(lease.Span.Video, double.NaN);

        // The materializer has no external callback in its copy loop. Gate the
        // existing worker slot and run the real copy after releasing the gate.
        FieldInfo workerSlot = GetPrivateFieldInfo(materializer, "_payloadMaterialization");
        MethodInfo materialize = Assert.IsAssignableFrom<MethodInfo>(materializer.GetType().GetMethod(
            "MaterializePayload", BindingFlags.Instance | BindingFlags.NonPublic));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool copied = false;
        Task payload = Task.Run(async () =>
        {
            await release.Task.WaitAsync(WaitLimit, cancellationToken);
            materialize.Invoke(materializer, null);
            copied = lease.Span.Video.All(double.IsFinite);
        }, cancellationToken);
        workerSlot.SetValue(materializer, payload);
        Assert.Same(payload, materializer.BeginMaterialization());

        using var returned = new ManualResetEventSlim();
        Exception? failure = null;
        var disposer = new Thread(() =>
        {
            try
            {
                lease.Dispose();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                returned.Set();
            }
        }) { IsBackground = true };

        disposer.Start();
        try
        {
            InterruptWhileWaiting(disposer);
            Assert.False(returned.Wait(InterruptionWindow, cancellationToken));
            Assert.Equal(0, decoder.CachedReusableSpanBufferSetCount);
            Assert.Equal(0, pipeline.RetainedStreamOutputBufferSetCount);
            Assert.Throws<InvalidOperationException>(decoder.InvalidateCachedBlocks);
        }
        finally
        {
            release.TrySetResult();
            try
            {
                await payload.WaitAsync(WaitLimit, cancellationToken);
            }
            finally
            {
                Assert.True(disposer.Join(WaitLimit));
            }
        }

        Assert.Null(failure);
        Assert.True(copied);
        Assert.Equal(1, decoder.CachedReusableSpanBufferSetCount);
        Assert.Equal(createdBlockBuffers - cachedBlocks, pipeline.RetainedStreamOutputBufferSetCount);
        lease.Dispose();
        Assert.Equal(createdBlockBuffers - cachedBlocks, pipeline.RetainedStreamOutputBufferSetCount);
        decoder.InvalidateCachedBlocks();
        Assert.Equal(createdBlockBuffers, pipeline.RetainedStreamOutputBufferSetCount);
    }

    private static RfBlockDecodePipeline CreatePipeline(IRfSampleLoader loader, int length, bool ownedLaserDisc)
    {
        Complex[] identity = RfDemodulator.IdentityFilter(length);
        double[] ones = Enumerable.Repeat(1.0, length).ToArray();
        var filters = new DecodeFilterSet(
            identity, identity, identity, identity, identity, identity, null,
            ones, ones, ones, ones, ones, ones, null);
        if (!ownedLaserDisc)
        {
            filters = filters with { ChromaBurstSos = [new SosSection(1.0, 0.0, 0.0, 1.0, 0.0, 0.0)] };
        }

        var options = new DecodeFilterOptions(
            LdClipDemodForVideo: ownedLaserDisc,
            NonlinearDeemphasis: ownedLaserDisc
                ? new NonlinearDeemphasisOptions(2_000_000.0, null, 2, -250_000.0, 250_000.0)
                : null);
        return new RfBlockDecodePipeline(loader, filters, 40_000_000.0,
            filterOptions: options, retainRfDiagnosticChannels: ownedLaserDisc);
    }

    internal static void InterruptWhileWaiting(Thread thread)
    {
        Assert.True(SpinWait.SpinUntil(() => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0, WaitLimit));
        thread.Interrupt();
    }

    private static FieldInfo GetPrivateFieldInfo(object target, string name)
        => Assert.IsAssignableFrom<FieldInfo>(target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic));

    private static T GetPrivateField<T>(object target, string name) where T : class
        => Assert.IsAssignableFrom<T>(GetPrivateFieldInfo(target, name).GetValue(target));

    private sealed class SampleLoader : IRfSampleLoader
    {
        public double[] Read(Stream stream, long sample, int readLength)
            => Enumerable.Range(0, readLength).Select(offset => sample + offset + 1.0).ToArray();
    }

    private sealed class LaterBlockLoader(IOException? failure) : IRfSampleLoader, IDisposable
    {
        public ManualResetEventSlim LaterRead { get; } = new();
        public bool AllowLaterBlocks { get; set; }

        public double[]? Read(Stream stream, long sample, int readLength)
        {
            if (sample == 0 || AllowLaterBlocks)
            {
                return Enumerable.Range(0, readLength).Select(offset => sample + offset + 1.0).ToArray();
            }

            LaterRead.Set();
            if (failure is not null)
            {
                throw failure;
            }

            return null;
        }

        public void Dispose() => LaterRead.Dispose();
    }
}
