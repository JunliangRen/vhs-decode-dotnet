using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed record TbcFieldDecodeState(
    (double SyncLevel, double BlankLevel)? LastDetectedSyncLevels,
    bool VhsLineLocationIssues,
    (double SyncLevel, double BlankLevel)? DelayedCvbsSyncLevels,
    VideoOutputConverter CurrentCvbsOutputConverter,
    VideoOutputConverter CurrentVhsVideoOutput,
    long? PreviousAnalogAudioStartSample,
    long PreviousAnalogAudioFieldNumber,
    VhsFieldChromaState Chroma,
    VideoOutputConverter? LaserDiscAgcConverter,
    VideoOutputConverter? LaserDiscSyncConverter,
    TbcFieldSyncSnapshot SyncHistory,
    double LaserDiscNtscPhaseAdjustMedian,
    int? PreviousLaserDiscPalFieldPhaseId,
    IReadOnlyDictionary<int, double>? PreviousLaserDiscPalPhaseAdjustments,
    int PreviousLaserDiscSkipCheckScore,
    bool VhsPulseSearchInitialized = false,
    int? PreviousVhsFieldNumber = null,
    long? PreviousVhsFieldReadLocation = null);

public sealed class TbcFieldDecodePipeline : IDisposable
{
    private const int MaximumOutputFirstLine = 4;
    private const int LineLocationLookahead = 10;
    private const int VhsChromaPhaseAnalysisFirstLine = 1;
    private const int VhsWavefrontWorkspaceCapacity = 2;
    private readonly SyncAnalyzer _syncAnalyzer;
    internal TbcFieldSyncRecovery SyncRecovery { get; }
    internal TbcFieldSynchronizer FieldSynchronizer { get; }
    private readonly TbcFieldRenderer _renderer;
    private readonly VideoOutputConverter _videoOutput;
    private readonly string _system;
    private readonly TbcDropoutDetectionOptions _dropoutOptions;
    private readonly int _rfHighPassOffset;
    private readonly LaserDiscAnalogAudioOutputOptions? _analogAudioOptions;
    private readonly LaserDiscRfTbcOptions? _rfTbcOptions;
    private readonly LaserDiscFieldLevels _laserDiscFieldLevels;
    private readonly LaserDiscPalFieldPhaseDetector _laserDiscPalFieldPhaseDetector;
    internal LaserDiscBurstAnalyzer BurstAnalyzer { get; }
    internal LaserDiscNtscBurstRefiner NtscBurstRefiner { get; }
    private readonly LaserDiscPalPilotRefiner? _laserDiscPalPilotRefiner;
    internal double? LaserDiscPalPilotFrequencyMHz => _laserDiscPalPilotRefiner?.PilotMHz;
    private readonly LaserDiscNtscBurstRefineOptions? _laserDiscNtscBurstRefineOptions;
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
    private readonly DspBackend _dspBackend;
    private readonly bool _useApproxFloat32Sync;
    private readonly bool _useApproxFloat32FieldPayloads;
    private readonly ExactLengthDoubleWorkspaceCache _chromaFieldResamplingWorkspaces = new(1);
    private readonly TbcFieldPayloadRenderer _payloadRenderer;
    private readonly ExactLengthDoubleWorkspacePool _vhsWavefrontChromaWorkspaces =
        new(VhsWavefrontWorkspaceCapacity);
    private readonly VhsFieldWavefront _vhsWavefront;
    private readonly TbcFieldOutputBufferPool? _fieldOutputBufferPool;
    private readonly string? _decodeType;
    private readonly double? _framesPerSecond;
    private Action<string, string>? _diagnosticLogger;
    private readonly bool _debug;
    private readonly int _inputBlockCutSamples;
    private readonly int _workerThreads;
    private long? _previousAnalogAudioStartSample;
    private long _previousAnalogAudioFieldNumber;
    private VideoOutputConverter? _laserDiscAgcConverter;
    private double _laserDiscNtscPhaseAdjustMedian;
    private int? _previousLaserDiscPalFieldPhaseId;
    private IReadOnlyDictionary<int, double>? _previousLaserDiscPalPhaseAdjustments;
    private int _previousLaserDiscSkipCheckScore;
    private int? _previousVhsFieldNumber;
    private long? _previousVhsFieldReadLocation;

    private sealed record FieldDecodeStart(
        TbcDecodedField? CompletedField,
        PendingVhsField? PendingField)
    {
        internal static FieldDecodeStart Completed(TbcDecodedField field)
            => new(field, null);

        internal static FieldDecodeStart Pending(PendingVhsField field)
            => new(null, field);

        internal TbcDecodedField Complete()
            => CompletedField ?? PendingField?.Complete()
                ?? throw new InvalidOperationException("Field decode did not produce a result.");
    }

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
        _rfHighPassOffset = rfHighPassOffset;
        _analogAudioOptions = analogAudioOptions;
        _rfTbcOptions = rfTbcOptions;
        var laserDiscLineTiming = new LaserDiscLineTiming(syncAnalyzer.SampleRateMHz, syncAnalyzer.NominalLineLength);
        BurstAnalyzer = new LaserDiscBurstAnalyzer(laserDiscLineTiming, decodeType == "cvbs");
        NtscBurstRefiner = new LaserDiscNtscBurstRefiner(BurstAnalyzer, laserDiscLineTiming);
        _laserDiscPalFieldPhaseDetector = new LaserDiscPalFieldPhaseDetector(BurstAnalyzer);
        _laserDiscFieldLevels = new LaserDiscFieldLevels(
            laserDiscLineTiming, renderer.FrameSpec, system, laserDiscAgcOptions, laserDiscRfMetricOptions);
        _laserDiscPalPilotRefiner = laserDiscPilotRefineOptions is null
            ? null
            : new LaserDiscPalPilotRefiner(syncAnalyzer.SampleRateMHz, syncAnalyzer.NominalLineLength,
                laserDiscPilotRefineOptions.PilotMHz);
        HSyncRefiner = new TbcHSyncRefiner(
            syncAnalyzer, system, hSyncRefineOptions ?? HSyncRefineOptions.Disabled,
            decodeType, upstreamBehaviorProfile, useApproxFloat32Sync);
        _syncDetectionOptions = syncDetectionOptions ?? SyncDetectionOptions.Disabled;
        SyncRecovery = new TbcFieldSyncRecovery(syncAnalyzer, decodeType, system, renderer.FrameSpec.OutputLineCount,
            renderer.UseCvbsReceiver, decodeLaserDiscVbi, fieldOrderConfidence, _syncDetectionOptions);
        _decodeLaserDiscVbi = decodeLaserDiscVbi;
        _decodeVbiData = decodeLaserDiscVbi || decodeVbiData;
        _preserveRawMetricSources = preserveRawMetricSources;
        _chromaFieldOptions = chromaFieldOptions;
        _fieldOutputBufferPool = string.Equals(decodeType, "vhs", StringComparison.Ordinal)
            ? new TbcFieldOutputBufferPool(
                renderer.FrameSpec.FieldSampleCount,
                chromaFieldOptions is null
                    ? null
                    : checked(chromaFieldOptions.OutputLineLength * chromaFieldOptions.OutputLineCount))
            : null;
        _chroma = new VhsFieldChroma(
            renderer, chromaFieldOptions, upstreamBehaviorProfile,
            useApproxFloat32FieldPayloads ? TbcSampleResamplingKernel.CatmullRom4Float32 : TbcSampleResamplingKernel.KaiserSinc16);
        _vhsWavefront = new VhsFieldWavefront(
            renderer, _chroma, SyncRecovery.History, _dropoutOptions, videoOutput,
            decodeType, system, useApproxFloat32FieldPayloads, DetectDropouts);
        _payloadRenderer = new TbcFieldPayloadRenderer(
            renderer, _laserDiscFieldLevels, videoOutput, useApproxFloat32FieldPayloads, DetectDropouts);
        _laserDiscNtscBurstRefineOptions = laserDiscNtscBurstRefineOptions;
        _vsyncSerrationDetector = vsyncSerrationDetector;
        _decodeType = decodeType;
        _upstreamBehaviorProfile = upstreamBehaviorProfile;
        _dspBackend = dspBackend;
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
            _laserDiscPalPilotRefiner)
        {
            DelayedCvbsSyncLevels = renderer.LastCvbsSyncLevels
        };
    }

    public bool HasChromaOutput => _chromaFieldOptions is not null;

    public VhsChromaFieldOptions? ChromaFieldOptions => _chromaFieldOptions;

    public bool DecodesVbiData => _decodeVbiData;

    internal int WorkerThreads => _workerThreads;

    internal bool PreservesRawMetricSources => _preserveRawMetricSources;

    internal bool CanOmitEnvelopeForImmediateLaserDiscField
        => string.Equals(_decodeType, "ld", StringComparison.Ordinal)
            && !_preserveRawMetricSources
            && _dropoutOptions is
            {
                Enabled: true,
                Mode: TbcDropoutDetectionMode.LaserDiscDemod
            };

    internal bool CanOverlapOwnedLaserDiscRenderDropout
        => _dspBackend == DspBackend.Exact && HasOwnedLaserDiscRenderDropoutGeometry;

    internal bool CanOverlapOwnedIppLaserDiscRenderDropout
        => _dspBackend == DspBackend.IppFast && _upstreamBehaviorProfile == UpstreamBehaviorProfile.V040
            && HasOwnedLaserDiscRenderDropoutGeometry;

    private bool HasOwnedLaserDiscRenderDropoutGeometry
        => _system == "NTSC" && _workerThreads == 4 && CanOmitEnvelopeForImmediateLaserDiscField
            && _renderer.CanConvertPreparedFieldDirectly()
            && _renderer.SampleResamplingKernel == TbcSampleResamplingKernel.KaiserSinc16;

    internal UpstreamBehaviorProfile UpstreamBehaviorProfile => _upstreamBehaviorProfile;

    internal bool CanUseVhsWavefront
        => _upstreamBehaviorProfile != UpstreamBehaviorProfile.Current
            || !DspBackendKernelPolicy.UsesManagedExactSemantics(_dspBackend);

    internal bool CurrentVhsVSyncLevelRefinementEnabled
        => _vhsVSyncLevelRefiner is not null
            && !_syncDetectionOptions.UseSavedLevels;

    internal bool UsesApproxFloat32Sync => _useApproxFloat32Sync;

    internal bool UsesApproxFloat32FieldPayloads => _useApproxFloat32FieldPayloads;

    internal TbcSampleResamplingKernel ChromaBurstResamplingKernel
        => _useApproxFloat32FieldPayloads
            ? TbcSampleResamplingKernel.CatmullRom4Float32
            : TbcSampleResamplingKernel.KaiserSinc16;

    internal bool CurrentVhsChromaGroupDelayEnabled
        => _upstreamBehaviorProfile == UpstreamBehaviorProfile.Current
            && string.Equals(_decodeType, "vhs", StringComparison.Ordinal)
            && _chromaFieldOptions is not null;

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

    internal TbcFieldDecodeState CaptureState()
    {
        return new TbcFieldDecodeState(
            FieldSynchronizer.LastDetectedSyncLevels,
            FieldSynchronizer.VhsLineLocationIssues,
            FieldSynchronizer.DelayedCvbsSyncLevels,
            CurrentCvbsOutputConverter,
            FieldSynchronizer.CurrentVhsVideoOutput,
            _previousAnalogAudioStartSample,
            _previousAnalogAudioFieldNumber,
            _chroma.Capture(),
            _laserDiscAgcConverter,
            FieldSynchronizer.LaserDiscSyncConverter,
            SyncRecovery.History.Capture(),
            _laserDiscNtscPhaseAdjustMedian,
            _previousLaserDiscPalFieldPhaseId,
            _previousLaserDiscPalPhaseAdjustments,
            _previousLaserDiscSkipCheckScore,
            FieldSynchronizer.VhsPulseSearchInitialized,
            _previousVhsFieldNumber,
            _previousVhsFieldReadLocation);
    }

    internal int CreatedFieldOutputLumaBufferCount
        => _fieldOutputBufferPool?.CreatedLumaBufferCount ?? 0;

    internal int RetainedFieldOutputLumaBufferCount
        => _fieldOutputBufferPool?.RetainedLumaBufferCount ?? 0;

    internal int CreatedFieldOutputChromaBufferCount
        => _fieldOutputBufferPool?.CreatedChromaBufferCount ?? 0;

    internal int RetainedFieldOutputChromaBufferCount
        => _fieldOutputBufferPool?.RetainedChromaBufferCount ?? 0;

    internal int CreatedVhsWavefrontChromaWorkspaceCount
        => _vhsWavefrontChromaWorkspaces.CreatedCount;

    internal int RetainedVhsWavefrontChromaWorkspaceCount
        => _vhsWavefrontChromaWorkspaces.RetainedCount;

    internal int CreatedVhsWavefrontVideoWorkspaceCount
        => _vhsWavefront.CreatedVideoWorkspaceCount;

    internal int RetainedVhsWavefrontVideoWorkspaceCount
        => _vhsWavefront.RetainedVideoWorkspaceCount;

    internal void RestoreStateForRetry(TbcFieldDecodeState state)
    {
        VideoOutputConverter? adjustedAgcConverter = _laserDiscAgcConverter;
        FieldSynchronizer.LastDetectedSyncLevels = state.LastDetectedSyncLevels;
        FieldSynchronizer.VhsLineLocationIssues = state.VhsLineLocationIssues;
        FieldSynchronizer.DelayedCvbsSyncLevels = state.DelayedCvbsSyncLevels;
        CurrentCvbsOutputConverter = state.CurrentCvbsOutputConverter;
        FieldSynchronizer.CurrentVhsVideoOutput = state.CurrentVhsVideoOutput;
        _previousAnalogAudioStartSample = state.PreviousAnalogAudioStartSample;
        _previousAnalogAudioFieldNumber = state.PreviousAnalogAudioFieldNumber;
        _chroma.Restore(state.Chroma);
        _laserDiscAgcConverter = adjustedAgcConverter ?? state.LaserDiscAgcConverter;
        FieldSynchronizer.LaserDiscSyncConverter = state.LaserDiscSyncConverter;
        SyncRecovery.History.Restore(state.SyncHistory);
        _laserDiscNtscPhaseAdjustMedian = state.LaserDiscNtscPhaseAdjustMedian;
        _previousLaserDiscPalFieldPhaseId = state.PreviousLaserDiscPalFieldPhaseId;
        _previousLaserDiscPalPhaseAdjustments = state.PreviousLaserDiscPalPhaseAdjustments;
        _previousLaserDiscSkipCheckScore = state.PreviousLaserDiscSkipCheckScore;
        FieldSynchronizer.VhsPulseSearchInitialized = state.VhsPulseSearchInitialized;
        _previousVhsFieldNumber = state.PreviousVhsFieldNumber;
        _previousVhsFieldReadLocation = state.PreviousVhsFieldReadLocation;
    }

    internal void DiscardCvbsPreviousFieldContextAfterRecovery()
    {
        SyncRecovery.History.DiscardCvbsContext(_renderer.UseCvbsReceiver);
        _laserDiscNtscPhaseAdjustMedian = 0.0;
        _previousLaserDiscPalFieldPhaseId = null;
        _previousLaserDiscPalPhaseAdjustments = null;
        _previousLaserDiscSkipCheckScore = 0;
    }

    internal void DiscardLaserDiscPreviousFieldContextAfterRecovery()
    {
        SyncRecovery.History.DiscardLaserDiscContext();
        _laserDiscNtscPhaseAdjustMedian = 0.0;
        _previousLaserDiscPalFieldPhaseId = null;
        _previousLaserDiscPalPhaseAdjustments = null;
        _previousLaserDiscSkipCheckScore = 0;
    }

    internal void CommitLaserDiscAnalogAudioWrite(TbcDecodedField field, long writtenFieldNumber)
    {
        if (_analogAudioOptions is null)
        {
            return;
        }

        _previousAnalogAudioStartSample = field.StartSample;
        _previousAnalogAudioFieldNumber = writtenFieldNumber;
    }

    public static TbcFieldDecodePipeline FromSession(DecodeSession session)
    {
        return new TbcFieldDecodePipeline(
            SyncAnalyzer.FromParameters(
                session.Parameters,
                session.DecodeSampleRateHz,
                hsyncToleranceUs: session.Spec.Name == "vhs" ? 0.7 : 0.5,
                equalizingToleranceUs: session.Spec.Name == "vhs" ? 0.9 : 0.5),
            session.TbcRenderer,
            session.VideoOutput,
            session.System,
            session.DropoutOptions,
            session.Filters.RfHighPassOffset,
            session.FieldOrderOptions.Confidence,
            LaserDiscAnalogAudioOutputOptions.Create(
                session.Spec.Name, session.Parameters, session.Filters, session.TbcFrameSpec, session.LaserDiscAudioOptions),
            LaserDiscRfTbcOptions.Create(session.Spec.Name, session.Filters, session.LaserDiscAudioOptions),
            LaserDiscFieldLevels.BuildAgcOptions(session.Spec.Name, session.Parameters, session.LaserDiscAudioOptions),
            session.HSyncRefineOptions,
            session.SyncDetectionOptions,
            session.Spec.Name == "ld",
            session.Spec.Name == "ld" && session.ExecutionOptions.VerboseVits,
            BuildChromaFieldOptions(
                session.System,
                session.Parameters,
                session.TbcFrameSpec,
                session.ChromaOptions,
                session.FilterOptions,
                session.DecodeSampleRateHz,
                session.TbcRenderer.TrackPhaseIre0Offset?.TrackPhase,
                workerThreads: session.ExecutionOptions.WorkerThreads,
                upstreamBehaviorProfile:
                    session.ExecutionOptions.UpstreamBehaviorProfile,
                dspBackend: session.ExecutionOptions.DspBackend,
                approxProvider: session.ExecutionOptions.ApproxProvider,
                useApproximateBurstFit:
                    session.ExecutionOptions.ApproxPrecision == ApproxPrecision.Aggressive),
            BuildLaserDiscPilotRefineOptions(session.Spec.Name, session.System, session.Parameters),
            BuildLaserDiscNtscBurstRefineOptions(session.Spec.Name, session.System, session.Parameters),
            session.Spec.Name,
            decodeVbiData: session.Spec.Name == "cvbs",
            laserDiscRfMetricOptions: LaserDiscFieldLevels.BuildRfMetricOptions(
                session.Spec.Name,
                session.Parameters,
                session.Filters),
            vsyncSerrationDetector: BuildVsyncSerrationDetector(
                session.Spec.Name,
                session.System,
                session.Parameters,
                session.DecodeSampleRateHz,
                session.SyncDetectionOptions),
            framesPerSecond: JsonDouble(session.Parameters.SysParams, "FPS"),
            diagnosticLogger: (level, message) => DecodeSessionLogWriter.Append(session, level, message),
            debug: session.ExecutionOptions.Debug,
            inputBlockCutSamples: session.BlockCut,
            workerThreads: session.ExecutionOptions.WorkerThreads,
            upstreamBehaviorProfile: session.ExecutionOptions.UpstreamBehaviorProfile,
            activeVideoStartUs: session.Spec.Name == "vhs"
                && session.ExecutionOptions.UpstreamBehaviorProfile == UpstreamBehaviorProfile.Current
                    ? session.Parameters.SysParams
                        .GetProperty("activeVideoUS")
                        .EnumerateArray()
                        .First()
                        .GetDouble()
                    : null,
            dspBackend: session.ExecutionOptions.DspBackend,
            useApproxFloat32Sync:
                session.ExecutionOptions.ApproxPrecision == ApproxPrecision.Aggressive,
            useApproxFloat32FieldPayloads:
                session.ExecutionOptions.ApproxPrecision == ApproxPrecision.Aggressive);
    }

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


    internal static LaserDiscPilotRefineOptions? BuildLaserDiscPilotRefineOptions(
        string specName,
        string system,
        FormatParameterSet parameters)
    {
        return specName == "ld" && FormatCatalog.ParentSystem(system) == "PAL"
            ? new LaserDiscPilotRefineOptions(JsonDouble(parameters.SysParams, "pilot_mhz"))
            : null;
    }

    internal static LaserDiscNtscBurstRefineOptions? BuildLaserDiscNtscBurstRefineOptions(
        string specName,
        string system,
        FormatParameterSet parameters)
    {
        bool enabled = specName == "ld"
            ? FormatCatalog.ParentSystem(system) == "NTSC"
            : specName == "cvbs" && FormatCatalog.NormalizeSystem(system) == "NTSC";
        return enabled
            ? new LaserDiscNtscBurstRefineOptions(JsonDouble(parameters.SysParams, "fsc_mhz"))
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

    internal static VsyncSerrationDetector? BuildVsyncSerrationDetector(
        string specName,
        string system,
        FormatParameterSet parameters,
        double sampleRateHz,
        SyncDetectionOptions syncDetectionOptions)
    {
        if (specName != "vhs" || system is "405" or "819")
        {
            return null;
        }

        return new VsyncSerrationDetector(
            sampleRateHz,
            JsonDouble(parameters.SysParams, "FPS"),
            JsonDouble(parameters.SysParams, "frame_lines"),
            JsonDouble(parameters.SysParams, "eqPulseUS"),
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
                deferCvbsOutputConversion: false,
                retainChromaBurstSamples,
                usePooledOutputBuffers: false);
        }

        int effectiveFieldNumber = ResolveVhsFieldNumber(
            _previousVhsFieldNumber,
            _previousVhsFieldReadLocation,
            span.StartSample);
        try
        {
            TbcDecodedField decoded = DecodeCore(
                span,
                syncThresholdHz,
                effectiveFieldNumber,
                deferCvbsOutputConversion: false,
                retainChromaBurstSamples,
                usePooledOutputBuffers);
            _previousVhsFieldNumber = effectiveFieldNumber;
            _previousVhsFieldReadLocation = span.StartSample;
            return decoded;
        }
        catch (TbcFieldDecodeRecoveryException)
        {
            // v0.4.0 passes prevfield=None after an invalid field, restarting
            // the VHS field-number, diagnostic, and color-killer context.
            _previousVhsFieldNumber = null;
            _previousVhsFieldReadLocation = null;
            _chroma.ResetBurstDetection();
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
            deferCvbsOutputConversion: false,
            retainChromaBurstSamples: true,
            usePooledOutputBuffers: false,
            overlapLaserDiscRenderDropout: true);

    internal TbcDecodedField DecodeOwnedIppLaserDiscWithParallelLines(RfDecodedSpan span, int fieldNumber)
        => DecodeCore(
            span,
            syncThresholdHz: null,
            fieldNumber,
            deferCvbsOutputConversion: false,
            retainChromaBurstSamples: true,
            usePooledOutputBuffers: false,
            overlapLaserDiscRenderDropout: true,
            parallelizeLaserDiscLines: true);

    internal TbcDecodedField DecodeForSequence(RfDecodedSpan span, int fieldNumber)
        => DecodeCore(
            span,
            syncThresholdHz: null,
            fieldNumber,
            deferCvbsOutputConversion: true,
            retainChromaBurstSamples: true,
            usePooledOutputBuffers: false);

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
            _previousVhsFieldNumber,
            _previousVhsFieldReadLocation,
            span.StartSample);
        try
        {
            FieldDecodeStart started = BeginDecodeCore(
                span,
                syncThresholdHz: null,
                effectiveFieldNumber,
                retainChromaBurstSamples: false,
                usePooledOutputBuffers);
            _previousVhsFieldNumber = effectiveFieldNumber;
            _previousVhsFieldReadLocation = span.StartSample;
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
            _previousVhsFieldNumber = null;
            _previousVhsFieldReadLocation = null;
            _chroma.ResetBurstDetection();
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
        get => FieldSynchronizer.CurrentCvbsOutputConverter;
        set => FieldSynchronizer.CurrentCvbsOutputConverter = value;
    }

    private TbcDecodedField DecodeCore(
        RfDecodedSpan span,
        double? syncThresholdHz,
        int fieldNumber,
        bool deferCvbsOutputConversion,
        bool retainChromaBurstSamples,
        bool usePooledOutputBuffers,
        bool overlapLaserDiscRenderDropout = false,
        bool parallelizeLaserDiscLines = false)
    {
        RfBlockStreamDecoder.VhsPayloadMaterializer? deferredVhsPayload = span.DeferredVhsPayload;
        _ = deferredVhsPayload?.BeginMaterialization();
        try
        {
            return DecodeCoreAfterPayloadStart(
                span,
                syncThresholdHz,
                fieldNumber,
                deferCvbsOutputConversion,
                retainChromaBurstSamples,
                usePooledOutputBuffers,
                overlapLaserDiscRenderDropout,
                parallelizeLaserDiscLines);
        }
        catch
        {
            deferredVhsPayload?.EnsurePayloadMaterialized();
            throw;
        }
    }

    private FieldDecodeStart BeginDecodeCore(
        RfDecodedSpan span,
        double? syncThresholdHz,
        int fieldNumber,
        bool retainChromaBurstSamples,
        bool usePooledOutputBuffers)
    {
        RfBlockStreamDecoder.VhsPayloadMaterializer? deferredVhsPayload = span.DeferredVhsPayload;
        _ = deferredVhsPayload?.BeginMaterialization();
        try
        {
            return StartDecodeCoreAfterPayloadStart(
                span,
                syncThresholdHz,
                fieldNumber,
                deferCvbsOutputConversion: false,
                retainChromaBurstSamples,
                usePooledOutputBuffers,
                deferVhsTail: true);
        }
        catch
        {
            deferredVhsPayload?.EnsurePayloadMaterialized();
            throw;
        }
    }

    private TbcDecodedField DecodeCoreAfterPayloadStart(
        RfDecodedSpan span,
        double? syncThresholdHz,
        int fieldNumber,
        bool deferCvbsOutputConversion,
        bool retainChromaBurstSamples,
        bool usePooledOutputBuffers,
        bool overlapLaserDiscRenderDropout,
        bool parallelizeLaserDiscLines)
        => StartDecodeCoreAfterPayloadStart(
            span,
            syncThresholdHz,
            fieldNumber,
            deferCvbsOutputConversion,
            retainChromaBurstSamples,
            usePooledOutputBuffers,
            deferVhsTail: false,
            overlapLaserDiscRenderDropout: overlapLaserDiscRenderDropout,
            parallelizeLaserDiscLines: parallelizeLaserDiscLines).Complete();

    private FieldDecodeStart StartDecodeCoreAfterPayloadStart(
        RfDecodedSpan span,
        double? syncThresholdHz,
        int fieldNumber,
        bool deferCvbsOutputConversion,
        bool retainChromaBurstSamples,
        bool usePooledOutputBuffers,
        bool deferVhsTail,
        bool overlapLaserDiscRenderDropout = false,
        bool parallelizeLaserDiscLines = false)
    {
        (double SyncLevel, double BlankLevel)? previouslyRenderedCvbsLevels = _renderer.LastCvbsSyncLevels;
        SyncPreparedSpan prepared = PrepareSyncSpan(span, syncThresholdHz);
        FieldDecodeStart decoded;
        try
        {
            decoded = DecodePrepared(
                prepared,
                fieldNumber,
                deferCvbsOutputConversion && CanDeferCvbsOutputConversion,
                retainChromaBurstSamples,
                usePooledOutputBuffers,
                deferVhsTail,
                overlapLaserDiscRenderDropout,
                parallelizeLaserDiscLines);
        }
        catch (InvalidOperationException ex) when (prepared.UsedSavedLevels && IsSyncLocationFailure(ex))
        {
            _diagnosticLogger?.Invoke("DEBUG", "Search for pulses failed, re-checking levels");
            SyncPreparedSpan retried = PrepareSyncSpan(
                span,
                syncThresholdHz,
                allowSavedLevels: false,
                fallbackToSavedLevels: false);
            decoded = DecodePrepared(
                retried,
                fieldNumber,
                deferCvbsOutputConversion && CanDeferCvbsOutputConversion,
                retainChromaBurstSamples,
                usePooledOutputBuffers,
                deferVhsTail,
                overlapLaserDiscRenderDropout,
                parallelizeLaserDiscLines);
        }

        if (_syncDetectionOptions.CvbsAutoSync && _renderer.CvbsClampAgc is not null)
        {
            // Upstream starts the next field before downscaling the current one,
            // so a clamp measurement is first visible to the following decode.
            FieldSynchronizer.DelayedCvbsSyncLevels = previouslyRenderedCvbsLevels;
        }

        return decoded;
    }

    private FieldDecodeStart DecodePrepared(
        SyncPreparedSpan prepared,
        int fieldNumber,
        bool deferCvbsOutputConversion,
        bool retainChromaBurstSamples,
        bool usePooledOutputBuffers,
        bool deferVhsTail,
        bool overlapLaserDiscRenderDropout,
        bool parallelizeLaserDiscLines)
    {
        TbcReconstructedField reconstructed = FieldSynchronizer.Reconstruct(
            prepared,
            fieldNumber,
            parallelizeLaserDiscLines,
            _laserDiscAgcConverter,
            _previousLaserDiscSkipCheckScore,
            _previousVhsFieldNumber.HasValue,
            _diagnosticLogger);
        RfDecodedSpan span = reconstructed.Span;
        VideoOutputConverter activeVideoOutput = reconstructed.ActiveVideoOutput;
        FieldParityDetection parity = reconstructed.Parity;
        Line0Resolution line0 = reconstructed.Line0;
        LineLocationResult lineLocations = reconstructed.LineLocations;
        LineLocationResult laserDiscHSyncLineLocations = reconstructed.HSyncLineLocations;
        SyncTiming timing = reconstructed.Timing;
        double threshold = reconstructed.Threshold;
        double meanLineLength = reconstructed.MeanLineLength;
        double nextFieldOffsetSamples = reconstructed.NextFieldOffsetSamples;
        int currentFieldLineCount = reconstructed.LineCount;
        bool isTape = string.Equals(_decodeType, "vhs", StringComparison.Ordinal);

        int outputFirstLine = OutputFirstLine(parity.IsFirstField);
        double[] renderLineLocations = RenderLineLocations(lineLocations, outputFirstLine);
        EnsureVhsRenderPayloadMaterialized(
            span,
            renderLineLocations,
            outputFirstLine,
            sourcePositionShift: 0.0);
        double[]? phaseAnalysisChroma = _chroma.ResampleBurst(
            span.Chroma,
            renderLineLocations,
            VhsChromaPhaseAnalysisFirstLine);
        VhsChromaPhaseAnalysis? chromaAnalysis = _chroma.Analyze(
            phaseAnalysisChroma,
            lineLocations.Locations,
            _syncAnalyzer.NominalLineLength,
            VhsChromaPhaseAnalysisFirstLine);
        ChromaPhaseSequenceResult? chromaPhase = chromaAnalysis?.Phase;
        // Capture the field's phase before starting its potentially overlapped render.
        int? fieldTrackPhase = chromaPhase?.NextChromaRotationIndex;
        if (fieldTrackPhase is null && _upstreamBehaviorProfile == UpstreamBehaviorProfile.Current)
        {
            fieldTrackPhase = _chroma.RotationIndex;
        }
        if (_chroma.CanRefineLines(chromaPhase))
        {
            double[] refinedLocations = VhsChromaDecoder.RefineLineLocationsFromBurst(
                lineLocations.Locations,
                _renderer.FrameSpec.OutputLineLength,
                (_renderer.FrameSpec.OutputSampleRateHz / 1_000_000.0) / _chromaFieldOptions!.FscMHz,
                chromaPhase!,
                _chromaFieldOptions.ColorSystem,
                useCurrentFrequencyDrift:
                    _upstreamBehaviorProfile == UpstreamBehaviorProfile.Current,
                fscHz: _chromaFieldOptions.FscMHz * 1_000_000.0);
            lineLocations = lineLocations with { Locations = refinedLocations };
            renderLineLocations = RenderLineLocations(lineLocations, outputFirstLine);
        }

        if (string.Equals(_decodeType, "vhs", StringComparison.Ordinal)
            && FormatCatalog.ParentSystem(_system) == "NTSC")
        {
            double fscMHz = _renderer.FrameSpec.OutputSampleRateHz / 4_000_000.0;
            lineLocations = LaserDiscNtscBurstRefiner.ShiftFscPhase(lineLocations, fscMHz, _syncAnalyzer.SampleRateMHz);
            renderLineLocations = RenderLineLocations(lineLocations, outputFirstLine);
        }

        int? laserDiscFieldPhaseId = null;
        (LineLocationResult ntscBurstLineLocations, laserDiscFieldPhaseId) = _renderer.UseCvbsReceiver
            ? (lineLocations, null)
            : RefineLaserDiscNtscLineLocationsFromBurst(
                span, lineLocations, parity.IsFirstField, activeVideoOutput, parallelizeLaserDiscLines);
        if (_decodeLaserDiscVbi
            && _laserDiscNtscBurstRefineOptions is not null
            && FormatCatalog.ParentSystem(_system) == "NTSC"
            && span.VideoBurst is { Length: > 0 })
        {
            LineLocationResult shiftedBackup = LaserDiscNtscBurstRefiner.ShiftFscPhase(
                laserDiscHSyncLineLocations, _laserDiscNtscBurstRefineOptions.FscMHz, _syncAnalyzer.SampleRateMHz);
            ntscBurstLineLocations = LaserDiscLineLocationRepair.FixBadLines(
                ntscBurstLineLocations,
                _system,
                shiftedBackup);
        }
        if (!ReferenceEquals(ntscBurstLineLocations.Locations, lineLocations.Locations))
        {
            lineLocations = ntscBurstLineLocations;
            renderLineLocations = RenderLineLocations(lineLocations, outputFirstLine);
        }

        TbcLineResampler.ResamplingPlan? renderResamplingPlan =
            span.Chroma is { Length: > 0 } || _useApproxFloat32FieldPayloads
                ? _renderer.PrepareFieldResampling(renderLineLocations, outputFirstLine)
                : null;
        bool renderResamplingPlanTransferred = false;
        ExactLengthDoubleWorkspacePool.Lease? wavefrontChromaWorkspaceLease = null;
        try
        {
            double chromaSourcePositionShift =
                CurrentVhsChromaGroupDelayEnabled
                && chromaAnalysis?.Phase.BurstDetectedLine != -1
                    ? VhsChromaDecoder.CurrentNtscChromaGroupDelayShiftSamples(
                        _chromaFieldOptions!,
                        _syncAnalyzer.SampleRateHz,
                        parity.IsFirstField,
                        fieldNumber)
                    : 0.0;
            EnsureVhsRenderPayloadMaterialized(
                span,
                renderLineLocations,
                outputFirstLine,
                chromaSourcePositionShift);
            bool useVhsWavefront = deferVhsTail
                && CanUseVhsWavefront
                && isTape
                && !_preserveRawMetricSources
                && span.Efm is null
                && span.AnalogAudio is null
                && (_rfTbcOptions is null || !_rfTbcOptions.WriteRfTbc)
                && !_decodeVbiData
                && !_decodeLaserDiscVbi
                && !retainChromaBurstSamples
                && usePooledOutputBuffers
                && renderResamplingPlan is not null
                && chromaAnalysis is not null
                && _chromaFieldOptions is { WorkerThreads: > 1 }
                && _workerThreads > 1;
            double[]? chromaBurstSamples = null;
            bool ownsChromaBurstSamples = false;
            if (renderResamplingPlan is not null)
            {
                if (retainChromaBurstSamples)
                {
                    chromaBurstSamples = _renderer.ResamplePreparedField(
                        span.Chroma!,
                        renderResamplingPlan,
                        chromaSourcePositionShift);
                }
                else
                {
                    if (useVhsWavefront)
                    {
                        wavefrontChromaWorkspaceLease = _vhsWavefrontChromaWorkspaces.Rent(
                            renderResamplingPlan.DestinationLength);
                        chromaBurstSamples = wavefrontChromaWorkspaceLease.Buffer;
                    }
                    else
                    {
                        // Sequence decoding consumes this buffer before returning and
                        // omits it from TbcDecodedField, so the next field may reuse it.
                        chromaBurstSamples = _chromaFieldResamplingWorkspaces.Get(
                            renderResamplingPlan.DestinationLength);
                    }

                    _renderer.ResamplePreparedField(
                        span.Chroma!,
                        renderResamplingPlan,
                        chromaBurstSamples,
                        chromaSourcePositionShift);
                    ownsChromaBurstSamples = true;
                }
            }

            int syncConfidence = SyncConfidenceCalculator.Compute(
                lineLocations.Locations,
                currentFieldLineCount,
                initialConfidence: line0.InitialSyncConfidence,
                lineOffset: Math.Max(0, outputFirstLine - 1));
            (VideoOutputConverter? agcConverter, bool laserDiscAgcAdjusted) = _laserDiscFieldLevels.ResolveAgcConverter(
                span,
                lineLocations.Locations,
                parity.IsFirstField,
                line0.InitialSyncConfidence,
                activeVideoOutput,
                _laserDiscAgcConverter,
                fieldNumber,
                _diagnosticLogger);
            if (laserDiscAgcAdjusted)
            {
                _laserDiscAgcConverter = agcConverter;
            }

            VideoOutputConverter? fieldConverter = agcConverter
                ?? (_vhsSyncDetector is not null && !prepared.ExplicitThreshold
                    ? activeVideoOutput
                    : null)
                ?? prepared.ConverterOverride
                ?? _laserDiscAgcConverter
                ?? FieldSynchronizer.LaserDiscSyncConverter;
            if (_decodeLaserDiscVbi)
            {
                _previousLaserDiscSkipCheckScore = LaserDiscPlayerSkipDetector.ScorePreviousFieldEnd(
                    span.Video,
                    lineLocations.Locations,
                    _renderer.FrameSpec.OutputLineCount,
                    LaserDiscLineOffset(parity.IsFirstField),
                    _syncAnalyzer.NominalLineLength,
                    fieldConverter ?? _videoOutput);
            }

            TbcDeferredRenderSource? deferredRenderSource = deferCvbsOutputConversion
                ? new TbcDeferredRenderSource(
                    span.Video,
                    renderLineLocations,
                    outputFirstLine,
                    fieldNumber)
                : null;
            TbcFieldOutputBufferPool.TbcFieldOutputBufferLease? outputBufferLease =
                usePooledOutputBuffers && renderResamplingPlan is not null
                    ? (_fieldOutputBufferPool
                        ?? throw new InvalidOperationException("Pooled field output is only available for VHS decoding."))
                        .Rent()
                    : null;
            try
            {
                if (useVhsWavefront)
                {
                    PendingVhsField pending = _vhsWavefront.Begin(
                        span,
                        lineLocations,
                        timing,
                        parity,
                        renderResamplingPlan!,
                        chromaBurstSamples!,
                        chromaAnalysis!,
                        fieldTrackPhase,
                        fieldNumber,
                        outputFirstLine,
                        fieldConverter,
                        outputBufferLease
                            ?? throw new InvalidOperationException("Wavefront VHS output requires pooled buffers."),
                        wavefrontChromaWorkspaceLease
                            ?? throw new InvalidOperationException("Wavefront VHS chroma workspace was not rented."),
                        syncConfidence,
                        nextFieldOffsetSamples,
                        currentFieldLineCount,
                        threshold,
                        meanLineLength,
                        reconstructed.RawPulseCount,
                        reconstructed.ClassifiedPulseCount,
                        laserDiscAgcAdjusted);
                    outputBufferLease = null;
                    wavefrontChromaWorkspaceLease = null;
                    renderResamplingPlanTransferred = true;
                    return FieldDecodeStart.Pending(pending);
                }

                bool parallelizeVhsChroma = string.Equals(_decodeType, "vhs", StringComparison.Ordinal)
                    && deferredRenderSource is null
                    && _chromaFieldOptions is { WorkerThreads: > 1 }
                    && chromaBurstSamples is not null
                    && chromaAnalysis is not null;
                bool parallelizeVhsDropoutDetection = isTape
                    && deferredRenderSource is null
                    && _workerThreads > 1
                    && _dropoutOptions is
                    {
                        Enabled: true,
                        Mode: TbcDropoutDetectionMode.TapeEnvelope
                    }
                    && span.Envelope is { Length: > 0 };
                bool overlapLaserDisc =
                    overlapLaserDiscRenderDropout
                    && (CanOverlapOwnedLaserDiscRenderDropout
                        || (CanOverlapOwnedIppLaserDiscRenderDropout
                            && span.LdRfHighPassFloat32 is { Length: > 0 } compactRfHighPass
                            && compactRfHighPass.Length == span.Video.Length
                            && span.DemodRaw.Length == span.Video.Length
                            && span.LdRawDemodNyquistMask is null
                            && span.VideoLowPass?.Length == span.Video.Length))
                    && deferredRenderSource is null && renderResamplingPlan is null
                    && outputBufferLease is null && !parallelizeVhsChroma && !parallelizeVhsDropoutDetection;
                var geometry = new TbcFieldRenderGeometry(
                    lineLocations, renderLineLocations, timing, parity.IsFirstField,
                    outputFirstLine, fieldNumber, fieldConverter, fieldTrackPhase);
                TbcFieldPayloadResult payload = _payloadRenderer.Render(
                    span,
                    geometry,
                    renderResamplingPlan,
                    outputBufferLease?.Luma,
                    deferredRenderSource is not null,
                    overlapLaserDisc,
                    parallelizeVhsChroma
                        ? () => _chroma.Decode(
                            chromaBurstSamples!, chromaAnalysis!, parity.IsFirstField, fieldNumber,
                            outputFirstLine, ownsChromaBurstSamples, outputBufferLease?.Chroma)
                        : null,
                    parallelizeVhsDropoutDetection
                        ? () => DetectDropouts(span, lineLocations, timing, parity.IsFirstField, fieldConverter ?? _videoOutput)
                        : null);

                TbcRenderedField rendered = payload.Video;
                VhsChromaFieldResult? chroma = payload.Chroma;
                TbcDropoutMap? dropouts = payload.Dropouts;
                double? blackToWhiteRfRatio = payload.OverlappedLaserDiscDropouts
                    ? payload.BlackToWhiteRfRatio
                    : _laserDiscFieldLevels.ComputeBlackToWhiteRfRatio(
                        span.Input,
                        rendered.Samples,
                        lineLocations.Locations,
                        parity.IsFirstField == true,
                        fieldConverter ?? _videoOutput);
                if (!parallelizeVhsDropoutDetection && !payload.OverlappedLaserDiscDropouts)
                {
                    dropouts = DetectDropouts(span, lineLocations, timing, parity.IsFirstField, fieldConverter ?? _videoOutput);
                }
                short[]? efm = SliceFieldEfm(span.Efm, lineLocations.Locations, currentFieldLineCount);
                short[]? audioPcm = DownscaleAnalogAudio(
                    span.AnalogAudio,
                    lineLocations.Locations,
                    currentFieldLineCount,
                    span.StartSample,
                    fieldNumber,
                    parity.IsFirstField);
                short[]? rfTbc = BuildRfTbc(
                    span.Input,
                    lineLocations.Locations,
                    currentFieldLineCount);
                int[]? vbiData = DecodeLaserDiscVbiData(span.Video, lineLocations, parity.IsFirstField);
                IReadOnlyList<double> burstLevelLineLocations = _decodeLaserDiscVbi
                    && FormatCatalog.ParentSystem(_system) == "NTSC"
                        ? laserDiscHSyncLineLocations.Locations
                        : lineLocations.Locations;
                double? medianBurstIre = ComputeLaserDiscMedianBurstIre(
                    span.Video,
                    burstLevelLineLocations,
                    parity.IsFirstField,
                    fieldConverter ?? _videoOutput);
                laserDiscFieldPhaseId ??= DetermineLaserDiscPalFieldPhase(
                    span,
                    lineLocations,
                    parity.IsFirstField,
                    medianBurstIre,
                    fieldConverter ?? _videoOutput);
                laserDiscFieldPhaseId ??= CvbsFallbackFieldPhaseId(_decodeType, _system, fieldNumber);
                if (!parallelizeVhsChroma)
                {
                    chroma = _chroma.Decode(
                        chromaBurstSamples,
                        chromaAnalysis,
                        parity.IsFirstField,
                        fieldNumber,
                        outputFirstLine,
                        ownsChromaBuffer: ownsChromaBurstSamples,
                        outputDestination: outputBufferLease?.Chroma);
                }

                if (chroma is not null)
                {
                    _chroma.Commit(chroma);
                }
                else if (_upstreamBehaviorProfile == UpstreamBehaviorProfile.Current
                    && _chromaFieldOptions is { ChromaAfcTrackCarrier: true })
                {
                    _chroma.LatchAfcPhase();
                }

                if (!isTape)
                {
                    SyncRecovery.History.Update(span.StartSample, line0, meanLineLength, parity);
                }

                SyncRecovery.History.PreviousSyncConfidence = syncConfidence;
                SyncRecovery.History.RecordEndLine(span.StartSample, lineLocations, currentFieldLineCount);
                if (_renderer.UseCvbsReceiver)
                {
                    SyncRecovery.History.PreviousCvbsEndLineAbsoluteSample = span.StartSample + line0.Location
                        + currentFieldLineCount * meanLineLength;
                }

                TbcDecodedField decodedField = new(
                    span.StartSample,
                    rendered.Samples,
                    lineLocations,
                    timing,
                    threshold,
                    meanLineLength,
                    reconstructed.RawPulseCount,
                    reconstructed.ClassifiedPulseCount,
                    parity.IsFirstField,
                    parity.Confidence,
                    dropouts,
                    rendered.OutputPayload,
                    efm,
                    audioPcm,
                    rfTbc,
                    FieldPhaseId: chroma?.FieldPhaseId ?? rendered.CvbsFieldPhaseId ?? laserDiscFieldPhaseId,
                    MedianBurstIre: rendered.CvbsBurstIre ?? medianBurstIre,
                    VbiData: vbiData,
                    ChromaBurstSamples: retainChromaBurstSamples ? chromaBurstSamples : null,
                    ChromaSamples: chroma?.Samples,
                    BurstStartLine: chroma?.BurstDetectedLine,
                    RawInputSamples: _preserveRawMetricSources ? span.Input : null,
                    PreTbcVideoSamples: _preserveRawMetricSources ? span.Video : null,
                    NextFieldOffsetSamples: nextFieldOffsetSamples,
                    NominalFieldLengthSamples: currentFieldLineCount * meanLineLength,
                    SyncConfidence: syncConfidence,
                    OutputConverter: fieldConverter,
                    BlackToWhiteRfRatio: blackToWhiteRfRatio,
                    LaserDiscAgcAdjusted: laserDiscAgcAdjusted)
                {
                    DeferredRenderSource = deferredRenderSource,
                    CvbsBlanking = rendered.CvbsBlanking
                };
                if (outputBufferLease is not null)
                {
                    decodedField.AttachOutputBuffers(outputBufferLease);
                    outputBufferLease = null;
                }

                return FieldDecodeStart.Completed(decodedField);
            }
            finally
            {
                outputBufferLease?.Dispose();
            }
        }
        finally
        {
            wavefrontChromaWorkspaceLease?.Dispose();
            if (!renderResamplingPlanTransferred)
            {
                renderResamplingPlan?.Dispose();
            }
        }
    }

    private void EnsureVhsRenderPayloadMaterialized(
        RfDecodedSpan span,
        IReadOnlyList<double> lineLocations,
        int firstLine,
        double sourcePositionShift)
    {
        RfBlockStreamDecoder.VhsPayloadMaterializer? materializer = span.DeferredVhsPayload;
        if (materializer is null || !materializer.UsesSegmentedEnvelope)
        {
            return;
        }

        int requiredSampleCount = _renderer.InterpolationMethod == TbcLineInterpolationMethod.Linear
            ? RequiredLinearVhsRenderPayloadSampleCount(
                span.SampleCount,
                lineLocations,
                firstLine,
                _renderer.FrameSpec.OutputLineCount,
                sourcePositionShift)
            : span.SampleCount;
        materializer.EnsurePayloadMaterializedThrough(requiredSampleCount);
    }

    internal static int RequiredLinearVhsRenderPayloadSampleCount(
        int availableSampleCount,
        IReadOnlyList<double> lineLocations,
        int firstLine,
        int lineCount,
        double sourcePositionShift)
    {
        ArgumentNullException.ThrowIfNull(lineLocations);
        if (availableSampleCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(availableSampleCount));
        }

        if (firstLine < 0
            || lineCount < 0
            || (long)firstLine + lineCount >= lineLocations.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(firstLine));
        }

        if (!double.IsFinite(sourcePositionShift))
        {
            return availableSampleCount;
        }

        double minimumShift = Math.Min(0.0, sourcePositionShift);
        double maximumShift = Math.Max(0.0, sourcePositionShift);
        double minimumPosition = double.PositiveInfinity;
        double maximumPosition = double.NegativeInfinity;
        int lastLine = checked(firstLine + lineCount);
        for (int line = firstLine; line <= lastLine; line++)
        {
            double position = lineLocations[line];
            if (!double.IsFinite(position))
            {
                continue;
            }

            minimumPosition = Math.Min(minimumPosition, position + minimumShift);
            maximumPosition = Math.Max(maximumPosition, position + maximumShift);
        }

        if (!double.IsFinite(minimumPosition)
            || !double.IsFinite(maximumPosition)
            || minimumPosition < TbcLineResampler.SincTapCount)
        {
            return availableSampleCount;
        }

        double requiredEnd = maximumPosition + TbcLineResampler.SincTapCount;
        if (!double.IsFinite(requiredEnd) || requiredEnd >= availableSampleCount)
        {
            return availableSampleCount;
        }

        return Math.Clamp((int)Math.Ceiling(requiredEnd), 0, availableSampleCount);
    }

    private static bool IsSyncLocationFailure(InvalidOperationException ex)
    {
        string message = ex.Message;
        return message.Contains("No sync pulses", StringComparison.Ordinal)
            || message.Contains("No classified sync pulses", StringComparison.Ordinal)
            || message.Contains("No HSYNC pulse", StringComparison.Ordinal)
            || message.Contains("No valid line locations", StringComparison.Ordinal);
    }

    private int OutputFirstLine(bool? isFirstField)
    {
        if (FormatCatalog.ParentSystem(_system) == "NTSC")
        {
            return 1;
        }

        return isFirstField == false ? 4 : 3;
    }

    private double[] RenderLineLocations(LineLocationResult lineLocations, int outputFirstLine)
    {
        int requiredLocations = checked(outputFirstLine + _renderer.FrameSpec.OutputLineCount + 1);
        if (lineLocations.Locations.Length < requiredLocations)
        {
            throw new InvalidOperationException(
                $"Field has {lineLocations.Locations.Length} line locations but {requiredLocations} are required for TBC output.");
        }

        return lineLocations.Locations.ToArray();
    }

    internal static VhsChromaFieldOptions? BuildChromaFieldOptions(
        string system,
        FormatParameterSet parameters,
        TbcFrameSpec frameSpec,
        ChromaDecodeOptions? chromaOptions,
        DecodeFilterOptions? filterOptions = null,
        double decodeSampleRateHz = 40_000_000.0,
        int? initialChromaRotationIndex = null,
        int workerThreads = 1,
        UpstreamBehaviorProfile upstreamBehaviorProfile =
            UpstreamBehaviorProfile.V040,
        DspBackend dspBackend = DspBackend.Exact,
        ApproxProvider? approxProvider = null,
        bool useApproximateBurstFit = false)
    {
        if (chromaOptions?.WriteChroma != true
            || !parameters.SysParams.TryGetProperty("colorBurstUS", out JsonElement colorBurstRange)
            || colorBurstRange.ValueKind != JsonValueKind.Array
            || colorBurstRange.GetArrayLength() < 2)
        {
            return null;
        }

        double outputSamplesPerUsec = JsonDouble(parameters.SysParams, "outfreq");
        double chromaSampleRateHz = JsonDouble(parameters.SysParams, "fsc_mhz") * 4_000_000.0;
        bool useCurrentChromaProcessing =
            upstreamBehaviorProfile == UpstreamBehaviorProfile.Current
            && chromaOptions.IsColorUnder;
        int nominalBurstStart = checked(
            (int)Math.Floor(
                colorBurstRange[0].GetDouble() * outputSamplesPerUsec));
        int nominalBurstEnd = checked(
            (int)Math.Ceiling(
                colorBurstRange[1].GetDouble() * outputSamplesPerUsec));
        int adjustedBurstStart;
        int adjustedBurstEnd;
        if (useCurrentChromaProcessing)
        {
            adjustedBurstStart = checked(nominalBurstStart - 4);
            adjustedBurstEnd = checked(nominalBurstEnd + 8);
            int alignmentRemainder =
                (adjustedBurstEnd - adjustedBurstStart) % 4;
            adjustedBurstEnd -= alignmentRemainder < 0
                ? alignmentRemainder + 4
                : alignmentRemainder;
        }
        else
        {
            adjustedBurstStart = checked(nominalBurstStart - 5);
            adjustedBurstEnd = checked(nominalBurstEnd + 10);
        }

        int burstStart = Math.Clamp(
            adjustedBurstStart,
            0,
            frameSpec.OutputLineLength);
        int burstEnd = Math.Clamp(
            adjustedBurstEnd,
            burstStart,
            frameSpec.OutputLineLength);
        filterOptions ??= new DecodeFilterOptions();
        return new VhsChromaFieldOptions(
            system,
            frameSpec.OutputLineLength,
            frameSpec.OutputLineCount,
            frameSpec.OutputSampleRateHz,
            JsonDouble(parameters.SysParams, "fsc_mhz"),
            JsonDouble(parameters.RfParams, "color_under_carrier"),
            burstStart,
            burstEnd,
            JsonDouble(parameters.SysParams, "burst_abs_ref"),
            ReadIntArrayOrNull(parameters.RfParams, "chroma_rotation"),
            chromaOptions.DisableComb,
            chromaOptions.DisablePhaseCorrection,
            chromaOptions.EnableColorKiller,
            chromaOptions.DetectChromaTrackPhase)
        {
            FinalFilter = DecodeFilterSetBuilder.BuildChromaFinalFilter(parameters, chromaSampleRateHz, chromaOptions.IsColorUnder),
            FinalSosFilter = DecodeFilterSetBuilder.BuildChromaFinalSosFilter(parameters, chromaSampleRateHz, chromaOptions.IsColorUnder),
            SuperGaussianFinalFilter =
                useCurrentChromaProcessing
                    ? new ChromaSuperGaussianFinalFilter(
                        checked(
                            frameSpec.OutputLineLength
                            * frameSpec.OutputLineCount),
                        frameSpec.OutputSampleRateHz / 4.0,
                        JsonDouble(
                            parameters.RfParams,
                            "color_under_carrier"),
                        dspBackend,
                        approxProvider)
                    : null,
            ChromaDeemphasisFilter = chromaOptions.ChromaDeemphasisFilter
                ? DecodeFilterSetBuilder.BuildChromaDeemphasisFilter(parameters, chromaSampleRateHz)
                : null,
            ChromaPreFilter = chromaOptions.UseChromaAfc
                ? DecodeFilterSetBuilder.BuildChromaAfcBandPassFilter(parameters, decodeSampleRateHz)
                : null,
            ChromaPreSosFilter = chromaOptions.UseChromaAfc
                ? DecodeFilterSetBuilder.BuildChromaAfcBandPassSosFilter(parameters, decodeSampleRateHz)
                : null,
            ChromaAudioNotchFilter = chromaOptions.UseChromaAfc && chromaOptions.ChromaAudioNotch
                ? DecodeFilterSetBuilder.BuildChromaAudioNotchFilter(parameters, chromaSampleRateHz)
                : null,
            ChromaVideoNotchFilter = chromaOptions.UseChromaAfc
                ? DecodeFilterSetBuilder.BuildChromaVideoNotchFilter(filterOptions, chromaSampleRateHz)
                : null,
            ChromaPreFilterMoveSamples = chromaOptions.UseChromaAfc
                ? (int)(10.0 * (frameSpec.OutputSampleRateHz / 40_000_000.0))
                : 0,
            ChromaAfcTrackCarrier = chromaOptions.UseChromaAfc,
            ChromaAfcLineFrequencyHz = chromaOptions.UseChromaAfc
                ? JsonDouble(parameters.SysParams, "FPS") * JsonInt(parameters.SysParams, "frame_lines")
                : 0.0,
            ChromaAfcFineTuneStepHz = chromaOptions.UseChromaAfc
                ? ChromaAfcFineTuneStepHz(parameters)
                : 0.0,
            ChromaAfcMeasurementFilters = chromaOptions.UseChromaAfc
                ? DecodeFilterSetBuilder.BuildChromaAfcMeasurementFilters(parameters, chromaSampleRateHz)
                : null,
            ChromaAfcPreFilterLowHz = chromaOptions.UseChromaAfc
                ? JsonDoubleOrDefault(parameters.RfParams, "chroma_bpf_lower", 60_000.0)
                : 0.0,
            ChromaAfcPreFilterUpperRatio = chromaOptions.UseChromaAfc
                ? JsonDouble(parameters.RfParams, "chroma_bpf_upper") / JsonDouble(parameters.RfParams, "color_under_carrier")
                : 0.0,
            ChromaAfcPreFilterOrder = chromaOptions.UseChromaAfc
                ? JsonIntOrDefault(parameters.RfParams, "chroma_bpf_order", 4)
                : 0,
            ChromaAfcDecodeSampleRateHz = chromaOptions.UseChromaAfc ? decodeSampleRateHz : 0.0,
            DisableBurstHsync = chromaOptions.DisableBurstHsync,
            InitialChromaRotationIndex = initialChromaRotationIndex,
            WorkerThreads = Math.Max(0, workerThreads),
            UseCurrentChromaProcessing = useCurrentChromaProcessing,
            ChromaBurstFitMaximumIterations = useApproximateBurstFit
                ? 0
                : CurrentChromaBurstFitter.DefaultMaximumIterations,
            SyncTipLength = checked((int)Math.Floor(
                JsonDouble(parameters.SysParams, "hsyncPulseUS")
                * outputSamplesPerUsec)),
            CtiMix = chromaOptions.CtiMix,
            CtiWidth = chromaOptions.CtiWidth
        };
    }

    private static double ChromaAfcFineTuneStepHz(FormatParameterSet parameters)
    {
        double lineFrequency = JsonDouble(parameters.SysParams, "FPS") * JsonInt(parameters.SysParams, "frame_lines");
        return parameters.TapeFormat switch
        {
            "UMATIC" => lineFrequency,
            "BETAMAX" => lineFrequency / 2.0,
            _ => lineFrequency / 4.0
        };
    }

    internal SyncPreparedSpan PrepareSyncSpan(
        RfDecodedSpan span,
        double? explicitThreshold,
        bool allowSavedLevels = true,
        bool fallbackToSavedLevels = true)
        => FieldSynchronizer.PrepareSpan(
            span, explicitThreshold, _laserDiscAgcConverter, _diagnosticLogger, allowSavedLevels, fallbackToSavedLevels);

    internal int? DetermineLaserDiscPalFieldPhase(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        bool? isFirstField,
        double? medianBurstIre,
        VideoOutputConverter converter)
    {
        if (_decodeType is not ("ld" or "cvbs")
            || FormatCatalog.ParentSystem(_system) != "PAL"
            || !isFirstField.HasValue
            || span.VideoBurst is not { Length: > 0 } burst
            || burst.Length != span.Video.Length
            || converter.HzIre == 0.0)
        {
            return null;
        }

        (int phaseId, IReadOnlyDictionary<int, double>? adjustments) = _laserDiscPalFieldPhaseDetector.DeterminePhase(
            span.Video,
            burst,
            lineLocations.Locations,
            isFirstField.Value,
            medianBurstIre,
            converter.HzIre,
            _renderer.FrameSpec.OutputSampleRateHz / 4_000_000.0,
            SyncRecovery.History.FieldLineCount(isFirstField),
            _previousLaserDiscPalFieldPhaseId,
            _previousLaserDiscPalPhaseAdjustments);
        _previousLaserDiscPalFieldPhaseId = phaseId;
        _previousLaserDiscPalPhaseAdjustments = adjustments;
        return phaseId;
    }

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
    {
        if (_laserDiscNtscBurstRefineOptions is null || FormatCatalog.ParentSystem(_system) != "NTSC")
        {
            return (lineLocations, null);
        }

        return NtscBurstRefiner.Refine(
            span, lineLocations, isFirstField, converter.HzIre,
            SyncRecovery.History.FieldLineCount(isFirstField), _laserDiscNtscBurstRefineOptions.FscMHz,
            parallelizeLaserDiscLines, ref _laserDiscNtscPhaseAdjustMedian);
    }

    private int[]? DecodeLaserDiscVbiData(
        ReadOnlySpan<double> video,
        LineLocationResult lineLocations,
        bool? isFirstField)
    {
        if (!_decodeVbiData || video.IsEmpty)
        {
            return null;
        }

        int lineOffset = FormatCatalog.ParentSystem(_system) == "PAL"
            ? isFirstField == false ? 3 : 2
            : 0;
        var codes = new List<int>(3);
        foreach (int baseLine in new[] { 16, 17, 18 })
        {
            int line = baseLine + lineOffset;
            if (line < 0 || line >= lineLocations.Locations.Length)
            {
                continue;
            }

            int? code = DecodeLaserDiscPhillipsCode(video, lineLocations.Locations[line]);
            if (code.HasValue)
            {
                codes.Add(code.Value);
            }
        }

        return codes.Count > 0 ? codes.ToArray() : null;
    }

    internal double? ComputeLaserDiscMedianBurstIre(
        ReadOnlySpan<double> video,
        IReadOnlyList<double> lineLocations,
        bool? isFirstField,
        VideoOutputConverter converter)
        => _decodeVbiData
            ? BurstAnalyzer.ComputeMedianBurstIre(
                video, lineLocations, isFirstField, converter, FormatCatalog.ParentSystem(_system) == "PAL")
            : null;

    private int? DecodeLaserDiscPhillipsCode(ReadOnlySpan<double> video, double lineStart)
    {
        if (!double.IsFinite(lineStart))
        {
            return null;
        }

        double threshold = _videoOutput.IreToHz(50.0);
        int firstSearchStart = (int)(lineStart + _syncAnalyzer.UsecToSamples(2.0));
        int firstSearchCount = Math.Max(0, (int)_syncAnalyzer.UsecToSamples(12.0));
        double? current = TryZeroCrossing(video, firstSearchStart, threshold, firstSearchCount);
        var crossings = new List<(double Location, bool Bit)>(24);
        while (current.HasValue)
        {
            int sampleBefore = (int)(current.Value - _syncAnalyzer.UsecToSamples(0.5));
            if (sampleBefore < 0 || sampleBefore >= video.Length)
            {
                return null;
            }

            crossings.Add((current.Value, video[sampleBefore] < threshold));
            int nextStart = (int)(current.Value + _syncAnalyzer.UsecToSamples(1.9));
            int nextCount = Math.Max(0, (int)_syncAnalyzer.UsecToSamples(0.2));
            current = TryZeroCrossing(video, nextStart, threshold, nextCount);
        }

        if (crossings.Count != 24)
        {
            return null;
        }

        for (int i = 1; i < crossings.Count; i++)
        {
            double gapUs = (crossings[i].Location - crossings[i - 1].Location) / _syncAnalyzer.SampleRateMHz;
            if (gapUs <= 1.85 || gapUs >= 2.15)
            {
                return null;
            }
        }

        int lineCode = 0;
        for (int b = 0; b < crossings.Count; b += 4)
        {
            int nibble = 0;
            for (int i = 0; i < 4; i++)
            {
                nibble = (nibble << 1) | (crossings[b + i].Bit ? 1 : 0);
            }

            lineCode = (lineCode << 4) | nibble;
        }

        return lineCode;
    }

    private static double? TryZeroCrossing(ReadOnlySpan<double> data, int start, double threshold, int count)
    {
        if (start < 0 || start >= data.Length)
        {
            return null;
        }

        return PulseDetection.CalculateZeroCrossing(data, start, threshold, count: count);
    }

    private static short[]? SliceFieldEfm(short[]? efm, IReadOnlyList<double> lineLocations, int lineCount)
    {
        if (efm is null)
        {
            return null;
        }

        if (lineLocations.Count < 2 || lineCount <= 0)
        {
            return [];
        }

        int endLine = Math.Min(lineCount + 1, lineLocations.Count - 1);
        if (endLine <= 1)
        {
            return [];
        }

        int start = Math.Clamp((int)lineLocations[1], 0, efm.Length);
        int end = Math.Clamp((int)lineLocations[endLine], start, efm.Length);
        var output = new short[end - start];
        Array.Copy(efm, start, output, 0, output.Length);
        return output;
    }

    internal short[]? DownscaleAnalogAudio(
        LaserDiscAnalogAudioBlock? audio,
        IReadOnlyList<double> lineLocations,
        int fieldLineCount,
        long fieldStartSample,
        int decodedFieldNumber,
        bool? isFirstField)
    {
        if (audio is null || _analogAudioOptions is null || lineLocations.Count < 2)
        {
            return null;
        }

        double outputFrequency = _analogAudioOptions.OutputFrequency;
        double timeOffset = 0.0;
        long absoluteFieldNumber = decodedFieldNumber;
        if (_previousAnalogAudioStartSample.HasValue
            && _analogAudioOptions.FramesPerSecond > 0.0)
        {
            absoluteFieldNumber = LaserDiscAnalogAudioTiming.EstimateFieldNumber(
                _previousAnalogAudioFieldNumber,
                _previousAnalogAudioStartSample.Value,
                fieldStartSample,
                _syncAnalyzer.SampleRateHz,
                _analogAudioOptions.FramesPerSecond);
            if (isFirstField.HasValue)
            {
                IReadOnlyList<int> fieldLines = SyncRecovery.History.FieldLines;
                timeOffset = LaserDiscAnalogAudioTiming.ComputeTimeOffset(
                    absoluteFieldNumber,
                    isFirstField.Value,
                    fieldLines[0],
                    fieldLines[1],
                    _analogAudioOptions.LinePeriodUs,
                    outputFrequency);
            }
        }

        if (outputFrequency < 0.0)
        {
            timeOffset = 0.0;
            outputFrequency = (1_000_000.0 / _analogAudioOptions.LinePeriodUs) * -outputFrequency;
        }

        double frameTime = fieldLineCount / (1_000_000.0 / _analogAudioOptions.LinePeriodUs);
        double soundGap = 1.0 / outputFrequency;
        double tickSpan = frameTime + (soundGap / 2.0) - timeOffset;
        int tickCount = tickSpan <= 0.0 ? 0 : checked((int)Math.Ceiling(tickSpan / soundGap));
        var ticks = new double[tickCount];
        for (int i = 0; i < ticks.Length; i++)
        {
            ticks[i] = timeOffset + (i * soundGap);
        }

        if (ticks.Length < 2)
        {
            return [];
        }

        double[] locations = new double[ticks.Length];
        double[] wowFactors = new double[ticks.Length];
        double nominalLineLength = _syncAnalyzer.NominalLineLength;
        for (int i = 0; i < ticks.Length; i++)
        {
            double lineNumber = ((ticks[i] * 1_000_000.0) / _analogAudioOptions.LinePeriodUs) + 1.0;
            int integerLine = (int)lineNumber;
            double lineLocationCurrent;
            double lineLocationNext;
            if (lineNumber < 0.0)
            {
                lineLocationCurrent = lineLocations[0] + (nominalLineLength * lineNumber);
                lineLocationNext = lineLocationCurrent + nominalLineLength;
            }
            else if (lineLocations.Count > lineNumber + 2.0)
            {
                lineLocationCurrent = lineLocations[integerLine];
                lineLocationNext = lineLocations[integerLine + 1];
            }
            else
            {
                lineLocationCurrent = lineLocations[^2];
                lineLocationNext = lineLocationCurrent + nominalLineLength;
            }

            double fraction = lineNumber - Math.Floor(lineNumber);
            double sampleLocation = lineLocationCurrent + ((lineLocationNext - lineLocationCurrent) * fraction);
            double wow = (lineLocationNext - lineLocationCurrent) / nominalLineLength;
            if (i > 0 && Math.Abs(wow - wowFactors[i - 1]) > 0.015)
            {
                wow = wowFactors[i - 1];
            }

            locations[i] = sampleLocation / audio.DecimationFactor;
            wowFactors[i] = wow;
        }

        var output = new short[(ticks.Length - 1) * 2];
        bool failed = false;
        for (int i = 0; i < ticks.Length - 1; i++)
        {
            int start = (int)locations[i];
            int end = (int)locations[i + 1];
            if (end <= start || end >= audio.Left.Length || end >= audio.Right.Length)
            {
                failed = true;
                continue;
            }

            ReadOnlySpan<double> leftSamples = audio.Left.AsSpan(start, end - start);
            ReadOnlySpan<double> rightSamples = audio.Right.AsSpan(start, end - start);
            double leftMean = audio.UsesFloat32Storage
                ? MeanAudioFloat32(leftSamples)
                : Mean(leftSamples);
            double rightMean = audio.UsesFloat32Storage
                ? MeanAudioFloat32(rightSamples)
                : Mean(rightSamples);
            double left = (leftMean * wowFactors[i])
                - _analogAudioOptions.LeftCarrierHz;
            double right = (rightMean * wowFactors[i])
                - _analogAudioOptions.RightCarrierHz;
            output[i * 2] = (short)-RescaleAndClipAudio(left);
            output[(i * 2) + 1] = (short)-RescaleAndClipAudio(right);
        }

        if (failed)
        {
            _diagnosticLogger?.Invoke(
                "WARNING",
                "Analog audio processing error, muting samples");
        }

        return output;
    }

    private short[]? BuildRfTbc(
        double[] input,
        IReadOnlyList<double> lineLocations,
        int fieldLineCount)
    {
        if (_rfTbcOptions is null || !_rfTbcOptions.WriteRfTbc)
        {
            return null;
        }

        if (input.Length == 0 || lineLocations.Count < 2)
        {
            return [];
        }

        int lineLength = Math.Max(
            1,
            (int)Math.Round(_syncAnalyzer.NominalLineLength, MidpointRounding.ToEven));
        int startLine = FormatCatalog.ParentSystem(_system) == "NTSC" ? 0 : 1;
        int lineCount = Math.Min(fieldLineCount, lineLocations.Count - startLine - 1);
        if (lineCount <= 0)
        {
            return [];
        }

        var output = new short[checked(lineLength * lineCount)];
        for (int lineIndex = 0; lineIndex < lineCount; lineIndex++)
        {
            int sourceLine = startLine + lineIndex;
            double begin = lineLocations[sourceLine] - _rfTbcOptions.VideoWhiteOffsetSamples;
            double end = lineLocations[sourceLine + 1] - _rfTbcOptions.VideoWhiteOffsetSamples;
            ScaleCubicToInt16(input, begin, end, output.AsSpan(lineIndex * lineLength, lineLength));
        }

        return output;
    }

    private static void ScaleCubicToInt16(ReadOnlySpan<double> source, double begin, double end, Span<short> destination)
    {
        if (destination.Length == 0)
        {
            return;
        }

        if (source.Length == 0)
        {
            destination.Clear();
            return;
        }

        double lineLength = end - begin;
        double factor = lineLength / destination.Length;
        for (int i = 0; i < destination.Length; i++)
        {
            double coordinate = (i * factor) + begin;
            int integerCoordinate = (int)Math.Truncate(coordinate);
            int start = integerCoordinate - 1;
            double p0 = SampleClamped(source, start);
            double p1 = SampleClamped(source, start + 1);
            double p2 = SampleClamped(source, start + 2);
            double p3 = SampleClamped(source, start + 3);
            double x = coordinate - integerCoordinate;
            double interpolated = p1 + (0.5 * x * (
                p2 - p0
                + (x * ((2.0 * p0) - (5.0 * p1) + (4.0 * p2) - p3
                + (x * ((3.0 * (p1 - p2)) + p3 - p0))))));
            destination[i] = RoundToInt16Wrapping(interpolated);
        }
    }

    private static double SampleClamped(ReadOnlySpan<double> source, int index)
    {
        return source[Math.Clamp(index, 0, source.Length - 1)];
    }

    private static short RoundToInt16Wrapping(double value)
    {
        if (!double.IsFinite(value))
        {
            return short.MinValue;
        }

        long rounded = checked((long)Math.Round(value, MidpointRounding.ToEven));
        return unchecked((short)rounded);
    }

    private static int RescaleAndClipAudio(double value)
    {
        int scaled = (int)Math.Round(value * 32767.0 / 371081.0, MidpointRounding.ToEven);
        return Math.Clamp(scaled, -32766, 32766);
    }

    internal static float MeanAudioFloat32(ReadOnlySpan<double> values)
    {
        float sum = 0.0f;
        for (int i = 0; i < values.Length; i++)
        {
            sum += (float)values[i];
        }

        return sum / values.Length;
    }

    private int LaserDiscLineOffset(bool? isFirstField)
        => LaserDiscLineTiming.FieldLineOffset(FormatCatalog.ParentSystem(_system) == "PAL", isFirstField);

    private TbcDropoutMap? DetectDropouts(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        SyncTiming timing,
        bool? isFirstField,
        VideoOutputConverter videoOutput)
    {
        if (!_dropoutOptions.Enabled)
        {
            return null;
        }

        if (_dropoutOptions.Mode == TbcDropoutDetectionMode.Disabled)
        {
            return null;
        }

        return _dropoutOptions.Mode == TbcDropoutDetectionMode.LaserDiscDemod
            ? DetectLaserDiscDropouts(span, lineLocations, timing, isFirstField, videoOutput)
            : DetectTapeDropouts(span, lineLocations, isFirstField);
    }

    private TbcDropoutMap DetectTapeDropouts(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        bool? isFirstField)
    {
        double[]? envelope = span.Envelope;
        if (envelope is null || envelope.Length == 0)
        {
            return TbcDropoutMap.Empty;
        }

        int envelopeLength = envelope.Length;

        int lineOffset = LaserDiscLineOffset(isFirstField);
        // Skipping the VBI moves only the start of the scan.
        int endLine = Math.Min(
            lineLocations.Locations.Length - 1,
            SyncRecovery.History.FieldLineCount(isFirstField) + lineOffset + 2);
        int startLine = lineOffset + _dropoutOptions.FirstDetectionLine;
        if (startLine < 0 || endLine <= startLine || startLine >= lineLocations.Locations.Length)
        {
            return TbcDropoutMap.Empty;
        }

        int startSample = Math.Clamp((int)Math.Floor(lineLocations.Locations[startLine]), 0, envelopeLength);
        int endSample = Math.Clamp((int)Math.Ceiling(lineLocations.Locations[endLine]), startSample, envelopeLength);
        if (endSample <= startSample)
        {
            return TbcDropoutMap.Empty;
        }

        RfBlockStreamDecoder.VhsPayloadMaterializer? deferredEnvelope =
            span.DeferredVhsPayload is { UsesSegmentedEnvelope: true } materializer
                ? materializer
                : null;
        float envelopeMean = deferredEnvelope?.MeanEnvelopeFloat32()
            ?? NumpyReduction.MeanFloat32(envelope);
        double threshold = _dropoutOptions.AbsoluteThreshold
            ?? envelopeMean * (float)_dropoutOptions.ThresholdFraction;
        IReadOnlyList<RfDropoutRange> ranges = deferredEnvelope is not null
            ? deferredEnvelope.FindEnvelopeDropouts(
                startSample,
                endSample,
                threshold,
                _dropoutOptions.Hysteresis)
            : RfDropoutDetector.FindDropouts(
                envelope,
                startSample,
                endSample,
                threshold,
                _dropoutOptions.Hysteresis);
        return TbcDropoutMapper.MapTapeRfToTbc(
            ranges,
            lineLocations.Locations,
            _renderer.FrameSpec.OutputLineLength,
            startLine,
            endLine,
            lineOffset);
    }

    private TbcDropoutMap DetectLaserDiscDropouts(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        SyncTiming timing,
        bool? isFirstField,
        VideoOutputConverter videoOutput)
    {
        int lineOffset = LaserDiscLineOffset(isFirstField);
        int startLine = lineOffset + 1;
        int endLine = Math.Min(
            lineLocations.Locations.Length - 1,
            lineOffset + SyncRecovery.History.FieldLineCount(isFirstField) + 1);
        if (startLine < 0 || endLine <= startLine || startLine >= lineLocations.Locations.Length)
        {
            return TbcDropoutMap.Empty;
        }

        (int startSample, int endSample) = GetLaserDiscDropoutSampleRange(
            lineLocations.Locations,
            startLine,
            endLine,
            span.Video.Length);
        if (endSample <= startSample)
        {
            return TbcDropoutMap.Empty;
        }

        IReadOnlyList<RfDropoutRange> ranges = DetectDemodDropoutRanges(
            span,
            lineLocations,
            timing,
            isFirstField,
            startSample,
            endSample,
            videoOutput);
        return TbcDropoutMapper.MapLaserDiscRfToTbc(
            ranges,
            lineLocations.Locations,
            _renderer.FrameSpec.OutputLineLength,
            lineOffset,
            SyncRecovery.History.FieldLineCount(isFirstField));
    }

    internal static (int Start, int End) GetLaserDiscDropoutSampleRange(
        IReadOnlyList<double> lineLocations,
        int startLine,
        int endLine,
        int sampleCount)
    {
        int start = Math.Clamp((int)lineLocations[startLine], 0, sampleCount);
        int end = Math.Clamp((int)lineLocations[endLine], start, sampleCount);
        return (start, end);
    }

    private IReadOnlyList<RfDropoutRange> DetectDemodDropoutRanges(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        SyncTiming timing,
        bool? isFirstField,
        int startSample,
        int endSample,
        VideoOutputConverter videoOutput)
    {
        bool isPal = FormatCatalog.ParentSystem(_system) == "PAL";
        float validMin = (float)videoOutput.IreToHz(isPal ? -70.0 : -50.0);
        float validMax = (float)videoOutput.IreToHz(isPal ? 150.0 : 160.0);
        float syncMin = (float)videoOutput.IreToHz(videoOutput.VSyncIre - (isPal ? 60.0 : 35.0));
        float validMin05 = (float)videoOutput.IreToHz(-30.0);
        float validMax05 = (float)videoOutput.IreToHz(115.0);
        float syncMin05 = (float)videoOutput.IreToHz(videoOutput.VSyncIre - 10.0);
        bool[] syncArea = BuildSyncAreaMask(span.Video.Length, lineLocations, timing, isFirstField);
        // FillErrorMap writes every active entry, including false;
        // BuildErrorRanges reads only that completely overwritten interval.
        bool[] errorMap = GC.AllocateUninitializedArray<bool>(span.Video.Length);
        bool hasRawDemod = (span.LdRawDemodNyquistMask?.Length ?? span.DemodRaw.Length) == span.Video.Length;
        bool hasVideoLowPass = span.VideoLowPass?.Length == span.Video.Length;
        float[]? compactHighPass = span.LdRfHighPassFloat32;
        bool hasRfHighPass = (compactHighPass?.Length ?? span.RfHighPass?.Length) == span.Video.Length;
        double rawDemodMaximum = _syncAnalyzer.SampleRateHz / 2.0;
        float rfHighPassMaximum = hasRfHighPass
            ? (float)((compactHighPass is null
                ? NumbaReduction.StandardDeviationFloat32InputToFloat64(span.RfHighPass!)
                : NumbaReduction.StandardDeviationOwnedRfHighPassFloat32(compactHighPass)) * 3.0)
            : float.PositiveInfinity;

        LaserDiscDemodDropoutComparison.FillErrorMap(
            span,
            syncArea,
            errorMap,
            startSample,
            endSample,
            new LaserDiscDemodDropoutComparison.Thresholds(
                validMin, validMax, syncMin, validMin05, validMax05, syncMin05,
                rawDemodMaximum, rfHighPassMaximum),
            hasRawDemod,
            hasVideoLowPass,
            hasRfHighPass,
            _rfHighPassOffset);

        return LaserDiscDropoutDetector.BuildErrorRanges(
            errorMap,
            startSample,
            endSample,
            _syncAnalyzer.SampleRateMHz);
    }

    private bool[] BuildSyncAreaMask(
        int length,
        LineLocationResult lineLocations,
        SyncTiming timing,
        bool? isFirstField)
    {
        bool[] syncArea = new bool[length];
        int endLine = lineLocations.Locations.Length - 1;
        int hsyncLength = (int)timing.HSync.Maximum;

        for (int line = 1; line < endLine; line++)
        {
            int lineStart = (int)lineLocations.Locations[line];
            int lineEnd = (int)lineLocations.Locations[line + 1];
            MarkRange(syncArea, lineStart, Math.Min(lineEnd, lineStart + hsyncLength));
        }

        if (isFirstField.HasValue)
        {
            MarkExpectedVSyncLines(syncArea, lineLocations.Locations, endLine, isFirstField.Value);
        }

        return syncArea;
    }

    private void MarkExpectedVSyncLines(bool[] syncArea, IReadOnlyList<double> lineLocations, int endLine, bool isFirstField)
    {
        int earlyEnd = isFirstField ? 10 : 9;
        for (int line = 1; line < earlyEnd && line < endLine; line++)
        {
            MarkLine(syncArea, lineLocations, line);
        }

        if (FormatCatalog.ParentSystem(_system) == "PAL")
        {
            int lateStart = isFirstField ? 311 : 310;
            for (int line = lateStart; line < 318 && line < endLine; line++)
            {
                MarkLine(syncArea, lineLocations, line);
            }
        }
    }

    private static void MarkLine(bool[] target, IReadOnlyList<double> lineLocations, int line)
    {
        MarkRange(
            target,
            (int)lineLocations[line],
            (int)lineLocations[line + 1]);
    }

    private static void MarkRange(bool[] target, int start, int end)
    {
        int actualStart = Math.Clamp(start, 0, target.Length);
        int actualEnd = Math.Clamp(end, actualStart, target.Length);
        for (int i = actualStart; i < actualEnd; i++)
        {
            target[i] = true;
        }
    }

    private static double Mean(ReadOnlySpan<double> values)
    {
        double sum = 0.0;
        for (int i = 0; i < values.Length; i++)
        {
            sum += values[i];
        }

        return sum / values.Length;
    }

    private static double MaxAbsCentered(ReadOnlySpan<double> values, double mean)
    {
        double maximum = double.NegativeInfinity;
        for (int i = 0; i < values.Length; i++)
        {
            maximum = Math.Max(maximum, Math.Abs(values[i] - mean));
        }

        return maximum;
    }

    private static double JsonDouble(JsonElement element, string propertyName)
    {
        return element.GetProperty(propertyName).GetDouble();
    }

    private static int JsonInt(JsonElement element, string propertyName)
    {
        return element.GetProperty(propertyName).GetInt32();
    }

    private static double JsonDoubleOrDefault(JsonElement element, string propertyName, double defaultValue)
    {
        return element.TryGetProperty(propertyName, out JsonElement property)
            && property.ValueKind == JsonValueKind.Number
            ? property.GetDouble()
            : defaultValue;
    }

    private static int JsonIntOrDefault(JsonElement element, string propertyName, int defaultValue)
    {
        return element.TryGetProperty(propertyName, out JsonElement property)
            && property.ValueKind == JsonValueKind.Number
            ? property.GetInt32()
            : defaultValue;
    }

    private static int[]? ReadIntArrayOrNull(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement property)
            || property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException($"Expected {propertyName} to be an integer array.");
        }

        var values = new int[property.GetArrayLength()];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = property[i].GetInt32();
        }

        return values;
    }
}
