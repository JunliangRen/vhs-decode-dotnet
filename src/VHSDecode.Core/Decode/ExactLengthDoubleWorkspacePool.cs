namespace VHSDecode.Core.Decode;

internal sealed class ExactLengthDoubleWorkspacePool
{
    private readonly Lock _gate = new();
    private readonly List<double[]> _retained = [];
    private readonly int _maximumRetained;
    private int _createdCount;

    internal ExactLengthDoubleWorkspacePool(int maximumRetained)
    {
        _maximumRetained = maximumRetained > 0
            ? maximumRetained
            : throw new ArgumentOutOfRangeException(nameof(maximumRetained));
    }

    internal int CreatedCount => Volatile.Read(ref _createdCount);

    internal int RetainedCount
    {
        get
        {
            lock (_gate)
            {
                return _retained.Count;
            }
        }
    }

    internal Lease Rent(int length)
    {
        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        lock (_gate)
        {
            for (int index = _retained.Count - 1; index >= 0; index--)
            {
                double[] buffer = _retained[index];
                if (buffer.Length == length)
                {
                    _retained.RemoveAt(index);
                    return new Lease(this, buffer);
                }
            }
        }

        Interlocked.Increment(ref _createdCount);
        return new Lease(this, new double[length]);
    }

    private void Return(double[] buffer)
    {
        lock (_gate)
        {
            if (_retained.Count < _maximumRetained)
            {
                _retained.Add(buffer);
            }
        }
    }

    internal sealed class Lease : IDisposable
    {
        private ExactLengthDoubleWorkspacePool? _owner;

        internal Lease(ExactLengthDoubleWorkspacePool owner, double[] buffer)
        {
            _owner = owner;
            Buffer = buffer;
        }

        internal double[] Buffer { get; }

        public void Dispose()
            => Interlocked.Exchange(ref _owner, null)?.Return(Buffer);
    }
}
