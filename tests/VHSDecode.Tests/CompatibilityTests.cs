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
static ParsedCommand Parse(DecodeCommandSpec spec, string[] args) => new CommandLineParser().Parse(spec, args);

static void AssertSpecAcceptsOptionNames(DecodeCommandSpec spec, IEnumerable<string> optionNames)
{
    foreach (string optionName in optionNames.Distinct(StringComparer.Ordinal))
    {
        if (!spec.TryGetOption(optionName, out OptionSpec option))
        {
            throw new Exception($"{spec.Name} is missing upstream option {optionName}.");
        }

        var args = new List<string> { optionName };
        if (option.Arity != OptionArity.Flag)
        {
            args.Add(SampleValueFor(option));
        }

        for (int positional = 0; positional < spec.MinimumPositionals; positional++)
        {
            args.Add(positional == 0 ? "input.s16" : "output");
        }

        Parse(spec, args.ToArray());
    }
}

static string SampleValueFor(OptionSpec option)
{
    if (option.Choices is { Length: > 0 })
    {
        return option.Choices[0];
    }

    if (option.Destination == "ire0_adjust")
    {
        return "hsync";
    }

    if (option.Destination == "field_order_action")
    {
        return "detect";
    }

    return option.ValueKind switch
    {
        OptionValueKind.String => option.Destination switch
        {
            "write_test_ldf" => "sample.ldf",
            "params_file" => "-",
            _ => "value"
        },
        OptionValueKind.Integer => "1",
        OptionValueKind.Double => "1.0",
        OptionValueKind.FrequencyMHz => "1MHz",
        _ => "true"
    };
}

static void AssertTrue(bool value)
{
    if (!value)
    {
        throw new Exception("Expected true.");
    }
}

static void AssertFalse(bool value)
{
    if (value)
    {
        throw new Exception("Expected false.");
    }
}

static ClassifiedSyncPulse Sync(SyncPulseKind kind, int start, int length = 5, bool inOrder = true)
{
    return new ClassifiedSyncPulse(kind, new Pulse(start, length), inOrder);
}

static void AssertEqual<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new Exception($"Expected {expected}, got {actual}.");
    }
}

static void AssertContains(string haystack, string needle)
{
    if (!haystack.Contains(needle, StringComparison.Ordinal))
    {
        throw new Exception($"Expected text to contain '{needle}', got '{haystack}'.");
    }
}

static void AssertType<T>(object value)
{
    if (value is not T)
    {
        throw new Exception($"Expected type {typeof(T).Name}, got {value.GetType().Name}.");
    }
}

static object? PrivateFieldValue(object target, string fieldName)
{
    var field = target.GetType().GetField(
        fieldName,
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    if (field is null)
    {
        throw new Exception($"Expected private field {fieldName} on {target.GetType().Name}.");
    }

    return field.GetValue(target);
}

static void SetPrivateFieldValue(object target, string fieldName, object? value)
{
    var field = target.GetType().GetField(
        fieldName,
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    if (field is null)
    {
        throw new Exception($"Expected private field {fieldName} on {target.GetType().Name}.");
    }

    field.SetValue(target, value);
}

static object? PrivatePropertyValue(object target, string propertyName)
{
    var property = target.GetType().GetProperty(
        propertyName,
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
    if (property is null)
    {
        throw new Exception($"Expected property {propertyName} on {target.GetType().Name}.");
    }

    return property.GetValue(target);
}

static object? InvokePrivateMethod(object target, string methodName, params object?[] arguments)
{
    var method = target.GetType().GetMethod(
        methodName,
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    if (method is null)
    {
        throw new Exception($"Expected private method {methodName} on {target.GetType().Name}.");
    }

    return method.Invoke(target, arguments);
}

static object? InvokePrivateStaticMethod(Type type, string methodName, params object?[] arguments)
{
    var method = type.GetMethod(
        methodName,
        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
    if (method is null)
    {
        throw new Exception($"Expected private static method {methodName} on {type.Name}.");
    }

    return method.Invoke(null, arguments);
}

static void AssertStringSequence(string[] expected, string[] actual)
{
    if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
    {
        throw new Exception(
            $"Expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}].");
    }

    for (int i = 0; i < expected.Length; i++)
    {
        AssertEqual(expected[i], actual[i]);
    }
}

static void AssertClose(double expected, double actual, double tolerance)
{
    if (Math.Abs(expected - actual) > tolerance)
    {
        throw new Exception($"Expected {expected:R}, got {actual:R}.");
    }
}

static void AssertSequence(double[] expected, double[] actual)
{
    AssertEqual(expected.Length, actual.Length);
    for (int i = 0; i < expected.Length; i++)
    {
        AssertClose(expected[i], actual[i], 1e-12);
    }
}

static void AssertIntSequence(int[] expected, int[] actual)
{
    AssertEqual(expected.Length, actual.Length);
    for (int i = 0; i < expected.Length; i++)
    {
        AssertEqual(expected[i], actual[i]);
    }
}

static double Max(double[] values)
{
    double max = double.NegativeInfinity;
    foreach (double value in values)
    {
        max = Math.Max(max, value);
    }

    return max;
}

static double MaxAbs(double[] values)
{
    double max = 0.0;
    foreach (double value in values)
    {
        max = Math.Max(max, Math.Abs(value));
    }

    return max;
}

static int FrequencyBin(double frequencyHz, double sampleRateHz, int blockLength)
{
    return (int)Math.Round(frequencyHz / sampleRateHz * blockLength);
}

static double MeanMagnitude(Complex[] values)
{
    double sum = 0.0;
    foreach (Complex value in values)
    {
        sum += value.Magnitude;
    }

    return sum / values.Length;
}

static double AmplitudeAtBin(double[] values, int bin)
{
    Complex[] spectrum = FastFourierTransform.Forward(values);
    return spectrum[bin].Magnitude;
}

static (int Line, double StartUsec, double LengthUsec) FirstVitsSlice(JsonElement sysParams, string propertyName)
{
    JsonElement property = sysParams.GetProperty(propertyName);
    JsonElement tuple = property.ValueKind == JsonValueKind.Array && property.GetArrayLength() > 0 && property[0].ValueKind == JsonValueKind.Array
        ? property[0]
        : property;
    return (tuple[0].GetInt32(), tuple[1].GetDouble(), tuple[2].GetDouble());
}

static void PaintTbcMetricSlice(
    ushort[] samples,
    DecodeSession session,
    int line,
    double startUsec,
    double lengthUsec,
    Func<int, ushort> sampleAt)
{
    double begin = ((line - 1) * session.TbcFrameSpec.OutputLineLength)
        + (startUsec * JsonDouble(session.Parameters.SysParams, "outfreq"));
    int start = (int)Math.Round(begin, MidpointRounding.ToEven);
    int end = (int)Math.Round(
        begin + (lengthUsec * JsonDouble(session.Parameters.SysParams, "outfreq")),
        MidpointRounding.ToEven);
    for (int i = start; i < end && i < samples.Length; i++)
    {
        samples[i] = sampleAt(i - start);
    }
}

static void PaintTbcMetricSlice(
    double[] samples,
    DecodeSession session,
    int line,
    double startUsec,
    double lengthUsec,
    Func<int, double> sampleAt)
{
    double begin = ((line - 1) * session.TbcFrameSpec.OutputLineLength)
        + (startUsec * JsonDouble(session.Parameters.SysParams, "outfreq"));
    int start = (int)Math.Round(begin, MidpointRounding.ToEven);
    int end = (int)Math.Round(
        begin + (lengthUsec * JsonDouble(session.Parameters.SysParams, "outfreq")),
        MidpointRounding.ToEven);
    for (int i = start; i < end && i < samples.Length; i++)
    {
        samples[i] = sampleAt(i - start);
    }
}

static ushort BuildNtscLine19ColorSample(DecodeSession session, int sampleIndex, int phaseShift)
{
    int phase = (sampleIndex + phaseShift) & 3;
    double carrier = phase switch
    {
        1 => 1.0,
        3 => -1.0,
        _ => 0.0
    };
    double amplitude = 6.0 + (((sampleIndex / 4) % 7) * 0.35);
    double ire = 70.0 + (carrier * amplitude);
    return (ushort)Math.Round(ire, MidpointRounding.ToEven);
}

static double[] BuildPreTbcLineLocations(DecodeSession session)
{
    double lineLength = JsonDouble(session.Parameters.SysParams, "line_period") * (session.DecodeSampleRateHz / 1_000_000.0);
    double[] locations = new double[session.TbcFrameSpec.OutputLineCount + 4];
    for (int i = 0; i < locations.Length; i++)
    {
        locations[i] = i * lineLength;
    }

    return locations;
}

static void PaintPreTbcMetricSlice(
    double[] samples,
    DecodeSession session,
    double[] lineLocations,
    bool isFirstField,
    int line,
    double startUsec,
    double lengthUsec,
    int delaySamples,
    Func<int, double> sampleAt)
{
    int physicalLine = string.Equals(session.System, "PAL", StringComparison.OrdinalIgnoreCase)
        ? isFirstField ? line + 2 : line + 3
        : line;
    double samplesPerUsec = session.DecodeSampleRateHz / 1_000_000.0;
    double begin = lineLocations[physicalLine] + (startUsec * samplesPerUsec) - delaySamples;
    int start = (int)Math.Floor(begin);
    int end = (int)Math.Floor(begin + (lengthUsec * samplesPerUsec) + 1.0);
    for (int i = start; i < end && i < samples.Length; i++)
    {
        if (i >= 0)
        {
            samples[i] = sampleAt(i - start);
        }
    }
}

static TbcDecodedField BuildSyntheticTbcField(
    long startSample,
    ushort[] samples,
    double[]? lineLocations = null,
    int rawPulseCount = 7,
    int classifiedPulseCount = 6,
    bool? detectedFirstField = null,
    TbcDropoutMap? dropouts = null)
{
    double[] locations = lineLocations ?? [];
    return new TbcDecodedField(
        StartSample: startSample,
        Samples: samples,
        LineLocations: new LineLocationResult(locations, new bool[locations.Length]),
        Timing: new SyncTiming(0, 0, 0, new SyncRange(0, 0), new SyncRange(0, 0), new SyncRange(0, 0)),
        SyncThresholdHz: 123.0,
        MeanLineLength: 456.0,
        RawPulseCount: rawPulseCount,
        ClassifiedPulseCount: classifiedPulseCount,
        DetectedFirstField: detectedFirstField,
        DetectedFirstFieldConfidence: detectedFirstField.HasValue ? 100 : 0,
        Dropouts: dropouts);
}

static VideoOutputConverter BuildCvbsTestConverter(DecodeSession session, double ire0)
{
    return new VideoOutputConverter(
        ire0,
        hzIre: 1.0,
        session.VideoOutput.OutputZero,
        session.VideoOutput.VSyncIre,
        session.VideoOutput.OutputScale);
}

static TbcDecodedField BuildDeferredCvbsField(
    DecodeSession session,
    long startSample,
    int fieldNumber,
    double videoLevel,
    VideoOutputConverter converter,
    bool detectedFirstField)
{
    int lineLength = session.TbcFrameSpec.OutputLineLength;
    var lineLocations = new double[session.TbcFrameSpec.OutputLineCount + 1];
    for (int i = 0; i < lineLocations.Length; i++)
    {
        lineLocations[i] = (double)i * lineLength;
    }

    double[] video = Enumerable.Repeat(
        videoLevel,
        checked((lineLocations.Length * lineLength) + 16)).ToArray();
    return BuildSyntheticTbcField(
            startSample,
            [],
            lineLocations,
            detectedFirstField: detectedFirstField)
        with
        {
            NextFieldOffsetSamples = 100.0,
            NominalFieldLengthSamples = 100.0,
            OutputConverter = converter,
            DeferredRenderSource = new TbcDeferredRenderSource(
                video,
                lineLocations,
                FirstLine: 0,
                fieldNumber)
        };
}

static ushort RenderDeferredCvbsFirstSample(
    DecodeSession session,
    TbcDecodedField field,
    VideoOutputConverter converter)
{
    TbcDeferredRenderSource source = field.DeferredRenderSource
        ?? throw new Exception("Expected a deferred CVBS render source.");
    return session.TbcRenderer.RenderFieldPayload(
        source.VideoHz,
        source.LineLocations,
        firstLine: source.FirstLine,
        fieldNumber: source.FieldNumber,
        converterOverride: converter).Samples[0];
}

static TbcDecodedField BuildSequenceField(
    DecodeSession session,
    long startSample,
    ushort firstSample,
    bool detectedFirstField,
    ushort? chromaFirstSample = null)
{
    ushort[] samples = new ushort[session.TbcFrameSpec.FieldSampleCount];
    samples[0] = firstSample;
    TbcDecodedField field = BuildSyntheticTbcField(
        startSample,
        samples,
        lineLocations: BuildLineLocationsForAdvance(session, 300.0),
        detectedFirstField: detectedFirstField);
    if (!chromaFirstSample.HasValue)
    {
        return field;
    }

    ushort[] chroma = new ushort[session.TbcFrameSpec.FieldSampleCount];
    chroma[0] = chromaFirstSample.Value;
    return field with { ChromaSamples = chroma };
}

static long FieldStart(DecodeSession session, double fieldLocation)
{
    double framesPerSecond = JsonDouble(session.Parameters.SysParams, "FPS");
    long samplesPerField = ((long)(session.DecodeSampleRateHz / (framesPerSecond * 2.0))) + 1;
    return checked((long)Math.Round(samplesPerField * fieldLocation, MidpointRounding.AwayFromZero));
}

static double[] BuildLine0FallbackVideo(int length, IEnumerable<int> hsyncStarts)
{
    double[] video = Enumerable.Repeat(0.0, length).ToArray();
    foreach (int start in hsyncStarts)
    {
        PaintPulse(video, start, 10, -40.0);
    }

    return video;
}

static int EncodeLaserDiscCavFrameCode(int frameNumber)
{
    int value = frameNumber;
    int bcd = 0;
    int shift = 0;
    do
    {
        bcd |= (value % 10) << shift;
        value /= 10;
        shift += 4;
    }
    while (value > 0);

    return 0xF00000 | bcd;
}

static void AssertFieldFirstSample(byte[] bytes, int fieldSampleCount, int fieldIndex, ushort expected)
{
    int offset = checked(fieldIndex * fieldSampleCount * 2);
    AssertEqual((byte)(expected & 0xFF), bytes[offset]);
    AssertEqual((byte)(expected >> 8), bytes[offset + 1]);
}

static double[] BuildLineLocationsForAdvance(DecodeSession session, double nextFieldStart)
{
    double[] locations = new double[session.TbcFrameSpec.OutputLineCount + 1];
    locations[^1] = nextFieldStart;
    return locations;
}

static void AssertComplexSequence(Complex[] expected, Complex[] actual, double tolerance)
{
    AssertEqual(expected.Length, actual.Length);
    for (int i = 0; i < expected.Length; i++)
    {
        AssertClose(expected[i].Real, actual[i].Real, tolerance);
        AssertClose(expected[i].Imaginary, actual[i].Imaginary, tolerance);
    }
}

static void AssertParseError(DecodeCommandSpec spec, string[] args, string expected)
{
    CommandLineParseException exception = CaptureException<CommandLineParseException>(() => Parse(spec, args));
    AssertEqual(expected, exception.Message);
}

static void AssertThrows<T>(Action action) where T : Exception
{
    _ = CaptureException<T>(action);
}

static T CaptureException<T>(Action action) where T : Exception
{
    try
    {
        action();
    }
    catch (T ex)
    {
        return ex;
    }

    throw new Exception($"Expected exception {typeof(T).Name}.");
}

static long SqliteLong(string dbPath, string sql)
{
    return Convert.ToInt64(SqliteScalar(dbPath, sql));
}

static double SqliteDouble(string dbPath, string sql)
{
    return Convert.ToDouble(SqliteScalar(dbPath, sql));
}

static string SqliteString(string dbPath, string sql)
{
    return Convert.ToString(SqliteScalar(dbPath, sql)) ?? "";
}

static object SqliteScalar(string dbPath, string sql)
{
    SQLitePCL.Batteries_V2.Init();
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
    connection.Open();
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = sql;
    object? value = command.ExecuteScalar();
    return value is null || value is DBNull
        ? throw new Exception($"SQLite query returned null: {sql}")
        : value;
}

static double JsonDouble(JsonElement element, string propertyName)
{
    return element.GetProperty(propertyName).GetDouble();
}

static int JsonInt(JsonElement element, string propertyName)
{
    return element.GetProperty(propertyName).GetInt32();
}

static int JsonPropertyCount(JsonElement element)
{
    int count = 0;
    foreach (JsonProperty _ in element.EnumerateObject())
    {
        count++;
    }

    return count;
}

static byte[] Pack4x10(int[] samples)
{
    if (samples.Length % 4 != 0)
    {
        throw new ArgumentException("Sample count must be divisible by four.");
    }

    byte[] output = new byte[(samples.Length / 4) * 5];
    for (int group = 0; group < samples.Length / 4; group++)
    {
        int s0 = samples[group * 4] & 0x3FF;
        int s1 = samples[(group * 4) + 1] & 0x3FF;
        int s2 = samples[(group * 4) + 2] & 0x3FF;
        int s3 = samples[(group * 4) + 3] & 0x3FF;
        int i = group * 5;
        output[i] = (byte)(s0 >> 2);
        output[i + 1] = (byte)(((s0 & 0x03) << 6) | (s1 >> 4));
        output[i + 2] = (byte)(((s1 & 0x0F) << 4) | (s2 >> 6));
        output[i + 3] = (byte)(((s2 & 0x3F) << 2) | (s3 >> 8));
        output[i + 4] = (byte)(s3 & 0xFF);
    }

    return output;
}

static byte[] Pack3x10(int[] samples)
{
    if (samples.Length % 3 != 0)
    {
        throw new ArgumentException("Sample count must be divisible by three.");
    }

    byte[] output = new byte[(samples.Length / 3) * 4];
    for (int group = 0; group < samples.Length / 3; group++)
    {
        uint word = (uint)(
            (samples[group * 3] & 0x3FF)
            | ((samples[(group * 3) + 1] & 0x3FF) << 10)
            | ((samples[(group * 3) + 2] & 0x3FF) << 20));
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(group * 4, 4), word);
    }

    return output;
}

static byte[] BuildPcm16Wave(short[] samples, uint sampleRate, ushort channels = 1)
{
    ushort blockAlign = (ushort)(channels * 2);
    uint byteRate = sampleRate * blockAlign;
    uint dataSize = (uint)(samples.Length * 2);
    byte[] output = new byte[44 + dataSize];

    WriteAscii(output.AsSpan(0, 4), "RIFF");
    BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), (uint)(36 + dataSize));
    WriteAscii(output.AsSpan(8, 4), "WAVE");
    WriteAscii(output.AsSpan(12, 4), "fmt ");
    BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16, 4), 16);
    BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(20, 2), 1);
    BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(22, 2), channels);
    BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(24, 4), sampleRate);
    BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(28, 4), byteRate);
    BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(32, 2), blockAlign);
    BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(34, 2), 16);
    WriteAscii(output.AsSpan(36, 4), "data");
    BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(40, 4), dataSize);
    for (int i = 0; i < samples.Length; i++)
    {
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(44 + (i * 2), 2), samples[i]);
    }

    return output;
}

static byte[] BuildPcm16Bytes(short[] samples)
{
    byte[] output = new byte[samples.Length * 2];
    for (int i = 0; i < samples.Length; i++)
    {
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 2, 2), samples[i]);
    }

    return output;
}

static byte[] BuildFloat32Bytes(IEnumerable<double> samples)
{
    double[] values = samples.ToArray();
    var output = new byte[values.Length * sizeof(float)];
    for (int i = 0; i < values.Length; i++)
    {
        BinaryPrimitives.WriteSingleLittleEndian(output.AsSpan(i * sizeof(float), sizeof(float)), (float)values[i]);
    }

    return output;
}

static string ComplexBitsSha256(ReadOnlySpan<Complex> values)
{
    var bytes = new byte[values.Length * sizeof(double) * 2];
    for (int i = 0; i < values.Length; i++)
    {
        int offset = i * sizeof(double) * 2;
        BinaryPrimitives.WriteUInt64LittleEndian(
            bytes.AsSpan(offset, sizeof(double)),
            BitConverter.DoubleToUInt64Bits(values[i].Real));
        BinaryPrimitives.WriteUInt64LittleEndian(
            bytes.AsSpan(offset + sizeof(double), sizeof(double)),
            BitConverter.DoubleToUInt64Bits(values[i].Imaginary));
    }

    return Convert.ToHexString(SHA256.HashData(bytes));
}

static string DoubleBitsSha256(ReadOnlySpan<double> values)
{
    var bytes = new byte[values.Length * sizeof(double)];
    for (int i = 0; i < values.Length; i++)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(
            bytes.AsSpan(i * sizeof(double), sizeof(double)),
            BitConverter.DoubleToUInt64Bits(values[i]));
    }

    return Convert.ToHexString(SHA256.HashData(bytes));
}

static string FloatBitsSha256(ReadOnlySpan<double> values)
{
    var bytes = new byte[values.Length * sizeof(float)];
    for (int i = 0; i < values.Length; i++)
    {
        BinaryPrimitives.WriteSingleLittleEndian(
            bytes.AsSpan(i * sizeof(float), sizeof(float)),
            (float)values[i]);
    }

    return Convert.ToHexString(SHA256.HashData(bytes));
}

static string Utf8LfSha256(string value)
{
    string normalized = value
        .Replace("\r\n", "\n", StringComparison.Ordinal)
        .Replace('\r', '\n');
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
}

static short[] BuildEfmSquareWave(int length, int halfPeriodSamples, short amplitude)
{
    var output = new short[length];
    for (int i = 0; i < output.Length; i++)
    {
        output[i] = ((i / halfPeriodSamples) & 1) == 0 ? amplitude : (short)-amplitude;
    }

    return output;
}

static double[] ReadInt16Samples(byte[] bytes)
{
    var output = new double[bytes.Length / 2];
    for (int i = 0; i < output.Length; i++)
    {
        output[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i * 2, 2));
    }

    return output;
}

static double[] ReadFloat32Samples(byte[] bytes)
{
    var output = new double[bytes.Length / 4];
    for (int i = 0; i < output.Length; i++)
    {
        int bits = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i * 4, 4));
        output[i] = BitConverter.Int32BitsToSingle(bits);
    }

    return output;
}

static void PaintTestVBlank(double[] data, int line0, bool isFirstField, string system)
{
    int numPulses = system == "PAL" ? 5 : 6;
    int firstHSyncHalfLines = (system, isFirstField) switch
    {
        ("NTSC", true) => 2,
        ("NTSC", false) => 1,
        ("PAL", true) => 1,
        ("PAL", false) => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(system))
    };
    int secondEqualizingHalfLines = (system, isFirstField) switch
    {
        ("NTSC", true) => 1,
        ("NTSC", false) => 2,
        ("PAL", true) => 1,
        ("PAL", false) => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(system))
    };

    const int HalfLineSamples = 50;
    PaintPulse(data, line0, 10, -40.0);
    int equalizing1Start = line0 + (firstHSyncHalfLines * HalfLineSamples);
    for (int pulse = 0; pulse < numPulses; pulse++)
    {
        PaintPulse(data, equalizing1Start + (pulse * HalfLineSamples), 5, -40.0);
    }

    int vSyncStart = equalizing1Start + (numPulses * HalfLineSamples);
    for (int pulse = 0; pulse < numPulses; pulse++)
    {
        PaintPulse(data, vSyncStart + (pulse * HalfLineSamples), 20, -40.0);
    }

    int equalizing2Start = vSyncStart + (numPulses * HalfLineSamples);
    for (int pulse = 0; pulse < numPulses; pulse++)
    {
        PaintPulse(data, equalizing2Start + (pulse * HalfLineSamples), 5, -40.0);
    }

    int followingHSync = equalizing2Start
        + ((numPulses - 1 + secondEqualizingHalfLines) * HalfLineSamples);
    PaintPulse(data, followingHSync, 10, -40.0);
}

static void PaintNativeVBlank(
    double[] data,
    SyncAnalyzer analyzer,
    int line0,
    bool isFirstField,
    string system)
{
    int firstHSyncHalfLines = (system, isFirstField) switch
    {
        ("NTSC", true) => 2,
        ("NTSC", false) => 1,
        ("PAL", true) => 1,
        ("PAL", false) => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(system))
    };
    int secondEqualizingHalfLines = (system, isFirstField) switch
    {
        ("NTSC", true) => 1,
        ("NTSC", false) => 2,
        ("PAL", true) => 1,
        ("PAL", false) => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(system))
    };
    double halfLine = analyzer.NominalLineLength / 2.0;
    int hSyncLength = (int)Math.Round(analyzer.UsecToSamples(analyzer.HSyncPulseUs));
    int equalizingLength = (int)Math.Round(analyzer.UsecToSamples(analyzer.EqualizingPulseUs));
    int vSyncLength = (int)Math.Round(analyzer.UsecToSamples(analyzer.VSyncPulseUs));
    int AtHalfLine(double halfLines) => line0 + (int)Math.Round(halfLines * halfLine);

    PaintPulse(data, line0, hSyncLength, -40.0);
    int equalizing1Start = AtHalfLine(firstHSyncHalfLines);
    for (int pulse = 0; pulse < analyzer.NumPulses; pulse++)
    {
        PaintPulse(data, equalizing1Start + (int)Math.Round(pulse * halfLine), equalizingLength, -40.0);
    }

    int vSyncStart = equalizing1Start + (int)Math.Round(analyzer.NumPulses * halfLine);
    for (int pulse = 0; pulse < analyzer.NumPulses; pulse++)
    {
        PaintPulse(data, vSyncStart + (int)Math.Round(pulse * halfLine), vSyncLength, -40.0);
    }

    int equalizing2Start = vSyncStart + (int)Math.Round(analyzer.NumPulses * halfLine);
    for (int pulse = 0; pulse < analyzer.NumPulses; pulse++)
    {
        PaintPulse(data, equalizing2Start + (int)Math.Round(pulse * halfLine), equalizingLength, -40.0);
    }

    int followingHSync = equalizing2Start
        + (int)Math.Round((analyzer.NumPulses - 1 + secondEqualizingHalfLines) * halfLine);
    PaintPulse(data, followingHSync, hSyncLength, -40.0);
}

static void PaintPulse(double[] data, int start, int length, double value)
{
    for (int i = start; i < start + length && i < data.Length; i++)
    {
        data[i] = value;
    }
}

static void PaintPhilipsCode(double[] data, int lineStart, int code, double sampleRateMHz)
{
    int firstCrossing = lineStart + (int)Math.Round(4.0 * sampleRateMHz, MidpointRounding.AwayFromZero);
    int bitSpacing = Math.Max(1, (int)Math.Round(2.0 * sampleRateMHz, MidpointRounding.AwayFromZero));
    int previous = lineStart;
    for (int bit = 23; bit >= 0; bit--)
    {
        bool lowBeforeCrossing = ((code >> bit) & 1) != 0;
        int crossing = firstCrossing + ((23 - bit) * bitSpacing);
        for (int i = previous; i < crossing && i < data.Length; i++)
        {
            data[i] = lowBeforeCrossing ? 0.0 : 100.0;
        }

        previous = crossing;
    }

    if (previous < data.Length)
    {
        data[previous] = ((code & 1) != 0) ? 100.0 : 0.0;
    }
}

static void WriteAscii(Span<byte> destination, string value)
{
    for (int i = 0; i < value.Length; i++)
    {
        destination[i] = (byte)value[i];
    }
}

sealed class TestRfInputProcessor(Func<double[], double[]> process) : IRfInputProcessor
{
    public bool Disposed { get; private set; }

    public double[] Process(ReadOnlySpan<double> input) => process(input.ToArray());

    public void Dispose()
    {
        Disposed = true;
    }
}
}
