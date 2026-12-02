using System.Numerics;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;

namespace VHSDecode.Core.Decode;

public sealed partial class RfBlockStreamDecoder : IDisposable
{
    private const int DecodedBlockCacheCapacity = 16;
    // Responses are shared immutable arrays; 256 block keys cover the normal
    // 88-block NTSC lookahead plus overlapping recovery reads without retaining
    // the corresponding decoded payloads.
    private const int LaserDiscCompatibilityCacheBlocks = 256;
    private const int MaximumAdditionalPrefetchBlocks = 8;
    private const int CacheOperationIdle = 0;
    private const int CacheOperationOrdinary = 1;
    private const int CacheOperationStagedVhs = 2;
    internal const int MaximumConcurrentPrefetchBlocks = 12;
    internal const int MaximumConcurrentCurrentVhsPrefetchBlocks = 14;
    internal const int MinimumExpandedCurrentVhsWorkerThreads = 20;
    internal const int MaximumPrefetchBlocks = 32;
    private readonly RfBlockDecodePipeline _pipeline;
    private readonly RfBlockPrefetcher _prefetcher;
    private readonly Dictionary<long, Complex[]> _laserDiscCompatibilityMtfByBlock = [];
    private readonly List<RfPipelineBlock> _serialDeferredReleases = [];
    private readonly int _laserDiscCompatibilityPrefetchBlocks;
    private Complex[]? _activeLaserDiscCompatibilityMtf;
    private VhsPayloadMaterializer? _activeVhsPayload;
    private int _cacheOperationState;
    private readonly RfSpanBufferPool _spanBufferPool;
    private readonly RfBlockOutputWindow _outputWindow;
    private readonly bool _useApproxFloat32Sync;
    private readonly bool _useApproxFloat32FieldPayloads;
    private int _hasStartedRead;
    private OwnedImmediateLaserDiscFieldReader? _ownedImmediateReader;

    public RfBlockStreamDecoder(
        RfBlockDecodePipeline pipeline,
        int blockLength,
        int blockCut,
        int blockCutEnd,
        int workerThreads = 1,
        int prefetchBlocks = 0,
        int laserDiscCompatibilityPrefetchBlocks = 0,
        bool useApproxFloat32Sync = false,
        bool useApproxFloat32FieldPayloads = false)
    {
        if (blockLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(blockLength));
        }

        if (blockCut < 0 || blockCutEnd < 0 || blockCut + blockCutEnd >= blockLength)
        {
            throw new ArgumentException("Block cuts must leave at least one decoded sample.");
        }

        if (workerThreads < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(workerThreads));
        }

        if (prefetchBlocks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(prefetchBlocks));
        }

        if (laserDiscCompatibilityPrefetchBlocks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(laserDiscCompatibilityPrefetchBlocks));
        }

        _pipeline = pipeline;
        _useApproxFloat32Sync = useApproxFloat32Sync;
        _useApproxFloat32FieldPayloads = useApproxFloat32FieldPayloads;
        BlockLength = blockLength;
        BlockCut = blockCut;
        BlockCutEnd = blockCutEnd;
        BlockStride = blockLength - blockCut - blockCutEnd;
        _outputWindow = new RfBlockOutputWindow(BlockLength, BlockCut, BlockStride);
        _spanBufferPool = new RfSpanBufferPool(
            pipeline.RetainsRfDiagnosticChannels, useApproxFloat32Sync, useApproxFloat32FieldPayloads);
        WorkerThreads = workerThreads;
        PrefetchBlocks = workerThreads > 1 && !_pipeline.RequiresSequentialBlockDecode
            ? Math.Min(prefetchBlocks, MaximumPrefetchBlocks)
            : 0;
        int prefetchWorkerLimit = _pipeline.ParallelizesVhsInverseStaging
            && _pipeline.VhsInverseCompanionWorkerThreads > 1
            && WorkerThreads >= MinimumExpandedCurrentVhsWorkerThreads
                ? MaximumConcurrentCurrentVhsPrefetchBlocks
                : MaximumConcurrentPrefetchBlocks;
        PrefetchWorkerThreads = Math.Min(
            Math.Min(WorkerThreads, PrefetchBlocks),
            prefetchWorkerLimit);
        BlockCache = new RfDecodedBlockCache(pipeline, checked(DecodedBlockCacheCapacity + PrefetchBlocks));
        _prefetcher = new RfBlockPrefetcher(
            pipeline, BlockCache, BlockLength, BlockStride, PrefetchBlocks, PrefetchWorkerThreads);
        _laserDiscCompatibilityPrefetchBlocks = laserDiscCompatibilityPrefetchBlocks;
    }

    // One-way private lifetime. Cache invalidation must never reset this mode.
    internal OwnedImmediateLaserDiscFieldReader? TryCreateOwnedImmediateLaserDiscFieldReader()
    {
        ObjectDisposedException.ThrowIf(_spanBufferPool.IsClosed, this);
        if (PrefetchBlocks != 0 || !_pipeline.CanOmitEnvelopeForOwnedImmediateLaserDisc)
        {
            return null;
        }
        if (Interlocked.CompareExchange(ref _cacheOperationState, CacheOperationOrdinary, CacheOperationIdle)
            != CacheOperationIdle)
        {
            return null;
        }
        try
        {
            if (Volatile.Read(ref _hasStartedRead) != 0
                || _ownedImmediateReader is not null
                || !BlockCache.IsUnused
                || _prefetcher.HasActiveOperation
                || _activeVhsPayload is not null
                || _laserDiscCompatibilityMtfByBlock.Count != 0
                || _serialDeferredReleases.Count != 0
                || !_spanBufferPool.IsEmpty)
            {
                return null;
            }
            var reader = new OwnedImmediateLaserDiscFieldReader(this, new double[BlockLength]);
            Volatile.Write(ref _ownedImmediateReader, reader);
            return reader;
        }
        finally
        {
            ExitOrdinaryCacheOperation();
        }
    }

    private void GuardExistingRead()
    {
        Interlocked.Exchange(ref _hasStartedRead, 1);
        GuardOwnedDomain(reader: null);
    }

    private void GuardOwnedDomain(OwnedImmediateLaserDiscFieldReader? reader)
    {
        if (!ReferenceEquals(Volatile.Read(ref _ownedImmediateReader), reader))
        {
            throw new InvalidOperationException("A private LD RF cache can only be read by its owning field closure.");
        }
    }

    public int BlockLength { get; }

    public int BlockCut { get; }

    public int BlockCutEnd { get; }

    public int BlockStride { get; }

    public int WorkerThreads { get; }

    public int PrefetchBlocks { get; }

    internal int PrefetchWorkerThreads { get; }

    internal int PrefetchCancellationCount => _prefetcher.CancellationCount;

    internal RfDecodedBlockCache BlockCache { get; }

    internal int CachedDecodedBlockCount => BlockCache.DecodedCount;

    internal IDisposable PushDiagnosticLogger(Action<string, string> diagnosticLogger)
        => _pipeline.PushDiagnosticLogger(diagnosticLogger);

    internal Complex[]? LaserDiscCompatibilityMtfForTesting(long block)
        => _laserDiscCompatibilityMtfByBlock.TryGetValue(block, out Complex[]? response)
            ? response
            : null;

    internal int CachedPrefetchedBlockCount => BlockCache.PrefetchedCount + _prefetcher.CompletedBlockCount;

    internal static int RecommendedPrefetchBlocks(int workerThreads, int processorCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(workerThreads);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(processorCount);
        int effectiveWorkers = Math.Min(workerThreads, processorCount);
        if (effectiveWorkers <= 1)
        {
            return 0;
        }

        long oneAdditionalWave = (long)effectiveWorkers
            + Math.Min(effectiveWorkers, MaximumAdditionalPrefetchBlocks);
        return (int)Math.Min(oneAdditionalWave, MaximumPrefetchBlocks);
    }

    internal static int LaserDiscCompatibilityPrefetchBlocks(
        double sampleRateHz,
        double framesPerSecond,
        int blockStride)
    {
        if (!double.IsFinite(sampleRateHz) || sampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        if (!double.IsFinite(framesPerSecond) || framesPerSecond <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
        }

        if (blockStride <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(blockStride));
        }

        long samplesPerField = checked((long)(sampleRateHz / (framesPerSecond * 2.0)) + 1L);
        return checked((int)((samplesPerField * 4.0) / blockStride) + 4);
    }

    internal int CachedReusableSpanBufferSetCount => _spanBufferPool.RetainedCount;

    internal void InvalidateCachedBlocks()
    {
        ObjectDisposedException.ThrowIf(_spanBufferPool.IsClosed, this);
        EnterOrdinaryCacheOperation();
        try
        {
            _prefetcher.Cancel();
            BlockCache.Reset();
            _laserDiscCompatibilityMtfByBlock.Clear();
        }
        finally
        {
            ExitOrdinaryCacheOperation();
        }
    }

    internal void UpdateLaserDiscCompatibilityMtf(Complex[] response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (_laserDiscCompatibilityPrefetchBlocks == 0)
        {
            return;
        }

        _activeLaserDiscCompatibilityMtf = response.ToArray();
    }

    public RfDecodedSpan? Read(Stream stream, long begin, int length)
    {
        ObjectDisposedException.ThrowIf(_spanBufferPool.IsClosed, this);
        GuardExistingRead();
        EnterOrdinaryCacheOperation();
        try
        {
            return ReadCore(
                stream,
                begin,
                length,
                reusableBuffers: null,
                SpanReadPlan.Complete,
                out _);
        }
        finally
        {
            ExitOrdinaryCacheOperation();
        }
    }

    internal RfDecodedSpanLease? ReadLeased(Stream stream, long begin, int length)
    {
        ObjectDisposedException.ThrowIf(_spanBufferPool.IsClosed, this);
        GuardExistingRead();
        EnterOrdinaryCacheOperation();
        try
        {
            return ReadLeasedCore(stream, begin, length, SpanReadPlan.Complete);
        }
        finally
        {
            ExitOrdinaryCacheOperation();
        }
    }

    // Only the immediate LD sequence reader may request this partial span after
    // checking the actual field decoder's capability. Default reads stay complete.
    internal RfDecodedSpanLease? ReadLeasedForImmediateLaserDiscField(Stream stream, long begin, int length)
    {
        ObjectDisposedException.ThrowIf(_spanBufferPool.IsClosed, this);
        GuardExistingRead();
        EnterOrdinaryCacheOperation();
        try
        {
            return ReadLeasedCore(stream, begin, length, SpanReadPlan.ImmediateLaserDisc);
        }
        finally
        {
            ExitOrdinaryCacheOperation();
        }
    }

    private RfDecodedSpanLease? ReadLeasedCore(
        Stream stream,
        long begin,
        int length,
        SpanReadPlan plan)
    {
        OwnedImmediateLaserDiscFieldReader? ownedReader = plan.OwnedReader;
        GuardOwnedDomain(ownedReader);
        if (begin < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(begin));
        }

        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        if (length == 0)
        {
            return new RfDecodedSpanLease(
                pool: null,
                buffers: null,
                span: new RfDecodedSpan(begin, [], [], []));
        }

        RfSpanBuffers buffers = _spanBufferPool.Rent(
            length, ownedReader?.CompactRfHighPass == true, ownedReader?.ProjectExactRawDemod == true);
        try
        {
            RfDecodedSpan? span = ReadCore(
                stream,
                begin,
                length,
                buffers,
                plan,
                out _);
            if (span is null)
            {
                _spanBufferPool.Return(buffers);
                return null;
            }

            return new RfDecodedSpanLease(_spanBufferPool, buffers, span);
        }
        catch
        {
            _spanBufferPool.Return(buffers);
            throw;
        }
    }

    internal RfDecodedSpanLease? ReadVhsStagedLeased(Stream stream, long begin, int length)
    {
        GuardExistingRead();
        if (WorkerThreads <= 1
            || _pipeline.RequiresSequentialBlockDecode
            || _pipeline.RetainsRfDiagnosticChannels)
        {
            return ReadLeased(stream, begin, length);
        }

        ObjectDisposedException.ThrowIf(_spanBufferPool.IsClosed, this);
        if (begin < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(begin));
        }

        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        if (length == 0)
        {
            return new RfDecodedSpanLease(
                pool: null,
                buffers: null,
                span: new RfDecodedSpan(begin, [], [], []));
        }

        RfReadWindow readWindow = new(begin, length, BlockStride);
        if (readWindow.FirstBlock == readWindow.LastBlock)
        {
            return ReadLeased(stream, begin, length);
        }

        RfSpanBuffers buffers = _spanBufferPool.Rent(length);
        int activeCacheOperation = Interlocked.CompareExchange(
            ref _cacheOperationState,
            CacheOperationStagedVhs,
            CacheOperationIdle);
        if (activeCacheOperation != CacheOperationIdle)
        {
            _spanBufferPool.Return(buffers);
            throw new InvalidOperationException(
                activeCacheOperation == CacheOperationStagedVhs
                    ? "Only one staged VHS span can be active per RF stream decoder."
                    : "A staged VHS span cannot start while another RF block cache operation is active.");
        }

        VhsPayloadMaterializer? materializer = null;
        bool reservationOwned = true;
        try
        {
            RfDecodedSpan? span = ReadCore(
                stream,
                begin,
                length,
                buffers,
                SpanReadPlan.StagedVhs,
                out materializer);
            if (span is null)
            {
                ReleaseStagedVhsRead();
                reservationOwned = false;
                _spanBufferPool.Return(buffers);
                return null;
            }

            if (materializer is null)
            {
                throw new InvalidOperationException("Staged VHS payload was not created.");
            }

            Volatile.Write(ref _activeVhsPayload, materializer);
            reservationOwned = false;
            return new RfDecodedSpanLease(_spanBufferPool, buffers, span, materializer);
        }
        catch
        {
            if (materializer is not null)
            {
                materializer.Dispose();
                reservationOwned = false;
            }

            if (reservationOwned)
            {
                ReleaseStagedVhsRead();
            }

            _spanBufferPool.Return(buffers);
            throw;
        }
    }

    private readonly struct SpanReadPlan
    {
        private readonly SpanPayloadMode _payloadMode;

        private SpanReadPlan(SpanPayloadMode payloadMode, OwnedImmediateLaserDiscFieldReader? ownedReader = null)
        {
            _payloadMode = payloadMode;
            OwnedReader = ownedReader;
        }

        internal static SpanReadPlan Complete => default;
        internal static SpanReadPlan ImmediateLaserDisc => new(SpanPayloadMode.WithoutEnvelope);
        internal static SpanReadPlan StagedVhs => new(SpanPayloadMode.StagedVhs);

        internal static SpanReadPlan OwnedImmediateLaserDisc(OwnedImmediateLaserDiscFieldReader reader)
            => new(SpanPayloadMode.WithoutEnvelope, reader);

        internal OwnedImmediateLaserDiscFieldReader? OwnedReader { get; }
        internal bool IncludeEnvelope => _payloadMode != SpanPayloadMode.WithoutEnvelope;
        internal bool StageVhsPayload => _payloadMode == SpanPayloadMode.StagedVhs;

        private enum SpanPayloadMode
        {
            Complete,
            WithoutEnvelope,
            StagedVhs
        }
    }

    private RfDecodedSpan? ReadCore(
        Stream stream,
        long begin,
        int length,
        RfSpanBuffers? reusableBuffers,
        SpanReadPlan plan,
        out VhsPayloadMaterializer? stagedMaterializer)
    {
        stagedMaterializer = null;
        ObjectDisposedException.ThrowIf(_spanBufferPool.IsClosed, this);
        OwnedImmediateLaserDiscFieldReader? ownedReader = plan.OwnedReader;
        GuardOwnedDomain(ownedReader);
        if (begin < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(begin));
        }

        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        if (length == 0)
        {
            return new RfDecodedSpan(begin, [], [], []);
        }

        RfReadWindow readWindow = new(begin, length, BlockStride);
        long firstBlock = readWindow.FirstBlock;
        long lastBlock = readWindow.LastBlock;
        PrepareDecodedBlockCache(stream, firstBlock);
        PrepareLaserDiscCompatibilityMtf(firstBlock, lastBlock);
        bool projectRawDemod = ownedReader?.ProjectExactRawDemod == true;
        bool compactRfHighPass = ownedReader?.CompactRfHighPass == true;
        bool stageVhsPayload = plan.StageVhsPayload;
        var output = new RfDecodedSpanAssembler(
            _outputWindow, readWindow, reusableBuffers, _pipeline.RetainsRfDiagnosticChannels,
            _useApproxFloat32Sync, _useApproxFloat32FieldPayloads && reusableBuffers is not null,
            projectRawDemod, compactRfHighPass, plan.IncludeEnvelope, _pipeline.RfHighPassOffset);
        StagedVhsBlocks? staged = null;
        bool read = WorkerThreads <= 1 || firstBlock == lastBlock || _pipeline.RequiresSequentialBlockDecode
            ? TryReadSerialBlocks(stream, readWindow, output, compactRfHighPass, projectRawDemod)
            : TryReadParallelBlocks(stream, readWindow, output, ownedReader, stageVhsPayload, out staged);
        if (!read)
        {
            return null;
        }

        try
        {
            _prefetcher.Start(stream, lastBlock);
            ScheduleLaserDiscCompatibilityPrefetch(lastBlock);
            if (stageVhsPayload)
            {
                StagedVhsBlocks blocks = staged
                    ?? throw new InvalidOperationException("Staged VHS blocks were not retained.");
                stagedMaterializer = new VhsPayloadMaterializer(
                    this,
                    blocks.Decoded,
                    blocks.DeferredReleases,
                    output.Video,
                    output.VideoFloat32,
                    output.Envelope,
                    output.Chroma,
                    readWindow.Offset,
                    WorkerThreads);
            }
        }
        catch
        {
            if (staged is { } blocks)
            {
                foreach (RfPipelineBlock block in blocks.DeferredReleases)
                {
                    _pipeline.ReleaseStreamBlock(block);
                }
            }

            throw;
        }

        try
        {
            return output.Build(_pipeline.LaserDiscStage, WorkerThreads, stagedMaterializer);
        }
        catch
        {
            stagedMaterializer?.Dispose();
            stagedMaterializer = null;
            throw;
        }
    }

    public void Dispose()
    {
        if (!_spanBufferPool.TryClose())
        {
            return;
        }
        try
        {
            Volatile.Read(ref _activeVhsPayload)?.Dispose();
            _prefetcher.Cancel();
        }
        finally
        {
            BlockCache.Reset();
            _laserDiscCompatibilityMtfByBlock.Clear();
            _spanBufferPool.Clear();
        }
    }

    private void ReleaseActiveVhsPayload(VhsPayloadMaterializer materializer)
    {
        VhsPayloadMaterializer? released = Interlocked.CompareExchange(
            ref _activeVhsPayload,
            null,
            materializer);
        if (ReferenceEquals(released, materializer))
        {
            ReleaseStagedVhsRead();
        }
    }

    private void ReleaseStagedVhsRead()
        => Volatile.Write(ref _cacheOperationState, CacheOperationIdle);

    private void EnterOrdinaryCacheOperation()
    {
        int activeCacheOperation = Interlocked.CompareExchange(
            ref _cacheOperationState,
            CacheOperationOrdinary,
            CacheOperationIdle);
        if (activeCacheOperation == CacheOperationIdle)
        {
            return;
        }

        if (activeCacheOperation == CacheOperationStagedVhs)
        {
            throw new InvalidOperationException(
                "The RF block cache cannot change while a staged VHS span is active.");
        }

        throw new InvalidOperationException(
            "Only one RF block cache operation can be active per stream decoder.");
    }

    private void ExitOrdinaryCacheOperation()
        => Volatile.Write(ref _cacheOperationState, CacheOperationIdle);

    private void ReleaseDeferredBlocks(List<RfPipelineBlock> deferredReleases)
    {
        foreach (RfPipelineBlock block in deferredReleases)
        {
            _pipeline.ReleaseStreamBlock(block);
        }

        deferredReleases.Clear();
    }

    private void PrepareDecodedBlockCache(Stream stream, long firstBlock)
    {
        if (_pipeline.RequiresSequentialBlockDecode)
        {
            return;
        }

        bool streamChanged = BlockCache.IsDifferentStream(stream);
        if (streamChanged || BlockCache.IsRewind(firstBlock))
        {
            _prefetcher.Cancel();
            BlockCache.Restart(stream, firstBlock);
            if (streamChanged)
            {
                _laserDiscCompatibilityMtfByBlock.Clear();
            }
        }
        else
        {
            _prefetcher.CompleteIfReady();
            BlockCache.AdvanceTo(firstBlock);
        }
    }

    private void PrepareLaserDiscCompatibilityMtf(long firstBlock, long lastBlock)
    {
        if (_activeLaserDiscCompatibilityMtf is null)
        {
            return;
        }

        long oldestRetainedBlock = Math.Max(
            0L,
            firstBlock - LaserDiscCompatibilityCacheBlocks);
        foreach (long staleBlock in _laserDiscCompatibilityMtfByBlock.Keys
                     .Where(block => block < oldestRetainedBlock)
                     .ToArray())
        {
            _laserDiscCompatibilityMtfByBlock.Remove(staleBlock);
        }

        for (long block = firstBlock; block <= lastBlock; block++)
        {
            _laserDiscCompatibilityMtfByBlock.TryAdd(
                block,
                _activeLaserDiscCompatibilityMtf);
        }
    }

    private Complex[]? LaserDiscCompatibilityMtfForBlock(long block)
    {
        if (_activeLaserDiscCompatibilityMtf is null)
        {
            return null;
        }

        if (_laserDiscCompatibilityMtfByBlock.TryGetValue(block, out Complex[]? response))
        {
            return response;
        }

        _laserDiscCompatibilityMtfByBlock.Add(block, _activeLaserDiscCompatibilityMtf);
        return _activeLaserDiscCompatibilityMtf;
    }

    private void ScheduleLaserDiscCompatibilityPrefetch(long lastBlock)
    {
        if (_activeLaserDiscCompatibilityMtf is null
            || _laserDiscCompatibilityPrefetchBlocks == 0)
        {
            return;
        }

        // DemodCache v0.4.0 starts its four-field speculative range at the
        // terminal required block. That overlapping block is already cached;
        // later blocks keep the MTF response captured when first queued.
        long firstPrefetchedBlock = lastBlock;
        for (int i = 0; i < _laserDiscCompatibilityPrefetchBlocks; i++)
        {
            long block = checked(firstPrefetchedBlock + i);
            _laserDiscCompatibilityMtfByBlock.TryAdd(
                block,
                _activeLaserDiscCompatibilityMtf);
        }
    }

    private bool TryTakeDecodedBlock(
        long block,
        out RfPipelineBlock decoded,
        ICollection<RfPipelineBlock>? deferredReleases = null)
    {
        if (BlockCache.TryGetDecoded(block, out decoded))
        {
            return true;
        }

        if (!BlockCache.TryTakePrefetched(block, out decoded) && !_prefetcher.TryTake(block, out decoded))
        {
            return false;
        }

        ReportDeferredDiagnosticsOrRelease(decoded);
        BlockCache.StoreDecoded(block, decoded, deferredReleases);
        return true;
    }

    private void ReportDeferredDiagnosticsOrRelease(RfPipelineBlock decoded)
    {
        try
        {
            _pipeline.ReportDeferredDiagnostics(decoded);
        }
        catch
        {
            _pipeline.ReleaseStreamBlock(decoded);
            throw;
        }
    }
}
