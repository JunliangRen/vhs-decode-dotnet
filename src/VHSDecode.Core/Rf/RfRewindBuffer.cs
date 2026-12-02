namespace VHSDecode.Core.Rf;

// Offsets are relative to the oldest retained element. The loader owns the
// cursor and decides when a seek invalidates this history.
internal struct RfRewindBuffer<T> where T : unmanaged
{
    private T[]? _data;
    private int _start;

    internal int Count { get; private set; }

    internal void Append(ReadOnlySpan<T> source, int capacity)
    {
        if (source.IsEmpty)
        {
            return;
        }

        T[] data = _data ??= GC.AllocateUninitializedArray<T>(capacity);
        if (source.Length >= data.Length)
        {
            source[^data.Length..].CopyTo(data);
            _start = 0;
            Count = data.Length;
            return;
        }

        int writeStart = (_start + Count) % data.Length;
        int first = Math.Min(source.Length, data.Length - writeStart);
        source[..first].CopyTo(data.AsSpan(writeStart));
        if (first < source.Length)
        {
            source[first..].CopyTo(data);
        }

        int combinedCount = Count + source.Length;
        if (combinedCount > data.Length)
        {
            _start = (_start + combinedCount - data.Length) % data.Length;
            Count = data.Length;
        }
        else
        {
            Count = combinedCount;
        }
    }

    internal readonly void Copy(int offset, Span<T> destination)
    {
        if (destination.IsEmpty)
        {
            return;
        }

        T[] data = _data ?? throw new InvalidOperationException("RF rewind buffer was not initialized.");
        int sourceStart = (_start + offset) % data.Length;
        int first = Math.Min(destination.Length, data.Length - sourceStart);
        data.AsSpan(sourceStart, first).CopyTo(destination);
        if (first < destination.Length)
        {
            data.AsSpan(0, destination.Length - first).CopyTo(destination[first..]);
        }
    }

    internal void Clear()
    {
        _start = 0;
        Count = 0;
    }
}
