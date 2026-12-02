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
[Fact(DisplayName = "format catalog covers every upstream parameter combination")]
public void FormatCatalogCoversEveryUpstreamParameterCombination()
{
    FormatCatalog catalog = FormatCatalog.Default;
    AssertEqual(7, catalog.Systems.Count);
    AssertEqual(20, catalog.TapeFormats.Count);
    AssertEqual(4, catalog.TapeSpeeds.Count);

    int tapeCases = 0;
    int tapeSuccesses = 0;
    int tapeErrors = 0;
    foreach (string system in catalog.Systems)
    {
        foreach (string tapeFormat in catalog.TapeFormats)
        {
            foreach (string tapeSpeed in catalog.TapeSpeeds.Keys)
            {
                tapeCases++;
                try
                {
                    FormatParameterSet parameters = catalog.GetTapeParameters(system, tapeFormat, tapeSpeed);
                    AssertEqual(system, parameters.System);
                    AssertEqual(tapeFormat, parameters.TapeFormat);
                    AssertEqual(tapeSpeed, parameters.TapeSpeed);
                    tapeSuccesses++;
                }
                catch (FormatParameterException ex)
                {
                    AssertFalse(ex.Message.StartsWith("Unknown tape format parameter case:", StringComparison.Ordinal));
                    tapeErrors++;
                }
            }
        }
    }

    AssertEqual(560, tapeCases);
    AssertEqual(tapeCases, tapeSuccesses + tapeErrors);
    AssertTrue(tapeSuccesses > 0);
    AssertTrue(tapeErrors > 0);

    foreach (string system in catalog.Systems)
    {
        try
        {
            FormatParameterSet parameters = catalog.GetCvbsParameters(system);
            AssertEqual(system, parameters.System);
        }
        catch (FormatParameterException ex)
        {
            AssertFalse(ex.Message.StartsWith("Unknown CVBS parameter case:", StringComparison.Ordinal));
        }
    }

    foreach (string system in new[] { "PAL", "NTSC" })
    {
        foreach (bool lowBand in new[] { false, true })
        {
            FormatParameterSet parameters = catalog.GetLaserDiscParameters(system, lowBand);
            AssertEqual(system, parameters.System);
            AssertEqual("LD", parameters.TapeFormat);
        }
    }
}

[Fact(DisplayName = "all CVBS and LD variants build and demodulate a block")]
public void AllCvbsAndLdVariantsBuildAndDemodulateBlock()
{
    const int blockLength = 4096;
    FormatCatalog catalog = FormatCatalog.Default;
    byte[] signedInput = BuildCatalogSignedRf(blockLength);

    int cvbsDecoded = 0;
    foreach (string system in catalog.Systems)
    {
        ParsedCommand command = Parse(CliSpecs.Cvbs, ["--system", system, "input.s16", "out"]);
        using DecodeSession session = DecodeSessionFactory.Create(command, blockLength);
        using var input = new MemoryStream(signedInput, writable: false);
        AssertCompleteDemodulatedBlock(
            session.Pipeline.DecodeBlock(input, 0, blockLength),
            blockLength,
            $"CVBS/{system}");
        cvbsDecoded++;
    }

    int laserDiscDecoded = 0;
    foreach (string system in new[] { "NTSC", "PAL" })
    {
        foreach (bool lowBand in new[] { false, true })
        {
            var commandArgs = new List<string>
            {
                system == "PAL" ? "--PAL" : "--NTSC",
                "--noEFM",
                "--disable_analog_audio"
            };
            if (lowBand)
            {
                commandArgs.Add("--lowband");
            }

            commandArgs.Add("input.s16");
            commandArgs.Add("out");
            using DecodeSession session = DecodeSessionFactory.Create(
                new CommandLineParser().Parse(CliSpecs.LaserDisc, commandArgs),
                blockLength);
            using var input = new MemoryStream(signedInput, writable: false);
            AssertCompleteDemodulatedBlock(
                session.Pipeline.DecodeBlock(input, 0, blockLength),
                blockLength,
                $"LD/{system}/lowband={lowBand}");
            laserDiscDecoded++;
        }
    }

    AssertEqual(7, cvbsDecoded);
    AssertEqual(4, laserDiscDecoded);
}

[Fact(DisplayName = "v0.4 tape-family blocks match upstream channels")]
public void TapeFamilyBlocksMatchUpstreamChannels()
{
    const int blockLength = 32_768;
    const string resourceName = "VHSDecode.Tests.Fixtures.tape-family-v0.4.0.json";
    using Stream resource = System.Reflection.Assembly.GetExecutingAssembly()
        .GetManifestResourceStream(resourceName)
        ?? throw new Exception($"Missing embedded tape-family baseline '{resourceName}'.");
    using JsonDocument baseline = JsonDocument.Parse(resource);
    AssertEqual(blockLength, baseline.RootElement.GetProperty("block_length").GetInt32());

    var inputBytes = new byte[blockLength];
    uint state = 0x12345678;
    for (int i = 0; i < inputBytes.Length; i++)
    {
        state = unchecked((state * 1664525) + 1013904223);
        inputBytes[i] = (byte)(state >> 24);
    }

    int cases = 0;
    int comparedChannels = 0;
    var burstMismatches = new List<string>();
    foreach (JsonElement item in baseline.RootElement.GetProperty("cases").EnumerateArray())
    {
        string system = item.GetProperty("system").GetString()!;
        string tapeFormat = item.GetProperty("tape_format").GetString()!;
        string tapeSpeed = item.GetProperty("tape_speed").GetString()!;
        string label = $"{system}/{tapeFormat}/{tapeSpeed}";
        ParsedCommand command = Parse(CliSpecs.Vhs,
        [
            "--system", system,
            "--tf", tapeFormat,
            "--ts", tapeSpeed,
            "--no_resample",
            "input.u8",
            "out"
        ]);
        using DecodeSession session = DecodeSessionFactory.CreateForRfParameterProbe(command, blockLength);
        using var input = new MemoryStream(inputBytes, writable: false);
        RfDemodulatedBlock block = session.Pipeline.DecodeBlock(input, 0, blockLength)
            ?? throw new Exception($"{label}: no RF block was decoded.");

        AssertNamedHash(label, "demod", item, FloatBitsSha256(block.Video));
        AssertNamedHash(label, "demod_05", item, FloatBitsSha256(block.VideoLowPass));
        if (item.TryGetProperty("demod_f64", out _))
        {
            comparedChannels++;
            AssertNamedHash(label, "demod_f64", item, DoubleBitsSha256(block.Video));
        }

        try
        {
            AssertNamedHash(label, "demod_burst", item, FloatBitsSha256(block.Chroma!));
            if (item.TryGetProperty("demod_burst_f64", out _))
            {
                comparedChannels++;
                AssertNamedHash(label, "demod_burst_f64", item, DoubleBitsSha256(block.Chroma!));
            }
        }
        catch (Exception ex)
        {
            burstMismatches.Add(ex.Message);
        }

        AssertNamedHash(label, "envelope", item, FloatBitsSha256(block.Envelope));
        comparedChannels += 4;

        cases++;
    }

    AssertEqual(357, cases);
    AssertEqual(1_432, comparedChannels);
    if (burstMismatches.Count != 0)
    {
        throw new Exception(string.Join(Environment.NewLine, burstMismatches));
    }
}

static void AssertNamedHash(string label, string channel, JsonElement expectedCase, string actual)
{
    string expected = expectedCase.GetProperty(channel).GetString()!;
    if (OperatingSystem.IsWindows() &&
        !string.Equals(expected, actual, StringComparison.Ordinal))
    {
        throw new Exception($"{label} {channel}: expected {expected}, got {actual}.");
    }
}

static void AssertCompleteDemodulatedBlock(RfDemodulatedBlock? block, int length, string label)
{
    if (block is null)
    {
        throw new Exception($"{label} returned no demodulated block.");
    }

    AssertEqual(length, block.Video.Length);
    AssertEqual(length, block.DemodRaw.Length);
    AssertEqual(length, block.VideoLowPass.Length);
    AssertTrue(block.Video.All(double.IsFinite));
    AssertTrue(block.DemodRaw.All(double.IsFinite));
    AssertTrue(block.VideoLowPass.All(double.IsFinite));
}

static byte[] BuildCatalogUnsignedRf(int length)
{
    var output = new byte[length];
    uint state = 0x12345678;
    for (int i = 0; i < output.Length; i++)
    {
        state = unchecked((state * 1664525) + 1013904223);
        output[i] = (byte)(state >> 24);
    }

    return output;
}

static byte[] BuildCatalogSignedRf(int length)
{
    byte[] output = BuildCatalogUnsignedRf(length * sizeof(short));
    for (int i = 1; i < output.Length; i += sizeof(short))
    {
        output[i] ^= 0x80;
    }

    return output;
}

[Fact(DisplayName = "format catalog returns VHS PAL parameters")]
public void FormatCatalogReturnsVhsPalParameters()
{
    FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    AssertClose(4_100_000.0, JsonDouble(parameters.SysParams, "ire0"), 1e-6);
    AssertClose(1_300_000.0, JsonDouble(parameters.RfParams, "video_bpf_low"), 1e-6);
    AssertClose(626_953.0, JsonDouble(parameters.RfParams, "color_under_carrier"), 1e-6);
    AssertEqual(0, parameters.Warnings.Count);
}

[Fact(DisplayName = "format catalog maps SLP to EP tape speed")]
public void FormatCatalogMapsSlpToEpTapeSpeed()
{
    FormatParameterSet ep = FormatCatalog.Default.GetTapeParameters("NTSC", "VHS", "ep");
    FormatParameterSet slp = FormatCatalog.Default.GetTapeParameters("NTSC", "VHS", "slp");
    AssertEqual("ep", slp.TapeSpeed);
    AssertClose(JsonDouble(ep.RfParams, "video_bpf_high"), JsonDouble(slp.RfParams, "video_bpf_high"), 1e-12);
    AssertClose(6_400_000.0, JsonDouble(slp.RfParams, "video_bpf_high"), 1e-6);
}

[Fact(DisplayName = "format catalog returns special line standard parameters")]
public void FormatCatalogReturnsSpecialLineStandardParameters()
{
    FormatParameterSet betamax405 = FormatCatalog.Default.GetTapeParameters("405", "BETAMAX", "sp");
    AssertEqual(405, JsonInt(betamax405.SysParams, "frame_lines"));
    AssertClose(98.765, JsonDouble(betamax405.SysParams, "line_period"), 1e-12);

    FormatParameterSet quad819 = FormatCatalog.Default.GetTapeParameters("819", "QUADRUPLEX", "sp");
    AssertEqual(819, JsonInt(quad819.SysParams, "frame_lines"));
    AssertClose(1_500_000.0, JsonDouble(quad819.RfParams, "video_bpf_low"), 1e-6);
}

[Fact(DisplayName = "format catalog preserves upstream unsupported-format errors")]
public void FormatCatalogPreservesUnsupportedFormatErrors()
{
    AssertThrows<FormatParameterException>(() => FormatCatalog.Default.GetTapeParameters("405", "VHS", "sp"));

    FormatParameterSet fallback = FormatCatalog.Default.GetTapeParameters("PAL", "BETAMAX_HIFI", "sp");
    AssertEqual(1, fallback.Warnings.Count);
    AssertEqual("Tape format \"BETAMAX_HIFI\" not supported for PAL yet", fallback.Warnings[0]);
    AssertClose(1_300_000.0, JsonDouble(fallback.RfParams, "video_bpf_low"), 1e-6);
}

[Fact(DisplayName = "format catalog returns CVBS and LD parameters")]
public void FormatCatalogReturnsCvbsAndLdParameters()
{
    FormatParameterSet cvbsPalm = FormatCatalog.Default.GetCvbsParameters("PALM");
    AssertEqual(525, JsonInt(cvbsPalm.SysParams, "frame_lines"));
    AssertClose(4_500_000.0, JsonDouble(cvbsPalm.RfParams, "video_lpf_freq"), 1e-6);

    FormatParameterSet ldNtsc = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: false);
    FormatParameterSet ldNtscLow = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: true);
    AssertClose(13_800_000.0, JsonDouble(ldNtsc.RfParams, "video_bpf_high"), 1e-6);
    AssertClose(12_500_000.0, JsonDouble(ldNtscLow.RfParams, "video_bpf_high"), 1e-6);
}

[Fact(DisplayName = "raw RF loaders read numeric samples")]
public void RawRfLoadersReadNumericSamples()
{
    AssertSequence([20, 30, 40], new UInt8SampleLoader().Read(new MemoryStream([10, 20, 30, 40]), 1, 3)!);
    AssertEqual(null, new UInt8SampleLoader().Read(new MemoryStream([10, 20]), 0, 3));
    AssertSequence([-128, -1, 0, 127], new Int8SampleLoader().Read(new MemoryStream([0x80, 0xFF, 0x00, 0x7F]), 0, 4)!);

    byte[] s16 = new byte[6];
    BinaryPrimitives.WriteInt16LittleEndian(s16.AsSpan(0, 2), -1);
    BinaryPrimitives.WriteInt16LittleEndian(s16.AsSpan(2, 2), 256);
    BinaryPrimitives.WriteInt16LittleEndian(s16.AsSpan(4, 2), short.MinValue);
    AssertSequence([-1, 256, short.MinValue], new Int16SampleLoader().Read(new MemoryStream(s16), 0, 3)!);

    byte[] u16 = new byte[4];
    BinaryPrimitives.WriteUInt16LittleEndian(u16.AsSpan(0, 2), 0);
    BinaryPrimitives.WriteUInt16LittleEndian(u16.AsSpan(2, 2), ushort.MaxValue);
    AssertSequence([0, ushort.MaxValue], new UInt16SampleLoader().Read(new MemoryStream(u16), 0, 2)!);

    byte[] f32 = new byte[8];
    BinaryPrimitives.WriteInt32LittleEndian(f32.AsSpan(0, 4), BitConverter.SingleToInt32Bits(0.5f));
    BinaryPrimitives.WriteInt32LittleEndian(f32.AsSpan(4, 4), BitConverter.SingleToInt32Bits(-1.0f));
    AssertSequence([16384, -32768], new Float32SampleLoader().Read(new MemoryStream(f32), 0, 2)!);
}

[Fact(DisplayName = "PCM16 stream loader reads with data offsets")]
public void Pcm16StreamLoaderReadsWithDataOffsets()
{
    byte[] bytes = [0xAA, 0xBB, 0x00, 0x80, 0x34, 0x12, 0xFF, 0x7F];
    var loader = new Pcm16StreamSampleLoader(dataOffset: 2, dataLengthBytes: 6);
    AssertSequence([0x1234, short.MaxValue], loader.Read(new MemoryStream(bytes), 1, 2)!);
    AssertEqual(null, loader.Read(new MemoryStream(bytes), 2, 2));
}

[Fact(DisplayName = "WAV PCM16 loader reads RIFF data chunk")]
public void WavePcm16LoaderReadsRiffDataChunk()
{
    byte[] wave = BuildPcm16Wave([1, -2, 300, short.MinValue], sampleRate: 40000);
    var stream = new MemoryStream(wave);
    WaveDataInfo info = WavePcm16SampleLoader.ReadWaveInfo(stream);
    AssertEqual(40000u, info.SampleRate);
    AssertEqual(8L, info.DataLengthBytes);

    var loader = new WavePcm16SampleLoader();
    AssertSequence([-2, 300], loader.Read(new MemoryStream(wave), 1, 2)!);
    AssertEqual(null, loader.Read(new MemoryStream(wave), 3, 2));

    byte[] stereoWave = BuildPcm16Wave([1, 2], sampleRate: 40000, channels: 2);
    AssertThrows<NotSupportedException>(() => WavePcm16SampleLoader.ReadWaveInfo(new MemoryStream(stereoWave)));
}

[Fact(DisplayName = "FFmpeg PCM16 loader reads container segments")]
public void FfmpegPcm16LoaderReadsContainerSegments()
{
    string? seenFilename = null;
    long seenSample = -1;
    int seenReadLength = -1;
    var loader = new FfmpegPcm16SampleLoader("capture.ldf", (filename, sample, readLength) =>
    {
        seenFilename = filename;
        seenSample = sample;
        seenReadLength = readLength;
        byte[] bytes = new byte[readLength * 2];
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(0, 2), -123);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(2, 2), 456);
        return bytes;
    });

    AssertSequence([-123, 456], loader.Read(Stream.Null, 12345, 2)!);
    AssertEqual("capture.ldf", seenFilename);
    AssertEqual(12345L, seenSample);
    AssertEqual(2, seenReadLength);

    var shortReader = new FfmpegPcm16SampleLoader("capture.flac", (_, _, _) => [0x01]);
    AssertEqual(null, shortReader.Read(Stream.Null, 0, 1));
}

[Fact(DisplayName = "FFmpeg PCM16 loader reuses only returned stream blocks")]
public void FfmpegPcm16LoaderReusesOnlyReturnedStreamBlocks()
{
    const int blockLength = 32 * 1024;
    var samples = new short[(2 * blockLength) + 1];
    samples[0] = short.MinValue;
    samples[blockLength] = short.MaxValue;
    byte[] pcm = BuildPcm16Bytes(samples);
    using var loader = new FfmpegPcm16SampleLoader("capture.flac", (_, _) => new MemoryStream(pcm));
    IReusableRfSampleLoader reusable = loader;

    double[] first = reusable.ReadReusable(Stream.Null, 0, blockLength)!;
    double[] second = reusable.ReadReusable(Stream.Null, blockLength, blockLength)!;
    Assert.NotSame(first, second);
    reusable.ReturnReusable(first);

    double[] rewound = reusable.ReadReusable(Stream.Null, 0, blockLength)!;
    Assert.Same(first, rewound);
    AssertEqual((double)short.MinValue, rewound[0]);
    AssertEqual((double)short.MaxValue, second[0]);
    reusable.ReturnReusable(rewound);
    Assert.Null(reusable.ReadReusable(Stream.Null, 2 * blockLength, blockLength));
    double[] ordinary = Assert.IsType<double[]>(loader.Read(Stream.Null, 0, blockLength));
    Assert.NotSame(first, ordinary);
    AssertEqual((double)short.MinValue, ordinary[0]);
    reusable.ReturnReusable(second);
}

[Fact(DisplayName = "FFmpeg PCM16 loader builds upstream LDF seek arguments")]
public void FfmpegPcm16LoaderBuildsUpstreamLdfSeekArguments()
{
    AssertEqual("25.025", FfmpegPcm16SampleLoader.FormatSeekSeconds(1_001_000));
    AssertEqual("61.783240223", FfmpegPcm16SampleLoader.FormatSeekSeconds(1_105_920, 17_900));
    IReadOnlyList<string> args = FfmpegPcm16SampleLoader.BuildFfmpegArguments("capture.ldf", 80_000);
    AssertContains(string.Join(" ", args), "-i capture.ldf -ss 2");
    IReadOnlyList<string> native179Args = FfmpegPcm16SampleLoader.BuildFfmpegArguments(
        "capture.flac",
        1_105_920,
        17_900);
    AssertContains(string.Join(" ", native179Args), "-i capture.flac -ss 61.783240223");
    AssertContains(string.Join(" ", args), "-f s16le");
    AssertContains(string.Join(" ", args), "-acodec pcm_s16le");
    AssertContains(string.Join(" ", args), "-ac 1 -");
}

[Fact(DisplayName = "FFmpeg PCM16 loader streams and rewinds container output")]
public void FfmpegPcm16LoaderStreamsAndRewindsContainerOutput()
{
    AssertEqual(2 * 1024 * 1024, FfmpegPcm16SampleLoader.DefaultRewindSize);
    AssertEqual(40 * 1024 * 1024, FfmpegPcm16SampleLoader.DefaultSeekThreshold);
    byte[] pcm = BuildPcm16Bytes([1, 2, 3, 4, 5, 6, 7, 8]);
    var opens = new List<long>();
    using var loader = new FfmpegPcm16SampleLoader("capture.ldf", (_, startSample) =>
    {
        opens.Add(startSample);
        int byteOffset = checked((int)Math.Min(pcm.Length, startSample * 2));
        return new MemoryStream(pcm[byteOffset..]);
    }, rewindSize: 8);

    AssertSequence([1, 2], loader.Read(Stream.Null, 0, 2)!);
    AssertSequence([3, 4], loader.Read(Stream.Null, 2, 2)!);
    AssertSequence([2, 3], loader.Read(Stream.Null, 1, 2)!);
    AssertSequence([8], loader.Read(Stream.Null, 7, 1)!);
    AssertSequence([1], loader.Read(Stream.Null, 0, 1)!);
    AssertEqual(2, opens.Count);
    AssertEqual(0L, opens[0]);
    AssertEqual(0L, opens[1]);

    var seekOpens = new List<long>();
    using var seekingLoader = new FfmpegPcm16SampleLoader("capture.flac", (_, startSample) =>
    {
        seekOpens.Add(startSample);
        int byteOffset = checked((int)Math.Min(pcm.Length, startSample * 2));
        return new MemoryStream(pcm[byteOffset..]);
    }, rewindSize: 4, seekThreshold: 4);

    AssertSequence([1], seekingLoader.Read(Stream.Null, 0, 1)!);
    AssertSequence([6], seekingLoader.Read(Stream.Null, 5, 1)!);
    AssertEqual(2, seekOpens.Count);
    AssertEqual(5L, seekOpens[1]);

    using var failingLoader = new FfmpegPcm16SampleLoader(
        "broken.ldf",
        (_, _) => new MemoryStream([]),
        rewindSize: 8,
        exitCodeAfterOutputEnd: () => 1,
        stderrProvider: () => "container decode failed");
    try
    {
        _ = failingLoader.Read(Stream.Null, 0, 1);
        throw new Exception("Expected FFmpeg streaming failure.");
    }
    catch (InvalidOperationException ex)
    {
        AssertContains(ex.Message, "FFmpeg failed while streaming 'broken.ldf'");
        AssertContains(ex.Message, "container decode failed");
    }
}

[Fact(DisplayName = "FFmpeg stream loader reads forward and rewind samples")]
public void FfmpegStreamLoaderReadsForwardAndRewindSamples()
{
    byte[] pcm = new byte[8];
    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(0, 2), 1);
    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(2, 2), 2);
    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(4, 2), 3);
    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(6, 2), 4);
    using var decoded = new MemoryStream(pcm);
    using var loader = new FfmpegStreamSampleLoader([], [], _ => decoded, rewindSize: 8);

    AssertSequence([2, 3], loader.Read(Stream.Null, 1, 2)!);
    AssertSequence([1, 2], loader.Read(Stream.Null, 0, 2)!);
    AssertEqual(null, loader.Read(Stream.Null, 4, 1));

    using var failingLoader = new FfmpegStreamSampleLoader(
        [],
        [],
        _ => new MemoryStream([]),
        rewindSize: 8,
        exitCodeAfterOutputEnd: () => 1,
        stderrProvider: () => "resample failed");
    try
    {
        _ = failingLoader.Read(Stream.Null, 0, 1);
        throw new Exception("Expected FFmpeg resampling failure.");
    }
    catch (InvalidOperationException ex)
    {
        AssertContains(ex.Message, "FFmpeg failed while resampling RF input");
        AssertContains(ex.Message, "resample failed");
    }
}

[Fact(DisplayName = "RF loader factory maps resampling extensions")]
public void RfLoaderFactoryMapsResamplingExtensions()
{
    AssertStringSequence(["-f", "u8"], RfLoaderFactory.BuildResamplingInputArguments("capture.u8").ToArray());
    AssertStringSequence(["-f", "s16le"], RfLoaderFactory.BuildResamplingInputArguments("capture.raw").ToArray());
    AssertStringSequence(["-f", "f32le"], RfLoaderFactory.BuildResamplingInputArguments("capture.rf").ToArray());
    AssertEqual(0, RfLoaderFactory.BuildResamplingInputArguments("capture.U8").Count);
    IReadOnlyList<string> outputArgs = RfLoaderFactory.BuildResamplingOutputArguments(FrequencyParser.ParseMHz("8fsc"));
    AssertEqual("-filter:a", outputArgs[0]);
    AssertContains(outputArgs[1], "asetrate=28636363.636363");
    AssertContains(outputArgs[1], "aresample=40000000");
    AssertEqual(0, RfLoaderFactory.BuildResamplingOutputArguments(40.0).Count);
    AssertStringSequence(
        ["-filter:a", "asetrate=17900000.0,aresample=40000000.0"],
        RfLoaderFactory.BuildResamplingOutputArguments(17.9).ToArray());
    AssertStringSequence(
        ["-filter:a", "asetrate=40000001.0,aresample=40000000.0"],
        RfLoaderFactory.BuildResamplingOutputArguments(40.000001).ToArray());
    AssertStringSequence(
        ["-filter:a", "asetrate=0.0,aresample=40000000.0"],
        RfLoaderFactory.BuildResamplingOutputArguments(0.0).ToArray());
    AssertStringSequence(
        ["-filter:a", "asetrate=nan,aresample=40000000.0"],
        RfLoaderFactory.BuildResamplingOutputArguments(double.NaN).ToArray());

    AssertType<Int16SampleLoader>(RfLoaderFactory.CreateResampling("capture.s16", 40.0));
    AssertType<FfmpegStreamSampleLoader>(RfLoaderFactory.CreateResampling("capture.s16", 40.000001));
    var loader = (FfmpegStreamSampleLoader)RfLoaderFactory.CreateResampling("capture.r8", FrequencyParser.CxAdcMHz);
    AssertStringSequence(["-f", "u8"], loader.InputArguments.ToArray());
    AssertThrows<NotSupportedException>(() => RfLoaderFactory.CreateResampling("capture.lds", 28.0));
}

[Fact(DisplayName = "packed LDS loader unpacks 4x10 bit samples")]
public void PackedLdsLoaderUnpacksSamples()
{
    byte[] packed = Pack4x10([0, 512, 1023, 513, 1, 2, 3, 4, 5, 6, 7, 8]);
    double[]? actual = new PackedDdD4To40SampleLoader().Read(new MemoryStream(packed), 1, 5);
    AssertSequence([0, 32704, 64, -32704, -32640], actual!);
}

[Theory(DisplayName = "packed LDS loader handles every group alignment")]
[InlineData(0, 1)]
[InlineData(1, 1)]
[InlineData(2, 2)]
[InlineData(3, 1)]
[InlineData(4, 8)]
[InlineData(5, 7)]
[InlineData(6, 9)]
[InlineData(7, 10)]
public void PackedLdsLoaderHandlesEveryGroupAlignment(int start, int length)
{
    int[] samples = Enumerable.Range(0, 32)
        .Select(index => (index * 73) % 1024)
        .ToArray();
    byte[] packed = Pack4x10(samples);

    double[] expected = samples
        .Skip(start)
        .Take(length)
        .Select(value => (double)(short)((value - 512) << 6))
        .ToArray();
    double[]? actual = new PackedDdD4To40SampleLoader().Read(
        new MemoryStream(packed),
        start,
        length);

    AssertSequence(expected, actual!);
}

[Fact(DisplayName = "packed LDS loader reuses its byte input buffer")]
public void PackedLdsLoaderReusesItsByteInputBuffer()
{
    const int readLength = 32_768;
    int[] samples = Enumerable.Range(0, readLength + 4)
        .Select(index => (index * 73) % 1024)
        .ToArray();
    byte[] packed = Pack4x10(samples);
    using var stream = new MemoryStream(packed, writable: false);
    var loader = new PackedDdD4To40SampleLoader();
    _ = loader.Read(stream, 0, readLength);

    long before = GC.GetAllocatedBytesForCurrentThread();
    double[]? actual = loader.Read(stream, 0, readLength);
    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

    Assert.NotNull(actual);
    Assert.Equal(readLength, actual.Length);
    Assert.Equal((double)(short)((samples[0] - 512) << 6), actual[0]);
    Assert.Equal((double)(short)((samples[readLength - 1] - 512) << 6), actual[^1]);
    Assert.True(
        allocated < 270_000,
        $"Warm 32K packed LDS read allocated {allocated:N0} bytes.");
}

[Fact(DisplayName = "packed LDS reusable reads overwrite every decoded sample")]
public void PackedLdsReusableReadsOverwriteEveryDecodedSample()
{
    const int readLength = 8;
    int[] samples = Enumerable.Range(0, 32)
        .Select(index => (index * 73) % 1024)
        .ToArray();
    byte[] packed = Pack4x10(samples);
    using var stream = new MemoryStream(packed, writable: false);
    var loader = new PackedDdD4To40SampleLoader();

    double[] first = loader.ReadReusable(stream, 0, readLength)!;
    Array.Fill(first, double.NaN);
    loader.ReturnReusable(first);
    double[] second = loader.ReadReusable(stream, 5, readLength)!;

    Assert.Same(first, second);
    Assert.Equal(
        samples
            .Skip(5)
            .Take(readLength)
            .Select(value => (double)(short)((value - 512) << 6)),
        second);

    loader.ReturnReusable(second);
    Assert.Equal(1, loader.CachedReusableDecodedBufferCount);
}

[Fact(DisplayName = "packed LDS reusable reads allocate no decoded array after warmup")]
public void PackedLdsReusableReadsAllocateNoDecodedArrayAfterWarmup()
{
    const int readLength = 32_768;
    int[] samples = Enumerable.Range(0, readLength + 4)
        .Select(index => (index * 73) % 1024)
        .ToArray();
    byte[] packed = Pack4x10(samples);
    using var stream = new MemoryStream(packed, writable: false);
    var loader = new PackedDdD4To40SampleLoader();
    double[] warm = loader.ReadReusable(stream, 0, readLength)!;
    loader.ReturnReusable(warm);

    long before = GC.GetAllocatedBytesForCurrentThread();
    double[]? actual = loader.ReadReusable(stream, 0, readLength);
    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

    Assert.NotNull(actual);
    Assert.Same(warm, actual);
    Assert.Equal((double)(short)((samples[0] - 512) << 6), actual[0]);
    Assert.Equal((double)(short)((samples[readLength - 1] - 512) << 6), actual[^1]);
    loader.ReturnReusable(actual);
    Assert.True(
        allocated < 32 * 1_024,
        $"Warm reusable 32K packed LDS read allocated {allocated:N0} bytes.");
}

[Fact(DisplayName = "packed LDS reusable reads accept exact EOF and validate impossible reads before renting")]
public void PackedLdsReusableReadsHandleExactEofBeforeRenting()
{
    byte[] exact = Pack4x10(Enumerable.Range(0, 8).ToArray());
    var exactLoader = new PackedDdD4To40SampleLoader();
    Assert.Empty(exactLoader.Read(
        new MemoryStream([], writable: false),
        sample: 1,
        readLength: 0)!);
    double[] final = Assert.IsType<double[]>(exactLoader.ReadReusable(
        new MemoryStream(exact, writable: false),
        sample: 0,
        readLength: 8));
    Assert.Equal(
        Enumerable.Range(0, 8).Select(value => (double)(short)((value - 512) << 6)),
        final);

    var beyondEofLoader = new PackedDdD4To40SampleLoader();

    double[]? actual = beyondEofLoader.ReadReusable(
        new MemoryStream(exact, writable: false),
        sample: 0,
        readLength: 9);

    Assert.Null(actual);
    Assert.Equal(0, beyondEofLoader.CachedReusableDecodedBufferCount);
}

[Fact(DisplayName = "packed LDS reusable decoded buffer retention is bounded")]
public void PackedLdsReusableDecodedBufferRetentionIsBounded()
{
    var loader = new PackedDdD4To40SampleLoader();
    for (int i = 0; i < PackedDdD4To40SampleLoader.MaximumRetainedDecodedBufferCount + 4; i++)
    {
        loader.ReturnReusable(new double[8]);
    }

    Assert.Equal(
        PackedDdD4To40SampleLoader.MaximumRetainedDecodedBufferCount,
        loader.CachedReusableDecodedBufferCount);

    var oversizedLoader = new PackedDdD4To40SampleLoader();
    oversizedLoader.ReturnReusable(
        new double[PackedDdD4To40SampleLoader.MaximumRetainedDecodedBufferLength + 1]);
    Assert.Equal(0, oversizedLoader.CachedReusableDecodedBufferCount);
}

[Fact(DisplayName = "packed LDS loader buffer cache remains safe under concurrent reads")]
public void PackedLdsLoaderBufferCacheRemainsSafeUnderConcurrentReads()
{
    int[] samples = Enumerable.Range(0, 4_100)
        .Select(index => (index * 73) % 1024)
        .ToArray();
    byte[] packed = Pack4x10(samples);
    var loader = new PackedDdD4To40SampleLoader();

    Parallel.For(
        0,
        32,
        new ParallelOptions { MaxDegreeOfParallelism = 8 },
        iteration =>
        {
            int start = iteration % 8;
            const int length = 2_048;
            using var stream = new MemoryStream(packed, writable: false);
            double[] expected = samples
                .Skip(start)
                .Take(length)
                .Select(value => (double)(short)((value - 512) << 6))
                .ToArray();
            double[]? actual = loader.Read(stream, start, length);

            Assert.Equal(expected, actual);
        });
}

[Fact(DisplayName = "packed r30 loader unpacks 3x10 bit samples")]
public void PackedR30LoaderUnpacksSamples()
{
    byte[] packed = Pack3x10([1, 2, 3, 4, 5, 6]);
    double[]? actual = new Packed3To32SampleLoader().Read(new MemoryStream(packed), 2, 3);
    AssertSequence([3, 4, 5], actual!);
}

[Fact(DisplayName = "RF loader factory maps native extensions")]
public void RfLoaderFactoryMapsNativeExtensions()
{
    AssertType<UInt8SampleLoader>(RfLoaderFactory.CreateNative("capture.u8"));
    AssertType<UInt8SampleLoader>(RfLoaderFactory.CreateNative("capture.r8"));
    AssertType<Int16SampleLoader>(RfLoaderFactory.CreateNative("capture.s16"));
    AssertType<UInt16SampleLoader>(RfLoaderFactory.CreateNative("capture.u16"));
    AssertType<UInt16SampleLoader>(RfLoaderFactory.CreateNative("capture.r16"));
    AssertType<Float32SampleLoader>(RfLoaderFactory.CreateNative("capture.rf"));
    AssertType<PackedDdD4To40SampleLoader>(RfLoaderFactory.CreateNative("capture.lds"));
    AssertType<Packed3To32SampleLoader>(RfLoaderFactory.CreateNative("capture.r30"));
    AssertType<FfmpegStreamSampleLoader>(RfLoaderFactory.CreateNative("capture.s8"));
    AssertType<FfmpegPcm16SampleLoader>(RfLoaderFactory.CreateNative("capture.wav"));
    AssertType<FfmpegPcm16SampleLoader>(RfLoaderFactory.CreateNative("capture.ldf"));
    AssertType<FfmpegPcm16SampleLoader>(RfLoaderFactory.CreateNative("capture.flac"));
    AssertType<FfmpegPcm16SampleLoader>(RfLoaderFactory.CreateNative("capture.vhs"));
    AssertType<FfmpegPcm16SampleLoader>(RfLoaderFactory.CreateNative("capture.raw.oga"));
    var fallback = (FfmpegStreamSampleLoader)RfLoaderFactory.CreateNative("capture.mka");
    AssertEqual(0, fallback.InputArguments.Count);
    AssertEqual(0, fallback.OutputArguments.Count);
    AssertType<FfmpegStreamSampleLoader>(RfLoaderFactory.CreateNative("capture.LDS"));
    AssertType<UInt8SampleLoader>(RfLoaderFactory.CreateNative(
        "capture.U8",
        preferPyAvMappedRawFlacSeeking: false,
        ignoreExtensionCase: true));
    AssertType<FfmpegPcm16SampleLoader>(RfLoaderFactory.CreateNative(
        "capture.LDF",
        preferPyAvMappedRawFlacSeeking: false,
        ignoreExtensionCase: true));
}
}
