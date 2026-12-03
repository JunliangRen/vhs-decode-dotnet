using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;
using static VHSDecode.Core.Decode.DecodeOptionValues;

namespace VHSDecode.Core.Decode;

internal readonly record struct TbcFieldPipelineOptions(
    TbcDropoutDetectionOptions Dropout,
    int FieldOrderConfidence,
    HSyncRefineOptions HSyncRefine,
    SyncDetectionOptions SyncDetection,
    ChromaDecodeOptions? Chroma,
    LaserDiscAudioOptions? LaserDiscAudio);

internal readonly record struct TbcFieldPipelineTiming(double FramesPerSecond, double? ActiveVideoStartUs);

internal static class TbcFieldPipelineFactory
{
    internal static TbcFieldDecodePipeline Create(
        string specName,
        string system,
        FormatParameterSet parameters,
        double sampleRateHz,
        int inputBlockCutSamples,
        DecodeFilterSet filters,
        DecodeFilterOptions filterOptions,
        TbcFrameSpec frameSpec,
        TbcFieldRenderer renderer,
        VideoOutputConverter videoOutput,
        TbcFieldPipelineOptions options,
        DecodeExecutionOptions executionOptions,
        Action<string, string> diagnosticLogger,
        TbcFieldPipelineTiming? timing = null)
    {
        bool isVhs = specName == "vhs";
        bool isLaserDisc = specName == "ld";
        bool aggressiveApprox = executionOptions.ApproxPrecision == ApproxPrecision.Aggressive;
        VhsChromaFieldOptions? chromaFieldOptions = null;
        try
        {
            return new TbcFieldDecodePipeline(
                SyncAnalyzer.FromParameters(
                    parameters, sampleRateHz,
                    hsyncToleranceUs: isVhs ? 0.7 : 0.5,
                    equalizingToleranceUs: isVhs ? 0.9 : 0.5),
                renderer,
                videoOutput,
                system,
                options.Dropout,
                filters.RfHighPassOffset,
                options.FieldOrderConfidence,
                LaserDiscAnalogAudioOutputOptions.Create(specName, parameters, filters, frameSpec, options.LaserDiscAudio),
                LaserDiscRfTbcOptions.Create(specName, filters, options.LaserDiscAudio),
                LaserDiscFieldLevels.BuildAgcOptions(specName, parameters, options.LaserDiscAudio),
                options.HSyncRefine,
                options.SyncDetection,
                isLaserDisc,
                isLaserDisc && executionOptions.VerboseVits,
                chromaFieldOptions = VhsChromaFieldOptionsBuilder.Build(
                    system,
                    parameters,
                    frameSpec,
                    options.Chroma,
                    filterOptions,
                    sampleRateHz,
                    renderer.TrackPhaseIre0Offset?.TrackPhase,
                    workerThreads: executionOptions.WorkerThreads,
                    upstreamBehaviorProfile: executionOptions.UpstreamBehaviorProfile,
                    dspBackend: executionOptions.DspBackend,
                    approxProvider: executionOptions.ApproxProvider,
                    useApproximateBurstFit: aggressiveApprox),
                BuildLaserDiscPilotRefineOptions(specName, system, parameters),
                BuildLaserDiscNtscBurstRefineOptions(specName, system, parameters),
                specName,
                decodeVbiData: specName == "cvbs",
                laserDiscRfMetricOptions: LaserDiscFieldLevels.BuildRfMetricOptions(specName, parameters, filters),
                vsyncSerrationDetector: BuildVsyncSerrationDetector(
                    specName, system, parameters, sampleRateHz, options.SyncDetection),
                framesPerSecond: timing?.FramesPerSecond ?? JsonRequiredDouble(parameters.SysParams, "FPS"),
                diagnosticLogger: diagnosticLogger,
                debug: executionOptions.Debug,
                inputBlockCutSamples: inputBlockCutSamples,
                workerThreads: executionOptions.WorkerThreads,
                upstreamBehaviorProfile: executionOptions.UpstreamBehaviorProfile,
                activeVideoStartUs: timing is { } resolvedTiming
                    ? resolvedTiming.ActiveVideoStartUs
                    : ReadActiveVideoStartUs(specName, executionOptions.UpstreamBehaviorProfile, parameters),
                dspBackend: executionOptions.DspBackend,
                useApproxFloat32Sync: aggressiveApprox,
                useApproxFloat32FieldPayloads: aggressiveApprox);
        }
        catch
        {
            // A successfully constructed pipeline takes ownership of the chroma filter.
            VhsChromaFieldOptionsBuilder.DisposeFinalFilterAfterFailure(chromaFieldOptions?.SuperGaussianFinalFilter);
            throw;
        }
    }

    internal static double? ReadActiveVideoStartUs(
        string specName, UpstreamBehaviorProfile profile, FormatParameterSet parameters)
        => specName == "vhs" && profile == UpstreamBehaviorProfile.Current
            ? parameters.SysParams.GetProperty("activeVideoUS").EnumerateArray().First().GetDouble()
            : null;

    private static LaserDiscPilotRefineOptions? BuildLaserDiscPilotRefineOptions(
        string specName, string system, FormatParameterSet parameters)
        => specName == "ld" && FormatCatalog.ParentSystem(system) == "PAL"
            ? new LaserDiscPilotRefineOptions(JsonRequiredDouble(parameters.SysParams, "pilot_mhz"))
            : null;

    private static LaserDiscNtscBurstRefineOptions? BuildLaserDiscNtscBurstRefineOptions(
        string specName, string system, FormatParameterSet parameters)
    {
        bool enabled = specName == "ld"
            ? FormatCatalog.ParentSystem(system) == "NTSC"
            : specName == "cvbs" && FormatCatalog.NormalizeSystem(system) == "NTSC";
        return enabled
            ? new LaserDiscNtscBurstRefineOptions(JsonRequiredDouble(parameters.SysParams, "fsc_mhz"))
            : null;
    }

    private static VsyncSerrationDetector? BuildVsyncSerrationDetector(
        string specName, string system, FormatParameterSet parameters, double sampleRateHz,
        SyncDetectionOptions syncDetectionOptions)
    {
        if (specName != "vhs" || system is "405" or "819")
        {
            return null;
        }

        return new VsyncSerrationDetector(
            sampleRateHz,
            JsonRequiredDouble(parameters.SysParams, "FPS"),
            JsonRequiredDouble(parameters.SysParams, "frame_lines"),
            JsonRequiredDouble(parameters.SysParams, "eqPulseUS"),
            syncDetectionOptions.LevelDetectDivisor);
    }
}
