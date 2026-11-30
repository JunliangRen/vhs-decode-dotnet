using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace VHSDecode.Core.Decode;

internal sealed class TbcFieldOutputSession : IDisposable
{
    private enum OutputWorkKind
    {
        Field,
        MetadataSnapshot
    }

    private sealed record OutputWorkItem(
        OutputWorkKind Kind,
        TbcDecodedField? Field = null,
        TbcFieldOrderDecision? Decision = null,
        int ReportFieldsWrittenCount = 0,
        TaskCompletionSource? Completion = null,
        TbcFieldFileWriter.PreparedField? Prepared = null);

    private static readonly OutputWorkItem MetadataSnapshotWork = new(OutputWorkKind.MetadataSnapshot);
    private readonly DecodeSession _session;
    private readonly TbcFieldFileWriter _files;
    private readonly bool _overlapLaserDiscTail;
    private readonly BlockingCollection<OutputWorkItem>? _outputQueue;
    private readonly Thread? _outputThread;
    private ExceptionDispatchInfo? _outputFailure;
    private bool _outputWorkerStopped;
    private TaskCompletionSource? _pendingLaserDiscTail;

    internal int WrittenFieldCount => _files.WrittenFieldCount;

    public bool ShouldReadWhileLaserDiscTailPending()
    {
        ThrowIfOutputFailed();
        if (_pendingLaserDiscTail is not { } pending)
        {
            return false;
        }

        if (!pending.Task.IsCompleted)
        {
            return true;
        }

        WaitForLaserDiscTail();
        return false;
    }

    public void WaitForLaserDiscTail()
    {
        if (_pendingLaserDiscTail is { } pending)
        {
            pending.Task.GetAwaiter().GetResult();
            _pendingLaserDiscTail = null;
            ThrowIfOutputFailed();
        }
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
                _outputQueue = new BlockingCollection<OutputWorkItem>(boundedCapacity: 1);
                _outputThread = new Thread(ConsumeOutputWork)
                {
                    IsBackground = true,
                    Name = "vhs-decode-payload-writer"
                };
                _outputThread.Start();
            }
            catch
            {
                _outputQueue?.Dispose();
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
                TbcFieldFileWriter.PreparedField prepared = _files.PrepareField(field, decision);
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int reportCount = --remaining == 0 ? writes.Count : 0;
                var work = new OutputWorkItem(
                    OutputWorkKind.Field, field, ReportFieldsWrittenCount: reportCount,
                    Completion: completion, Prepared: prepared);
                field.RetainOutputBuffers();
                EnqueueOutput(work);
                _pendingLaserDiscTail = completion;
            }
            else
            {
                var work = new OutputWorkItem(OutputWorkKind.Field, field, decision);
                field.RetainOutputBuffers();
                EnqueueOutput(work);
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
            EnqueueOutput(MetadataSnapshotWork);
        }
    }

    public void DrainPendingWrites() => StopOutputWorker()?.Throw();

    internal TbcFieldSequenceDecodeResult Complete(bool validateOutputConsistency = true)
        => _files.Complete(validateOutputConsistency, StopOutputWorker());

    public void Dispose()
    {
        _ = StopOutputWorker();
        _files.Dispose();
        _outputQueue?.Dispose();
    }

    private void ConsumeOutputWork()
    {
        TaskCompletionSource? activeCompletion = null;
        try
        {
            foreach (OutputWorkItem work in _outputQueue!.GetConsumingEnumerable())
            {
                activeCompletion = work.Completion;
                try
                {
                    if (work.Kind == OutputWorkKind.MetadataSnapshot)
                    {
                        _files.WriteSnapshot();
                        continue;
                    }

                    TbcDecodedField field = work.Field
                        ?? throw new InvalidOperationException("Field output work was missing its field.");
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
                finally
                {
                    work.Field?.ReleaseOutputBuffers();
                }

                activeCompletion?.TrySetResult();
                activeCompletion = null;
            }
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _outputFailure, ExceptionDispatchInfo.Capture(exception));
            activeCompletion?.TrySetResult();
            try
            {
                _outputQueue!.CompleteAdding();
            }
            catch (InvalidOperationException)
            {
                // Another shutdown path already completed the queue.
            }

            while (_outputQueue!.TryTake(out OutputWorkItem? abandoned))
            {
                abandoned.Field?.ReleaseOutputBuffers();
                abandoned.Completion?.TrySetResult();
            }
        }
    }

    private void EnqueueOutput(OutputWorkItem work)
    {
        bool added = false;
        try
        {
            while (true)
            {
                ThrowIfOutputFailed();
                try
                {
                    if (_outputQueue!.TryAdd(work, millisecondsTimeout: 50))
                    {
                        added = true;
                        break;
                    }
                }
                catch (InvalidOperationException) when (Volatile.Read(ref _outputFailure) is { } failure)
                {
                    failure.Throw();
                    throw;
                }
            }

            ThrowIfOutputFailed();
        }
        finally
        {
            if (!added)
            {
                work.Field?.ReleaseOutputBuffers();
            }
        }
    }

    public ExceptionDispatchInfo? StopOutputWorker()
    {
        if (_outputQueue is null || _outputWorkerStopped)
        {
            return Volatile.Read(ref _outputFailure);
        }

        _outputQueue.CompleteAdding();
        _outputThread!.Join();
        _outputWorkerStopped = true;
        return Volatile.Read(ref _outputFailure);
    }

    private void ThrowIfOutputFailed()
    {
        Volatile.Read(ref _outputFailure)?.Throw();
    }
}
