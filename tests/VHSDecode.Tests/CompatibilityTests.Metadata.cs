using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using NetMQ;
using NetMQ.Sockets;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Rf;
using VHSDecode.Core.Tbc;

using Xunit;

namespace VHSDecode.Tests;

public sealed partial class CompatibilityTests
{
[Fact(DisplayName = "TBC metadata writer emits LD upstream fields")]
public void TbcMetadataWriterEmitsLdUpstreamFields()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--NTSC",
            "--noEFM",
            "--disable_analog_audio",
            "input.s16",
            Path.Combine(tempDirectory, "capture")
        ]));
        TbcDecodedField explicitField = BuildSyntheticTbcField(
                startSample: 0,
                samples: new ushort[session.TbcFrameSpec.FieldSampleCount])
            with
            {
                DiskLocation = 12.3,
                MedianBurstIre = 27.5126,
                FieldPhaseId = 1,
                VitsMetrics = new Dictionary<string, double>
                {
                    ["wSNR"] = 41.2,
                    ["bPSNR"] = 38.8,
                    ["ignoredNaN"] = double.NaN
                },
                VbiData = [0x12345, 0x80E001]
            };
        long oneFieldStart = (long)((int)(session.DecodeSampleRateHz / (JsonDouble(session.Parameters.SysParams, "FPS") * 2.0)) + 1);
        TbcDecodedField defaultField = BuildSyntheticTbcField(
            startSample: oneFieldStart,
            samples: new ushort[session.TbcFrameSpec.FieldSampleCount]);
        string jsonPath = Path.Combine(tempDirectory, "capture.tbc.json");

        TbcOutputMetadataWriter.WriteJson(session, [explicitField, defaultField], jsonPath);

        string defaultJson = File.ReadAllText(jsonPath);
        AssertFalse(defaultJson.Contains(Environment.NewLine + " ", StringComparison.Ordinal));
        AssertContains(defaultJson, "\"isSigned\":true,\"sampleRate\":0}");
        using JsonDocument document = JsonDocument.Parse(defaultJson);
        JsonElement pcmAudio = document.RootElement.GetProperty("pcmAudioParameters");
        AssertEqual(16, JsonInt(pcmAudio, "bits"));
        AssertTrue(pcmAudio.GetProperty("isLittleEndian").GetBoolean());
        AssertTrue(pcmAudio.GetProperty("isSigned").GetBoolean());
        AssertClose(0.0, JsonDouble(pcmAudio, "sampleRate"), 1e-12);
        JsonElement videoParameters = document.RootElement.GetProperty("videoParameters");
        AssertEqual(2, JsonInt(videoParameters, "numberOfSequentialFields"));
        AssertEqual(DecodeVersionInfo.Version, videoParameters.GetProperty("version").GetString());
        AssertFalse(string.IsNullOrWhiteSpace(videoParameters.GetProperty("osInfo").GetString()));
        AssertEqual("vhs_decode", videoParameters.GetProperty("gitBranch").GetString());
        AssertEqual("g4315520", videoParameters.GetProperty("gitCommit").GetString());
        AssertClose(session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(session.BlackIre)), JsonDouble(videoParameters, "black16bIre"), 1e-12);
        JsonElement fields = document.RootElement.GetProperty("fields");
        JsonElement first = fields[0];
        AssertFalse(first.TryGetProperty("detectedFirstField", out _));
        AssertFalse(first.TryGetProperty("isDuplicateField", out _));
        AssertClose(12.3, JsonDouble(first, "diskLoc"), 1e-12);
        AssertClose(27.513, JsonDouble(first, "medianBurstIRE"), 1e-12);
        AssertEqual(1, JsonInt(first, "fieldPhaseID"));
        JsonElement metrics = first.GetProperty("vitsMetrics");
        AssertClose(41.2, JsonDouble(metrics, "wSNR"), 1e-12);
        AssertClose(38.8, JsonDouble(metrics, "bPSNR"), 1e-12);
        AssertFalse(metrics.TryGetProperty("ignoredNaN", out _));
        JsonElement vbiData = first.GetProperty("vbi").GetProperty("vbiData");
        AssertEqual(2, vbiData.GetArrayLength());
        AssertEqual(0x12345, vbiData[0].GetInt32());
        AssertEqual(0x80E001, vbiData[1].GetInt32());

        JsonElement second = fields[1];
        AssertFalse(second.TryGetProperty("detectedFirstField", out _));
        AssertFalse(second.TryGetProperty("isDuplicateField", out _));
        AssertClose(1.0, JsonDouble(second, "diskLoc"), 1e-12);
        AssertClose(0.0, JsonDouble(second, "medianBurstIRE"), 1e-12);
        AssertEqual(1, JsonInt(second, "fieldPhaseID"));
        AssertEqual(2, JsonInt(second, "decodeFaults"));
        AssertTrue(second.TryGetProperty("vitsMetrics", out JsonElement secondMetrics));
        AssertEqual(JsonValueKind.Object, secondMetrics.ValueKind);
        AssertEqual(0, second.GetProperty("vbi").GetProperty("vbiData").GetArrayLength());

        string emptyMetricsJsonPath = Path.Combine(tempDirectory, "ld-empty-metrics.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            session,
            [BuildSyntheticTbcField(startSample: 0, samples: Array.Empty<ushort>())],
            emptyMetricsJsonPath);
        using JsonDocument emptyMetricsDocument = JsonDocument.Parse(File.ReadAllText(emptyMetricsJsonPath));
        JsonElement emptyMetrics = emptyMetricsDocument.RootElement.GetProperty("fields")[0].GetProperty("vitsMetrics");
        AssertEqual(JsonValueKind.Object, emptyMetrics.ValueKind);
        AssertEqual(0, JsonPropertyCount(emptyMetrics));
        string ldZeroNoiseJsonPath = Path.Combine(tempDirectory, "ld-zero-noise.tbc.json");
        ushort ldBlack = session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(0.0));
        TbcOutputMetadataWriter.WriteJson(
            session,
            [BuildSyntheticTbcField(
                startSample: 0,
                samples: Enumerable.Repeat(ldBlack, session.TbcFrameSpec.FieldSampleCount).ToArray())],
            ldZeroNoiseJsonPath);
        using JsonDocument ldZeroNoiseDocument = JsonDocument.Parse(File.ReadAllText(ldZeroNoiseJsonPath));
        AssertFalse(ldZeroNoiseDocument.RootElement.GetProperty("fields")[0]
            .GetProperty("vitsMetrics").TryGetProperty("bPSNR", out _));
        string sqliteEmptyDbPath = Path.Combine(tempDirectory, "ld-empty.tbc.db");
        TbcSqliteMetadataWriter.Write(
            session,
            [BuildSyntheticTbcField(startSample: 0, samples: Array.Empty<ushort>())],
            sqliteEmptyDbPath);
        AssertEqual(0L, SqliteLong(sqliteEmptyDbPath, "SELECT COUNT(*) FROM vits_metrics"));
        string roundedBurstDbPath = Path.Combine(tempDirectory, "ld-rounded-burst.tbc.db");
        TbcSqliteMetadataWriter.Write(session, [explicitField], roundedBurstDbPath);
        AssertClose(
            27.513,
            SqliteDouble(roundedBurstDbPath, "SELECT median_burst_ire FROM field_record WHERE field_id = 0"),
            1e-12);

        ushort[] metricSamples = new ushort[session.TbcFrameSpec.FieldSampleCount];
        (int whiteLine, double whiteStart, double whiteLength) = FirstVitsSlice(session.Parameters.SysParams, "LD_VITS_whitelocs");
        ushort whiteOutput = session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(100.0));
        PaintTbcMetricSlice(metricSamples, session, whiteLine, whiteStart, whiteLength, i => (ushort)(whiteOutput + (i % 2 == 0 ? -8 : 8)));
        (int blackLine, double blackStart, double blackLength) = FirstVitsSlice(session.Parameters.SysParams, "blacksnr_slice");
        ushort blackOutput = session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(0.0));
        PaintTbcMetricSlice(metricSamples, session, blackLine, blackStart, blackLength, i => (ushort)(blackOutput + (i % 2 == 0 ? -6 : 6)));
        string computedMetricsJsonPath = Path.Combine(tempDirectory, "computed-metrics.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            session,
            [BuildSyntheticTbcField(startSample: 0, samples: metricSamples)],
            computedMetricsJsonPath);
        using JsonDocument computedMetricsDocument = JsonDocument.Parse(File.ReadAllText(computedMetricsJsonPath));
        JsonElement computedMetrics = computedMetricsDocument.RootElement.GetProperty("fields")[0].GetProperty("vitsMetrics");
        AssertTrue(JsonDouble(computedMetrics, "wSNR") > 0.0);
        AssertTrue(JsonDouble(computedMetrics, "bPSNR") > 0.0);
        AssertFalse(computedMetrics.TryGetProperty("whiteIRE", out _));

        string phaseFaultJsonPath = Path.Combine(tempDirectory, "phase-fault.tbc.json");
        TbcDecodedField phaseOne = BuildSyntheticTbcField(
                startSample: 0,
                samples: new ushort[session.TbcFrameSpec.FieldSampleCount])
            with
            {
                FieldPhaseId = 1
            };
        TbcDecodedField phaseThree = BuildSyntheticTbcField(
                startSample: oneFieldStart,
                samples: new ushort[session.TbcFrameSpec.FieldSampleCount])
            with
            {
                FieldPhaseId = 3
            };
        TbcOutputMetadataWriter.WriteJson(session, [phaseOne, phaseThree], phaseFaultJsonPath);
        using JsonDocument phaseFaultDocument = JsonDocument.Parse(File.ReadAllText(phaseFaultJsonPath));
        JsonElement phaseFaultFields = phaseFaultDocument.RootElement.GetProperty("fields");
        AssertEqual(0, JsonInt(phaseFaultFields[0], "decodeFaults"));
        AssertEqual(2, JsonInt(phaseFaultFields[1], "decodeFaults"));

        DecodeSession ntscAudioSession = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--NTSC",
            "--noEFM",
            "--ntsc_audio_rate",
            "input.s16",
            Path.Combine(tempDirectory, "ntsc-audio")
        ]));
        string ntscAudioJsonPath = Path.Combine(tempDirectory, "ntsc-audio.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            ntscAudioSession,
            [BuildSyntheticTbcField(startSample: 0, samples: new ushort[ntscAudioSession.TbcFrameSpec.FieldSampleCount])],
            ntscAudioJsonPath);
        using JsonDocument ntscAudioDocument = JsonDocument.Parse(File.ReadAllText(ntscAudioJsonPath));
        double expectedNtscAudioRate = (1_000_000.0 / JsonDouble(ntscAudioSession.Parameters.SysParams, "line_period")) * 2.8;
        AssertClose(
            expectedNtscAudioRate,
            JsonDouble(ntscAudioDocument.RootElement.GetProperty("pcmAudioParameters"), "sampleRate"),
            1e-9);

        DecodeSession verboseSession = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--NTSC",
            "--noEFM",
            "--disable_analog_audio",
            "--verboseVITS",
            "input.s16",
            Path.Combine(tempDirectory, "verbose")
        ]));
        ushort normalLine19Code = verboseSession.VideoOutput.ConvertHz(verboseSession.VideoOutput.IreToHz(70.0));
        AssertFalse((bool)InvokePrivateStaticMethod(
            typeof(TbcVitsMetrics),
            "IsNtscLine19ColorGateValid",
            Enumerable.Repeat(normalLine19Code, 32).ToArray(),
            0,
            32)!);
        AssertTrue((bool)InvokePrivateStaticMethod(
            typeof(TbcVitsMetrics),
            "IsNtscLine19ColorGateValid",
            Enumerable.Repeat((ushort)70, 32).ToArray(),
            0,
            32)!);
        string verboseJsonPath = Path.Combine(tempDirectory, "verbose.tbc.json");
        ushort[] verboseFirstSamples = new ushort[verboseSession.TbcFrameSpec.FieldSampleCount];
        (int verboseWhiteLine, double verboseWhiteStart, double verboseWhiteLength) = FirstVitsSlice(verboseSession.Parameters.SysParams, "LD_VITS_whitelocs");
        ushort verboseWhiteOutput = verboseSession.VideoOutput.ConvertHz(verboseSession.VideoOutput.IreToHz(100.0));
        PaintTbcMetricSlice(verboseFirstSamples, verboseSession, verboseWhiteLine, verboseWhiteStart, verboseWhiteLength, i => (ushort)(verboseWhiteOutput + (i % 2 == 0 ? -8 : 8)));
        (int verboseBlackLine, double verboseBlackStart, double verboseBlackLength) = FirstVitsSlice(verboseSession.Parameters.SysParams, "blacksnr_slice");
        ushort verboseBlackOutput = verboseSession.VideoOutput.ConvertHz(verboseSession.VideoOutput.IreToHz(0.0));
        PaintTbcMetricSlice(verboseFirstSamples, verboseSession, verboseBlackLine, verboseBlackStart, verboseBlackLength, i => (ushort)(verboseBlackOutput + (i % 2 == 0 ? -6 : 6)));
        PaintTbcMetricSlice(verboseFirstSamples, verboseSession, 19, 0.0, 40.0, i => BuildNtscLine19ColorSample(verboseSession, i, phaseShift: 0));
        ushort verboseGreyOutput = verboseSession.VideoOutput.ConvertHz(verboseSession.VideoOutput.IreToHz(50.0));
        PaintTbcMetricSlice(verboseFirstSamples, verboseSession, 19, 36.0, 10.0, i => (ushort)(verboseGreyOutput + (i % 2 == 0 ? -7 : 7)));
        PaintTbcMetricSlice(verboseFirstSamples, verboseSession, 11, 15.0, 40.0, i => (ushort)(verboseWhiteOutput + (i % 2 == 0 ? -5 : 5)));
        ushort verboseBurstPrevious = verboseSession.VideoOutput.ConvertHz(verboseSession.VideoOutput.IreToHz(10.0));
        PaintTbcMetricSlice(verboseFirstSamples, verboseSession, 19, 5.5, 2.4, _ => verboseBurstPrevious);
        double[] verboseLineLocations = BuildPreTbcLineLocations(verboseSession);
        double[] verboseRawInput = new double[(int)Math.Ceiling(verboseLineLocations[^1] + JsonDouble(verboseSession.Parameters.SysParams, "line_period") * (verboseSession.DecodeSampleRateHz / 1_000_000.0))];
        double[] verbosePreTbcVideo = new double[verboseRawInput.Length];
        PaintPreTbcMetricSlice(
            verboseRawInput,
            verboseSession,
            verboseLineLocations,
            isFirstField: true,
            line: 19,
            startUsec: 36.0,
            lengthUsec: 10.0,
            delaySamples: (int)verboseSession.Filters.LdVideoWhiteOffset,
            sampleAt: i => i % 2 == 0 ? 30.0 : 36.0);
        PaintPreTbcMetricSlice(
            verboseRawInput,
            verboseSession,
            verboseLineLocations,
            isFirstField: true,
            line: verboseWhiteLine,
            startUsec: verboseWhiteStart,
            lengthUsec: verboseWhiteLength,
            delaySamples: (int)verboseSession.Filters.LdVideoWhiteOffset,
            sampleAt: i => i % 2 == 0 ? 20.0 : 24.48);
        PaintPreTbcMetricSlice(
            verboseRawInput,
            verboseSession,
            verboseLineLocations,
            isFirstField: true,
            line: verboseBlackLine,
            startUsec: verboseBlackStart,
            lengthUsec: verboseBlackLength,
            delaySamples: (int)verboseSession.Filters.LdVideoSyncOffset,
            sampleAt: i => i % 2 == 0 ? 8.0 : 14.52);
        PaintPreTbcMetricSlice(
            verbosePreTbcVideo,
            verboseSession,
            verboseLineLocations,
            isFirstField: true,
            line: verboseBlackLine,
            startUsec: verboseBlackStart,
            lengthUsec: verboseBlackLength,
            delaySamples: 0,
            sampleAt: _ => verboseSession.VideoOutput.IreToHz(7.5));

        ushort[] verboseSecondSamples = new ushort[verboseSession.TbcFrameSpec.FieldSampleCount];
        PaintTbcMetricSlice(verboseSecondSamples, verboseSession, 19, 0.0, 40.0, i => BuildNtscLine19ColorSample(verboseSession, i, phaseShift: 2));
        ushort verboseBurstCurrent = verboseSession.VideoOutput.ConvertHz(verboseSession.VideoOutput.IreToHz(30.0));
        PaintTbcMetricSlice(verboseSecondSamples, verboseSession, 19, 5.5, 2.4, _ => verboseBurstCurrent);
        TbcDecodedField cavFirst = BuildSyntheticTbcField(
                startSample: 0,
                samples: verboseFirstSamples,
                lineLocations: verboseLineLocations)
            with
            {
                RawInputSamples = verboseRawInput,
                PreTbcVideoSamples = verbosePreTbcVideo,
                VbiData = [0xF00123]
            };
        TbcDecodedField cavSecond = BuildSyntheticTbcField(
            startSample: oneFieldStart,
            samples: verboseSecondSamples);
        TbcDecodedField clvFirst = BuildSyntheticTbcField(
                startSample: oneFieldStart * 2,
                samples: new ushort[verboseSession.TbcFrameSpec.FieldSampleCount])
            with
            {
                VbiData = [0x8BE512, 0xF1DD23]
            };
        TbcDecodedField clvSecond = BuildSyntheticTbcField(
            startSample: oneFieldStart * 3,
            samples: new ushort[verboseSession.TbcFrameSpec.FieldSampleCount]);
        TbcOutputMetadataWriter.WriteJson(verboseSession, [cavFirst, cavSecond, clvFirst, clvSecond], verboseJsonPath);
        string verboseJson = File.ReadAllText(verboseJsonPath);
        AssertTrue(verboseJson.StartsWith(
            "{" + Environment.NewLine + "\"pcmAudioParameters\":{" + Environment.NewLine + "    \"bits\": 16",
            StringComparison.Ordinal));
        AssertTrue(verboseJson.Contains(Environment.NewLine + "\"videoParameters\":{", StringComparison.Ordinal));
        AssertTrue(verboseJson.Contains(
            Environment.NewLine + "\"fields\":[" + Environment.NewLine + "{" + Environment.NewLine + "    \"isFirstField\": true",
            StringComparison.Ordinal));
        AssertTrue(verboseJson.Contains("\"sampleRate\": 0", StringComparison.Ordinal));

        var floatMeanPreTbcVideo = new double[verboseRawInput.Length];
        PaintPreTbcMetricSlice(
            floatMeanPreTbcVideo,
            verboseSession,
            verboseLineLocations,
            isFirstField: true,
            line: verboseBlackLine,
            startUsec: verboseBlackStart,
            lengthUsec: verboseBlackLength,
            delaySamples: 0,
            sampleAt: i => i == 0
                ? verboseSession.VideoOutput.Ire0 - 0.5
                : verboseSession.VideoOutput.Ire0);
        string floatMeanJsonPath = Path.Combine(tempDirectory, "float-mean.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            verboseSession,
            [cavFirst with { PreTbcVideoSamples = floatMeanPreTbcVideo }, cavSecond],
            floatMeanJsonPath);
        string floatMeanJson = File.ReadAllText(floatMeanJsonPath);
        AssertTrue(floatMeanJson.Contains("\"blackLinePreTBCIRE\": 0.0", StringComparison.Ordinal));
        AssertFalse(floatMeanJson.Contains("\"blackLinePreTBCIRE\": -0.0", StringComparison.Ordinal));

        string pythonFloatJsonPath = Path.Combine(tempDirectory, "python-float.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            session,
            [BuildSyntheticTbcField(startSample: 0, samples: Array.Empty<ushort>()) with
            {
                VitsMetrics = new Dictionary<string, double>
                {
                    ["positiveZero"] = 0.0,
                    ["negativeZero"] = -0.0,
                    ["integerFloat"] = 1.0,
                    ["smallExponent"] = 1e-7
                }
            }],
            pythonFloatJsonPath);
        string pythonFloatJson = File.ReadAllText(pythonFloatJsonPath);
        AssertTrue(pythonFloatJson.Contains("\"positiveZero\":0.0", StringComparison.Ordinal));
        AssertTrue(pythonFloatJson.Contains("\"negativeZero\":-0.0", StringComparison.Ordinal));
        AssertTrue(pythonFloatJson.Contains("\"integerFloat\":1.0", StringComparison.Ordinal));
        AssertTrue(pythonFloatJson.Contains("\"smallExponent\":1e-07", StringComparison.Ordinal));
        using JsonDocument verboseDocument = JsonDocument.Parse(verboseJson);
        AssertEqual(4, JsonInt(verboseDocument.RootElement.GetProperty("videoParameters"), "numberOfSequentialFields"));
        JsonElement verboseFields = verboseDocument.RootElement.GetProperty("fields");
        AssertFalse(verboseFields[0].TryGetProperty("cavFrameNr", out _));
        AssertEqual(123, JsonInt(verboseFields[1], "cavFrameNr"));
        AssertEqual(((83 * 60) + 15) * 30 + 12, JsonInt(verboseFields[3], "cavFrameNr"));
        AssertEqual(83, JsonInt(verboseFields[3], "clvMinutes"));
        AssertEqual(15, JsonInt(verboseFields[3], "clvSeconds"));
        AssertEqual(12, JsonInt(verboseFields[3], "clvFrameNr"));
        JsonElement verboseFirstMetrics = verboseFields[0].GetProperty("vitsMetrics");
        AssertTrue(JsonDouble(verboseFirstMetrics, "ntscWhiteFlagSNR") > 0.0);
        double line19Phase = JsonDouble(verboseFirstMetrics, "ntscLine19ColorPhase");
        AssertTrue(line19Phase >= 0.0 && line19Phase < 360.0);
        AssertTrue(double.IsFinite(JsonDouble(verboseFirstMetrics, "ntscLine19ColorRawSNR")));
        AssertTrue(JsonDouble(verboseFirstMetrics, "greyPSNR") > 0.0);
        AssertClose(50.0, JsonDouble(verboseFirstMetrics, "greyIRE"), 0.2);
        AssertClose(3.0, JsonDouble(verboseFirstMetrics, "greyRFLevel"), 1e-12);
        AssertTrue(JsonDouble(verboseFirstMetrics, "wSNR") > 0.0);
        AssertClose(100.0, JsonDouble(verboseFirstMetrics, "whiteIRE"), 0.2);
        AssertClose(2.2, JsonDouble(verboseFirstMetrics, "whiteRFLevel"), 1e-12);
        AssertClose(7.5, JsonDouble(verboseFirstMetrics, "blackLinePreTBCIRE"), 1e-12);
        AssertClose(3.3, JsonDouble(verboseFirstMetrics, "blackLineRFLevel"), 1e-12);
        AssertClose(1.4554, JsonDouble(verboseFirstMetrics, "blackToWhiteRFRatio"), 1e-12);
        AssertClose(0.0, JsonDouble(verboseFirstMetrics, "blackLinePostTBCIRE"), 0.2);
        AssertTrue(JsonDouble(verboseFirstMetrics, "bPSNR") > 0.0);
        AssertStringSequence(
            [
                "ntscWhiteFlagSNR",
                "ntscLine19ColorPhase",
                "ntscLine19ColorRawSNR",
                "greyPSNR",
                "greyIRE",
                "greyRFLevel",
                "wSNR",
                "whiteIRE",
                "whiteRFLevel",
                "blackLineRFLevel",
                "blackLinePreTBCIRE",
                "blackLinePostTBCIRE",
                "bPSNR",
                "blackToWhiteRFRatio"
            ],
            verboseFirstMetrics.EnumerateObject().Select(property => property.Name).ToArray());
        JsonElement verboseSecondMetrics = verboseFields[1].GetProperty("vitsMetrics");
        AssertTrue(JsonDouble(verboseSecondMetrics, "ntscLine19Burst70IRE") > 0.0);
        AssertTrue(double.IsFinite(JsonDouble(verboseSecondMetrics, "ntscLine19Color3DRawSNR")));
        AssertClose(0.0, JsonDouble(verboseSecondMetrics, "ntscLine19Burst0IRE"), 0.0);
        AssertStringSequence(
            [
                "ntscLine19ColorPhase",
                "ntscLine19ColorRawSNR",
                "greyPSNR",
                "greyIRE",
                "ntscLine19Burst70IRE",
                "ntscLine19Color3DRawSNR",
                "ntscLine19Burst0IRE",
                "blackLinePostTBCIRE",
                "bPSNR"
            ],
            verboseSecondMetrics.EnumerateObject().Select(property => property.Name).ToArray());
        AssertFalse(verboseFields[3].GetProperty("vitsMetrics").TryGetProperty("ntscLine19Burst0IRE", out _));

        DecodeSession verbosePalSession = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--PAL",
            "--noEFM",
            "--disable_analog_audio",
            "--verboseVITS",
            "input.s16",
            Path.Combine(tempDirectory, "verbose-pal")
        ]));
        ushort[] verbosePalFirstSamples = new ushort[verbosePalSession.TbcFrameSpec.FieldSampleCount];
        ushort verbosePalGreyOutput = verbosePalSession.VideoOutput.ConvertHz(verbosePalSession.VideoOutput.IreToHz(50.0));
        PaintTbcMetricSlice(verbosePalFirstSamples, verbosePalSession, 13, 20.2, 3.0, i => (ushort)(verbosePalGreyOutput + (i % 2 == 0 ? -5 : 5)));
        ushort[] verbosePalSecondSamples = new ushort[verbosePalSession.TbcFrameSpec.FieldSampleCount];
        PaintTbcMetricSlice(verbosePalSecondSamples, verbosePalSession, 13, 36.0, 20.0, i => (ushort)(verbosePalGreyOutput + (i % 2 == 0 ? -5 : 5)));
        string verbosePalJsonPath = Path.Combine(tempDirectory, "verbose-pal.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            verbosePalSession,
            [
                BuildSyntheticTbcField(startSample: 0, samples: verbosePalFirstSamples),
                BuildSyntheticTbcField(startSample: 1, samples: verbosePalSecondSamples)
            ],
            verbosePalJsonPath);
        using JsonDocument verbosePalDocument = JsonDocument.Parse(File.ReadAllText(verbosePalJsonPath));
        JsonElement verbosePalFields = verbosePalDocument.RootElement.GetProperty("fields");
        JsonElement verbosePalFirstMetrics = verbosePalFields[0].GetProperty("vitsMetrics");
        AssertTrue(JsonDouble(verbosePalFirstMetrics, "greyPSNR") > 0.0);
        AssertClose(50.0, JsonDouble(verbosePalFirstMetrics, "greyIRE"), 0.2);
        JsonElement verbosePalSecondMetrics = verbosePalFields[1].GetProperty("vitsMetrics");
        double expectedPalBurst50Level = Math.Round(
            5.0 / verbosePalSession.VideoOutput.OutputScale,
            3,
            MidpointRounding.ToEven);
        AssertClose(expectedPalBurst50Level, JsonDouble(verbosePalSecondMetrics, "palVITSBurst50Level"), 0.0);
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC metadata writer matches NumPy float64 standard deviation")]
public void TbcMetadataWriterMatchesNumpyFloat64StandardDeviation()
{
    double repeatedValue = BitConverter.UInt64BitsToDouble(0x40605381BDD2B899UL);
    double[] repeatedValues = Enumerable.Repeat(repeatedValue, 887).ToArray();
    double standardDeviation = TbcVitsMetrics.StandardDeviationNumpyFloat64(repeatedValues);
    AssertEqual(0x3D20000000000000UL, BitConverter.DoubleToUInt64Bits(standardDeviation));

    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
            "--pal",
            "--clamp_agc",
            "--agc_set_gain",
            "1.25",
            "input.s16",
            Path.Combine(tempDirectory, "clamped")
        ]));
        string jsonPath = Path.Combine(tempDirectory, "clamped.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            session,
            [BuildSyntheticTbcField(
                startSample: 0,
                samples: Enumerable.Repeat(ushort.MaxValue, session.TbcFrameSpec.FieldSampleCount).ToArray())],
            jsonPath);

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(jsonPath));
        JsonElement metrics = document.RootElement.GetProperty("fields")[0].GetProperty("vitsMetrics");
        AssertClose(310.9, JsonDouble(metrics, "bPSNR"), 0.0);
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC metadata writer emits CVBS upstream fields")]
public void TbcMetadataWriterEmitsCvbsUpstreamFields()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
            "--palm",
            "input.u8",
            Path.Combine(tempDirectory, "capture")
        ]));

        ushort[] samples = new ushort[session.TbcFrameSpec.FieldSampleCount];
        (int whiteLine, double whiteStart, double whiteLength) = FirstVitsSlice(session.Parameters.SysParams, "LD_VITS_whitelocs");
        ushort whiteOutput = session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(100.0));
        PaintTbcMetricSlice(samples, session, whiteLine, whiteStart, whiteLength, i => (ushort)(whiteOutput + (i % 2 == 0 ? -8 : 8)));
        (int blackLine, double blackStart, double blackLength) = FirstVitsSlice(session.Parameters.SysParams, "blacksnr_slice");
        ushort blackOutput = session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(0.0));
        PaintTbcMetricSlice(samples, session, blackLine, blackStart, blackLength, i => (ushort)(blackOutput + (i % 2 == 0 ? -6 : 6)));

        TbcDecodedField field = BuildSyntheticTbcField(startSample: 0, samples: samples)
            with
            {
                MedianBurstIre = double.NaN,
                VbiData = [0x123456]
            };
        string jsonPath = Path.Combine(tempDirectory, "capture.tbc.json");

        TbcOutputMetadataWriter.WriteJson(session, [field], jsonPath);

        string compactJson = File.ReadAllText(jsonPath);
        AssertTrue(compactJson.StartsWith("{\"pcmAudioParameters\":", StringComparison.Ordinal));
        AssertFalse(compactJson.Contains(Environment.NewLine + " ", StringComparison.Ordinal));
        AssertTrue(compactJson.Contains(
            "\"fields\":[{\"isFirstField\":true,\"syncConf\":100,\"seqNo\":1,\"diskLoc\":0.0,\"fileLoc\":0,\"medianBurstIRE\":0.0",
            StringComparison.Ordinal));

        using JsonDocument document = JsonDocument.Parse(compactJson);
        JsonElement pcmAudio = document.RootElement.GetProperty("pcmAudioParameters");
        AssertEqual(16, JsonInt(pcmAudio, "bits"));
        AssertTrue(pcmAudio.GetProperty("isLittleEndian").GetBoolean());
        AssertTrue(pcmAudio.GetProperty("isSigned").GetBoolean());
        AssertClose(0.0, JsonDouble(pcmAudio, "sampleRate"), 1e-12);
        JsonElement video = document.RootElement.GetProperty("videoParameters");
        AssertEqual(1, JsonInt(video, "numberOfSequentialFields"));
        AssertEqual(DecodeVersionInfo.Version, video.GetProperty("version").GetString());
        AssertFalse(string.IsNullOrWhiteSpace(video.GetProperty("osInfo").GetString()));
        AssertEqual("vhs_decode", video.GetProperty("gitBranch").GetString());
        AssertEqual("g4315520", video.GetProperty("gitCommit").GetString());
        AssertEqual("PAL-M", video.GetProperty("system").GetString());
        AssertFalse(video.TryGetProperty("decoder", out _));
        AssertFalse(video.TryGetProperty("tapeFormat", out _));
        AssertClose(
            session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(session.BlackIre)),
            JsonDouble(video, "black16bIre"),
            1e-12);
        AssertClose(
            session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(100.0)),
            JsonDouble(video, "white16bIre"),
            1e-12);

        JsonElement fieldInfo = document.RootElement.GetProperty("fields")[0];
        AssertClose(0.0, JsonDouble(fieldInfo, "diskLoc"), 1e-12);
        AssertClose(0.0, JsonDouble(fieldInfo, "medianBurstIRE"), 1e-12);
        AssertEqual(0, JsonInt(fieldInfo, "fieldPhaseID"));
        AssertEqual(0, JsonInt(fieldInfo, "decodeFaults"));
        AssertFalse(fieldInfo.TryGetProperty("audioSamples", out _));
        AssertFalse(fieldInfo.TryGetProperty("detectedFirstField", out _));
        AssertFalse(fieldInfo.TryGetProperty("isDuplicateField", out _));
        JsonElement metrics = fieldInfo.GetProperty("vitsMetrics");
        AssertTrue(JsonDouble(metrics, "wSNR") > 0.0);
        AssertTrue(JsonDouble(metrics, "bPSNR") > 0.0);
        JsonElement vbiData = fieldInfo.GetProperty("vbi").GetProperty("vbiData");
        AssertEqual(1, vbiData.GetArrayLength());
        AssertEqual(0x123456, vbiData[0].GetInt32());

        string palmDbPath = Path.Combine(tempDirectory, "palm.tbc.db");
        AssertThrows<SqliteException>(() => TbcSqliteMetadataWriter.Write(session, [field], palmDbPath));

        DecodeSession dbSession = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
            "--ntsc",
            "input.u8",
            Path.Combine(tempDirectory, "db-capture")
        ]));
        TbcDecodedField dbField = BuildSyntheticTbcField(
                startSample: 0,
                samples: new ushort[dbSession.TbcFrameSpec.FieldSampleCount])
            with
            {
                MedianBurstIre = 12.345,
                VbiData = [0x123456],
                VitsMetrics = new Dictionary<string, double>
                {
                    ["wSNR"] = 12.5,
                    ["bPSNR"] = 9.75
                }
            };
        string dbPath = Path.Combine(tempDirectory, "capture.tbc.db");
        TbcSqliteMetadataWriter.Write(dbSession, [dbField], dbPath);
        AssertEqual(1L, SqliteLong(dbPath, "SELECT capture_id FROM capture"));
        AssertEqual(0L, SqliteLong(dbPath, "SELECT capture_id FROM field_record WHERE field_id = 0"));
        AssertEqual(0L, SqliteLong(dbPath, "SELECT capture_id FROM vits_metrics WHERE field_id = 0"));
        AssertEqual(0L, SqliteLong(dbPath, "SELECT capture_id FROM vbi WHERE field_id = 0"));
        AssertEqual(1L, SqliteLong(dbPath, "SELECT audio_samples IS NULL FROM field_record WHERE field_id = 0"));
        AssertEqual(1L, SqliteLong(dbPath, "SELECT efm_t_values IS NULL FROM field_record WHERE field_id = 0"));
        AssertEqual(1L, SqliteLong(dbPath, "SELECT median_burst_ire IS NULL FROM field_record WHERE field_id = 0"));

        long cvbsFieldSamples = ((long)(dbSession.DecodeSampleRateHz
            / (JsonDouble(dbSession.Parameters.SysParams, "FPS") * 2.0))) + 1;
        string ntscPhasePath = Path.Combine(tempDirectory, "ntsc-phase.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            dbSession,
            [
                BuildSyntheticTbcField(0, Array.Empty<ushort>()),
                BuildSyntheticTbcField(cvbsFieldSamples, Array.Empty<ushort>())
            ],
            ntscPhasePath);
        using JsonDocument ntscPhaseDocument = JsonDocument.Parse(File.ReadAllText(ntscPhasePath));
        JsonElement ntscPhaseFields = ntscPhaseDocument.RootElement.GetProperty("fields");
        AssertEqual(1, JsonInt(ntscPhaseFields[0], "fieldPhaseID"));
        AssertEqual(1, JsonInt(ntscPhaseFields[1], "fieldPhaseID"));
        AssertEqual(2, JsonInt(ntscPhaseFields[1], "decodeFaults"));

        DecodeSession palSession = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
            "--pal",
            "input.u8",
            Path.Combine(tempDirectory, "pal-phase")
        ]));
        string palPhasePath = Path.Combine(tempDirectory, "pal-phase.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            palSession,
            [
                BuildSyntheticTbcField(0, Array.Empty<ushort>()),
                BuildSyntheticTbcField(1, Array.Empty<ushort>())
            ],
            palPhasePath);
        using JsonDocument palPhaseDocument = JsonDocument.Parse(File.ReadAllText(palPhasePath));
        JsonElement palPhaseFields = palPhaseDocument.RootElement.GetProperty("fields");
        AssertEqual(1, JsonInt(palPhaseFields[0], "fieldPhaseID"));
        AssertEqual(2, JsonInt(palPhaseFields[1], "fieldPhaseID"));
        AssertEqual(0, JsonInt(palPhaseFields[1], "decodeFaults"));

        string explicitPalPhasePath = Path.Combine(tempDirectory, "pal-explicit-phase.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            palSession,
            [
                BuildSyntheticTbcField(0, Array.Empty<ushort>()) with { FieldPhaseId = 7 },
                BuildSyntheticTbcField(1, Array.Empty<ushort>()) with { FieldPhaseId = 2 }
            ],
            explicitPalPhasePath);
        using JsonDocument explicitPalPhaseDocument = JsonDocument.Parse(File.ReadAllText(explicitPalPhasePath));
        JsonElement explicitPalPhaseFields = explicitPalPhaseDocument.RootElement.GetProperty("fields");
        AssertEqual(7, JsonInt(explicitPalPhaseFields[0], "fieldPhaseID"));
        AssertEqual(2, JsonInt(explicitPalPhaseFields[1], "fieldPhaseID"));
        AssertEqual(2, JsonInt(explicitPalPhaseFields[1], "decodeFaults"));
        AssertContains(
            File.ReadAllText(Path.Combine(tempDirectory, "pal-phase.log")),
            " - lddecode - WARNING - At field #1, Field phaseID sequence mismatch (7->2) (player may be paused)");

        string sequencedDbPath = Path.Combine(tempDirectory, "sequenced.tbc.db");
        TbcSqliteMetadataWriter.Write(
            dbSession,
            [dbField],
            sequencedDbPath,
            [new TbcFieldOrderDecision(
                SeqNo: 7,
                IsFirstField: true,
                DetectedFirstField: true,
                IsDuplicateField: false,
                WriteField: true,
                SyncConfidence: 100,
                DecodeFaults: 0)]);
        AssertEqual(6L, SqliteLong(sequencedDbPath, "SELECT field_id FROM field_record"));

        string emptyMetricsJsonPath = Path.Combine(tempDirectory, "empty-metrics.tbc.json");
        TbcOutputMetadataWriter.WriteJson(
            session,
            [BuildSyntheticTbcField(startSample: 0, samples: Array.Empty<ushort>())],
            emptyMetricsJsonPath);
        using JsonDocument emptyMetricsDocument = JsonDocument.Parse(File.ReadAllText(emptyMetricsJsonPath));
        JsonElement emptyMetrics = emptyMetricsDocument.RootElement.GetProperty("fields")[0].GetProperty("vitsMetrics");
        AssertEqual(JsonValueKind.Object, emptyMetrics.ValueKind);
        AssertEqual(0, JsonPropertyCount(emptyMetrics));
        string cvbsZeroNoiseJsonPath = Path.Combine(tempDirectory, "cvbs-zero-noise.tbc.json");
        ushort cvbsBlack = session.VideoOutput.ConvertHz(session.VideoOutput.IreToHz(0.0));
        TbcOutputMetadataWriter.WriteJson(
            session,
            [BuildSyntheticTbcField(
                startSample: 0,
                samples: Enumerable.Repeat(cvbsBlack, session.TbcFrameSpec.FieldSampleCount).ToArray())],
            cvbsZeroNoiseJsonPath);
        using JsonDocument cvbsZeroNoiseDocument = JsonDocument.Parse(File.ReadAllText(cvbsZeroNoiseJsonPath));
        AssertClose(
            0.0,
            JsonDouble(cvbsZeroNoiseDocument.RootElement.GetProperty("fields")[0].GetProperty("vitsMetrics"), "bPSNR"),
            0.0);
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine applies field-order writes")]
public void TbcFieldSequenceEngineAppliesFieldOrderWrites()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        DecodeSession duplicateSession = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--orc",
            "--field_order_action",
            "duplicate",
            "input.u8",
            Path.Combine(tempDirectory, "duplicate.tbc")
        ]));
        DecodeSession dropSession = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--field_order_action",
            "drop",
            "input.u8",
            Path.Combine(tempDirectory, "drop.tbc")
        ]));

        TbcDecodedField[] fields =
        [
            BuildSequenceField(duplicateSession, FieldStart(duplicateSession, 0.0), 0x1111, true, 0xA111),
            BuildSequenceField(duplicateSession, FieldStart(duplicateSession, 1.0), 0x2222, false, 0xA222),
            BuildSequenceField(duplicateSession, FieldStart(duplicateSession, 2.0), 0x3333, true, 0xA333),
            BuildSequenceField(duplicateSession, FieldStart(duplicateSession, 3.0), 0x4444, true, 0xA444),
            BuildSequenceField(duplicateSession, FieldStart(duplicateSession, 4.0), 0x5555, false, 0xA555)
        ];

        var engine = new TbcFieldSequenceDecodeEngine();
        TbcFieldSequenceDecodeResult duplicateResult = engine.WriteDecodedFields(duplicateSession, fields);
        AssertTrue(duplicateResult.Success);
        AssertEqual(duplicateSession.TbcFrameSpec.FieldSampleCount * 12L, new FileInfo(duplicateResult.Paths!.TbcPath).Length);
        byte[] duplicateBytes = File.ReadAllBytes(duplicateResult.Paths.TbcPath);
        AssertFieldFirstSample(duplicateBytes, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 0, expected: 0x1111);
        AssertFieldFirstSample(duplicateBytes, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 1, expected: 0x2222);
        AssertFieldFirstSample(duplicateBytes, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 2, expected: 0x3333);
        AssertFieldFirstSample(duplicateBytes, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 3, expected: 0x2222);
        AssertFieldFirstSample(duplicateBytes, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 4, expected: 0x4444);
        AssertFieldFirstSample(duplicateBytes, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 5, expected: 0x5555);
        AssertEqual(Path.Combine(tempDirectory, "duplicate.tbc.tbcc"), duplicateResult.Paths.ChromaPath);
        AssertEqual(duplicateSession.TbcFrameSpec.FieldSampleCount * 12L, new FileInfo(duplicateResult.Paths.ChromaPath!).Length);
        byte[] duplicateChroma = File.ReadAllBytes(duplicateResult.Paths.ChromaPath!);
        AssertFieldFirstSample(duplicateChroma, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 0, expected: 0xA111);
        AssertFieldFirstSample(duplicateChroma, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 1, expected: 0xA222);
        AssertFieldFirstSample(duplicateChroma, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 2, expected: 0xA333);
        AssertFieldFirstSample(duplicateChroma, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 3, expected: 0xA222);
        AssertFieldFirstSample(duplicateChroma, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 4, expected: 0xA444);
        AssertFieldFirstSample(duplicateChroma, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 5, expected: 0xA555);

        using JsonDocument duplicateJson = JsonDocument.Parse(File.ReadAllText(duplicateResult.Paths.JsonPath));
        JsonElement duplicateFields = duplicateJson.RootElement.GetProperty("fields");
        AssertEqual(6, duplicateFields.GetArrayLength());
        AssertEqual(2, JsonInt(duplicateFields[3], "seqNo"));
        AssertEqual(4, JsonInt(duplicateFields[4], "seqNo"));
        AssertTrue(duplicateFields[4].GetProperty("isDuplicateField").GetBoolean());
        AssertEqual(6, JsonInt(duplicateFields[5], "seqNo"));

        TbcFieldSequenceDecodeResult dropResult = engine.WriteDecodedFields(dropSession, fields);
        AssertTrue(dropResult.Success);
        AssertEqual(dropSession.TbcFrameSpec.FieldSampleCount * 8L, new FileInfo(dropResult.Paths!.TbcPath).Length);
        byte[] dropBytes = File.ReadAllBytes(dropResult.Paths.TbcPath);
        AssertFieldFirstSample(dropBytes, dropSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 0, expected: 0x1111);
        AssertFieldFirstSample(dropBytes, dropSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 1, expected: 0x2222);
        AssertFieldFirstSample(dropBytes, dropSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 2, expected: 0x3333);
        AssertFieldFirstSample(dropBytes, dropSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 3, expected: 0x5555);

        using JsonDocument dropJson = JsonDocument.Parse(File.ReadAllText(dropResult.Paths.JsonPath));
        JsonElement dropFields = dropJson.RootElement.GetProperty("fields");
        AssertEqual(4, dropFields.GetArrayLength());
        AssertEqual(3, JsonInt(dropFields[2], "seqNo"));
        AssertEqual(4, JsonInt(dropFields[3], "seqNo"));

        DecodeSession ldSession = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--NTSC",
            "--noEFM",
            "--disable_analog_audio",
            "input.s16",
            Path.Combine(tempDirectory, "ld-close.tbc")
        ]));
        TbcDecodedField[] ldCloseFields =
        [
            BuildSequenceField(ldSession, FieldStart(ldSession, 0.0), 0x1111, true),
            BuildSequenceField(ldSession, FieldStart(ldSession, 1.0), 0x2222, true)
        ];

        TbcFieldSequenceDecodeResult ldCloseResult = engine.WriteDecodedFields(ldSession, ldCloseFields);
        AssertTrue(ldCloseResult.Success);
        AssertEqual(ldSession.TbcFrameSpec.FieldSampleCount * 4L, new FileInfo(ldCloseResult.Paths!.TbcPath).Length);
        using JsonDocument ldCloseJson = JsonDocument.Parse(File.ReadAllText(ldCloseResult.Paths.JsonPath));
        JsonElement ldCloseJsonFields = ldCloseJson.RootElement.GetProperty("fields");
        AssertEqual(2, ldCloseJsonFields.GetArrayLength());
        AssertTrue(ldCloseJsonFields[0].GetProperty("isFirstField").GetBoolean());
        AssertFalse(ldCloseJsonFields[1].GetProperty("isFirstField").GetBoolean());
        AssertEqual(10, JsonInt(ldCloseJsonFields[1], "syncConf"));
        AssertEqual(3, JsonInt(ldCloseJsonFields[1], "decodeFaults"));

        DecodeSession ldSkippedSession = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--NTSC",
            "--noEFM",
            "--disable_analog_audio",
            "input.s16",
            Path.Combine(tempDirectory, "ld-skipped.tbc")
        ]));
        TbcDecodedField[] ldSkippedFields =
        [
            BuildSequenceField(ldSkippedSession, FieldStart(ldSkippedSession, 0.0), 0x1111, true) with { FieldPhaseId = 1 },
            BuildSequenceField(ldSkippedSession, FieldStart(ldSkippedSession, 1.0), 0x2222, false) with { FieldPhaseId = 2 },
            BuildSequenceField(ldSkippedSession, FieldStart(ldSkippedSession, 2.0), 0x3333, true) with { FieldPhaseId = 3 },
            BuildSequenceField(ldSkippedSession, FieldStart(ldSkippedSession, 3.4), 0x4444, true) with { FieldPhaseId = 4 }
        ];

        TbcFieldSequenceDecodeResult ldSkippedResult = engine.WriteDecodedFields(ldSkippedSession, ldSkippedFields);
        AssertTrue(ldSkippedResult.Success);
        AssertEqual(ldSkippedSession.TbcFrameSpec.FieldSampleCount * 10L, new FileInfo(ldSkippedResult.Paths!.TbcPath).Length);
        byte[] ldSkippedBytes = File.ReadAllBytes(ldSkippedResult.Paths.TbcPath);
        AssertFieldFirstSample(ldSkippedBytes, ldSkippedSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 0, expected: 0x1111);
        AssertFieldFirstSample(ldSkippedBytes, ldSkippedSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 1, expected: 0x2222);
        AssertFieldFirstSample(ldSkippedBytes, ldSkippedSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 2, expected: 0x3333);
        AssertFieldFirstSample(ldSkippedBytes, ldSkippedSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 3, expected: 0x2222);
        AssertFieldFirstSample(ldSkippedBytes, ldSkippedSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 4, expected: 0x4444);
        using JsonDocument ldSkippedJson = JsonDocument.Parse(File.ReadAllText(ldSkippedResult.Paths.JsonPath));
        JsonElement ldSkippedJsonFields = ldSkippedJson.RootElement.GetProperty("fields");
        AssertEqual(5, ldSkippedJsonFields.GetArrayLength());
        AssertEqual(ldSkippedJsonFields[1].GetRawText(), ldSkippedJsonFields[3].GetRawText());
        AssertEqual(4, JsonInt(ldSkippedJsonFields[4], "seqNo"));
        AssertEqual(0, JsonInt(ldSkippedJsonFields[4], "syncConf"));
        AssertFalse(ldSkippedJsonFields[4].TryGetProperty("decodeFaults", out _));
        AssertFalse(ldSkippedJsonFields[4].TryGetProperty("vitsMetrics", out _));
        AssertFalse(ldSkippedJsonFields[4].TryGetProperty("vbi", out _));
        AssertTrue(ldSkippedJsonFields[4].TryGetProperty("audioSamples", out _));
        AssertTrue(ldSkippedJsonFields[4].TryGetProperty("efmTValues", out _));
        AssertEqual(1L, SqliteLong(ldSkippedResult.Paths.DbPath!, "SELECT decode_faults IS NULL FROM field_record WHERE field_id = 3"));
        AssertEqual(1L, SqliteLong(ldSkippedResult.Paths.DbPath!, "SELECT decode_faults IS NULL FROM field_record WHERE field_id = 4"));
        AssertEqual(0L, SqliteLong(ldSkippedResult.Paths.DbPath!, "SELECT COUNT(*) FROM vits_metrics WHERE field_id = 4"));
        AssertEqual(0L, SqliteLong(ldSkippedResult.Paths.DbPath!, "SELECT COUNT(*) FROM vbi WHERE field_id = 4"));

        DecodeSession detectSession = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "input.u8",
            Path.Combine(tempDirectory, "detect-state")
        ]));
        TbcDecodedField[] detectFields =
        [
            BuildSequenceField(detectSession, FieldStart(detectSession, 0.0), 0x1000, false),
            BuildSequenceField(detectSession, FieldStart(detectSession, 1.0), 0x1111, true),
            BuildSequenceField(detectSession, FieldStart(detectSession, 2.0), 0x2222, true),
            BuildSequenceField(detectSession, FieldStart(detectSession, 3.0), 0x3333, true),
            BuildSequenceField(detectSession, FieldStart(detectSession, 4.0), 0x4444, false),
            BuildSequenceField(detectSession, FieldStart(detectSession, 5.5), 0x5555, false)
        ];

        TbcFieldSequenceDecodeResult detectResult = engine.WriteDecodedFields(detectSession, detectFields);
        AssertEqual(4, detectResult.WrittenFieldCount);
        byte[] detectBytes = File.ReadAllBytes(detectResult.Paths!.TbcPath);
        AssertFieldFirstSample(detectBytes, detectSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 0, expected: 0x1111);
        AssertFieldFirstSample(detectBytes, detectSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 1, expected: 0x4444);
        AssertFieldFirstSample(detectBytes, detectSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 2, expected: 0x3333);
        AssertFieldFirstSample(detectBytes, detectSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 3, expected: 0x5555);
        using JsonDocument detectJson = JsonDocument.Parse(File.ReadAllText(detectResult.Paths.JsonPath));
        JsonElement detectJsonFields = detectJson.RootElement.GetProperty("fields");
        AssertEqual(4, detectJsonFields.GetArrayLength());
        AssertEqual(2, JsonInt(detectJsonFields[2], "seqNo"));
        AssertEqual(3, JsonInt(detectJsonFields[3], "seqNo"));

        DecodeSession ldRawOrderSession = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--NTSC",
            "--noEFM",
            "--disable_analog_audio",
            "input.s16",
            Path.Combine(tempDirectory, "ld-raw-order")
        ]));
        TbcDecodedField[] ldRawOrderFields =
        [
            BuildSequenceField(ldRawOrderSession, FieldStart(ldRawOrderSession, 0.0), 0x1111, true),
            BuildSequenceField(ldRawOrderSession, FieldStart(ldRawOrderSession, 1.0), 0x2222, false),
            BuildSequenceField(ldRawOrderSession, FieldStart(ldRawOrderSession, 2.0), 0x3333, true),
            BuildSequenceField(ldRawOrderSession, FieldStart(ldRawOrderSession, 3.0), 0x4444, true),
            BuildSequenceField(ldRawOrderSession, FieldStart(ldRawOrderSession, 4.4), 0x5555, false)
        ];

        TbcFieldSequenceDecodeResult ldRawOrderResult = engine.WriteDecodedFields(ldRawOrderSession, ldRawOrderFields);
        AssertEqual(6, ldRawOrderResult.WrittenFieldCount);
        byte[] ldRawOrderBytes = File.ReadAllBytes(ldRawOrderResult.Paths!.TbcPath);
        AssertFieldFirstSample(ldRawOrderBytes, ldRawOrderSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 0, expected: 0x1111);
        AssertFieldFirstSample(ldRawOrderBytes, ldRawOrderSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 1, expected: 0x2222);
        AssertFieldFirstSample(ldRawOrderBytes, ldRawOrderSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 2, expected: 0x3333);
        AssertFieldFirstSample(ldRawOrderBytes, ldRawOrderSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 3, expected: 0x4444);
        AssertFieldFirstSample(ldRawOrderBytes, ldRawOrderSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 4, expected: 0x4444);
        AssertFieldFirstSample(ldRawOrderBytes, ldRawOrderSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 5, expected: 0x5555);
        using JsonDocument ldRawOrderJson = JsonDocument.Parse(File.ReadAllText(ldRawOrderResult.Paths.JsonPath));
        JsonElement ldRawOrderJsonFields = ldRawOrderJson.RootElement.GetProperty("fields");
        AssertFalse(ldRawOrderJsonFields[5].TryGetProperty("decodeFaults", out _));
        AssertFalse(ldRawOrderJsonFields[5].TryGetProperty("vitsMetrics", out _));
        AssertFalse(ldRawOrderJsonFields[5].TryGetProperty("vbi", out _));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC streaming metadata reuses LD filler field info")]
public void TbcStreamingMetadataReusesLdFillerFieldInfo()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--NTSC",
            "--noEFM",
            "--disable_analog_audio",
            "input.s16",
            Path.Combine(tempDirectory, "ld-streaming")
        ]));
        TbcDecodedField[] fields =
        [
            BuildSequenceField(session, FieldStart(session, 0.0), 0x1111, true) with { FieldPhaseId = 1 },
            BuildSequenceField(session, FieldStart(session, 1.0), 0x2222, false) with { FieldPhaseId = 2 },
            BuildSequenceField(session, FieldStart(session, 2.0), 0x3333, true) with { FieldPhaseId = 3 },
            BuildSequenceField(session, FieldStart(session, 3.4), 0x4444, true) with { FieldPhaseId = 4 }
        ];

        TbcDecodedField? ReadField(DecodeSession _, Stream __, long ___, int ____, int fieldNumber)
            => fieldNumber < fields.Length ? fields[fieldNumber] : null;

        TbcFieldSequenceDecodeResult result = new TbcFieldSequenceDecodeEngine(readField: ReadField)
            .TryDecodeAndWrite(session, Stream.Null);

        AssertTrue(result.Success);
        AssertEqual(5, result.WrittenFieldCount);
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(result.Paths!.JsonPath));
        JsonElement outputFields = document.RootElement.GetProperty("fields");
        AssertEqual(5, outputFields.GetArrayLength());
        AssertEqual(outputFields[1].GetRawText(), outputFields[3].GetRawText());
        AssertEqual(
            1L,
            SqliteLong(result.Paths.DbPath!, "SELECT decode_faults IS NULL FROM field_record WHERE field_id = 3"));
        AssertFalse(
            File.ReadAllText(session.OutputBase + ".log")
                .Contains("Field phaseID sequence mismatch (3->2)", StringComparison.Ordinal));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine applies CVBS LD-style field-order writes")]
public void TbcFieldSequenceEngineAppliesCvbsLdStyleFieldOrderWrites()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
            "--pal",
            "input.s16",
            Path.Combine(tempDirectory, "cvbs-order")
        ]));
        TbcDecodedField[] fields =
        [
            BuildSequenceField(session, FieldStart(session, 0.0), 0x1111, true) with { FieldPhaseId = 1 },
            BuildSequenceField(session, FieldStart(session, 1.0), 0x2222, true) with { FieldPhaseId = 2 },
            BuildSequenceField(session, FieldStart(session, 2.4), 0x3333, false) with { FieldPhaseId = 3 }
        ];

        var engine = new TbcFieldSequenceDecodeEngine();
        TbcFieldSequenceDecodeResult result = engine.WriteDecodedFields(session, fields);

        AssertTrue(result.Success);
        AssertEqual(4, result.WrittenFieldCount);
        byte[] bytes = File.ReadAllBytes(result.Paths!.TbcPath);
        AssertFieldFirstSample(bytes, session.TbcFrameSpec.FieldSampleCount, fieldIndex: 0, expected: 0x1111);
        AssertFieldFirstSample(bytes, session.TbcFrameSpec.FieldSampleCount, fieldIndex: 1, expected: 0x2222);
        AssertFieldFirstSample(bytes, session.TbcFrameSpec.FieldSampleCount, fieldIndex: 2, expected: 0x2222);
        AssertFieldFirstSample(bytes, session.TbcFrameSpec.FieldSampleCount, fieldIndex: 3, expected: 0x3333);

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(result.Paths.JsonPath));
        JsonElement outputFields = document.RootElement.GetProperty("fields");
        AssertEqual(4, outputFields.GetArrayLength());
        AssertFalse(outputFields[1].GetProperty("isFirstField").GetBoolean());
        AssertEqual(10, JsonInt(outputFields[1], "syncConf"));
        AssertEqual(1, JsonInt(outputFields[1], "decodeFaults"));
        AssertEqual(2, JsonInt(outputFields[2], "seqNo"));
        AssertEqual(outputFields[1].GetRawText(), outputFields[2].GetRawText());
        AssertFalse(outputFields[3].TryGetProperty("decodeFaults", out _));
        AssertFalse(outputFields[3].TryGetProperty("vitsMetrics", out _));
        AssertFalse(outputFields[3].TryGetProperty("vbi", out _));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine counts written fields for length")]
public void TbcFieldSequenceEngineCountsWrittenFieldsForLength()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        DecodeSession dropSession = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--length",
            "1",
            "--field_order_action",
            "drop",
            "input.u8",
            Path.Combine(tempDirectory, "drop-length")
        ]));
        TbcDecodedField[] dropFields =
        [
            BuildSequenceField(dropSession, FieldStart(dropSession, 0.0), 0x1111, true),
            BuildSequenceField(dropSession, FieldStart(dropSession, 1.0), 0x2222, true),
            BuildSequenceField(dropSession, FieldStart(dropSession, 2.0), 0x3333, false)
        ];
        int dropReads = 0;
        TbcDecodedField? ReadDropField(DecodeSession _, Stream __, long ___, int ____, int fieldNumber)
        {
            dropReads++;
            return fieldNumber < dropFields.Length ? dropFields[fieldNumber] : null;
        }

        var dropEngine = new TbcFieldSequenceDecodeEngine(readField: ReadDropField);
        IReadOnlyList<TbcDecodedField> decodedDropFields = dropEngine.DecodeFields(dropSession, Stream.Null);
        AssertEqual(3, decodedDropFields.Count);
        AssertEqual(4, dropReads);
        TbcFieldSequenceDecodeResult dropResult = dropEngine.WriteDecodedFields(dropSession, decodedDropFields);
        AssertEqual(2, dropResult.WrittenFieldCount);
        byte[] dropBytes = File.ReadAllBytes(dropResult.Paths!.TbcPath);
        AssertFieldFirstSample(dropBytes, dropSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 0, expected: 0x1111);
        AssertFieldFirstSample(dropBytes, dropSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 1, expected: 0x3333);

        dropReads = 0;
        IReadOnlyList<TbcDecodedField> explicitlyCapped = dropEngine.DecodeFields(dropSession, Stream.Null, maxFields: 2);
        AssertEqual(2, explicitlyCapped.Count);
        AssertEqual(2, dropReads);

        DecodeSession duplicateSession = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--length",
            "2",
            "--field_order_action",
            "duplicate",
            "input.u8",
            Path.Combine(tempDirectory, "duplicate-length")
        ]));
        TbcDecodedField[] duplicateFields =
        [
            BuildSequenceField(duplicateSession, FieldStart(duplicateSession, 0.0), 0x1111, true),
            BuildSequenceField(duplicateSession, FieldStart(duplicateSession, 1.0), 0x2222, false),
            BuildSequenceField(duplicateSession, FieldStart(duplicateSession, 2.4), 0x3333, false),
            BuildSequenceField(duplicateSession, FieldStart(duplicateSession, 3.4), 0x4444, true)
        ];
        int duplicateReads = 0;
        TbcDecodedField? ReadDuplicateField(DecodeSession _, Stream __, long ___, int ____, int fieldNumber)
        {
            duplicateReads++;
            return fieldNumber < duplicateFields.Length ? duplicateFields[fieldNumber] : null;
        }

        var duplicateEngine = new TbcFieldSequenceDecodeEngine(readField: ReadDuplicateField);
        IReadOnlyList<TbcDecodedField> decodedDuplicateFields = duplicateEngine.DecodeFields(duplicateSession, Stream.Null);
        AssertEqual(3, decodedDuplicateFields.Count);
        AssertEqual(4, duplicateReads);
        TbcFieldSequenceDecodeResult duplicateResult = duplicateEngine.WriteDecodedFields(duplicateSession, decodedDuplicateFields);
        AssertEqual(4, duplicateResult.WrittenFieldCount);
        byte[] duplicateBytes = File.ReadAllBytes(duplicateResult.Paths!.TbcPath);
        AssertFieldFirstSample(duplicateBytes, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 0, expected: 0x1111);
        AssertFieldFirstSample(duplicateBytes, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 1, expected: 0x2222);
        AssertFieldFirstSample(duplicateBytes, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 2, expected: 0x1111);
        AssertFieldFirstSample(duplicateBytes, duplicateSession.TbcFrameSpec.FieldSampleCount, fieldIndex: 3, expected: 0x3333);
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field sequence engine computes LD test LDF range")]
public void TbcFieldSequenceEngineComputesLdTestLdfRange()
{
    DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--PAL",
        "--start_fileloc",
        "100",
        "--write-test-ldf",
        "sample.ldf",
        "input.s16",
        "out"
    ]));
    TbcDecodedField field = BuildSyntheticTbcField(
        startSample: 100,
        samples: new ushort[session.TbcFrameSpec.FieldSampleCount],
        lineLocations: BuildLineLocationsForAdvance(session, 300.0));

    (long StartSample, long EndSample)? range = TbcFieldSequenceDecodeEngine.ComputeTestLdfSampleRange(session, [field]);
    AssertEqual(100L, range!.Value.StartSample);
    AssertEqual(1_100_400L, range.Value.EndSample);

    DecodeSession seekSession = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--PAL",
        "--seek",
        "42",
        "--write-test-ldf",
        "sample.ldf",
        "input.s16",
        "out"
    ]));
    TbcDecodedField seekedField = BuildSyntheticTbcField(
        startSample: 55_000,
        samples: new ushort[seekSession.TbcFrameSpec.FieldSampleCount],
        lineLocations: BuildLineLocationsForAdvance(seekSession, 400.0));
    (long StartSample, long EndSample)? seekRange = TbcFieldSequenceDecodeEngine.ComputeTestLdfSampleRange(seekSession, [seekedField]);
    AssertEqual(55_000L, seekRange!.Value.StartSample);
    AssertEqual(1_155_400L, seekRange.Value.EndSample);

    (long StartSample, long EndSample)? emptyRange = TbcFieldSequenceDecodeEngine.ComputeTestLdfSampleRange(session, []);
    AssertEqual(100L, emptyRange!.Value.StartSample);
    AssertEqual(1_100_100L, emptyRange.Value.EndSample);

    DecodeSession noOutput = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, ["--PAL", "input.s16", "out"]));
    AssertEqual<(long StartSample, long EndSample)?>(null, TbcFieldSequenceDecodeEngine.ComputeTestLdfSampleRange(noOutput, [field]));
}

[Fact(DisplayName = "LD test LDF writer copies input samples")]
public void LdTestLdfWriterCopiesInputSamples()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string inputPath = Path.Combine(tempDirectory, "input.s16");
        string ldfPath = Path.Combine(tempDirectory, "bug.ldf");
        string outputBase = Path.Combine(tempDirectory, "capture");
        File.WriteAllBytes(inputPath, BuildPcm16Bytes([short.MinValue, -1, 0, short.MaxValue, 123]));
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, ["--write-test-ldf", ldfPath, inputPath, outputBase]));
        using var captured = new MemoryStream();
        var writer = new FfmpegLdTestLdfWriter(_ => captured, chunkSamples: 2);
        using FileStream input = File.OpenRead(inputPath);

        LdTestLdfWriteResult result = writer.Write(session, startSample: 1, endSample: 4, input);

        AssertTrue(result.Success);
        AssertEqual(3L, result.SamplesWritten);
        AssertEqual(1L, result.StartSample);
        AssertEqual(4L, result.EndSample);
        AssertEqual(ldfPath, result.OutputPath);
        AssertEqual<long?>(null, result.ShortReadSample);
        AssertSequence([-1, 0, short.MaxValue], ReadInt16Samples(captured.ToArray()));

        IReadOnlyList<string> args = FfmpegLdTestLdfWriter.BuildFfmpegArguments(ldfPath);
        string joined = string.Join(" ", args);
        AssertContains(joined, "-f s16le -ar 40k -ac 1 -i -");
        AssertContains(joined, "-acodec flac -f ogg -compression_level 6");
        AssertEqual(ldfPath, args[^1]);
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "TBC field order planner handles duplicate drop and none actions")]
public void TbcFieldOrderPlannerHandlesDuplicateDropAndNoneActions()
{
    var duplicate = new TbcFieldOrderPlanner(TbcFieldOrderAction.Duplicate);
    TbcFieldOrderDecision duplicateFirst = duplicate.Plan(new TbcFieldOrderInput(0, true));
    TbcFieldOrderDecision duplicateSecond = duplicate.Plan(new TbcFieldOrderInput(100, true), distanceFromPreviousField: 1.2);
    AssertTrue(duplicateFirst.WriteField);
    AssertTrue(duplicateSecond.WriteField);
    AssertTrue(duplicateSecond.IsDuplicateField);
    AssertEqual(4, duplicateSecond.DecodeFaults);
    AssertEqual(0, duplicateSecond.SyncConfidence);

    var drop = new TbcFieldOrderPlanner(TbcFieldOrderAction.Drop);
    drop.Plan(new TbcFieldOrderInput(0, true));
    TbcFieldOrderDecision dropped = drop.Plan(new TbcFieldOrderInput(100, true), distanceFromPreviousField: 0.8);
    AssertFalse(dropped.WriteField);
    AssertFalse(dropped.IsDuplicateField);
    AssertEqual(4, dropped.DecodeFaults);

    var none = new TbcFieldOrderPlanner(TbcFieldOrderAction.None);
    none.Plan(new TbcFieldOrderInput(0, true));
    TbcFieldOrderDecision flipped = none.Plan(new TbcFieldOrderInput(100, true), distanceFromPreviousField: 1.2);
    AssertTrue(flipped.WriteField);
    AssertFalse(flipped.IsFirstField);
    AssertTrue(flipped.DetectedFirstField);
    AssertEqual(4, flipped.DecodeFaults);

    var progressive = new TbcFieldOrderPlanner(TbcFieldOrderAction.Detect);
    progressive.Plan(new TbcFieldOrderInput(0, true));
    progressive.Plan(new TbcFieldOrderInput(100, true), distanceFromPreviousField: 1.3);
    TbcFieldOrderDecision progressiveFlip = progressive.Plan(new TbcFieldOrderInput(200, true), distanceFromPreviousField: 1.0);
    AssertFalse(progressiveFlip.IsFirstField);
    AssertEqual(1, progressiveFlip.DecodeFaults);
    AssertEqual(10, progressiveFlip.SyncConfidence);

    var noProgressiveFlip = new TbcFieldOrderPlanner(TbcFieldOrderAction.Detect, allowProgressiveFlip: false);
    noProgressiveFlip.Plan(new TbcFieldOrderInput(0, true));
    noProgressiveFlip.Plan(new TbcFieldOrderInput(100, true), distanceFromPreviousField: 1.3);
    TbcFieldOrderDecision notFlipped = noProgressiveFlip.Plan(new TbcFieldOrderInput(200, true), distanceFromPreviousField: 1.0);
    AssertTrue(notFlipped.IsFirstField);
    AssertEqual(4, notFlipped.DecodeFaults);
    AssertEqual(0, notFlipped.SyncConfidence);

    AssertEqual(TbcFieldOrderAction.Drop, TbcFieldOrderPlanner.ParseAction("drop"));
    AssertThrows<ArgumentException>(() => TbcFieldOrderPlanner.ParseAction("bogus"));
}

[Fact(DisplayName = "TBC dropout detector maps RF ranges to JSON coordinates")]
public void TbcDropoutDetectorMapsRfRangesToJsonCoordinates()
{
    double[] envelope = Enumerable.Repeat(10.0, 80).ToArray();
    for (int i = 10; i <= 22; i++)
    {
        envelope[i] = 1.0;
    }

    for (int i = 25; i <= 35; i++)
    {
        envelope[i] = 1.0;
    }

    for (int i = 60; i <= 65; i++)
    {
        envelope[i] = 1.0;
    }

    IReadOnlyList<RfDropoutRange> ranges = RfDropoutDetector.FindDropouts(
        envelope,
        start: 0,
        end: envelope.Length,
        threshold: 2.0,
        hysteresis: 2.0,
        mergeThreshold: 5,
        minimumLength: 10);

    AssertEqual(1, ranges.Count);
    AssertClose(10.0, ranges[0].Start, 1e-12);
    AssertClose(23.0, ranges[0].End, 1e-12);

    bool[] laserDiscErrors = new bool[300];
    laserDiscErrors[100] = true;
    laserDiscErrors[101] = true;
    laserDiscErrors[102] = true;
    laserDiscErrors[200] = true;
    IReadOnlyList<RfDropoutRange> laserDiscRanges = LaserDiscDropoutDetector.BuildErrorRanges(
        laserDiscErrors,
        start: 0,
        end: laserDiscErrors.Length,
        sampleRateMHz: 1.0);
    AssertEqual(2, laserDiscRanges.Count);
    AssertClose(92.0, laserDiscRanges[0].Start, 1e-12);
    AssertClose(107.4, laserDiscRanges[0].End, 1e-12);
    AssertClose(200.0, laserDiscRanges[1].Start, 1e-12);
    AssertClose(200.0, laserDiscRanges[1].End, 1e-12);

    TbcDropoutMap laserDiscMapped = TbcDropoutMapper.MapLaserDiscRfToTbc(
        [new RfDropoutRange(110, 135), new RfDropoutRange(195, 250)],
        lineLocations: [100.0, 200.0, 300.0],
        outputLineLength: 100,
        lineOffset: 0,
        lineCount: 2);
    AssertIntSequence([0, 0, 1], laserDiscMapped.FieldLine);
    AssertIntSequence([10, 95, 0], laserDiscMapped.StartX);
    AssertIntSequence([35, 100, 50], laserDiscMapped.EndX);

    TbcDropoutMap tapeBoundaryMapped = TbcDropoutMapper.MapTapeRfToTbc(
        [new RfDropoutRange(10, 20)],
        lineLocations: [0.0, 20.0, 40.0],
        outputLineLength: 100,
        startLine: 0,
        endLine: 2,
        lineOffset: 0);
    AssertIntSequence([0, 1], tapeBoundaryMapped.FieldLine);
    AssertIntSequence([50, 0], tapeBoundaryMapped.StartX);
    AssertIntSequence([100, 0], tapeBoundaryMapped.EndX);

    TbcDropoutMap mapped = TbcDropoutMapper.MapRfToTbc(
        [new RfDropoutRange(15, 35), new RfDropoutRange(45, 95), new RfDropoutRange(-5, 5)],
        lineLocations: [0.0, 20.0, 40.0, 60.0, 80.0],
        outputLineLength: 100,
        startLine: 0,
        endLine: 4);

    AssertEqual(5, mapped.Count);
    AssertIntSequence([0, 1, 2, 3, 0], mapped.FieldLine);
    AssertIntSequence([75, 0, 25, 0, 0], mapped.StartX);
    AssertIntSequence([100, 75, 100, 100, 25], mapped.EndX);

    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string inputPath = Path.Combine(tempDirectory, "input.u8");
        string outputBase = Path.Combine(tempDirectory, "capture");
        File.WriteAllBytes(inputPath, []);
        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--pal", inputPath, outputBase]));

        ushort[] samples = new ushort[session.TbcFrameSpec.FieldSampleCount];
        TbcDecodedField field = BuildSyntheticTbcField(startSample: 0, samples: samples, dropouts: mapped);
        TbcFirstFieldDecodeResult result = new TbcFirstFieldDecodeEngine().WriteDecodedField(session, field);

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(result.Paths!.JsonPath));
        JsonElement dropOuts = document.RootElement.GetProperty("fields")[0].GetProperty("dropOuts");
        AssertEqual(5, dropOuts.GetProperty("fieldLine").GetArrayLength());
        AssertEqual(75, dropOuts.GetProperty("startx")[0].GetInt32());
        AssertEqual(100, dropOuts.GetProperty("endx")[3].GetInt32());

        DecodeSession noDodSession = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--noDOD", "--pal", inputPath, Path.Combine(tempDirectory, "no-dod")]));
        TbcFirstFieldDecodeResult noDodResult = new TbcFirstFieldDecodeEngine().WriteDecodedField(noDodSession, field);
        using JsonDocument noDodDocument = JsonDocument.Parse(File.ReadAllText(noDodResult.Paths!.JsonPath));
        AssertFalse(noDodDocument.RootElement.GetProperty("fields")[0].TryGetProperty("dropOuts", out _));

        DecodeSession cvbsSession = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, ["--pal", inputPath, Path.Combine(tempDirectory, "cvbs")]));
        TbcOutputMetadataWriter.WriteJson(cvbsSession, [field], cvbsSession.OutputBase + ".tbc.json");
        using JsonDocument cvbsDocument = JsonDocument.Parse(File.ReadAllText(cvbsSession.OutputBase + ".tbc.json"));
        AssertFalse(cvbsDocument.RootElement.GetProperty("fields")[0].TryGetProperty("dropOuts", out _));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "decode session exposes TBC output components")]
public void DecodeSessionExposesTbcOutputComponents()
{
    ParsedCommand command = Parse(CliSpecs.Vhs, ["--pal", "input.u8", "outbase"]);
    DecodeSession session = DecodeSessionFactory.Create(command);

    AssertEqual(1135, session.TbcFrameSpec.OutputLineLength);
    AssertEqual(313, session.TbcFrameSpec.OutputLineCount);
    AssertEqual(1135 * 313, session.TbcFrameSpec.FieldSampleCount);
    AssertClose(17_734_475.0, session.TbcFrameSpec.OutputSampleRateHz, 1e-6);
    AssertEqual(256, session.VideoOutput.OutputZero);
    AssertTrue(session.TbcFrameSpec.ActiveVideoStart.HasValue);
    AssertTrue(session.TbcFrameSpec.ActiveVideoEnd.HasValue);
    AssertEqual(session.TbcFrameSpec, session.TbcRenderer.FrameSpec);
    AssertTrue(session.TbcFieldDecoder is not null);
    AssertClose(0.0, session.BlackIre, 1e-12);
    AssertClose(0.1, session.LevelAdjust, 1e-12);
    AssertTrue(session.DropoutOptions.Enabled);
    AssertClose(0.18, session.DropoutOptions.ThresholdFraction, 1e-12);
    AssertTrue(Math.Abs(session.Filters.RfHighPassOffset) < 512);

    DecodeSession ntsc = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--ntsc", "input.u8", "outbase"]));
    AssertClose(7.5, ntsc.BlackIre, 1e-12);

    DecodeSession ntscJapan = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--ntsc", "--NTSCJ", "input.u8", "outbase"]));
    AssertClose(0.0, ntscJapan.BlackIre, 1e-12);

    DecodeSession palM = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--palm", "input.u8", "outbase"]));
    AssertClose(0.0, palM.BlackIre, 1e-12);

    DecodeSession cvbsNtsc = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, ["--ntsc", "input.u8", "outbase"]));
    AssertClose(7.5, cvbsNtsc.BlackIre, 1e-12);
    AssertClose(0.2, cvbsNtsc.LevelAdjust, 1e-12);
    AssertFalse(cvbsNtsc.DropoutOptions.Enabled);
    AssertTrue(cvbsNtsc.TbcFieldDecoder.DecodesVbiData);

    DecodeSession cvbsPalM = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, ["--palm", "input.u8", "outbase"]));
    AssertClose(0.0, cvbsPalM.BlackIre, 1e-12);

    DecodeSession ldNtsc = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, ["--NTSC", "input.s16", "outbase"]));
    AssertClose(7.5, ldNtsc.BlackIre, 1e-12);
    AssertClose(0.0, ldNtsc.LevelAdjust, 1e-12);
    AssertEqual(3, ldNtsc.Filters.RfHighPassOffset);
    AssertTrue(ldNtsc.TbcFieldDecoder.DecodesVbiData);
    AssertFalse(session.TbcFieldDecoder!.DecodesVbiData);

    DecodeSession ldNtscJapan = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, ["--NTSCJ", "input.s16", "outbase"]));
    AssertClose(0.0, ldNtscJapan.BlackIre, 1e-12);

    DecodeSession ldPal = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, ["--PAL", "input.s16", "outbase"]));
    AssertClose(0.0, ldPal.BlackIre, 1e-12);

    DecodeSession customLevelAdjust = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--level_adjust", "0.25", "input.u8", "outbase"]));
    AssertClose(0.25, customLevelAdjust.LevelAdjust, 1e-12);

    DecodeSession disabledDod = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--noDOD", "input.u8", "outbase"]));
    AssertFalse(disabledDod.DropoutOptions.Enabled);

    DecodeSession customDod = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--dod_threshold_p", "0.25", "--dod_threshold_abs", "123", "--dod_hysteresis", "1.5", "input.u8", "outbase"]));
    AssertClose(0.25, customDod.DropoutOptions.ThresholdFraction, 1e-12);
    AssertClose(123.0, customDod.DropoutOptions.AbsoluteThreshold!.Value, 1e-12);
    AssertClose(1.5, customDod.DropoutOptions.Hysteresis, 1e-12);
}

[Fact(DisplayName = "decode session disposes stateful loader")]
public void DecodeSessionDisposesStatefulLoader()
{
    DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["input.u8", "out"]));
    var loader = new FfmpegPcm16SampleLoader("capture.ldf", (_, _) => new MemoryStream(BuildPcm16Bytes([1])));
    DecodeSession disposableSession = session with { Loader = loader };

    disposableSession.Dispose();

    AssertThrows<ObjectDisposedException>(() => loader.Read(Stream.Null, 0, 1));
}

[Fact(DisplayName = "format catalog exposes upstream snapshot metadata")]
public void FormatCatalogExposesSnapshotMetadata()
{
    FormatCatalog catalog = FormatCatalog.Default;
    AssertEqual("oyvindln/vhs-decode", catalog.Source);
    AssertEqual("43155200", catalog.Commit);
    AssertEqual(20, catalog.TapeFormats.Count);
    AssertEqual(7, catalog.Systems.Count);
    AssertEqual(2, FormatCatalog.ParseTapeSpeed("slp"));
    AssertEqual("PAL_M", FormatCatalog.NormalizeSystem("PALM"));
    AssertEqual("NTSC", FormatCatalog.ParentSystem("NLINHA"));
    AssertTrue(FormatCatalog.IsColorUnder("BETAMAX"));
    AssertFalse(FormatCatalog.IsColorUnder("TYPEC"));
}
}
