using System.Numerics;
using System.Runtime.ExceptionServices;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

public sealed record TbcFieldSequenceDecodeResult(
    bool Success,
    string Message,
    TbcOutputPaths? Paths,
    IReadOnlyList<TbcDecodedField> Fields,
    int WrittenFieldCount = 0,
    LdTestLdfWriteResult? TestLdf = null);

public readonly record struct TbcFieldStreamDecodeResult(
    int DecodedFieldCount,
    int WrittenFieldCount,
    long StartSample,
    long EndSample);

public delegate TbcDecodedField? TbcFieldSequenceReadField(
    DecodeSession session,
    Stream input,
    long begin,
    int readLength,
    int fieldNumber);

internal delegate TbcDecodedField? TbcSequenceFieldReader(
    DecodeSession session,
    Stream input,
    long begin,
    int readLength,
    int fieldNumber,
    int? writtenFieldCount = null,
    bool retainVhsChromaBurstSamples = true,
    bool overlapLaserDiscRenderDropout = false);

public sealed class TbcFieldSequenceDecodeEngine
{
    private delegate TbcDecodedField? SequenceReadField(
        DecodeSession session,
        Stream input,
        long begin,
        int readLength,
        int fieldNumber,
        bool retainVhsChromaBurstSamples,
        bool overlapLaserDiscRenderDropout);

    private const int TestLdfLookaheadSamples = 1_100_000;
    private readonly ILdTestLdfWriter _testLdfWriter;
    private readonly ILaserDiscEfmOutputWriter _efmOutputWriter;
    private readonly SequenceReadField _readField;
    private readonly bool _deferCompletionReport;
    private readonly VhsDiskSpaceGuard _vhsDiskSpaceGuard;
    private readonly CancellationToken _cancellationToken;
    private readonly bool _usesSessionReader;
    private readonly bool _overlapOwnedLaserDiscTail;
    private readonly bool _completeCudaMappedReadAhead;
    private readonly bool _overlapExactBufferedCpuTail;

    private sealed record SequenceDecodeSummary(
        IReadOnlyList<TbcDecodedField> Fields,
        int DecodedFieldCount,
        long StartSample,
        long EndSample);

    public TbcFieldSequenceDecodeEngine(
        int extraReadLines = 3,
        ILdTestLdfWriter? testLdfWriter = null,
        ILaserDiscEfmOutputWriter? efmOutputWriter = null,
        TbcFieldSequenceReadField? readField = null,
        VhsDiskSpaceGuard? vhsDiskSpaceGuard = null,
        CancellationToken cancellationToken = default)
    {
        if (extraReadLines < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(extraReadLines));
        }

        ExtraReadLines = extraReadLines;
        _testLdfWriter = testLdfWriter ?? new LdTestLdfWriter();
        _efmOutputWriter = efmOutputWriter ?? new LaserDiscEfmOutputWriter();
        _vhsDiskSpaceGuard = vhsDiskSpaceGuard ?? new VhsDiskSpaceGuard();
        _cancellationToken = cancellationToken;
        _usesSessionReader = readField is null;
        _readField = readField is null
            ? ReadFieldFromSession
            : (session, input, begin, readLength, fieldNumber, _, _) =>
                readField(session, input, begin, readLength, fieldNumber);
    }

    private TbcFieldSequenceDecodeEngine(
        RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader ownedReader,
        CancellationToken cancellationToken,
        bool deferCompletionReport,
        bool overlapLaserDiscTail,
        bool completeCudaMappedReadAhead,
        bool overlapExactBufferedCpuTail)
        : this(cancellationToken: cancellationToken)
    {
        _deferCompletionReport = deferCompletionReport;
        _overlapOwnedLaserDiscTail = overlapLaserDiscTail;
        _completeCudaMappedReadAhead = completeCudaMappedReadAhead;
        _overlapExactBufferedCpuTail = overlapExactBufferedCpuTail;
        // Preserve _usesSessionReader=true and every default writer/option.
        // Only this read closure receives the private cache-domain capability.
        _readField = (session, input, begin, length, number, _, overlapLaserDiscRenderDropout) =>
            ReadOwnedImmediateLaserDiscField(
                session, input, begin, length, number, ownedReader, overlapLaserDiscRenderDropout);
    }

    internal static TbcFieldSequenceDecodeEngine CreateForOwnedDefaultImmediateLaserDisc(
        RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader ownedReader,
        CancellationToken cancellationToken,
        bool deferCompletionReport = false,
        bool overlapLaserDiscTail = false,
        bool completeCudaMappedReadAhead = false,
        bool overlapExactBufferedCpuTail = false)
        => new(ownedReader, cancellationToken, deferCompletionReport, overlapLaserDiscTail,
            completeCudaMappedReadAhead, overlapExactBufferedCpuTail);

    public int ExtraReadLines { get; }

    internal bool EnableWorkerPrefetchForCustomReader { get; init; }

    internal bool EnableParallelPayloadWritesForCustomReader { get; init; }

    internal bool EnablePayloadWriteOverlapForCustomReader { get; init; }

    internal bool UseSessionFieldNumberingForCustomReader { get; init; }

    internal Func<string, Stream> CreateTbcOutput { get; init; } = DecodeOutputFile.Create;

    internal Func<DecodeSession, string, TbcOutputMetadataWriter.StreamingWriter> CreateMetadataWriter { get; init; }
        = static (session, path) => new TbcOutputMetadataWriter.StreamingWriter(session, path);

    public TbcFieldSequenceDecodeResult TryDecodeAndWrite(DecodeSession session, int? maxFields = null)
    {
        try
        {
            if (session.InputFile == "-")
            {
                return DecodeAndWrite(session, Console.OpenStandardInput(), maxFields);
            }

            if (!File.Exists(session.InputFile))
            {
                return Fail($"Input file was not found: {session.InputFile}");
            }

            using FileStream input = File.OpenRead(session.InputFile);
            return DecodeAndWrite(session, input, maxFields);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return Fail(ex.Message);
        }
    }

    public TbcFieldSequenceDecodeResult TryDecodeAndWrite(
        DecodeSession session,
        Stream input,
        int? maxFields = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        try
        {
            return DecodeAndWrite(session, input, maxFields);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return Fail(ex.Message);
        }
    }

    private TbcFieldSequenceDecodeResult DecodeAndWrite(
        DecodeSession session,
        Stream input,
        int? maxFields)
    {
        // Early recovery snapshots serialize the initial short requests.
        bool overlapLaserDiscTail = _overlapOwnedLaserDiscTail && input.CanSeek
            && (maxFields.HasValue ? maxFields.Value > 100 : session.RunBounds.RequestedFieldCount > 100);
        using CvbsVhdLumaRestoration? vhdRestoration = session.RestoreVhdCvbsLuma
            ? new CvbsVhdLumaRestoration(session, TbcOutputPaths.For(session).TbcPath, _cancellationToken)
            : null;
        var output = new TbcFieldOutputSession(
            session,
            _efmOutputWriter,
            CreateTbcOutput,
            CreateMetadataWriter,
            parallelPayloadWrites: (_usesSessionReader || EnableParallelPayloadWritesForCustomReader)
                && session.StreamDecoder.WorkerThreads > 1,
            overlapPayloadWrites: overlapLaserDiscTail
                || (session.Spec.Name == "vhs"
                    && session.StreamDecoder.WorkerThreads > 1
                    && (_usesSessionReader || EnablePayloadWriteOverlapForCustomReader)),
            overlapLaserDiscTail: overlapLaserDiscTail,
            vhdRestoration: vhdRestoration);
        bool outputCompleted = false;
        ExceptionDispatchInfo? primaryFailure = null;
        try
        {
            SequenceDecodeSummary summary = DecodeSequence(
                session,
                input,
                maxFields,
                retainFields: false,
                writeFields: output.Write,
                writeMetadataSnapshot: output.WriteMetadataSnapshot,
                orderedTailOutput: overlapLaserDiscTail ? output : null);
            output.DrainPendingWrites();
            bool closeMappedInputBeforeCompletion = _completeCudaMappedReadAhead || _overlapExactBufferedCpuTail;
            FfmpegPcm16SampleLoader? mappedInput = closeMappedInputBeforeCompletion
                || (_overlapOwnedLaserDiscTail && session.ExecutionOptions.DspBackend == DspBackend.IppFast)
                ? StaleRawFlacFallbackSampleLoader.GetMappedFallback(session.Loader)?.ActiveMappedReadAhead
                : null;
            if (session.Spec.Name == "cvbs")
            {
                session.RuntimeReporter?.WriteCvbsCompletion(session.TbcRenderer.CvbsAgcStatistics);
            }
            else if (!_deferCompletionReport && mappedInput is null)
            {
                session.RuntimeReporter?.WriteCompletionMessage(output.WrittenFieldCount);
            }

            LdTestLdfWriteResult? testLdf = WriteOptionalTestLdf(session, input, summary);
            TbcFieldSequenceDecodeResult result = output.Complete();
            outputCompleted = true;
            if (result.Success && vhdRestoration is not null)
            {
                string restoration = vhdRestoration.Apply(output.WrittenFieldCount);
                DecodeSessionLogWriter.Append(session, "INFO", restoration);
            }
            mappedInput?.CompleteMappedReadAhead();
            if (closeMappedInputBeforeCompletion && mappedInput is not null && result.Success)
            {
                // Report once, after the real close and before the caller's CUDA block diagnostics.
                session.RuntimeReporter?.WriteCompletionMessage(output.WrittenFieldCount);
            }

            return testLdf.HasValue
                ? result with
                {
                    Message = result.Message + "; " + testLdf.Value.Message,
                    TestLdf = testLdf
                }
                : result;
        }
        catch (Exception producerFailure)
        {
            if (overlapLaserDiscTail)
            {
                // Pending LD writes were issued before the failing producer action.
                // The ordered writer's primary fault takes precedence over that later fault.
                primaryFailure = output.StopOutputWorker()
                    ?? ExceptionDispatchInfo.Capture(producerFailure);
            }
            if (!outputCompleted)
            {
                try
                {
                    _ = output.Complete(validateOutputConsistency: false);
                }
                catch
                {
                    // Preserve the primary writer or producer fault.
                }
            }

            primaryFailure?.Throw();
            throw;
        }
        finally
        {
            try
            {
                output.Dispose();
            }
            catch when (primaryFailure is not null)
            {
                // Cleanup must preserve the earlier failure.
            }
        }
    }

    public IReadOnlyList<TbcDecodedField> DecodeFields(DecodeSession session, Stream input, int? maxFields = null)
        => DecodeSequence(
            session,
            input,
            maxFields,
            retainFields: true,
            writeFields: null,
            writeMetadataSnapshot: null).Fields;

    public TbcFieldStreamDecodeResult DecodeToSink(
        DecodeSession session,
        Stream input,
        Action<IReadOnlyList<(TbcDecodedField Field, TbcFieldOrderDecision Decision)>> fieldSink,
        int? maxFields = null)
        => DecodeToSinkCore(
            session,
            input,
            fieldSink,
            stopRequested: null,
            maxFields);

    public TbcFieldStreamDecodeResult DecodeToSink(
        DecodeSession session,
        Stream input,
        Action<IReadOnlyList<(TbcDecodedField Field, TbcFieldOrderDecision Decision)>> fieldSink,
        Func<bool> stopRequested,
        int? maxFields = null)
    {
        ArgumentNullException.ThrowIfNull(stopRequested);
        return DecodeToSinkCore(
            session,
            input,
            fieldSink,
            stopRequested,
            maxFields);
    }

    private TbcFieldStreamDecodeResult DecodeToSinkCore(
        DecodeSession session,
        Stream input,
        Action<IReadOnlyList<(TbcDecodedField Field, TbcFieldOrderDecision Decision)>> fieldSink,
        Func<bool>? stopRequested,
        int? maxFields)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(fieldSink);
        int writtenFieldCount = 0;
        SequenceDecodeSummary summary = DecodeSequence(
            session,
            input,
            maxFields,
            retainFields: false,
            writeFields: writes =>
            {
                fieldSink(writes);
                writtenFieldCount = checked(writtenFieldCount + writes.Count);
            },
            writeMetadataSnapshot: null,
            stopRequested);
        return new TbcFieldStreamDecodeResult(
            summary.DecodedFieldCount,
            writtenFieldCount,
            summary.StartSample,
            summary.EndSample);
    }

    private SequenceDecodeSummary DecodeSequence(
        DecodeSession session,
        Stream input,
        int? maxFields,
        bool retainFields,
        Action<IReadOnlyList<(TbcDecodedField Field, TbcFieldOrderDecision Decision)>>? writeFields,
        Action? writeMetadataSnapshot,
        Func<bool>? stopRequested = null,
        TbcFieldOutputSession? orderedTailOutput = null)
    {
        if (session.ExecutionOptions.DspBackend == DspBackend.CudaFast)
        {
            throw new NotSupportedException(
                "The explicit 'cuda-fast' backend must be executed by DecodeRunner's independent full-CUDA path; no managed CPU decode fallback was performed.");
        }

        bool overlapLaserDiscRenderDropout = orderedTailOutput is not null
            && session.StreamDecoder.PrefetchBlocks == 0
            && (session.TbcFieldDecoder.CanOverlapOwnedLaserDiscRenderDropout
                || session.TbcFieldDecoder.CanOverlapOwnedIppLaserDiscRenderDropout);
        // The active mapped fallback below is selected by the standard owned
        // Windows x64 IPP route.
        bool allowSecondFieldTailRead = overlapLaserDiscRenderDropout && _usesSessionReader
            && !retainFields && stopRequested is null
            && session.ExecutionOptions.DspBackend == DspBackend.IppFast;
        bool allowExactBufferedCpuTail = _overlapExactBufferedCpuTail && overlapLaserDiscRenderDropout
            && _usesSessionReader && !retainFields && stopRequested is null && maxFields is null
            && session.ExecutionOptions.DspBackend == DspBackend.Exact;
        BigInteger requestedFields = maxFields.HasValue
            ? new BigInteger(maxFields.Value)
            : session.RunBounds.RequestedFieldCount;
        if (requestedFields < BigInteger.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFields));
        }

        _cancellationToken.ThrowIfCancellationRequested();
        int readLength = DecodeReadWindowPlanner.EstimateReadSampleCount(session, ExtraReadLines);
        if (requestedFields.IsZero && !RequiresInitialSeek(session))
        {
            long zeroLengthStartSample = session.RunBounds.StartSample;
            return new SequenceDecodeSummary([], 0, zeroLengthStartSample, zeroLengthStartSample);
        }

        long begin = ResolveInitialDecodeStart(session, input, readLength);
        long startSample = begin;

        var fields = retainFields ? new List<TbcDecodedField>() : null;
        using var writePlanner = new TbcSequenceWritePlanner(session, deferTapeDiagnostics: true);
        int decodedFieldCount = 0;
        int laserDiscSpeculativeWrittenFieldCount = 0;
        TbcDecodedField? firstLaserDiscField = null;
        bool laserDiscLeadIn = false;
        bool laserDiscLeadOut = false;
        (TbcDecodedField Field, int PriorFields, LaserDiscVbiInterpretation Vbi)? pendingLaserDiscFrameStatus = null;
        bool pendingExactBufferedCpuTail = false;
        bool haveFirstTapeField = false;
        string? pendingTapeFrameStatus = null;
        IReadOnlyList<(string Level, string Message)>? pendingTapeFieldOrderDiagnostics = null;
        int? pendingTapeCheckpointFieldCount = null;
        DeferredFieldDiagnostics? pendingVhsRenderDiagnostics = null;
        (TbcDecodedField Field, int DecodedIndex)? pendingCvbsField = null;
        bool pendingCvbsEndOfInputCheckpoint = false;
        bool useCvbsWorkerPrefetch = ShouldUseCvbsWorkerPrefetch(session);
        TbcSequenceFieldReader readWithContext = ReadFieldWithContext;
        using var cvbsPrefetch = new TbcCvbsFieldPrefetch();
        bool useVhsWavefront = _usesSessionReader
            && !retainFields
            && input.CanSeek
            && session.Spec.Name == "vhs"
            && session.TbcFieldDecoder.CanUseVhsWavefront
            && session.StreamDecoder.WorkerThreads > 1;
        using var vhsWavefront = new TbcVhsFieldLookahead();
        LaserDiscAutoMtfController? autoMtf = session.Spec.Name == "ld"
            ? new LaserDiscAutoMtfController()
            : null;
        double? deferredLaserDiscMtf = null;

        void ApplyDeferredLaserDiscMtf()
        {
            if (!deferredLaserDiscMtf.HasValue)
            {
                return;
            }

            ApplyLaserDiscMtf(
                session,
                deferredLaserDiscMtf.Value,
                // v0.4.0 changes the target for newly decoded blocks but keeps
                // already completed DemodCache blocks until a retry flushes them.
                invalidateCachedBlocks: false);
            deferredLaserDiscMtf = null;
        }

        void CheckpointOutput(int fieldsWritten)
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
                _vhsDiskSpaceGuard.Check(
                    session.OutputBase,
                    fieldsWritten,
                    session.RuntimeReporter,
                    _cancellationToken);
            }
        }

        void FlushPendingTapeOutput()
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
                CheckpointOutput(pendingTapeCheckpointFieldCount.Value);
                pendingTapeCheckpointFieldCount = null;
            }
        }

        LaserDiscVbiInterpretation InterpretLaserDiscFrame(TbcDecodedField first, TbcDecodedField second)
        {
            int framesPerSecond = string.Equals(
                session.System,
                "PAL",
                StringComparison.OrdinalIgnoreCase) ? 25 : 30;
            return LaserDiscVbiInterpreter.Interpret(
                (first.VbiData ?? []).Concat(second.VbiData ?? []),
                framesPerSecond);
        }

        void PublishLaserDiscFrameStatus(
            int priorFields, int rawFrame, LaserDiscVbiInterpretation interpretation)
        {
            laserDiscLeadIn |= interpretation.LeadIn;
            laserDiscLeadOut |= interpretation.LeadOut;
            DecodeSessionLogWriter.Status(
                session,
                FormatLaserDiscFrameStatus(
                    priorFields,
                    session.RunBounds.RequestedFieldCount / 2,
                    rawFrame,
                    interpretation,
                    laserDiscLeadIn,
                    laserDiscLeadOut));
        }

        void FlushPendingLaserDiscFrameStatus()
        {
            if (pendingLaserDiscFrameStatus is not { } pending)
            {
                return;
            }

            pendingLaserDiscFrameStatus = null;
            pendingExactBufferedCpuTail = false;
            orderedTailOutput!.WaitForLaserDiscTail();
            int rawFrame = ComputeLaserDiscRawFileFrame(session, pending.Field);
            PublishLaserDiscFrameStatus(pending.PriorFields, rawFrame, pending.Vbi);
            autoMtf?.ObserveAcceptedField(pending.Field, session.System);
        }

        TbcFieldOrderDecision? CompleteField(TbcDecodedField completedField, int decodedIndex)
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

                if (writeFields is not null)
                {
                    writeFields(writes);
                    if (orderedTailOutput is null)
                    {
                        session.RuntimeReporter?.FieldsWritten(writes.Count);
                    }
                }
            }

            bool isFirstField = completedField.DetectedFirstField ?? ((decodedIndex & 1) == 0);
            if (acceptedLaserDiscFrameState)
            {
                if (isFirstField)
                {
                    firstLaserDiscField = completedField;
                }
                else if (firstLaserDiscField is not null)
                {
                    if ((allowSecondFieldTailRead || allowExactBufferedCpuTail)
                        && writes.Count == 1 && writes[0].Decision.DecodeFaults == 0
                        && !_cancellationToken.IsCancellationRequested && !laserDiscLeadOut
                        && !TbcOutputMetadataWriter.ShouldWriteRecoverySnapshot(writePlanner.WrittenFieldCount)
                        && (maxFields.HasValue ? decodedFieldCount < requestedFields
                            : writePlanner.WrittenFieldCount < requestedFields)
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
                            return writePlanner.LastDecision;
                        }
                    }

                    // Keep frame completion behind its own payload commit.
                    orderedTailOutput?.WaitForLaserDiscTail();
                    int rawFrame = ComputeLaserDiscRawFileFrame(session, completedField);
                    PublishLaserDiscFrameStatus(
                        fieldsWrittenBeforeAdd, rawFrame, InterpretLaserDiscFrame(firstLaserDiscField, completedField));
                }

                autoMtf?.ObserveAcceptedField(completedField, session.System);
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

        while (maxFields.HasValue
            ? decodedFieldCount < requestedFields
            : writePlanner.WrittenFieldCount < requestedFields)
        {
            bool hasPendingFrameStatus = pendingLaserDiscFrameStatus.HasValue;
            if (_cancellationToken.IsCancellationRequested)
            {
                if (hasPendingFrameStatus)
                {
                    FlushPendingLaserDiscFrameStatus();
                }

                _cancellationToken.ThrowIfCancellationRequested();
            }

            using var fieldOutputOwner = new TbcPooledFieldOutputOwner();
            TbcDecodedField? field;
            DeferredFieldDiagnostics? deferredVhsFieldDiagnostics = null;
            long? vhsSpeculativeNextBegin = null;
            TbcFieldDecodeState? fieldState;
            TbcLaserDiscTailRead? overlappedRead = null;
            ExactBufferedCpuTail.Scope? exactFifo = null;
            // A completed writer fault must escape before the finally can publish status.
            bool readBeforeFrameStatus =
                hasPendingFrameStatus && orderedTailOutput!.ShouldReadWhileLaserDiscTailPending();
            try
            {
                fieldState = autoMtf is null ? null : session.TbcFieldDecoder.CaptureState();
                if (readBeforeFrameStatus
                    || (!hasPendingFrameStatus && orderedTailOutput?.ShouldReadWhileLaserDiscTailPending() == true))
                {
                    using var exactScope = exactFifo = readBeforeFrameStatus && pendingExactBufferedCpuTail
                        ? ExactBufferedCpuTail.Open(orderedTailOutput!.ShouldReadWhileLaserDiscTailPending,
                            FlushPendingLaserDiscFrameStatus, _cancellationToken)
                        : null;
                    overlappedRead = TbcLaserDiscTailRead.Capture(
                        readWithContext,
                        session, input, begin, readLength, decodedFieldCount,
                        laserDiscSpeculativeWrittenFieldCount, overlapLaserDiscRenderDropout);
                    fieldOutputOwner.Replace(overlappedRead.Field);
                    if (!hasPendingFrameStatus)
                    {
                        // Keep a previous writer fault outside the read exception handlers.
                        orderedTailOutput!.WaitForLaserDiscTail();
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
                _cancellationToken.ThrowIfCancellationRequested();
            }

            try
            {
                Task<TbcDecodedField?>? prefetchedField = cvbsPrefetch.Take();
                int initialReadWrittenFieldCount = session.Spec.Name == "ld"
                    ? laserDiscSpeculativeWrittenFieldCount
                    : writePlanner.WrittenFieldCount;
                if (overlappedRead is not null)
                {
                    field = overlappedRead.Complete();
                }
                else if (useVhsWavefront)
                {
                    using TbcVhsFieldLookahead.ReadSlot currentVhsSlot = vhsWavefront.Take()
                        ?? TbcVhsFieldLookahead.BeginRead(
                            session,
                            input,
                            begin,
                            readLength,
                            decodedFieldCount, _cancellationToken);
                    if (currentVhsSlot.RequestedBegin != begin)
                    {
                        throw new InvalidOperationException(
                            "VHS wavefront field did not match the expected input position.");
                    }

                    deferredVhsFieldDiagnostics = currentVhsSlot.Diagnostics;
                    bool mayStartNextVhsField = !maxFields.HasValue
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
                            fieldNumber: decodedFieldCount + 1, _cancellationToken));
                        vhsSpeculativeNextBegin = estimatedNextBegin;
                    }

                    _cancellationToken.ThrowIfCancellationRequested();
                    field = fieldOutputOwner.Replace(currentVhsSlot.Complete());
                }
                else if (prefetchedField is null)
                {
                    field = fieldOutputOwner.Replace(ReadFieldWithDeferredVhsFieldDiagnostics(
                        session,
                        input,
                        begin,
                        readLength,
                        decodedFieldCount,
                        initialReadWrittenFieldCount,
                        retainVhsChromaBurstSamples: retainFields,
                        out deferredVhsFieldDiagnostics,
                        overlapLaserDiscRenderDropout));
                }
                else
                {
                    field = fieldOutputOwner.Replace(TbcFieldWorkerCompletion.Await(prefetchedField));
                }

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
                            ApplyLaserDiscMtf(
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
                        field = fieldOutputOwner.Replace(ReadFieldWithContext(
                            session,
                            input,
                            begin,
                            readLength,
                            decodedFieldCount,
                            writePlanner.WrittenFieldCount,
                            overlapLaserDiscRenderDropout: overlapLaserDiscRenderDropout));
                        laserDiscSpeculativeWrittenFieldCount = writePlanner.WrittenFieldCount;
                    }
                }

                _cancellationToken.ThrowIfCancellationRequested();
            }
            catch (TbcFieldDecodeRecoveryException ex)
            {
                deferredVhsFieldDiagnostics?.FlushFieldDiagnostics();
                deferredVhsFieldDiagnostics?.FlushRenderDiagnostics();
                TbcFieldReadRecovery recovery = TbcFieldReadRecovery.ReportFailure(
                    session, ex, decodedFieldCount, writePlanner.WrittenFieldCount);
                pendingVhsRenderDiagnostics?.FlushRenderDiagnostics();
                pendingVhsRenderDiagnostics = null;
                FlushPendingTapeOutput();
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
                        CheckpointOutput(writePlanner.WrittenFieldCount);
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
                    break;
                }

                begin = recovery.NextStartSample(session, begin);
                continue;
            }
            catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
            {
                deferredVhsFieldDiagnostics?.FlushFieldDiagnostics();
                pendingVhsRenderDiagnostics?.FlushRenderDiagnostics();
                deferredVhsFieldDiagnostics?.FlushRenderDiagnostics();
                throw;
            }
            catch (DecodeFieldReadException)
            {
                deferredVhsFieldDiagnostics?.FlushFieldDiagnostics();
                pendingVhsRenderDiagnostics?.FlushRenderDiagnostics();
                deferredVhsFieldDiagnostics?.FlushRenderDiagnostics();
                throw;
            }
            catch (Exception ex)
            {
                deferredVhsFieldDiagnostics?.FlushFieldDiagnostics();
                pendingVhsRenderDiagnostics?.FlushRenderDiagnostics();
                deferredVhsFieldDiagnostics?.FlushRenderDiagnostics();
                throw new DecodeFieldReadException(begin, ex);
            }

            deferredVhsFieldDiagnostics?.FlushFieldDiagnostics();
            pendingVhsRenderDiagnostics?.FlushRenderDiagnostics();
            pendingVhsRenderDiagnostics = null;
            FlushPendingTapeOutput();

            if (field is null)
            {
                deferredVhsFieldDiagnostics?.FlushRenderDiagnostics();
                if (session.Spec.Name == "cvbs")
                {
                    pendingCvbsEndOfInputCheckpoint = true;
                }
                else
                {
                    CheckpointOutput(writePlanner.WrittenFieldCount);
                }

                break;
            }

            pendingVhsRenderDiagnostics = deferredVhsFieldDiagnostics;

            if (ShouldWarnDirectVideoPlayerSkip(session, field))
            {
                DecodeSessionLogWriter.Append(
                    session,
                    "WARNING",
                    "WARNING: Possible player skip detected - check output");
            }

            decodedFieldCount++;
            long nextBegin = EstimateNextFieldStart(session, field);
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

            bool mayPrefetchNextField = !maxFields.HasValue || decodedFieldCount < requestedFields;
            if (useCvbsWorkerPrefetch && mayPrefetchNextField)
            {
                cvbsPrefetch.Start(
                    readWithContext,
                    _cancellationToken,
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
                CheckpointOutput(writePlanner.WrittenFieldCount);
            }

            bool completedCurrentField = false;
            TbcFieldOrderDecision? currentFieldOrderDecision = null;
            if (field.DeferredRenderSource is not null)
            {
                if (useCvbsWorkerPrefetch)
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
                if (writePlanner.LastDiagnostics.Count > 0)
                {
                    pendingTapeFieldOrderDiagnostics = [.. writePlanner.LastDiagnostics];
                }

                bool hasNormalFieldOrder = currentFieldOrderDecision is { DecodeFaults: 0 };
                if (isFirstField)
                {
                    if (hasNormalFieldOrder)
                    {
                        haveFirstTapeField = true;
                    }

                    CheckpointOutput(writePlanner.WrittenFieldCount);
                }
                else if (haveFirstTapeField)
                {
                    if (hasNormalFieldOrder)
                    {
                        int rawFrame = ComputeTapeRawFileFrame(session, field);
                        pendingTapeFrameStatus = $"File Frame {rawFrame}: {session.Parameters.TapeFormat} ";
                    }

                    pendingTapeCheckpointFieldCount = writePlanner.WrittenFieldCount;
                }
                else
                {
                    CheckpointOutput(writePlanner.WrittenFieldCount);
                }
            }
            else if (completedCurrentField)
            {
                CheckpointOutput(writePlanner.WrittenFieldCount);
            }

            if (stopRequested?.Invoke() == true)
            {
                begin = nextBegin;
                break;
            }

            if (session.Spec.Name == "ld"
                && !session.ExecutionOptions.IgnoreLeadOut
                && laserDiscLeadOut)
            {
                begin = nextBegin;
                break;
            }

            begin = nextBegin;
        }

        if (pendingCvbsField is not null)
        {
            bool belongsToRequestedOutput = maxFields.HasValue
                || writePlanner.WrittenFieldCount < requestedFields;
            if (belongsToRequestedOutput)
            {
                CompleteField(TbcCvbsFieldPrefetch.FinalizeRender(
                    session,
                    pendingCvbsField.Value.Field,
                    pendingCvbsField.Value.Field.OutputConverter),
                    pendingCvbsField.Value.DecodedIndex);
                CheckpointOutput(writePlanner.WrittenFieldCount);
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
            CheckpointOutput(writePlanner.WrittenFieldCount);
        }

        bool reachedRequestedTapeOutput = !maxFields.HasValue
            && session.Spec.Name == "vhs"
            && writePlanner.WrittenFieldCount >= requestedFields;
        if (reachedRequestedTapeOutput)
        {
            DeferredFieldDiagnostics? terminalLookaheadDiagnostics = null;
            using var terminalFieldOutputOwner = new TbcPooledFieldOutputOwner();
            try
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (useVhsWavefront)
                {
                    using TbcVhsFieldLookahead.ReadSlot terminalSlot = vhsWavefront.Take()
                        ?? TbcVhsFieldLookahead.BeginRead(
                            session,
                            input,
                            begin,
                            readLength,
                            decodedFieldCount, _cancellationToken);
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
                    _ = terminalFieldOutputOwner.Replace(ReadFieldWithDeferredVhsFieldDiagnostics(
                        session,
                        input,
                        begin,
                        readLength,
                        decodedFieldCount,
                        writePlanner.WrittenFieldCount,
                        retainVhsChromaBurstSamples: false,
                        out terminalLookaheadDiagnostics,
                        overlapLaserDiscRenderDropout));
                }

                terminalLookaheadDiagnostics?.FlushFieldDiagnostics();
                _cancellationToken.ThrowIfCancellationRequested();
            }
            catch (TbcFieldDecodeRecoveryException ex)
            {
                terminalLookaheadDiagnostics?.FlushFieldDiagnostics();
                TbcFieldReadRecovery.ReportDiagnostic(session, ex);
            }
        }

        pendingVhsRenderDiagnostics?.FlushRenderDiagnostics();
        FlushPendingTapeOutput();

        return new SequenceDecodeSummary(
            fields ?? [],
            decodedFieldCount,
            startSample,
            begin);
    }

    internal static string FormatLaserDiscFrameStatus(
        int fieldsWritten,
        BigInteger estimatedFrames,
        int rawFrame,
        LaserDiscVbiInterpretation interpretation,
        bool leadIn,
        bool leadOut)
    {
        int frame = (fieldsWritten / 2) + 1;
        string diskType = interpretation.IsClv ? "CLV" : "CAV";
        string prefix = $"Frame {frame}/{estimatedFrames}: File Frame {rawFrame}: {diskType} ";
        if (interpretation.IsClv
            && interpretation.IsEarlyClv
            && interpretation.ClvMinutes.HasValue)
        {
            return prefix + $"Timecode {interpretation.ClvMinutes.Value}:xx ";
        }

        if (interpretation.IsClv
            && interpretation.FrameNumber.HasValue
            && interpretation.ClvMinutes.HasValue
            && interpretation.ClvSeconds.HasValue
            && interpretation.ClvFrameNumber.HasValue)
        {
            return prefix
                + $"Timecode {interpretation.ClvMinutes.Value}:"
                + $"{interpretation.ClvSeconds.Value:00}."
                + $"{interpretation.ClvFrameNumber.Value:00} "
                + $"Frame #{interpretation.FrameNumber.Value} ";
        }

        if (interpretation.FrameNumber is > 0)
        {
            return prefix + $"Frame #{interpretation.FrameNumber.Value} ";
        }

        if (leadIn)
        {
            return prefix + "Lead In";
        }

        if (leadOut)
        {
            return prefix + "Lead Out";
        }

        return prefix + "Pulldown/Telecine Frame";
    }

    internal static bool ShouldWarnDirectVideoPlayerSkip(
        DecodeSession session,
        TbcDecodedField field)
    {
        if (session.Spec.Name is not ("cvbs" or "ld") || field.SyncConfidence >= 50)
        {
            return false;
        }

        int outputLines = session.TbcFrameSpec.OutputLineCount;
        double[] locations = field.LineLocations.Locations;
        if (locations.Length <= outputLines)
        {
            return false;
        }

        double fieldLength = (locations[outputLines] - locations[0]) / field.MeanLineLength;
        return !(fieldLength >= outputLines - 2 && fieldLength <= outputLines + 2);
    }

    private static void ApplyLaserDiscMtf(
        DecodeSession session,
        double targetMtf,
        bool invalidateCachedBlocks)
    {
        Complex[] response = DecodeFilterSetBuilder.BuildLaserDiscMtf(
            session.Parameters,
            session.FilterOptions,
            targetMtf,
            session.DecodeSampleRateHz,
            session.BlockLength);
        if (response.Length != session.Filters.RfMtf.Length
            || response.Length != session.Filters.RfMtfMagnitude.Length)
        {
            throw new InvalidOperationException("Dynamic LD MTF response length did not match the active RF filter set.");
        }

        for (int i = 0; i < response.Length; i++)
        {
            session.Filters.RfMtf[i] = response[i];
            session.Filters.RfMtfMagnitude[i] = response[i].Magnitude;
        }

        session.StreamDecoder.UpdateLaserDiscCompatibilityMtf(response);

        if (invalidateCachedBlocks)
        {
            session.StreamDecoder.InvalidateCachedBlocks();
        }
    }

    private static TbcDecodedField? ReadOwnedImmediateLaserDiscField(
        DecodeSession session,
        Stream input,
        long begin,
        int readLength,
        int fieldNumber,
        RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader ownedReader,
        bool overlapLaserDiscRenderDropout)
    {
        DecodeReadWindow window = DecodeReadWindowPlanner.Resolve(session, begin, readLength);
        TbcFieldDecodePipeline fieldDecoder = session.TbcFieldDecoder;
        if (!ownedReader.IsFor(session.StreamDecoder)
            || session.Spec.Name != "ld"
            || !fieldDecoder.CanOmitEnvelopeForImmediateLaserDiscField)
        {
            throw new InvalidOperationException("The private LD reader's immutable field capability changed.");
        }

        using RfBlockStreamDecoder.RfDecodedSpanLease? lease = ownedReader.Read(
            input,
            window.StartSample,
            window.SampleCount);
        if (lease is null)
        {
            return null;
        }

        bool overlapOwnedCpuRenderDropout = overlapLaserDiscRenderDropout
            && (fieldDecoder.CanOverlapOwnedLaserDiscRenderDropout
                || (ownedReader.CompactRfHighPass && ownedReader.CudaEfm is null && ownedReader.CudaVideo is null
                    && fieldDecoder.CanOverlapOwnedIppLaserDiscRenderDropout));
        bool overlapCudaRenderDropout = (ownedReader.CudaRfHighPassOverlapToken.HasValue
            || (ownedReader.UsesCudaEfmIppRfFft
                && session.ExecutionOptions.SeekFrame == -BigInteger.One
                && !session.ExecutionOptions.IgnoreLeadOut))
            && input.CanSeek && fieldDecoder.CanOverlapOwnedLaserDiscRenderDropout;
        if (overlapOwnedCpuRenderDropout && !overlapCudaRenderDropout
            && ownedReader.CompactRfHighPass && ownedReader.CudaEfm is null && ownedReader.CudaVideo is null
            && session.ExecutionOptions.DspBackend == DspBackend.IppFast && input.CanSeek
            && session.DecodeSampleRateHz == 40_000_000.0 && session.BlockLength == 32_768
            && session.StreamDecoder.BlockStride == 31_712 && session.StreamDecoder.PrefetchBlocks == 0
            && session.LaserDiscAudioOptions is { DecodeDigitalAudio: true, DecodeAnalogAudio: true }
            && StaleRawFlacFallbackSampleLoader.GetMappedFallback(session.Loader)?.ActiveMappedReadAhead is not null)
        {
            return fieldDecoder.DecodeOwnedIppLaserDiscWithParallelLines(lease.Span, fieldNumber);
        }

        return overlapOwnedCpuRenderDropout || overlapCudaRenderDropout
            ? fieldDecoder.DecodeOwnedLaserDiscWithRenderDropoutOverlap(lease.Span, fieldNumber)
            : fieldDecoder.Decode(lease.Span, fieldNumber: fieldNumber);
    }

    private static TbcDecodedField? ReadFieldFromSession(
        DecodeSession session,
        Stream input,
        long begin,
        int readLength,
        int fieldNumber,
        bool retainVhsChromaBurstSamples,
        bool overlapLaserDiscRenderDropout)
    {
        DecodeReadWindow window = DecodeReadWindowPlanner.Resolve(session, begin, readLength);
        if (session.Spec.Name == "vhs")
        {
            using RfBlockStreamDecoder.RfDecodedSpanLease? lease = session.StreamDecoder.ReadVhsStagedLeased(
                input,
                window.StartSample,
                window.SampleCount);
            if (lease is null)
            {
                return null;
            }

            TbcVhsFieldLookahead.ConfigureInitialPayload(session, lease.Span, begin);
            return session.TbcFieldDecoder.DecodeVhsForSequence(
                lease.Span,
                fieldNumber,
                retainVhsChromaBurstSamples,
                usePooledOutputBuffers: !retainVhsChromaBurstSamples);
        }

        if (session.Spec.Name == "ld" && !session.TbcFieldDecoder.PreservesRawMetricSources)
        {
            // LD materializes every field payload before Decode returns. Verbose
            // VITS retains raw input/video arrays and must keep owning its span.
            TbcFieldDecodePipeline fieldDecoder = session.TbcFieldDecoder;
            using RfBlockStreamDecoder.RfDecodedSpanLease? lease =
                fieldDecoder.CanOmitEnvelopeForImmediateLaserDiscField
                    ? session.StreamDecoder.ReadLeasedForImmediateLaserDiscField(
                        input,
                        window.StartSample,
                        window.SampleCount)
                    : session.StreamDecoder.ReadLeased(
                        input,
                        window.StartSample,
                        window.SampleCount);
            return lease is null
                ? null
                : fieldDecoder.Decode(lease.Span, fieldNumber: fieldNumber);
        }

        RfDecodedSpan? span = session.StreamDecoder.Read(input, window.StartSample, window.SampleCount);
        if (span is null)
        {
            return null;
        }

        return ShouldDeferCvbsOutputConversion(session)
            ? session.TbcFieldDecoder.DecodeForSequence(span, fieldNumber)
            : session.TbcFieldDecoder.Decode(span, fieldNumber: fieldNumber);
    }

    private TbcDecodedField? ReadFieldWithContext(
        DecodeSession session,
        Stream input,
        long begin,
        int readLength,
        int fieldNumber,
        int? writtenFieldCount = null,
        bool retainVhsChromaBurstSamples = true,
        bool overlapLaserDiscRenderDropout = false)
    {
        try
        {
            int effectiveFieldNumber = ResolveReadFieldNumber(
                _usesSessionReader || UseSessionFieldNumberingForCustomReader,
                session.Spec.Name,
                fieldNumber,
                writtenFieldCount);
            return _readField(
                session,
                input,
                begin,
                readLength,
                effectiveFieldNumber,
                retainVhsChromaBurstSamples,
                overlapLaserDiscRenderDropout);
        }
        catch (TbcFieldDecodeRecoveryException)
        {
            throw;
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DecodeFieldReadException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new DecodeFieldReadException(begin, ex);
        }
    }

    private TbcDecodedField? ReadFieldWithDeferredVhsFieldDiagnostics(
        DecodeSession session,
        Stream input,
        long begin,
        int readLength,
        int fieldNumber,
        int? writtenFieldCount,
        bool retainVhsChromaBurstSamples,
        out DeferredFieldDiagnostics? diagnostics,
        bool overlapLaserDiscRenderDropout)
    {
        diagnostics = null;
        Action<string, string>? diagnosticSink = session.TbcFieldDecoder.DiagnosticLogger;
        if (session.Spec.Name != "vhs" || diagnosticSink is null)
        {
            return ReadFieldWithContext(
                session,
                input,
                begin,
                readLength,
                fieldNumber,
                writtenFieldCount,
                retainVhsChromaBurstSamples,
                overlapLaserDiscRenderDropout);
        }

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
        using IDisposable rfDiagnosticScope =
            session.StreamDecoder.PushDiagnosticLogger(fieldDiagnosticLogger);
        try
        {
            return ReadFieldWithContext(
                session,
                input,
                begin,
                readLength,
                fieldNumber,
                writtenFieldCount,
                retainVhsChromaBurstSamples);
        }
        finally
        {
            session.TbcFieldDecoder.DiagnosticLogger = diagnosticSink;
        }
    }

    internal static int ResolveReadFieldNumber(
        bool usesSessionReader,
        string decoderName,
        int decodedFieldNumber,
        int? writtenFieldCount)
    {
        return usesSessionReader
            && decoderName is "cvbs" or "ld"
            && writtenFieldCount.HasValue
                ? writtenFieldCount.Value
                : decodedFieldNumber;
    }

    internal static bool ShouldDeferCvbsOutputConversion(DecodeSession session)
    {
        return session.Spec.Name == "cvbs"
            && session.TbcFieldDecoder.CanDeferCvbsOutputConversion;
    }

    private bool ShouldUseCvbsWorkerPrefetch(DecodeSession session)
    {
        return (_usesSessionReader || EnableWorkerPrefetchForCustomReader)
            && session.ExecutionOptions.RequestedThreadsInteger != BigInteger.Zero
            && ShouldDeferCvbsOutputConversion(session);
    }

    private long ResolveInitialDecodeStart(DecodeSession session, Stream input, int readLength)
    {
        if (session.Spec.Name == "cvbs" && session.ExecutionOptions.SeekFrame != -BigInteger.One)
        {
            throw new InvalidOperationException("ERROR: Seeking failed");
        }

        if (session.Spec.Name != "ld" || session.ExecutionOptions.SeekFrame == -BigInteger.One)
        {
            return session.RunBounds.StartPosition.ResolveForRead();
        }

        BigInteger targetFrame = session.ExecutionOptions.SeekFrame;
        DecodeSessionLogWriter.Append(session, "INFO", "Beginning seek");
        long nominalFieldSamples = session.TbcFieldDecoder.EstimateNominalFieldSampleCount();
        DecodeStartPosition seekStart = session.RunBounds.HasExplicitStartFrame
            ? session.RunBounds.StartFramePosition
            : DecodeStartPosition.FromInteger(targetFrame * 2 * nominalFieldSamples);
        long current = seekStart.ResolveForRead();

        ApplyLaserDiscMtf(session, 0.0, invalidateCachedBlocks: true);
        try
        {
            return ResolveLaserDiscSeekStart(
                session,
                input,
                readLength,
                targetFrame,
                nominalFieldSamples,
                current);
        }
        finally
        {
            ApplyLaserDiscMtf(session, 1.0, invalidateCachedBlocks: true);
        }
    }

    private long ResolveLaserDiscSeekStart(
        DecodeSession session,
        Stream input,
        int readLength,
        BigInteger targetFrame,
        long nominalFieldSamples,
        long current)
    {
        for (int retry = 0; retry < 3; retry++)
        {
            if (!TryReadLaserDiscFrameNumber(
                    session,
                    input,
                    readLength,
                    current,
                    out int frameNumber,
                    out long frameStart,
                    out long probeStart))
            {
                break;
            }

            current = probeStart;
            if (targetFrame == frameNumber)
            {
                DecodeSessionLogWriter.Append(session, "INFO", "Finished seek");
                session.RuntimeReporter?.WriteDirectErrorLine(
                    $"Finished seeking, starting at frame {frameNumber}");
                return frameStart;
            }

            current = ClampSamplePosition(
                current + (((targetFrame - frameNumber) * 2 - 1) * nominalFieldSamples));
        }

        throw new InvalidOperationException("ERROR: Seeking failed");
    }

    private static bool RequiresInitialSeek(DecodeSession session)
        => session.Spec.Name is "cvbs" or "ld"
            && session.ExecutionOptions.SeekFrame != -BigInteger.One;

    private static long ClampSamplePosition(BigInteger samplePosition)
    {
        if (samplePosition <= BigInteger.Zero)
        {
            return 0;
        }

        return samplePosition >= long.MaxValue
            ? long.MaxValue
            : (long)samplePosition;
    }

    private bool TryReadLaserDiscFrameNumber(
        DecodeSession session,
        Stream input,
        int readLength,
        long begin,
        out int frameNumber,
        out long frameStart,
        out long probeStart)
    {
        frameNumber = 0;
        frameStart = begin;
        probeStart = begin;
        long current = begin;
        int validFieldCount = 0;
        TbcDecodedField? previous = null;
        int framesPerSecond = string.Equals(session.System, "PAL", StringComparison.OrdinalIgnoreCase) ? 25 : 30;
        session.TbcFieldDecoder.DiscardLaserDiscPreviousFieldContextAfterRecovery();
        for (int attempt = 0; attempt < 10; attempt++)
        {
            TbcDecodedField? field;
            try
            {
                field = ReadFieldWithContext(
                    session,
                    input,
                    current,
                    readLength,
                    fieldNumber: validFieldCount,
                    writtenFieldCount: 0);
            }
            catch (TbcFieldDecodeRecoveryException ex)
            {
                TbcFieldReadRecovery.ReportDiagnostic(session, ex);
                session.TbcFieldDecoder.DiscardLaserDiscPreviousFieldContextAfterRecovery();
                current = Math.Max(0L, checked(current + ex.SuggestedOffsetSamples));
                continue;
            }

            if (field is null)
            {
                if (probeStart != 0)
                {
                    probeStart = 0;
                    current = 0;
                    session.TbcFieldDecoder.DiscardLaserDiscPreviousFieldContextAfterRecovery();
                    continue;
                }

                return false;
            }

            long next = EstimateNextFieldStart(session, field);
            if (next <= current)
            {
                throw new InvalidOperationException("Decoded field did not advance the input position.");
            }

            if (previous is not null)
            {
                LaserDiscVbiInterpretation interpretation = LaserDiscVbiInterpreter.Interpret(
                    (previous.VbiData ?? []).Concat(field.VbiData ?? []),
                    framesPerSecond);
                if (interpretation.IsEarlyClv)
                {
                    DecodeSessionLogWriter.Append(
                        session,
                        "ERROR",
                        "Cannot seek in early CLV disks w/o timecode");
                    session.TbcFieldDecoder.DiscardLaserDiscPreviousFieldContextAfterRecovery();
                    return false;
                }

                if (interpretation.FrameNumber.HasValue)
                {
                    frameNumber = interpretation.FrameNumber.Value;
                    frameStart = LaserDiscSeekDecodeStart(session, field);
                    DecodeSessionLogWriter.Append(
                        session,
                        "INFO",
                        $"seeking: file loc {LaserDiscSeekFileFrame(session, field)} frame # {frameNumber}");
                    session.TbcFieldDecoder.DiscardLaserDiscPreviousFieldContextAfterRecovery();
                    return true;
                }
            }

            previous = field;
            validFieldCount++;
            current = next;
            session.TbcFieldDecoder.DiscardLaserDiscPreviousFieldContextAfterRecovery();
        }

        return false;
    }

    private static long LaserDiscSeekFileFrame(DecodeSession session, TbcDecodedField field)
    {
        double framesPerSecond = session.Parameters.SysParams.GetProperty("FPS").GetDouble();
        double samplesPerField = ((int)(session.DecodeSampleRateHz / (framesPerSecond * 2.0))) + 1;
        return checked((long)Math.Floor((field.StartSample / samplesPerField) / 2.0));
    }

    private static long LaserDiscSeekDecodeStart(DecodeSession session, TbcDecodedField field)
    {
        long samplesPerField = session.TbcFieldDecoder.EstimateNominalFieldSampleCount();
        long fieldIndex = checked((long)(field.StartSample / (double)samplesPerField));
        return checked(fieldIndex * samplesPerField);
    }

    public TbcFieldSequenceDecodeResult WriteDecodedFields(DecodeSession session, IReadOnlyList<TbcDecodedField> fields)
        => TbcFieldBatchWriter.Write(session, fields, _efmOutputWriter);

    public LdTestLdfWriteResult? WriteOptionalTestLdf(
        DecodeSession session,
        Stream input,
        IReadOnlyList<TbcDecodedField> fields)
    {
        (long startSample, long endSample)? range = ComputeTestLdfSampleRange(session, fields);
        if (!range.HasValue)
        {
            return null;
        }

        return _testLdfWriter.Write(session, range.Value.startSample, range.Value.endSample, input);
    }

    private LdTestLdfWriteResult? WriteOptionalTestLdf(
        DecodeSession session,
        Stream input,
        SequenceDecodeSummary summary)
    {
        if (session.Spec.Name != "ld" || string.IsNullOrWhiteSpace(session.TestLdfOutputPath))
        {
            return null;
        }

        long endSample = checked(summary.EndSample + TestLdfLookaheadSamples);
        if (endSample <= summary.StartSample)
        {
            return null;
        }

        session.RuntimeReporter?.BeginTestLdfReport(
            session.TestLdfOutputPath,
            summary.StartSample,
            endSample);
        LdTestLdfWriteResult result = _testLdfWriter.Write(
            session,
            summary.StartSample,
            endSample,
            input);
        session.RuntimeReporter?.CompleteTestLdfReport(result);
        return result;
    }

    public static (long StartSample, long EndSample)? ComputeTestLdfSampleRange(
        DecodeSession session,
        IReadOnlyList<TbcDecodedField> fields)
    {
        if (session.Spec.Name != "ld" || string.IsNullOrWhiteSpace(session.TestLdfOutputPath))
        {
            return null;
        }

        long startSample = fields.Count > 0 ? fields[0].StartSample : session.RunBounds.StartSample;
        long decodedEndSample = fields.Count > 0
            ? EstimateNextFieldStart(session, fields[^1])
            : startSample;
        long endSample = checked(decodedEndSample + TestLdfLookaheadSamples);
        return endSample > startSample ? (startSample, endSample) : null;
    }

    public static long EstimateNextFieldStart(DecodeSession session, TbcDecodedField field)
    {
        double relativeNextField = ValidPositive(field.NextFieldOffsetSamples)
            ? field.NextFieldOffsetSamples!.Value
            : EstimateLegacyNextFieldOffset(session, field);
        long advance = Math.Max(1L, (long)Math.Round(relativeNextField, MidpointRounding.AwayFromZero));
        return checked(field.StartSample + advance);
    }

    private static double EstimateLegacyNextFieldOffset(DecodeSession session, TbcDecodedField field)
    {
        int fallbackLine = Math.Max(0, session.TbcFrameSpec.OutputLineCount - 7);
        if (field.LineLocations.Locations.Length > fallbackLine
            && ValidPositive(field.LineLocations.Locations[fallbackLine]))
        {
            return field.LineLocations.Locations[fallbackLine];
        }

        return field.LineLocations.Locations.Length > session.TbcFrameSpec.OutputLineCount
            && ValidPositive(field.LineLocations.Locations[session.TbcFrameSpec.OutputLineCount])
                ? field.LineLocations.Locations[session.TbcFrameSpec.OutputLineCount]
                : session.TbcFrameSpec.OutputLineCount * field.MeanLineLength;
    }

    internal static int ComputeRawFileFrame(
        long startSample,
        double sampleRateHz,
        double framesPerSecond)
    {
        if (framesPerSecond <= 0.0)
        {
            return 0;
        }

        double samplesPerField = ((int)(sampleRateHz / (framesPerSecond * 2.0))) + 1;
        return checked((int)Math.Floor((startSample / samplesPerField) / 2.0));
    }

    private static int ComputeLaserDiscRawFileFrame(
        DecodeSession session,
        TbcDecodedField field)
    {
        if (field.DiskLocation.HasValue)
        {
            return checked((int)Math.Floor(field.DiskLocation.Value / 2.0));
        }

        return ComputeRawFileFrame(
            field.StartSample,
            session.DecodeSampleRateHz,
            session.Parameters.SysParams.GetProperty("FPS").GetDouble());
    }

    private static int ComputeTapeRawFileFrame(
        DecodeSession session,
        TbcDecodedField field)
    {
        if (field.DiskLocation.HasValue)
        {
            return checked((int)Math.Floor(field.DiskLocation.Value / 2.0));
        }

        return ComputeRawFileFrame(
            field.StartSample,
            session.DecodeSampleRateHz,
            session.Parameters.SysParams.GetProperty("FPS").GetDouble());
    }

    private static bool ValidPositive(double? value)
    {
        return value.HasValue && double.IsFinite(value.Value) && value.Value > 0.0;
    }

    private static TbcFieldSequenceDecodeResult Fail(string message)
    {
        return new TbcFieldSequenceDecodeResult(false, message, null, [], 0);
    }
}
