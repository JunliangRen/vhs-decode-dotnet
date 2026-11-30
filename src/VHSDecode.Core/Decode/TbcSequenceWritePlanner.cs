namespace VHSDecode.Core.Decode;

internal sealed class TbcSequenceWritePlanner : IDisposable
{
    private readonly DecodeSession _session;
    // Only emitted fields advance the history used for drop and duplicate decisions.
    private readonly List<(TbcDecodedField Field, TbcFieldOrderDecision Decision)> _history = [];
    private readonly Dictionary<bool, (TbcDecodedField Field, TbcFieldOrderDecision Decision)> _lastValid = [];
    private readonly bool _deferTapeDiagnostics;
    private readonly List<(string Level, string Message)> _lastDiagnostics = [];
    private bool _duplicatePreviousField = true;
    private bool _disposed;
    private int _writtenFieldCount;

    internal TbcSequenceWritePlanner(
        DecodeSession session,
        bool deferTapeDiagnostics = false)
    {
        _session = session;
        _deferTapeDiagnostics = deferTapeDiagnostics;
    }

    public TbcFieldOrderDecision? LastDecision { get; private set; }

    public IReadOnlyList<(string Level, string Message)> LastDiagnostics
        => _lastDiagnostics;

    public int WrittenFieldCount => _writtenFieldCount;

    public IReadOnlyList<(TbcDecodedField Field, TbcFieldOrderDecision Decision)> Add(TbcDecodedField field)
    {
        LastDecision = null;
        _lastDiagnostics.Clear();
        var emitted = new List<(TbcDecodedField Field, TbcFieldOrderDecision Decision)>(2);
        if (_session.Spec.Name is "ld" or "cvbs")
        {
            AddLaserDiscStyleField(field, emitted);
        }
        else
        {
            AddTapeField(field, emitted);
        }

        return emitted;
    }

    private void AddTapeField(
        TbcDecodedField field,
        List<(TbcDecodedField Field, TbcFieldOrderDecision Decision)> emitted)
    {
        bool detectedFirstField = field.DetectedFirstField
            ?? (_writtenFieldCount == 0 || !_history[^1].Decision.IsFirstField);
        if (_writtenFieldCount == 0 && !detectedFirstField)
        {
            return;
        }

        int seqNo = _writtenFieldCount + 1;
        bool isFirstField = detectedFirstField;
        bool isDuplicateField = false;
        bool writeField = true;
        int syncConfidence = 100;
        int decodeFaults = 0;

        if (_writtenFieldCount > 0 && _history[^1].Decision.IsFirstField == isFirstField)
        {
            double distance = ComputeFieldDiskLocation(_session, field)
                - ComputeFieldDiskLocation(_session, _history[^1].Field);
            bool progressive = _session.FieldOrderOptions.AllowProgressiveFlip
                && _history[^1].Decision.DetectedFirstField == detectedFirstField
                && _writtenFieldCount > 1
                && _history[^2].Decision.DetectedFirstField == _history[^1].Decision.DetectedFirstField
                && distance >= 0.9
                && distance <= 1.1;
            if (progressive)
            {
                LogTapeDiagnostic(
                    "ERROR",
                    "Detected progressive video content..., manually flipping the field order to compensate");
                decodeFaults |= 1;
                syncConfidence = 10;
                isFirstField = !_history[^1].Decision.IsFirstField;
            }
            else
            {
                switch (_session.FieldOrderOptions.Action)
                {
                    case TbcFieldOrderAction.Duplicate:
                        _duplicatePreviousField = true;
                        break;
                    case TbcFieldOrderAction.Drop:
                        _duplicatePreviousField = false;
                        break;
                    case TbcFieldOrderAction.Detect:
                        _duplicatePreviousField = distance > 1.1
                            ? true
                            : distance < 0.9
                                ? false
                                : !_duplicatePreviousField;
                        break;
                }

                decodeFaults |= 4;
                syncConfidence = 0;
                if (_session.FieldOrderOptions.Action == TbcFieldOrderAction.None)
                {
                    if (_session.Parameters.TapeFormat != "TYPEC")
                    {
                        LogTapeDiagnostic(
                            "ERROR",
                            "Possibly skipped field (Two fields with same isFirstField in a row), manually flipping the field order to compensate");
                    }

                    isFirstField = !_history[^1].Decision.IsFirstField;
                }
                else if (_duplicatePreviousField)
                {
                    LogTapeDiagnostic(
                        "ERROR",
                        "Possibly skipped field (Two fields with same isFirstField in a row), duplicating the last field to compensate...");
                    isDuplicateField = true;
                }
                else
                {
                    LogTapeDiagnostic(
                        "ERROR",
                        "Possibly skipped field (Two fields with same isFirstField in a row), dropping the last field to compensate...");
                    writeField = false;
                }
            }
        }

        TbcFieldOrderDecision decision = new(
            seqNo,
            isFirstField,
            detectedFirstField,
            isDuplicateField,
            writeField,
            syncConfidence,
            decodeFaults);
        LastDecision = decision;
        var current = (Field: field, Decision: decision);
        if (writeField)
        {
            ReplaceLastValid(detectedFirstField, current);
        }

        if (isDuplicateField)
        {
            if (_lastValid.TryGetValue(!detectedFirstField, out var opposite)
                && _lastValid.TryGetValue(detectedFirstField, out var duplicateCurrent))
            {
                Emit(opposite, emitted);
                Emit(duplicateCurrent, emitted);
            }

            return;
        }

        if (writeField)
        {
            Emit(current, emitted);
        }
    }

    private void LogTapeDiagnostic(string level, string message)
    {
        if (_deferTapeDiagnostics)
        {
            _lastDiagnostics.Add((level, message));
            return;
        }

        DecodeSessionLogWriter.Append(_session, level, message);
    }

    private void AddLaserDiscStyleField(
        TbcDecodedField field,
        List<(TbcDecodedField Field, TbcFieldOrderDecision Decision)> emitted)
    {
        bool detectedFirstField = field.DetectedFirstField
            ?? (_writtenFieldCount == 0 || !_history[^1].Decision.IsFirstField);
        if (_writtenFieldCount == 0 && !detectedFirstField)
        {
            return;
        }

        bool isFirstField = detectedFirstField;
        bool isDuplicateField = false;
        int syncConfidence = 100;
        int decodeFaults = 0;
        int? previousMismatchedPhase = null;
        if (_writtenFieldCount > 0)
        {
            (TbcDecodedField Field, TbcFieldOrderDecision Decision) previous = _history[^1];
            if (field.FieldPhaseId.HasValue
                && previous.Field.FieldPhaseId.HasValue
                && !IsExpectedLaserDiscFieldPhase(
                    previous.Field.FieldPhaseId.Value,
                    field.FieldPhaseId.Value,
                    LaserDiscFieldPhaseCount(_session)))
            {
                decodeFaults |= 2;
                previousMismatchedPhase = previous.Field.FieldPhaseId.Value;
            }

            if (previous.Decision.IsFirstField == isFirstField)
            {
                double distance = ComputeFieldDiskLocation(_session, field)
                    - ComputeFieldDiskLocation(_session, previous.Field);
                if (distance >= 0.95 && distance <= 1.05)
                {
                    decodeFaults |= 1;
                    syncConfidence = 10;
                    isFirstField = !previous.Decision.IsFirstField;
                }
                else
                {
                    decodeFaults |= 4;
                    syncConfidence = 0;
                    isDuplicateField = true;
                }
            }
        }

        TbcFieldOrderDecision decision = new(
            SeqNo: _writtenFieldCount + 1,
            isFirstField,
            detectedFirstField,
            isDuplicateField,
            WriteField: true,
            syncConfidence,
            decodeFaults);
        LastDecision = decision;
        var current = (Field: field, Decision: decision);
        ReplaceLastValid(detectedFirstField, current);

        if (isDuplicateField)
        {
            if (previousMismatchedPhase.HasValue && field.FieldPhaseId.HasValue)
            {
                DecodeSessionLogWriter.Append(
                    _session,
                    "WARNING",
                    $"At field #{decision.SeqNo - 1}, Field phaseID sequence mismatch ({previousMismatchedPhase.Value}->{field.FieldPhaseId.Value}) (player may be paused)");
            }

            DecodeSessionLogWriter.Append(_session, "ERROR", "Skipped field");
            if (_lastValid.TryGetValue(!detectedFirstField, out var opposite))
            {
                Emit(opposite, emitted);
                Emit(current, emitted);
            }

            return;
        }

        Emit(current, emitted);
    }

    private void Emit(
        (TbcDecodedField Field, TbcFieldOrderDecision Decision) write,
        List<(TbcDecodedField Field, TbcFieldOrderDecision Decision)> emitted)
    {
        emitted.Add(write);
        _writtenFieldCount++;
        write.Field.RetainOutputBuffers();
        _history.Add(write);
        if (_history.Count > 2)
        {
            _history[0].Field.ReleaseOutputBuffers();
            _history.RemoveAt(0);
        }
    }

    private void ReplaceLastValid(
        bool detectedFirstField,
        (TbcDecodedField Field, TbcFieldOrderDecision Decision) current)
    {
        current.Field.RetainOutputBuffers();
        if (_lastValid.TryGetValue(detectedFirstField, out var previous))
        {
            previous.Field.ReleaseOutputBuffers();
        }

        _lastValid[detectedFirstField] = current;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach ((TbcDecodedField field, _) in _history)
        {
            field.ReleaseOutputBuffers();
        }

        foreach ((TbcDecodedField field, _) in _lastValid.Values)
        {
            field.ReleaseOutputBuffers();
        }

        _history.Clear();
        _lastValid.Clear();
    }

    internal static double ComputeFieldDiskLocation(DecodeSession session, TbcDecodedField field)
    {
        if (field.DiskLocation.HasValue)
        {
            return field.DiskLocation.Value;
        }

        double framesPerSecond = session.Parameters.SysParams.GetProperty("FPS").GetDouble();
        if (framesPerSecond <= 0.0)
        {
            return 0.0;
        }

        double samplesPerField = ((int)(session.DecodeSampleRateHz / (framesPerSecond * 2.0))) + 1;
        return Math.Round((field.StartSample / samplesPerField) * 10.0, MidpointRounding.ToEven) / 10.0;
    }

    private static bool IsExpectedLaserDiscFieldPhase(int previous, int current, int fieldPhaseCount)
    {
        return (current == 1 && previous == fieldPhaseCount) || current == previous + 1;
    }

    private static int LaserDiscFieldPhaseCount(DecodeSession session)
    {
        return session.Parameters.SysParams.TryGetProperty("fieldPhases", out var fieldPhases)
            ? fieldPhases.GetInt32()
            : 4;
    }
}
