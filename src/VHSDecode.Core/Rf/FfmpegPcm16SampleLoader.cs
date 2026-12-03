using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace VHSDecode.Core.Rf;

internal enum FfmpegPcm16SeekMode
{
    Exact,
    FastInput,
    MappedIndexedRawFlac
}

public sealed class FfmpegPcm16SampleLoader : IReusableRfSampleLoader, IRfReadAheadCompletion, IDisposable
{
    public const int ContainerAudioSampleRateHz = 40_000;
    public const int DefaultRewindSize = Pcm16RfReadDefaults.RewindBytes;
    public const int DefaultSeekThreshold = Pcm16RfReadDefaults.SeekThresholdBytes;
    private const int ReusableBlockLength = 32 * 1024;

    private readonly string _filename;
    private readonly Func<string, long, int, byte[]?>? _readSegment;
    private readonly Func<string, long, Stream>? _openOutput;
    private readonly Func<int?>? _exitCodeAfterOutputEnd;
    private readonly Func<string>? _stderrProvider;
    private readonly FfmpegPcm16SeekMode _seekMode;
    private readonly RawFlacFrameIndex? _indexedRawFlacFrameIndex;
    private readonly PyAvRawFlacSampleMapper? _restartSampleMapper;
    private readonly FfmpegPcm16Input _input = new();
    private Stream? _output;
    private long _positionBytes;
    private RfRewindBuffer<byte> _rewind;
    private byte[]? _discardBuffer;
    private byte[]? _blockPcmBuffer;
    private double[]? _returnedBlock;
    private bool _disposed;
    private CancellationToken? _readAheadToken;
    private FfmpegMappedReadAhead? _readAhead;

    public FfmpegPcm16SampleLoader(string filename)
        : this(filename, fastInputSeek: false)
    {
    }

    internal FfmpegPcm16SampleLoader(
        string filename,
        bool fastInputSeek,
        int rewindSize = DefaultRewindSize)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            throw new ArgumentException("Input filename must not be empty.", nameof(filename));
        }

        _filename = filename;
        _openOutput = OpenFfmpegOutput;
        _seekMode = fastInputSeek
            ? FfmpegPcm16SeekMode.FastInput
            : FfmpegPcm16SeekMode.Exact;
        RewindSize = rewindSize > 0
            ? rewindSize
            : throw new ArgumentOutOfRangeException(nameof(rewindSize));
        SeekThreshold = DefaultSeekThreshold;
    }

    internal FfmpegPcm16SampleLoader(
        string filename,
        RawFlacFrameIndex frameIndex,
        PyAvRawFlacSampleMapper restartSampleMapper,
        int rewindSize = DefaultRewindSize)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            throw new ArgumentException("Input filename must not be empty.", nameof(filename));
        }

        _filename = filename;
        _openOutput = OpenFfmpegOutput;
        _seekMode = FfmpegPcm16SeekMode.MappedIndexedRawFlac;
        _indexedRawFlacFrameIndex = frameIndex
            ?? throw new ArgumentNullException(nameof(frameIndex));
        _restartSampleMapper = restartSampleMapper
            ?? throw new ArgumentNullException(nameof(restartSampleMapper));
        RewindSize = rewindSize > 0
            ? rewindSize
            : throw new ArgumentOutOfRangeException(nameof(rewindSize));
        SeekThreshold = DefaultSeekThreshold;
    }

    internal FfmpegPcm16SampleLoader(
        string filename,
        PyAvRawFlacSampleMapper restartSampleMapper,
        Func<string, long, Stream> openOutput,
        int rewindSize,
        int seekThreshold,
        Func<int?>? exitCodeAfterOutputEnd = null,
        Func<string>? stderrProvider = null)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            throw new ArgumentException("Input filename must not be empty.", nameof(filename));
        }

        _filename = filename;
        _openOutput = openOutput ?? throw new ArgumentNullException(nameof(openOutput));
        _exitCodeAfterOutputEnd = exitCodeAfterOutputEnd;
        _stderrProvider = stderrProvider;
        _seekMode = FfmpegPcm16SeekMode.MappedIndexedRawFlac;
        _restartSampleMapper = restartSampleMapper
            ?? throw new ArgumentNullException(nameof(restartSampleMapper));
        RewindSize = rewindSize > 0
            ? rewindSize
            : throw new ArgumentOutOfRangeException(nameof(rewindSize));
        SeekThreshold = seekThreshold > 0
            ? seekThreshold
            : throw new ArgumentOutOfRangeException(nameof(seekThreshold));
    }

    public FfmpegPcm16SampleLoader(string filename, Func<string, long, int, byte[]?> readSegment)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            throw new ArgumentException("Input filename must not be empty.", nameof(filename));
        }

        _filename = filename;
        _readSegment = readSegment ?? throw new ArgumentNullException(nameof(readSegment));
        RewindSize = DefaultRewindSize;
        SeekThreshold = DefaultSeekThreshold;
    }

    public FfmpegPcm16SampleLoader(
        string filename,
        Func<string, long, Stream> openOutput,
        int rewindSize = DefaultRewindSize,
        int seekThreshold = DefaultSeekThreshold,
        Func<int?>? exitCodeAfterOutputEnd = null,
        Func<string>? stderrProvider = null)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            throw new ArgumentException("Input filename must not be empty.", nameof(filename));
        }

        _filename = filename;
        _openOutput = openOutput ?? throw new ArgumentNullException(nameof(openOutput));
        _exitCodeAfterOutputEnd = exitCodeAfterOutputEnd;
        _stderrProvider = stderrProvider;
        RewindSize = rewindSize > 0 ? rewindSize : throw new ArgumentOutOfRangeException(nameof(rewindSize));
        SeekThreshold = seekThreshold > 0 ? seekThreshold : throw new ArgumentOutOfRangeException(nameof(seekThreshold));
    }

    ~FfmpegPcm16SampleLoader()
    {
        Dispose();
    }

    public int RewindSize { get; }

    public int SeekThreshold { get; }

    internal bool FastInputSeek => _seekMode == FfmpegPcm16SeekMode.FastInput;

    internal FfmpegPcm16SeekMode SeekMode => _seekMode;

    internal bool UsesRestartSampleMapping => _restartSampleMapper is not null;

    internal void EnableMappedReadAhead(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_seekMode != FfmpegPcm16SeekMode.MappedIndexedRawFlac || _output is not null)
        {
            throw new InvalidOperationException("PCM read-ahead requires an unused mapped indexed loader.");
        }

        _readAheadToken = cancellationToken;
    }

    internal bool TryResolveInputSample(long logicalSample, out long inputSample)
    {
        inputSample = logicalSample;
        if (logicalSample < 0)
        {
            return false;
        }

        return _restartSampleMapper?.TryMapRestartSample(logicalSample, out inputSample)
            ?? true;
    }

    public double[]? Read(Stream stream, long sample, int readLength)
        => ReadCore(sample, readLength, reuseBlock: false);

    bool IReusableRfSampleLoader.ReuseForSequentialDecode => true;

    double[]? IReusableRfSampleLoader.ReadReusable(Stream stream, long sample, int readLength)
        => ReadCore(sample, readLength, reuseBlock: readLength == ReusableBlockLength);

    void IReusableRfSampleLoader.ReturnReusable(double[] buffer)
    {
        if (buffer.Length == ReusableBlockLength && _readSegment is null)
        {
            Interlocked.CompareExchange(ref _returnedBlock, buffer, null);
        }
    }

    private double[]? ReadCore(long sample, int readLength, bool reuseBlock)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (sample < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sample), "Sample offset must be non-negative.");
        }

        if (readLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(readLength), "Read length must be non-negative.");
        }

        if (readLength == 0)
        {
            return [];
        }

        if (_readSegment is not null)
        {
            return ReadSegment(sample, readLength);
        }

        return ReadStreaming(sample, readLength, reuseBlock);
    }

    internal bool TryReadInt16(
        Stream stream,
        long sample,
        Span<short> destination,
        out int samplesRead)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegative(sample);
        samplesRead = 0;
        if (destination.IsEmpty)
        {
            return true;
        }
        if (!BitConverter.IsLittleEndian)
        {
            return false;
        }

        Span<byte> destinationBytes = MemoryMarshal.AsBytes(destination);
        if (_readSegment is not null)
        {
            byte[]? segment = _readSegment(_filename, sample, destination.Length);
            if (segment is null)
            {
                return true;
            }

            int completeBytes = Math.Min(segment.Length, destinationBytes.Length)
                & ~(sizeof(short) - 1);
            segment.AsSpan(0, completeBytes).CopyTo(destinationBytes);
            samplesRead = completeBytes / sizeof(short);
            return true;
        }

        int bytesRead = ReadStreamingPcm16Bytes(sample, destinationBytes);
        samplesRead = bytesRead / sizeof(short);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _blockPcmBuffer = null;
        Interlocked.Exchange(ref _returnedBlock, null);
        CloseProcess();
        GC.SuppressFinalize(this);
    }

    public static string FormatSeekSeconds(
        long sample,
        int containerAudioSampleRateHz = ContainerAudioSampleRateHz)
        => FfmpegPcm16InputProtocol.FormatSeekSeconds(sample, containerAudioSampleRateHz);

    public static IReadOnlyList<string> BuildFfmpegArguments(
        string filename,
        long sample,
        int containerAudioSampleRateHz = ContainerAudioSampleRateHz,
        bool fastInputSeek = false)
        => FfmpegPcm16InputProtocol.BuildFfmpegArguments(
            filename, sample, containerAudioSampleRateHz, fastInputSeek);

    internal static IReadOnlyList<string> BuildPyAvFramedFfmpegArguments(
        string filename,
        long targetSample,
        int sampleRateHz)
        => FfmpegPcm16InputProtocol.BuildPyAvFramedFfmpegArguments(filename, targetSample, sampleRateHz);

    private double[]? ReadSegment(long sample, int readLength)
    {
        Func<string, long, int, byte[]?> readSegment =
            _readSegment ?? throw new InvalidOperationException("Segment reader is not configured.");
        byte[]? buffer = readSegment(_filename, sample, readLength);
        if (buffer is null || buffer.Length != checked(readLength * 2))
        {
            return null;
        }

        return DecodePcm16(buffer, readLength);
    }

    private double[]? ReadStreaming(long sample, int readLength, bool reuseBlock)
    {
        int byteCount = checked(readLength * sizeof(short));
        byte[] data = reuseBlock
            ? _blockPcmBuffer ??= GC.AllocateUninitializedArray<byte>(byteCount)
            : GC.AllocateUninitializedArray<byte>(byteCount);
        int bytesRead = ReadStreamingPcm16Bytes(sample, data);
        if (bytesRead < data.Length)
        {
            return null;
        }

        double[]? output = reuseBlock ? Interlocked.Exchange(ref _returnedBlock, null) : null;
        return DecodePcm16(data, readLength, output);
    }

    private int ReadStreamingPcm16Bytes(long sample, Span<byte> destination)
    {
        long sampleBytes = checked(sample * 2);
        int remainingBytes = destination.Length;
        EnsureStarted(sample);
        int rewindOffset = 0;
        int bufferedBytes = 0;

        if (sampleBytes < _positionBytes)
        {
            long rewindStart = _positionBytes - _rewind.Count;
            if (sampleBytes < rewindStart)
            {
                RestartAt(sample);
            }
            else
            {
                rewindOffset = checked((int)(sampleBytes - rewindStart));
                bufferedBytes = Math.Min(remainingBytes, _rewind.Count - rewindOffset);
                sampleBytes += bufferedBytes;
                remainingBytes -= bufferedBytes;
            }
        }

        if (sampleBytes > _positionBytes)
        {
            long gap = sampleBytes - _positionBytes;
            if (gap > SeekThreshold)
            {
                RestartAt(sample);
            }
            else
            {
                while (sampleBytes > _positionBytes)
                {
                    int discardCount = checked((int)Math.Min(sampleBytes - _positionBytes, RewindSize));
                    if (DiscardData(discardCount) == 0)
                    {
                        return 0;
                    }
                }
            }
        }

        _rewind.Copy(rewindOffset, destination[..bufferedBytes]);
        int freshBytes = remainingBytes > 0
            ? ReadData(destination.Slice(bufferedBytes, remainingBytes))
            : 0;
        return bufferedBytes + freshBytes;
    }

    private static double[] DecodePcm16(byte[] buffer, int sampleCount, double[]? output = null)
    {
        if (output is not null && BitConverter.IsLittleEndian)
        {
            Pcm16SampleConversion.ToDouble(MemoryMarshal.Cast<byte, short>(buffer), output);
            return output;
        }

        output ??= new double[sampleCount];
        for (int i = 0; i < output.Length; i++)
        {
            output[i] = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i * 2, 2));
        }

        return output;
    }

    private void EnsureStarted(long sample)
    {
        if (_output is not null)
        {
            return;
        }

        OpenAt(sample);
    }

    private void RestartAt(long sample)
    {
        OpenAt(sample);
    }

    private void OpenAt(long sample)
    {
        CloseProcess(restarting: true);
        Func<string, long, Stream> openOutput =
            _openOutput ?? throw new InvalidOperationException("Streaming ffmpeg output is not configured.");
        if (!TryResolveInputSample(sample, out long inputSample))
        {
            throw new InvalidOperationException(
                $"Could not map PyAV RF sample {sample} to a physical FLAC position.");
        }

        _output = openOutput(_filename, inputSample);
        _positionBytes = checked(sample * 2);
        _rewind.Clear();
    }

    private Stream OpenFfmpegOutput(string filename, long sample)
        => _input.Open(filename, sample, _seekMode, _indexedRawFlacFrameIndex);

    internal static bool TryParsePyAvAudioFrameGeometry(string line, out PyAvAudioFrameGeometry geometry)
        => FfmpegPcm16InputProtocol.TryParsePyAvAudioFrameGeometry(line, out geometry);

    private int DiscardData(int count)
    {
        if (count == 0)
        {
            return 0;
        }

        if (_discardBuffer is null || _discardBuffer.Length < count)
        {
            _discardBuffer = GC.AllocateUninitializedArray<byte>(count);
        }

        return ReadData(_discardBuffer.AsSpan(0, count));
    }

    private int ReadData(Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        Stream output = _output ?? throw new InvalidOperationException("FFmpeg output stream was not opened.");
        int total = 0;
        while (total < destination.Length)
        {
            int read = output.Read(destination[total..]);
            if (read == 0)
            {
                _input.ThrowIfProcessFailed(_filename, _exitCodeAfterOutputEnd, _stderrProvider);
                break;
            }

            total += read;
        }

        _positionBytes += total;
        _rewind.Append(destination[..total], RewindSize);
        if (total == destination.Length && _readAhead is null && _readAheadToken is { } cancellationToken)
        {
            // The first full foreground read has consumed any indexed prefix
            // and committed the original rewind. Continue this exact pipe.
            _readAhead = _input.StartReadAhead(output, cancellationToken);
            _output = _readAhead.Output;
        }

        return total;
    }

    internal static bool HasStreamingFailure(int? exitCode, Exception? rawFlacPumpException)
        => FfmpegPcm16Input.HasStreamingFailure(exitCode, rawFlacPumpException);

    private void CloseProcess(bool restarting = false)
    {
        if (_readAhead is { } buffered)
        {
            if (CloseReadAheadProcess(buffered, requireCompletion: restarting) is { } failure && restarting)
            {
                throw new IOException("Could not close the previous mapped FFmpeg PCM stream before seeking.", failure);
            }

            return;
        }

        try
        {
            _input.Close(_output);
        }
        finally
        {
            ResetReadState();
        }
    }

    internal bool HasActiveMappedReadAhead => _readAhead is not null;

    internal bool TryConsumeExact(long sample, int readLength, out double[]? result)
    {
        result = null;
        if (_disposed || _seekMode != FfmpegPcm16SeekMode.MappedIndexedRawFlac
            || _readAhead is not { IsClosing: false } readAhead || !ReferenceEquals(_output, readAhead.Output)
            || sample < 0 || readLength is <= 0 or > 32_768
            || sample > (long.MaxValue - readLength * sizeof(short)) / sizeof(short))
        {
            return false;
        }

        long start = sample * sizeof(short);
        long rewindStart = _positionBytes - _rewind.Count;
        if (start < rewindStart || start > _positionBytes)
        {
            return false;
        }

        byte[] data = GC.AllocateUninitializedArray<byte>(readLength * sizeof(short));
        int rewound = (int)Math.Min(data.Length, _positionBytes - start);
        if (rewound != 0)
        {
            _rewind.Copy((int)(start - rewindStart), data.AsSpan(0, rewound));
        }

        Span<byte> fresh = data.AsSpan(rewound);
        if (!readAhead.Output.TryConsumeExact(fresh))
        {
            return false;
        }

        _positionBytes += fresh.Length;
        _rewind.Append(fresh, RewindSize);
        result = DecodePcm16(data, readLength);
        return true;
    }

    void IRfReadAheadCompletion.Complete()
    {
        if (_readAhead is not { } readAhead)
        {
            return;
        }

        int? processId = readAhead.IsClosing ? null : _input.ProcessId;
        if (CloseReadAheadProcess(readAhead, requireCompletion: true) is { } failure)
        {
            string process = processId.HasValue ? $" (PID {processId.Value})" : string.Empty;
            throw new IOException($"Could not close the mapped FFmpeg PCM stream{process}: {failure.Message}", failure);
        }
    }

    private Exception? CloseReadAheadProcess(FfmpegMappedReadAhead readAhead, bool requireCompletion)
    {
        Exception? failure = readAhead.Close(requireCompletion, out bool release);
        if (release)
        {
            _input.Reset();
            ResetReadState();
        }

        return failure;
    }

    private void ResetReadState()
    {
        _output = null;
        _readAhead = null;
        _positionBytes = 0;
        _rewind = default;
        _discardBuffer = null;
    }
}
