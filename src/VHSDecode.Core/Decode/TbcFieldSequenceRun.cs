using System.Numerics;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal readonly record struct TbcSequenceSummary(
    IReadOnlyList<TbcDecodedField> Fields,
    int DecodedFieldCount,
    long StartSample,
    long EndSample);

internal readonly record struct TbcSequenceTarget(
    bool RetainFields,
    Action<IReadOnlyList<(TbcDecodedField Field, TbcFieldOrderDecision Decision)>>? WriteFields = null,
    Action? WriteMetadataSnapshot = null,
    Func<bool>? StopRequested = null,
    TbcFieldOutputSession? OrderedLaserDiscTailOutput = null);

internal readonly record struct TbcSequenceReadOptions(
    int ExtraReadLines,
    bool UsesSessionReader,
    bool AllowCvbsWorkerPrefetch,
    bool OverlapExactBufferedCpuTail);

internal readonly record struct TbcSequenceReadModes(
    bool OverlapLaserDiscRenderDropout,
    bool AllowSecondFieldTailRead,
    bool AllowExactBufferedCpuTail,
    bool UseCvbsWorkerPrefetch,
    bool UseVhsWavefront);

internal delegate TbcDecodedField? TbcSequenceDiagnosticReader(
    DecodeSession session,
    Stream input,
    long begin,
    int readLength,
    int fieldNumber,
    int? writtenFieldCount,
    bool retainVhsChromaBurstSamples,
    out DeferredFieldDiagnostics? diagnostics,
    bool overlapLaserDiscRenderDropout);

// One instance coordinates one read loop. The planner counts planned emissions,
// while the file output session owns the queued and committed payloads.
internal sealed class TbcFieldSequenceRun(
    DecodeSession session,
    Stream input,
    TbcSequenceTarget target,
    TbcSequenceFieldReader readWithContext,
    TbcSequenceDiagnosticReader readVhsWithDiagnostics,
    VhsDiskSpaceGuard vhsDiskSpaceGuard,
    CancellationToken cancellationToken,
    int readLength,
    long startSample,
    BigInteger requestedFields,
    bool limitByDecodedFields,
    TbcSequenceReadModes readModes)
{
    private readonly List<TbcDecodedField>? fields = target.RetainFields ? [] : null;
    private readonly TbcSequenceWritePlanner writePlanner = new(session, deferTapeDiagnostics: true);
    private readonly TbcCvbsFieldPrefetch cvbsPrefetch = new();
    private readonly TbcVhsFieldLookahead vhsWavefront = new();
    private readonly LaserDiscAutoMtfController? autoMtf = session.Spec.Name == "ld" ? new() : null;
    private readonly TbcSequenceOutputProgress progress = new(
        session, target.WriteMetadataSnapshot, vhsDiskSpaceGuard, cancellationToken);
    private readonly TbcLaserDiscFrameProgress? laserDiscProgress = session.Spec.Name == "ld"
        ? new(session, target.OrderedLaserDiscTailOutput, readModes.AllowExactBufferedCpuTail, cancellationToken)
        : null;
    private readonly long initialSample = startSample;
    private long begin;
    private int decodedFieldCount;
    private int laserDiscSpeculativeWrittenFieldCount;
    private DeferredFieldDiagnostics? pendingVhsRenderDiagnostics;
    private (TbcDecodedField Field, int DecodedIndex)? pendingCvbsField;
    private bool pendingCvbsEndOfInputCheckpoint;
    private double? deferredLaserDiscMtf;

    internal static TbcSequenceSummary Decode(
        DecodeSession session,
        Stream input,
        int? maxFields,
        TbcSequenceTarget target,
        TbcSequenceReadOptions options,
        TbcSequenceFieldReader readWithContext,
        TbcSequenceDiagnosticReader readVhsWithDiagnostics,
        VhsDiskSpaceGuard vhsDiskSpaceGuard,
        CancellationToken cancellationToken)
    {
        if (session.ExecutionOptions.DspBackend == DspBackend.CudaFast)
        {
            throw new NotSupportedException(
                "The explicit 'cuda-fast' backend must be executed by DecodeRunner's independent full-CUDA path; no managed CPU decode fallback was performed.");
        }

        bool overlapLaserDiscRenderDropout = target.OrderedLaserDiscTailOutput is not null
            && session.StreamDecoder.PrefetchBlocks == 0
            && (session.TbcFieldDecoder.CanOverlapOwnedLaserDiscRenderDropout
                || session.TbcFieldDecoder.CanOverlapOwnedIppLaserDiscRenderDropout);
        // The active mapped fallback below is selected by the standard owned
        // Windows x64 IPP route.
        bool allowSecondFieldTailRead = overlapLaserDiscRenderDropout && options.UsesSessionReader
            && !target.RetainFields && target.StopRequested is null
            && session.ExecutionOptions.DspBackend == DspBackend.IppFast;
        bool allowExactBufferedCpuTail = options.OverlapExactBufferedCpuTail && overlapLaserDiscRenderDropout
            && options.UsesSessionReader && !target.RetainFields && target.StopRequested is null && maxFields is null
            && session.ExecutionOptions.DspBackend == DspBackend.Exact;
        BigInteger requestedFields = maxFields.HasValue
            ? new BigInteger(maxFields.Value)
            : session.RunBounds.RequestedFieldCount;
        if (requestedFields < BigInteger.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFields));
        }

        cancellationToken.ThrowIfCancellationRequested();
        int readLength = DecodeReadWindowPlanner.EstimateReadSampleCount(session, options.ExtraReadLines);
        if (requestedFields.IsZero && !TbcSequenceNavigation.RequiresInitialSeek(session))
        {
            long zeroLengthStartSample = session.RunBounds.StartSample;
            return new TbcSequenceSummary([], 0, zeroLengthStartSample, zeroLengthStartSample);
        }

        long startSample = TbcSequenceNavigation.ResolveInitialDecodeStart(session, input, readLength, readWithContext);

        bool useCvbsWorkerPrefetch = options.AllowCvbsWorkerPrefetch
            && session.ExecutionOptions.RequestedThreadsInteger != BigInteger.Zero
            && TbcFieldSequenceDecodeEngine.ShouldDeferCvbsOutputConversion(session);
        bool useVhsWavefront = options.UsesSessionReader
            && !target.RetainFields
            && input.CanSeek
            && session.Spec.Name == "vhs"
            && session.TbcFieldDecoder.CanUseVhsWavefront
            && session.StreamDecoder.WorkerThreads > 1;
        var run = new TbcFieldSequenceRun(
            session, input, target, readWithContext, readVhsWithDiagnostics, vhsDiskSpaceGuard,
            cancellationToken, readLength, startSample, requestedFields,
            limitByDecodedFields: maxFields.HasValue,
            new TbcSequenceReadModes(overlapLaserDiscRenderDropout, allowSecondFieldTailRead,
                allowExactBufferedCpuTail, useCvbsWorkerPrefetch, useVhsWavefront));
        return run.Run();
    }

    private bool HasFieldBudget => limitByDecodedFields
        ? decodedFieldCount < requestedFields
        : writePlanner.WrittenFieldCount < requestedFields;

    private TbcSequenceSummary Run()
    {
        using var plannerLifetime = writePlanner;
        using var cvbsPrefetchLifetime = cvbsPrefetch;
        using var vhsWavefrontLifetime = vhsWavefront;

        begin = initialSample;
        while (HasFieldBudget)
        {
            bool hasPendingFrameStatus = laserDiscProgress?.HasPendingFrameStatus == true;
            if (cancellationToken.IsCancellationRequested)
            {
                if (hasPendingFrameStatus)
                {
                    FlushPendingLaserDiscFrameStatus();
                }

                cancellationToken.ThrowIfCancellationRequested();
            }

            using var fieldOutputOwner = new TbcPooledFieldOutputOwner();
            TbcDecodedField? field;
            DeferredFieldDiagnostics? deferredVhsFieldDiagnostics = null;
            long? vhsSpeculativeNextBegin = null;
            TbcLaserDiscTailRead? overlappedRead = CaptureOrderedTail(
                fieldOutputOwner, hasPendingFrameStatus, out TbcFieldDecodeState? fieldState);
            try
            {
                field = ReadCurrentField(fieldOutputOwner, overlappedRead,
                    out deferredVhsFieldDiagnostics, out vhsSpeculativeNextBegin);
                field = ApplyLaserDiscMtfAfterRead(fieldOutputOwner, fieldState, field);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (TbcFieldDecodeRecoveryException exception)
            {
                if (!RecoverRead(exception, deferredVhsFieldDiagnostics))
                {
                    break;
                }

                continue;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                FlushFailedReadDiagnostics(deferredVhsFieldDiagnostics);
                throw;
            }
            catch (DecodeFieldReadException)
            {
                FlushFailedReadDiagnostics(deferredVhsFieldDiagnostics);
                throw;
            }
            catch (Exception ex)
            {
                FlushFailedReadDiagnostics(deferredVhsFieldDiagnostics);
                throw new DecodeFieldReadException(begin, ex);
            }

            deferredVhsFieldDiagnostics?.FlushFieldDiagnostics();
            pendingVhsRenderDiagnostics?.FlushRenderDiagnostics();
            pendingVhsRenderDiagnostics = null;
            progress.FlushPendingTapeOutput();

            if (field is null)
            {
                deferredVhsFieldDiagnostics?.FlushRenderDiagnostics();
                if (session.Spec.Name == "cvbs")
                {
                    pendingCvbsEndOfInputCheckpoint = true;
                }
                else
                {
                    progress.Checkpoint(writePlanner.WrittenFieldCount);
                }

                break;
            }

            pendingVhsRenderDiagnostics = deferredVhsFieldDiagnostics;

            if (!AcceptDecodedField(field, vhsSpeculativeNextBegin))
            {
                break;
            }
        }

        if (pendingCvbsField is not null)
        {
            bool belongsToRequestedOutput = limitByDecodedFields
                || writePlanner.WrittenFieldCount < requestedFields;
            if (belongsToRequestedOutput)
            {
                CompleteField(TbcCvbsFieldPrefetch.FinalizeRender(
                    session,
                    pendingCvbsField.Value.Field,
                    pendingCvbsField.Value.Field.OutputConverter),
                    pendingCvbsField.Value.DecodedIndex);
                progress.Checkpoint(writePlanner.WrittenFieldCount);
            }
            else if (fields is not null)
            {
                // DecodeFields retains decoded producer lookahead, but normal
                // streaming output must not write beyond --length.
                fields.Add(TbcCvbsFieldPrefetch.FinalizeRender(
                    session,
                    pendingCvbsField.Value.Field,
                    pendingCvbsField.Value.Field.OutputConverter));
            }
        }

        if (pendingCvbsEndOfInputCheckpoint)
        {
            progress.Checkpoint(writePlanner.WrittenFieldCount);
        }

        bool reachedRequestedTapeOutput = !limitByDecodedFields
            && session.Spec.Name == "vhs"
            && writePlanner.WrittenFieldCount >= requestedFields;
        if (reachedRequestedTapeOutput)
        {
            ReadTerminalVhsLookahead();
        }

        pendingVhsRenderDiagnostics?.FlushRenderDiagnostics();
        progress.FlushPendingTapeOutput();

        return new TbcSequenceSummary(
            fields ?? [],
            decodedFieldCount,
            initialSample,
            begin);
    }

    private TbcDecodedField? ReadCurrentField(
        TbcPooledFieldOutputOwner fieldOutputOwner,
        TbcLaserDiscTailRead? overlappedRead,
        out DeferredFieldDiagnostics? deferredVhsFieldDiagnostics,
        out long? vhsSpeculativeNextBegin)
    {
        deferredVhsFieldDiagnostics = null;
        vhsSpeculativeNextBegin = null;
        TbcDecodedField? field;
        Task<TbcDecodedField?>? prefetchedField = cvbsPrefetch.Take();
        int initialReadWrittenFieldCount = session.Spec.Name == "ld"
            ? laserDiscSpeculativeWrittenFieldCount
            : writePlanner.WrittenFieldCount;
        if (overlappedRead is not null)
        {
            field = overlappedRead.Complete();
        }
        else if (readModes.UseVhsWavefront)
        {
            using TbcVhsFieldLookahead.ReadSlot currentVhsSlot = vhsWavefront.Take()
                ?? TbcVhsFieldLookahead.BeginRead(
                    session,
                    input,
                    begin,
                    readLength,
                    decodedFieldCount, cancellationToken);
            if (currentVhsSlot.RequestedBegin != begin)
            {
                throw new InvalidOperationException(
                    "VHS wavefront field did not match the expected input position.");
            }

            deferredVhsFieldDiagnostics = currentVhsSlot.Diagnostics;
            bool mayStartNextVhsField = !limitByDecodedFields
                || decodedFieldCount + 1 < requestedFields;
            if (mayStartNextVhsField
                && currentVhsSlot.TryEstimateNextBegin(out long estimatedNextBegin)
                && estimatedNextBegin > begin)
            {
                vhsWavefront.Set(TbcVhsFieldLookahead.BeginRead(
                    session,
                    input,
                    estimatedNextBegin,
                    readLength,
                    fieldNumber: decodedFieldCount + 1, cancellationToken));
                vhsSpeculativeNextBegin = estimatedNextBegin;
            }

            cancellationToken.ThrowIfCancellationRequested();
            field = fieldOutputOwner.Replace(currentVhsSlot.Complete());
        }
        else if (prefetchedField is null)
        {
            field = fieldOutputOwner.Replace(readVhsWithDiagnostics(
                session,
                input,
                begin,
                readLength,
                decodedFieldCount,
                initialReadWrittenFieldCount,
                retainVhsChromaBurstSamples: target.RetainFields,
                out deferredVhsFieldDiagnostics,
                readModes.OverlapLaserDiscRenderDropout));
        }
        else
        {
            field = fieldOutputOwner.Replace(TbcFieldWorkerCompletion.Await(prefetchedField));
        }

        return field;
    }

    private TbcDecodedField? ApplyLaserDiscMtfAfterRead(
        TbcPooledFieldOutputOwner fieldOutputOwner, TbcFieldDecodeState? fieldState, TbcDecodedField? field)
    {
        if (session.Spec.Name == "ld")
        {
            // v0.4.0 starts the next LD decode before writing the
            // current field, so its Field sees the pre-write count.
            laserDiscSpeculativeWrittenFieldCount = writePlanner.WrittenFieldCount;
        }

        if (autoMtf is not null)
        {
            // v0.4.0 has already decoded this field before processing the
            // previous field's non-retry MTF update.
            ApplyDeferredLaserDiscMtf();
        }

        if (field is not null && autoMtf is not null)
        {
            LaserDiscMtfUpdate mtfUpdate = autoMtf.Observe(field.BlackToWhiteRfRatio);
            bool requiresRetry = mtfUpdate.RequiresRetry || field.LaserDiscAgcAdjusted;
            if (mtfUpdate.Level != mtfUpdate.PreviousLevel)
            {
                if (requiresRetry)
                {
                    TbcSequenceNavigation.ApplyLaserDiscMtf(
                        session,
                        mtfUpdate.Level,
                        invalidateCachedBlocks: true);
                }
                else
                {
                    deferredLaserDiscMtf = mtfUpdate.Level;
                }
            }

            if (requiresRetry)
            {
                session.TbcFieldDecoder.RestoreStateForRetry(fieldState!);
                field = fieldOutputOwner.Replace(readWithContext(
                    session,
                    input,
                    begin,
                    readLength,
                    decodedFieldCount,
                    writePlanner.WrittenFieldCount,
                    overlapLaserDiscRenderDropout: readModes.OverlapLaserDiscRenderDropout));
                laserDiscSpeculativeWrittenFieldCount = writePlanner.WrittenFieldCount;
            }
        }

        return field;
    }

    private bool AcceptDecodedField(TbcDecodedField field, long? vhsSpeculativeNextBegin)
    {
        if (TbcFieldSequenceDecodeEngine.ShouldWarnDirectVideoPlayerSkip(session, field))
        {
            DecodeSessionLogWriter.Append(
                session,
                "WARNING",
                "WARNING: Possible player skip detected - check output");
        }

        decodedFieldCount++;
        long nextBegin = TbcFieldSequenceDecodeEngine.EstimateNextFieldStart(session, field);
        if (nextBegin <= begin)
        {
            throw new InvalidOperationException("Decoded field did not advance the input position.");
        }

        if (vhsSpeculativeNextBegin.HasValue
            && vhsSpeculativeNextBegin.Value != nextBegin)
        {
            vhsWavefront.Take()?.Dispose();
            throw new InvalidOperationException(
                "Speculative VHS field start did not match the completed field result.");
        }

        bool mayPrefetchNextField = !limitByDecodedFields || decodedFieldCount < requestedFields;
        if (readModes.UseCvbsWorkerPrefetch && mayPrefetchNextField)
        {
            cvbsPrefetch.Start(
                readWithContext,
                cancellationToken,
                session,
                input,
                nextBegin,
                readLength,
                fieldNumber: decodedFieldCount,
                writtenFieldCount: writePlanner.WrittenFieldCount);
        }

        if (pendingCvbsField is not null)
        {
            CompleteField(TbcCvbsFieldPrefetch.FinalizeRender(
                session,
                pendingCvbsField.Value.Field,
                field.OutputConverter),
                pendingCvbsField.Value.DecodedIndex);
            pendingCvbsField = null;
            progress.Checkpoint(writePlanner.WrittenFieldCount);
        }

        bool completedCurrentField = false;
        TbcFieldOrderDecision? currentFieldOrderDecision = null;
        if (field.DeferredRenderSource is not null)
        {
            if (readModes.UseCvbsWorkerPrefetch)
            {
                currentFieldOrderDecision = CompleteField(
                    cvbsPrefetch.FinalizeWorkerRender(
                        session,
                        field,
                        waitForInitialProducer: decodedFieldCount == 1),
                    decodedFieldCount - 1);
                completedCurrentField = true;
            }
            else
            {
                // v0.4.0 with --threads 0 synchronously decodes the next field
                // before downscaling the current one, exposing the next levels.
                pendingCvbsField = (field, decodedFieldCount - 1);
            }
        }
        else
        {
            currentFieldOrderDecision = CompleteField(field, decodedFieldCount - 1);
            completedCurrentField = true;
        }

        bool isFirstField = field.DetectedFirstField ?? ((decodedFieldCount - 1) % 2 == 0);
        if (session.Spec.Name == "vhs")
        {
            progress.ReportVhsField(
                field, isFirstField, currentFieldOrderDecision, writePlanner.LastDiagnostics,
                writePlanner.WrittenFieldCount);
        }
        else if (completedCurrentField)
        {
            progress.Checkpoint(writePlanner.WrittenFieldCount);
        }

        if (target.StopRequested?.Invoke() == true)
        {
            begin = nextBegin;
            return false;
        }

        if (session.Spec.Name == "ld"
            && !session.ExecutionOptions.IgnoreLeadOut
            && laserDiscProgress!.LeadOut)
        {
            begin = nextBegin;
            return false;
        }

        begin = nextBegin;
        return true;
    }

    private void ReadTerminalVhsLookahead()
    {
        DeferredFieldDiagnostics? terminalLookaheadDiagnostics = null;
        using var terminalFieldOutputOwner = new TbcPooledFieldOutputOwner();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (readModes.UseVhsWavefront)
            {
                using TbcVhsFieldLookahead.ReadSlot terminalSlot = vhsWavefront.Take()
                    ?? TbcVhsFieldLookahead.BeginRead(
                        session,
                        input,
                        begin,
                        readLength,
                        decodedFieldCount, cancellationToken);
                if (terminalSlot.RequestedBegin != begin)
                {
                    throw new InvalidOperationException(
                        "Terminal VHS lookahead did not match the expected input position.");
                }

                terminalLookaheadDiagnostics = terminalSlot.Diagnostics;
                _ = terminalFieldOutputOwner.Replace(terminalSlot.Complete());
            }
            else
            {
                _ = terminalFieldOutputOwner.Replace(readVhsWithDiagnostics(
                    session,
                    input,
                    begin,
                    readLength,
                    decodedFieldCount,
                    writePlanner.WrittenFieldCount,
                    retainVhsChromaBurstSamples: false,
                    out terminalLookaheadDiagnostics,
                    readModes.OverlapLaserDiscRenderDropout));
            }

            terminalLookaheadDiagnostics?.FlushFieldDiagnostics();
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (TbcFieldDecodeRecoveryException ex)
        {
            terminalLookaheadDiagnostics?.FlushFieldDiagnostics();
            TbcFieldReadRecovery.ReportDiagnostic(session, ex);
        }
    }

    // Read the next owned LD field only after checking that the earlier
    // writer can still overlap it. Keep this outside the read recovery catches.
    private TbcLaserDiscTailRead? CaptureOrderedTail(
        TbcPooledFieldOutputOwner fieldOutputOwner,
        bool hasPendingFrameStatus,
        out TbcFieldDecodeState? fieldState)
    {
        TbcLaserDiscTailRead? overlappedRead = null;
        ExactBufferedCpuTail.Scope? exactFifo = null;
        // A completed writer fault must escape before the finally can publish status.
        bool readBeforeFrameStatus =
            hasPendingFrameStatus && target.OrderedLaserDiscTailOutput!.ShouldReadWhileLaserDiscTailPending();
        try
        {
            fieldState = autoMtf is null ? null : session.TbcFieldDecoder.CaptureState();
            if (readBeforeFrameStatus
                || (!hasPendingFrameStatus && target.OrderedLaserDiscTailOutput?.ShouldReadWhileLaserDiscTailPending() == true))
            {
                using var exactScope = exactFifo = readBeforeFrameStatus && laserDiscProgress!.PendingExactBufferedCpuTail
                    ? ExactBufferedCpuTail.Open(target.OrderedLaserDiscTailOutput!.ShouldReadWhileLaserDiscTailPending,
                        FlushPendingLaserDiscFrameStatus, cancellationToken)
                    : null;
                overlappedRead = TbcLaserDiscTailRead.Capture(
                    readWithContext,
                    session, input, begin, readLength, decodedFieldCount,
                    laserDiscSpeculativeWrittenFieldCount, readModes.OverlapLaserDiscRenderDropout);
                fieldOutputOwner.Replace(overlappedRead.Field);
                if (!hasPendingFrameStatus)
                {
                    // Keep a previous writer fault outside the read exception handlers.
                    target.OrderedLaserDiscTailOutput!.WaitForLaserDiscTail();
                }
            }
        }
        finally
        {
            if (hasPendingFrameStatus)
            {
                // An earlier writer/status failure can have crossed the nested read wrapper.
                exactFifo?.PriorFailure?.Throw();
                // Commit and report the prior field before the next read is accepted.
                FlushPendingLaserDiscFrameStatus();
            }
        }

        if (hasPendingFrameStatus)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return overlappedRead;
    }

    private void FlushFailedReadDiagnostics(DeferredFieldDiagnostics? diagnostic)
    {
        diagnostic?.FlushFieldDiagnostics();
        pendingVhsRenderDiagnostics?.FlushRenderDiagnostics();
        diagnostic?.FlushRenderDiagnostics();
    }

    private bool RecoverRead(TbcFieldDecodeRecoveryException exception, DeferredFieldDiagnostics? deferredVhsFieldDiagnostics)
    {
        deferredVhsFieldDiagnostics?.FlushFieldDiagnostics();
        deferredVhsFieldDiagnostics?.FlushRenderDiagnostics();
        TbcFieldReadRecovery recovery = TbcFieldReadRecovery.ReportFailure(
            session, exception, decodedFieldCount, writePlanner.WrittenFieldCount);
        pendingVhsRenderDiagnostics?.FlushRenderDiagnostics();
        pendingVhsRenderDiagnostics = null;
        progress.FlushPendingTapeOutput();
        if (session.Spec.Name == "cvbs")
        {
            if (pendingCvbsField is not null)
            {
                CompleteField(TbcCvbsFieldPrefetch.FinalizeRender(
                    session,
                    pendingCvbsField.Value.Field,
                    session.TbcFieldDecoder.CurrentCvbsOutputConverter),
                    pendingCvbsField.Value.DecodedIndex);
                pendingCvbsField = null;
                progress.Checkpoint(writePlanner.WrittenFieldCount);
            }

            session.TbcFieldDecoder.DiscardCvbsPreviousFieldContextAfterRecovery();
        }
        else if (session.Spec.Name == "ld")
        {
            session.TbcFieldDecoder.DiscardLaserDiscPreviousFieldContextAfterRecovery();
            laserDiscSpeculativeWrittenFieldCount = writePlanner.WrittenFieldCount;
            ApplyDeferredLaserDiscMtf();
        }

        if (recovery.ShouldStop)
        {
            return false;
        }

        begin = recovery.NextStartSample(session, begin);
        return true;
    }

    private void FlushPendingLaserDiscFrameStatus()
        => laserDiscProgress!.FlushPendingFrameStatus(autoMtf!);

    private void ApplyDeferredLaserDiscMtf()
    {
        if (!deferredLaserDiscMtf.HasValue)
        {
            return;
        }

        TbcSequenceNavigation.ApplyLaserDiscMtf(
            session,
            deferredLaserDiscMtf.Value,
            // v0.4.0 changes the target for newly decoded blocks but keeps
            // already completed DemodCache blocks until a retry flushes them.
            invalidateCachedBlocks: false);
        deferredLaserDiscMtf = null;
    }

    private TbcFieldOrderDecision? CompleteField(TbcDecodedField completedField, int decodedIndex)
    {
        fields?.Add(completedField);
        int fieldsWrittenBeforeAdd = writePlanner.WrittenFieldCount;
        IReadOnlyList<(TbcDecodedField Field, TbcFieldOrderDecision Decision)> writes =
            writePlanner.Add(completedField);
        bool acceptedLaserDiscFrameState = session.Spec.Name == "ld"
            && writes.Any(write => ReferenceEquals(write.Field, completedField)
                && !write.Decision.IsDuplicateField);
        if (writes.Count > 0)
        {
            if (session.Spec.Name == "ld" && acceptedLaserDiscFrameState)
            {
                session.TbcFieldDecoder.CommitLaserDiscAnalogAudioWrite(
                    completedField,
                    fieldsWrittenBeforeAdd);
            }

            if (target.WriteFields is { } writeFields)
            {
                writeFields(writes);
                if (target.OrderedLaserDiscTailOutput is null)
                {
                    session.RuntimeReporter?.FieldsWritten(writes.Count);
                }
            }
        }

        bool isFirstField = completedField.DetectedFirstField ?? ((decodedIndex & 1) == 0);
        if (acceptedLaserDiscFrameState)
        {
            bool mayDeferFrameStatus = !isFirstField
                && (readModes.AllowSecondFieldTailRead || readModes.AllowExactBufferedCpuTail)
                && writes.Count == 1 && writes[0].Decision.DecodeFaults == 0
                && HasFieldBudget;
            laserDiscProgress!.AcceptField(
                completedField, isFirstField, mayDeferFrameStatus,
                fieldsWrittenBeforeAdd, writePlanner.WrittenFieldCount, autoMtf!);
        }
        else if (session.Spec.Name == "cvbs" && !isFirstField && writes.Count == 1)
        {
            int rawFrame = checked((int)Math.Floor(
                TbcSequenceWritePlanner.ComputeFieldDiskLocation(session, completedField) / 2.0));
            DecodeSessionLogWriter.Status(
                session,
                $"File Frame {rawFrame}: CAV Pulldown/Telecine Frame");
        }

        return writePlanner.LastDecision;
    }

}
