using VHSDecode.Core.Rf;

namespace VHSDecode.Preview;

internal static class RealtimePreviewFileDecoder
{
    internal static int Decode(PreviewFieldOptions options, Action<PreviewField> sink,
        CancellationToken cancellationToken)
    {
        PreviewRealtimeFilePlan plan = PreviewRealtimeFilePlan.Create(options, cancellationToken);
        long position = plan.StartSourceSample;
        using var input = new RealtimeRfFileReader(plan.Path, position, plan.UsesContainer);

        int count = 0;
        using var session = new RealtimePreviewSession(plan.Options, fieldSink: field =>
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

            session.ProcessCore(samples.AsSpan(0, readSamples), position, cancellationToken,
                plan.TargetSourceSample, options.FieldCount - count);
            position = checked(position + readSamples);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return count;
    }
}
