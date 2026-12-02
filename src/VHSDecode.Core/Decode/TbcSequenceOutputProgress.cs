namespace VHSDecode.Core.Decode;

// Tape diagnostics and checkpoints are released after the next read, in their
// upstream order. The count here is the planner's, not the async writer's.
internal sealed class TbcSequenceOutputProgress(
    DecodeSession session,
    Action? writeMetadataSnapshot,
    VhsDiskSpaceGuard vhsDiskSpaceGuard,
    CancellationToken cancellationToken)
{
    private bool haveFirstTapeField;
    private string? pendingTapeFrameStatus;
    private IReadOnlyList<(string Level, string Message)>? pendingTapeFieldOrderDiagnostics;
    private int? pendingTapeCheckpointFieldCount;

    internal void ReportVhsField(
        TbcDecodedField field,
        bool isFirstField,
        TbcFieldOrderDecision? decision,
        IReadOnlyList<(string Level, string Message)> diagnostics,
        int plannedFieldCount)
    {
        if (diagnostics.Count > 0)
        {
            pendingTapeFieldOrderDiagnostics = [.. diagnostics];
        }

        bool hasNormalFieldOrder = decision is { DecodeFaults: 0 };
        if (isFirstField)
        {
            if (hasNormalFieldOrder)
            {
                haveFirstTapeField = true;
            }

            Checkpoint(plannedFieldCount);
        }
        else if (haveFirstTapeField)
        {
            if (hasNormalFieldOrder)
            {
                int rawFrame = ComputePositionFrame(session, field);
                pendingTapeFrameStatus = $"File Frame {rawFrame}: {session.Parameters.TapeFormat} ";
            }

            pendingTapeCheckpointFieldCount = plannedFieldCount;
        }
        else
        {
            Checkpoint(plannedFieldCount);
        }
    }

    internal void Checkpoint(int fieldsWritten)
    {
        if (session.ExecutionOptions.SuppressFileOutputs)
        {
            return;
        }

        if (!TbcOutputMetadataWriter.ShouldWriteRecoverySnapshot(fieldsWritten))
        {
            return;
        }

        writeMetadataSnapshot?.Invoke();
        if (session.Spec.Name == "vhs")
        {
            vhsDiskSpaceGuard.Check(
                session.OutputBase,
                fieldsWritten,
                session.RuntimeReporter,
                cancellationToken);
        }
    }

    internal void FlushPendingTapeOutput()
    {
        if (pendingTapeFieldOrderDiagnostics is not null)
        {
            foreach ((string level, string message) in pendingTapeFieldOrderDiagnostics)
            {
                DecodeSessionLogWriter.Append(session, level, message);
            }

            pendingTapeFieldOrderDiagnostics = null;
        }

        if (pendingTapeFrameStatus is not null)
        {
            DecodeSessionLogWriter.Status(session, pendingTapeFrameStatus);
            pendingTapeFrameStatus = null;
        }

        if (pendingTapeCheckpointFieldCount.HasValue)
        {
            Checkpoint(pendingTapeCheckpointFieldCount.Value);
            pendingTapeCheckpointFieldCount = null;
        }
    }

    internal static int ComputePositionFrame(
        DecodeSession session,
        TbcDecodedField field)
    {
        if (field.DiskLocation.HasValue)
        {
            return checked((int)Math.Floor(field.DiskLocation.Value / 2.0));
        }

        return TbcFieldSequenceDecodeEngine.ComputeRawFileFrame(
            field.StartSample,
            session.DecodeSampleRateHz,
            session.Parameters.SysParams.GetProperty("FPS").GetDouble());
    }
}
