namespace VHSDecode.Core.Decode;

// The foreground reader owns these blocks. An eviction during span assembly can
// transfer the release to the caller until the borrowed samples have been copied.
internal sealed class RfDecodedBlockCache(RfBlockDecodePipeline pipeline, int capacity)
{
    private readonly Dictionary<long, RfPipelineBlock> _decoded = [];
    private readonly Dictionary<long, RfPipelineBlock> _prefetched = [];
    private readonly Dictionary<long, RfPipelineBlock> _sequential = [];
    private Stream? _stream;
    private long? _lastReadFirstBlock;

    internal long? LastSequentialBlock { get; private set; }
    internal int DecodedCount => _decoded.Count;
    internal int PrefetchedCount => _prefetched.Count;
    internal IEnumerable<RfPipelineBlock> RetainedDecodedBlocks => _decoded.Values.Concat(_sequential.Values);
    internal bool IsUnused => _stream is null && !_lastReadFirstBlock.HasValue && !LastSequentialBlock.HasValue
        && _decoded.Count == 0 && _prefetched.Count == 0 && _sequential.Count == 0;

    internal bool IsDifferentStream(Stream stream) => !ReferenceEquals(_stream, stream);

    internal bool IsRewind(long firstBlock) => firstBlock < _lastReadFirstBlock;

    internal void Restart(Stream stream, long firstBlock)
    {
        Clear(_decoded);
        Clear(_prefetched);
        _stream = stream;
        _lastReadFirstBlock = firstBlock;
    }

    internal void AdvanceTo(long firstBlock)
    {
        RemoveBefore(_decoded, firstBlock);
        RemoveBefore(_prefetched, firstBlock);
        _lastReadFirstBlock = firstBlock;
    }

    internal void Reset()
    {
        Clear(_decoded);
        Clear(_prefetched);
        Clear(_sequential);
        _stream = null;
        _lastReadFirstBlock = null;
        LastSequentialBlock = null;
    }

    internal bool Contains(long block) => _decoded.ContainsKey(block) || _prefetched.ContainsKey(block);

    internal bool TryGetDecoded(long block, out RfPipelineBlock decoded)
        => _decoded.TryGetValue(block, out decoded!);

    internal void StoreDecoded(long block, RfPipelineBlock decoded, ICollection<RfPipelineBlock>? deferredReleases = null)
    {
        if (_decoded.TryGetValue(block, out RfPipelineBlock? previous) && !ReferenceEquals(previous, decoded))
        {
            Release(previous, deferredReleases);
        }

        _decoded[block] = decoded;
        while (_decoded.Count > capacity)
        {
            long oldest = _decoded.Keys.Min();
            _decoded.Remove(oldest, out RfPipelineBlock? evicted);
            Release(evicted!, deferredReleases);
        }
    }

    internal bool TryTakePrefetched(long block, out RfPipelineBlock decoded)
        => _prefetched.Remove(block, out decoded!);

    internal void StorePrefetched(long block, RfPipelineBlock decoded)
    {
        if (_decoded.ContainsKey(block))
        {
            pipeline.ReleaseStreamBlock(decoded);
        }
        else if (!_prefetched.TryAdd(block, decoded) && !ReferenceEquals(_prefetched[block], decoded))
        {
            pipeline.ReleaseStreamBlock(decoded);
        }
    }

    internal void PruneSequentialBefore(long firstBlock) => RemoveBefore(_sequential, firstBlock);

    internal bool TryGetSequential(long block, out RfPipelineBlock decoded)
        => _sequential.TryGetValue(block, out decoded!);

    internal void StoreSequential(long block, RfPipelineBlock decoded)
    {
        _sequential.Add(block, decoded);
        if (!LastSequentialBlock.HasValue || block > LastSequentialBlock.Value)
        {
            LastSequentialBlock = block;
        }
    }

    private void Clear(Dictionary<long, RfPipelineBlock> blocks)
    {
        foreach (RfPipelineBlock block in blocks.Values)
        {
            pipeline.ReleaseStreamBlock(block);
        }
        blocks.Clear();
    }

    private void RemoveBefore(Dictionary<long, RfPipelineBlock> blocks, long firstBlock)
    {
        if (blocks.Count == 0)
        {
            return;
        }
        foreach (long stale in blocks.Keys.Where(key => key < firstBlock).ToArray())
        {
            blocks.Remove(stale, out RfPipelineBlock? removed);
            pipeline.ReleaseStreamBlock(removed!);
        }
    }

    private void Release(RfPipelineBlock block, ICollection<RfPipelineBlock>? deferredReleases)
    {
        if (deferredReleases is null)
        {
            pipeline.ReleaseStreamBlock(block);
        }
        else
        {
            deferredReleases.Add(block);
        }
    }
}
