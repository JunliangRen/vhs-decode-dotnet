using System.Globalization;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;
using Xunit;

namespace VHSDecode.Tests;

public sealed class LaserDiscOrderedTailTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("vhs-ld-tail-");

    [Theory]
    [InlineData(false)] // Mapped IPP readiness.
    [InlineData(true)] // Buffered Exact readiness.
    public void MappedReadinessModesPublishFrameStatusAfterTheSecondFieldPayload(bool bufferedExact)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        // Only the deferred-status decision is under test, without a native IPP demodulator.
        using DecodeSession owner = CreateExactSession();
        using var loader = CreateReadyMappedLoader(cancellationToken);
        using var status = new StringWriter();
        DecodeSession session = owner with { Loader = loader };
        session.RuntimeReporter = new DecodeRuntimeReporter(status, TextWriter.Null);

        using var writeStarted = new ManualResetEventSlim();
        using var releaseWriter = new ManualResetEventSlim();
        var payload = new GatedPayloadStream(writeStarted, releaseWriter, cancellationToken);
        using TbcFieldOutputSession output = CreateOrderedOutput(session, payload);
        var progress = new TbcLaserDiscFrameProgress(session, output, bufferedExact, cancellationToken);
        var autoMtf = new LaserDiscAutoMtfController();

        progress.AcceptField(BuildField(0, first: true), true, true, 100, 101, autoMtf);
        Assert.False(progress.HasPendingFrameStatus);
        Assert.Empty(status.ToString());

        var field = BuildField(100, first: false, [0xF00012],
            new ushort[session.TbcFrameSpec.FieldSampleCount]);
        var decision = new TbcFieldOrderDecision(
            SeqNo: 1, IsFirstField: false, DetectedFirstField: false, IsDuplicateField: false,
            WriteField: true, SyncConfidence: 100, DecodeFaults: 0);
        try
        {
            output.Write([(field, decision)]);
            Assert.True(writeStarted.Wait(TimeSpan.FromSeconds(10), cancellationToken));
            progress.AcceptField(field, false, true, 101, 102, autoMtf);
            Assert.True(progress.HasPendingFrameStatus);
            Assert.Equal(bufferedExact, progress.PendingExactBufferedCpuTail);
            Assert.Empty(status.ToString());
        }
        finally
        {
            releaseWriter.Set();
        }

        progress.FlushPendingFrameStatus(autoMtf);
        Assert.Equal(1, output.WrittenFieldCount);
        Assert.Contains("Frame #12 ", status.ToString(), StringComparison.Ordinal);
        Assert.False(progress.HasPendingFrameStatus);
        Assert.False(progress.PendingExactBufferedCpuTail);
        string reported = status.ToString();
        progress.FlushPendingFrameStatus(autoMtf);
        Assert.Equal(reported, status.ToString());
    }

    [Theory]
    [InlineData(false, 102, false, false)] // Terminal field.
    [InlineData(true, 98, false, false)] // Recovery snapshot.
    [InlineData(true, 102, true, false)] // Lead-out.
    [InlineData(true, 102, false, true)] // Canceled progress with an otherwise eligible second field.
    public void ReadyExactInputPublishesIneligibleSecondFieldStatusImmediately(
        bool mayDeferFrameStatus, int plannedFieldCount, bool leadOut, bool cancelBeforeSecondField)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using DecodeSession owner = CreateExactSession();
        using var loader = CreateReadyMappedLoader(cancellationToken);
        using var status = new StringWriter();
        using var progressCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        DecodeSession session = owner with { Loader = loader };
        session.RuntimeReporter = new DecodeRuntimeReporter(status, TextWriter.Null);
        var progress = new TbcLaserDiscFrameProgress(session, null, true, progressCancellation.Token);
        var autoMtf = new LaserDiscAutoMtfController();
        progress.AcceptField(BuildField(0, first: true), true, true,
            plannedFieldCount - 2, plannedFieldCount - 1, autoMtf);
        Assert.False(progress.HasPendingFrameStatus);
        Assert.Empty(status.ToString());

        if (cancelBeforeSecondField)
        {
            // Keep the real mapped loader alive and ready so cancellation alone rejects deferral.
            progressCancellation.Cancel();
            Assert.True(loader.HasExactFifoWithoutWait());
        }

        int[] codes = leadOut ? [0x80EEEE, 0x80EEEE] : [0xF00012];
        progress.AcceptField(BuildField(100, first: false, codes), false, mayDeferFrameStatus,
            plannedFieldCount - 1, plannedFieldCount, autoMtf);

        Assert.False(progress.HasPendingFrameStatus);
        Assert.False(progress.PendingExactBufferedCpuTail);
        Assert.Equal(leadOut, progress.LeadOut);
        Assert.Contains(leadOut ? "Lead Out" : "Frame #12 ", status.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(104)]
    [InlineData(102)]
    public void SequenceDefersMappedExactFrameStatusOnlyWithRemainingFieldBudget(int requestedFields)
    {
        // Use a second field beyond the early recovery-snapshot range.
        const int fields = 102;
        const string frameStatus = "Frame #12 ";
        bool expectNextRead = requestedFields > fields;
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using DecodeSession owner = CreateExactSession(ntscFrameLimit: requestedFields / 2);
        using var loader = CreateReadyMappedLoader(cancellationToken);
        using var status = new StringWriter();
        DecodeSession session = owner with { Loader = loader };
        session.RuntimeReporter = new DecodeRuntimeReporter(status, TextWriter.Null);
        Assert.True(session.TbcFieldDecoder.CanOverlapOwnedLaserDiscRenderDropout);
        Assert.Equal(0, session.StreamDecoder.PrefetchBlocks);

        using var writeStarted = new ManualResetEventSlim();
        using var releaseWriter = new ManualResetEventSlim();
        using TbcFieldOutputSession output = CreateOrderedOutput(
            session, new GatedPayloadStream(writeStarted, releaseWriter, cancellationToken));
        bool nextReadOccurred = false;
        bool readWithPendingStatus = false;
        TbcDecodedField? ReadSyntheticField(long begin, int fieldNumber)
        {
            if (fieldNumber == fields)
            {
                nextReadOccurred = true;
                readWithPendingStatus = ExactBufferedCpuTail.IsActive
                    && !status.ToString().Contains(frameStatus, StringComparison.Ordinal);
                releaseWriter.Set();
                return null;
            }

            return fieldNumber == fields - 1
                ? BuildField(begin, first: false, [0xF00012], new ushort[session.TbcFrameSpec.FieldSampleCount])
                : BuildField(begin, first: (fieldNumber & 1) == 0);
        }

        void WriteLastPayload(IReadOnlyList<(TbcDecodedField Field, TbcFieldOrderDecision Decision)> writes)
        {
            if (Assert.Single(writes).Decision.SeqNo == fields)
            {
                output.Write(writes);
                Assert.True(writeStarted.Wait(TimeSpan.FromSeconds(10), cancellationToken));
                if (!expectNextRead)
                {
                    releaseWriter.Set();
                }
            }
        }

        TbcSequenceSummary summary;
        try
        {
            summary = TbcFieldSequenceRun.Decode(
                session, Stream.Null, maxFields: null,
                new TbcSequenceTarget(RetainFields: false, WriteFields: WriteLastPayload, OrderedLaserDiscTailOutput: output),
                new TbcSequenceReadOptions(ExtraReadLines: 3, UsesSessionReader: true,
                    AllowCvbsWorkerPrefetch: false, OverlapExactBufferedCpuTail: true),
                (_, _, begin, _, fieldNumber, _, _, _) => ReadSyntheticField(begin, fieldNumber),
                (DecodeSession _, Stream _, long begin, int _, int fieldNumber, int? _, bool _,
                    out DeferredFieldDiagnostics? diagnostics, bool _) =>
                {
                    diagnostics = null;
                    return ReadSyntheticField(begin, fieldNumber);
                },
                new VhsDiskSpaceGuard(), cancellationToken);
        }
        finally
        {
            releaseWriter.Set();
        }

        Assert.Equal(expectNextRead, nextReadOccurred);
        Assert.Equal(expectNextRead, readWithPendingStatus);
        Assert.False(ExactBufferedCpuTail.IsActive);
        Assert.Equal(fields, summary.DecodedFieldCount);
        Assert.Single(status.ToString().Split('\r'), line => line.Contains(frameStatus, StringComparison.Ordinal));
        Assert.Equal(1, output.WrittenFieldCount);
    }

    [Fact]
    public void RawExactEmitsBothFieldsBeforeReportingItsTerminalFrame()
    {
        using DecodeSession session = CreateExactSession();
        using var status = new StringWriter();
        session.RuntimeReporter = new DecodeRuntimeReporter(status, TextWriter.Null);
        Assert.Null(StaleRawFlacFallbackSampleLoader.GetMappedFallback(session.Loader));
        var reads = new List<int>();
        var writes = new List<int>();
        var engine = new TbcFieldSequenceDecodeEngine(
            cancellationToken: TestContext.Current.CancellationToken,
            readField: (_, _, begin, _, number) =>
            {
                reads.Add(number);
                return number switch
                {
                    0 => BuildField(begin, first: true),
                    1 => BuildField(begin, first: false, [0xF00012]),
                    _ => null,
                };
            });

        engine.DecodeToSink(session, Stream.Null, pending =>
        {
            Assert.DoesNotContain("Frame #12 ", status.ToString(), StringComparison.Ordinal);
            writes.Add(Assert.Single(pending).Decision.SeqNo);
        }, maxFields: 2);

        Assert.Equal([0, 1], reads);
        Assert.Equal([1, 2], writes);
        Assert.Contains("Frame #12 ", status.ToString(), StringComparison.Ordinal);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private DecodeSession CreateExactSession(int? ntscFrameLimit = null)
    {
        string[] format = ntscFrameLimit is int limit
            ? ["--NTSC", "--threads", "4", "--length", limit.ToString(CultureInfo.InvariantCulture)]
            : ["--pal"];
        ParsedCommand command = new CommandLineParser().Parse(CliSpecs.LaserDisc,
            [.. format, "--dsp-backend", "exact", "--noEFM", "--disable_analog_audio",
             "input.s16", Path.Combine(_directory.FullName, "ordered")]);
        return DecodeSessionFactory.Create(command);
    }

    private static TbcFieldOutputSession CreateOrderedOutput(DecodeSession session, Stream payload)
        => new(
            session,
            new LaserDiscEfmOutputWriter(),
            _ => payload,
            (activeSession, path) => new TbcOutputMetadataWriter.StreamingWriter(activeSession, path),
            parallelPayloadWrites: false,
            overlapPayloadWrites: true,
            overlapLaserDiscTail: true,
            vhdRestoration: null);

    private static StaleRawFlacFallbackSampleLoader CreateReadyMappedLoader(CancellationToken cancellationToken)
    {
        var loader = new StaleRawFlacFallbackSampleLoader(() => new FfmpegPcm16SampleLoader(
            "capture.ldf",
            new PyAvRawFlacSampleMapper(FfmpegPcm16SampleLoader.ContainerAudioSampleRateHz, blockSize: 2_048),
            (_, _) => new MemoryStream(new byte[64], writable: false),
            rewindSize: 8, seekThreshold: 64));
        try
        {
            loader.EnableMappedReadAhead(cancellationToken);
            Assert.Equal(new double[] { 0.0 }, loader.Read(Stream.Null, 0, 1));
            Assert.NotNull(loader.ActiveMappedReadAhead);
            Assert.True(loader.HasExactFifoWithoutWait());
            return loader;
        }
        catch
        {
            loader.Dispose();
            throw;
        }
    }

    private static TbcDecodedField BuildField(long begin, bool first, int[]? vbi = null, ushort[]? samples = null)
    {
        var range = new SyncRange(0, 0);
        return new TbcDecodedField(
            StartSample: begin,
            Samples: samples ?? [],
            LineLocations: new LineLocationResult([], []),
            Timing: new SyncTiming(0, 0, 0, range, range, range),
            SyncThresholdHz: 0,
            MeanLineLength: 100,
            RawPulseCount: 0,
            ClassifiedPulseCount: 0,
            DetectedFirstField: first,
            DetectedFirstFieldConfidence: 100,
            VbiData: vbi,
            NextFieldOffsetSamples: 100,
            NominalFieldLengthSamples: 100);
    }

    private sealed class GatedPayloadStream(
        ManualResetEventSlim writeStarted,
        ManualResetEventSlim releaseWriter,
        CancellationToken cancellationToken) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            writeStarted.Set();
            if (!releaseWriter.Wait(TimeSpan.FromSeconds(10), cancellationToken))
            {
                throw new TimeoutException("The ordered LD payload was not released.");
            }
        }
    }
}
