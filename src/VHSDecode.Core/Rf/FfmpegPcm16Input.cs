using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using VHSDecode.Core.Processes;

namespace VHSDecode.Core.Rf;

internal sealed class FfmpegPcm16Input
{
    private readonly FfmpegDiagnosticTailBuffer _stderr = new();
    private CancellationTokenSource? _rawFlacPumpCancellation;
    private Task? _rawFlacPumpTask;
    private Exception? _rawFlacPumpException;
    private ContainerAudioInfo? _containerAudioInfo;
    private int? _fastContainerSampleRateHz;
    private Process? _process;

    internal int? ProcessId => _process?.Id;

    internal FfmpegMappedReadAhead StartReadAhead(Stream output, CancellationToken cancellationToken)
        => new(
            new BoundedPcmReadAheadStream(output, cancellationToken),
            _process, _rawFlacPumpCancellation, _rawFlacPumpTask);

    internal Stream Open(
        string filename,
        long sample,
        FfmpegPcm16SeekMode seekMode,
        RawFlacFrameIndex? indexedRawFlacFrameIndex)
    {
        _stderr.Clear();
        if (indexedRawFlacFrameIndex is not null)
        {
            return OpenIndexedRawFlacOutput(
                filename,
                sample,
                indexedRawFlacFrameIndex);
        }

        if (seekMode == FfmpegPcm16SeekMode.FastInput)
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

        IReadOnlyList<string> arguments = FfmpegPcm16SampleLoader.BuildPyAvFramedFfmpegArguments(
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
            else if (FfmpegPcm16InputProtocol.TryParsePyAvAudioFrameGeometry(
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
                : FfmpegPcm16SampleLoader.ContainerAudioSampleRateHz;

        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ExternalToolProcess.Configure(startInfo);
        foreach (string argument in FfmpegPcm16SampleLoader.BuildFfmpegArguments(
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

    internal void ThrowIfProcessFailed(
        string filename,
        Func<int?>? exitCodeAfterOutputEnd,
        Func<string>? stderrProvider)
    {
        _rawFlacPumpTask?.GetAwaiter().GetResult();
        int? exitCode = ProcessExitCodeAfterOutputEnd(exitCodeAfterOutputEnd);
        if (HasStreamingFailure(exitCode, _rawFlacPumpException))
        {
            string detail = ErrorOutput(stderrProvider);
            throw new InvalidOperationException($"FFmpeg failed while streaming '{filename}': {detail}");
        }
    }

    internal static bool HasStreamingFailure(
        int? exitCode,
        Exception? rawFlacPumpException)
        => rawFlacPumpException is not null || exitCode is not null and not 0;

    private int? ProcessExitCodeAfterOutputEnd(Func<int?>? exitCodeAfterOutputEnd)
    {
        if (exitCodeAfterOutputEnd is not null)
        {
            return exitCodeAfterOutputEnd();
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

    private string ErrorOutput(Func<string>? stderrProvider)
    {
        if (_rawFlacPumpException is not null)
        {
            return $"raw FLAC input pump failed: {_rawFlacPumpException.Message}";
        }

        string? external = stderrProvider?.Invoke();
        if (!string.IsNullOrWhiteSpace(external))
        {
            return external.Trim();
        }

        string captured = _stderr.GetText();
        return captured.Length == 0 ? "no ffmpeg error output was captured" : captured;
    }

    internal void Close(Stream? output)
    {
        try
        {
            _rawFlacPumpCancellation?.Cancel();
            output?.Dispose();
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
            Reset();
        }
    }

    internal void Reset()
    {
        _rawFlacPumpCancellation = null;
        _rawFlacPumpTask = null;
        _rawFlacPumpException = null;
        _process = null;
    }

    internal static byte[]? ReadSegment(string filename, long sample, int readLength)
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

        foreach (string argument in FfmpegPcm16SampleLoader.BuildFfmpegArguments(filename, sample))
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
