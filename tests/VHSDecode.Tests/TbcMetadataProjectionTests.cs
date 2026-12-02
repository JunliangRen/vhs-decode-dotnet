using System.Text.Json;
using Microsoft.Data.Sqlite;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcMetadataProjectionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void BatchAndStreamingPreserveBytesAndRepeatedFieldIdentity(bool laserDisc, bool verbose)
    {
        string directory = CreateTempDirectory();
        try
        {
            using DecodeSession session = CreateSession(directory, laserDisc, verbose);
            TbcDecodedField first = CreateField(0, true) with
            {
                DiskLocation = -0.0,
                VitsMetrics = new Dictionary<string, double>
                {
                    ["small"] = 1e-7,
                    ["large"] = 1.2e30,
                    ["integral"] = 42.0,
                    ["invalid"] = double.NaN
                }
            };
            TbcDecodedField second = CreateField(1000, false);
            TbcDecodedField repeated = second with { StartSample = 4000, AudioSampleCount = 49, EfmTValueCount = 7 };
            TbcDecodedField[] fields = [first, second, repeated];
            TbcDecodedField[] identities = [first, second, second];
            TbcFieldOrderDecision[] decisions =
            [
                new(1, true, true, false, true, 100, 0),
                new(2, false, false, false, true, 100, 0),
                new(2, false, false, true, true, 100, 4)
            ];

            string batchPath = Path.Combine(directory, "batch.json");
            string streamPath = Path.Combine(directory, "stream.json");
            string sqlitePath = Path.Combine(directory, "metadata.db");
            TbcOutputMetadataWriter.WriteJson(session, fields, batchPath, decisions, identities);
            using (var writer = new TbcOutputMetadataWriter.StreamingWriter(session, streamPath))
            {
                for (int i = 0; i < fields.Length; i++)
                {
                    writer.Add(fields[i], decisions[i], identities[i]);
                }

                writer.Complete();
            }
            TbcSqliteMetadataWriter.Write(session, fields, sqlitePath, decisions, identities);

            byte[] batchBytes = File.ReadAllBytes(batchPath);
            Assert.Equal(batchBytes, File.ReadAllBytes(streamPath));
            Assert.False(File.Exists(streamPath + ".fields.tmp"));
            using JsonDocument document = JsonDocument.Parse(batchBytes);
            JsonElement jsonFields = document.RootElement.GetProperty("fields");
            Assert.Equal(3, jsonFields.GetArrayLength());
            Assert.Equal("-0.0", jsonFields[0].GetProperty("diskLoc").GetRawText());
            JsonElement metrics = jsonFields[0].GetProperty("vitsMetrics");
            Assert.Equal("1e-07", metrics.GetProperty("small").GetRawText());
            Assert.Equal("1.2e+30", metrics.GetProperty("large").GetRawText());
            Assert.Equal("42.0", metrics.GetProperty("integral").GetRawText());
            Assert.False(metrics.TryGetProperty("invalid", out _));
            Assert.Equal(2, jsonFields[2].GetProperty("seqNo").GetInt32());
            Assert.Equal(jsonFields[1].GetProperty("fileLoc").GetInt64(),
                jsonFields[2].GetProperty("fileLoc").GetInt64());
            if (laserDisc)
            {
                Assert.Equal(49, jsonFields[2].GetProperty("audioSamples").GetInt32());
                Assert.Equal(7, jsonFields[2].GetProperty("efmTValues").GetInt32());
            }

            using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = sqlitePath, Pooling = false }.ToString());
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT field_id, file_loc FROM field_record ORDER BY field_id";
            using SqliteDataReader records = command.ExecuteReader();
            for (int i = 0; i < fields.Length; i++)
            {
                Assert.True(records.Read());
                Assert.Equal(i, records.GetInt32(0));
                Assert.Equal(jsonFields[i].GetProperty("fileLoc").GetInt64(), records.GetInt64(1));
            }
            Assert.False(records.Read());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NonFiniteFieldValueLeavesPriorPublicationIntact(bool verbose)
    {
        string directory = CreateTempDirectory();
        try
        {
            using DecodeSession session = CreateSession(directory, laserDisc: true, verbose);
            string path = Path.Combine(directory, "capture.json");
            byte[] prior = "{\"fields\":[]}"u8.ToArray();
            File.WriteAllBytes(path, prior);
            TbcDecodedField field = CreateField(0, true) with { DiskLocation = double.PositiveInfinity };

            Assert.Throws<JsonException>(() => TbcOutputMetadataWriter.WriteJson(session, [field], path));
            Assert.Equal(prior, File.ReadAllBytes(path));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void OutputPathsLogOneWarningPerUnexpectedPhaseDespiteRepeatedIdentity()
    {
        string directory = CreateTempDirectory();
        try
        {
            using DecodeSession session = CreateSession(directory, laserDisc: true, verbose: false);
            TbcDecodedField first = CreateField(0, true) with { FieldPhaseId = 1 };
            TbcDecodedField second = CreateField(1000, false) with { FieldPhaseId = 4 };
            TbcDecodedField[] fields = [first, second, second];
            TbcFieldOrderDecision[] decisions =
            [
                new(1, true, true, false, true, 100, 0),
                new(2, false, false, false, true, 100, 0),
                new(2, false, false, true, true, 100, 0)
            ];

            TbcOutputMetadataWriter.WriteJson(session, fields, Path.Combine(directory, "batch.json"), decisions);
            TbcSqliteMetadataWriter.Write(session, fields, Path.Combine(directory, "metadata.db"), decisions);
            using (var writer = new TbcOutputMetadataWriter.StreamingWriter(session, Path.Combine(directory, "stream.json")))
            {
                for (int i = 0; i < fields.Length; i++)
                {
                    writer.Add(fields[i], decisions[i]);
                }

                writer.Complete();
            }

            string[] warnings = File.ReadLines(Path.Combine(directory, "capture.log"))
                .Where(line => line.Contains("Field phaseID sequence mismatch", StringComparison.Ordinal))
                .ToArray();
            Assert.Equal(3, warnings.Length);
            Assert.All(warnings, warning => Assert.EndsWith(
                "At field #1, Field phaseID sequence mismatch (1->4) (player may be paused)",
                warning,
                StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static DecodeSession CreateSession(string directory, bool laserDisc, bool verbose)
    {
        List<string> arguments = ["--pal", "--dsp-backend", "exact"];
        if (verbose)
        {
            arguments.Add("--verboseVITS");
        }
        arguments.Add("input.s16");
        arguments.Add(Path.Combine(directory, "capture"));
        return DecodeSessionFactory.Create(
            new CommandLineParser().Parse(laserDisc ? CliSpecs.LaserDisc : CliSpecs.Vhs, arguments));
    }

    private static TbcDecodedField CreateField(long startSample, bool isFirstField)
        => new(
            StartSample: startSample,
            Samples: [],
            LineLocations: new LineLocationResult([], []),
            Timing: new SyncTiming(
                0,
                0,
                0,
                new SyncRange(0, 0),
                new SyncRange(0, 0),
                new SyncRange(0, 0)),
            SyncThresholdHz: 0,
            MeanLineLength: 0,
            RawPulseCount: 0,
            ClassifiedPulseCount: 0,
            DetectedFirstField: isFirstField);

    private static string CreateTempDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
