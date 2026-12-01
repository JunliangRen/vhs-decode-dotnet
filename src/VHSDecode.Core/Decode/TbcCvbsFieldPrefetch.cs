using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed class TbcCvbsFieldPrefetch : IDisposable
{
    private Task<TbcDecodedField?>? Current { get; set; }

    internal Task<TbcDecodedField?>? Take()
    {
        Task<TbcDecodedField?>? task = Current;
        Current = null;
        return task;
    }

    public void Dispose() => TbcFieldWorkerCompletion.Drain(Take());

    internal void Start(
        TbcSequenceFieldReader readField,
        CancellationToken cancellationToken,
        DecodeSession session,
        Stream input,
        long begin,
        int readLength,
        int fieldNumber,
        int writtenFieldCount)
    {
        if (Current is not null)
        {
            throw new InvalidOperationException("A CVBS field prefetch is already in progress.");
        }

        Current = Task.Factory.StartNew(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                TbcDecodedField? field = readField(
                    session,
                    input,
                    begin,
                    readLength,
                    fieldNumber,
                    writtenFieldCount);
                cancellationToken.ThrowIfCancellationRequested();
                return field;
            },
            cancellationToken,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default);
    }

    internal static TbcDecodedField FinalizeRender(
        DecodeSession session,
        TbcDecodedField field,
        VideoOutputConverter? converter)
    {
        TbcDeferredRenderSource? source = field.DeferredRenderSource;
        if (source is null)
        {
            return field;
        }

        VideoOutputConverter? activeConverter = converter ?? field.OutputConverter;
        TbcRenderedField rendered = session.TbcRenderer.RenderFieldPayload(
            source.VideoHz,
            source.LineLocations,
            firstLine: source.FirstLine,
            fieldNumber: source.FieldNumber,
            converterOverride: activeConverter);
        return field with
        {
            Samples = rendered.Samples,
            OutputPayload = rendered.OutputPayload,
            OutputConverter = activeConverter,
            DeferredRenderSource = null
        };
    }

    internal TbcDecodedField FinalizeWorkerRender(
        DecodeSession session,
        TbcDecodedField field,
        bool waitForInitialProducer)
    {
        Task<TbcDecodedField?>? prefetchedField = Current;
        TbcDeferredRenderSource? source = field.DeferredRenderSource;
        if (source is null)
        {
            return field;
        }

        TbcRenderedField rendered = session.TbcRenderer.RenderFieldPayloadWithConverterProvider(
            source.VideoHz,
            source.LineLocations,
            firstLine: source.FirstLine,
            lineCount: null,
            fieldNumber: source.FieldNumber,
            converterFallback: field.OutputConverter,
            converterProvider: () => ResolveCvbsWorkerOutputConverter(
                session,
                field.OutputConverter,
                prefetchedField,
                waitForInitialProducer));
        return field with
        {
            Samples = rendered.Samples,
            OutputPayload = rendered.OutputPayload,
            OutputConverter = rendered.OutputConverter ?? field.OutputConverter,
            DeferredRenderSource = null
        };
    }

    private static VideoOutputConverter ResolveCvbsWorkerOutputConverter(
        DecodeSession session,
        VideoOutputConverter? fieldConverter,
        Task<TbcDecodedField?>? prefetchedField,
        bool waitForInitialProducer)
    {
        if (waitForInitialProducer && prefetchedField is not null)
        {
            // The first v0.4.0 Numba downscale leaves enough warm-up time for
            // the speculative producer to publish its auto-sync levels.
            VideoOutputConverter initialConverter = fieldConverter
                ?? session.TbcFieldDecoder.CurrentCvbsOutputConverter;
            SpinWait.SpinUntil(() =>
                prefetchedField.IsCompleted
                || !ReferenceEquals(
                    initialConverter,
                    session.TbcFieldDecoder.CurrentCvbsOutputConverter));
        }

        return session.TbcFieldDecoder.CurrentCvbsOutputConverter;
    }
}
