using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed class VhsFieldWavefront(
    TbcFieldRenderer renderer,
    VhsFieldChroma chroma,
    TbcFieldSyncHistory history,
    TbcDropoutDetectionOptions dropoutOptions,
    VideoOutputConverter videoOutput,
    string? decodeType,
    string system,
    bool useApproxFloat32FieldPayloads,
    Func<RfDecodedSpan, LineLocationResult, SyncTiming, bool?, VideoOutputConverter, TbcDropoutMap?> detectDropouts)
{
    private static readonly Action<string, string> IgnoreDiagnostic = static (_, _) => { };
    private readonly ExactLengthDoubleWorkspacePool _videoWorkspaces = new(2);

    internal int CreatedVideoWorkspaceCount => _videoWorkspaces.CreatedCount;

    internal int RetainedVideoWorkspaceCount => _videoWorkspaces.RetainedCount;

    // Takes ownership on entry. Each scheduled worker returns its own temporary
    // resources, and the pending field owns the output after a successful start.
    internal PendingVhsField Begin(
        in TbcReconstructedField reconstructed,
        TbcFieldRenderGeometry geometry,
        TbcLineResampler.ResamplingPlan renderResamplingPlan,
        double[] chromaBurstSamples,
        VhsChromaPhaseAnalysis chromaAnalysis,
        TbcFieldOutputBufferPool.TbcFieldOutputBufferLease outputBufferLease,
        ExactLengthDoubleWorkspacePool.Lease chromaWorkspaceLease,
        int syncConfidence,
        bool laserDiscAgcAdjusted)
    {
        RfDecodedSpan span = reconstructed.Span;
        LineLocationResult lineLocations = geometry.LineLocations;
        SyncTiming timing = geometry.Timing;
        FieldParityDetection parity = reconstructed.Parity;
        int fieldNumber = geometry.FieldNumber;
        VideoOutputConverter? fieldConverter = geometry.Converter;
        int? fieldTrackPhase = geometry.TrackPhase;
        int outputFirstLine = geometry.FirstLine;
        double nextFieldOffsetSamples = reconstructed.NextFieldOffsetSamples;
        int lineCount = reconstructed.LineCount;
        double threshold = reconstructed.Threshold;
        double meanLineLength = reconstructed.MeanLineLength;
        int rawPulseCount = reconstructed.RawPulseCount;
        int classifiedPulseCount = reconstructed.ClassifiedPulseCount;
        ExactLengthDoubleWorkspacePool.Lease? videoWorkspaceLease = null;
        Task<TbcRenderedField>? renderTask = null;
        Task<VhsChromaFieldResult>? chromaDecodeTask = null;
        Task<TbcDropoutMap?>? dropoutDetectionTask = null;
        try
        {
            videoWorkspaceLease = renderer.CanConvertPreparedFieldDirectly()
                ? null
                : _videoWorkspaces.Rent(renderResamplingPlan.DestinationLength);
            Action<string, string> renderDiagnosticLogger = renderer.DiagnosticLogger ?? IgnoreDiagnostic;
            renderTask = Task.Run(() =>
            {
                try
                {
                    return useApproxFloat32FieldPayloads
                        ? renderer.RenderPreparedFieldPayloadWithDiagnosticLogger(
                            span.RequireFloat32Video(),
                            renderResamplingPlan,
                            fieldNumber,
                            fieldConverter,
                            fieldTrackPhase,
                            videoWorkspaceLease?.Buffer,
                            outputBufferLease.Luma,
                            renderDiagnosticLogger)
                        : renderer.RenderPreparedFieldPayloadWithDiagnosticLogger(
                            span.Video,
                            renderResamplingPlan,
                            fieldNumber,
                            fieldConverter,
                            fieldTrackPhase,
                            videoWorkspaceLease?.Buffer,
                            outputBufferLease.Luma,
                            renderDiagnosticLogger);
                }
                finally
                {
                    videoWorkspaceLease?.Dispose();
                    renderResamplingPlan.Dispose();
                }
            });

            VhsChromaDecoder.PreparedOwnedField preparedChroma;
            try
            {
                preparedChroma = chroma.PrepareOwned(
                    chromaBurstSamples, chromaAnalysis, parity.IsFirstField, fieldNumber,
                    outputFirstLine, outputBufferLease.Chroma);
            }
            catch
            {
                // A failed luma render takes precedence over chroma preparation.
                _ = TbcFieldWorkerCompletion.Await(renderTask);
                throw;
            }

            chroma.Commit(preparedChroma);
            history.PreviousSyncConfidence = syncConfidence;
            try
            {
                chromaDecodeTask = Task.Run(() =>
                {
                    try
                    {
                        return preparedChroma.Complete();
                    }
                    finally
                    {
                        chromaWorkspaceLease.Dispose();
                    }
                });
            }
            catch
            {
                _ = TbcFieldWorkerCompletion.Await(renderTask);
                throw;
            }

            bool parallelizeVhsDropoutDetection = dropoutOptions is
            {
                Enabled: true,
                Mode: TbcDropoutDetectionMode.TapeEnvelope
            }
                && span.Envelope is { Length: > 0 };
            dropoutDetectionTask = parallelizeVhsDropoutDetection
                ? Task.Run(() => detectDropouts(
                    span,
                    lineLocations,
                    timing,
                    parity.IsFirstField,
                    fieldConverter ?? videoOutput))
                : null;
            TbcDropoutMap? completedDropouts = dropoutDetectionTask is null
                ? detectDropouts(
                    span,
                    lineLocations,
                    timing,
                    parity.IsFirstField,
                    fieldConverter ?? videoOutput)
                : null;
            Task inputDependentWork = dropoutDetectionTask is null
                ? renderTask
                : Task.WhenAll(renderTask, dropoutDetectionTask);

            return new PendingVhsField(
                span.StartSample,
                nextFieldOffsetSamples,
                () => Complete(
                    span.StartSample,
                    lineLocations,
                    timing,
                    parity,
                    renderTask,
                    chromaDecodeTask,
                    dropoutDetectionTask,
                    completedDropouts,
                    fieldNumber,
                    fieldConverter,
                    outputBufferLease,
                    syncConfidence,
                    nextFieldOffsetSamples,
                    lineCount,
                    threshold,
                    meanLineLength,
                    rawPulseCount,
                    classifiedPulseCount,
                    laserDiscAgcAdjusted),
                inputDependentWork);
        }
        catch
        {
            // No pending field owns the output. Drain the borrowers before returning it.
            if (renderTask is null)
            {
                videoWorkspaceLease?.Dispose();
                renderResamplingPlan.Dispose();
            }
            else
            {
                TbcFieldWorkerCompletion.Drain(renderTask);
            }

            if (chromaDecodeTask is null)
            {
                chromaWorkspaceLease.Dispose();
            }
            else
            {
                TbcFieldWorkerCompletion.Drain(chromaDecodeTask);
            }

            TbcFieldWorkerCompletion.Drain(dropoutDetectionTask);
            outputBufferLease.Dispose();
            throw;
        }
    }

    private TbcDecodedField Complete(
        long startSample,
        LineLocationResult lineLocations,
        SyncTiming timing,
        FieldParityDetection parity,
        Task<TbcRenderedField> renderTask,
        Task<VhsChromaFieldResult> chromaDecodeTask,
        Task<TbcDropoutMap?>? dropoutDetectionTask,
        TbcDropoutMap? completedDropouts,
        int fieldNumber,
        VideoOutputConverter? fieldConverter,
        TbcFieldOutputBufferPool.TbcFieldOutputBufferLease outputBufferLease,
        int syncConfidence,
        double nextFieldOffsetSamples,
        int currentFieldLineCount,
        double threshold,
        double meanLineLength,
        int rawPulseCount,
        int classifiedPulseCount,
        bool laserDiscAgcAdjusted)
    {
        TbcRenderedField rendered;
        try
        {
            rendered = TbcFieldWorkerCompletion.Await(renderTask);
        }
        catch
        {
            TbcFieldWorkerCompletion.Drain(chromaDecodeTask);
            TbcFieldWorkerCompletion.Drain(dropoutDetectionTask);
            outputBufferLease.Dispose();
            throw;
        }

        VhsChromaFieldResult chromaResult;
        try
        {
            chromaResult = TbcFieldWorkerCompletion.Await(chromaDecodeTask);
        }
        catch
        {
            TbcFieldWorkerCompletion.Drain(dropoutDetectionTask);
            outputBufferLease.Dispose();
            throw;
        }

        TbcDropoutMap? dropouts = completedDropouts;
        try
        {
            if (dropoutDetectionTask is not null)
            {
                dropouts = TbcFieldWorkerCompletion.Await(dropoutDetectionTask);
            }
        }
        catch
        {
            outputBufferLease.Dispose();
            throw;
        }

        try
        {
            int? fieldPhaseId = TbcFieldDecodePipeline.CvbsFallbackFieldPhaseId(decodeType, system, fieldNumber);

            var decodedField = new TbcDecodedField(
                startSample,
                rendered.Samples,
                lineLocations,
                timing,
                threshold,
                meanLineLength,
                rawPulseCount,
                classifiedPulseCount,
                parity.IsFirstField,
                parity.Confidence,
                dropouts,
                rendered.OutputPayload,
                Efm: null,
                AudioPcm: null,
                RfTbc: null,
                FieldPhaseId: chromaResult.FieldPhaseId ?? fieldPhaseId,
                ChromaSamples: chromaResult.Samples,
                BurstStartLine: chromaResult.BurstDetectedLine,
                NextFieldOffsetSamples: nextFieldOffsetSamples,
                NominalFieldLengthSamples: currentFieldLineCount * meanLineLength,
                SyncConfidence: syncConfidence,
                OutputConverter: fieldConverter,
                LaserDiscAgcAdjusted: laserDiscAgcAdjusted);
            decodedField.AttachOutputBuffers(outputBufferLease);
            return decodedField;
        }
        catch
        {
            outputBufferLease.Dispose();
            throw;
        }
    }
}

internal sealed class PendingVhsField : IDisposable
{
    private Func<TbcDecodedField>? _complete;
    private readonly Task? _inputDependentWork;

    internal PendingVhsField(
        long startSample,
        double? nextFieldOffsetSamples,
        Func<TbcDecodedField> complete,
        Task? inputDependentWork = null)
    {
        ArgumentNullException.ThrowIfNull(complete);
        StartSample = startSample;
        NextFieldOffsetSamples = nextFieldOffsetSamples;
        _complete = complete;
        _inputDependentWork = inputDependentWork;
    }

    internal long StartSample { get; }

    internal double? NextFieldOffsetSamples { get; }

    internal void PrepareNextRead()
        => TbcFieldWorkerCompletion.Drain(_inputDependentWork);

    internal TbcDecodedField Complete()
    {
        Func<TbcDecodedField>? complete = Interlocked.Exchange(ref _complete, null);
        if (complete is null)
        {
            throw new InvalidOperationException("Pending VHS field has already been completed or discarded.");
        }

        PrepareNextRead();
        return complete();
    }

    public void Dispose()
    {
        Func<TbcDecodedField>? complete = Interlocked.Exchange(ref _complete, null);
        if (complete is null)
        {
            return;
        }

        PrepareNextRead();
        try
        {
            TbcDecodedField field = complete();
            field.ReleaseOutputBuffers();
        }
        catch
        {
            // A discarded speculative field cannot replace the earlier outcome.
        }
    }
}
