using System.Globalization;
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
        private readonly DecodeSession _session;
        private readonly string _jsonPath;
        private readonly string _fieldsPath;
        private readonly bool _verbose;
        private readonly TbcMetadataProjection.FieldProjector _fieldProjector;
        private readonly TbcMetadataSnapshotPublisher _publisher;
        private StreamWriter? _fieldsWriter;
        private VideoOutputConverter? _lastOutputConverter;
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
            _fieldProjector = new TbcMetadataProjection.FieldProjector(
                session,
                message => DecodeSessionLogWriter.Append(session, "WARNING", message));
            Stream fieldsOutput = createFieldsOutput?.Invoke(_fieldsPath)
                ?? new FileStream(
                    _fieldsPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.ReadWrite);
            _fieldsWriter = new StreamWriter(
                fieldsOutput,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            try
            {
                _publisher = new TbcMetadataSnapshotPublisher(
                    _jsonPath, _fieldsPath, createSnapshotOutput, openFieldsInput, publishSnapshot, delaySnapshotRetry);
            }
            catch
            {
                CloseFieldsWriterAfterFailure();
                DeleteFieldsJournalAfterFailure();
                throw;
            }
        }

        public int FieldCount { get; private set; }

        internal Exception? LastSnapshotFailure => _publisher.LastFailure;

        internal TbcProjectedField Add(
            TbcDecodedField field,
            TbcFieldOrderDecision decision,
            TbcDecodedField? fieldIdentity = null)
        {
            ObjectDisposedException.ThrowIf(_fieldsWriter is null, this);
            TbcFieldMetadata metadata = _fieldProjector.Project(field, decision, fieldIdentity);
            var projected = new TbcProjectedField(FieldCount, metadata, field.OutputConverter);
            TbcMetadataJson.WriteField(_fieldsWriter!, metadata, _verbose, first: FieldCount == 0);
            FieldCount++;
            if (field.OutputConverter is not null)
            {
                _lastOutputConverter = field.OutputConverter;
            }

            return projected;
        }

        public void WriteSnapshot()
        {
            ObjectDisposedException.ThrowIf(_fieldsWriter is null, this);
            _publisher.TryPublish(CaptureSnapshot);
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
                TbcMetadataSnapshot finalSnapshot = CaptureSnapshot();
                CloseFieldsWriter();
                _publisher.Stop();
                _publisher.PublishFinal(finalSnapshot);
                File.Delete(_fieldsPath);
                _completed = true;
            }
            catch (Exception exception)
            {
                _preserveFieldsJournal = FieldCount > 0 && File.Exists(_fieldsPath);
                CloseFieldsWriterAfterFailure();
                _publisher.StopAfterFailure();
                if (exception is TbcMetadataSnapshotPublisher.FinalizationException)
                {
                    throw;
                }

                throw _publisher.CreateFinalizationException(exception, recoverySnapshotPath: null);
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
                _publisher.Stop();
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
            _publisher.StopAfterFailure();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseFieldsWriterAfterFailure();
            _publisher.Dispose();
            if (!_completed && !_preserveFieldsJournal)
            {
                DeleteFieldsJournalAfterFailure();
            }
        }

        private TbcMetadataSnapshot CaptureSnapshot()
        {
            ObjectDisposedException.ThrowIf(_fieldsWriter is null, this);
            _fieldsWriter.Flush();

            using var prefix = new StringWriter(CultureInfo.InvariantCulture);
            JsonObject header = TbcMetadataProjection.BuildHeader(_session, FieldCount, _lastOutputConverter);
            TbcMetadataJson.WritePrefix(prefix, header, _verbose);
            using var suffix = new StringWriter(CultureInfo.InvariantCulture);
            TbcMetadataJson.WriteSuffix(suffix, _verbose);
            return new TbcMetadataSnapshot(
                prefix.ToString(),
                _fieldsWriter.BaseStream.Position,
                suffix.ToString());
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
        JsonObject header = BuildBatchHeader(session, fields);
        TbcProjectedField[] projected = TbcMetadataProjection.ProjectFields(
            session, fields, fieldOrder, fieldIdentities,
            message => DecodeSessionLogWriter.Append(session, "WARNING", message));
        WriteProjectedJson(session, header, projected, jsonPath);
    }

    internal static JsonObject BuildBatchHeader(DecodeSession session, IReadOnlyList<TbcDecodedField> fields)
        => TbcMetadataProjection.BuildHeader(
            session,
            fields.Count,
            fields.LastOrDefault(field => field.OutputConverter is not null)?.OutputConverter);

    internal static void WriteProjectedJson(
        DecodeSession session, JsonObject header, IReadOnlyList<TbcProjectedField> fields, string jsonPath)
    {
        string tempPath = jsonPath + ".tmp";
        File.WriteAllText(tempPath, TbcMetadataJson.SerializeDocument(header, fields, session.ExecutionOptions.VerboseVits));
        File.Move(tempPath, jsonPath, overwrite: true);
    }
}
