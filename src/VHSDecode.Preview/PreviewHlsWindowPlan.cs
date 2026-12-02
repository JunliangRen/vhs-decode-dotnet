namespace VHSDecode.Preview;

internal readonly record struct PreviewHlsWindowPlan(
    double DecodeStartSeconds,
    long TargetSample,
    int OutputFrameCount,
    int RequestedDecodeFrames,
    int MaximumFields)
{
    internal static PreviewHlsWindowPlan Create(
        PreviewTimeline timeline,
        int windowIndex,
        double baseStartSeconds,
        double decodeSampleRateHz)
    {
        double targetSeconds = baseStartSeconds + timeline.WindowStartSeconds(windowIndex);
        double decodeStartSeconds = Math.Max(
            baseStartSeconds, targetSeconds - PreviewFileDecoder.PrerollSeconds);
        long targetSample = checked((long)Math.Round(
            targetSeconds * decodeSampleRateHz, MidpointRounding.AwayFromZero));
        int outputFrames = timeline.FrameCountInWindow(windowIndex);
        int prerollFields = checked((int)Math.Ceiling(
            (targetSeconds - decodeStartSeconds) * timeline.FramesPerSecond * 2.0));
        int prerollFrames = (prerollFields + 1) / 2;
        return new PreviewHlsWindowPlan(
            decodeStartSeconds, targetSample, outputFrames,
            outputFrames + prerollFrames + 8, checked((outputFrames * 2) + prerollFields + 8));
    }
}
