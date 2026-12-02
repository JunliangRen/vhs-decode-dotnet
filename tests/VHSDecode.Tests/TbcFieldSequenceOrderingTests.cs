using System.Collections.Concurrent;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcFieldSequenceOrderingTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("vhs-tbc-sequence-");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SinkStopAndEofPreserveReadRecoveryAndEmissionOrder(bool stopAfterSecondField)
    {
        using DecodeSession session = CreateSession(
            CliSpecs.Vhs, ["--pal", "--dsp-backend", "exact", "--threads", "1"]);
        var events = new List<string>();
        int reads = 0;
        int stopChecks = 0;
        var engine = new TbcFieldSequenceDecodeEngine(
            cancellationToken: TestContext.Current.CancellationToken,
            readField: (_, _, begin, _, fieldNumber) =>
            {
                events.Add($"read {begin}/{fieldNumber}");
                return reads++ switch
                {
                    0 => BuildField(begin, first: true, []),
                    1 => throw new TbcFieldDecodeRecoveryException(
                        TbcFieldDecodeRecoveryKind.NoFirstHSync, 5, "synthetic recovery"),
                    2 => BuildField(begin, first: false, []),
                    3 when !stopAfterSecondField => null,
                    _ => throw new InvalidOperationException("Unexpected sequence read.")
                };
            });

        TbcFieldStreamDecodeResult result = engine.DecodeToSink(
            session,
            Stream.Null,
            writes =>
            {
                var (field, decision) = Assert.Single(writes);
                events.Add($"emit {field.StartSample}/{decision.SeqNo}");
            },
            () =>
            {
                bool stop = ++stopChecks == 2 && stopAfterSecondField;
                events.Add($"stop {stop}");
                return stop;
            },
            maxFields: 10);

        string[] expected =
        [
            "read 0/0", "emit 0/1", "stop False",
            "read 100/1", "read 105/1", "emit 105/2", $"stop {stopAfterSecondField}"
        ];
        if (!stopAfterSecondField)
        {
            expected = [.. expected, "read 205/2"];
        }
        Assert.Equal(expected, events);
        Assert.Equal(new TbcFieldStreamDecodeResult(2, 2, 0, 205), result);
    }

    [Fact]
    public void ExplicitDecodeLimitAndRequestedOutputLimitCountDifferentFields()
    {
        using DecodeSession session = CreateSession(
            CliSpecs.Vhs, ["--pal", "--dsp-backend", "exact", "--threads", "1", "--length", "1"]);
        var reads = new List<long>();
        var emitted = new List<long>();
        var engine = new TbcFieldSequenceDecodeEngine(
            cancellationToken: TestContext.Current.CancellationToken,
            readField: (_, _, begin, _, _) =>
            {
                reads.Add(begin);
                return begin switch
                {
                    0 => BuildField(begin, first: false, []),
                    100 => BuildField(begin, first: true, []),
                    200 => BuildField(begin, first: false, []),
                    300 => null,
                    _ => throw new InvalidOperationException("Unexpected sequence read.")
                };
            });
        void Emit(IReadOnlyList<(TbcDecodedField Field, TbcFieldOrderDecision Decision)> writes)
        {
            emitted.AddRange(writes.Select(write => write.Field.StartSample));
        }

        TbcFieldStreamDecodeResult limited = engine.DecodeToSink(session, Stream.Null, Emit, maxFields: 1);
        Assert.Equal(new TbcFieldStreamDecodeResult(1, 0, 0, 100), limited);
        Assert.Equal([0L], reads);
        Assert.Empty(emitted);

        reads.Clear();
        TbcFieldStreamDecodeResult outputLimited = engine.DecodeToSink(session, Stream.Null, Emit);
        Assert.Equal(new TbcFieldStreamDecodeResult(3, 2, 0, 300), outputLimited);
        // The dropped leading field consumes no output budget, and VHS still
        // probes the next field before returning the requested written count.
        Assert.Equal([0L, 100L, 200L, 300L], reads);
        Assert.Equal([100L, 200L], emitted);
    }

    [Fact]
    public void EarlierQueuedLaserDiscWriteFaultWinsOverTheLaterReadFault()
    {
        using DecodeSession session = CreateSession(
            CliSpecs.LaserDisc, ["--pal", "--dsp-backend", "exact", "--noEFM", "--disable_analog_audio"]);
        var events = new ConcurrentQueue<string>();
        using var releaseWriter = new ManualResetEventSlim();
        var writerFailure = new IOException("earlier queued LD payload fault");
        var producerFailure = new IOException("later RF producer fault");
        var options = new TbcSequenceFileOutputOptions(
            ParallelPayloadWrites: false,
            OverlapPayloadWrites: true,
            OverlapLaserDiscTail: true,
            UseOwnedLaserDiscTail: true,
            CloseMappedInputBeforeReport: false,
            DeferCompletionReport: false);

        IOException actual = Assert.Throws<IOException>(
            () => TbcSequenceFileOutput.DecodeAndWrite(
                session, Stream.Null, new LdTestLdfWriter(), new LaserDiscEfmOutputWriter(),
                _ => new FailingPayloadStream(events, releaseWriter, writerFailure),
                (activeSession, path) => new TbcOutputMetadataWriter.StreamingWriter(activeSession, path),
                options,
                target =>
                {
                    var field = BuildField(0, first: true, new ushort[session.TbcFrameSpec.FieldSampleCount]);
                    var decision = new TbcFieldOrderDecision(
                        SeqNo: 1, IsFirstField: true, DetectedFirstField: true, IsDuplicateField: false,
                        WriteField: true, SyncConfidence: 100, DecodeFaults: 0);
                    try
                    {
                        target.WriteFields!([(field, decision)]);
                        events.Enqueue("read fault");
                        throw producerFailure;
                    }
                    finally
                    {
                        releaseWriter.Set();
                    }
                },
                TestContext.Current.CancellationToken));

        Assert.Same(writerFailure, actual);
        Assert.Equal(["read fault", "write fault"], events);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private DecodeSession CreateSession(DecodeCommandSpec spec, string[] flags)
    {
        ParsedCommand command = new CommandLineParser().Parse(
            spec, [.. flags, "input.s16", Path.Combine(_directory.FullName, "sequence")]);
        return DecodeSessionFactory.Create(command);
    }

    private static TbcDecodedField BuildField(long begin, bool first, ushort[] samples)
    {
        var range = new SyncRange(0, 0);
        return new TbcDecodedField(
            StartSample: begin,
            Samples: samples,
            LineLocations: new LineLocationResult([], []),
            Timing: new SyncTiming(0, 0, 0, range, range, range),
            SyncThresholdHz: 0,
            MeanLineLength: 100,
            RawPulseCount: 0,
            ClassifiedPulseCount: 0,
            DetectedFirstField: first,
            DetectedFirstFieldConfidence: 100,
            NextFieldOffsetSamples: 100,
            NominalFieldLengthSamples: 100);
    }

    private sealed class FailingPayloadStream(
        ConcurrentQueue<string> events,
        ManualResetEventSlim releaseWriter,
        IOException failure) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => ThrowWriteFault();

        public override void Write(ReadOnlySpan<byte> buffer) => ThrowWriteFault();

        private void ThrowWriteFault()
        {
            if (!releaseWriter.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("The producer did not reach its fault.");
            }

            events.Enqueue("write fault");
            throw failure;
        }
    }
}
