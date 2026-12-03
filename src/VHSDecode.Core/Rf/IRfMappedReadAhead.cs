namespace VHSDecode.Core.Rf;

internal interface IRfReadAheadSource : IRfSampleLoader
{
    IRfMappedReadAhead? MappedReadAhead { get; }

    // A declined read leaves input positions and buffered samples available for blocking reads.
    bool TryConsumeExact(long sample, int readLength, out double[]? result);
}

internal interface IRfMappedReadAhead
{
    // Setup remains separate from opening the underlying mapped reader.
    void EnableMappedReadAhead(CancellationToken cancellationToken);

    bool HasExactFifoWithoutWait();

    IRfReadAheadCompletion? ActiveCompletion { get; }
}

internal interface IRfReadAheadCompletion
{
    void Complete();
}
