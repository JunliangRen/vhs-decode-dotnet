using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Rf;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal static class DecodeSessionComposer
{
    internal static DecodeSession Compose(
        DecodeSessionPlan plan, IVhsCudaRealFft? vhsCudaFft, bool useOwnedVhsSosPlans = false)
    {
        IRfSampleLoader loader = OpenInput(plan.Source, out bool verifiedWrappedInput);
        return Compose(plan, loader, verifiedWrappedInput, vhsCudaFft, useOwnedVhsSosPlans);
    }

    internal static DecodeSession Compose(
        DecodeSessionPlan plan,
        IRfSampleLoader loader,
        bool verifiedExactLaserDiscRfSixInput = false,
        IVhsCudaRealFft? vhsCudaFft = null,
        bool useOwnedVhsSosPlans = false)
    {
        DecodeSessionSourceSettings source = plan.Source;
        string specName = source.Spec.Name;
        string system = source.System;
        FormatParameterSet parameters = source.Parameters;
        DecodeSessionRfPlan rf = source.Rf;
        DecodeSessionTbcPlan tbc = source.Tbc;
        DecodeFilterSet filters = plan.Filters;
        VideoOutputConverter videoOutput = source.VideoOutput;
        DecodeFilterOptions filterOptions = rf.FilterOptions;
        ChromaDecodeOptions? chromaOptions = source.ChromaOptions;
        LaserDiscAudioOptions? laserDiscAudioOptions = source.LaserDiscAudioOptions;
        DecodeExecutionOptions executionOptions = source.ExecutionOptions;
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
                DecodeSessionLogWriter.Append(source.OutputBase + ".log", level, message);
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
                vhsCudaFft: vhsCudaFft,
                useOwnedVhsSosPlans: useOwnedVhsSosPlans && specName == "vhs",
                useArmComplexFft: specName == "ld");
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
                && loader is IRfReadAheadSource { MappedReadAhead: not null })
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
            tbcFieldDecoder = TbcFieldDecodePipeline.CreateConfigured(
                specName, system, parameters, sampleRateHz, blockCut, filters, filterOptions,
                tbcFrameSpec, tbcRenderer, videoOutput,
                new TbcFieldPipelineOptions(
                    tbc.Dropout, tbc.FieldOrder.Confidence, tbc.HSyncRefine, tbc.SyncDetection,
                    chromaOptions, laserDiscAudioOptions),
                executionOptions, WriteDiagnostic,
                new TbcFieldPipelineTiming(tbc.FramesPerSecond, tbc.ActiveVideoStartUs));
            DecodeRunBounds runBounds = plan.ResolveBounds(tbcFieldDecoder.EstimateNominalFieldSampleCount());
            activeSession = new DecodeSession(
                source.Spec,
                source.InputFile,
                source.OutputBase,
                system,
                parameters,
                source.BlackIre,
                source.LevelAdjust,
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
                source.TestLdfOutputPath)
            {
                SourceSamplesPerDecodeSample = rf.SourceSamplesPerDecodeSample,
                UsesVhsCudaCurrentFft = source.UseVhsCudaFft,
                RestoreVhdCvbsLuma = tbc.RestoreVhdCvbsLuma,
                VhsParamsFileDiagnostics = source.VhsParamsFileDiagnostics
            };
            if (source.EnforceVhsFieldClass
                && VhsInitializationDiagnostics.IsUnsupportedFieldClassCombination(system, parameters.TapeFormat))
            {
                IReadOnlyList<DecodeInitializationDiagnostic> diagnostics =
                    VhsInitializationDiagnostics.Build(source.Command, activeSession);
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

    private static IRfSampleLoader OpenInput(DecodeSessionSourceSettings source, out bool verifiedWrappedInput)
    {
        DecodeSessionInputPlan input = source.Rf.Input;
        string path = source.InputFile;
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
