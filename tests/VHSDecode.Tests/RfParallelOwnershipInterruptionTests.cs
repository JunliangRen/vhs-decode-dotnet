using System.Collections.Concurrent;
using System.Numerics;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;
using Xunit;

namespace VHSDecode.Tests;

[Collection(RfBlockCacheConcurrencyCollection.Name)]
public sealed class RfParallelOwnershipInterruptionTests
{
    private const int BlockLength = 16;
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InterruptionWindow = TimeSpan.FromMilliseconds(150);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedDecodeWaitsForBorrowedBuffersAndKeepsItsPrimaryFailure(bool failSibling)
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        using var input = new MemoryStream();
        using var loader = new ReusableLoader(returnZeros: true);
        using var siblingStarted = new ManualResetEventSlim();
        using var releaseSibling = new ManualResetEventSlim();
        using var callerFinishing = new ManualResetEventSlim();
        using var returned = new ManualResetEventSlim();
        var siblingFailure = new IOException("The parallel RF sibling failed.");
        Thread? caller = null;
        bool gateEnabled = true;
        using var pipeline = CreatePipeline(loader, (_, _) =>
        {
            if (!gateEnabled)
            {
                return;
            }

            if (ReferenceEquals(Thread.CurrentThread, caller))
            {
                if (!siblingStarted.Wait(WaitLimit, cancellation))
                {
                    throw new TimeoutException("The RF worker did not start.");
                }

                callerFinishing.Set();
                return;
            }

            siblingStarted.Set();
            if (!releaseSibling.Wait(WaitLimit, cancellation))
            {
                throw new TimeoutException("The RF worker was not released.");
            }

            if (failSibling)
            {
                throw siblingFailure;
            }
        });
        using var decoder = new RfBlockStreamDecoder(
            pipeline, BlockLength, blockCut: 2, blockCutEnd: 2, workerThreads: 2);
        int length = decoder.BlockStride * 2;
        Exception? failure = null;
        caller = new Thread(() =>
        {
            try
            {
                using var lease = decoder.ReadLeased(input, begin: 0, length);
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

        caller.Start();
        try
        {
            Assert.True(callerFinishing.Wait(WaitLimit, cancellation));
            RfForegroundInterruptionTests.InterruptWhileWaiting(caller);
            Assert.False(returned.Wait(InterruptionWindow, cancellation));
            Assert.Throws<InvalidOperationException>(decoder.InvalidateCachedBlocks);
            Assert.Equal(2, loader.OutstandingCount);
            Assert.Equal(0, pipeline.RetainedStreamOutputBufferSetCount);
            Assert.Equal(0, decoder.CachedReusableSpanBufferSetCount);
        }
        finally
        {
            releaseSibling.Set();
            Assert.True(caller.Join(WaitLimit));
        }

        Assert.IsType<ThreadInterruptedException>(failure);
        Assert.Empty(decoder.BlockCache.RetainedDecodedBlocks);
        Assert.Equal(0, loader.OutstandingCount);
        Assert.Equal(2, loader.ReturnCount);
        Assert.Equal(2, pipeline.RetainedStreamOutputBufferSetCount);
        Assert.Equal(1, decoder.CachedReusableSpanBufferSetCount);

        gateEnabled = false;
        using var retry = Assert.IsType<RfBlockStreamDecoder.RfDecodedSpanLease>(
            decoder.ReadLeased(input, 0, length));
        Assert.Equal(length, retry.Span.SampleCount);
        Assert.Equal(4, loader.ReturnCount);
        Assert.Equal(2, pipeline.CreatedStreamOutputBufferSetCount);
        Assert.Equal(2, decoder.BlockCache.RetainedDecodedBlocks.Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedPrefetchWaitDrainsProducerBeforeReleasingItsStream(bool invalidate)
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        const int stride = BlockLength - 4;
        using var input = new MemoryStream();
        using var loader = new ReusableLoader(blockedSample: 3 * stride);
        using var pipeline = CreatePipeline(loader);
        using var decoder = new RfBlockStreamDecoder(
            pipeline, BlockLength, blockCut: 2, blockCutEnd: 2, workerThreads: 4, prefetchBlocks: 2);
        RfDecodedSpan original = Assert.IsType<RfDecodedSpan>(decoder.Read(input, 0, 2 * stride));
        using var returned = new ManualResetEventSlim();
        Exception? failure = null;
        var caller = new Thread(() =>
        {
            try
            {
                if (invalidate)
                {
                    decoder.InvalidateCachedBlocks();
                }
                else
                {
                    using var lease = decoder.ReadLeased(input, 3 * stride, stride);
                }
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

        int cancellationCount = decoder.PrefetchCancellationCount;
        Assert.True(loader.Blocked.Wait(WaitLimit, cancellation));
        caller.Start();
        try
        {
            if (invalidate)
            {
                Assert.True(SpinWait.SpinUntil(
                    () => decoder.PrefetchCancellationCount > cancellationCount, WaitLimit));
            }

            RfForegroundInterruptionTests.InterruptWhileWaiting(caller);
            Assert.True(SpinWait.SpinUntil(
                () => decoder.PrefetchCancellationCount > cancellationCount, WaitLimit));
            Assert.False(returned.Wait(InterruptionWindow, cancellation));
            Assert.Throws<InvalidOperationException>(decoder.InvalidateCachedBlocks);
        }
        finally
        {
            loader.Release();
            Assert.True(caller.Join(WaitLimit));
        }

        if (invalidate)
        {
            Assert.Null(failure);
        }
        else
        {
            Assert.IsType<ThreadInterruptedException>(failure);
        }

        Assert.Equal(0, loader.OutstandingCount);
        RfDecodedSpan retry = Assert.IsType<RfDecodedSpan>(decoder.Read(input, 0, 2 * stride));
        Assert.Equal(original.Video, retry.Video);
        Assert.Equal(original.VideoLowPass, retry.VideoLowPass);
        decoder.InvalidateCachedBlocks();
        Assert.Equal(0, loader.OutstandingCount);
        Assert.Equal(pipeline.CreatedStreamOutputBufferSetCount, pipeline.RetainedStreamOutputBufferSetCount);
    }

    private static RfBlockDecodePipeline CreatePipeline(
        IRfSampleLoader loader, Action<string, string>? diagnosticLogger = null)
    {
        Complex[] identity = RfDemodulator.IdentityFilter(BlockLength);
        double[] ones = Enumerable.Repeat(1.0, BlockLength).ToArray();
        var filters = new DecodeFilterSet(
            identity, identity, identity, identity, identity, identity, null,
            ones, ones, ones, ones, ones, ones, null)
        {
            VhsEnvelopeSos = [new SosSection(1.0, 0.0, 0.0, 1.0, 0.0, 0.0)]
        };
        return new RfBlockDecodePipeline(
            loader, filters, sampleRateHz: 16.0,
            filterOptions: new DecodeFilterOptions(FmDemodulatorMode: RfFmDemodulatorMode.VhsRustApproximation),
            diagnosticLogger: diagnosticLogger, retainRfDiagnosticChannels: false);
    }

    private sealed class ReusableLoader(bool returnZeros = false, int? blockedSample = null)
        : IReusableRfSampleLoader, IDisposable
    {
        private readonly ConcurrentDictionary<double[], byte> _borrowed = new(ReferenceEqualityComparer.Instance);
        private readonly ManualResetEventSlim _release = new();
        private int _gateUsed;
        private int _returned;

        internal ManualResetEventSlim Blocked { get; } = new();

        internal int OutstandingCount => _borrowed.Count;

        internal int ReturnCount => Volatile.Read(ref _returned);

        public bool ReuseForSequentialDecode => true;

        public double[] Read(Stream stream, long sample, int readLength) =>
            throw new InvalidOperationException("The stream decode should use reusable input.");

        public double[] ReadReusable(Stream stream, long sample, int readLength)
        {
            if (sample == blockedSample && Interlocked.Exchange(ref _gateUsed, 1) == 0)
            {
                Blocked.Set();
                if (!_release.Wait(WaitLimit))
                {
                    throw new TimeoutException("The RF producer was not released.");
                }
            }

            var buffer = new double[readLength];
            if (!returnZeros)
            {
                for (int i = 0; i < buffer.Length; i++)
                {
                    buffer[i] = sample + i;
                }
            }

            Assert.True(_borrowed.TryAdd(buffer, 0));
            return buffer;
        }

        public void ReturnReusable(double[] buffer)
        {
            Assert.True(_borrowed.TryRemove(buffer, out _));
            Interlocked.Increment(ref _returned);
        }

        internal void Release() => _release.Set();

        public void Dispose()
        {
            Blocked.Dispose();
            _release.Dispose();
        }
    }
}
