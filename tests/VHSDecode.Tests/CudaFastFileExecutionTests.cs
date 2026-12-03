using System.Text.Json.Nodes;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp.CudaFast;
using Xunit;

namespace VHSDecode.Tests;

public sealed class CudaFastFileExecutionTests : IDisposable
{
    private readonly string _directory =
        Directory.CreateTempSubdirectory("vhsdecode-cuda-file-tests-").FullName;

    private string InputPath => Path.Combine(_directory, "input.s16");
    private string OutputBase => Path.Combine(_directory, "output");
    private string LumaPath => OutputBase + ".tbc";
    private string ChromaPath => OutputBase + "_chroma.tbc";
    private string JsonPath => OutputBase + ".tbc.json";

    [Theory]
    [InlineData("PAL", "40", false, 1_600_002L, 40.0, 1U)]
    [InlineData("PAL", "40", true, 1_600_002L, 20.0, 2U)]
    [InlineData("NTSC", "20", true, 667_334L, 20.0, 1U)]
    public void PlanConvertsStartFramesOnTheSourceClock(
        string system,
        string sourceRate,
        bool decodeAt20Msps,
        long expectedStart,
        double expectedDecodeRate,
        uint expectedDecimation)
    {
        const long sourceSamples = 4_000_000;
        CreateInput(sourceSamples);
        string[] rateOptions = decodeAt20Msps ? ["--decode-at-20msps"] : [];
        CudaFastFileRunPlan plan = CudaFastFileRunPlan.Create(Parse(
            ["--system", system, "--frequency", sourceRate, "--start", "1",
                "--length", "1", "--ts", "lp", .. rateOptions]));

        Assert.Equal(system == "PAL" ? CudaFastProfile.Pal : CudaFastProfile.Ntsc, plan.Profile);
        Assert.Equal(CudaFastTapeSpeed.Lp, plan.TapeSpeed);
        Assert.Equal(expectedStart, plan.SourceStart);
        Assert.Equal(expectedDecodeRate, plan.DecodeSampleRateMhz);
        Assert.Equal(expectedDecimation, plan.DeviceDecimationFactor);
        Assert.Equal(decodeAt20Msps, plan.DecodeAt20Msps);
        Assert.Equal(2, plan.RequestedFields);
        Assert.Equal(sourceSamples - expectedStart, plan.AvailableSourceSamples);
    }

    [Fact]
    public void ExplicitFileLocationOverridesStartFrameAtPhysicalEof()
    {
        CreateInput(64);
        CudaFastFileRunPlan plan = CudaFastFileRunPlan.Create(Parse(
            "--start", "1", "--start_fileloc", "63.75", "--decode-at-20msps"));

        Assert.Equal(63, plan.SourceStart);
        Assert.Equal(1, plan.AvailableSourceSamples);
        Assert.Null(plan.RequestedFields);
    }

    [Theory]
    [InlineData("0", "does not yet emit an empty output")]
    [InlineData("-1", "does not yet emit an empty output")]
    [InlineData("1073741824", "explicit field count exceeds 2147483647")]
    public void BadExplicitFieldLimitWinsBeforeAnyNativeWork(string length, string message)
    {
        CreateInput(16);
        var runner = new CudaFastDecodeRunner(() => throw new InvalidOperationException("Unexpected native startup."));
        TbcFieldSequenceDecodeResult result = runner.TryDecodeAndWrite(
            Parse("--length", length), TextWriter.Null, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains(message, result.Message, StringComparison.Ordinal);
        Assert.Null(result.Paths);
        Assert.Empty(Directory.GetFiles(_directory, "output*"));
    }

    [Fact]
    public void StartAtEofPrecedesExplicitZeroLength()
    {
        CreateInput(64);
        ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(
            () => CudaFastFileRunPlan.Create(Parse("--start_fileloc", "64", "--length", "0")));

        Assert.Contains("CUDA-fast start sample 64 is outside the input's 64 samples.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CancellationIsCheckedBeforeMissingInputAndNativeStartup()
    {
        var runner = new CudaFastDecodeRunner(() => throw new InvalidOperationException("Unexpected native startup."));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            runner.TryDecodeAndWrite(Parse(), TextWriter.Null, cancellation.Token));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public void CancellationAfterNativeReturnStopsManagedFinalization()
    {
        CreateInput(16);
        using var cancellation = new CancellationTokenSource();
        string? nativeMetadata = null;
        var runner = new CudaFastDecodeRunner(() => new FileProducingRuntime(() =>
        {
            nativeMetadata = WriteNativeOutputs(fieldCount: 1, bytesPerOutput: 40);
            cancellation.Cancel();
            return NativeResult(1);
        }));

        OperationCanceledException error = Assert.Throws<OperationCanceledException>(() =>
            runner.TryDecodeAndWrite(Parse(), TextWriter.Null, cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(nativeMetadata, File.ReadAllText(JsonPath));
        Assert.Equal(40, new FileInfo(LumaPath).Length);
        Assert.Equal(40, new FileInfo(ChromaPath).Length);
    }

    [Fact]
    public void FinalizationPublishesOnlyCompleteFieldsAtEof()
    {
        WriteNativeOutputs(fieldCount: 1, bytesPerOutput: 40);

        CudaFastFileOutput.Summary output = CudaFastFileOutput.Complete(
            OutputBase, sourceStart: 13, requestedFields: 4, NativeResult(1), sourceSamplesPerDecodeSample: 2);

        Assert.Equal(1, output.WrittenFields);
        Assert.Equal(new TbcOutputPaths(LumaPath, JsonPath, ChromaPath), output.Paths);
        Assert.Equal(12, new FileInfo(LumaPath).Length);
        Assert.Equal(12, new FileInfo(ChromaPath).Length);
        JsonObject root = JsonNode.Parse(File.ReadAllText(JsonPath))!.AsObject();
        JsonObject video = root["videoParameters"]!.AsObject();
        JsonObject field = Assert.Single(root["fields"]!.AsArray())!.AsObject();
        Assert.Equal(1, video["numberOfSequentialFields"]!.GetValue<int>());
        Assert.Equal("cuda-fast", video["dspBackend"]!.GetValue<string>());
        Assert.Equal(1, field["seqNo"]!.GetValue<int>());
        Assert.Equal(27L, field["fileLoc"]!.GetValue<long>());
        Assert.True(field["isFirstField"]!.GetValue<bool>());
        Assert.False(File.Exists(JsonPath + ".cuda-fast.tmp"));
    }

    [Theory]
    [InlineData("geometry", "native geometry")]
    [InlineData("metadata field count", "metadata field count did not match")]
    [InlineData("native field count", "native field count")]
    [InlineData("no fields", "did not find a complete field")]
    public void InvalidOutputContractsLeaveNativeFilesIntact(string contract, string message)
    {
        int fields = contract == "no fields" ? 0 : 2;
        string metadata = WriteNativeOutputs(fields, bytesPerOutput: 40);
        CudaFastNativeResult result = NativeResult(fields);
        switch (contract)
        {
            case "geometry":
                result = result with { OutputFieldLines = 3 };
                break;
            case "metadata field count":
                JsonNode root = JsonNode.Parse(metadata)!;
                root["videoParameters"]!["numberOfSequentialFields"] = 3;
                metadata = root.ToJsonString();
                File.WriteAllText(JsonPath, metadata);
                break;
            case "native field count":
                result = result with { FieldsWritten = 3 };
                break;
        }

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
            CudaFastFileOutput.Complete(OutputBase, sourceStart: 0, requestedFields: 1, result));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(metadata, File.ReadAllText(JsonPath));
        Assert.Equal(40, new FileInfo(LumaPath).Length);
        Assert.Equal(40, new FileInfo(ChromaPath).Length);
    }

    [Fact]
    public void FileLocationOverflowDoesNotChangeAnyNativeFile()
    {
        string metadata = WriteNativeOutputs(fieldCount: 1, bytesPerOutput: 40);
        Assert.Throws<OverflowException>(() => CudaFastFileOutput.Complete(
            OutputBase, sourceStart: long.MaxValue, requestedFields: null, NativeResult(1)));

        Assert.Equal(metadata, File.ReadAllText(JsonPath));
        Assert.Equal(40, new FileInfo(LumaPath).Length);
        Assert.Equal(40, new FileInfo(ChromaPath).Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ShortStreamFailsWithTheOriginalOutputOrdering(bool shortLuma)
    {
        string metadata = WriteNativeOutputs(fieldCount: 2, bytesPerOutput: 40);
        string shortPath = shortLuma ? LumaPath : ChromaPath;
        File.WriteAllBytes(shortPath, new byte[10]);

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
            CudaFastFileOutput.Complete(OutputBase, sourceStart: 0, requestedFields: 1, NativeResult(2)));

        Assert.Contains($"'{shortPath}' was shorter", error.Message, StringComparison.Ordinal);
        Assert.Equal(shortLuma ? 10 : 12, new FileInfo(LumaPath).Length);
        Assert.Equal(shortLuma ? 40 : 10, new FileInfo(ChromaPath).Length);
        Assert.Equal(metadata, File.ReadAllText(JsonPath));
        Assert.False(File.Exists(JsonPath + ".cuda-fast.tmp"));
    }

    [Fact]
    public void FailedMetadataReplacementPreservesNativeJsonAfterStreamTruncation()
    {
        string metadata = WriteNativeOutputs(fieldCount: 2, bytesPerOutput: 40);
        string tempPath = JsonPath + ".cuda-fast.tmp";
        Directory.CreateDirectory(tempPath);

        Exception? error = Record.Exception(() => CudaFastFileOutput.Complete(
            OutputBase, sourceStart: 0, requestedFields: 1, NativeResult(2)));

        Assert.True(error is UnauthorizedAccessException or IOException, error?.ToString());
        Assert.Equal(metadata, File.ReadAllText(JsonPath));
        Assert.Equal(12, new FileInfo(LumaPath).Length);
        Assert.Equal(12, new FileInfo(ChromaPath).Length);
    }

    [Fact]
    public void RunnerReportsDiskFinalizationFailureWithoutPublishingPaths()
    {
        CreateInput(16);
        var runner = new CudaFastDecodeRunner(() => new FileProducingRuntime(() =>
        {
            WriteNativeOutputs(fieldCount: 1, bytesPerOutput: 40);
            File.Delete(ChromaPath);
            return NativeResult(1);
        }));

        TbcFieldSequenceDecodeResult result = runner.TryDecodeAndWrite(
            Parse(), TextWriter.Null, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains(ChromaPath, result.Message, StringComparison.Ordinal);
        Assert.Null(result.Paths);
        Assert.Empty(result.Fields);
        Assert.Equal(12, new FileInfo(LumaPath).Length);
        Assert.True(File.Exists(JsonPath));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private ParsedCommand Parse(params string[] options) => new CommandLineParser().Parse(CliSpecs.Vhs,
        ["--dsp-backend", "cuda-fast", "--compat-version", "v0.4.0", .. options, InputPath, OutputBase]);

    private void CreateInput(long samples)
    {
        using FileStream stream = File.Create(InputPath);
        stream.SetLength(samples * sizeof(short));
    }

    private string WriteNativeOutputs(int fieldCount, int bytesPerOutput)
    {
        File.WriteAllBytes(LumaPath, new byte[bytesPerOutput]);
        File.WriteAllBytes(ChromaPath, new byte[bytesPerOutput]);
        var fields = new JsonArray();
        for (int i = 0; i < fieldCount; i++)
        {
            fields.Add(new JsonObject { ["seqNo"] = i + 12, ["fileLoc"] = i + 7L, ["isFirstField"] = i == 0 });
        }

        var root = new JsonObject
        {
            ["videoParameters"] = new JsonObject
            {
                ["fieldWidth"] = 3,
                ["fieldHeight"] = 2,
                ["numberOfSequentialFields"] = fieldCount
            },
            ["fields"] = fields
        };
        string metadata = root.ToJsonString();
        File.WriteAllText(JsonPath, metadata);
        return metadata;
    }

    private static CudaFastNativeResult NativeResult(int fields) => new((uint)fields, 3, 2, 0.125);

    private sealed class FileProducingRuntime(Func<CudaFastNativeResult> writeNativeFiles) : ICudaFastNativeRuntime
    {
        public CudaFastRuntimeInfo GetRuntimeInfo(int deviceId) => new(0, deviceId, 8, 9, 1, 0, 0, "test GPU");

        public CudaFastNativeResult Run(CudaFastNativeRunConfiguration configuration) => writeNativeFiles();
    }
}
