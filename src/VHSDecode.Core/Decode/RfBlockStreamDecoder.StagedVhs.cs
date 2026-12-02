using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

public sealed partial class RfBlockStreamDecoder
{
    internal sealed class RfDecodedSpanLease : IDisposable
    {
        private RfSpanBufferPool? _pool;
        private RfSpanBuffers? _buffers;
        private VhsPayloadMaterializer? _materializer;

        internal RfDecodedSpanLease(
            RfSpanBufferPool? pool,
            RfSpanBuffers? buffers,
            RfDecodedSpan span,
            VhsPayloadMaterializer? materializer = null)
        {
            _pool = pool;
            _buffers = buffers;
            _materializer = materializer;
            Span = span;
        }

        internal RfDecodedSpan Span { get; }

        internal void ReleaseReadReservation()
            => Volatile.Read(ref _materializer)?.ReleaseReadReservation();

        public void Dispose()
        {
            RfSpanBufferPool? pool = Interlocked.Exchange(ref _pool, null);
            if (pool is null)
            {
                return;
            }

            RfSpanBuffers? buffers = _buffers;
            _buffers = null;
            VhsPayloadMaterializer? materializer = Interlocked.Exchange(ref _materializer, null);
            materializer?.Dispose();
            if (buffers is not null)
            {
                pool.Return(buffers);
            }
        }
    }

    internal sealed class VhsPayloadMaterializer : IDisposable
    {
        // Lower worker counts favor one contiguous copy; segmented scans pay off at high concurrency.
        internal const int MinimumSegmentedEnvelopeWorkerThreads = 20;
        private const int PairwiseBlockSize = 128;
        private readonly object _gate = new();
        private readonly RfBlockStreamDecoder _owner;
        private readonly RfPipelineBlock[] _blocks;
        private readonly RfPipelineBlock[] _deferredBlocks;
        private readonly double[] _video;
        private readonly float[]? _videoFloat32;
        private readonly int _payloadSampleCount;
        private readonly double[] _envelope;
        private readonly double[]? _chroma;
        private readonly int _windowOffset;
        private readonly int _workerThreads;
        private readonly bool _useSegmentedEnvelope;
        private int _initialPayloadSampleCount;
        private int _materializedPayloadBlockCount;
        private Task? _payloadMaterialization;
        private Task? _envelopeMaterialization;
        private int _ownsReadReservation = 1;
        private bool _disposed;

        internal VhsPayloadMaterializer(
            RfBlockStreamDecoder owner,
            RfPipelineBlock[] blocks,
            RfPipelineBlock[] deferredBlocks,
            double[] video,
            float[]? videoFloat32,
            double[] envelope,
            double[]? chroma,
            int windowOffset,
            int workerThreads)
        {
            _owner = owner;
            _blocks = blocks;
            _deferredBlocks = deferredBlocks;
            _video = video;
            _videoFloat32 = videoFloat32;
            _payloadSampleCount = videoFloat32?.Length ?? video.Length;
            if (_payloadSampleCount == 0
                || (videoFloat32 is not null && video.Length != 0))
            {
                throw new ArgumentException(
                    "A staged VHS payload must provide exactly one non-empty video representation.",
                    nameof(video));
            }
            _envelope = envelope;
            _chroma = chroma;
            _windowOffset = windowOffset;
            _workerThreads = workerThreads;
            _useSegmentedEnvelope = workerThreads >= MinimumSegmentedEnvelopeWorkerThreads;
            _initialPayloadSampleCount = _payloadSampleCount;
        }

        internal bool UsesSegmentedEnvelope => _useSegmentedEnvelope;

        internal bool MaterializationStarted
        {
            get
            {
                lock (_gate)
                {
                    return _payloadMaterialization is not null
                        || _envelopeMaterialization is not null;
                }
            }
        }

        internal bool EnvelopeMaterializationStarted
        {
            get
            {
                lock (_gate)
                {
                    return _useSegmentedEnvelope
                        ? _envelopeMaterialization is not null
                        : _payloadMaterialization is not null;
                }
            }
        }

        internal Task BeginMaterialization()
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _payloadMaterialization ??= Task.Run(MaterializePayload);
            }
        }

        internal void ConfigureInitialPayloadSampleCount(int sampleCount)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_payloadMaterialization is not null)
                {
                    throw new InvalidOperationException(
                        "Initial VHS payload materialization cannot change after it starts.");
                }

                _initialPayloadSampleCount = Math.Clamp(sampleCount, 0, _payloadSampleCount);
            }
        }

        internal void EnsurePayloadMaterialized()
            => EnsurePayloadMaterializedThrough(_payloadSampleCount);

        internal void EnsurePayloadMaterializedThrough(int sampleCount)
        {
            if (sampleCount < 0 || sampleCount > _payloadSampleCount)
            {
                throw new ArgumentOutOfRangeException(nameof(sampleCount));
            }

            TbcFieldWorkerCompletion.Await(BeginMaterialization());
            int requiredBlockCount = PayloadBlockCount(sampleCount);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                int materializedBlockCount = _materializedPayloadBlockCount;
                if (requiredBlockCount <= materializedBlockCount)
                {
                    return;
                }

                MaterializePayloadBlocks(materializedBlockCount, requiredBlockCount);
                _materializedPayloadBlockCount = requiredBlockCount;
            }
        }

        internal void EnsureMaterialized()
        {
            Task? envelopeMaterialization;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                envelopeMaterialization = _useSegmentedEnvelope
                    ? _envelopeMaterialization ??= Task.Run(MaterializeEnvelope)
                    : null;
            }

            try
            {
                EnsurePayloadMaterialized();
                if (envelopeMaterialization is not null)
                {
                    TbcFieldWorkerCompletion.Await(envelopeMaterialization);
                }
            }
            catch
            {
                TbcFieldWorkerCompletion.Drain(envelopeMaterialization);
                throw;
            }
        }

        internal void ReleaseReadReservation()
        {
            if (Interlocked.Exchange(ref _ownsReadReservation, 0) != 0)
            {
                _owner.ReleaseActiveVhsPayload(this);
            }
        }

        internal float MeanEnvelopeFloat32()
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _envelope.Length == 0
                    ? float.NaN
                    : _useSegmentedEnvelope
                        ? PairwiseEnvelopeSumFloat32(0, _envelope.Length) / _envelope.Length
                        : NumpyReduction.MeanFloat32(_envelope);
            }
        }

        internal IReadOnlyList<RfDropoutRange> FindEnvelopeDropouts(
            int start,
            int end,
            double threshold,
            double hysteresis,
            int mergeThreshold = RfDropoutDetector.DefaultMergeThreshold,
            int minimumLength = RfDropoutDetector.DefaultMinimumLength)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (start < 0 || end < start || end > _envelope.Length)
                {
                    throw new ArgumentOutOfRangeException(nameof(start));
                }

                if (threshold < 0 || hysteresis <= 0 || mergeThreshold < 0 || minimumLength < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(threshold));
                }

                if (!_useSegmentedEnvelope)
                {
                    return RfDropoutDetector.FindDropouts(
                        _envelope,
                        start,
                        end,
                        threshold,
                        hysteresis,
                        mergeThreshold,
                        minimumLength);
                }

                double downThreshold = threshold;
                double upThreshold = threshold * hysteresis;
                var rawRanges = new List<(int Start, int End)>();
                int dropoutIndex = -1;
                int index = start;
                while (index < end)
                {
                    GetEnvelopeSegment(index, end, out double[] source, out int sourceStart, out int count);
                    for (int sourceIndex = 0; sourceIndex < count; sourceIndex++)
                    {
                        int logicalIndex = index + sourceIndex;
                        double value = source[sourceStart + sourceIndex];
                        if (value <= downThreshold)
                        {
                            bool dropoutEnded = dropoutIndex >= 0
                                && rawRanges[dropoutIndex].End != -1
                                && logicalIndex - rawRanges[dropoutIndex].End > mergeThreshold;
                            if (dropoutIndex == -1 || dropoutEnded)
                            {
                                dropoutIndex++;
                                rawRanges.Add((logicalIndex, -1));
                            }
                        }
                        else if (value >= upThreshold
                            && dropoutIndex != -1
                            && rawRanges[dropoutIndex].End == -1)
                        {
                            rawRanges[dropoutIndex] = (rawRanges[dropoutIndex].Start, logicalIndex);
                        }
                    }

                    index += count;
                }

                if (dropoutIndex != -1 && rawRanges[dropoutIndex].End == -1)
                {
                    rawRanges[dropoutIndex] = (rawRanges[dropoutIndex].Start, end);
                }

                return rawRanges
                    .Where(range => range.End - range.Start > minimumLength)
                    .Select(range => new RfDropoutRange(range.Start, range.End))
                    .ToArray();
            }
        }

        public void Dispose()
        {
            bool release;
            Task? payloadMaterialization;
            Task? envelopeMaterialization;
            while (true)
            {
                try
                {
                    lock (_gate)
                    {
                        release = !_disposed;
                        _disposed = true;
                        payloadMaterialization = _payloadMaterialization;
                        envelopeMaterialization = _envelopeMaterialization;
                    }

                    break;
                }
                catch (ThreadInterruptedException)
                {
                    // A synchronized materialization can still be borrowing RF blocks.
                }
            }

            // A lease and its decoder can arrive here concurrently. Both must wait
            // before returning span buffers or clearing the cache.
            TbcFieldWorkerCompletion.Drain(payloadMaterialization);
            TbcFieldWorkerCompletion.Drain(envelopeMaterialization);
            if (!release)
            {
                return;
            }

            foreach (RfPipelineBlock block in _deferredBlocks)
            {
                _owner._pipeline.ReleaseStreamBlock(block);
            }

            ReleaseReadReservation();
        }

        private void MaterializePayload()
        {
            int blockCount = PayloadBlockCount(_initialPayloadSampleCount);
            MaterializePayloadBlocks(0, blockCount);
            Volatile.Write(ref _materializedPayloadBlockCount, blockCount);
        }

        private void MaterializePayloadBlocks(int firstBlockIndex, int lastBlockIndex)
        {
            int blockCount = lastBlockIndex - firstBlockIndex;
            if (blockCount <= 0)
            {
                return;
            }

            ParallelWithDrain.For(
                firstBlockIndex,
                lastBlockIndex,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(_workerThreads, blockCount)
                },
                blockIndex =>
                {
                    int blockDestination = checked(blockIndex * _owner.BlockStride);
                    RfDemodulatedBlock demodulated = _blocks[blockIndex].Demodulated;
                    ValidateEnvelopeLength(demodulated.Envelope);
                    if (_videoFloat32 is null)
                    {
                        _owner._outputWindow.CopyVideoWindow(
                            demodulated,
                            _video,
                            blockDestination,
                            _windowOffset);
                    }
                    else
                    {
                        _owner._outputWindow.CopyVideoWindow(
                            demodulated,
                            _videoFloat32,
                            blockDestination,
                            _windowOffset);
                    }
                    if (!_useSegmentedEnvelope)
                    {
                        _owner._outputWindow.CopyTrimmedWindow(
                            demodulated.Envelope,
                            _envelope,
                            blockDestination,
                            _windowOffset);
                    }
                    if (_chroma is not null && demodulated.Chroma is { } blockChroma)
                    {
                        _owner._outputWindow.CopyTrimmedWindow(
                            blockChroma,
                            _chroma,
                            blockDestination,
                            _windowOffset);
                    }
                    else if (_chroma is not null
                        && demodulated.ChromaFloat32 is { } blockChromaFloat32)
                    {
                        _owner._outputWindow.CopyTrimmedWindow(
                            blockChromaFloat32,
                            _chroma,
                            blockDestination,
                            _windowOffset);
                    }
                });
        }

        private int PayloadBlockCount(int sampleCount)
        {
            if (sampleCount == 0)
            {
                return 0;
            }

            long absoluteEnd = checked((long)_windowOffset + sampleCount);
            int blockCount = checked((int)(
                (absoluteEnd + _owner.BlockStride - 1)
                / _owner.BlockStride));
            return Math.Min(blockCount, _blocks.Length);
        }

        private void MaterializeEnvelope()
        {
            ParallelWithDrain.For(
                0,
                _blocks.Length,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(_workerThreads, _blocks.Length)
                },
                blockIndex =>
                {
                    int blockDestination = checked(blockIndex * _owner.BlockStride);
                    _owner._outputWindow.CopyTrimmedWindow(
                        _blocks[blockIndex].Demodulated.Envelope,
                        _envelope,
                        blockDestination,
                        _windowOffset);
                });
        }

        private float PairwiseEnvelopeSumFloat32(int start, int length)
        {
            if (length > PairwiseBlockSize)
            {
                int split = length / 2;
                split -= split % 8;
                return PairwiseEnvelopeSumFloat32(start, split)
                    + PairwiseEnvelopeSumFloat32(start + split, length - split);
            }

            if (TryGetContiguousEnvelope(start, length, out double[] source, out int sourceStart))
            {
                return NumpyReduction.SumFloat32(source.AsSpan(sourceStart, length));
            }

            Span<double> scratch = stackalloc double[length];
            CopyEnvelopeSamples(start, scratch);
            return NumpyReduction.SumFloat32(scratch);
        }

        private bool TryGetContiguousEnvelope(
            int logicalStart,
            int length,
            out double[] source,
            out int sourceStart)
        {
            int absolute = checked(_windowOffset + logicalStart);
            int blockIndex = absolute / _owner.BlockStride;
            int blockOffset = absolute - (blockIndex * _owner.BlockStride);
            source = _blocks[blockIndex].Demodulated.Envelope;
            ValidateEnvelopeLength(source);
            sourceStart = _owner.BlockCut + blockOffset;
            return blockOffset + length <= _owner.BlockStride;
        }

        private void CopyEnvelopeSamples(int logicalStart, Span<double> destination)
        {
            int destinationIndex = 0;
            while (destinationIndex < destination.Length)
            {
                int logicalIndex = logicalStart + destinationIndex;
                GetEnvelopeSegment(
                    logicalIndex,
                    logicalStart + destination.Length,
                    out double[] source,
                    out int sourceStart,
                    out int count);
                source.AsSpan(sourceStart, count).CopyTo(destination[destinationIndex..]);
                destinationIndex += count;
            }
        }

        private void GetEnvelopeSegment(
            int logicalStart,
            int logicalEnd,
            out double[] source,
            out int sourceStart,
            out int count)
        {
            int absolute = checked(_windowOffset + logicalStart);
            int blockIndex = absolute / _owner.BlockStride;
            int blockOffset = absolute - (blockIndex * _owner.BlockStride);
            source = _blocks[blockIndex].Demodulated.Envelope;
            ValidateEnvelopeLength(source);
            sourceStart = _owner.BlockCut + blockOffset;
            count = Math.Min(logicalEnd - logicalStart, _owner.BlockStride - blockOffset);
        }

        private void ValidateEnvelopeLength(double[] source)
        {
            if (source.Length != _owner.BlockLength)
            {
                throw new ArgumentException(
                    "Decoded block length did not match the configured block length.",
                    nameof(source));
            }
        }
    }
}
