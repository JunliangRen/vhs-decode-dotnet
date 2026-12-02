using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;

namespace VHSDecode.Preview;

internal readonly record struct PreviewRealtimeFilePlan(
    string Path,
    RealtimePreviewOptions Options,
    bool UsesContainer,
    long StartSourceSample,
    long TargetSourceSample)
{
    internal static PreviewRealtimeFilePlan Create(PreviewFieldOptions options, CancellationToken cancellationToken)
    {
        if (options.InputSampleRateHz is not (20_000_000 or 40_000_000))
            throw new NotSupportedException("Realtime video requires 20 or 40 MSPS input.");
        if (options.IncludeTbcSamples)
            throw new NotSupportedException("Realtime preview does not produce 16-bit TBC planes.");
        if (options.Backend is not (DspBackend.Automatic or DspBackend.Exact))
            throw new NotSupportedException("The Backend option applies only to TBC preview.");

        var streamOptions = new RealtimePreviewOptions(options.SourceFormat, options.Standard, (int)options.InputSampleRateHz)
        {
            Region = options.Region,
            IncludeSignalScopes = options.IncludeSignalScopes,
            Cvbs50Ohms = options.Cvbs50Ohms,
            BetamaxProfile = options.BetamaxProfile,
            DecodeThreads = options.DecodeThreads ?? 1
        };
        RealtimePreviewSession.Validate(streamOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Path);
        ArgumentOutOfRangeException.ThrowIfNegative(options.Start.Ticks);
        cancellationToken.ThrowIfCancellationRequested();

        string path = System.IO.Path.GetFullPath(options.Path);
        bool useContainer = RealtimeRfFileReader.UsesContainer(path);

        long target = checked((long)Math.Round(options.Start.TotalSeconds * streamOptions.InputSampleRateHz));
        long position = Math.Max(0, target - (long)(PreviewFileDecoder.PrerollSeconds * streamOptions.InputSampleRateHz));
        return new PreviewRealtimeFilePlan(path, streamOptions, useContainer, position, target);
    }
}
