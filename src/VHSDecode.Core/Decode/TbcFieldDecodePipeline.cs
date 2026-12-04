using System.Runtime.ExceptionServices;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;
using static VHSDecode.Core.Decode.DecodeOptionValues;

namespace VHSDecode.Core.Decode;

public sealed class TbcFieldDecodePipeline : IDisposable
{
    private const int MaximumOutputFirstLine = 4;
    private const int LineLocationLookahead = 10;
    private readonly SyncAnalyzer _syncAnalyzer;
    internal TbcFieldSyncRecovery SyncRecovery { get; }
    internal TbcFieldSynchronizer FieldSynchronizer { get; }
    private readonly TbcFieldRenderer _renderer;
    private readonly VideoOutputConverter _videoOutput;
    private readonly string _system;
    private readonly TbcDropoutDetectionOptions _dropoutOptions;
    internal LaserDiscBurstAnalyzer BurstAnalyzer { get; }
    internal LaserDiscNtscBurstRefiner NtscBurstRefiner { get; }
    private readonly LaserDiscPalPilotRefiner? _laserDiscPalPilotRefiner;
    internal double? LaserDiscPalPilotFrequencyMHz => _laserDiscPalPilotRefiner?.PilotMHz;
    internal double? LaserDiscNtscBurstFrequencyMHz => _lineRefinement.NtscBurstFrequencyMHz;
    internal TbcHSyncRefiner HSyncRefiner { get; }
    private readonly SyncDetectionOptions _syncDetectionOptions;
    private readonly bool _decodeLaserDiscVbi;
    private readonly bool _decodeVbiData;
    private readonly bool _preserveRawMetricSources;
    private readonly VhsChromaFieldOptions? _chromaFieldOptions;
    private readonly VhsFieldChroma _chroma;
    private readonly VsyncSerrationDetector? _vsyncSerrationDetector;
    private readonly VhsSyncDetector? _vhsSyncDetector;
    private readonly VhsVSyncLevelRefiner? _vhsVSyncLevelRefiner;
    private readonly VhsFieldLevelState? _vhsFieldLevelState;
    private readonly UpstreamBehaviorProfile _upstreamBehaviorProfile;
    private readonly bool _useApproxFloat32Sync;
    private readonly bool _useApproxFloat32FieldPayloads;
    private readonly TbcFieldPayloadSettings _payloadSettings;
    private readonly TbcFieldLineRefinement _lineRefinement;
    private readonly TbcLaserDiscFieldData _laserDiscData;
    private readonly TbcFieldPayloadDecode _fieldPayload;
    private readonly string? _decodeType;
    private readonly double? _framesPerSecond;
    private Action<string, string>? _diagnosticLogger;
    private readonly bool _debug;
    private readonly int _inputBlockCutSamples;
    private readonly int _workerThreads;
    private readonly TbcFieldHistory _fieldHistory;

    public TbcFieldDecodePipeline(
        SyncAnalyzer syncAnalyzer,
        TbcFieldRenderer renderer,
        VideoOutputConverter videoOutput,
        string system,
        TbcDropoutDetectionOptions? dropoutOptions = null,
        int rfHighPassOffset = 0,
        int fieldOrderConfidence = 100,
        LaserDiscAnalogAudioOutputOptions? analogAudioOptions = null,
        LaserDiscRfTbcOptions? rfTbcOptions = null,
        LaserDiscAgcOptions? laserDiscAgcOptions = null,
        HSyncRefineOptions? hSyncRefineOptions = null,
        SyncDetectionOptions? syncDetectionOptions = null,
        bool decodeLaserDiscVbi = false,
        bool preserveRawMetricSources = false,
        VhsChromaFieldOptions? chromaFieldOptions = null,
        LaserDiscPilotRefineOptions? laserDiscPilotRefineOptions = null,
        LaserDiscNtscBurstRefineOptions? laserDiscNtscBurstRefineOptions = null,
        string? decodeType = null,
        bool decodeVbiData = false,
        LaserDiscRfMetricOptions? laserDiscRfMetricOptions = null,
        VsyncSerrationDetector? vsyncSerrationDetector = null,
        double? framesPerSecond = null,
        Action<string, string>? diagnosticLogger = null,
        bool debug = false,
        int inputBlockCutSamples = 0,
        int workerThreads = 1,
        UpstreamBehaviorProfile upstreamBehaviorProfile = UpstreamBehaviorProfile.V040,
        double? activeVideoStartUs = null,
        DspBackend dspBackend = DspBackend.Exact,
        bool useApproxFloat32Sync = false,
        bool useApproxFloat32FieldPayloads = false)
    {
        _syncAnalyzer = syncAnalyzer;
        _renderer = renderer;
        _videoOutput = videoOutput;
        _system = system;
        _dropoutOptions = dropoutOptions ?? TbcDropoutDetectionOptions.DefaultDdd;
        var laserDiscLineTiming = new LaserDiscLineTiming(syncAnalyzer.SampleRateMHz, syncAnalyzer.NominalLineLength);
        BurstAnalyzer = new LaserDiscBurstAnalyzer(laserDiscLineTiming, decodeType == "cvbs");
        NtscBurstRefiner = new LaserDiscNtscBurstRefiner(BurstAnalyzer, laserDiscLineTiming);
        var palPhaseDetector = new LaserDiscPalFieldPhaseDetector(BurstAnalyzer);
        var laserDiscLevels = new LaserDiscFieldLevels(
            laserDiscLineTiming, renderer.FrameSpec, system, laserDiscAgcOptions, laserDiscRfMetricOptions);
        _laserDiscPalPilotRefiner = laserDiscPilotRefineOptions is null
            ? null
            : new LaserDiscPalPilotRefiner(syncAnalyzer.SampleRateMHz, syncAnalyzer.NominalLineLength,
                laserDiscPilotRefineOptions.PilotMHz);
        HSyncRefiner = new TbcHSyncRefiner(
            syncAnalyzer, system, hSyncRefineOptions ?? HSyncRefineOptions.Disabled,
            decodeType, upstreamBehaviorProfile, useApproxFloat32Sync);
        _syncDetectionOptions = syncDetectionOptions ?? SyncDetectionOptions.Disabled;
        var fieldGeometry = new TbcFieldGeometry(decodeType, system, syncAnalyzer.NumPulses, renderer.FrameSpec.OutputLineCount);
        SyncRecovery = new TbcFieldSyncRecovery(syncAnalyzer, fieldGeometry,
            renderer.UseCvbsReceiver, decodeLaserDiscVbi, fieldOrderConfidence, _syncDetectionOptions);
        _decodeLaserDiscVbi = decodeLaserDiscVbi;
        _decodeVbiData = decodeLaserDiscVbi || decodeVbiData;
        string parentSystem = FormatCatalog.ParentSystem(system);
        var laserDiscVbi = new LaserDiscFieldVbi(laserDiscLineTiming, videoOutput, parentSystem == "PAL", _decodeVbiData);
        var laserDiscPayload = new LaserDiscFieldPayloadBuilder(
            syncAnalyzer.SampleRateHz,
            syncAnalyzer.NominalLineLength,
            parentSystem == "NTSC",
            fieldGeometry.FieldLines,
            analogAudioOptions,
            rfTbcOptions);
        var dropoutDetector = new TbcFieldDropoutDetector(
            fieldGeometry, renderer.FrameSpec, _dropoutOptions, parentSystem == "PAL",
            syncAnalyzer.SampleRateHz, syncAnalyzer.SampleRateMHz, rfHighPassOffset);
        _preserveRawMetricSources = preserveRawMetricSources;
        _chromaFieldOptions = chromaFieldOptions;
        TbcFieldOutputBufferPool? fieldOutputBufferPool = string.Equals(decodeType, "vhs", StringComparison.Ordinal)
            ? new TbcFieldOutputBufferPool(
                renderer.FrameSpec.FieldSampleCount,
                chromaFieldOptions is null
                    ? null
                    : checked(chromaFieldOptions.OutputLineLength * chromaFieldOptions.OutputLineCount))
            : null;
        _chroma = new VhsFieldChroma(
            renderer, chromaFieldOptions, upstreamBehaviorProfile,
            useApproxFloat32FieldPayloads ? TbcSampleResamplingKernel.CatmullRom4Float32 : TbcSampleResamplingKernel.KaiserSinc16);
        var vhsWavefront = new VhsFieldWavefront(
            renderer, _chroma, SyncRecovery.History, _dropoutOptions, videoOutput,
            decodeType, system, useApproxFloat32FieldPayloads, dropoutDetector.Detect);
        var payloadPreparation = new TbcFieldPayloadPreparation(renderer, useApproxFloat32FieldPayloads);
        var payloadRenderer = new TbcFieldPayloadRenderer(
            renderer, laserDiscLevels, videoOutput, useApproxFloat32FieldPayloads, dropoutDetector.Detect);
        _vsyncSerrationDetector = vsyncSerrationDetector;
        _decodeType = decodeType;
        _upstreamBehaviorProfile = upstreamBehaviorProfile;
        _useApproxFloat32Sync = useApproxFloat32Sync;
        _useApproxFloat32FieldPayloads = useApproxFloat32FieldPayloads;
        if (upstreamBehaviorProfile == UpstreamBehaviorProfile.Current
            && string.Equals(decodeType, "vhs", StringComparison.Ordinal))
        {
            double activeVideoStart = activeVideoStartUs
                ?? throw new ArgumentNullException(nameof(activeVideoStartUs));
            _vhsSyncDetector = new VhsSyncDetector(
                syncAnalyzer.UsecToSamples(syncAnalyzer.HSyncPulseUs),
                syncAnalyzer.UsecToSamples(activeVideoStart - syncAnalyzer.HSyncPulseUs - 2.0),
                checked((int)Math.Round(syncAnalyzer.NominalLineLength, MidpointRounding.ToEven)),
                syncAnalyzer.UsecToSamples(0.22),
                workerThreads,
                parallelizePreciseEdgeScan: DspBackendKernelPolicy.UsesManagedExactSemantics(dspBackend),
                useCompactParallelRadix:
                    DspBackendKernelPolicy.UsesManagedExactSemantics(dspBackend) || useApproxFloat32Sync,
                useWideParallelPreprocessing: DspBackendKernelPolicy.UsesManagedExactSemantics(dspBackend));
            _vhsVSyncLevelRefiner = new VhsVSyncLevelRefiner();
        }

        if (_useApproxFloat32Sync && _vhsSyncDetector is null)
        {
            throw new NotSupportedException(
                "The aggressive Approx float32 sync path requires current VHS sync detection.");
        }

        if (_useApproxFloat32Sync && _syncDetectionOptions.UseFallbackVSync)
        {
            throw new NotSupportedException(
                "The aggressive Approx float32 sync path does not support fallback VSync; no partial fallback was performed.");
        }

        if (_useApproxFloat32FieldPayloads
            && (!_useApproxFloat32Sync
                || _renderer.SampleResamplingKernel
                    != TbcSampleResamplingKernel.CatmullRom4Float32))
        {
            throw new NotSupportedException(
                "The aggressive Approx float32 field payload path requires float32 sync and the Catmull-Rom4 resampler.");
        }

        _framesPerSecond = framesPerSecond is > 0.0 ? framesPerSecond : null;
        _vhsFieldLevelState = string.Equals(decodeType, "vhs", StringComparison.Ordinal)
            ? new VhsFieldLevelState(_framesPerSecond ?? 25.0)
            : null;
        DiagnosticLogger = diagnosticLogger;
        _debug = debug;
        _inputBlockCutSamples = inputBlockCutSamples >= 0
            ? inputBlockCutSamples
            : throw new ArgumentOutOfRangeException(nameof(inputBlockCutSamples));
        _workerThreads = workerThreads >= 0
            ? workerThreads
            : throw new ArgumentOutOfRangeException(nameof(workerThreads));
        FieldSynchronizer = new TbcFieldSynchronizer(
            _syncAnalyzer,
            SyncRecovery,
            HSyncRefiner,
            new TbcFieldSyncSettings(
                _decodeType,
                _system,
                _upstreamBehaviorProfile,
                _syncDetectionOptions,
                _renderer.FrameSpec.OutputLineCount,
                _inputBlockCutSamples,
                _renderer.UseCvbsReceiver,
                CanDeferCvbsOutputConversion,
                _decodeLaserDiscVbi,
                _decodeVbiData,
                _preserveRawMetricSources,
                _useApproxFloat32Sync,
                _useApproxFloat32FieldPayloads,
                _debug),
            _videoOutput,
            renderer.Ire0Adjust,
            _vhsSyncDetector,
            _vhsVSyncLevelRefiner,
            _vsyncSerrationDetector,
            _vhsFieldLevelState,
            _laserDiscPalPilotRefiner);
        FieldSynchronizer.Tracking.DelayedCvbsSyncLevels = renderer.LastCvbsSyncLevels;
        _fieldHistory = new TbcFieldHistory(FieldSynchronizer.Tracking, SyncRecovery.History, _chroma);
        _payloadSettings = new TbcFieldPayloadSettings(
            decodeType, system, upstreamBehaviorProfile, dspBackend, _dropoutOptions, chromaFieldOptions,
            _decodeLaserDiscVbi, _decodeVbiData, preserveRawMetricSources, _vhsSyncDetector is not null, _workerThreads);
        _lineRefinement = new TbcFieldLineRefinement(
            syncAnalyzer, renderer, payloadPreparation, _chroma, decodeType, system, decodeLaserDiscVbi,
            fieldGeometry, _fieldHistory, NtscBurstRefiner, laserDiscNtscBurstRefineOptions);
        _laserDiscData = new TbcLaserDiscFieldData(
            renderer, decodeType, system, _decodeLaserDiscVbi, _decodeVbiData, fieldGeometry, _fieldHistory,
            laserDiscPayload, laserDiscVbi, palPhaseDetector, BurstAnalyzer);
        _fieldPayload = new TbcFieldPayloadDecode(
            _payloadSettings, syncAnalyzer, renderer, videoOutput, payloadPreparation, payloadRenderer,
            vhsWavefront, fieldOutputBufferPool, dropoutDetector,
            laserDiscLevels, _laserDiscData, _chroma, _fieldHistory, FieldSynchronizer);
    }

    public bool HasChromaOutput => _chromaFieldOptions is not null;

    public VhsChromaFieldOptions? ChromaFieldOptions => _chromaFieldOptions;

    public bool DecodesVbiData => _decodeVbiData;

    internal int WorkerThreads => _workerThreads;

    internal bool PreservesRawMetricSources => _preserveRawMetricSources;

    internal bool CanOmitEnvelopeForImmediateLaserDiscField
        => _payloadSettings.CanOmitEnvelopeForImmediateLaserDiscField;

    internal bool CanOverlapOwnedLaserDiscRenderDropout
        => _payloadSettings.CanOverlapOwnedLaserDiscRenderDropout(_renderer);

    internal bool CanOverlapOwnedIppLaserDiscRenderDropout
        => _payloadSettings.CanOverlapOwnedIppLaserDiscRenderDropout(_renderer);

    internal UpstreamBehaviorProfile UpstreamBehaviorProfile => _upstreamBehaviorProfile;

    internal bool CanUseVhsWavefront => _payloadSettings.CanUseVhsWavefront;

    internal bool CurrentVhsVSyncLevelRefinementEnabled
        => _vhsVSyncLevelRefiner is not null
            && !_syncDetectionOptions.UseSavedLevels;

    internal bool UsesApproxFloat32Sync => _useApproxFloat32Sync;

    internal bool UsesApproxFloat32FieldPayloads => _useApproxFloat32FieldPayloads;

    internal TbcSampleResamplingKernel ChromaBurstResamplingKernel
        => _useApproxFloat32FieldPayloads
            ? TbcSampleResamplingKernel.CatmullRom4Float32
            : TbcSampleResamplingKernel.KaiserSinc16;

    internal bool CurrentVhsChromaGroupDelayEnabled => _payloadSettings.CurrentVhsChromaGroupDelayEnabled;

    internal Action<string, string>? DiagnosticLogger
    {
        get => _diagnosticLogger;
        set
        {
            _diagnosticLogger = value;
            _renderer.DiagnosticLogger = value;
        }
    }

    public void Dispose()
        => _chromaFieldOptions?.SuperGaussianFinalFilter?.Dispose();

    internal TbcFieldDecodeState CaptureState() => _fieldHistory.Capture();

    internal int CreatedFieldOutputLumaBufferCount
        => _fieldPayload.CreatedLumaBufferCount;

    internal int RetainedFieldOutputLumaBufferCount
        => _fieldPayload.RetainedLumaBufferCount;

    internal int CreatedFieldOutputChromaBufferCount
        => _fieldPayload.CreatedChromaBufferCount;

    internal int RetainedFieldOutputChromaBufferCount
        => _fieldPayload.RetainedChromaBufferCount;

    internal int CreatedVhsWavefrontChromaWorkspaceCount
        => _fieldPayload.CreatedWavefrontChromaWorkspaceCount;

    internal int RetainedVhsWavefrontChromaWorkspaceCount
        => _fieldPayload.RetainedWavefrontChromaWorkspaceCount;

    internal int CreatedVhsWavefrontVideoWorkspaceCount
        => _fieldPayload.CreatedWavefrontVideoWorkspaceCount;

    internal int RetainedVhsWavefrontVideoWorkspaceCount
        => _fieldPayload.RetainedWavefrontVideoWorkspaceCount;

    internal void RestoreStateForRetry(TbcFieldDecodeState state)
        => _fieldHistory.RestoreForRetry(state);

    internal void ResetAfterSequenceReadFailure(string sessionDecodeType)
    {
        if (sessionDecodeType == "cvbs")
        {
            _fieldHistory.ResetCvbsSync(_renderer.UseCvbsReceiver);
        }
        else if (sessionDecodeType == "ld")
        {
            _fieldHistory.ResetLaserDiscSync();
        }
    }

    internal void ResetForLaserDiscSeekProbe() => _fieldHistory.ResetLaserDiscSync();

    internal void CommitLaserDiscAnalogAudioWrite(TbcDecodedField field, long writtenFieldNumber)
    {
        if (_laserDiscData.HasAnalogAudio)
        {
            _fieldHistory.CommitAnalogAudio(field.StartSample, writtenFieldNumber);
        }
    }

    public static TbcFieldDecodePipeline FromSession(DecodeSession session)
        => CreateConfigured(
            session.Spec.Name,
            session.System,
            session.Parameters,
            session.DecodeSampleRateHz,
            session.BlockCut,
            session.Filters,
            session.FilterOptions,
            session.TbcFrameSpec,
            session.TbcRenderer,
            session.VideoOutput,
            new TbcFieldPipelineOptions(
                session.DropoutOptions,
                session.FieldOrderOptions.Confidence,
                session.HSyncRefineOptions,
                session.SyncDetectionOptions,
                session.ChromaOptions,
                session.LaserDiscAudioOptions),
            session.ExecutionOptions,
            (level, message) => DecodeSessionLogWriter.Append(session, level, message));

    internal static TbcFieldDecodePipeline CreateConfigured(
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

    public int EstimateReadSampleCount(int extraLines = 3)
    {
        if (extraLines < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(extraLines));
        }

        return checked((int)Math.Ceiling(
            (_renderer.FrameSpec.OutputLineCount + MaximumOutputFirstLine + extraLines)
            * _syncAnalyzer.NominalLineLength));
    }

    internal int EstimateVhsPayloadSampleCount()
        => EstimateReadSampleCount(checked(LineLocationLookahead * 2));

    public int EstimateNominalFieldSampleCount()
    {
        if (_framesPerSecond.HasValue)
        {
            return checked((int)(_syncAnalyzer.SampleRateHz / (_framesPerSecond.Value * 2.0)) + 1);
        }

        return checked((int)Math.Ceiling(_renderer.FrameSpec.OutputLineCount * _syncAnalyzer.NominalLineLength));
    }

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

    public static int? CvbsFallbackFieldPhaseId(string? decodeType, string system, int fieldNumber)
    {
        if (decodeType != "cvbs")
        {
            return null;
        }

        string normalized = FormatCatalog.NormalizeSystem(system);
        if (normalized is "PAL_M" or "NLINHA")
        {
            return 0;
        }

        return FormatCatalog.ParentSystem(normalized) == "PAL"
            ? 1 + (fieldNumber % 8)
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

    public TbcDecodedField Decode(RfDecodedSpan span, double? syncThresholdHz = null, int fieldNumber = 0)
        => Decode(
            span,
            syncThresholdHz,
            fieldNumber,
            retainChromaBurstSamples: true);

    private TbcDecodedField Decode(
        RfDecodedSpan span,
        double? syncThresholdHz,
        int fieldNumber,
        bool retainChromaBurstSamples,
        bool usePooledOutputBuffers = false)
    {
        if (!string.Equals(_decodeType, "vhs", StringComparison.Ordinal))
        {
            return DecodeCore(
                span,
                syncThresholdHz,
                fieldNumber,
                new TbcFieldDecodeMode(DeferCvbsOutputConversion: false, retainChromaBurstSamples,
                    UsePooledOutputBuffers: false));
        }

        int effectiveFieldNumber = ResolveVhsFieldNumber(
            _fieldHistory.PreviousVhsFieldNumber,
            _fieldHistory.PreviousVhsFieldReadLocation,
            span.StartSample);
        try
        {
            TbcDecodedField decoded = DecodeCore(
                span,
                syncThresholdHz,
                effectiveFieldNumber,
                new TbcFieldDecodeMode(DeferCvbsOutputConversion: false, retainChromaBurstSamples,
                    usePooledOutputBuffers));
            _fieldHistory.CommitVhsField(span.StartSample, effectiveFieldNumber);
            return decoded;
        }
        catch (TbcFieldDecodeRecoveryException)
        {
            // v0.4.0 passes prevfield=None after an invalid field, restarting
            // the VHS field-number, diagnostic, and color-killer context.
            _fieldHistory.RejectVhsReconstruction();
            throw;
        }
    }

    internal static int ResolveVhsFieldNumber(
        int? previousFieldNumber,
        long? previousReadLocation,
        long readLocation)
    {
        if (!previousFieldNumber.HasValue || !previousReadLocation.HasValue)
        {
            return 0;
        }

        return readLocation > previousReadLocation.Value
            ? checked(previousFieldNumber.Value + 1)
            : previousFieldNumber.Value;
    }

    internal TbcDecodedField DecodeOwnedLaserDiscWithRenderDropoutOverlap(RfDecodedSpan span, int fieldNumber)
        => DecodeCore(
            span,
            syncThresholdHz: null,
            fieldNumber,
            new TbcFieldDecodeMode(DeferCvbsOutputConversion: false, RetainChromaBurstSamples: true,
                UsePooledOutputBuffers: false, OverlapLaserDiscRenderDropout: true));

    internal TbcDecodedField DecodeOwnedIppLaserDiscWithParallelLines(RfDecodedSpan span, int fieldNumber)
        => DecodeCore(
            span,
            syncThresholdHz: null,
            fieldNumber,
            new TbcFieldDecodeMode(DeferCvbsOutputConversion: false, RetainChromaBurstSamples: true,
                UsePooledOutputBuffers: false, OverlapLaserDiscRenderDropout: true, ParallelizeLaserDiscLines: true));

    internal TbcDecodedField DecodeForSequence(RfDecodedSpan span, int fieldNumber)
        => DecodeCore(
            span,
            syncThresholdHz: null,
            fieldNumber,
            new TbcFieldDecodeMode(DeferCvbsOutputConversion: true, RetainChromaBurstSamples: true,
                UsePooledOutputBuffers: false));

    internal TbcDecodedField DecodeVhsForSequence(
        RfDecodedSpan span,
        int fieldNumber,
        bool retainChromaBurstSamples,
        bool usePooledOutputBuffers = false)
        => Decode(
            span,
            syncThresholdHz: null,
            fieldNumber,
            retainChromaBurstSamples,
            usePooledOutputBuffers);

    internal PendingVhsField BeginDecodeVhsForSequence(
        RfDecodedSpan span,
        int fieldNumber,
        bool usePooledOutputBuffers = true)
    {
        int effectiveFieldNumber = ResolveVhsFieldNumber(
            _fieldHistory.PreviousVhsFieldNumber,
            _fieldHistory.PreviousVhsFieldReadLocation,
            span.StartSample);
        try
        {
            TbcFieldDecodeStart started = StartDecodeCore(
                span,
                syncThresholdHz: null,
                effectiveFieldNumber,
                new TbcFieldDecodeMode(DeferCvbsOutputConversion: false, RetainChromaBurstSamples: false,
                    usePooledOutputBuffers, DeferVhsTail: true));
            _fieldHistory.CommitVhsField(span.StartSample, effectiveFieldNumber);
            if (started.PendingField is { } pending)
            {
                return pending;
            }

            TbcDecodedField completed = started.CompletedField
                ?? throw new InvalidOperationException("VHS field decode did not produce a result.");
            return new PendingVhsField(
                completed.StartSample,
                completed.NextFieldOffsetSamples,
                () => completed);
        }
        catch (TbcFieldDecodeRecoveryException)
        {
            _fieldHistory.RejectVhsReconstruction();
            throw;
        }
    }

    internal bool CanDeferCvbsOutputConversion
        => string.Equals(_decodeType, "cvbs", StringComparison.Ordinal)
            && _syncDetectionOptions.CvbsAutoSync
            && _renderer.CvbsClampAgc is null
            && !_renderer.UseCvbsReceiver;

    internal VideoOutputConverter CurrentCvbsOutputConverter
    {
        get => FieldSynchronizer.Tracking.CurrentCvbsOutputConverter;
        set => FieldSynchronizer.Tracking.CurrentCvbsOutputConverter = value;
    }

    private TbcDecodedField DecodeCore(
        RfDecodedSpan span,
        double? syncThresholdHz,
        int fieldNumber,
        TbcFieldDecodeMode mode)
        => StartDecodeCore(span, syncThresholdHz, fieldNumber, mode).CompletedField!;

    private TbcFieldDecodeStart StartDecodeCore(
        RfDecodedSpan span,
        double? syncThresholdHz,
        int fieldNumber,
        TbcFieldDecodeMode mode)
    {
        RfBlockStreamDecoder.VhsPayloadMaterializer? deferredVhsPayload = span.DeferredVhsPayload;
        _ = deferredVhsPayload?.BeginMaterialization();
        try
        {
            TbcFieldDecodeStart started = StartDecodeCoreAfterPayloadStart(span, syncThresholdHz, fieldNumber, mode);
            return mode.DeferVhsTail ? started : TbcFieldDecodeStart.Completed(started.Complete());
        }
        catch
        {
            deferredVhsPayload?.EnsurePayloadMaterialized();
            throw;
        }
    }

    private TbcFieldDecodeStart StartDecodeCoreAfterPayloadStart(
        RfDecodedSpan span,
        double? syncThresholdHz,
        int fieldNumber,
        TbcFieldDecodeMode mode)
    {
        (double SyncLevel, double BlankLevel)? previouslyRenderedCvbsLevels = _renderer.LastCvbsSyncLevels;
        SyncPreparedSpan prepared = PrepareSyncSpan(span, syncThresholdHz);
        TbcFieldDecodeStart decoded;
        try
        {
            decoded = DecodePrepared(prepared, fieldNumber,
                mode with { DeferCvbsOutputConversion = mode.DeferCvbsOutputConversion && CanDeferCvbsOutputConversion });
        }
        catch (InvalidOperationException ex) when (prepared.UsedSavedLevels && IsSyncLocationFailure(ex))
        {
            _diagnosticLogger?.Invoke("DEBUG", "Search for pulses failed, re-checking levels");
            SyncPreparedSpan retried = PrepareSyncSpan(
                span,
                syncThresholdHz,
                allowSavedLevels: false,
                fallbackToSavedLevels: false);
            decoded = DecodePrepared(retried, fieldNumber,
                mode with { DeferCvbsOutputConversion = mode.DeferCvbsOutputConversion && CanDeferCvbsOutputConversion });
        }

        if (_syncDetectionOptions.CvbsAutoSync && _renderer.CvbsClampAgc is not null)
        {
            // Upstream starts the next field before downscaling the current one,
            // so a clamp measurement is first visible to the following decode.
            FieldSynchronizer.Tracking.DelayedCvbsSyncLevels = previouslyRenderedCvbsLevels;
        }

        return decoded;
    }

    private TbcFieldDecodeStart DecodePrepared(
        SyncPreparedSpan prepared,
        int fieldNumber,
        TbcFieldDecodeMode mode)
    {
        TbcReconstructedField reconstructed = FieldSynchronizer.Reconstruct(
            prepared,
            fieldNumber,
            mode.ParallelizeLaserDiscLines,
            _fieldHistory.LaserDiscAgcConverter,
            _fieldHistory.PreviousLaserDiscSkipCheckScore,
            _fieldHistory.PreviousVhsFieldNumber.HasValue,
            _diagnosticLogger);
        TbcFieldLineGeometry lines = _lineRefinement.Refine(reconstructed, mode.ParallelizeLaserDiscLines);
        return _fieldPayload.Start(prepared, reconstructed, lines, fieldNumber, mode, _diagnosticLogger);
    }

    internal static int RequiredLinearVhsRenderPayloadSampleCount(
        int availableSampleCount,
        IReadOnlyList<double> lineLocations,
        int firstLine,
        int lineCount,
        double sourcePositionShift)
        => TbcFieldPayloadPreparation.RequiredLinearVhsRenderPayloadSampleCount(
            availableSampleCount, lineLocations, firstLine, lineCount, sourcePositionShift);

    private static bool IsSyncLocationFailure(InvalidOperationException ex)
    {
        string message = ex.Message;
        return message.Contains("No sync pulses", StringComparison.Ordinal)
            || message.Contains("No classified sync pulses", StringComparison.Ordinal)
            || message.Contains("No HSYNC pulse", StringComparison.Ordinal)
            || message.Contains("No valid line locations", StringComparison.Ordinal);
    }

    internal double[] RenderLineLocations(LineLocationResult lineLocations, int outputFirstLine)
        => _lineRefinement.RenderLineLocations(lineLocations, outputFirstLine);

    internal SyncPreparedSpan PrepareSyncSpan(
        RfDecodedSpan span,
        double? explicitThreshold,
        bool allowSavedLevels = true,
        bool fallbackToSavedLevels = true)
        => FieldSynchronizer.LevelAcquisition.PrepareSpan(
            span, explicitThreshold, _fieldHistory.LaserDiscAgcConverter, _diagnosticLogger, allowSavedLevels, fallbackToSavedLevels);

    internal int? DetermineLaserDiscPalFieldPhase(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        bool? isFirstField,
        double? medianBurstIre,
        VideoOutputConverter converter)
        => _laserDiscData.DetermineLaserDiscPalFieldPhase(span, lineLocations, isFirstField, medianBurstIre, converter);

    internal double? ComputeLaserDiscPalBurstLevel(
        ReadOnlySpan<double> video,
        IReadOnlyList<double> lineLocations,
        int line,
        double hzIre)
        => BurstAnalyzer.ComputePalBurstLevel(video, lineLocations, line, hzIre);

    internal (LineLocationResult LineLocations, int? FieldPhaseId) RefineLaserDiscNtscLineLocationsFromBurst(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        bool? isFirstField,
        VideoOutputConverter converter,
        bool parallelizeLaserDiscLines = false)
        => _lineRefinement.RefineLaserDiscNtscLineLocationsFromBurst(
            span, lineLocations, isFirstField, converter, parallelizeLaserDiscLines);

    internal double? ComputeLaserDiscMedianBurstIre(
        ReadOnlySpan<double> video,
        IReadOnlyList<double> lineLocations,
        bool? isFirstField,
        VideoOutputConverter converter)
        => _laserDiscData.ComputeLaserDiscMedianBurstIre(video, lineLocations, isFirstField, converter);

    internal short[]? DownscaleAnalogAudio(
        LaserDiscAnalogAudioBlock? audio,
        IReadOnlyList<double> lineLocations,
        int fieldLineCount,
        long fieldStartSample,
        int decodedFieldNumber,
        bool? isFirstField)
        => _laserDiscData.DownscaleAnalogAudio(
            audio, lineLocations, fieldLineCount, fieldStartSample, decodedFieldNumber, isFirstField, _diagnosticLogger);

    internal static float MeanAudioFloat32(ReadOnlySpan<double> values)
        => LaserDiscFieldPayloadBuilder.MeanAudioFloat32(values);

    internal static (int Start, int End) GetLaserDiscDropoutSampleRange(
        IReadOnlyList<double> lineLocations,
        int startLine,
        int endLine,
        int sampleCount)
        => TbcFieldDropoutDetector.GetLaserDiscDropoutSampleRange(lineLocations, startLine, endLine, sampleCount);

    private static double MaxAbsCentered(ReadOnlySpan<double> values, double mean)
    {
        double maximum = double.NegativeInfinity;
        for (int i = 0; i < values.Length; i++)
        {
            maximum = Math.Max(maximum, Math.Abs(values[i] - mean));
        }

        return maximum;
    }
}
