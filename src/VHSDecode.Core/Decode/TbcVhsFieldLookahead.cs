using System.Runtime.ExceptionServices;
using VHSDecode.Core.Rf;

namespace VHSDecode.Core.Decode;

internal sealed class TbcVhsFieldLookahead : IDisposable
{
    internal ReadSlot? Current { get; private set; }

    internal void Set(ReadSlot slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        if (Current is not null)
        {
            throw new InvalidOperationException("A VHS wavefront lookahead field is already active.");
        }

        Current = slot;
    }

    internal ReadSlot? Take()
    {
        ReadSlot? slot = Current;
        Current = null;
        return slot;
    }

    public void Dispose()
    {
        Take()?.Dispose();
    }

    internal static ReadSlot BeginRead(
        DecodeSession session,
        Stream input,
        long begin,
        int readLength,
        int fieldNumber,
        CancellationToken cancellationToken)
    {
        Action<string, string>? diagnosticSink = session.TbcFieldDecoder.DiagnosticLogger;
        Action<string, string>? renderDiagnosticSink = session.TbcRenderer.DiagnosticLogger;
        DeferredFieldDiagnostics? diagnostics = null;
        IDisposable? rfDiagnosticScope = null;
        if (diagnosticSink is not null)
        {
            var fieldMessages = new List<(string Level, string Message)>();
            var renderMessages = new List<(string Level, string Message)>();
            diagnostics = new DeferredFieldDiagnostics(diagnosticSink, fieldMessages, renderMessages);
            Action<string, string> fieldDiagnosticLogger = (level, message) =>
            {
                lock (fieldMessages)
                {
                    fieldMessages.Add((level, message));
                }
            };
            session.TbcFieldDecoder.DiagnosticLogger = fieldDiagnosticLogger;
            session.TbcRenderer.DiagnosticLogger = (level, message) =>
            {
                lock (renderMessages)
                {
                    renderMessages.Add((level, message));
                }
            };
            rfDiagnosticScope = session.StreamDecoder.PushDiagnosticLogger(fieldDiagnosticLogger);
        }

        RfBlockStreamDecoder.RfDecodedSpanLease? lease = null;
        PendingVhsField? pending = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            DecodeReadWindow window = DecodeReadWindowPlanner.Resolve(session, begin, readLength);
            lease = session.StreamDecoder.ReadVhsStagedLeased(
                input,
                window.StartSample,
                window.SampleCount);
            if (lease is null)
            {
                return ReadSlot.Eof(begin, diagnostics);
            }

            ConfigureInitialPayload(session, lease.Span, begin);
            pending =
                session.TbcFieldDecoder.BeginDecodeVhsForSequence(
                    lease.Span,
                    fieldNumber,
                    usePooledOutputBuffers: true);
            // The slot may outlive this reader reservation. Finish the work that
            // borrows RF before releasing the reservation or exposing the slot.
            pending.PrepareNextRead();
            lease.ReleaseReadReservation();
            lease.Dispose();
            lease = null;
            ReadSlot slot = ReadSlot.Pending(
                begin,
                pending,
                diagnostics);
            pending = null;
            return slot;
        }
        catch (Exception ex)
        {
            pending?.Dispose();
            lease?.Dispose();
            Exception failure = ex switch
            {
                TbcFieldDecodeRecoveryException => ex,
                OperationCanceledException when cancellationToken.IsCancellationRequested => ex,
                DecodeFieldReadException => ex,
                _ => new DecodeFieldReadException(begin, ex)
            };
            return ReadSlot.Failure(begin, diagnostics, failure);
        }
        finally
        {
            rfDiagnosticScope?.Dispose();
            if (diagnosticSink is not null)
            {
                session.TbcFieldDecoder.DiagnosticLogger = diagnosticSink;
                session.TbcRenderer.DiagnosticLogger = renderDiagnosticSink;
            }
        }
    }

    internal static void ConfigureInitialPayload(
        DecodeSession session,
        RfDecodedSpan span,
        long intendedStartSample)
    {
        RfBlockStreamDecoder.VhsPayloadMaterializer? materializer = span.DeferredVhsPayload;
        if (materializer is null)
        {
            return;
        }

        long intendedOffset = intendedStartSample - span.StartSample;
        if (intendedOffset < 0 || intendedOffset > int.MaxValue)
        {
            return;
        }

        long estimatedEnd = intendedOffset + session.TbcFieldDecoder.EstimateVhsPayloadSampleCount();
        materializer.ConfigureInitialPayloadSampleCount(
            estimatedEnd >= span.SampleCount
                ? span.SampleCount
                : checked((int)estimatedEnd));
    }

    internal sealed class ReadSlot : IDisposable
    {
        private PendingVhsField? _pendingField;
        private readonly ExceptionDispatchInfo? _failure;

        private ReadSlot(
            long requestedBegin,
            PendingVhsField? pendingField,
            DeferredFieldDiagnostics? diagnostics,
            ExceptionDispatchInfo? failure,
            bool endOfInput)
        {
            RequestedBegin = requestedBegin;
            _pendingField = pendingField;
            Diagnostics = diagnostics;
            _failure = failure;
            EndOfInput = endOfInput;
        }

        internal long RequestedBegin { get; }

        internal DeferredFieldDiagnostics? Diagnostics { get; }

        internal bool EndOfInput { get; }

        internal static ReadSlot Pending(
            long requestedBegin,
            PendingVhsField pendingField,
            DeferredFieldDiagnostics? diagnostics)
            => new(requestedBegin, pendingField, diagnostics, null, endOfInput: false);

        internal static ReadSlot Failure(
            long requestedBegin,
            DeferredFieldDiagnostics? diagnostics,
            Exception exception)
            => new(
                requestedBegin,
                null,
                diagnostics,
                ExceptionDispatchInfo.Capture(exception),
                endOfInput: false);

        internal static ReadSlot Eof(
            long requestedBegin,
            DeferredFieldDiagnostics? diagnostics)
            => new(requestedBegin, null, diagnostics, null, endOfInput: true);

        internal bool TryEstimateNextBegin(out long nextBegin)
        {
            PendingVhsField? pending = Volatile.Read(ref _pendingField);
            double? offset = pending?.NextFieldOffsetSamples;
            if (pending is null || !offset.HasValue || !double.IsFinite(offset.Value) || offset.Value <= 0.0)
            {
                nextBegin = 0;
                return false;
            }

            long advance = Math.Max(
                1L,
                (long)Math.Round(offset.Value, MidpointRounding.AwayFromZero));
            nextBegin = checked(pending.StartSample + advance);
            return true;
        }

        internal TbcDecodedField? Complete()
        {
            _failure?.Throw();
            if (EndOfInput)
            {
                return null;
            }

            PendingVhsField? pending =
                Interlocked.Exchange(ref _pendingField, null);
            if (pending is null)
            {
                throw new InvalidOperationException("VHS wavefront slot has already been completed or discarded.");
            }

            try
            {
                return pending.Complete();
            }
            finally
            {
                pending.Dispose();
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _pendingField, null)?.Dispose();
        }
    }
}
