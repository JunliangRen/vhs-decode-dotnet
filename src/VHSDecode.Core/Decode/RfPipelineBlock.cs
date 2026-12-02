using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

public sealed record RfPipelineBlock(double[] Input, RfDemodulatedBlock Demodulated)
{
    private RfStreamOutputBufferPool.BufferSet? _streamOutputBufferLease;

    private RfPipelineBlock(RfPipelineBlock original)
    {
        Input = original.Input;
        Demodulated = original.Demodulated;
    }

    internal void AttachStreamOutputBufferLease(
        RfStreamOutputBufferPool.BufferSet buffers)
    {
        ArgumentNullException.ThrowIfNull(buffers);
        if (Interlocked.CompareExchange(
                ref _streamOutputBufferLease,
                buffers,
                comparand: null) is not null)
        {
            throw new InvalidOperationException(
                "The RF pipeline block already owns a stream output buffer lease.");
        }
    }

    internal RfStreamOutputBufferPool.BufferSet?
        TryTakeStreamOutputBufferLease(object leaseOwner)
    {
        ArgumentNullException.ThrowIfNull(leaseOwner);
        RfStreamOutputBufferPool.BufferSet? observed =
            Volatile.Read(ref _streamOutputBufferLease);
        if (observed is null || !observed.IsOwnedBy(leaseOwner))
        {
            return null;
        }

        return ReferenceEquals(
                Interlocked.CompareExchange(
                    ref _streamOutputBufferLease,
                    null,
                    observed),
                observed)
            ? observed
            : null;
    }

    public bool Equals(RfPipelineBlock? other) =>
        ReferenceEquals(this, other)
        || (other is not null
            && EqualityContract == other.EqualityContract
            && EqualityComparer<double[]>.Default.Equals(Input, other.Input)
            && EqualityComparer<RfDemodulatedBlock>.Default.Equals(
                Demodulated,
                other.Demodulated));

    public override int GetHashCode()
    {
        int hashCode = EqualityComparer<Type>.Default.GetHashCode(
            EqualityContract);
        hashCode = (hashCode * -1521134295)
            + EqualityComparer<double[]>.Default.GetHashCode(Input);
        return (hashCode * -1521134295)
            + EqualityComparer<RfDemodulatedBlock>.Default.GetHashCode(
                Demodulated);
    }

    public override string ToString() =>
        $"RfPipelineBlock {{ Input = {Input}, Demodulated = {Demodulated} }}";
}
