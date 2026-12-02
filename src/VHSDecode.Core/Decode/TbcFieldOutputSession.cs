using System.Runtime.ExceptionServices;

namespace VHSDecode.Core.Decode;

internal sealed class TbcFieldOutputSession : IDisposable
{
    private static readonly TbcFieldOutputQueue.WorkItem MetadataSnapshotWork = new();
    private readonly DecodeSession _session;
    private readonly TbcFieldFileWriter _files;
    private readonly bool _overlapLaserDiscTail;
    private readonly TbcFieldOutputQueue? _outputQueue;
    private Task? _pendingLaserDiscTail;

    internal int WrittenFieldCount => _files.WrittenFieldCount;

    public bool ShouldReadWhileLaserDiscTailPending()
    {
        _outputQueue?.ThrowIfFailed();
        if (_pendingLaserDiscTail is not { } pending)
        {
            return false;
        }

        if (!pending.IsCompleted)
        {
            return true;
        }

        WaitForLaserDiscTail();
        return false;
    }

    public void WaitForLaserDiscTail()
    {
        if (_pendingLaserDiscTail is not { } pending)
        {
            return;
        }

        try
        {
            TbcFieldWorkerCompletion.Await(pending);
        }
        catch (ThreadInterruptedException)
        {
            // The queued write was issued before the producer was interrupted.
            _outputQueue!.ThrowIfFailed();
            throw;
        }
        finally
        {
            _pendingLaserDiscTail = null;
        }

        _outputQueue!.ThrowIfFailed();
    }

    internal TbcFieldOutputSession(
        DecodeSession session,
        ILaserDiscEfmOutputWriter efmOutputWriter,
        Func<string, Stream> createTbcOutput,
        Func<DecodeSession, string, TbcOutputMetadataWriter.StreamingWriter> createMetadataWriter,
        bool parallelPayloadWrites,
        bool overlapPayloadWrites,
        bool overlapLaserDiscTail,
        CvbsVhdLumaRestoration? vhdRestoration)
    {
        _session = session;
        _overlapLaserDiscTail = overlapLaserDiscTail;
        _files = new TbcFieldFileWriter(
            session, efmOutputWriter, createTbcOutput, createMetadataWriter, parallelPayloadWrites, vhdRestoration);
        if (overlapPayloadWrites)
        {
            try
            {
                _outputQueue = new TbcFieldOutputQueue(WriteQueuedWork);
            }
            catch
            {
                _files.AbortOpen();
                throw;
            }
        }
    }

    public void Write(IReadOnlyList<(TbcDecodedField Field, TbcFieldOrderDecision Decision)> writes)
    {
        ObjectDisposedException.ThrowIf(_files.PayloadsClosed, this);
        int remaining = writes.Count;
        foreach ((TbcDecodedField field, TbcFieldOrderDecision decision) in writes)
        {
            if (_outputQueue is null)
            {
                _files.WriteField(field, decision);
            }
            else if (_overlapLaserDiscTail)
            {
                WaitForLaserDiscTail();
                if (TbcDecodedFieldOutputBufferRegistry.WasPooled(field)
                    || field.RawInputSamples is not null || field.PreTbcVideoSamples is not null
                    || field.DeferredRenderSource is not null || field.RfTbc is not null
                    || field.ChromaSamples is not null)
                {
                    throw new InvalidOperationException("Ordered LD output requires an owned field without auxiliary video output.");
                }

                // LD prepares metadata on the reader thread before queueing the payload.
                TbcPreparedFieldOutput prepared = _files.PrepareField(field, decision);
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int reportCount = --remaining == 0 ? writes.Count : 0;
                var work = new TbcFieldOutputQueue.WorkItem(
                    field, ReportFieldsWrittenCount: reportCount, Completion: completion, Prepared: prepared);
                _outputQueue.Enqueue(work);
                _pendingLaserDiscTail = completion.Task;
            }
            else
            {
                _outputQueue.Enqueue(new TbcFieldOutputQueue.WorkItem(field, decision));
            }
        }
    }

    public void WriteMetadataSnapshot()
    {
        ObjectDisposedException.ThrowIf(_files.PayloadsClosed, this);
        if (_outputQueue is null)
        {
            _files.WriteSnapshot();
        }
        else if (_overlapLaserDiscTail)
        {
            WaitForLaserDiscTail();
            _files.WriteSnapshot();
        }
        else
        {
            _outputQueue.Enqueue(MetadataSnapshotWork);
        }
    }

    public void DrainPendingWrites() => StopOutput()?.Throw();

    internal TbcFieldSequenceDecodeResult Complete(bool validateOutputConsistency = true)
        => _files.Complete(validateOutputConsistency, StopOutput());

    public void Dispose()
    {
        ExceptionDispatchInfo? failure = StopOutputWorker(out ExceptionDispatchInfo? interruption);
        ExceptionDispatchInfo? stopFailure = failure is null ? interruption : null;
        try
        {
            _files.Dispose();
        }
        catch when (stopFailure is not null)
        {
            // An interruption while draining precedes a later close failure.
        }
        finally
        {
            _outputQueue?.Dispose();
        }

        stopFailure?.Throw();
    }

    internal ExceptionDispatchInfo? StopOutputWorker(out ExceptionDispatchInfo? interruption)
    {
        interruption = null;
        return _outputQueue?.Stop(out interruption);
    }

    private ExceptionDispatchInfo? StopOutput()
        => StopOutputWorker(out ExceptionDispatchInfo? interruption) ?? interruption;

    private void WriteQueuedWork(TbcFieldOutputQueue.WorkItem work)
    {
        if (work.Field is not { } field)
        {
            _files.WriteSnapshot();
            return;
        }

        if (work.Prepared is { } prepared)
        {
            _files.WritePayload(field, prepared);
        }
        else
        {
            _files.WriteField(field, work.Decision
                ?? throw new InvalidOperationException("Field output work was missing its decision."));
        }

        if (work.ReportFieldsWrittenCount != 0)
        {
            _session.RuntimeReporter?.FieldsWritten(work.ReportFieldsWrittenCount);
        }
    }
}
