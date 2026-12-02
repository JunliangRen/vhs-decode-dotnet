using System.Numerics;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RfBlockOutputWindowTests
{
    private const int BlockLength = 16;
    private const int BlockCut = 3;
    private const int BlockCutEnd = 2;
    private const int BlockStride = BlockLength - BlockCut - BlockCutEnd;

    [Theory]
    [InlineData(0, 11, 0, 0, 0, 11)]
    [InlineData(10, 2, 0, 1, 10, 22)]
    [InlineData(11, 11, 1, 1, 0, 11)]
    [InlineData(21, 13, 1, 3, 10, 33)]
    public void ReadWindowUsesExclusiveEndpoints(
        long start, int length, long first, long last, int offset, int decodedSamples)
    {
        var window = new RfReadWindow(start, length, BlockStride);

        Assert.Equal(first, window.FirstBlock);
        Assert.Equal(last, window.LastBlock);
        Assert.Equal(offset, window.Offset);
        Assert.Equal(decodedSamples, window.DecodedSampleCount);
    }

    [Fact]
    public void ReadWindowRejectsOverflowOfItsExclusiveEnd()
        => Assert.Throws<OverflowException>(() => new RfReadWindow(long.MaxValue - 1, 2, BlockStride));

    [Fact]
    public void TypedCopiesClipBothSidesAndPreserveSampleValues()
    {
        var window = new RfBlockOutputWindow(BlockLength, BlockCut, BlockStride);
        float[] first = Enumerable.Range(0, BlockLength).Select(static i => i * 0.25f).ToArray();
        float[] second = Enumerable.Range(100, BlockLength).Select(static i => i * 0.25f).ToArray();
        second[BlockCut] = -0.0f;
        var widened = new double[9];
        window.CopyTrimmedWindow(first, widened, blockDestinationOffset: 0, windowOffset: 9);
        window.CopyTrimmedWindow(second, widened, blockDestinationOffset: BlockStride, windowOffset: 9);
        float[] expected = [.. first[12..14], .. second[3..10]];

        Assert.Equal(expected.Select(static x => BitConverter.DoubleToInt64Bits(x)),
            widened.Select(BitConverter.DoubleToInt64Bits));

        double[] precise = second.Select(static x => (double)x / 3.0).ToArray();
        var narrowed = new float[9];
        window.CopyTrimmedWindow(precise, narrowed, blockDestinationOffset: BlockStride, windowOffset: 9);
        Assert.Equal(precise[3..10].Select(static x => BitConverter.SingleToInt32Bits((float)x)),
            narrowed[2..].Select(BitConverter.SingleToInt32Bits));

        byte[] mask = Enumerable.Range(0, BlockLength).Select(static i => (byte)i).ToArray();
        var clipped = new byte[9];
        window.CopyTrimmedMaskWindow(mask, clipped, blockDestination: BlockStride, offset: 9);
        Assert.Equal(new byte[] { 0, 0, 3, 4, 5, 6, 7, 8, 9 }, clipped);
    }

    [Fact]
    public void HighPassDelayAndOmittedEnvelopeKeepTheSameValidation()
    {
        var window = new RfBlockOutputWindow(BlockLength, BlockCut, BlockStride);
        double[] source = Enumerable.Range(0, BlockLength).Select(static i => (double)i).ToArray();
        double[] output = [-1, -1, -1];

        window.CopyTrimmedWindow(source, output, 0, 3, copyOutput: false);
        Assert.Equal(new double[] { -1, -1, -1 }, output);
        window.CopyTrimmedWindow(source, output, 0, 3, sourceOffset: 1);
        Assert.Equal(new double[] { 4, 5, 6 }, output);
        Assert.Throws<ArgumentException>("source",
            () => window.CopyTrimmedWindow(new double[15], output, 0, 99, copyOutput: false));
        Assert.Throws<InvalidOperationException>(
            () => window.CopyTrimmedWindow(source, output, 0, 99, sourceOffset: 6));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void StreamReadsClipWindowsAndKeepHeldBuffersIndependent(int workers)
    {
        using var input = new MemoryStream();
        using RfBlockDecodePipeline pipeline = CreatePipeline(new ScriptedLoader());
        using var decoder = new RfBlockStreamDecoder(pipeline, BlockLength, BlockCut, BlockCutEnd, workers);
        using var held = Assert.IsType<RfBlockStreamDecoder.RfDecodedSpanLease>(
            decoder.ReadLeased(input, begin: 8, length: 17));
        double[] expectedHeld = Enumerable.Range(11, 17).Select(static i => (double)i).ToArray();
        using var later = Assert.IsType<RfBlockStreamDecoder.RfDecodedSpanLease>(
            decoder.ReadLeased(input, begin: 19, length: 17));

        Assert.Equal(expectedHeld, held.Span.Input);
        Assert.Equal(Enumerable.Range(22, 17).Select(static i => (double)i), later.Span.Input);
        Assert.NotSame(held.Span.Input, later.Span.Input);
        Assert.Equal(0, decoder.CachedReusableSpanBufferSetCount);

        held.Dispose();
        using var reused = Assert.IsType<RfBlockStreamDecoder.RfDecodedSpanLease>(
            decoder.ReadLeased(input, begin: 8, length: 17));
        Assert.Same(held.Span.Input, reused.Span.Input);
        Assert.Equal(expectedHeld, reused.Span.Input);
        Assert.Equal(Enumerable.Range(22, 17).Select(static i => (double)i), later.Span.Input);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public void FailedOrIncompleteReadsReleaseTheirWindowBuffers(int workers, bool throwInsteadOfEof)
    {
        using var input = new MemoryStream();
        var loader = new ScriptedLoader { FirstMissingSample = BlockStride * 2, ThrowInsteadOfEof = throwInsteadOfEof };
        using RfBlockDecodePipeline pipeline = CreatePipeline(loader);
        using var decoder = new RfBlockStreamDecoder(pipeline, BlockLength, BlockCut, BlockCutEnd, workers);

        if (throwInsteadOfEof)
            Assert.Throws<IOException>(() => decoder.ReadLeased(input, begin: 8, length: 17));
        else
            Assert.Null(decoder.ReadLeased(input, begin: 8, length: 17));
        Assert.Equal(1, decoder.CachedReusableSpanBufferSetCount);

        loader.FirstMissingSample = long.MaxValue;
        var recovered = Assert.IsType<RfBlockStreamDecoder.RfDecodedSpanLease>(
            decoder.ReadLeased(input, begin: 8, length: 17));
        Assert.Equal(0, decoder.CachedReusableSpanBufferSetCount);
        Assert.Equal(Enumerable.Range(11, 17).Select(static i => (double)i), recovered.Span.Input);
        decoder.Dispose();
        recovered.Dispose();
        Assert.Equal(0, decoder.CachedReusableSpanBufferSetCount);
    }

    [Fact]
    public void ConcurrentLeaseDisposalReturnsItsBufferOnce()
    {
        var pool = new RfSpanBufferPool(true, false, false);
        RfSpanBuffers buffers = pool.Rent(17);
        var lease = new RfBlockStreamDecoder.RfDecodedSpanLease(
            pool, buffers, new RfDecodedSpan(0, buffers.Input, buffers.Video, buffers.DemodRaw));

        Parallel.For(0, 16, new ParallelOptions { CancellationToken = TestContext.Current.CancellationToken },
            _ => lease.Dispose());

        Assert.Equal(1, pool.RetainedCount);
        Assert.Same(buffers, pool.Rent(17));
        Assert.Equal(0, pool.RetainedCount);
    }

    private static RfBlockDecodePipeline CreatePipeline(IRfSampleLoader loader)
    {
        Complex[] identity = RfDemodulator.IdentityFilter(BlockLength);
        double[] magnitude = Enumerable.Repeat(1.0, BlockLength).ToArray();
        var filters = new DecodeFilterSet(identity, identity, identity, identity, identity, identity,
            null, magnitude, magnitude, magnitude, magnitude, magnitude, magnitude, null);
        return new RfBlockDecodePipeline(loader, filters, 40_000_000.0);
    }

    private sealed class ScriptedLoader : IRfSampleLoader
    {
        internal long FirstMissingSample { get; set; } = long.MaxValue;
        internal bool ThrowInsteadOfEof { get; init; }

        public double[]? Read(Stream stream, long sample, int readLength)
        {
            if (sample >= FirstMissingSample)
            {
                if (ThrowInsteadOfEof)
                    throw new IOException("Synthetic RF read failure.");
                return null;
            }

            return Enumerable.Range(0, readLength).Select(i => (double)(sample + i)).ToArray();
        }
    }
}
