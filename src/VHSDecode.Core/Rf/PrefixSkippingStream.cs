namespace VHSDecode.Core.Rf;

internal sealed class PrefixSkippingStream : Stream
{
    private readonly Stream _source;
    private long _remainingBytes;
    private byte[]? _discardBuffer;
    private bool _disposed;

    internal PrefixSkippingStream(Stream source, long bytesToSkip)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(bytesToSkip);
        if (!source.CanRead)
        {
            throw new ArgumentException("Source stream must be readable.", nameof(source));
        }

        _source = source;
        _remainingBytes = bytesToSkip;
    }

    public override bool CanRead => !_disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
        => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (_remainingBytes > 0)
        {
            int discardLength = checked((int)Math.Min(_remainingBytes, 64 * 1024));
            _discardBuffer ??= GC.AllocateUninitializedArray<byte>(64 * 1024);
            int read = _source.Read(_discardBuffer, 0, discardLength);
            if (read == 0)
            {
                return 0;
            }

            _remainingBytes -= read;
        }

        return _source.Read(buffer);
    }

    public override void Flush()
        => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin)
        => throw new NotSupportedException();

    public override void SetLength(long value)
        => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
        => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (disposing)
        {
            _source.Dispose();
        }

        base.Dispose(disposing);
    }
}
