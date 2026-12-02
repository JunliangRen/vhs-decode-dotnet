using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using VHSDecode.Core.Processes;

namespace VHSDecode.Core.Rf;

internal enum FfmpegPcm16SeekMode
{
    Exact,
    FastInput,
    MappedIndexedRawFlac
}

public sealed class FfmpegPcm16SampleLoader : IReusableRfSampleLoader, IDisposable
{
    public const int ContainerAudioSampleRateHz = 40_000;
    public const int DefaultRewindSize = 2 * 1024 * 1024;
    public const int DefaultSeekThreshold = 40 * 1024 * 1024;
    private const int ReusableBlockLength = 32 * 1024;

    private readonly string _filename;
    private readonly Func<string, long, int, byte[]?>? _readSegment;
    private readonly Func<string, long, Stream>? _openOutput;
    private readonly Func<int?>? _exitCodeAfterOutputEnd;
    private readonly Func<string>? _stderrProvider;
    private readonly FfmpegPcm16SeekMode _seekMode;
    private readonly RawFlacFrameIndex? _indexedRawFlacFrameIndex;
    private readonly PyAvRawFlacSampleMapper? _restartSampleMapper;
    private readonly FfmpegDiagnosticTailBuffer _stderr = new();
    private CancellationTokenSource? _rawFlacPumpCancellation;
    private Task? _rawFlacPumpTask;
    private Exception? _rawFlacPumpException;
    private ContainerAudioInfo? _containerAudioInfo;
    private int? _fastContainerSampleRateHz;
    private Stream? _output;
    private Process? _process;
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
    {
        _stderr.Clear();
        if (_indexedRawFlacFrameIndex is not null)
        {
            return OpenIndexedRawFlacOutput(
                filename,
                sample,
                _indexedRawFlacFrameIndex);
        }

        if (_seekMode == FfmpegPcm16SeekMode.FastInput)
        {
            if (RawFlacFrameIndex.TryOpen(filename, out RawFlacFrameIndex? frameIndex)
                && frameIndex is not null)
            {
                return OpenIndexedRawFlacOutput(filename, sample, frameIndex);
            }

            return OpenFastFfmpegOutput(filename, sample);
        }

        if (ImaWavPcm16Stream.TryOpen(filename, out ImaWavPcm16Stream? imaWav)
            && imaWav is not null)
        {
            return new PyAvAudioPlanePaddingStream(
                imaWav,
                imaWav.ReadNextFrameGeometry,
                sample);
        }

        ContainerAudioInfo audioInfo = ResolveContainerAudioInfo(filename);
        // LoadLDF applies the first decoded frame PTS even when mono s16 needs no plane padding.
        Channel<PyAvAudioFrameGeometry> frameGeometry =
            Channel.CreateUnbounded<PyAvAudioFrameGeometry>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true
            });

        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ExternalToolProcess.Configure(startInfo);

        IReadOnlyList<string> arguments = BuildPyAvFramedFfmpegArguments(
            filename,
            sample,
            audioInfo.SampleRateHz);
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        _process = new Process { StartInfo = startInfo };
        _process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is null)
            {
                frameGeometry.Writer.TryComplete();
            }
            else if (TryParsePyAvAudioFrameGeometry(
                args.Data,
                out PyAvAudioFrameGeometry geometry))
            {
                frameGeometry.Writer.TryWrite(geometry);
            }
            else
            {
                _stderr.AppendLine(args.Data);
            }
        };

        try
        {
            if (!_process.Start())
            {
                throw new InvalidOperationException("Failed to start ffmpeg.");
            }
        }
        catch (Win32Exception ex)
        {
            frameGeometry.Writer.TryComplete(ex);
            throw new NotSupportedException("FFmpeg is required to decode .ldf/.flac/.vhs/raw.oga RF inputs.", ex);
        }

        _process.BeginErrorReadLine();
        Stream output = _process.StandardOutput.BaseStream;
        return new PyAvAudioPlanePaddingStream(
            output,
            () => ReadNextFrameGeometry(frameGeometry.Reader),
            sample,
            audioInfo.RequiresPyAvPlanePadding);
    }

    private Stream OpenFastFfmpegOutput(string filename, long sample)
    {
        // FFmpeg input seeking uses the FLAC container clock, even when the RF sample rate differs.
        int sampleRateHz = _fastContainerSampleRateHz ??=
            RawFlacStreamInfo.TryRead(filename, out RawFlacStreamInfo info) && info.SampleRateHz > 0
                ? info.SampleRateHz
                : ContainerAudioSampleRateHz;

        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ExternalToolProcess.Configure(startInfo);
        foreach (string argument in BuildFfmpegArguments(
            filename,
            sample,
            containerAudioSampleRateHz: sampleRateHz,
            fastInputSeek: true))
        {
            startInfo.ArgumentList.Add(argument);
        }

        _process = new Process { StartInfo = startInfo };
        _process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is { Length: > 0 })
            {
                _stderr.AppendLine(args.Data);
            }
        };
        try
        {
            if (!_process.Start())
            {
                throw new InvalidOperationException("Failed to start ffmpeg.");
            }
        }
        catch (Win32Exception ex)
        {
            throw new NotSupportedException(
                "FFmpeg is required to decode .ldf/.flac/.vhs/raw.oga RF inputs.",
                ex);
        }

        _process.BeginErrorReadLine();
        return _process.StandardOutput.BaseStream;
    }

    private Stream OpenIndexedRawFlacOutput(
        string filename,
        long sample,
        RawFlacFrameIndex frameIndex)
    {
        RawFlacFrameIndex.FramePoint frame = frameIndex.LocateFrameAtOrBefore(sample);
        long initialSkipSamples = checked(sample - frame.StartSample);
        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ExternalToolProcess.Configure(startInfo);
        foreach (string argument in new[]
        {
            "-hide_banner",
            "-loglevel", "error",
            "-nostdin",
            "-f", "flac",
            "-i", "pipe:0",
            "-map", "0:a:0",
            "-f", "s16le",
            "-acodec", "pcm_s16le",
            "-ac", "1",
            "-"
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        _process = new Process { StartInfo = startInfo };
        _process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is { Length: > 0 })
            {
                _stderr.AppendLine(args.Data);
            }
        };
        try
        {
            if (!_process.Start())
            {
                throw new InvalidOperationException("Failed to start ffmpeg.");
            }
        }
        catch (Win32Exception ex)
        {
            throw new NotSupportedException(
                "FFmpeg is required to decode .ldf/.flac/.vhs/raw.oga RF inputs.",
                ex);
        }

        _process.BeginErrorReadLine();
        _rawFlacPumpCancellation = new CancellationTokenSource();
        _rawFlacPumpException = null;
        _rawFlacPumpTask = PumpRawFlacAsync(
            filename,
            frameIndex.Metadata,
            frame.ByteOffset,
            _process.StandardInput.BaseStream,
            _rawFlacPumpCancellation.Token);
        return initialSkipSamples == 0
            ? _process.StandardOutput.BaseStream
            : new PrefixSkippingStream(
                _process.StandardOutput.BaseStream,
                checked(initialSkipSamples * sizeof(short)));
    }

    private async Task PumpRawFlacAsync(
        string filename,
        byte[] metadata,
        long frameOffset,
        Stream processInput,
        CancellationToken cancellationToken)
    {
        try
        {
            await processInput.WriteAsync(metadata, cancellationToken).ConfigureAwait(false);
            await using var input = new FileStream(
                filename,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            input.Position = frameOffset;
            await input.CopyToAsync(
                processInput,
                bufferSize: 1024 * 1024,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _rawFlacPumpException = ex;
        }
        finally
        {
            try
            {
                await processInput.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }
    }

    internal static bool TryParsePyAvAudioFrameGeometry(string line, out PyAvAudioFrameGeometry geometry)
        => FfmpegPcm16InputProtocol.TryParsePyAvAudioFrameGeometry(line, out geometry);

    private static PyAvAudioFrameGeometry? ReadNextFrameGeometry(
        ChannelReader<PyAvAudioFrameGeometry> reader)
    {
        if (reader.TryRead(out PyAvAudioFrameGeometry geometry))
        {
            return geometry;
        }

        try
        {
            return reader.ReadAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    private ContainerAudioInfo ResolveContainerAudioInfo(string filename)
    {
        if (_containerAudioInfo is not null)
        {
            return _containerAudioInfo;
        }

        _containerAudioInfo = FfmpegPcm16InputProtocol.ProbeContainerAudioInfo(filename)
            ?? ContainerAudioInfo.Default;
        return _containerAudioInfo;
    }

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
                ThrowIfProcessFailed();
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
            var ring = new BoundedPcmReadAheadStream(output, cancellationToken);
            _readAhead = new FfmpegMappedReadAhead(ring, _process, _rawFlacPumpCancellation, _rawFlacPumpTask);
            _output = ring;
        }

        return total;
    }

    private void ThrowIfProcessFailed()
    {
        _rawFlacPumpTask?.GetAwaiter().GetResult();
        int? exitCode = ProcessExitCodeAfterOutputEnd();
        if (HasStreamingFailure(exitCode, _rawFlacPumpException))
        {
            string detail = ErrorOutput();
            throw new InvalidOperationException($"FFmpeg failed while streaming '{_filename}': {detail}");
        }
    }

    internal static bool HasStreamingFailure(
        int? exitCode,
        Exception? rawFlacPumpException)
        => rawFlacPumpException is not null || exitCode is not null and not 0;

    private int? ProcessExitCodeAfterOutputEnd()
    {
        if (_exitCodeAfterOutputEnd is not null)
        {
            return _exitCodeAfterOutputEnd();
        }

        if (_process is null)
        {
            return null;
        }

        if (!_process.HasExited)
        {
            _process.WaitForExit(1000);
        }

        return _process.HasExited ? _process.ExitCode : null;
    }

    private string ErrorOutput()
    {
        if (_rawFlacPumpException is not null)
        {
            return $"raw FLAC input pump failed: {_rawFlacPumpException.Message}";
        }

        string? external = _stderrProvider?.Invoke();
        if (!string.IsNullOrWhiteSpace(external))
        {
            return external.Trim();
        }

        string captured = _stderr.GetText();
        return captured.Length == 0 ? "no ffmpeg error output was captured" : captured;
    }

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
            _rawFlacPumpCancellation?.Cancel();
            _output?.Dispose();
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
            }

            _process?.WaitForExit();
            try
            {
                _rawFlacPumpTask?.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
            }
            _process?.Dispose();
        }
        catch (Exception ex) when (ex is InvalidOperationException
            or ObjectDisposedException
            or IOException)
        {
        }
        finally
        {
            try
            {
                _process?.Dispose();
            }
            catch (InvalidOperationException)
            {
            }

            _rawFlacPumpCancellation?.Dispose();
            ResetProcessState();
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

    internal void CompleteMappedReadAhead()
    {
        if (_readAhead is not { } readAhead)
        {
            return;
        }

        int? processId = readAhead.IsClosing ? null : _process?.Id;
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
            ResetProcessState();
        }

        return failure;
    }

    private void ResetProcessState()
    {
        _rawFlacPumpCancellation = null;
        _rawFlacPumpTask = null;
        _rawFlacPumpException = null;
        _process = null;
        _output = null;
        _readAhead = null;
        _positionBytes = 0;
        _rewind = default;
        _discardBuffer = null;
    }

    private static byte[]? ReadSegmentWithFfmpeg(string filename, long sample, int readLength)
    {
        int byteCount = checked(readLength * 2);
        byte[] buffer = new byte[byteCount];
        var stderr = new StringBuilder();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("ffmpeg")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };

        ExternalToolProcess.Configure(process.StartInfo);

        foreach (string argument in BuildFfmpegArguments(filename, sample))
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is { Length: > 0 })
            {
                stderr.AppendLine(args.Data);
            }
        };

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start ffmpeg.");
            }
        }
        catch (Win32Exception ex)
        {
            throw new NotSupportedException("FFmpeg is required to decode .ldf/.flac/.vhs/raw.oga RF inputs.", ex);
        }

        process.BeginErrorReadLine();
        int read = process.StandardOutput.BaseStream.ReadAtLeast(buffer, byteCount, throwOnEndOfStream: false);
        if (read == byteCount)
        {
            StopProcess(process);
            return buffer;
        }

        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            string detail = stderr.Length == 0 ? "no ffmpeg error output was captured" : stderr.ToString().Trim();
            throw new InvalidOperationException($"FFmpeg failed while reading '{filename}': {detail}");
        }

        return null;
    }

    private static void StopProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            process.WaitForExit();
        }
        catch (InvalidOperationException)
        {
        }
    }
}
