using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

// Format-specific options keep the CLI's defaults and provenance. A preview window
// is expressed separately in original RF samples, even when the decoder runs at half rate.
internal sealed record FileDecodeRequest(ParsedCommand Options)
{
    internal FileDecodeWindow? Window { get; private init; }

    internal DspBackend Backend => DspBackendParser.Parse(Options.Get<string>("dsp_backend"));

    internal DspBackend ResolveBackend(
        Func<bool>? ippProbe = null,
        Func<bool>? vdspProbe = null,
        Func<bool>? armPlProbe = null)
        => ResolveBackendSelection(ippProbe, vdspProbe, armPlProbe).Backend;

    internal DspBackendSelection ResolveBackendSelection(
        Func<bool>? ippProbe = null,
        Func<bool>? vdspProbe = null,
        Func<bool>? armPlProbe = null)
        => Options.GetSource("dsp_backend") == ParsedOptionSource.Default
            ? DspBackendSupport.ResolveAutomaticCpuBackend(Options.Spec.Name, ippProbe, vdspProbe, armPlProbe)
            : new(Backend, DspBackendSelectionReason.Explicit);

    internal double PreviewSourceRateMHz
    {
        get
        {
            if (Options.Spec.Name == "vhs" && Options.Get<bool>("cxadc"))
                return FrequencyParser.CxAdcMHz;
            return Options.Values.TryGetValue("inputfreq", out object? value) && value is double rate && rate > 0
                ? rate : FrequencyParser.DddMHz;
        }
    }

    internal static FileDecodeRequest ForPreviewFile(
        DecodeCommandSpec spec, string inputFile, bool pal, double inputSampleRateHz,
        DspBackend backend, int? threads)
    {
        var (values, sources) = spec.CreateDefaults();
        void Set(string name, object value, ParsedOptionSource source)
        {
            values[name] = value;
            sources[name] = source;
        }

        Set("preview_server", true, ParsedOptionSource.Flag);
        Set(pal ? "pal" : "ntsc", true, ParsedOptionSource.Flag);
        // The file API historically supplied a numeric MHz option to the CLI.
        double frequencyMHz = inputSampleRateHz / 1_000_000.0;
        Set("inputfreq", FrequencyParser.ToMHz(frequencyMHz, 1_000_000.0), ParsedOptionSource.ExplicitValue);
        if (backend != DspBackend.Automatic)
        {
            Set("dsp_backend", DspBackendParser.ToCommandLineValue(backend), ParsedOptionSource.ExplicitValue);
        }
        if (threads is int workers)
        {
            Set("threads", workers, ParsedOptionSource.ExplicitValue);
        }

        return new FileDecodeRequest(new ParsedCommand(spec, values, [inputFile], optionSources: sources));
    }

    internal FileDecodeRequest ForWindow(double startSeconds, double sourceSampleRateHz, int requestedFrames)
        => this with { Window = FileDecodeWindow.FromSeconds(startSeconds, sourceSampleRateHz, requestedFrames) };
}

// A window is a range in the original RF source, independent of decoder clock or backend.
internal readonly record struct FileDecodeWindow(long StartSourceSample, int FrameCount)
{
    internal static FileDecodeWindow FromSeconds(double startSeconds, double sourceSampleRateHz, int requestedFrames)
    {
        if (!double.IsFinite(startSeconds) || startSeconds < 0.0)
            throw new ArgumentOutOfRangeException(nameof(startSeconds));
        if (!double.IsFinite(sourceSampleRateHz) || sourceSampleRateHz <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(sourceSampleRateHz));
        if (requestedFrames <= 0)
            throw new ArgumentOutOfRangeException(nameof(requestedFrames));

        long start = checked((long)Math.Round(startSeconds * sourceSampleRateHz, MidpointRounding.AwayFromZero));
        return new FileDecodeWindow(start, requestedFrames);
    }
}
