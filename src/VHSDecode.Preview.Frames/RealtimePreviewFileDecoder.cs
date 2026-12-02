using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;

namespace VHSDecode.Preview;

internal static class RealtimePreviewFileDecoder
{
    internal static int Decode(PreviewFieldOptions options, Action<PreviewField> sink,
        CancellationToken cancellationToken)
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

        string path = Path.GetFullPath(options.Path);
        bool useContainer = RealtimeRfFileReader.UsesContainer(path);

        long target = checked((long)Math.Round(options.Start.TotalSeconds * streamOptions.InputSampleRateHz));
        long position = Math.Max(0, target - (long)(PreviewFileDecoder.PrerollSeconds * streamOptions.InputSampleRateHz));
        using var input = new RealtimeRfFileReader(path, position, useContainer);

        int count = 0;
        using var session = new RealtimePreviewSession(streamOptions, fieldSink: field =>
        {
            sink(field);
            count++;
        });
        var samples = new short[RealtimePreviewSession.BlockSamples];
        while (count < options.FieldCount)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int readSamples = input.Read(position, samples);
            if (readSamples == 0)
                break;

            session.ProcessCore(samples.AsSpan(0, readSamples), position, cancellationToken, target, options.FieldCount - count);
            position = checked(position + readSamples);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return count;
    }
}
