using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;

namespace VHSDecode.Core.Decode;

internal sealed record TbcMetadataSnapshot(string Prefix, long FieldsByteCount, string Suffix, bool IsSentinel = false);

// The publisher owns the single worker, retry policy and temporary publication files.
// The journal stays open until the caller has captured a stable prefix for final publication.
internal sealed class TbcMetadataSnapshotPublisher : IDisposable
{
    internal sealed class FinalizationException(string message, Exception innerException)
        : IOException(message, innerException);

    private static readonly TimeSpan[] SnapshotPublishRetryDelays =
    [
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(2)
    ];

    private static readonly TbcMetadataSnapshot SnapshotSentinel = new("", 0, "", IsSentinel: true);

    private readonly string _jsonPath;
    private readonly string _fieldsPath;
    private readonly Func<string, Stream> _createSnapshotOutput;
    private readonly Func<string, Stream> _openFieldsInput;
    private readonly Action<string, string> _publishSnapshot;
    private readonly Action<TimeSpan> _delaySnapshotRetry;
    private readonly BlockingCollection<TbcMetadataSnapshot> _snapshotQueue = new(boundedCapacity: 1);
    private readonly byte[] _snapshotCopyBuffer = new byte[1024 * 1024];
    private readonly TaskCompletionSource _snapshotWorkerCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ExceptionDispatchInfo? _lastSnapshotFailure;
    private bool _snapshotWorkerStopped;
    private int _snapshotPending;

    internal TbcMetadataSnapshotPublisher(
        string jsonPath,
        string fieldsPath,
        Func<string, Stream>? createSnapshotOutput,
        Func<string, Stream>? openFieldsInput,
        Action<string, string>? publishSnapshot,
        Action<TimeSpan>? delaySnapshotRetry)
    {
        _jsonPath = jsonPath;
        _fieldsPath = fieldsPath;
        _createSnapshotOutput = createSnapshotOutput ?? DecodeOutputFile.Create;
        _openFieldsInput = openFieldsInput
            ?? (static path => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        _publishSnapshot = publishSnapshot
            ?? (static (source, destination) => File.Move(source, destination, overwrite: true));
        _delaySnapshotRetry = delaySnapshotRetry ?? Thread.Sleep;
        var snapshotThread = new Thread(ConsumeSnapshots)
        {
            IsBackground = true,
            Name = "vhs-decode-json-dumper"
        };
        try
        {
            snapshotThread.Start();
        }
        catch
        {
            DisposeAfterFailure(_snapshotQueue);
            throw;
        }
    }

    internal Exception? LastFailure => Volatile.Read(ref _lastSnapshotFailure)?.SourceException;

    internal void TryPublish(Func<TbcMetadataSnapshot> capture)
    {
        if (Interlocked.CompareExchange(ref _snapshotPending, 1, 0) != 0)
        {
            return;
        }

        bool queued = false;
        try
        {
            queued = _snapshotQueue.TryAdd(capture());
        }
        finally
        {
            if (!queued)
            {
                Volatile.Write(ref _snapshotPending, 0);
            }
        }
    }

    public void Dispose()
    {
        StopAfterFailure();
        DisposeAfterFailure(_snapshotQueue);
    }

    private void ConsumeSnapshots()
    {
        try
        {
            while (true)
            {
                TbcMetadataSnapshot snapshot = _snapshotQueue.Take();
                if (snapshot.IsSentinel)
                {
                    return;
                }

                try
                {
                    try
                    {
                        WriteCurrentJson(snapshot);
                        Volatile.Write(ref _lastSnapshotFailure, null);
                    }
                    catch (Exception exception)
                    {
                        Volatile.Write(
                            ref _lastSnapshotFailure,
                            ExceptionDispatchInfo.Capture(exception));
                    }
                }
                finally
                {
                    Volatile.Write(ref _snapshotPending, 0);
                }
            }
        }
        catch (Exception exception)
        {
            Volatile.Write(
                ref _lastSnapshotFailure,
                ExceptionDispatchInfo.Capture(exception));
        }
        finally
        {
            _snapshotWorkerCompletion.SetResult();
        }
    }

    internal void Stop()
    {
        if (_snapshotWorkerStopped)
        {
            return;
        }

        ExceptionDispatchInfo? interruption = TbcOutputWorkerShutdown.Stop(
            _snapshotWorkerCompletion.Task, () => EnqueueWhileSnapshotWorkerIsRunning(SnapshotSentinel));
        _snapshotWorkerStopped = true;
        interruption?.Throw();
    }

    private bool EnqueueWhileSnapshotWorkerIsRunning(TbcMetadataSnapshot snapshot)
    {
        while (!_snapshotWorkerCompletion.Task.IsCompleted)
        {
            if (_snapshotQueue.TryAdd(snapshot, millisecondsTimeout: 50))
            {
                return true;
            }
        }

        return false;
    }

    private void WriteCurrentJson(TbcMetadataSnapshot snapshot)
    {
        string tempPath = _jsonPath + ".tmp";
        WriteSnapshotTemp(snapshot, tempPath);
        PublishSnapshotWithRetry(tempPath);
    }

    internal void PublishFinal(TbcMetadataSnapshot snapshot)
    {
        string tempPath = _jsonPath + ".tmp";
        bool completedTempSnapshot = false;
        try
        {
            WriteSnapshotTemp(snapshot, tempPath);
            completedTempSnapshot = true;
            PublishSnapshotWithRetry(tempPath);
            Volatile.Write(ref _lastSnapshotFailure, null);
        }
        catch (Exception exception)
        {
            string? recoverySnapshotPath = completedTempSnapshot
                ? PreserveCompletedSnapshot(tempPath)
                : null;
            throw CreateFinalizationException(exception, recoverySnapshotPath);
        }
    }

    private void WriteSnapshotTemp(TbcMetadataSnapshot snapshot, string tempPath)
    {
        using (Stream output = _createSnapshotOutput(tempPath))
        {
            WriteUtf8(output, snapshot.Prefix);
            using (Stream fields = _openFieldsInput(_fieldsPath))
            {
                long remaining = snapshot.FieldsByteCount;
                while (remaining > 0)
                {
                    int read = fields.Read(
                        _snapshotCopyBuffer,
                        0,
                        (int)Math.Min(_snapshotCopyBuffer.Length, remaining));
                    if (read == 0)
                    {
                        throw new EndOfStreamException("The streaming metadata field snapshot ended unexpectedly.");
                    }

                    output.Write(_snapshotCopyBuffer, 0, read);
                    remaining -= read;
                }
            }

            WriteUtf8(output, snapshot.Suffix);
        }
    }

    private void PublishSnapshotWithRetry(string tempPath)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                _publishSnapshot(tempPath, _jsonPath);
                return;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException
                && attempt < SnapshotPublishRetryDelays.Length)
            {
                _delaySnapshotRetry(SnapshotPublishRetryDelays[attempt]);
            }
        }
    }

    private string? PreserveCompletedSnapshot(string tempPath)
    {
        if (!File.Exists(tempPath))
        {
            return null;
        }

        for (int suffix = 0; suffix < 1000; suffix++)
        {
            string recoveryPath = suffix == 0
                ? _jsonPath + ".final"
                : _jsonPath + $".final.{suffix.ToString(CultureInfo.InvariantCulture)}";
            try
            {
                File.Move(tempPath, recoveryPath, overwrite: false);
                return recoveryPath;
            }
            catch (IOException) when (File.Exists(recoveryPath))
            {
                // Preserve every prior recovery snapshot.
            }
            catch
            {
                return File.Exists(tempPath) ? tempPath : null;
            }
        }

        return tempPath;
    }

    internal FinalizationException CreateFinalizationException(
        Exception exception,
        string? recoverySnapshotPath)
    {
        string recoverySnapshot = recoverySnapshotPath is null
            ? string.Empty
            : $" A complete recovery snapshot was preserved at '{recoverySnapshotPath}'.";
        string journal = File.Exists(_fieldsPath)
            ? $" The append-only field journal was preserved at '{_fieldsPath}'."
            : string.Empty;
        return new FinalizationException(
            $"OUTPUT INCOMPLETE: unable to finalize TBC metadata JSON '{_jsonPath}'."
            + recoverySnapshot
            + journal
            + " Close any program using the JSON file and retry recovery from the preserved files.",
            exception);
    }

    internal void StopAfterFailure()
    {
        try
        {
            Stop();
        }
        catch
        {
            // Preserve the finalization failure.
        }
    }

    private static void DisposeAfterFailure(IDisposable disposable)
    {
        try
        {
            disposable.Dispose();
        }
        catch
        {
            // Dispose must not mask the failure that ended decoding.
        }
    }

    private static void WriteUtf8(Stream output, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        output.Write(bytes, 0, bytes.Length);
    }
}
