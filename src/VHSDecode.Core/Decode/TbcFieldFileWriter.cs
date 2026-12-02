using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal readonly record struct TbcPreparedFieldOutput(
    TbcDecodedField MetadataField,
    JsonObject FieldInfo,
    int FieldCount,
    VideoOutputConverter? OutputConverter);

internal sealed class TbcFieldFileWriter : IDisposable
{
    private readonly DecodeSession _session;
    private readonly TbcOutputPaths _paths;
    private readonly Stream _tbc;
    private readonly Stream? _chroma;
    private readonly ILaserDiscFieldOutputSession _laserDiscOutput;
    private readonly TbcOutputMetadataWriter.StreamingWriter _metadata;
    private readonly TbcSqliteMetadataWriter.SequenceWriter? _sqlite;
    private readonly bool _parallelPayloadWrites;
    private readonly CvbsVhdLumaRestoration? _vhdRestoration;
    private bool _payloadsClosed;
    private bool _completed;
    private int _writtenFieldCount;
    private long _expectedTbcBytes;
    private long _expectedChromaBytes;
    private readonly long _initialTbcLength;
    private readonly long _initialChromaLength;

    internal int WrittenFieldCount => _writtenFieldCount;

    internal bool PayloadsClosed => _payloadsClosed;

    internal TbcFieldFileWriter(
        DecodeSession session,
        ILaserDiscEfmOutputWriter efmOutputWriter,
        Func<string, Stream> createTbcOutput,
        Func<DecodeSession, string, TbcOutputMetadataWriter.StreamingWriter> createMetadataWriter,
        bool parallelPayloadWrites,
        CvbsVhdLumaRestoration? vhdRestoration)
    {
        _session = session;
        _vhdRestoration = vhdRestoration;
        _paths = TbcOutputPaths.For(session);
        try
        {
            bool isLaserDisc = session.Spec.Name == "ld";
            bool writeSqlite = isLaserDisc || session.ExecutionOptions.WriteDebugData;
            if (writeSqlite && !isLaserDisc)
            {
                _sqlite = new TbcSqliteMetadataWriter.SequenceWriter(session, _paths.DbPath!);
            }

            _tbc = createTbcOutput(_paths.TbcPath);
            _chroma = session.ChromaOptions?.WriteChroma == true
                ? createTbcOutput(_paths.ChromaPath!)
                : null;
            _laserDiscOutput = efmOutputWriter.Open(session);
            if (writeSqlite && isLaserDisc)
            {
                _sqlite = new TbcSqliteMetadataWriter.SequenceWriter(session, _paths.DbPath!);
            }

            _metadata = createMetadataWriter(session, _paths.JsonPath);
            _initialTbcLength = _tbc.CanSeek ? _tbc.Length : 0;
            _initialChromaLength = _chroma?.CanSeek == true ? _chroma.Length : 0;
            _parallelPayloadWrites = parallelPayloadWrites;
        }
        catch
        {
            AbortOpen();
            throw;
        }
    }

    // Open may fail between any two files, or after all files open while starting the worker.
    internal void AbortOpen()
    {
        // The constructor's open failure is already primary.
        Exception? cleanupFailure = null;
        DisposeResource(_sqlite, ref cleanupFailure);
        DisposeResource(_metadata, ref cleanupFailure);
        DisposeResource(_laserDiscOutput, ref cleanupFailure);
        DisposeResource(_chroma, ref cleanupFailure);
        DisposeResource(_tbc, ref cleanupFailure);
    }

    internal TbcFieldSequenceDecodeResult Complete(bool validateOutputConsistency, ExceptionDispatchInfo? outputFailure)
    {
        if (_completed)
        {
            throw new InvalidOperationException("The streaming TBC output session was already completed.");
        }

        if (outputFailure is null)
        {
            try
            {
                if (validateOutputConsistency)
                {
                    ValidateOutputConsistency();
                }

                CompleteMetadata();
                ClosePayloads();
                _completed = true;
                return BuildResult();
            }
            catch
            {
                _metadata.PreserveRecoveryJournal();
                try
                {
                    ClosePayloads();
                }
                catch
                {
                    // Preserve the consistency or metadata failure.
                }

                _completed = true;
                throw;
            }
        }

        try
        {
            CompleteMetadata();
        }
        catch
        {
            // Preserve the payload failure that interrupted output.
        }

        try
        {
            ClosePayloads();
        }
        catch
        {
            // Preserve the payload failure that interrupted output.
        }

        _completed = true;
        outputFailure.Throw();
        throw new InvalidOperationException("Payload output failure was not rethrown.");
    }

    private TbcFieldSequenceDecodeResult BuildResult()
    {
        return new TbcFieldSequenceDecodeResult(
            true,
            $"Wrote {_writtenFieldCount} TBC field(s) to {_paths.TbcPath}",
            _paths,
            [],
            _writtenFieldCount);
    }

    public void Dispose()
    {
        Exception? failure = null;
        ClosePayloads(ref failure);
        DisposeResource(_sqlite, ref failure);
        DisposeResource(_metadata, ref failure);
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    internal void WriteSnapshot() => _metadata.WriteSnapshot();

    private void CompleteMetadata()
    {
        if (_metadata.FieldCount == 0)
        {
            TbcMetadataProjection.ValidatePcmAudioParameters(_session);
            _metadata.LeaveIncompleteJson();
        }
        else
        {
            _metadata.Complete();
        }

        _sqlite?.Complete(_metadata.FieldCount);
    }

    internal void WriteField(TbcDecodedField field, TbcFieldOrderDecision decision)
    {
        TbcPreparedFieldOutput prepared = PrepareField(field, decision);
        WritePayload(field, prepared);
    }

    internal TbcPreparedFieldOutput PrepareField(TbcDecodedField field, TbcFieldOrderDecision decision)
    {
        if (field.Samples.Length != _session.TbcFrameSpec.FieldSampleCount)
        {
            throw new ArgumentException(
                $"Decoded field sample count {field.Samples.Length} does not match TBC frame spec {_session.TbcFrameSpec.FieldSampleCount} for {_paths.TbcPath}.");
        }

        TbcDecodedField metadataField = _laserDiscOutput.WriteBeforeMetadata(field);
        JsonObject fieldInfo = _metadata.Add(metadataField, decision, field);
        return new TbcPreparedFieldOutput(
            metadataField, fieldInfo, _metadata.FieldCount, _metadata.LastOutputConverter);
    }

    internal void WritePayload(TbcDecodedField field, TbcPreparedFieldOutput prepared)
    {
        _sqlite?.Add(prepared.FieldInfo, prepared.FieldCount, prepared.OutputConverter);

        if (_parallelPayloadWrites && _chroma is not null)
        {
            Task chromaWrite = Task.Run(() => WriteChromaFrame(field));
            Exception? tbcFailure = null;
            try
            {
                TbcOutputWriter.WriteFrame(
                    _tbc,
                    field.Samples,
                    _session.TbcFrameSpec,
                    field.OutputPayload);
            }
            catch (Exception exception)
            {
                tbcFailure = exception;
            }

            try
            {
                TbcFieldWorkerCompletion.Await(chromaWrite);
            }
            catch when (tbcFailure is not null)
            {
                // The serial path reports the luma write failure first.
            }

            if (tbcFailure is not null)
            {
                ExceptionDispatchInfo.Capture(tbcFailure).Throw();
            }
        }
        else
        {
            TbcOutputWriter.WriteFrame(
                _tbc,
                field.Samples,
                _session.TbcFrameSpec,
                field.OutputPayload);
            if (_chroma is not null)
            {
                WriteChromaFrame(field);
            }
        }

        _expectedTbcBytes = checked(
            _expectedTbcBytes
            + (field.OutputPayload?.Bytes.LongLength
                ?? (field.Samples.LongLength * sizeof(ushort))));
        if (_chroma is not null)
        {
            _expectedChromaBytes = checked(
                _expectedChromaBytes
                + (field.ChromaSamples!.LongLength * sizeof(ushort)));
        }

        _writtenFieldCount++;
        _vhdRestoration?.Add(field);
        _laserDiscOutput.WriteAfterVideo(prepared.MetadataField);
    }

    private void WriteChromaFrame(TbcDecodedField field)
        => TbcOutputWriter.WriteChromaFrame(_chroma!, field.ChromaSamples, _session.TbcFrameSpec, _paths.ChromaPath);

    private void ValidateOutputConsistency()
    {
        if (_metadata.FieldCount != _writtenFieldCount)
        {
            throw new IOException(
                $"TBC output metadata contains {_metadata.FieldCount} fields, but only {_writtenFieldCount} payload fields were written. "
                + $"Recovery journal: '{_paths.JsonPath}.fields.tmp'.");
        }

        _tbc.Flush();
        _chroma?.Flush();
        ValidateStreamLength(
            _tbc,
            checked(_initialTbcLength + _expectedTbcBytes),
            _paths.TbcPath,
            _writtenFieldCount);
        if (_chroma is not null)
        {
            ValidateStreamLength(
                _chroma,
                checked(_initialChromaLength + _expectedChromaBytes),
                _paths.ChromaPath!,
                _writtenFieldCount);
        }
    }

    private static void ValidateStreamLength(
        Stream stream,
        long expectedLength,
        string path,
        int fieldCount)
    {
        if (!stream.CanSeek)
        {
            return;
        }

        long actualLength = stream.Length;
        if (actualLength != expectedLength)
        {
            throw new IOException(
                $"TBC output '{path}' contains {actualLength} bytes after {fieldCount} fields; expected {expectedLength} bytes.");
        }
    }

    private void ClosePayloads()
    {
        Exception? failure = null;
        ClosePayloads(ref failure);
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private void ClosePayloads(ref Exception? failure)
    {
        if (_payloadsClosed)
        {
            return;
        }

        _payloadsClosed = true;
        DisposeResource(_chroma, ref failure);
        DisposeResource(_tbc, ref failure);
        DisposeResource(_laserDiscOutput, ref failure);
    }

    private static void DisposeResource(IDisposable? resource, ref Exception? failure)
    {
        try
        {
            resource?.Dispose();
        }
        catch (Exception exception)
        {
            failure ??= exception;
        }
    }
}
