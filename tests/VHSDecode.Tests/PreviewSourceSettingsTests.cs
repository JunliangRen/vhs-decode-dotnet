using System.Numerics;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PreviewSourceConsoleCollection
{
    public const string Name = "Preview source console input";
}

[Collection(PreviewSourceConsoleCollection.Name)]
public sealed class PreviewSourceSettingsTests : IDisposable
{
    private const double OriginalIre0 = 3_123_456.0;
    private const string ParamsJson = """
        {
          "sys_params": {"ire0": 3123456.0},
          "rf_params": {"ire0": 4000000.0}
        }
        """;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("vhs-preview-source-");

    [Theory]
    [InlineData(40_000_000, true)]
    [InlineData(20_000_000, false)]
    public async Task ChangedParamsFileDoesNotAffectIndependentlyBoundHlsWindows(int sourceRate, bool delete)
    {
        string path = Path.Combine(_directory.FullName, "params.json");
        File.WriteAllText(path, ParamsJson);
        using PreviewWindowSource source = OpenPreview(
            path, sourceRate, out PreviewTimeline timeline, out DecodeFilterSet startupFilters);
        if (delete)
        {
            File.Delete(path);
        }
        else
        {
            File.WriteAllText(path, "invalid JSON");
        }

        PreviewHlsWindowPlan firstPlan = PreviewHlsWindowPlan.Create(timeline, 0, 0.0, 20_000_000.0);
        PreviewHlsWindowPlan secondPlan = PreviewHlsWindowPlan.Create(timeline, 1, 0.0, 20_000_000.0);
        WindowState[] windows = await Task.WhenAll(
            InspectWindowAsync(source, secondPlan),
            InspectWindowAsync(source, firstPlan));

        Assert.Equal(0, windows[1].Bounds.StartSample);
        long sourceStart = (long)Math.Round(secondPlan.DecodeStartSeconds * sourceRate, MidpointRounding.AwayFromZero);
        Assert.Equal(sourceStart / (sourceRate / 20_000_000), windows[0].Bounds.StartSample);
        Assert.Equal(new BigInteger(secondPlan.RequestedDecodeFrames * 2), windows[0].Bounds.RequestedFieldCount);
        Assert.Equal(new BigInteger(firstPlan.RequestedDecodeFrames * 2), windows[1].Bounds.RequestedFieldCount);
        foreach (WindowState window in windows)
        {
            Assert.Equal(OriginalIre0, window.Ire0);
            Assert.Equal(DspBackend.Exact, window.Backend);
            Assert.Equal(UpstreamBehaviorProfile.Current, window.Profile);
        }
        Assert.Single(windows, window => ReferenceEquals(window.Filters, startupFilters));
        Assert.Equal(windows[0].Filters.Video, windows[1].Filters.Video);
        Assert.Equal(windows[0].Filters.RfMtf, windows[1].Filters.RfMtf);
        Assert.NotSame(windows[0].Decoder, windows[1].Decoder);
        Assert.NotSame(windows[0].Stream, windows[1].Stream);
        Assert.NotSame(windows[0].Filters.Video, windows[1].Filters.Video);
        Assert.NotSame(windows[0].Filters.RfMtf, windows[1].Filters.RfMtf);
        Assert.NotSame(windows[0].Filters.RfMtfMagnitude, windows[1].Filters.RfMtfMagnitude);
        Complex expectedMtf = windows[1].Filters.RfMtf[0];
        windows[0].Filters.RfMtf[0] = new Complex(-9.0, 17.0);
        Assert.Equal(expectedMtf, windows[1].Filters.RfMtf[0]);
    }

    [Fact]
    public void StandardInputParamsAreConsumedOnceForThePreviewSource()
    {
        TextReader previous = Console.In;
        using var input = new CountingTextReader(ParamsJson);
        Console.SetIn(input);
        try
        {
            const int sourceRate = 40_000_000;
            using PreviewWindowSource source = OpenPreview(
                "-", sourceRate, out PreviewTimeline timeline, out DecodeFilterSet startupFilters);
            using DecodeSession later = source.OpenTbcWindow(PreviewHlsWindowPlan.Create(timeline, 1, 0.0, 20_000_000.0));
            using DecodeSession earlier = source.OpenTbcWindow(PreviewHlsWindowPlan.Create(timeline, 0, 0.0, 20_000_000.0));

            Assert.Same(startupFilters, later.Filters);
            Assert.NotSame(startupFilters, earlier.Filters);
            Assert.Equal(1, input.Reads);
            Assert.Equal(OriginalIre0, later.VideoOutput.Ire0);
            Assert.Equal(OriginalIre0, earlier.VideoOutput.Ire0);
            Assert.Equal(OriginalIre0, later.Parameters.RfParams.GetProperty("ire0").GetDouble());
            Assert.Equal(later.VhsParamsFileDiagnostics, earlier.VhsParamsFileDiagnostics);
        }
        finally
        {
            Console.SetIn(previous);
        }
    }

    [Fact]
    public void FailedWindowDoesNotReturnStartupFiltersToTheSource()
    {
        string path = Path.Combine(_directory.FullName, "params.json");
        File.WriteAllText(path, ParamsJson);
        using PreviewWindowSource source = OpenPreview(
            path, 40_000_000, out PreviewTimeline timeline, out DecodeFilterSet startupFilters);
        File.Delete(InputPath);

        // Generate binds a session before opening the raw input stream.
        Assert.Throws<FileNotFoundException>(() => source.Generate(0, TestContext.Current.CancellationToken));

        File.WriteAllBytes(InputPath, [0, 0]);
        using DecodeSession retry = source.OpenTbcWindow(
            PreviewHlsWindowPlan.Create(timeline, 0, 0.0, 20_000_000.0));
        Assert.NotSame(startupFilters, retry.Filters);
        Assert.NotSame(startupFilters.Video, retry.Filters.Video);
        Assert.Equal(startupFilters.Video, retry.Filters.Video);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private string InputPath => Path.Combine(_directory.FullName, "input.s16");

    private PreviewWindowSource OpenPreview(
        string parametersPath, int sourceRate, out PreviewTimeline timeline, out DecodeFilterSet startupFilters)
    {
        string frequency = sourceRate == 20_000_000 ? "20" : "40";
        string input = InputPath;
        File.WriteAllBytes(input, [0, 0]);
        ParsedCommand command = new CommandLineParser().Parse(CliSpecs.Vhs,
            ["--preview-server", "--pal", "--frequency", frequency, "--dsp-backend", "exact", "--threads", "1",
                "--params_file", parametersPath, input]);
        PreviewDecodeSourcePlan plan = PreviewDecodeCommandFactory.PlanSource(new FileDecodeRequest(command));
        using DecodeSession initial = DecodeSessionFactory.OpenPreviewSource(plan.Template, out DecodeSessionSourceSettings settings);
        startupFilters = initial.Filters;
        double fps = settings.Tbc.FramesPerSecond;
        timeline = new PreviewTimeline(6.0, fps, requestedSegmentSeconds: 1.0, segmentsPerWindow: 2);
        (int width, int height) = PreviewFileDecoder.Dimensions(initial, PreviewRegion.ActiveVideo);
        var media = new PreviewMediaInfo("VHS", initial.System, fps * 2.0, timeline.DurationSeconds,
            width, height, 23, Interlaced: false, "exact", "test");
        return new PreviewWindowSource(settings, new PreviewServerOptions(), 0.0, plan.SourceSampleRateHz,
            initial.DecodeSampleRateHz, timeline, media, PreviewEncoderBackend.Libx264, cudaSession: null, startupFilters);
    }

    private static Task<WindowState> InspectWindowAsync(PreviewWindowSource source, PreviewHlsWindowPlan plan)
        => Task.Run(() =>
        {
            using DecodeSession session = source.OpenTbcWindow(plan);
            return new WindowState(session.RunBounds, session.VideoOutput.Ire0,
                session.ExecutionOptions.DspBackend, session.ExecutionOptions.UpstreamBehaviorProfile,
                session.TbcFieldDecoder, session.StreamDecoder, session.Filters);
        }, TestContext.Current.CancellationToken);

    private sealed record WindowState(
        DecodeRunBounds Bounds, double Ire0, DspBackend Backend, UpstreamBehaviorProfile Profile,
        TbcFieldDecodePipeline Decoder, RfBlockStreamDecoder Stream, DecodeFilterSet Filters);

    private sealed class CountingTextReader(string text) : StringReader(text)
    {
        internal int Reads { get; private set; }

        public override string ReadToEnd()
        {
            Reads++;
            return base.ReadToEnd();
        }
    }
}
