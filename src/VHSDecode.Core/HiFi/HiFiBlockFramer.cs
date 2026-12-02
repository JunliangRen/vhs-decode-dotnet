namespace VHSDecode.Core.HiFi;

internal sealed record HiFiDecodeJob(
    int BlockNumber,
    float[] Samples,
    int FramesRead,
    bool IsLastBlock,
    int PlanInputSamples);

internal sealed class HiFiBlockFramer
{
    private readonly HiFiDecodePlan _plan;
    private readonly IHiFiSampleReader _reader;
    private readonly int _blockSize;
    private readonly int _readOverlap;
    private readonly int _discardOverlap;
    private readonly int _readLength;
    private float[]? _previousOverlap;
    private float[]? _previousBlock;
    private bool _finished;

    public HiFiBlockFramer(HiFiDecodePlan plan, IHiFiSampleReader reader)
    {
        _plan = plan ?? throw new ArgumentNullException(nameof(plan));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _blockSize = plan.InitialBlockSizes.InputSamples;
        _readOverlap = plan.BlockOverlap.ReadSamples;
        _discardOverlap = plan.BlockOverlap.InputSamples;
        _readLength = checked(_blockSize - _readOverlap);
        if (_readLength <= 0)
        {
            throw new InvalidOperationException("HiFi block overlap is not smaller than its block size.");
        }
    }

    private int _blockCount;
    private long _inputSamplesRead;

    public int BlockCount => Volatile.Read(ref _blockCount);
    public long InputSamplesRead => Volatile.Read(ref _inputSamplesRead);

    public HiFiDecodeJob? ReadNext(CancellationToken cancellationToken = default)
    {
        if (_finished)
        {
            return null;
        }

        var input = new float[_readLength];
        int framesRead = _reader.Read(input, cancellationToken);
        Volatile.Write(
            ref _inputSamplesRead,
            checked(_inputSamplesRead + framesRead));
        bool isLastBlock = framesRead < input.Length;
        int blockNumber = _blockCount++;

        float[] block;
        int planInputSamples;
        if (blockNumber == 0)
        {
            planInputSamples = checked(framesRead + (_readOverlap - _discardOverlap));
            block = new float[Math.Max(planInputSamples, 1)];
            int prefixLength = Math.Min(_discardOverlap, block.Length);
            input.AsSpan(0, Math.Min(prefixLength, input.Length)).CopyTo(block);
            int copyLength = Math.Min(framesRead, block.Length - prefixLength);
            input.AsSpan(0, copyLength).CopyTo(block.AsSpan(prefixLength));
        }
        else if (isLastBlock && framesRead > 0)
        {
            planInputSamples = _blockSize;
            block = new float[_blockSize];
            int blockInputOffset = checked(_blockSize - (framesRead + _discardOverlap));
            if (blockInputOffset < 0)
            {
                throw new InvalidDataException("HiFi final block is larger than the configured block size.");
            }

            input.AsSpan(0, framesRead).CopyTo(block.AsSpan(blockInputOffset));
            float[] previousBlock = _previousBlock
                ?? throw new InvalidDataException("HiFi final block has no previous overlap source.");
            int previousOffset = checked(previousBlock.Length - blockInputOffset);
            previousBlock.AsSpan(previousOffset, blockInputOffset).CopyTo(block);
        }
        else
        {
            planInputSamples = _blockSize;
            block = new float[_blockSize];
            if (_previousOverlap is not null)
            {
                _previousOverlap.CopyTo(block, 0);
            }

            input.AsSpan(0, framesRead).CopyTo(block.AsSpan(_readOverlap));
        }

        if (!isLastBlock)
        {
            _previousOverlap = new float[_readOverlap];
            int overlapStart = Math.Max(0, block.Length - _readOverlap);
            int overlapLength = Math.Min(_readOverlap, block.Length);
            block.AsSpan(overlapStart, overlapLength)
                .CopyTo(_previousOverlap.AsSpan(_readOverlap - overlapLength));
            _previousBlock = new float[_blockSize];
            block.AsSpan(0, Math.Min(block.Length, _blockSize)).CopyTo(_previousBlock);
        }

        _finished = isLastBlock;
        return new HiFiDecodeJob(
            blockNumber,
            block,
            framesRead,
            isLastBlock,
            planInputSamples);
    }
}
