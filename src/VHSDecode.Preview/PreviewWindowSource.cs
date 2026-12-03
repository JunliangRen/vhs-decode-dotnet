using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;

namespace VHSDecode.Preview;

internal sealed class PreviewWindowSource(
    DecodeSessionSourceSettings sourceSettings,
    PreviewServerOptions options,
    double baseStartSeconds,
    double sourceSampleRateHz,
    double decodeSampleRateHz,
    PreviewTimeline timeline,
    PreviewMediaInfo mediaInfo,
    PreviewEncoderBackend encoderBackend,
    CudaFastPreviewDecodeSession? cudaSession,
    DecodeFilterSet? startupFilters) : IDisposable
{
    private DecodeFilterSet? _firstWindowFilters = startupFilters;

    internal bool CudaFastEnabled => cudaSession is not null;

    internal PreviewSegmentWindow Generate(
        int windowIndex,
        CancellationToken cancellationToken)
    {
        if (cudaSession is not null)
        {
            return GenerateCudaWindow(windowIndex, cancellationToken);
        }

        PreviewHlsWindowPlan plan = PreviewHlsWindowPlan.Create(
            timeline, windowIndex, baseStartSeconds, decodeSampleRateHz);
        using DecodeSession session = OpenTbcWindow(plan);
        using FileStream input = new(
            session.InputFile,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        PreviewRectangle? activeField = options.Region == PreviewRegion.FullRaster
            ? PreviewFileDecoder.ActiveFieldRectangle(session) : null;
        var encoder = new FfmpegHlsWindowEncoder(
            options.FfmpegPath,
            mediaInfo.Width,
            mediaInfo.Height,
            mediaInfo.Crf,
            mediaInfo.System,
            timeline,
            encoderBackend,
            activeField is { } active ? $"{8 * active.Height}/{3 * active.Width}" : null);
        return encoder.Encode(
            windowIndex,
            rawVideo =>
            {
                var assembler = new PreviewFrameAssembler(
                    session,
                    rawVideo,
                    mediaInfo.Width,
                    mediaInfo.Height,
                    plan.TargetSample,
                    plan.OutputFrameCount, options.Region == PreviewRegion.FullRaster);
                var engine = new TbcFieldSequenceDecodeEngine(cancellationToken: cancellationToken);
                _ = engine.DecodeToSink(
                    session,
                    input,
                    assembler.Accept,
                    () => assembler.SampledFrameCount >= plan.OutputFrameCount,
                    plan.MaximumFields);
                assembler.Complete();
            },
            cancellationToken);
    }

    internal DecodeSession OpenTbcWindow(PreviewHlsWindowPlan plan)
    {
        FileDecodeWindow window = FileDecodeWindow.FromSeconds(
            plan.DecodeStartSeconds, sourceSampleRateHz, plan.RequestedDecodeFrames);
        DecodeFilterSet? filters = Interlocked.Exchange(ref _firstWindowFilters, null);
        return DecodeSessionFactory.CreateForPreviewWindow(sourceSettings, window, filters);
    }

    private PreviewSegmentWindow GenerateCudaWindow(
        int windowIndex,
        CancellationToken cancellationToken)
    {
        CudaFastPreviewDecodeSession source = cudaSession
            ?? throw new InvalidOperationException("CUDA preview session was not initialized.");
        double targetSeconds = baseStartSeconds + timeline.WindowStartSeconds(windowIndex);
        long targetSourceSample = checked((long)Math.Round(
            targetSeconds * sourceSampleRateHz,
            MidpointRounding.AwayFromZero));
        int outputFrameCount = checked(timeline.FrameCountInWindow(windowIndex) * 2);
        var muxer = new FfmpegH264HlsWindowMuxer(options.FfmpegPath, timeline);
        return muxer.Mux(
            windowIndex,
            h264 => source.DecodeWindow(
                targetSourceSample,
                outputFrameCount,
                h264,
                cancellationToken),
            cancellationToken);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _firstWindowFilters, null);
        cudaSession?.Dispose();
    }
}
