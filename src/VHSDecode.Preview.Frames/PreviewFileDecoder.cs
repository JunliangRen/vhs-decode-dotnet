using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Preview;

public enum PreviewDecodeMode { Tbc, Realtime }

public sealed record PreviewFileOptions(
    string Path,
    PreviewSourceFormat SourceFormat,
    PreviewVideoStandard Standard,
    double InputSampleRateHz = 40_000_000,
    TimeSpan Start = default,
    int FrameCount = 1,
    DspBackend Backend = DspBackend.Automatic)
{
    public PreviewRegion Region { get; init; } = PreviewRegion.ActiveVideo;
    public int? DecodeThreads { get; init; }
}

public sealed record PreviewFieldOptions(
    string Path,
    PreviewSourceFormat SourceFormat,
    PreviewVideoStandard Standard,
    double InputSampleRateHz = 40_000_000,
    TimeSpan Start = default,
    int FieldCount = 1,
    DspBackend Backend = DspBackend.Automatic,
    bool IncludeTbcSamples = false)
{
    /// <summary>Selects the field decoding pipeline.</summary>
    public PreviewDecodeMode DecodeMode { get; init; } = PreviewDecodeMode.Tbc;

    /// <summary>Enable baseline restoration for AC-coupled DdD composite input.</summary>
    public bool Cvbs50Ohms { get; init; }

    public bool IncludeSignalScopes { get; init; }

    /// <summary>Selects the NTSC Betamax video carrier profile in Realtime mode.</summary>
    public BetamaxVideoProfile BetamaxProfile { get; init; }

    /// <summary>Selects the BGRA region. Requested TBC planes always cover the full raster.</summary>
    public PreviewRegion Region { get; init; } = PreviewRegion.FullRaster;

    /// <summary>Decoder worker count. Null selects one thread for Realtime or automatic for TBC.</summary>
    public int? DecodeThreads { get; init; }
}

/// <summary>Decodes video-only preview frames and fields from a seekable RF file.</summary>
public static class PreviewFileDecoder
{
    internal const double PrerollSeconds = 0.12;

    public static int Decode(PreviewFileOptions options, Action<PreviewFrame> frameSink,
        CancellationToken cancellationToken = default)
        => DecodeFrames(options, frameSink, cancellationToken);

    /// <summary>Calls the sink synchronously with owned woven frames, without end-of-file padding.</summary>
    public static int DecodeFrames(PreviewFileOptions options, Action<PreviewFrame> frameSink,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(frameSink);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.FrameCount);
        if (options.DecodeThreads is int threads)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(threads, nameof(options.DecodeThreads));
        if (!Enum.IsDefined(options.Region))
            throw new ArgumentOutOfRangeException(nameof(options.Region));

        PreviewTbcFilePlan plan = PreviewTbcFilePlan.Create(options, cancellationToken);
        int count = 0;
        DecodeWindow(plan, (session, timing) =>
        {
            var (fps, rate, target) = timing;
            bool full = options.Region == PreviewRegion.FullRaster;
            (int width, int height) = Dimensions(session, options.Region);
            var weaver = new PreviewFrameWeaver(session, width, height, full);
            long halfFrame = Math.Max(1L, checked((long)Math.Round(rate / (fps * 2), MidpointRounding.AwayFromZero)));
            PreviewRectangle active = full ? WeaveRectangle(ActiveFieldRectangle(session))
                : new PreviewRectangle(0, 0, width, height);
            PreviewRectangle raster = full
                ? new(0, 0, session.TbcFrameSpec.OutputLineLength, session.TbcFrameSpec.OutputLineCount * 2)
                : active;
            return (field, order) =>
            {
                byte[]? pixels = weaver.AddField(field, order.IsFirstField, out long start);
                long midpoint = start + halfFrame;
                if (pixels is null || midpoint < target)
                    return false;

                frameSink(new PreviewFrame(pixels, width, height, TimeSpan.FromSeconds(midpoint / rate),
                    fps, active, raster));
                return ++count == options.FrameCount;
            };
        }, cancellationToken);
        return count;
    }

    /// <summary>Calls the sink synchronously with owned fields. Decoder-inserted duplicate fields are omitted.</summary>
    public static int DecodeFields(PreviewFieldOptions options, Action<PreviewField> fieldSink,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(fieldSink);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.FieldCount);
        if (!Enum.IsDefined(options.Region))
            throw new ArgumentOutOfRangeException(nameof(options.Region));
        if (options.DecodeThreads is int threads)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(threads, nameof(options.DecodeThreads));

        if (!Enum.IsDefined(options.DecodeMode))
            throw new ArgumentOutOfRangeException(nameof(options.DecodeMode));
        if (options.DecodeMode == PreviewDecodeMode.Realtime)
            return RealtimePreviewFileDecoder.Decode(options, fieldSink, cancellationToken);
        if (options.IncludeSignalScopes)
            throw new NotSupportedException("Signal scopes require Realtime mode.");
        if (options.Cvbs50Ohms || options.SourceFormat == PreviewSourceFormat.Cvbs)
            throw new NotSupportedException("CVBS field preview requires Realtime mode.");
        if (options.BetamaxProfile != BetamaxVideoProfile.Standard)
            throw new NotSupportedException("The Betamax video profile option requires Realtime mode.");

        int frames = options.FieldCount / 2 + options.FieldCount % 2;
        var input = new PreviewFileOptions(options.Path, options.SourceFormat, options.Standard,
            options.InputSampleRateHz, options.Start, frames, options.Backend)
        {
            DecodeThreads = options.DecodeThreads
        };
        PreviewTbcFilePlan plan = PreviewTbcFilePlan.Create(input, cancellationToken);
        int count = 0;
        DecodeWindow(plan, (session, timing) =>
        {
            var (fps, rate, target) = timing;
            TbcFrameSpec spec = session.TbcFrameSpec;
            var raster = new PreviewRectangle(0, 0, spec.OutputLineLength, spec.OutputLineCount);
            PreviewRectangle active = ActiveFieldRectangle(session);
            bool crop = options.Region == PreviewRegion.ActiveVideo;
            PreviewRectangle output = crop ? new(0, 0, active.Width, active.Height) : raster;
            var renderer = new PreviewFieldRenderer(session, raster.Width, raster.Height * 2,
                fullRaster: true, nativeChroma: true);
            return (field, order) =>
            {
                if (order.IsDuplicateField || field.StartSample < target)
                    return false;

                var converter = field.OutputConverter ?? session.VideoOutput;
                double zeroIre = converter.OutputZero - converter.VSyncIre * converter.OutputScale;
                fieldSink(new PreviewField(renderer.RenderFieldBgra(field, order.IsFirstField,
                        crop ? active : raster),
                    output, crop ? output : active, order.IsFirstField, TimeSpan.FromSeconds(field.StartSample / rate),
                    fps * 2, options.IncludeTbcSamples ? field.Samples.AsSpan(0, spec.FieldSampleCount).ToArray() : default,
                    options.IncludeTbcSamples && field.ChromaSamples is { } chroma
                        ? chroma.AsSpan(0, spec.FieldSampleCount).ToArray() : default,
                    spec.OutputSampleRateHz, zeroIre, converter.OutputScale, raster));
                return ++count == options.FieldCount;
            };
        }, cancellationToken);
        return count;
    }

    private static void DecodeWindow(
        PreviewTbcFilePlan plan,
        Func<DecodeSession, PreviewTbcFileTiming, Func<TbcDecodedField, TbcFieldOrderDecision, bool>> createConsumer,
        CancellationToken cancellationToken)
    {
        using DecodeSession session = DecodeSessionFactory.CreateForPreview(plan.Window, pinnedApproxProviderSelection: null);
        using var input = new FileStream(session.InputFile, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var consume = createConsumer(session, plan.ResolveTiming(session));
        bool stop = false;
        var engine = new TbcFieldSequenceDecodeEngine(cancellationToken: cancellationToken);
        _ = engine.DecodeToSink(session, input, writes =>
        {
            foreach ((TbcDecodedField field, TbcFieldOrderDecision order) in writes)
            {
                if (stop)
                    break;
                cancellationToken.ThrowIfCancellationRequested();
                stop = consume(field, order);
            }
        }, () => stop, plan.MaximumFields);
    }

    internal static (int Width, int Height) Dimensions(string system)
        => (FormatCatalog.NormalizeSystem(system).StartsWith("NTSC", StringComparison.Ordinal)
            || FormatCatalog.ParentSystem(system) == "NTSC")
            ? (640, 480)
            : (768, 576);

    internal static (int Width, int Height) Dimensions(DecodeSession session, PreviewRegion region)
    {
        if (region == PreviewRegion.ActiveVideo)
            return Dimensions(session.System);
        TbcFrameSpec spec = session.TbcFrameSpec;
        // Keep every source sample. Interlaced 4:2:0 needs even field height and width.
        return ((spec.OutputLineLength + 1) & ~1, ((spec.OutputLineCount + 1) & ~1) * 2);
    }

    internal static PreviewRectangle ActiveFieldRectangle(DecodeSession session)
    {
        TbcFrameSpec spec = session.TbcFrameSpec;
        int x = Math.Clamp(spec.ActiveVideoStart ?? 0, 0, spec.OutputLineLength - 1);
        int end = Math.Clamp(spec.ActiveVideoEnd ?? spec.OutputLineLength, x + 1, spec.OutputLineLength);
        int height = Dimensions(session.System).Height / 2;
        int y = Math.Min(height == 240 ? 20 : 22, spec.OutputLineCount - 1);
        return new PreviewRectangle(x, y, end - x, Math.Min(height, spec.OutputLineCount - y));
    }

    private static PreviewRectangle WeaveRectangle(PreviewRectangle value)
        => value with { Y = value.Y * 2, Height = value.Height * 2 };
}
