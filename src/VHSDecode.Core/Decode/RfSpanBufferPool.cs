namespace VHSDecode.Core.Decode;

/// <summary>Retains at most two exact-length span buffers per stream decoder.</summary>
internal sealed class RfSpanBufferPool(
    bool retainRfDiagnosticChannels, bool retainApproxFloat32Sync, bool retainApproxFloat32FieldPayloads)
{
    private readonly RfSpanBuffers?[] _slots = new RfSpanBuffers?[2];
    private int _closed;

    internal bool IsClosed => Volatile.Read(ref _closed) != 0;

    internal int RetainedCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _slots.Length; i++)
            {
                if (Volatile.Read(ref _slots[i]) is not null)
                {
                    count++;
                }
            }

            return count;
        }
    }

    internal bool IsEmpty => RetainedCount == 0;

    internal bool TryClose() => Interlocked.Exchange(ref _closed, 1) == 0;

    internal RfSpanBuffers Rent(int length, bool compactRfHighPass = false, bool projectRawDemod = false)
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            RfSpanBuffers? candidate = Volatile.Read(ref _slots[i]);
            if (candidate?.Length == length
                && (candidate.LdRfHighPassFloat32 is not null) == compactRfHighPass
                && (candidate.LdRawDemodNyquistMask is not null) == projectRawDemod
                && ReferenceEquals(Interlocked.CompareExchange(ref _slots[i], null, candidate), candidate))
            {
                return candidate;
            }
        }

        return new RfSpanBuffers(length, retainRfDiagnosticChannels,
            retainApproxFloat32Sync, retainApproxFloat32FieldPayloads, compactRfHighPass, projectRawDemod);
    }

    internal void Return(RfSpanBuffers buffers)
    {
        if (IsClosed)
        {
            return;
        }

        for (int i = 0; i < _slots.Length; i++)
        {
            if (Volatile.Read(ref _slots[i])?.Length == buffers.Length)
            {
                return;
            }
        }

        for (int i = 0; i < _slots.Length; i++)
        {
            if (Interlocked.CompareExchange(ref _slots[i], buffers, null) is null)
            {
                if (IsClosed)
                {
                    _ = Interlocked.CompareExchange(ref _slots[i], null, buffers);
                }

                return;
            }
        }
    }

    internal void Clear()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            _ = Interlocked.Exchange(ref _slots[i], null);
        }
    }
}

internal sealed class RfSpanBuffers
{
    private double[]? _chroma;
    private short[]? _efm;
    private double[]? _audioLeft;
    private double[]? _audioRight;
    private double[]? _videoBurst;
    private double[]? _videoPilot;

    internal RfSpanBuffers(
        int length,
        bool retainRfDiagnosticChannels,
        bool retainApproxFloat32Sync = false,
        bool retainApproxFloat32FieldPayloads = false,
        bool compactRfHighPass = false,
        bool projectRawDemod = false)
    {
        Length = length;
        Input = retainRfDiagnosticChannels ? new double[length] : [];
        Video = retainApproxFloat32FieldPayloads ? [] : new double[length];
        VideoFloat32 = retainApproxFloat32FieldPayloads ? new float[length] : null;
        DemodRaw = retainRfDiagnosticChannels && !projectRawDemod ? new double[length] : [];
        LdRawDemodNyquistMask = projectRawDemod ? new byte[length] : null;
        Envelope = new double[length];
        VideoLowPass = retainApproxFloat32Sync ? [] : new double[length];
        VideoLowPassFloat32 = retainApproxFloat32Sync ? new float[length] : null;
        RfHighPass = retainRfDiagnosticChannels && !compactRfHighPass
            ? new double[length] : [];
        LdRfHighPassFloat32 = compactRfHighPass ? new float[length] : null;
    }

    internal int Length { get; }

    internal double[] Input { get; }

    internal double[] Video { get; }

    internal float[]? VideoFloat32 { get; }

    internal double[] DemodRaw { get; }

    internal byte[]? LdRawDemodNyquistMask { get; }

    internal double[] Envelope { get; }

    internal double[] VideoLowPass { get; }

    internal float[]? VideoLowPassFloat32 { get; }

    internal double[] RfHighPass { get; }
    internal float[]? LdRfHighPassFloat32 { get; }

    internal double[] GetChroma() => _chroma ??= new double[Length];

    internal short[] GetEfm() => _efm ??= new short[Length];

    internal double[] GetVideoBurst() => _videoBurst ??= new double[Length];

    internal double[] GetVideoPilot() => _videoPilot ??= new double[Length];

    internal (double[] Left, double[] Right) GetAudio(int length)
    {
        if (_audioLeft?.Length != length || _audioRight?.Length != length)
        {
            _audioLeft = new double[length];
            _audioRight = new double[length];
        }

        return (_audioLeft!, _audioRight!);
    }
}
