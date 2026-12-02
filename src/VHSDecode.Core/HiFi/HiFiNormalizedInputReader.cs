using System.Buffers;
using VHSDecode.Core.Rf;

namespace VHSDecode.Core.HiFi;

internal interface IHiFiSampleReader : IDisposable
{
    long? TotalSamples { get; }

    int Read(Span<float> destination, CancellationToken cancellationToken = default);
}

internal sealed class HiFiNormalizedInputReader : IHiFiSampleReader
{
    private const int BufferLength = 1024 * 1024;

    private readonly Stream _stream;
    private readonly HiFiRawSampleFormat _format;
    private readonly bool _ownsStream;
    private readonly byte[] _buffer;
    private bool _disposed;

    internal HiFiNormalizedInputReader(
        Stream stream,
        HiFiRawSampleFormat format,
        bool ownsStream)
    {
        _stream = stream;
        _format = format;
        _ownsStream = ownsStream;
        _buffer = ArrayPool<byte>.Shared.Rent(BufferLength);
        int bytesPerSample = HiFiSampleNormalizer.BytesPerSample(format);
        TotalSamples = stream.CanSeek
            ? Math.Max(0, stream.Length - stream.Position) / bytesPerSample
            : null;
    }

    public long? TotalSamples { get; }

    public int Read(Span<float> destination, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int bytesPerSample = HiFiSampleNormalizer.BytesPerSample(_format);
        int totalSamples = 0;
        while (totalSamples < destination.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int sampleCapacity = Math.Min(
                destination.Length - totalSamples,
                _buffer.Length / bytesPerSample);
            int requestedBytes = checked(sampleCapacity * bytesPerSample);
            int bytesRead = ReadUpTo(_buffer.AsSpan(0, requestedBytes), cancellationToken);
            int samplesRead = bytesRead / bytesPerSample;
            if (samplesRead == 0)
            {
                break;
            }

            int completeBytes = checked(samplesRead * bytesPerSample);
            HiFiSampleNormalizer.Normalize(
                _buffer.AsSpan(0, completeBytes),
                destination[totalSamples..],
                _format);
            totalSamples += samplesRead;
            if (bytesRead < requestedBytes)
            {
                break;
            }
        }

        return totalSamples;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ArrayPool<byte>.Shared.Return(_buffer);
        if (_ownsStream)
        {
            _stream.Dispose();
        }
    }

    private int ReadUpTo(Span<byte> destination, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < destination.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = _stream.Read(destination[total..]);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    internal static IHiFiSampleReader OpenWave(string path, HiFiRawSampleFormat format)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            WaveDataInfo info = WavePcm16SampleLoader.ReadWaveInfo(stream);
            stream.Position = info.DataOffset;
            return new HiFiNormalizedInputReader(
                new LengthLimitedStream(stream, info.DataLengthBytes),
                format,
                ownsStream: true);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private sealed class LengthLimitedStream : Stream
    {
        private readonly Stream _inner;
        private long _remaining;

        public LengthLimitedStream(Stream inner, long length)
        {
            _inner = inner;
            _remaining = length;
        }

        public override bool CanRead => true;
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
            int count = checked((int)Math.Min(buffer.Length, _remaining));
            if (count == 0)
            {
                return 0;
            }

            int read = _inner.Read(buffer[..count]);
            _remaining -= read;
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
