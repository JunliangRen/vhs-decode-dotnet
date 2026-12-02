using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Rf;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal static class DecodeSessionComposer
{
    internal static DecodeSession Compose(DecodeSessionPlan plan, IVhsCudaRealFft? vhsCudaFft)
    {
        IRfSampleLoader loader = OpenInput(plan, out bool verifiedWrappedInput);
        return Compose(plan, loader, verifiedWrappedInput, vhsCudaFft);
    }

    internal static DecodeSession Compose(
        DecodeSessionPlan plan,
        IRfSampleLoader loader,
        bool verifiedExactLaserDiscRfSixInput = false,
        IVhsCudaRealFft? vhsCudaFft = null)
    {
        string specName = plan.Spec.Name;
        string system = plan.System;
        FormatParameterSet parameters = plan.Parameters;
        DecodeSessionRfPlan rf = plan.Rf;
        DecodeSessionTbcPlan tbc = plan.Tbc;
        DecodeFilterSet filters = plan.Filters;
        VideoOutputConverter videoOutput = plan.VideoOutput;
        DecodeFilterOptions filterOptions = rf.FilterOptions;
        ChromaDecodeOptions? chromaOptions = plan.ChromaOptions;
        LaserDiscAudioOptions? laserDiscAudioOptions = plan.LaserDiscAudioOptions;
        DecodeExecutionOptions executionOptions = plan.ExecutionOptions;
        double sampleRateHz = rf.DecodeRateMHz * 1_000_000.0;
        int blockLength = rf.BlockLength;
        int blockCut = rf.BlockCut;
        int blockCutEnd = rf.BlockCutEnd;
        bool suppressFileOutputs = executionOptions.SuppressFileOutputs;
        DecodeSession? activeSession = null;
        void WriteDiagnostic(string level, string message)
        {
            if (suppressFileOutputs)
            {
                activeSession?.RuntimeReporter?.Log(level, message);
                return;
            }

            if (activeSession is null)
            {
                DecodeSessionLogWriter.Append(plan.OutputBase + ".log", level, message);
                return;
            }

            DecodeSessionLogWriter.Append(activeSession, level, message);
        }

        IRfInputProcessor? inputProcessor = null;
        RfBlockDecodePipeline? pipeline = null;
        RfBlockStreamDecoder? streamDecoder = null;
        TbcFieldDecodePipeline? tbcFieldDecoder = null;
        try
        {
            CvbsDecodeOptions? cvbsOptions = rf.CvbsAutoSync is { } autoSync
                ? new CvbsDecodeOptions(autoSync, videoOutput)
                : null;
            inputProcessor = rf.UseGnuRadioAfe ? new GnuRadioRfAfeBridge() : null;
            bool parallelizeVhsInverseStaging = vhsCudaFft is null && specName == "vhs"
                && executionOptions.UpstreamBehaviorProfile
                    == UpstreamBehaviorProfile.Current
                && inputProcessor is null
                && executionOptions.WorkerThreads
                    > RfBlockStreamDecoder.MaximumConcurrentPrefetchBlocks;
            int vhsInverseOuterWorkerThreads = parallelizeVhsInverseStaging
                && filterOptions.SharpnessEq is null
                && executionOptions.WorkerThreads
                    >= RfBlockStreamDecoder.MinimumExpandedCurrentVhsWorkerThreads
                        ? RfBlockStreamDecoder.MaximumConcurrentCurrentVhsPrefetchBlocks
                        : RfBlockStreamDecoder.MaximumConcurrentPrefetchBlocks;
            int vhsInverseCompanionWorkerThreads = parallelizeVhsInverseStaging
                ? filterOptions.SharpnessEq is not null
                    ? 1
                    : Math.Min(
                        executionOptions.WorkerThreads
                            - vhsInverseOuterWorkerThreads,
                        vhsInverseOuterWorkerThreads)
                : 0;
            pipeline = new RfBlockDecodePipeline(
                loader,
                filters,
                sampleRateHz,
                filterOptions,
                cvbsOptions,
                inputProcessor,
                WriteDiagnostic,
                retainRfDiagnosticChannels: specName != "vhs",
                dspBackend: executionOptions.DspBackend,
                approxProvider: executionOptions.ApproxProvider,
                upstreamBehaviorProfile: executionOptions.UpstreamBehaviorProfile,
                parallelizeVhsInverseStaging,
                vhsInverseCompanionWorkerThreads,
                useImmutableApproxFilterBank: specName == "vhs"
                    && executionOptions.DspBackend == DspBackend.ApproxFast,
                useCompactApproxFloat32Outputs: specName == "vhs"
                    && executionOptions.DspBackend == DspBackend.ApproxFast
                    && executionOptions.ApproxResampler == ApproxResampler.CatmullRom4,
                useDirectStreamOutputBufferLease: specName == "vhs"
                    && executionOptions.DspBackend == DspBackend.ApproxFast
                    && executionOptions.ApproxPrecision == ApproxPrecision.Aggressive
                    && executionOptions.ApproxResampler == ApproxResampler.CatmullRom4
                    && executionOptions.WorkerThreads <= 1,
                useApproxFrequencyDomainChroma: specName == "vhs"
                    && executionOptions.DspBackend == DspBackend.ApproxFast
                    && executionOptions.ApproxPrecision == ApproxPrecision.Aggressive
                    && executionOptions.ApproxResampler == ApproxResampler.CatmullRom4,
                vhsCudaFft: vhsCudaFft);
            if (executionOptions.ApproxPrecision == ApproxPrecision.Aggressive
                && !pipeline.UsesApproxFrequencyDomainChroma)
            {
                throw new NotSupportedException(
                    "The aggressive Approx v6 contract cannot use the requested chroma options; "
                    + "no partial v6-to-v5 fallback was performed.");
            }

            // Keep the tuned downstream budget for the private wrapped-input route.
            // The requested six is retained for the owned RF compute wave.
            if (verifiedExactLaserDiscRfSixInput && blockLength == 32_768 && blockLength - blockCut - blockCutEnd == 31_712
                && sampleRateHz == 40_000_000.0 && system == "NTSC" && !suppressFileOutputs && chromaOptions is null
                && executionOptions is { DspBackend: DspBackend.Exact, RequestedThreads: 6, WorkerThreads: 6,
                    UpstreamBehaviorProfile: UpstreamBehaviorProfile.V040 }
                && pipeline.CanProjectOwnedExactLdRawDemod
                && StaleRawFlacFallbackSampleLoader.GetMappedFallback(loader) is not null)
            {
                executionOptions = executionOptions with { WorkerThreads = 4 };
            }

            streamDecoder = new RfBlockStreamDecoder(
                pipeline,
                blockLength,
                blockCut,
                blockCutEnd,
                executionOptions.WorkerThreads,
                prefetchBlocks: specName == "vhs" && pipeline.InputProcessor is null
                    ? RfBlockStreamDecoder.RecommendedPrefetchBlocks(
                        executionOptions.WorkerThreads,
                        Environment.ProcessorCount)
                    : 0,
                laserDiscCompatibilityPrefetchBlocks: specName == "ld"
                    && executionOptions.UpstreamBehaviorProfile == UpstreamBehaviorProfile.V040
                        ? RfBlockStreamDecoder.LaserDiscCompatibilityPrefetchBlocks(
                            sampleRateHz,
                            tbc.FramesPerSecond,
                            blockLength - blockCut - blockCutEnd)
                        : 0,
                useApproxFloat32Sync:
                    executionOptions.ApproxPrecision == ApproxPrecision.Aggressive,
                useApproxFloat32FieldPayloads:
                    executionOptions.ApproxPrecision == ApproxPrecision.Aggressive);
            streamDecoder.UpdateLaserDiscCompatibilityMtf(filters.RfMtf);
            TbcFrameSpec tbcFrameSpec = TbcFrameSpec.FromParameters(parameters);
            var tbcRenderer = new TbcFieldRenderer(
                tbcFrameSpec,
                videoOutput,
                tbc.YCombLimitHz,
                tbc.Ire0Adjust,
                tbc.CvbsClampAgc,
                tbc.ExportRaw,
                tbc.TrackPhaseIre0Offset,
                tbc.Interpolation,
                tbc.WowLevelAdjustSmoothing,
                nominalInputLineLength: tbc.NominalInputLineLength,
                workerThreads: executionOptions.WorkerThreads,
                sampleResamplingKernel: executionOptions.ApproxResampler
                    == ApproxResampler.CatmullRom4
                        ? TbcSampleResamplingKernel.CatmullRom4Float32
                        : TbcSampleResamplingKernel.KaiserSinc16)
            {
                UseCvbsReceiver = tbc.UseCvbsReceiver,
                CaptureCvbsBlanking = tbc.RestoreVhdCvbsLuma
            };
            tbcFieldDecoder = new TbcFieldDecodePipeline(
                SyncAnalyzer.FromParameters(
                    parameters,
                    sampleRateHz,
                    hsyncToleranceUs: specName == "vhs" ? 0.7 : 0.5,
                    equalizingToleranceUs: specName == "vhs" ? 0.9 : 0.5),
                tbcRenderer,
                videoOutput,
                system,
                tbc.Dropout,
                filters.RfHighPassOffset,
                tbc.FieldOrder.Confidence,
                LaserDiscAnalogAudioOutputOptions.Create(specName, parameters, filters, tbcFrameSpec, laserDiscAudioOptions),
                LaserDiscRfTbcOptions.Create(specName, filters, laserDiscAudioOptions),
                LaserDiscFieldLevels.BuildAgcOptions(specName, parameters, laserDiscAudioOptions),
                tbc.HSyncRefine,
                tbc.SyncDetection,
                specName == "ld",
                specName == "ld" && executionOptions.VerboseVits,
                TbcFieldDecodePipeline.BuildChromaFieldOptions(
                    system,
                    parameters,
                    tbcFrameSpec,
                    chromaOptions,
                    filterOptions,
                    sampleRateHz,
                    tbcRenderer.TrackPhaseIre0Offset?.TrackPhase,
                    workerThreads: executionOptions.WorkerThreads,
                    upstreamBehaviorProfile:
                        executionOptions.UpstreamBehaviorProfile,
                    dspBackend: executionOptions.DspBackend,
                    approxProvider: executionOptions.ApproxProvider,
                    useApproximateBurstFit:
                        executionOptions.ApproxPrecision == ApproxPrecision.Aggressive),
                TbcFieldDecodePipeline.BuildLaserDiscPilotRefineOptions(specName, system, parameters),
                TbcFieldDecodePipeline.BuildLaserDiscNtscBurstRefineOptions(specName, system, parameters),
                specName,
                decodeVbiData: specName == "cvbs",
                laserDiscRfMetricOptions: LaserDiscFieldLevels.BuildRfMetricOptions(
                    specName,
                    parameters,
                    filters),
                vsyncSerrationDetector: TbcFieldDecodePipeline.BuildVsyncSerrationDetector(
                    specName,
                    system,
                    parameters,
                    sampleRateHz,
                    tbc.SyncDetection),
                framesPerSecond: tbc.FramesPerSecond,
                diagnosticLogger: WriteDiagnostic,
                debug: executionOptions.Debug,
                inputBlockCutSamples: blockCut,
                workerThreads: executionOptions.WorkerThreads,
                upstreamBehaviorProfile: executionOptions.UpstreamBehaviorProfile,
                activeVideoStartUs: tbc.ActiveVideoStartUs,
                dspBackend: executionOptions.DspBackend,
                useApproxFloat32Sync:
                    executionOptions.ApproxPrecision == ApproxPrecision.Aggressive,
                useApproxFloat32FieldPayloads:
                    executionOptions.ApproxPrecision == ApproxPrecision.Aggressive);
            DecodeRunBounds runBounds = plan.ResolveBounds(tbcFieldDecoder.EstimateNominalFieldSampleCount());
            activeSession = new DecodeSession(
                plan.Spec,
                plan.InputFile,
                plan.OutputBase,
                system,
                parameters,
                plan.BlackIre,
                plan.LevelAdjust,
                tbc.Dropout,
                sampleRateHz,
                blockLength,
                blockCut,
                blockCutEnd,
                loader,
                filters,
                filterOptions,
                pipeline,
                streamDecoder,
                tbcFrameSpec,
                videoOutput,
                tbcRenderer,
                tbc.HSyncRefine,
                tbc.SyncDetection,
                tbcFieldDecoder,
                tbc.FieldOrder,
                executionOptions,
                runBounds,
                chromaOptions,
                laserDiscAudioOptions,
                plan.TestLdfOutputPath)
            {
                SourceSamplesPerDecodeSample = rf.SourceSamplesPerDecodeSample,
                UsesVhsCudaCurrentFft = plan.UseVhsCudaFft,
                RestoreVhdCvbsLuma = tbc.RestoreVhdCvbsLuma,
                VhsParamsFileDiagnostics = plan.VhsParamsFileDiagnostics
            };
            if (plan.EnforceVhsFieldClass
                && VhsInitializationDiagnostics.IsUnsupportedFieldClassCombination(system, parameters.TapeFormat))
            {
                IReadOnlyList<DecodeInitializationDiagnostic> diagnostics =
                    VhsInitializationDiagnostics.Build(plan.Request.Options, activeSession);
                throw new VhsFieldClassSelectionException(system, diagnostics);
            }

            return activeSession;
        }
        catch
        {
            // Once a stage is constructed it owns its internal resources. The input
            // loader remains ours until the complete session can take ownership.
            DisposeAfterCompositionFailure(tbcFieldDecoder);
            DisposeAfterCompositionFailure(streamDecoder);
            DisposeAfterCompositionFailure(pipeline);
            if (pipeline is null)
            {
                DisposeAfterCompositionFailure(inputProcessor);
            }
            DisposeAfterCompositionFailure(loader as IDisposable);
            throw;
        }
    }

    private static IRfSampleLoader OpenInput(DecodeSessionPlan plan, out bool verifiedWrappedInput)
    {
        DecodeSessionInputPlan input = plan.Rf.Input;
        string path = plan.InputFile;
        verifiedWrappedInput = false;
        return input.Kind switch
        {
            DecodeSessionInputKind.Native => RfLoaderFactory.CreateNative(
                path, input.PreferPyAvMappedRawFlacSeeking, input.FastContainerSeeking,
                preferIndexedStaleRawFlacFallback: input.PreferIndexedStaleRawFlacFallback),
            DecodeSessionInputKind.Resampling => RfLoaderFactory.CreateResampling(path, input.InputRateMHz),
            DecodeSessionInputKind.NativeVhs => RfLoaderFactory.CreateVhsNativeSource(
                path, input.FastContainerSeeking, input.ScaleSigned8ToPcm16),
            DecodeSessionInputKind.HalfRateVhs => new HalfRateSampleLoader(
                RfLoaderFactory.CreateVhsNativeSource(path, input.FastContainerSeeking, input.ScaleSigned8ToPcm16)),
            DecodeSessionInputKind.ScaledSigned8 => new Int8SampleLoader(scaleToPcm16: true),
            DecodeSessionInputKind.VerifiedWrappedLaserDisc => RfLoaderFactory.CreateNativeWithWrappedProbe(
                path, verifyWrappedInput: true, out verifiedWrappedInput, preferPyAvMappedRawFlacSeeking: false,
                preferIndexedStaleRawFlacFallback: input.PreferIndexedStaleRawFlacFallback),
            _ => throw new InvalidOperationException($"Unsupported RF input kind '{input.Kind}'.")
        };
    }

    private static void DisposeAfterCompositionFailure(IDisposable? resource)
    {
        try
        {
            resource?.Dispose();
        }
        catch
        {
            // Report the original setup error and continue releasing earlier stages.
        }
    }
}
