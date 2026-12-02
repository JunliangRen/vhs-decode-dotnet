using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal sealed class RfStreamOutputBufferPool(bool useCompactFloat32Outputs, bool useDirectLease)
{
    // Bounds idle reuse at the decoded cache's maximum configured capacity.
    internal const int MaximumRetainedSets = 48;

    private readonly ConcurrentStack<BufferSet> _idle = new();
    private readonly ConditionalWeakTable<RfPipelineBlock, BufferSet> _leases = new();
    private readonly object _leaseOwner = new();
    private int _retainedCount;
    private int _createdCount;
    private int _closed;

    internal int RetainedCount => Volatile.Read(ref _retainedCount);

    internal int CreatedCount => Volatile.Read(ref _createdCount);

    internal bool UsesDirectLease => useDirectLease;

    internal BufferSet Rent(int length)
    {
        while (_idle.TryPop(out BufferSet? buffers))
        {
            Interlocked.Decrement(ref _retainedCount);
            if (buffers.Length == length)
            {
                return buffers;
            }
        }

        Interlocked.Increment(ref _createdCount);
        return new BufferSet(length, useCompactFloat32Outputs, _leaseOwner);
    }

    internal void Publish(RfPipelineBlock block, BufferSet buffers)
    {
        if (useDirectLease)
        {
            block.AttachStreamOutputBufferLease(buffers);
        }
        else
        {
            _leases.Add(block, buffers);
        }
    }

    internal void Release(RfPipelineBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        if (useDirectLease)
        {
            if (block.TryTakeStreamOutputBufferLease(_leaseOwner) is { } buffers)
            {
                Return(buffers);
            }
        }
        else if (_leases.TryGetValue(block, out BufferSet? buffers) && _leases.Remove(block))
        {
            Return(buffers);
        }
    }

    internal void Return(BufferSet buffers)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        int retained = Interlocked.Increment(ref _retainedCount);
        if (retained > MaximumRetainedSets)
        {
            Interlocked.Decrement(ref _retainedCount);
            return;
        }

        _idle.Push(buffers);
        if (Volatile.Read(ref _closed) != 0 && _idle.TryPop(out _))
        {
            Interlocked.Decrement(ref _retainedCount);
        }
    }

    internal bool TryClose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return false;
        }

        while (_idle.TryPop(out _))
        {
            Interlocked.Decrement(ref _retainedCount);
        }

        return true;
    }

    internal sealed class BufferSet
    {
        private readonly object _leaseOwner;

        internal BufferSet(
            int length,
            bool useCompactApproxFloat32Outputs,
            object leaseOwner)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            ArgumentNullException.ThrowIfNull(leaseOwner);
            _leaseOwner = leaseOwner;
            Length = length;
            Demodulated = new RfDemodulatedBlockOutputBuffers(
                length,
                useCompactApproxFloat32Outputs);
            Chroma = new float[length];
        }

        internal int Length { get; }

        internal RfDemodulatedBlockOutputBuffers Demodulated { get; }

        internal float[] Chroma { get; }

        internal bool IsOwnedBy(object leaseOwner) =>
            ReferenceEquals(_leaseOwner, leaseOwner);
    }
}
