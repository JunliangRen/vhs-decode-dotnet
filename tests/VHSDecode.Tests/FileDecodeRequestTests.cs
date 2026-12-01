using System.Globalization;
using System.Numerics;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class FileDecodeRequestTests
{
    [Theory]
    [InlineData(true, null, DspBackend.Exact)]
    [InlineData(true, 5, DspBackend.Exact)]
    [InlineData(false, null, DspBackend.IppFast)]
    [InlineData(false, 4, DspBackend.IppFast)]
    [InlineData(true, null, DspBackend.Automatic)]
    [InlineData(false, null, DspBackend.Automatic)]
    public void FilePreviewMatchesParsedValuesAndOptionSources(bool vhs, int? threads, DspBackend backend)
    {
        DecodeCommandSpec spec = vhs ? CliSpecs.Vhs : CliSpecs.LaserDisc;
        string path = Path.GetFullPath("--capture with spaces.s16");
        var arguments = new List<string>
        {
            "--preview-server", vhs ? "--pal" : "--ntsc", "--frequency", "40"
        };
        if (backend != DspBackend.Automatic)
            arguments.AddRange(["--dsp-backend", DspBackendParser.ToCommandLineValue(backend)]);
        if (threads is int count)
        {
            arguments.Add("--threads");
            arguments.Add(count.ToString(CultureInfo.InvariantCulture));
        }
        arguments.Add("--");
        arguments.Add(path);
        ParsedCommand cli = new CommandLineParser().Parse(spec, arguments);

        ParsedCommand file = FileDecodeRequest.ForPreviewFile(spec, path, vhs, 40_000_000, backend, threads).Options;

        Assert.Equal(cli.Positionals, file.Positionals);
        Assert.Equal(cli.ProgramName, file.ProgramName);
        Assert.Equal(cli.Values.Count, file.Values.Count);
        foreach (var (key, value) in cli.Values)
        {
            Assert.Equal(value, file.Values[key]);
            Assert.Equal(cli.GetSource(key), file.GetSource(key));
        }
    }

    [Fact]
    public void OmittedFilePreviewBackendIsAutomaticAndExplicitExactIsPreserved()
    {
        var frames = new PreviewFileOptions("capture.s16", PreviewSourceFormat.Vhs, PreviewVideoStandard.Pal);
        var fields = new PreviewFieldOptions("capture.s16", PreviewSourceFormat.Vhs, PreviewVideoStandard.Pal,
            Backend: DspBackend.Exact);

        DspBackend frameBackend = frames.Backend;
        DspBackend fieldBackend = fields.Backend;
        Assert.Equal(DspBackend.Automatic, frameBackend);
        Assert.Equal(DspBackend.Exact, fieldBackend);
    }

    [Theory]
    [InlineData(40_000_000, 6, 12)]
    [InlineData(20_000_000, 13, 13)]
    public void FileWindowRoundsOriginalSamplesBeforeConvertingToTheDecodeRate(
        int sourceRate, long expectedDecodeSample, long mappedSourceSample)
    {
        string path = Path.GetFullPath("window.s16");
        var file = FileDecodeRequest.ForPreviewFile(CliSpecs.Vhs, path, true, sourceRate, DspBackend.Exact, 2);
        var template = PreviewDecodeCommandFactory.CreateFastTemplate(file);
        var window = template.ForWindow(12.5 / sourceRate, sourceRate, 3);

        Assert.Null(template.Window);
        Assert.Equal(13L, window.Window?.StartSourceSample);
        Assert.Equal(3, window.Window?.FrameCount);
        using DecodeSession session = DecodeSessionFactory.Create(window);
        Assert.Equal(expectedDecodeSample, session.RunBounds.StartSample);
        Assert.Equal(mappedSourceSample, session.ToSourceSampleLocation(session.RunBounds.StartSample));
        Assert.Equal(new BigInteger(6), session.RunBounds.RequestedFieldCount);
    }

    [Fact]
    public void FilePreviewRejectsAnInvalidSampleRateBeforeOpeningInput()
    {
        var options = new PreviewFieldOptions("missing.s16", PreviewSourceFormat.Vhs, PreviewVideoStandard.Pal,
            InputSampleRateHz: double.NaN);
        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            PreviewFileDecoder.DecodeFields(options, _ => { }, TestContext.Current.CancellationToken));
        Assert.Equal(nameof(options.InputSampleRateHz), error.ParamName);
    }

    [Fact]
    public void LaserDiscProgramFrameSeekIsRejectedForAPreviewTimeline()
    {
        ParsedCommand cli = new CommandLineParser().Parse(CliSpecs.LaserDisc,
            ["--preview-server", "--dsp-backend", "exact", "--seek", "0", "missing.s16"]);
        var error = Assert.Throws<ArgumentException>(() => PreviewDecodeCommandFactory.CreateFastTemplate(new FileDecodeRequest(cli)));
        Assert.Contains("--seek addresses LaserDisc program frame numbers", error.Message, StringComparison.Ordinal);
    }
}
