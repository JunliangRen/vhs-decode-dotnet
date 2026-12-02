using VHSDecode.Core.Rf;

namespace VHSDecode.Core.Decode;

// VBI/status for an accepted pair is committed behind that pair's payload.
internal sealed class TbcLaserDiscFrameProgress(
    DecodeSession session,
    TbcFieldOutputSession? orderedTailOutput,
    bool allowSecondFieldTailRead,
    bool allowExactBufferedCpuTail,
    CancellationToken cancellationToken)
{
    private TbcDecodedField? firstLaserDiscField;
    private bool laserDiscLeadIn;
    private bool laserDiscLeadOut;
    private (TbcDecodedField Field, int PriorFields, LaserDiscVbiInterpretation Vbi)? pendingLaserDiscFrameStatus;
    private bool pendingExactBufferedCpuTail;

    internal bool LeadOut => laserDiscLeadOut;
    internal bool HasPendingFrameStatus => pendingLaserDiscFrameStatus.HasValue;
    internal bool PendingExactBufferedCpuTail => pendingExactBufferedCpuTail;

    internal void AcceptField(
        TbcDecodedField completedField,
        bool isFirstField,
        bool hasSingleUnfaultedWrite,
        bool hasAnotherField,
        int fieldsWrittenBeforeAdd,
        int plannedFieldCount,
        LaserDiscAutoMtfController autoMtf)
    {
        if (isFirstField)
        {
            firstLaserDiscField = completedField;
        }
        else if (firstLaserDiscField is not null)
        {
            if ((allowSecondFieldTailRead || allowExactBufferedCpuTail)
                && hasSingleUnfaultedWrite
                && !cancellationToken.IsCancellationRequested && !laserDiscLeadOut
                && !TbcOutputMetadataWriter.ShouldWriteRecoverySnapshot(plannedFieldCount)
                && hasAnotherField
                && (allowExactBufferedCpuTail
                    ? StaleRawFlacFallbackSampleLoader.GetMappedFallback(session.Loader)?.HasExactFifoWithoutWait() == true
                    : StaleRawFlacFallbackSampleLoader.GetMappedFallback(session.Loader)?.ActiveMappedReadAhead is not null))
            {
                // Interpret owned VBI values without changing frame or MTF state.
                LaserDiscVbiInterpretation interpretation =
                    InterpretLaserDiscFrame(firstLaserDiscField, completedField);
                if (!interpretation.LeadOut)
                {
                    pendingLaserDiscFrameStatus = (completedField, fieldsWrittenBeforeAdd, interpretation);
                    pendingExactBufferedCpuTail = allowExactBufferedCpuTail;
                    return;
                }
            }

            // Keep frame completion behind its own payload commit.
            orderedTailOutput?.WaitForLaserDiscTail();
            int rawFrame = TbcSequenceOutputProgress.ComputePositionFrame(session, completedField);
            PublishLaserDiscFrameStatus(
                fieldsWrittenBeforeAdd, rawFrame, InterpretLaserDiscFrame(firstLaserDiscField, completedField));
        }

        autoMtf.ObserveAcceptedField(completedField, session.System);
    }

    private LaserDiscVbiInterpretation InterpretLaserDiscFrame(TbcDecodedField first, TbcDecodedField second)
    {
        int framesPerSecond = string.Equals(
            session.System,
            "PAL",
            StringComparison.OrdinalIgnoreCase) ? 25 : 30;
        return LaserDiscVbiInterpreter.Interpret(
            (first.VbiData ?? []).Concat(second.VbiData ?? []),
            framesPerSecond);
    }

    private void PublishLaserDiscFrameStatus(
        int priorFields, int rawFrame, LaserDiscVbiInterpretation interpretation)
    {
        laserDiscLeadIn |= interpretation.LeadIn;
        laserDiscLeadOut |= interpretation.LeadOut;
        DecodeSessionLogWriter.Status(
            session,
            TbcFieldSequenceDecodeEngine.FormatLaserDiscFrameStatus(
                priorFields,
                session.RunBounds.RequestedFieldCount / 2,
                rawFrame,
                interpretation,
                laserDiscLeadIn,
                laserDiscLeadOut));
    }

    internal void FlushPendingFrameStatus(LaserDiscAutoMtfController autoMtf)
    {
        if (pendingLaserDiscFrameStatus is not { } pending)
        {
            return;
        }

        pendingLaserDiscFrameStatus = null;
        pendingExactBufferedCpuTail = false;
        orderedTailOutput!.WaitForLaserDiscTail();
        int rawFrame = TbcSequenceOutputProgress.ComputePositionFrame(session, pending.Field);
        PublishLaserDiscFrameStatus(pending.PriorFields, rawFrame, pending.Vbi);
        autoMtf.ObserveAcceptedField(pending.Field, session.System);
    }
}
