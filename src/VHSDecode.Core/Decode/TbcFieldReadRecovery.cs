namespace VHSDecode.Core.Decode;

// A failed sequence read can end the sequence, retry at the suggested offset,
// or skip one field. Apply the decision after outstanding output has been flushed.
internal readonly struct TbcFieldReadRecovery
{
    private readonly bool _skipOneField;
    private readonly long _suggestedOffset;

    private TbcFieldReadRecovery(bool shouldStop, bool skipOneField, long suggestedOffset)
    {
        ShouldStop = shouldStop;
        _skipOneField = skipOneField;
        _suggestedOffset = suggestedOffset;
    }

    internal bool ShouldStop { get; }

    internal static TbcFieldReadRecovery ReportFailure(
        DecodeSession session, TbcFieldDecodeRecoveryException failure, int decodedFields, int writtenFields)
    {
        bool lostDirectVideoSync = session.Spec.Name is "cvbs" or "ld"
            && failure.Kind == TbcFieldDecodeRecoveryKind.NoSyncPulses;
        bool skipOneField = lostDirectVideoSync
            && (writtenFields > 0 || (session.Spec.Name == "cvbs" && session.TbcRenderer.UseCvbsReceiver));
        ReportDiagnostic(session, failure, skipOneField);
        bool shouldStop = failure.StopAfterDecodedFields && decodedFields > 0 && !lostDirectVideoSync;
        return new TbcFieldReadRecovery(shouldStop, skipOneField, failure.SuggestedOffsetSamples);
    }

    internal long NextStartSample(DecodeSession session, long current)
    {
        long offset = _skipOneField ? DirectVideoNoSyncAfterOutputOffsetSamples(session) : _suggestedOffset;
        return Math.Max(0L, checked(current + offset));
    }

    internal static long DirectVideoNoSyncAfterOutputOffsetSamples(DecodeSession session)
    {
        double linePeriodUs = session.Parameters.SysParams.GetProperty("line_period").GetDouble();
        double nominalLineLength = linePeriodUs * (session.DecodeSampleRateHz / 1_000_000.0);
        return checked((long)(nominalLineLength * 200.0));
    }

    internal static void ReportDiagnostic(
        DecodeSession session,
        TbcFieldDecodeRecoveryException exception,
        bool shortDirectVideoRetry = false)
    {
        string? message = (session.Spec.Name, exception.Kind) switch
        {
            ("vhs", TbcFieldDecodeRecoveryKind.NoSyncPulses) =>
                "Unable to find any sync pulses, jumping 100 ms",
            ("vhs" or "cvbs" or "ld", TbcFieldDecodeRecoveryKind.NoFirstHSync) =>
                "Unable to determine start of field - dropping field",
            ("cvbs" or "ld", TbcFieldDecodeRecoveryKind.NoSyncPulses) when shortDirectVideoRetry =>
                "Unable to find any sync pulses, skipping one field",
            ("cvbs" or "ld", TbcFieldDecodeRecoveryKind.NoSyncPulses) =>
                "Unable to find any sync pulses, skipping one second",
            ("cvbs", TbcFieldDecodeRecoveryKind.InsufficientData) =>
                "Missing data at the end of field, possibly dropped samples skipping a little.",
            _ => null
        };
        if (message is not null)
        {
            DecodeSessionLogWriter.Append(session, "ERROR", message);
        }
    }
}
