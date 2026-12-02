using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal readonly record struct TbcFieldRenderGeometry(
    LineLocationResult LineLocations,
    IReadOnlyList<double> RenderLocations,
    SyncTiming Timing,
    bool? IsFirstField,
    int FirstLine,
    int FieldNumber,
    VideoOutputConverter? Converter,
    int? TrackPhase);

internal readonly record struct TbcFieldPayloadResult(
    TbcRenderedField Video,
    VhsChromaFieldResult? Chroma,
    TbcDropoutMap? Dropouts,
    bool OverlappedLaserDiscDropouts = false,
    double? BlackToWhiteRfRatio = null);

internal sealed class TbcFieldPayloadRenderer(
    TbcFieldRenderer renderer,
    LaserDiscFieldLevels laserDiscFieldLevels,
    VideoOutputConverter videoOutput,
    bool useFloat32Video,
    Func<RfDecodedSpan, LineLocationResult, SyncTiming, bool?, VideoOutputConverter, TbcDropoutMap?> detectDropouts)
{
    private readonly ExactLengthDoubleWorkspaceCache _videoWorkspace = new(1);

    // The caller keeps the plan alive until this synchronous render returns.
    internal TbcFieldPayloadResult Render(
        RfDecodedSpan span,
        TbcFieldRenderGeometry geometry,
        TbcLineResampler.ResamplingPlan? plan,
        ushort[]? outputLuma,
        bool deferCvbsRender,
        bool overlapLaserDiscDropouts,
        Func<VhsChromaFieldResult?>? decodeChroma,
        Func<TbcDropoutMap?>? detectTapeDropouts)
    {
        Task<VhsChromaFieldResult?>? chromaTask = null;
        Task<TbcDropoutMap?>? dropoutTask = null;
        try
        {
            if (overlapLaserDiscDropouts)
            {
                return RenderLaserDiscWithDropouts(span, geometry);
            }

            chromaTask = decodeChroma is not null ? Task.Run(decodeChroma) : null;
            dropoutTask = detectTapeDropouts is not null ? Task.Run(detectTapeDropouts) : null;
            TbcRenderedField video = deferCvbsRender
                ? new TbcRenderedField([])
                : RenderVideo(span, geometry, plan, outputLuma);
            VhsChromaFieldResult? chroma = chromaTask is null ? null : TbcFieldWorkerCompletion.Await(chromaTask);
            TbcDropoutMap? dropouts = dropoutTask is null ? null : TbcFieldWorkerCompletion.Await(dropoutTask);
            return new TbcFieldPayloadResult(video, chroma, dropouts);
        }
        catch
        {
            TbcFieldWorkerCompletion.Drain(chromaTask);
            TbcFieldWorkerCompletion.Drain(dropoutTask);
            throw;
        }
    }

    private TbcRenderedField RenderVideo(
        RfDecodedSpan span,
        TbcFieldRenderGeometry geometry,
        TbcLineResampler.ResamplingPlan? plan,
        ushort[]? outputLuma)
    {
        if (plan is null)
        {
            return renderer.RenderFieldPayload(
                span.Video, geometry.RenderLocations, firstLine: geometry.FirstLine,
                fieldNumber: geometry.FieldNumber, converterOverride: geometry.Converter,
                trackPhaseOverride: geometry.TrackPhase);
        }

        double[]? workspace = renderer.CanConvertPreparedFieldDirectly()
            ? null
            : _videoWorkspace.Get(plan.DestinationLength);
        return useFloat32Video
            ? renderer.RenderPreparedFieldPayload(
                span.RequireFloat32Video(), plan, geometry.FieldNumber, geometry.Converter,
                geometry.TrackPhase, workspace, outputLuma)
            : renderer.RenderPreparedFieldPayload(
                span.Video, plan, geometry.FieldNumber, geometry.Converter,
                geometry.TrackPhase, workspace, outputLuma);
    }

    private TbcFieldPayloadResult RenderLaserDiscWithDropouts(RfDecodedSpan span, TbcFieldRenderGeometry geometry)
    {
        VideoOutputConverter converter = geometry.Converter ?? videoOutput;
        TbcDropoutMap? DetectCurrentDropouts()
            => detectDropouts(span, geometry.LineLocations, geometry.Timing, geometry.IsFirstField, converter);

        Task<TbcDropoutMap?>? dropoutTask = null;
        try
        {
            dropoutTask = Task.Run(DetectCurrentDropouts);
        }
        catch (TaskSchedulerException)
        {
            // A dispatch failure leaves dropout detection at its original serial point.
        }

        try
        {
            TbcRenderedField video = dropoutTask is { IsCompleted: false }
                ? renderer.RenderDirectLaserDiscFieldWithWorkerLimit(
                    span.Video, geometry.RenderLocations, geometry.FirstLine, geometry.Converter, maxWorkerThreads: 3)
                : RenderVideo(span, geometry, plan: null, outputLuma: null);
            double? ratio = laserDiscFieldLevels.ComputeBlackToWhiteRfRatio(
                span.Input, video.Samples, geometry.LineLocations.Locations, geometry.IsFirstField == true, converter);
            TbcDropoutMap? dropouts = dropoutTask is null
                ? DetectCurrentDropouts()
                : TbcFieldWorkerCompletion.Await(dropoutTask);
            return new TbcFieldPayloadResult(video, null, dropouts, OverlappedLaserDiscDropouts: true, BlackToWhiteRfRatio: ratio);
        }
        catch
        {
            TbcFieldWorkerCompletion.Drain(dropoutTask);
            throw;
        }
    }
}
