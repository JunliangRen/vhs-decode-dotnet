using System.Text.Json;
using Microsoft.Data.Sqlite;
using VHSDecode.Core.Decode;
using Xunit;

namespace VHSDecode.Tests;

public sealed partial class TbcSqliteLifecycleCompatibilityTests
{
    [Theory]
    [InlineData("EFM", 1, 1)]
    [InlineData("TBC", 2, 1)]
    [InlineData("PCM", 2, 2)]
    public void LaserDiscCommitStagesPreserveCheckpointAndPrimaryFailure(
        string failingStage, int metadataCount, int videoCount)
    {
        string directory = CreateTempDirectory();
        try
        {
            string output = Path.Combine(directory, "stages");
            string database = output + ".tbc.db";
            using DecodeSession session = CreateSession("ld", output);
            var primary = new IOException($"second field {failingStage} failed");
            var events = new List<string>();
            using var checkpointPublished = new ManualResetEventSlim();
            int completedVideo = 0;
            int preparingField = 0;
            void Stage(string stage, int field)
            {
                events.Add($"{stage} {field}");
                if (field == 2 && stage == failingStage)
                {
                    throw primary;
                }
            }

            var sidecars = new TrackingSidecarWriter(
                field => { Stage("EFM", ++preparingField); return field; },
                _ => Stage("PCM", preparingField));
            var options = new TbcSequenceFileOutputOptions(false, false, false, false, false, false);
            var failure = Assert.Throws<IOException>(() => TbcSequenceFileOutput.DecodeAndWrite(
                session, Stream.Null, new LdTestLdfWriter(), sidecars,
                _ => new CallbackOutputStream(
                    () =>
                    {
                        Assert.Equal(preparingField, QueryLong(database, "SELECT COUNT(*) FROM field_record"));
                        Stage("TBC", preparingField);
                        completedVideo++;
                    },
                    () => throw new IOException("later payload close failure")),
                (activeSession, path) => new TbcOutputMetadataWriter.StreamingWriter(
                    activeSession, path, publishSnapshot: (temporary, destination) =>
                    {
                        File.Move(temporary, destination, overwrite: true);
                        checkpointPublished.Set();
                    }),
                options,
                target =>
                {
                    var first = BuildField(0, true) with { Samples = new ushort[session.TbcFrameSpec.FieldSampleCount] };
                    var second = first with { StartSample = 100, DetectedFirstField = false };
                    target.WriteFields!([(first, BuildDecision(1, true))]);
                    target.WriteMetadataSnapshot!();
                    Assert.True(checkpointPublished.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                    Assert.Equal(1, ReadJsonFieldCount(output));
                    target.WriteFields!([(second, BuildDecision(2, false))]);
                    return new TbcSequenceSummary([], 2, 0, 100);
                },
                TestContext.Current.CancellationToken));

            Assert.Same(primary, failure);
            Assert.Equal(metadataCount, ReadJsonFieldCount(output));
            Assert.Equal(metadataCount, QueryLong(database, "SELECT COUNT(*) FROM field_record"));
            Assert.Equal(videoCount, completedVideo);
            Assert.Equal(
                new[] { "EFM 1", "TBC 1", "PCM 1", "EFM 2", "TBC 2", "PCM 2" }
                    .Take(failingStage == "EFM" ? 4 : failingStage == "TBC" ? 5 : 6),
                events);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CvbsRowFailureLeavesAppendedJsonAheadOfDatabaseAndVideo()
    {
        string directory = CreateTempDirectory();
        try
        {
            string output = Path.Combine(directory, "duplicate-cvbs");
            using DecodeSession session = CreateSession("cvbs", output);
            int payloadWrites = 0;
            var options = new TbcSequenceFileOutputOptions(false, false, false, false, false, false);
            var failure = Assert.Throws<SqliteException>(() => TbcSequenceFileOutput.DecodeAndWrite(
                session, Stream.Null, new LdTestLdfWriter(), new LaserDiscEfmOutputWriter(),
                _ => new CallbackOutputStream(() => payloadWrites++, () => { }),
                (activeSession, path) => new TbcOutputMetadataWriter.StreamingWriter(activeSession, path),
                options,
                target =>
                {
                    var field = BuildField(0, true) with { Samples = new ushort[session.TbcFrameSpec.FieldSampleCount] };
                    TbcFieldOrderDecision decision = BuildDecision(1, true);
                    target.WriteFields!([(field, decision), (field with { StartSample = 100 }, decision)]);
                    return new TbcSequenceSummary([], 2, 0, 100);
                },
                TestContext.Current.CancellationToken));

            Assert.Equal(19, failure.SqliteErrorCode);
            Assert.Equal(2, ReadJsonFieldCount(output));
            Assert.Equal(1, QueryLong(output + ".tbc.db", "SELECT COUNT(*) FROM field_record"));
            Assert.Equal(1, payloadWrites);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void JsonProjectionFailureLeavesEarlierJournalPrefixValidForFinalPublication()
    {
        string directory = CreateTempDirectory();
        try
        {
            string output = Path.Combine(directory, "invalid-field");
            using DecodeSession session = CreateSession("ld", output);
            int payloadWrites = 0;
            var options = new TbcSequenceFileOutputOptions(false, false, false, false, false, false);
            Assert.Throws<JsonException>(() => TbcSequenceFileOutput.DecodeAndWrite(
                session, Stream.Null, new LdTestLdfWriter(), new LaserDiscEfmOutputWriter(),
                _ => new CallbackOutputStream(() => payloadWrites++, () => { }),
                (activeSession, path) => new TbcOutputMetadataWriter.StreamingWriter(activeSession, path),
                options,
                target =>
                {
                    var first = BuildField(0, true) with { Samples = new ushort[session.TbcFrameSpec.FieldSampleCount] };
                    var second = first with
                    {
                        StartSample = 100,
                        DetectedFirstField = false,
                        DiskLocation = double.PositiveInfinity
                    };
                    target.WriteFields!([(first, BuildDecision(1, true)), (second, BuildDecision(2, false))]);
                    return new TbcSequenceSummary([], 2, 0, 100);
                },
                TestContext.Current.CancellationToken));

            Assert.Equal(1, ReadJsonFieldCount(output));
            Assert.Equal(1, QueryLong(output + ".tbc.db", "SELECT COUNT(*) FROM field_record"));
            Assert.Equal(1, payloadWrites);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static int ReadJsonFieldCount(string output)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(output + ".tbc.json"));
        return document.RootElement.GetProperty("fields").GetArrayLength();
    }

    private sealed class TrackingSidecarWriter(
        Func<TbcDecodedField, TbcDecodedField> prepare, Action<TbcDecodedField> afterVideo)
        : ILaserDiscEfmOutputWriter, ILaserDiscFieldOutputSession
    {
        public IReadOnlyList<TbcDecodedField> Write(DecodeSession session, IReadOnlyList<TbcDecodedField> fields)
            => throw new NotSupportedException();

        public ILaserDiscFieldOutputSession Open(DecodeSession session) => this;
        public TbcDecodedField Write(TbcDecodedField field) => prepare(field);
        public void WriteAfterVideo(TbcDecodedField field) => afterVideo(field);
        public void Dispose() { }
    }

    private sealed class CallbackOutputStream(Action write, Action close) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => write();
        public override void Write(ReadOnlySpan<byte> buffer) => write();

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                close();
            }
        }
    }
}
