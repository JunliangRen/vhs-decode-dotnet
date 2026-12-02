namespace VHSDecode.Core.Rf;

internal sealed class ReusableRfDecodeBuffers
{
    internal const int MaximumLength = 32 * 1024;
    internal const int MaximumCount = 48;

    private readonly object _gate = new();
    private readonly double[]?[] _buffers = new double[]?[MaximumCount];
    private int _count;
    private bool _closed;

    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    internal double[] Rent(int length)
    {
        lock (_gate)
        {
            for (int i = _count - 1; i >= 0; i--)
            {
                double[] candidate = _buffers[i]!;
                if (candidate.Length == length)
                {
                    int last = --_count;
                    _buffers[i] = _buffers[last];
                    _buffers[last] = null;
                    return candidate;
                }
            }
        }

        return GC.AllocateUninitializedArray<double>(length);
    }

    internal void Return(double[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        lock (_gate)
        {
            if (!_closed && buffer.Length <= MaximumLength && _count < _buffers.Length)
            {
                _buffers[_count++] = buffer;
            }
        }
    }

    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            Array.Clear(_buffers);
            _count = 0;
        }
    }
}
