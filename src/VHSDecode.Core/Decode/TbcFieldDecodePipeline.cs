using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

public sealed class TbcFieldDecodePipeline : IDisposable
{
    private const int MaximumOutputFirstLine = 4;
    private const int LineLocationLookahead = 10;
    private const int VhsWavefrontWorkspaceCapacity = 2;
    private readonly SyncAnalyzer _syncAnalyzer;
    internal TbcFieldSyncRecovery SyncRecovery { get; }
    internal TbcFieldSynchronizer FieldSynchronizer { get; }
    private readonly TbcFieldRenderer _renderer;
    private readonly VideoOutputConverter _videoOutput;
    private readonly string _system;
    private readonly TbcDropoutDetectionOptions _dropoutOptions;
    private readonly TbcFieldDropoutDetector _dropoutDetector;
    private readonly LaserDiscFieldPayloadBuilder _laserDiscPayload;
    private readonly LaserDiscFieldVbi _laserDiscVbi;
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
    private readonly TbcFieldHistory _fieldHistory;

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
        string parentSystem = FormatCatalog.ParentSystem(system);
        _laserDiscVbi = new LaserDiscFieldVbi(laserDiscLineTiming, videoOutput, parentSystem == "PAL", _decodeVbiData);
        _laserDiscPayload = new LaserDiscFieldPayloadBuilder(
            syncAnalyzer.SampleRateHz,
            syncAnalyzer.NominalLineLength,
            parentSystem == "NTSC",
            SyncRecovery.History.FieldLines,
            analogAudioOptions,
            rfTbcOptions);
        _dropoutDetector = new TbcFieldDropoutDetector(
            SyncRecovery.History, renderer.FrameSpec, _dropoutOptions, parentSystem == "PAL",
            syncAnalyzer.SampleRateHz, syncAnalyzer.SampleRateMHz, rfHighPassOffset);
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
            decodeType, system, useApproxFloat32FieldPayloads, _dropoutDetector.Detect);
        _payloadRenderer = new TbcFieldPayloadRenderer(
            renderer, _laserDiscFieldLevels, videoOutput, useApproxFloat32FieldPayloads, _dropoutDetector.Detect);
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
        _fieldHistory = new TbcFieldHistory(FieldSynchronizer, SyncRecovery.History, _chroma);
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

    internal TbcFieldDecodeState CaptureState() => _fieldHistory.Capture();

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
        => _fieldHistory.RestoreForRetry(state);

    internal void DiscardCvbsPreviousFieldContextAfterRecovery()
        => _fieldHistory.DiscardCvbsContext(_renderer.UseCvbsReceiver);

    internal void DiscardLaserDiscPreviousFieldContextAfterRecovery()
        => _fieldHistory.DiscardLaserDiscContext();

    internal void CommitLaserDiscAnalogAudioWrite(TbcDecodedField field, long writtenFieldNumber)
    {
        if (_laserDiscPayload.HasAnalogAudio)
        {
            _fieldHistory.CommitAnalogAudio(field.StartSample, writtenFieldNumber);
        }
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
            _fieldHistory.PreviousVhsFieldNumber,
            _fieldHistory.PreviousVhsFieldReadLocation,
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
            _fieldHistory.CommitVhsField(span.StartSample, effectiveFieldNumber);
            return decoded;
        }
        catch (TbcFieldDecodeRecoveryException)
        {
            // v0.4.0 passes prevfield=None after an invalid field, restarting
            // the VHS field-number, diagnostic, and color-killer context.
            _fieldHistory.DiscardVhsField();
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
            _fieldHistory.PreviousVhsFieldNumber,
            _fieldHistory.PreviousVhsFieldReadLocation,
            span.StartSample);
        try
        {
            FieldDecodeStart started = BeginDecodeCore(
                span,
                syncThresholdHz: null,
                effectiveFieldNumber,
                retainChromaBurstSamples: false,
                usePooledOutputBuffers);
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
            _fieldHistory.DiscardVhsField();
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
            _fieldHistory.LaserDiscAgcConverter,
            _fieldHistory.PreviousLaserDiscSkipCheckScore,
            _fieldHistory.PreviousVhsFieldNumber.HasValue,
            _diagnosticLogger);
        FieldLineGeometry lines = RefineFieldGeometry(reconstructed, parallelizeLaserDiscLines);
        return DecodePreparedPayload(
            prepared, reconstructed, lines, fieldNumber, deferCvbsOutputConversion, retainChromaBurstSamples,
            usePooledOutputBuffers, deferVhsTail, overlapLaserDiscRenderDropout, parallelizeLaserDiscLines);
    }

    private readonly record struct FieldLineGeometry(
        LineLocationResult LineLocations,
        double[] RenderLineLocations,
        int FirstLine,
        VhsChromaPhaseAnalysis? ChromaAnalysis,
        int? TrackPhase,
        int? LaserDiscFieldPhaseId);

    private FieldLineGeometry RefineFieldGeometry(
        in TbcReconstructedField reconstructed, bool parallelizeLaserDiscLines)
    {
        RfDecodedSpan span = reconstructed.Span;
        LineLocationResult lineLocations = reconstructed.LineLocations;
        FieldParityDetection parity = reconstructed.Parity;
        VideoOutputConverter activeVideoOutput = reconstructed.ActiveVideoOutput;
        LineLocationResult laserDiscHSyncLineLocations = reconstructed.HSyncLineLocations;
        int outputFirstLine = OutputFirstLine(parity.IsFirstField);
        double[] renderLineLocations = RenderLineLocations(lineLocations, outputFirstLine);
        EnsureVhsRenderPayloadMaterialized(
            span,
            renderLineLocations,
            outputFirstLine,
            sourcePositionShift: 0.0);
        (VhsChromaPhaseAnalysis? chromaAnalysis, int? fieldTrackPhase, double[]? refinedLocations) = _chroma.PreparePhase(
            span.Chroma, lineLocations.Locations, renderLineLocations, _syncAnalyzer.NominalLineLength);
        if (refinedLocations is not null)
        {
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

        return new FieldLineGeometry(
            lineLocations, renderLineLocations, outputFirstLine, chromaAnalysis, fieldTrackPhase, laserDiscFieldPhaseId);
    }

    private FieldDecodeStart DecodePreparedPayload(
        SyncPreparedSpan prepared,
        in TbcReconstructedField reconstructed,
        FieldLineGeometry lines,
        int fieldNumber,
        bool deferCvbsOutputConversion,
        bool retainChromaBurstSamples,
        bool usePooledOutputBuffers,
        bool deferVhsTail,
        bool overlapLaserDiscRenderDropout,
        bool parallelizeLaserDiscLines)
    {
        RfDecodedSpan span = reconstructed.Span;
        VideoOutputConverter activeVideoOutput = reconstructed.ActiveVideoOutput;
        FieldParityDetection parity = reconstructed.Parity;
        Line0Resolution line0 = reconstructed.Line0;
        LineLocationResult lineLocations = lines.LineLocations;
        LineLocationResult laserDiscHSyncLineLocations = reconstructed.HSyncLineLocations;
        SyncTiming timing = reconstructed.Timing;
        double threshold = reconstructed.Threshold;
        double meanLineLength = reconstructed.MeanLineLength;
        double nextFieldOffsetSamples = reconstructed.NextFieldOffsetSamples;
        int currentFieldLineCount = reconstructed.LineCount;
        bool isTape = string.Equals(_decodeType, "vhs", StringComparison.Ordinal);

        double[] renderLineLocations = lines.RenderLineLocations;
        int outputFirstLine = lines.FirstLine;
        VhsChromaPhaseAnalysis? chromaAnalysis = lines.ChromaAnalysis;
        int? fieldTrackPhase = lines.TrackPhase;
        int? laserDiscFieldPhaseId = lines.LaserDiscFieldPhaseId;

        TbcLineResampler.ResamplingPlan? renderResamplingPlan =
            span.Chroma is { Length: > 0 } || _useApproxFloat32FieldPayloads
                ? _renderer.PrepareFieldResampling(renderLineLocations, outputFirstLine)
                : null;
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
                && !_laserDiscPayload.WritesRfTbc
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
                _fieldHistory.LaserDiscAgcConverter,
                fieldNumber,
                _diagnosticLogger);
            if (laserDiscAgcAdjusted)
            {
                _fieldHistory.LaserDiscAgcConverter = agcConverter;
            }

            VideoOutputConverter? fieldConverter = agcConverter
                ?? (_vhsSyncDetector is not null && !prepared.ExplicitThreshold
                    ? activeVideoOutput
                    : null)
                ?? prepared.ConverterOverride
                ?? _fieldHistory.LaserDiscAgcConverter
                ?? FieldSynchronizer.LaserDiscSyncConverter;
            if (_decodeLaserDiscVbi)
            {
                _fieldHistory.PreviousLaserDiscSkipCheckScore = LaserDiscPlayerSkipDetector.ScorePreviousFieldEnd(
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
                    return FieldDecodeStart.Pending(_vhsWavefront.Begin(
                        reconstructed, geometry, wavefrontPlan, chromaBurstSamples!, chromaAnalysis!,
                        wavefrontOutput, wavefrontChroma, syncConfidence, laserDiscAgcAdjusted));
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
                TbcFieldPayloadResult payload;
                try
                {
                    payload = _payloadRenderer.Render(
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
                            ? () => _dropoutDetector.Detect(span, lineLocations, timing, parity.IsFirstField, fieldConverter ?? _videoOutput)
                            : null);
                }
                finally
                {
                    TbcLineResampler.ResamplingPlan? plan = renderResamplingPlan;
                    renderResamplingPlan = null;
                    plan?.Dispose();
                }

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
                    dropouts = _dropoutDetector.Detect(span, lineLocations, timing, parity.IsFirstField, fieldConverter ?? _videoOutput);
                }
                short[]? efm = LaserDiscFieldPayloadBuilder.SliceFieldEfm(span.Efm, lineLocations.Locations, currentFieldLineCount);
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
                int[]? vbiData = _laserDiscVbi.Decode(span.Video, lineLocations, parity.IsFirstField);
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

                _fieldHistory.CommitDecodedField(
                    reconstructed, lineLocations, syncConfidence, isTape, _renderer.UseCvbsReceiver);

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
            renderResamplingPlan?.Dispose();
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
            span, explicitThreshold, _fieldHistory.LaserDiscAgcConverter, _diagnosticLogger, allowSavedLevels, fallbackToSavedLevels);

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
            _fieldHistory.PreviousLaserDiscPalFieldPhaseId,
            _fieldHistory.PreviousLaserDiscPalPhaseAdjustments);
        _fieldHistory.CommitLaserDiscPalPhase(phaseId, adjustments);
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
            parallelizeLaserDiscLines, ref _fieldHistory.LaserDiscNtscPhaseAdjustMedian);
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

    internal short[]? DownscaleAnalogAudio(
        LaserDiscAnalogAudioBlock? audio,
        IReadOnlyList<double> lineLocations,
        int fieldLineCount,
        long fieldStartSample,
        int decodedFieldNumber,
        bool? isFirstField)
        => _laserDiscPayload.DownscaleAnalogAudio(
            audio, lineLocations, fieldLineCount, fieldStartSample, decodedFieldNumber, isFirstField,
            _fieldHistory.PreviousAnalogAudioStartSample, _fieldHistory.PreviousAnalogAudioFieldNumber, _diagnosticLogger);

    private short[]? BuildRfTbc(
        double[] input,
        IReadOnlyList<double> lineLocations,
        int fieldLineCount)
        => _laserDiscPayload.BuildRfTbc(input, lineLocations, fieldLineCount);

    internal static float MeanAudioFloat32(ReadOnlySpan<double> values)
        => LaserDiscFieldPayloadBuilder.MeanAudioFloat32(values);

    private int LaserDiscLineOffset(bool? isFirstField)
        => LaserDiscLineTiming.FieldLineOffset(FormatCatalog.ParentSystem(_system) == "PAL", isFirstField);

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
