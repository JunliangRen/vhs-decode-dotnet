using System.Buffers;
using System.ComponentModel;

namespace VHSDecode.Core.Rf;

internal sealed class LibsndfilePcm16SampleLoader :
    IReusableRfSampleLoader,
    IFloat32RfSampleLoader,
    IInt16RfSampleLoader,
    IDisposable
{
    private readonly record struct MappedReadPlan(
        long PhysicalSample,
        long PhysicalOffset,
        bool Restart);

    internal const int MaximumRetainedDecodedBufferLength = ReusableRfDecodeBuffers.MaximumLength;
    internal const int MaximumRetainedDecodedBufferCount = ReusableRfDecodeBuffers.MaximumCount;
    internal const int NativeRewindCapacityFrames =
        FfmpegPcm16SampleLoader.DefaultRewindSize / sizeof(short);
    private const int SeekThresholdFrames = FfmpegPcm16SampleLoader.DefaultSeekThreshold / sizeof(short);
    private readonly string _filename;
    private readonly Func<string, ILibsndfilePcm16Source> _openSource;
    private readonly IRfSampleLoader _fallback;
    private readonly PyAvRawFlacSampleMapper? _sampleMapper;
    private readonly object _gate = new();
    private readonly ReusableRfDecodeBuffers _decodedBuffers = new();

    private ILibsndfilePcm16Source? _source;
    private RfRewindBuffer<short> _nativeRewind;
    private long _positionFrames;
    private long _logicalPositionFrames;
    private long _rewindStartFrames;
    private long _physicalOffsetFrames;
    private bool _mappedDecoderStarted;
    private bool _fallbackActive;
    private bool _disposed;

    internal LibsndfilePcm16SampleLoader(string filename)
        : this(filename, preferIndexedStaleRawFlacFallback: false)
    {
    }

    internal LibsndfilePcm16SampleLoader(
        string filename,
        bool preferIndexedStaleRawFlacFallback)
        : this(
            filename,
            LibsndfilePcm16Source.Open,
            preferIndexedStaleRawFlacFallback
                ? new StaleRawFlacFallbackSampleLoader(filename)
                : new FfmpegPcm16SampleLoader(filename))
    {
    }

    internal LibsndfilePcm16SampleLoader(
        string filename,
        PyAvRawFlacSampleMapper sampleMapper)
        : this(
            filename,
            LibsndfilePcm16Source.Open,
            new FfmpegPcm16SampleLoader(filename),
            sampleMapper)
    {
    }

    internal LibsndfilePcm16SampleLoader(
        string filename,
        Func<string, ILibsndfilePcm16Source> openSource,
        IRfSampleLoader fallback,
        PyAvRawFlacSampleMapper? sampleMapper = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        _filename = filename;
        _openSource = openSource ?? throw new ArgumentNullException(nameof(openSource));
        _fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
        _sampleMapper = sampleMapper;
    }

    internal StaleRawFlacFallbackSampleLoader? MappedReadAheadFallback
        => _fallback as StaleRawFlacFallbackSampleLoader;

    public double[]? Read(Stream stream, long sample, int readLength)
        => ReadCore(stream, sample, readLength, reuseDecodedBuffer: false);

    bool IReusableRfSampleLoader.ReuseForSequentialDecode => false;

    internal double[]? ReadReusable(Stream stream, long sample, int readLength)
        => ReadCore(stream, sample, readLength, reuseDecodedBuffer: true);

    double[]? IReusableRfSampleLoader.ReadReusable(
        Stream stream,
        long sample,
        int readLength)
        => ReadReusable(stream, sample, readLength);

    internal int CachedReusableDecodedBufferCount => _decodedBuffers.Count;

    internal int CachedNativeRewindFrameCount
    {
        get
        {
            lock (_gate)
            {
                return _nativeRewind.Count;
            }
        }
    }

    internal bool UsesPyAvMappedSeeking => _sampleMapper is not null;

    internal void ReturnReusable(double[] buffer) => _decodedBuffers.Return(buffer);

    void IReusableRfSampleLoader.ReturnReusable(double[] buffer)
        => ReturnReusable(buffer);

    bool IFloat32RfSampleLoader.TryReadFloat32(
        Stream stream,
        long sample,
        Span<float> destination,
        out int samplesRead)
        => TryReadFloat32(stream, sample, destination, out samplesRead);

    internal bool TryReadFloat32(
        Stream stream,
        long sample,
        Span<float> destination,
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

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_fallbackActive || _sampleMapper is not null)
            {
                return false;
            }

            try
            {
                ILibsndfilePcm16Source source = _source ??= _openSource(_filename);
                if (sample > source.Frames || destination.Length > source.Frames - sample)
                {
                    return false;
                }

                short[] nativeSamples = ArrayPool<short>.Shared.Rent(destination.Length);
                try
                {
                    long framesRead = ReadNativeFrames(
                        source,
                        sample,
                        nativeSamples.AsSpan(0, destination.Length),
                        useRewind: false,
                        resetRewind: true,
                        seekTarget: "sample");
                    samplesRead = checked((int)framesRead);
                    Pcm16SampleConversion.ToFloat(
                        nativeSamples.AsSpan(0, samplesRead),
                        destination);
                    return true;
                }
                finally
                {
                    ArrayPool<short>.Shared.Return(nativeSamples);
                }
            }
            catch (LibsndfilePcm16FallbackException)
            {
                ActivateFallback();
                return false;
            }
        }
    }

    bool IInt16RfSampleLoader.TryReadInt16(
        Stream stream,
        long sample,
        Span<short> destination,
        out int samplesRead)
        => TryReadInt16(stream, sample, destination, out samplesRead);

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

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_fallbackActive || _sampleMapper is not null)
            {
                return false;
            }

            try
            {
                ILibsndfilePcm16Source source = _source ??= _openSource(_filename);
                if (sample > source.Frames || destination.Length > source.Frames - sample)
                {
                    return false;
                }

                long framesRead = ReadNativeFrames(
                    source,
                    sample,
                    destination,
                    useRewind: false,
                    resetRewind: true,
                    seekTarget: "sample");
                samplesRead = checked((int)framesRead);
                return true;
            }
            catch (LibsndfilePcm16FallbackException)
            {
                ActivateFallback();
                return false;
            }
        }
    }

    private double[]? ReadCore(
        Stream stream,
        long sample,
        int readLength,
        bool reuseDecodedBuffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(sample);
        ArgumentOutOfRangeException.ThrowIfNegative(readLength);
        if (readLength == 0)
        {
            return [];
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_fallbackActive)
            {
                return ReadFallback(stream, sample, readLength, reuseDecodedBuffer);
            }

            try
            {
                ILibsndfilePcm16Source source = _source ??= _openSource(_filename);
                if (_sampleMapper is null)
                {
                    if (sample > source.Frames
                        || readLength > source.Frames - sample)
                    {
                        return ReadAtNativeLengthBoundary(
                            stream,
                            sample,
                            readLength,
                            reuseDecodedBuffer);
                    }

                    return ReadNative(source, sample, readLength, reuseDecodedBuffer);
                }

                if (!TryResolveMappedRead(sample, readLength, out MappedReadPlan mappedRead))
                {
                    throw new LibsndfilePcm16FallbackException(
                        $"Could not map PyAV RF sample {sample} to a native FLAC position.");
                }

                if (mappedRead.PhysicalSample > source.Frames
                    || readLength > source.Frames - mappedRead.PhysicalSample)
                {
                    return ReadAtNativeLengthBoundary(
                        stream,
                        sample,
                        readLength,
                        reuseDecodedBuffer);
                }

                return ReadMappedNative(
                    source,
                    sample,
                    readLength,
                    reuseDecodedBuffer,
                    mappedRead);
            }
            catch (LibsndfilePcm16FallbackException)
            {
                ActivateFallback();
                return ReadFallback(stream, sample, readLength, reuseDecodedBuffer);
            }
        }
    }

    private bool TryResolveMappedRead(
        long logicalSample,
        int readLength,
        out MappedReadPlan mappedRead)
    {
        mappedRead = default;
        if (logicalSample > long.MaxValue - readLength)
        {
            return false;
        }

        bool restart = !_mappedDecoderStarted
            || logicalSample < _rewindStartFrames
            || (logicalSample > _logicalPositionFrames
                && logicalSample - _logicalPositionFrames > SeekThresholdFrames);
        try
        {
            long physicalSample;
            long physicalOffset;
            if (restart)
            {
                if (!(_sampleMapper
                        ?? throw new InvalidOperationException(
                            "Mapped FLAC seeking is not configured."))
                    .TryMapRestartSample(logicalSample, out physicalSample))
                {
                    return false;
                }

                physicalOffset = checked(physicalSample - logicalSample);
            }
            else
            {
                physicalOffset = _physicalOffsetFrames;
                physicalSample = checked(logicalSample + physicalOffset);
            }

            if (physicalSample < 0)
            {
                return false;
            }

            mappedRead = new MappedReadPlan(
                physicalSample,
                physicalOffset,
                restart);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private double[]? ReadNative(
        ILibsndfilePcm16Source source,
        long sample,
        int readLength,
        bool reuseDecodedBuffer)
    {
        short[] samples = ArrayPool<short>.Shared.Rent(readLength);
        try
        {
            long framesRead = ReadNativeFrames(
                source,
                sample,
                samples.AsSpan(0, readLength),
                reuseDecodedBuffer,
                resetRewind: false,
                seekTarget: "RF");
            if (framesRead != readLength)
            {
                return null;
            }

            double[] output = reuseDecodedBuffer
                ? _decodedBuffers.Rent(readLength)
                : GC.AllocateUninitializedArray<double>(readLength);
            Pcm16SampleConversion.ToDouble(samples.AsSpan(0, readLength), output);

            return output;
        }
        finally
        {
            ArrayPool<short>.Shared.Return(samples);
        }
    }

    private double[]? ReadMappedNative(
        ILibsndfilePcm16Source source,
        long logicalSample,
        int readLength,
        bool reuseDecodedBuffer,
        MappedReadPlan mappedRead)
    {
        if (mappedRead.Restart)
        {
            _mappedDecoderStarted = true;
            _physicalOffsetFrames = mappedRead.PhysicalOffset;
            _logicalPositionFrames = logicalSample;
            _rewindStartFrames = logicalSample;
        }

        short[] samples = ArrayPool<short>.Shared.Rent(readLength);
        try
        {
            long framesRead = ReadNativeFrames(
                source,
                mappedRead.PhysicalSample,
                samples.AsSpan(0, readLength),
                reuseDecodedBuffer,
                resetRewind: mappedRead.Restart,
                seekTarget: "FLAC");
            UpdateMappedDecoderWindow(logicalSample, framesRead);
            if (framesRead != readLength)
            {
                return null;
            }

            double[] output = reuseDecodedBuffer
                ? _decodedBuffers.Rent(readLength)
                : GC.AllocateUninitializedArray<double>(readLength);
            Pcm16SampleConversion.ToDouble(samples.AsSpan(0, readLength), output);
            return output;
        }
        finally
        {
            ArrayPool<short>.Shared.Return(samples);
        }
    }

    private long ReadNativeFrames(
        ILibsndfilePcm16Source source,
        long physicalSample,
        Span<short> destination,
        bool useRewind,
        bool resetRewind,
        string seekTarget)
    {
        if (!useRewind || resetRewind)
        {
            _nativeRewind.Clear();
        }

        int bufferedFrames = useRewind
            ? CopyNativeRewindPrefix(physicalSample, destination)
            : 0;
        if (bufferedFrames == destination.Length)
        {
            return bufferedFrames;
        }

        long freshSample = checked(physicalSample + bufferedFrames);
        if (freshSample != _positionFrames)
        {
            long position = source.Seek(freshSample);
            if (position != freshSample)
            {
                throw new LibsndfilePcm16FallbackException(
                    $"libsndfile sought to {seekTarget} sample {position} instead of {freshSample}.");
            }

            _positionFrames = position;
            _nativeRewind.Clear();
        }

        Span<short> freshDestination = destination[bufferedFrames..];
        long freshFrames = source.ReadFrames(freshDestination);
        if (freshFrames < 0 || freshFrames > freshDestination.Length)
        {
            throw new LibsndfilePcm16FallbackException(
                $"libsndfile returned an invalid RF frame count of {freshFrames} for a {destination.Length}-frame read.");
        }

        _positionFrames += freshFrames;
        if (useRewind && freshFrames > 0)
        {
            _nativeRewind.Append(freshDestination[..checked((int)freshFrames)], NativeRewindCapacityFrames);
        }

        return bufferedFrames + freshFrames;
    }

    private int CopyNativeRewindPrefix(
        long physicalSample,
        Span<short> destination)
    {
        if (_nativeRewind.Count == 0 || physicalSample >= _positionFrames)
        {
            return 0;
        }

        long rewindStartFrame = _positionFrames - _nativeRewind.Count;
        if (physicalSample < rewindStartFrame)
        {
            return 0;
        }

        int offset = checked((int)(physicalSample - rewindStartFrame));
        int count = Math.Min(destination.Length, _nativeRewind.Count - offset);
        _nativeRewind.Copy(offset, destination[..count]);
        return count;
    }

    private void UpdateMappedDecoderWindow(long logicalSample, long framesRead)
    {
        long end = checked(logicalSample + framesRead);
        if (end > _logicalPositionFrames)
        {
            _logicalPositionFrames = end;
            _rewindStartFrames = Math.Max(
                _rewindStartFrames,
                _logicalPositionFrames - NativeRewindCapacityFrames);
        }
    }

    internal bool TryConsumeExact(long sample, int readLength, out double[]? result)
    {
        result = null;
        if (!Monitor.TryEnter(_gate))
        {
            return false;
        }

        try
        {
            return !_disposed && _fallbackActive && _fallback is StaleRawFlacFallbackSampleLoader fallback
                && fallback.TryConsumeExact(sample, readLength, out result);
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    private double[]? ReadFallback(
        Stream stream,
        long sample,
        int readLength,
        bool reuseDecodedBuffer)
    {
        double[]? result = _fallback.Read(stream, sample, readLength);
        if (!reuseDecodedBuffer || result is null)
        {
            return result;
        }

        double[] output = _decodedBuffers.Rent(result.Length);
        result.AsSpan().CopyTo(output);
        return output;
    }

    private double[]? ReadAtNativeLengthBoundary(
        Stream stream,
        long sample,
        int readLength,
        bool reuseDecodedBuffer)
    {
        try
        {
            double[]? result = _fallback.Read(stream, sample, readLength);
            ActivateFallback();
            if (!reuseDecodedBuffer || result is null)
            {
                return result;
            }

            double[] output = _decodedBuffers.Rent(result.Length);
            result.AsSpan().CopyTo(output);
            return output;
        }
        catch (NotSupportedException ex) when (ex.InnerException is Win32Exception)
        {
            // A clean native file must still reach EOF when FFmpeg is not installed.
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _decodedBuffers.Close();
            try
            {
                _source?.Dispose();
            }
            finally
            {
                if (_fallback is IDisposable disposableFallback)
                {
                    disposableFallback.Dispose();
                }

                _nativeRewind = default;
            }
        }
    }

    private void ActivateFallback()
    {
        _source?.Dispose();
        _source = null;
        _positionFrames = 0;
        _logicalPositionFrames = 0;
        _rewindStartFrames = 0;
        _physicalOffsetFrames = 0;
        _mappedDecoderStarted = false;
        _nativeRewind = default;
        _fallbackActive = true;
    }
}
