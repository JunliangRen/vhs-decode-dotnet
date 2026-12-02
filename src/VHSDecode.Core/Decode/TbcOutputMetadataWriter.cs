using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json.Nodes;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

public static class TbcOutputMetadataWriter
{
    internal static bool ShouldWriteRecoverySnapshot(int fieldsWritten)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fieldsWritten);
        return fieldsWritten < 100 || fieldsWritten % 500 == 0;
    }

    internal sealed class StreamingWriter : IDisposable
    {
        private static readonly TimeSpan[] SnapshotPublishRetryDelays =
        [
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(500),
            TimeSpan.FromSeconds(2)
        ];

        private sealed record SnapshotWorkItem(
            string Prefix,
            long FieldsByteCount,
            string Suffix,
            bool IsSentinel = false);

        private sealed class SnapshotFinalizationException(
            string message,
            Exception innerException)
            : IOException(message, innerException);

        private static readonly SnapshotWorkItem SnapshotSentinel = new("", 0, "", IsSentinel: true);

        private readonly DecodeSession _session;
        private readonly string _jsonPath;
        private readonly string _fieldsPath;
        private readonly bool _verbose;
        private readonly TbcMetadataProjection.FieldObjectBuilder _fieldBuilder;
        private readonly Func<string, Stream> _createSnapshotOutput;
        private readonly Func<string, Stream> _openFieldsInput;
        private readonly Action<string, string> _publishSnapshot;
        private readonly Action<TimeSpan> _delaySnapshotRetry;
        private readonly BlockingCollection<SnapshotWorkItem> _snapshotQueue = new(boundedCapacity: 1);
        private readonly ManualResetEventSlim _snapshotWriting = new();
        private readonly byte[] _snapshotCopyBuffer = new byte[1024 * 1024];
        private readonly TaskCompletionSource _snapshotWorkerCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private StreamWriter? _fieldsWriter;
        private VideoOutputConverter? _lastOutputConverter;
        private ExceptionDispatchInfo? _lastSnapshotFailure;
        private bool _snapshotWorkerStopped;
        private bool _completionAttempted;
        private bool _preserveFieldsJournal;
        private bool _completed;
        private bool _disposed;

        public StreamingWriter(
            DecodeSession session,
            string jsonPath,
            Func<string, Stream>? createSnapshotOutput = null,
            Action<string, string>? publishSnapshot = null,
            Action<TimeSpan>? delaySnapshotRetry = null,
            Func<string, Stream>? createFieldsOutput = null,
            Func<string, Stream>? openFieldsInput = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(jsonPath);
            _session = session;
            _jsonPath = jsonPath;
            _fieldsPath = jsonPath + ".fields.tmp";
            _verbose = session.ExecutionOptions.VerboseVits;
            _fieldBuilder = new TbcMetadataProjection.FieldObjectBuilder(
                session,
                message => DecodeSessionLogWriter.Append(session, "WARNING", message));
            _createSnapshotOutput = createSnapshotOutput ?? DecodeOutputFile.Create;
            _openFieldsInput = openFieldsInput
                ?? (static path => new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite));
            _publishSnapshot = publishSnapshot
                ?? (static (source, destination) => File.Move(source, destination, overwrite: true));
            _delaySnapshotRetry = delaySnapshotRetry ?? Thread.Sleep;
            Stream fieldsOutput = createFieldsOutput?.Invoke(_fieldsPath)
                ?? new FileStream(
                    _fieldsPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.ReadWrite);
            _fieldsWriter = new StreamWriter(
                fieldsOutput,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var snapshotThread = new Thread(ConsumeSnapshots)
            {
                IsBackground = true,
                Name = "vhs-decode-json-dumper"
            };
            snapshotThread.Start();
        }

        public int FieldCount { get; private set; }

        public VideoOutputConverter? LastOutputConverter => _lastOutputConverter;

        internal Exception? LastSnapshotFailure =>
            Volatile.Read(ref _lastSnapshotFailure)?.SourceException;

        public JsonObject Add(
            TbcDecodedField field,
            TbcFieldOrderDecision decision,
            TbcDecodedField? fieldIdentity = null)
        {
            ObjectDisposedException.ThrowIf(_fieldsWriter is null, this);
            JsonObject fieldInfo = _fieldBuilder.Add(field, decision, fieldIdentity);
            TbcMetadataJson.WriteField(_fieldsWriter!, fieldInfo, _verbose, first: FieldCount == 0);
            FieldCount++;
            if (field.OutputConverter is not null)
            {
                _lastOutputConverter = field.OutputConverter;
            }

            return fieldInfo;
        }

        public void WriteSnapshot()
        {
            ObjectDisposedException.ThrowIf(_fieldsWriter is null, this);
            if (!_snapshotWriting.IsSet && _snapshotQueue.Count == 0)
            {
                _snapshotQueue.TryAdd(CaptureSnapshot());
            }
        }

        public void Complete()
        {
            if (_completionAttempted)
            {
                throw new InvalidOperationException(
                    _completed
                        ? "The streaming metadata writer was already completed."
                        : "The streaming metadata writer finalization was already attempted.");
            }

            _completionAttempted = true;
            try
            {
                SnapshotWorkItem finalSnapshot = CaptureSnapshot();
                CloseFieldsWriter();
                StopSnapshotWorker();
                WriteFinalJson(finalSnapshot);
                File.Delete(_fieldsPath);
                _completed = true;
            }
            catch (Exception exception)
            {
                _preserveFieldsJournal = FieldCount > 0 && File.Exists(_fieldsPath);
                CloseFieldsWriterAfterFailure();
                StopSnapshotWorkerAfterFailure();
                if (exception is SnapshotFinalizationException)
                {
                    throw;
                }

                throw CreateFinalizationException(exception, recoverySnapshotPath: null);
            }
        }

        public void LeaveIncompleteJson()
        {
            if (_completionAttempted)
            {
                throw new InvalidOperationException(
                    _completed
                        ? "The streaming metadata writer was already completed."
                        : "The streaming metadata writer finalization was already attempted.");
            }

            _completionAttempted = true;
            CloseFieldsWriter();
            try
            {
                StopSnapshotWorker();
                File.Delete(_jsonPath);
                File.WriteAllText(
                    _jsonPath + ".tmp",
                    "{",
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                _completed = true;
            }
            finally
            {
                File.Delete(_fieldsPath);
            }
        }

        public void PreserveRecoveryJournal()
        {
            if (_completed)
            {
                return;
            }

            _completionAttempted = true;
            _preserveFieldsJournal = FieldCount > 0;
            CloseFieldsWriterAfterFailure();
            StopSnapshotWorkerAfterFailure();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseFieldsWriterAfterFailure();
            StopSnapshotWorkerAfterFailure();
            if (!_completed && !_preserveFieldsJournal)
            {
                DeleteFieldsJournalAfterFailure();
            }

            DisposeAfterFailure(_snapshotQueue);
            DisposeAfterFailure(_snapshotWriting);
        }

        private SnapshotWorkItem CaptureSnapshot()
        {
            ObjectDisposedException.ThrowIf(_fieldsWriter is null, this);
            _fieldsWriter.Flush();

            using var prefix = new StringWriter(CultureInfo.InvariantCulture);
            JsonObject header = TbcMetadataProjection.BuildHeader(_session, FieldCount, _lastOutputConverter);
            TbcMetadataJson.WritePrefix(prefix, header, _verbose);
            using var suffix = new StringWriter(CultureInfo.InvariantCulture);
            TbcMetadataJson.WriteSuffix(suffix, _verbose);
            return new SnapshotWorkItem(
                prefix.ToString(),
                _fieldsWriter.BaseStream.Position,
                suffix.ToString());
        }

        private void ConsumeSnapshots()
        {
            try
            {
                while (true)
                {
                    SnapshotWorkItem snapshot = _snapshotQueue.Take();
                    if (snapshot.IsSentinel)
                    {
                        return;
                    }

                    _snapshotWriting.Set();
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
                        _snapshotWriting.Reset();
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

        private void StopSnapshotWorker()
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

        private bool EnqueueWhileSnapshotWorkerIsRunning(SnapshotWorkItem snapshot)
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

        private void WriteCurrentJson(SnapshotWorkItem snapshot)
        {
            string tempPath = _jsonPath + ".tmp";
            WriteSnapshotTemp(snapshot, tempPath);
            PublishSnapshotWithRetry(tempPath);
        }

        private void WriteFinalJson(SnapshotWorkItem snapshot)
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

        private void WriteSnapshotTemp(SnapshotWorkItem snapshot, string tempPath)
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

        private SnapshotFinalizationException CreateFinalizationException(
            Exception exception,
            string? recoverySnapshotPath)
        {
            string recoverySnapshot = recoverySnapshotPath is null
                ? string.Empty
                : $" A complete recovery snapshot was preserved at '{recoverySnapshotPath}'.";
            string journal = File.Exists(_fieldsPath)
                ? $" The append-only field journal was preserved at '{_fieldsPath}'."
                : string.Empty;
            return new SnapshotFinalizationException(
                $"OUTPUT INCOMPLETE: unable to finalize TBC metadata JSON '{_jsonPath}'."
                + recoverySnapshot
                + journal
                + " Close any program using the JSON file and retry recovery from the preserved files.",
                exception);
        }

        private void CloseFieldsWriterAfterFailure()
        {
            try
            {
                CloseFieldsWriter();
            }
            catch
            {
                // Preserve the finalization failure.
            }
        }

        private void StopSnapshotWorkerAfterFailure()
        {
            try
            {
                StopSnapshotWorker();
            }
            catch
            {
                // Preserve the finalization failure.
            }
        }

        private void DeleteFieldsJournalAfterFailure()
        {
            try
            {
                File.Delete(_fieldsPath);
            }
            catch
            {
                // Dispose must not mask the failure that ended decoding.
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

        private void CloseFieldsWriter()
        {
            StreamWriter? writer = _fieldsWriter;
            _fieldsWriter = null;
            writer?.Dispose();
        }
    }

    public static void WriteJson(
        DecodeSession session,
        IReadOnlyList<TbcDecodedField> fields,
        string jsonPath,
        IReadOnlyList<TbcFieldOrderDecision>? fieldOrder = null)
        => WriteJson(session, fields, jsonPath, fieldOrder, fieldIdentities: null);

    internal static void WriteJson(
        DecodeSession session,
        IReadOnlyList<TbcDecodedField> fields,
        string jsonPath,
        IReadOnlyList<TbcFieldOrderDecision>? fieldOrder,
        IReadOnlyList<TbcDecodedField>? fieldIdentities)
    {
        JsonObject root = TbcMetadataProjection.BuildDocument(
            session,
            fields,
            fieldOrder,
            fieldIdentities,
            message => DecodeSessionLogWriter.Append(session, "WARNING", message));
        string tempPath = jsonPath + ".tmp";
        File.WriteAllText(tempPath, TbcMetadataJson.SerializeDocument(root, session.ExecutionOptions.VerboseVits));
        File.Move(tempPath, jsonPath, overwrite: true);
    }
}
