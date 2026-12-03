using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal readonly record struct TbcFieldPayloadSettings(
    string? DecodeType,
    string System,
    UpstreamBehaviorProfile Profile,
    DspBackend Backend,
    TbcDropoutDetectionOptions Dropouts,
    VhsChromaFieldOptions? Chroma,
    bool DecodeLaserDiscVbi,
    bool DecodeVbiData,
    bool PreserveRawMetricSources,
    bool HasVhsSyncDetector,
    int WorkerThreads)
{
    internal bool CanOmitEnvelopeForImmediateLaserDiscField
        => string.Equals(DecodeType, "ld", StringComparison.Ordinal)
            && !PreserveRawMetricSources
            && Dropouts is { Enabled: true, Mode: TbcDropoutDetectionMode.LaserDiscDemod };

    internal bool CanOverlapOwnedLaserDiscRenderDropout(TbcFieldRenderer renderer)
        => Backend == DspBackend.Exact && HasOwnedLaserDiscRenderDropoutGeometry(renderer);

    internal bool CanOverlapOwnedIppLaserDiscRenderDropout(TbcFieldRenderer renderer)
        => Backend == DspBackend.IppFast && Profile == UpstreamBehaviorProfile.V040
            && HasOwnedLaserDiscRenderDropoutGeometry(renderer);

    private bool HasOwnedLaserDiscRenderDropoutGeometry(TbcFieldRenderer renderer)
        => System == "NTSC" && WorkerThreads == 4 && CanOmitEnvelopeForImmediateLaserDiscField
            && renderer.CanConvertPreparedFieldDirectly()
            && renderer.SampleResamplingKernel == TbcSampleResamplingKernel.KaiserSinc16;

    internal bool CanUseVhsWavefront
        => Profile != UpstreamBehaviorProfile.Current
            || !DspBackendKernelPolicy.UsesManagedExactSemantics(Backend);

    internal bool CurrentVhsChromaGroupDelayEnabled
        => Profile == UpstreamBehaviorProfile.Current
            && string.Equals(DecodeType, "vhs", StringComparison.Ordinal)
            && Chroma is not null;
}

internal readonly record struct TbcFieldDecodeMode(
    bool DeferCvbsOutputConversion,
    bool RetainChromaBurstSamples,
    bool UsePooledOutputBuffers,
    bool DeferVhsTail = false,
    bool OverlapLaserDiscRenderDropout = false,
    bool ParallelizeLaserDiscLines = false);

internal readonly record struct TbcFieldDecodeStart(
    TbcDecodedField? CompletedField,
    PendingVhsField? PendingField)
{
    internal static TbcFieldDecodeStart Completed(TbcDecodedField field)
        => new(field, null);

    internal static TbcFieldDecodeStart Pending(PendingVhsField field)
        => new(null, field);

    internal TbcDecodedField Complete()
        => CompletedField ?? PendingField?.Complete()
            ?? throw new InvalidOperationException("Field decode did not produce a result.");
}

// Owns the render plan and local workspaces until a completed field or the VHS tail takes them.
internal sealed class TbcFieldPayloadDecode(
    TbcFieldPayloadSettings settings,
    SyncAnalyzer syncAnalyzer,
    TbcFieldRenderer renderer,
    VideoOutputConverter videoOutput,
    TbcFieldPayloadPreparation preparation,
    TbcFieldPayloadRenderer payloadRenderer,
    VhsFieldWavefront vhsWavefront,
    TbcFieldOutputBufferPool? outputBufferPool,
    TbcFieldDropoutDetector dropoutDetector,
    LaserDiscFieldLevels laserDiscLevels,
    TbcLaserDiscFieldData laserDiscData,
    VhsFieldChroma chromaDecoder,
    TbcFieldHistory fieldHistory,
    TbcFieldSynchronizer synchronizer)
{
    internal int CreatedLumaBufferCount => outputBufferPool?.CreatedLumaBufferCount ?? 0;
    internal int RetainedLumaBufferCount => outputBufferPool?.RetainedLumaBufferCount ?? 0;
    internal int CreatedChromaBufferCount => outputBufferPool?.CreatedChromaBufferCount ?? 0;
    internal int RetainedChromaBufferCount => outputBufferPool?.RetainedChromaBufferCount ?? 0;
    internal int CreatedWavefrontChromaWorkspaceCount => preparation.CreatedWavefrontChromaWorkspaceCount;
    internal int RetainedWavefrontChromaWorkspaceCount => preparation.RetainedWavefrontChromaWorkspaceCount;
    internal int CreatedWavefrontVideoWorkspaceCount => vhsWavefront.CreatedVideoWorkspaceCount;
    internal int RetainedWavefrontVideoWorkspaceCount => vhsWavefront.RetainedVideoWorkspaceCount;

    internal TbcFieldDecodeStart Start(
        SyncPreparedSpan prepared,
        in TbcReconstructedField reconstructed,
        in TbcFieldLineGeometry lines,
        int fieldNumber,
        TbcFieldDecodeMode mode,
        Action<string, string>? diagnosticLogger)
    {
        RfDecodedSpan span = reconstructed.Span;
        VideoOutputConverter activeVideoOutput = reconstructed.ActiveVideoOutput;
        FieldParityDetection parity = reconstructed.Parity;
        Line0Resolution line0 = reconstructed.Line0;
        LineLocationResult lineLocations = lines.LineLocations;
        SyncTiming timing = reconstructed.Timing;
        int currentFieldLineCount = reconstructed.LineCount;
        bool isTape = string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal);

        double[] renderLineLocations = lines.RenderLineLocations;
        int outputFirstLine = lines.FirstLine;
        VhsChromaPhaseAnalysis? chromaAnalysis = lines.ChromaAnalysis;
        int? fieldTrackPhase = lines.TrackPhase;

        TbcLineResampler.ResamplingPlan? renderResamplingPlan =
            preparation.PrepareResampling(span, renderLineLocations, outputFirstLine);
        ExactLengthDoubleWorkspacePool.Lease? wavefrontChromaWorkspaceLease = null;
        try
        {
            double chromaSourcePositionShift =
                settings.CurrentVhsChromaGroupDelayEnabled
                && chromaAnalysis?.Phase.BurstDetectedLine != -1
                    ? VhsChromaDecoder.CurrentNtscChromaGroupDelayShiftSamples(
                        settings.Chroma!,
                        syncAnalyzer.SampleRateHz,
                        parity.IsFirstField,
                        fieldNumber)
                    : 0.0;
            preparation.EnsureVhsRenderPayloadMaterialized(
                span,
                renderLineLocations,
                outputFirstLine,
                chromaSourcePositionShift);
            bool useVhsWavefront = mode.DeferVhsTail
                && settings.CanUseVhsWavefront
                && isTape
                && !settings.PreserveRawMetricSources
                && span.Efm is null
                && span.AnalogAudio is null
                && !laserDiscData.WritesRfTbc
                && !settings.DecodeVbiData
                && !settings.DecodeLaserDiscVbi
                && !mode.RetainChromaBurstSamples
                && mode.UsePooledOutputBuffers
                && renderResamplingPlan is not null
                && chromaAnalysis is not null
                && settings.Chroma is { WorkerThreads: > 1 }
                && settings.WorkerThreads > 1;
            double[]? chromaBurstSamples = preparation.ResampleChroma(
                span.Chroma,
                renderResamplingPlan,
                chromaSourcePositionShift,
                mode.RetainChromaBurstSamples,
                useVhsWavefront,
                out bool ownsChromaBurstSamples,
                out wavefrontChromaWorkspaceLease);

            int syncConfidence = SyncConfidenceCalculator.Compute(
                lineLocations.Locations,
                currentFieldLineCount,
                initialConfidence: line0.InitialSyncConfidence,
                lineOffset: Math.Max(0, outputFirstLine - 1));
            (VideoOutputConverter? agcConverter, bool laserDiscAgcAdjusted) = laserDiscLevels.ResolveAgcConverter(
                span,
                lineLocations.Locations,
                parity.IsFirstField,
                line0.InitialSyncConfidence,
                activeVideoOutput,
                fieldHistory.LaserDiscAgcConverter,
                fieldNumber,
                diagnosticLogger);
            if (laserDiscAgcAdjusted)
            {
                fieldHistory.LaserDiscAgcConverter = agcConverter;
            }

            VideoOutputConverter? fieldConverter = agcConverter
                ?? (settings.HasVhsSyncDetector && !prepared.ExplicitThreshold
                    ? activeVideoOutput
                    : null)
                ?? prepared.ConverterOverride
                ?? fieldHistory.LaserDiscAgcConverter
                ?? synchronizer.Tracking.LaserDiscSyncConverter;
            if (settings.DecodeLaserDiscVbi)
            {
                fieldHistory.PreviousLaserDiscSkipCheckScore = LaserDiscPlayerSkipDetector.ScorePreviousFieldEnd(
                    span.Video,
                    lineLocations.Locations,
                    renderer.FrameSpec.OutputLineCount,
                    laserDiscData.LaserDiscLineOffset(parity.IsFirstField),
                    syncAnalyzer.NominalLineLength,
                    fieldConverter ?? videoOutput);
            }

            TbcDeferredRenderSource? deferredRenderSource = mode.DeferCvbsOutputConversion
                ? new TbcDeferredRenderSource(
                    span.Video,
                    renderLineLocations,
                    outputFirstLine,
                    fieldNumber)
                : null;
            TbcFieldOutputBufferPool.TbcFieldOutputBufferLease? outputBufferLease =
                mode.UsePooledOutputBuffers && renderResamplingPlan is not null
                    ? (outputBufferPool
                        ?? throw new InvalidOperationException("Pooled field output is only available for VHS decoding."))
                        .Rent()
                    : null;
            try
            {
                var geometry = new TbcFieldRenderGeometry(
                    lineLocations, renderLineLocations, timing, parity.IsFirstField,
                    outputFirstLine, fieldNumber, fieldConverter, fieldTrackPhase);
                if (useVhsWavefront)
                {
                    TbcLineResampler.ResamplingPlan wavefrontPlan = renderResamplingPlan!;
                    TbcFieldOutputBufferPool.TbcFieldOutputBufferLease wavefrontOutput = outputBufferLease
                        ?? throw new InvalidOperationException("Wavefront VHS output requires pooled buffers.");
                    ExactLengthDoubleWorkspacePool.Lease wavefrontChroma = wavefrontChromaWorkspaceLease
                        ?? throw new InvalidOperationException("Wavefront VHS chroma workspace was not rented.");

                    // Begin owns the plan and both leases, even if starting the work fails.
                    renderResamplingPlan = null;
                    outputBufferLease = null;
                    wavefrontChromaWorkspaceLease = null;
                    return TbcFieldDecodeStart.Pending(vhsWavefront.Begin(
                        reconstructed, geometry, wavefrontPlan, chromaBurstSamples!, chromaAnalysis!,
                        wavefrontOutput, wavefrontChroma, syncConfidence, laserDiscAgcAdjusted));
                }

                bool parallelizeVhsChroma = string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal)
                    && deferredRenderSource is null
                    && settings.Chroma is { WorkerThreads: > 1 }
                    && chromaBurstSamples is not null
                    && chromaAnalysis is not null;
                bool parallelizeVhsDropoutDetection = isTape
                    && deferredRenderSource is null
                    && settings.WorkerThreads > 1
                    && settings.Dropouts is
                    {
                        Enabled: true,
                        Mode: TbcDropoutDetectionMode.TapeEnvelope
                    }
                    && span.Envelope is { Length: > 0 };
                bool overlapLaserDisc =
                    mode.OverlapLaserDiscRenderDropout
                    && (settings.CanOverlapOwnedLaserDiscRenderDropout(renderer)
                        || (settings.CanOverlapOwnedIppLaserDiscRenderDropout(renderer)
                            && span.LdRfHighPassFloat32 is { Length: > 0 } compactRfHighPass
                            && compactRfHighPass.Length == span.Video.Length
                            && span.DemodRaw.Length == span.Video.Length
                            && span.LdRawDemodNyquistMask is null
                            && span.VideoLowPass?.Length == span.Video.Length))
                    && deferredRenderSource is null && renderResamplingPlan is null
                    && outputBufferLease is null && !parallelizeVhsChroma && !parallelizeVhsDropoutDetection;
                TbcFieldPayloadResult payload;
                try
                {
                    payload = payloadRenderer.Render(
                        span,
                        geometry,
                        renderResamplingPlan,
                        outputBufferLease?.Luma,
                        deferredRenderSource is not null,
                        overlapLaserDisc,
                        parallelizeVhsChroma
                            ? () => chromaDecoder.Decode(
                                chromaBurstSamples!, chromaAnalysis!, parity.IsFirstField, fieldNumber,
                                outputFirstLine, ownsChromaBurstSamples, outputBufferLease?.Chroma)
                            : null,
                        parallelizeVhsDropoutDetection
                            ? () => dropoutDetector.Detect(span, lineLocations, timing, parity.IsFirstField, fieldConverter ?? videoOutput)
                            : null);
                }
                finally
                {
                    TbcLineResampler.ResamplingPlan? plan = renderResamplingPlan;
                    renderResamplingPlan = null;
                    plan?.Dispose();
                }

                TbcDecodedField decodedField = AssembleField(
                    reconstructed, lines, geometry, payload,
                    new ChromaInput(chromaBurstSamples, chromaAnalysis, ownsChromaBurstSamples,
                        parallelizeVhsChroma, mode.RetainChromaBurstSamples),
                    parallelizeVhsDropoutDetection, laserDiscAgcAdjusted, syncConfidence,
                    outputBufferLease, deferredRenderSource, diagnosticLogger);
                if (outputBufferLease is not null)
                {
                    decodedField.AttachOutputBuffers(outputBufferLease);
                    outputBufferLease = null;
                }

                return TbcFieldDecodeStart.Completed(decodedField);
            }
            finally
            {
                outputBufferLease?.Dispose();
            }
        }
        finally
        {
            wavefrontChromaWorkspaceLease?.Dispose();
            renderResamplingPlan?.Dispose();
        }
    }

    private readonly record struct ChromaInput(
        double[]? Samples,
        VhsChromaPhaseAnalysis? Analysis,
        bool OwnsSamples,
        bool WasRenderedInParallel,
        bool RetainSamples);

    private TbcDecodedField AssembleField(
        in TbcReconstructedField reconstructed,
        in TbcFieldLineGeometry lines,
        in TbcFieldRenderGeometry geometry,
        in TbcFieldPayloadResult payload,
        ChromaInput chromaInput,
        bool parallelizeVhsDropoutDetection,
        bool laserDiscAgcAdjusted,
        int syncConfidence,
        TbcFieldOutputBufferPool.TbcFieldOutputBufferLease? outputBufferLease,
        TbcDeferredRenderSource? deferredRenderSource,
        Action<string, string>? diagnosticLogger)
    {
        RfDecodedSpan span = reconstructed.Span;
        FieldParityDetection parity = reconstructed.Parity;
        LineLocationResult lineLocations = lines.LineLocations;
        SyncTiming timing = reconstructed.Timing;
        int currentFieldLineCount = reconstructed.LineCount;
        int fieldNumber = geometry.FieldNumber;
        int outputFirstLine = lines.FirstLine;
        VideoOutputConverter? fieldConverter = geometry.Converter;

        TbcRenderedField rendered = payload.Video;
        VhsChromaFieldResult? chroma = payload.Chroma;
        TbcDropoutMap? dropouts = payload.Dropouts;
        double? blackToWhiteRfRatio = payload.OverlappedLaserDiscDropouts
            ? payload.BlackToWhiteRfRatio
            : laserDiscLevels.ComputeBlackToWhiteRfRatio(
                span.Input,
                rendered.Samples,
                lineLocations.Locations,
                parity.IsFirstField == true,
                fieldConverter ?? videoOutput);
        if (!parallelizeVhsDropoutDetection && !payload.OverlappedLaserDiscDropouts)
        {
            dropouts = dropoutDetector.Detect(span, lineLocations, timing, parity.IsFirstField, fieldConverter ?? videoOutput);
        }
        TbcLaserDiscSideData sideData = laserDiscData.Build(
            reconstructed, lines, fieldNumber, fieldConverter ?? videoOutput, diagnosticLogger);
        int? fieldPhaseId = sideData.FieldPhaseId
            ?? TbcFieldDecodePipeline.CvbsFallbackFieldPhaseId(settings.DecodeType, settings.System, fieldNumber);
        if (!chromaInput.WasRenderedInParallel)
        {
            chroma = chromaDecoder.Decode(
                chromaInput.Samples,
                chromaInput.Analysis,
                parity.IsFirstField,
                fieldNumber,
                outputFirstLine,
                ownsChromaBuffer: chromaInput.OwnsSamples,
                outputDestination: outputBufferLease?.Chroma);
        }

        if (chroma is not null)
        {
            chromaDecoder.Commit(chroma);
        }
        else if (settings.Profile == UpstreamBehaviorProfile.Current
            && settings.Chroma is { ChromaAfcTrackCarrier: true })
        {
            chromaDecoder.LatchAfcPhase();
        }

        fieldHistory.CommitDecodedField(
            reconstructed, lineLocations, syncConfidence,
            string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal), renderer.UseCvbsReceiver);

        return new TbcDecodedField(
            span.StartSample,
            rendered.Samples,
            lineLocations,
            timing,
            reconstructed.Threshold,
            reconstructed.MeanLineLength,
            reconstructed.RawPulseCount,
            reconstructed.ClassifiedPulseCount,
            parity.IsFirstField,
            parity.Confidence,
            dropouts,
            rendered.OutputPayload,
            sideData.Efm,
            sideData.AnalogAudio,
            sideData.RfTbc,
            FieldPhaseId: chroma?.FieldPhaseId ?? rendered.CvbsFieldPhaseId ?? fieldPhaseId,
            MedianBurstIre: rendered.CvbsBurstIre ?? sideData.MedianBurstIre,
            VbiData: sideData.Vbi,
            ChromaBurstSamples: chromaInput.RetainSamples ? chromaInput.Samples : null,
            ChromaSamples: chroma?.Samples,
            BurstStartLine: chroma?.BurstDetectedLine,
            RawInputSamples: settings.PreserveRawMetricSources ? span.Input : null,
            PreTbcVideoSamples: settings.PreserveRawMetricSources ? span.Video : null,
            NextFieldOffsetSamples: reconstructed.NextFieldOffsetSamples,
            NominalFieldLengthSamples: currentFieldLineCount * reconstructed.MeanLineLength,
            SyncConfidence: syncConfidence,
            OutputConverter: fieldConverter,
            BlackToWhiteRfRatio: blackToWhiteRfRatio,
            LaserDiscAgcAdjusted: laserDiscAgcAdjusted)
        {
            DeferredRenderSource = deferredRenderSource,
            CvbsBlanking = rendered.CvbsBlanking
        };
    }
}
