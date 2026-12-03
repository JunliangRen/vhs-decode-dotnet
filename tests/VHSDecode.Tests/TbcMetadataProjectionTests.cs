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

    [Theory]
    [InlineData(null, null, "provider")]
    [InlineData(ApproxProvider.Managed, null, "resampler")]
    [InlineData(ApproxProvider.Managed, ApproxResampler.Sinc16, "precision contract")]
    public void UnresolvedApproximationLeavesExistingMetadataUntouched(
        ApproxProvider? provider, ApproxResampler? resampler, string missing)
    {
        string directory = CreateTempDirectory();
        try
        {
            using DecodeSession exact = CreateSession(directory, laserDisc: false, verbose: false);
            DecodeSession session = exact with
            {
                ExecutionOptions = exact.ExecutionOptions with
                {
                    DspBackend = DspBackend.ApproxFast,
                    ApproxProvider = provider,
                    ApproxResampler = resampler,
                    ApproxPrecision = null
                }
            };
            string json = Path.Combine(directory, "existing.tbc.json");
            string database = Path.Combine(directory, "existing.tbc.db");
            byte[] previousJson = "{\"fields\":[]}"u8.ToArray();
            byte[] previousDatabase = [1, 2, 3, 4];
            File.WriteAllBytes(json, previousJson);
            File.WriteAllBytes(database, previousDatabase);

            string message = $"The approx-fast backend did not resolve an Approx {missing}.";
            Assert.Equal(message, Assert.Throws<InvalidOperationException>(
                () => TbcOutputMetadataWriter.WriteJson(session, [], json)).Message);
            Assert.Equal(message, Assert.Throws<InvalidOperationException>(
                () => TbcSqliteMetadataWriter.Write(session, [], database)).Message);
            Assert.Equal(previousJson, File.ReadAllBytes(json));
            Assert.Equal(previousDatabase, File.ReadAllBytes(database));
            Assert.False(File.Exists(json + ".tmp"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void UnsupportedApproximationContractIsRejectedBeforeReplacingDatabase()
    {
        string directory = CreateTempDirectory();
        try
        {
            using DecodeSession exact = CreateSession(directory, laserDisc: false, verbose: false);
            DecodeSession session = exact with
            {
                ExecutionOptions = exact.ExecutionOptions with
                {
                    DspBackend = DspBackend.ApproxFast,
                    ApproxProvider = ApproxProvider.Managed,
                    ApproxResampler = ApproxResampler.Sinc16,
                    ApproxPrecision = ApproxPrecision.Aggressive
                }
            };
            string database = Path.Combine(directory, "existing.tbc.db");
            byte[] previousDatabase = [1, 2, 3, 4];
            File.WriteAllBytes(database, previousDatabase);

            var failure = Assert.Throws<NotSupportedException>(
                () => TbcSqliteMetadataWriter.Write(session, [], database));
            Assert.Equal("The aggressive Approx precision contract requires the catmull-rom4 resampler.", failure.Message);
            Assert.Equal(previousDatabase, File.ReadAllBytes(database));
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

    [Fact]
    public void RepeatedProjectionOwnsMetadataAndSeparatesSourceSequenceFromOutputPosition()
    {
        string directory = CreateTempDirectory();
        try
        {
            using DecodeSession session = CreateSession(directory, laserDisc: true, verbose: false);
            var metrics = new Dictionary<string, double> { ["wSNR"] = 11.0 };
            int[] vbi = [77];
            TbcDecodedField source = CreateField(55, true) with { VbiData = vbi, VitsMetrics = metrics };
            var decision = new TbcFieldOrderDecision(3, true, true, false, true, 100, 0);
            var repeatedSource = source with { StartSample = 255, AudioSampleCount = 17, EfmTValueCount = 9 };
            TbcProjectedField[] fields = TbcMetadataProjection.ProjectFields(
                session, [source, repeatedSource], [decision, decision with { IsDuplicateField = true }],
                [source, source], reportWarning: null);
            TbcProjectedField first = fields[0];
            TbcProjectedField repeated = fields[1];
            vbi[0] = 88;
            metrics["wSNR"] = 22.0;

            Assert.Equal(0, first.OutputIndex);
            Assert.Equal(1, repeated.OutputIndex);
            Assert.Equal(3, first.Metadata.SequenceNumber);
            Assert.Equal(3, repeated.Metadata.SequenceNumber);
            Assert.Equal(first.Metadata.FileLocation, repeated.Metadata.FileLocation);
            Assert.Equal(77, Assert.Single(repeated.Metadata.VbiData!));
            Assert.Equal(11.0, repeated.Metadata.VitsMetrics!["wSNR"]);
            Assert.Equal(17, repeated.Metadata.AudioSampleCount);
            Assert.Equal(9, repeated.Metadata.EfmTValueCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void BatchVideoJsonAndSqliteReportOnePhaseWarningForOneProjectedField()
    {
        string directory = CreateTempDirectory();
        try
        {
            string output = Path.Combine(directory, "batch");
            ParsedCommand command = new CommandLineParser().Parse(CliSpecs.LaserDisc, [
                "--pal", "--dsp-backend", "exact", "--noEFM", "--disable_analog_audio", "input.s16", output
            ]);
            using DecodeSession session = DecodeSessionFactory.Create(command);
            var first = CreateField(0, true) with
            {
                Samples = new ushort[session.TbcFrameSpec.FieldSampleCount],
                FieldPhaseId = 1,
            };
            var second = first with { StartSample = 800_000, DetectedFirstField = false, FieldPhaseId = 4 };

            TbcFieldSequenceDecodeResult result = TbcFieldBatchWriter.Write(
                session, [first, second], new LaserDiscEfmOutputWriter());

            Assert.True(result.Success);
            Assert.Equal(2, result.WrittenFieldCount);
            Assert.Single(File.ReadLines(output + ".log"),
                line => line.Contains("At field #1, Field phaseID sequence mismatch (1->4)", StringComparison.Ordinal));
            using JsonDocument json = JsonDocument.Parse(File.ReadAllBytes(output + ".tbc.json"));
            Assert.Equal(2, json.RootElement.GetProperty("fields").GetArrayLength());
            using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = output + ".tbc.db", Pooling = false }.ToString());
            connection.Open();
            using SqliteCommand count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM field_record";
            Assert.Equal(2L, count.ExecuteScalar());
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
