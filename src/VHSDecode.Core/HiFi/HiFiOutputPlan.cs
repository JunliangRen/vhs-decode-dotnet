namespace VHSDecode.Core.HiFi;

internal readonly record struct HiFiOutputTrack(string Path, int Channels);

internal sealed record HiFiOutputPlan(
    HiFiOutputTrack Primary,
    HiFiOutputTrack? Secondary,
    int SampleRate,
    bool Normalize)
{
    internal bool IsDualMono => Secondary.HasValue;

    internal static HiFiOutputPlan Create(HiFiDecodeOptions options)
    {
        if (options.AudioMode is HiFiConstants.AudioModeDualMono or HiFiConstants.AudioModeDualMonoMidSide)
        {
            return new HiFiOutputPlan(
                new HiFiOutputTrack(GetDualMonoFilename(options.OutputFile, "channel_1"), 1),
                new HiFiOutputTrack(GetDualMonoFilename(options.OutputFile, "channel_2"), 1),
                options.AudioRateHz,
                options.Normalize);
        }

        return new HiFiOutputPlan(new HiFiOutputTrack(options.OutputFile, 2), null,
            options.AudioRateHz, options.Normalize);
    }

    internal static string GetDualMonoFilename(string path, string channelSuffix)
    {
        string extension = Path.GetExtension(path);
        string root = extension.Length == 0 ? path : path[..^extension.Length];
        return $"{root}_{channelSuffix}{extension}";
    }
}
