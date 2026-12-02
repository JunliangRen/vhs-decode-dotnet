namespace VHSDecode.Core.HiFi;

internal sealed record BetaHiFiRfWindow(ReadOnlyMemory<float> Samples, int EmitSamples, long StartSample);

/// <summary>Two seconds of new RF with real 250 ms context on both sides.</summary>
internal sealed class BetaHiFiBlockFramer
{
    private readonly IHiFiSampleReader _reader;
    private readonly int _context;
    private readonly int _emit;
    private readonly float[] _buffer;
    private int _available;
    private int _previousEmit;
    private bool _eof;
    private long _position;

    internal BetaHiFiBlockFramer(int rate, IHiFiSampleReader reader)
    {
        if (rate <= 0 || rate % 4 != 0)
            throw new ArgumentOutOfRangeException(nameof(rate));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _context = rate / 4;
        _emit = checked(rate * 2);
        _buffer = new float[checked(_context * 2 + _emit)];
    }

    internal long InputSamplesRead { get; private set; }

    internal BetaHiFiRfWindow? ReadNext(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_previousEmit > 0)
        {
            _buffer.AsSpan(_previousEmit, _context + _available - _previousEmit).CopyTo(_buffer);
            _available -= _previousEmit;
            _position += _previousEmit;
            _previousEmit = 0;
        }
        int target = _emit + _context;
        while (!_eof && _available < target)
        {
            int requested = target - _available;
            int count = _reader.Read(_buffer.AsSpan(_context + _available, requested), cancellationToken);
            if (count < 0 || count > requested)
                throw new InvalidDataException("Beta RF reader returned an invalid sample count.");
            if (count == 0) _eof = true;
            _available += count;
            InputSamplesRead = checked(InputSamplesRead + count);
        }
        if (_available == 0) return null;
        int emit = Math.Min(_emit, _available);
        int length = checked(_context * 2 + emit);
        _buffer.AsSpan(_context + _available, length - (_context + _available)).Clear();
        _previousEmit = emit;
        return new BetaHiFiRfWindow(_buffer.AsMemory(0, length), emit, _position);
    }
}
