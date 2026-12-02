using System.Numerics;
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

    private TbcFieldSequenceDecodeResult DecodeAndWrite(DecodeSession session, Stream input, int? maxFields)
    {
        // Early recovery snapshots serialize the initial short requests.
        bool overlapLaserDiscTail = _overlapOwnedLaserDiscTail && input.CanSeek
            && (maxFields.HasValue ? maxFields.Value > 100 : session.RunBounds.RequestedFieldCount > 100);
        var options = new TbcSequenceFileOutputOptions(
            ParallelPayloadWrites: (_usesSessionReader || EnableParallelPayloadWritesForCustomReader)
                && session.StreamDecoder.WorkerThreads > 1,
            OverlapPayloadWrites: overlapLaserDiscTail
                || (session.Spec.Name == "vhs"
                    && session.StreamDecoder.WorkerThreads > 1
                    && (_usesSessionReader || EnablePayloadWriteOverlapForCustomReader)),
            OverlapLaserDiscTail: overlapLaserDiscTail,
            UseOwnedLaserDiscTail: _overlapOwnedLaserDiscTail,
            CloseMappedInputBeforeReport: _completeCudaMappedReadAhead || _overlapExactBufferedCpuTail,
            DeferCompletionReport: _deferCompletionReport);
        return TbcSequenceFileOutput.DecodeAndWrite(
            session, input, _testLdfWriter, _efmOutputWriter, CreateTbcOutput, CreateMetadataWriter,
            options, target => DecodeSequence(session, input, maxFields, target), _cancellationToken);
    }

    public IReadOnlyList<TbcDecodedField> DecodeFields(DecodeSession session, Stream input, int? maxFields = null)
        => DecodeSequence(session, input, maxFields, new TbcSequenceTarget(RetainFields: true)).Fields;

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
        var target = new TbcSequenceTarget(
            RetainFields: false,
            WriteFields: writes =>
            {
                fieldSink(writes);
                writtenFieldCount = checked(writtenFieldCount + writes.Count);
            },
            StopRequested: stopRequested);
        TbcSequenceSummary summary = DecodeSequence(session, input, maxFields, target);
        return new TbcFieldStreamDecodeResult(
            summary.DecodedFieldCount,
            writtenFieldCount,
            summary.StartSample,
            summary.EndSample);
    }

    private TbcSequenceSummary DecodeSequence(
        DecodeSession session, Stream input, int? maxFields, TbcSequenceTarget target)
        => TbcFieldSequenceRun.Decode(
            session, input, maxFields, target,
            new TbcSequenceReadOptions(ExtraReadLines, _usesSessionReader,
                _usesSessionReader || EnableWorkerPrefetchForCustomReader, _overlapExactBufferedCpuTail),
            ReadFieldWithContext, ReadFieldWithDeferredVhsFieldDiagnostics, _vhsDiskSpaceGuard, _cancellationToken);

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
        long endSample = checked(decodedEndSample + TbcSequenceFileOutput.TestLdfLookaheadSamples);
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

    private static bool ValidPositive(double? value)
    {
        return value.HasValue && double.IsFinite(value.Value) && value.Value > 0.0;
    }

    private static TbcFieldSequenceDecodeResult Fail(string message)
    {
        return new TbcFieldSequenceDecodeResult(false, message, null, [], 0);
    }
}
