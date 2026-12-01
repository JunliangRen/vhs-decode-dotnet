namespace VHSDecode.Core.Decode;

internal sealed class ExactLengthDoubleWorkspaceCache
{
    private readonly double[]?[] _buffers;
    private int _nextReplacement;

    internal ExactLengthDoubleWorkspaceCache(int capacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        _buffers = new double[]?[capacity];
    }

    internal double[] Get(int length)
    {
        for (int i = 0; i < _buffers.Length; i++)
        {
            if (_buffers[i]?.Length == length)
            {
                return _buffers[i]!;
            }
        }

        for (int i = 0; i < _buffers.Length; i++)
        {
            if (_buffers[i] is null)
            {
                return _buffers[i] = new double[length];
            }
        }

        int replacement = _nextReplacement;
        _nextReplacement = (_nextReplacement + 1) % _buffers.Length;
        return _buffers[replacement] = new double[length];
    }
}
