using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.InteropServices;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Rf;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

public sealed record CvbsDecodeOptions(bool AutoSync, VideoOutputConverter VideoOutput);

public sealed class RfBlockDecodePipeline : IDisposable
{
    // Bounds the idle reuse reservoir at the decoded cache's maximum configured capacity.
    internal const int MaximumRetainedStreamOutputBufferSets = 48;
    private readonly IRfSampleLoader _loader;
    private readonly DecodeFilterSet _filters;
    private readonly DecodeFilterOptions _filterOptions;
    private readonly RfDemodulator _demodulator;
    private readonly ApproxRfFilterBank? _approxFilterBank;
    private readonly RfVideoReferenceFilterSet? _referenceFilters;
    private readonly CvbsDecodeOptions? _cvbsOptions;
    private readonly ThreadLocal<IppRealFft>? _cvbsIpp;
    private readonly IRfInputProcessor? _inputProcessor;
    private readonly IReusableRfSampleLoader? _reusableStreamInputLoader;
    private readonly Action<string, string>? _diagnosticLogger;
    private readonly AsyncLocal<Action<string, string>?> _diagnosticLoggerOverride = new();
    private readonly bool _retainRfDiagnosticChannels;
    private readonly bool _useCompactApproxFloat32Outputs;
    private readonly bool _useDirectStreamOutputBufferLease;
    private readonly bool _useApproxFrequencyDomainChroma;
    private readonly bool _useCurrentChromaShiftDc;
    private readonly bool _useNumpyComplexVhsAnalytic;
    private readonly IppSos32FilterPool? _chromaBurstIppSos;
    private readonly IppSos32FilterPool? _vhsEnvelopeIppSos;
    private readonly ConcurrentStack<StreamBlockOutputBuffers> _streamOutputBufferPool = new();
    private readonly ConditionalWeakTable<RfPipelineBlock, StreamBlockOutputBuffers>
        _streamOutputBufferLeases = new();
    private readonly object _streamOutputBufferLeaseOwner = new();
    private int _retainedStreamOutputBufferSetCount;
    private int _createdStreamOutputBufferSetCount;
    private int _streamOutputBufferPoolDisposed;

    public RfBlockDecodePipeline(
        IRfSampleLoader loader,
        DecodeFilterSet filters,
        double sampleRateHz,
        DecodeFilterOptions? filterOptions = null,
        CvbsDecodeOptions? cvbsOptions = null,
        IRfInputProcessor? inputProcessor = null,
        Action<string, string>? diagnosticLogger = null,
        bool retainRfDiagnosticChannels = true,
        DspBackend dspBackend = DspBackend.Exact,
        UpstreamBehaviorProfile upstreamBehaviorProfile =
            UpstreamBehaviorProfile.V040)
        : this(
            loader,
            filters,
            sampleRateHz,
            filterOptions,
            cvbsOptions,
            inputProcessor,
            diagnosticLogger,
            retainRfDiagnosticChannels,
            dspBackend,
            approxProvider: null,
            upstreamBehaviorProfile: upstreamBehaviorProfile,
            parallelizeVhsInverseStaging: false)
    {
    }

    internal RfBlockDecodePipeline(
        IRfSampleLoader loader,
        DecodeFilterSet filters,
        double sampleRateHz,
        DecodeFilterOptions? filterOptions,
        CvbsDecodeOptions? cvbsOptions,
        IRfInputProcessor? inputProcessor,
        Action<string, string>? diagnosticLogger,
        bool retainRfDiagnosticChannels,
        DspBackend dspBackend,
        ApproxProvider? approxProvider,
        UpstreamBehaviorProfile upstreamBehaviorProfile,
        bool parallelizeVhsInverseStaging,
        int vhsInverseCompanionWorkerThreads = 1,
        bool useImmutableApproxFilterBank = false,
        bool useCompactApproxFloat32Outputs = false,
        bool useDirectStreamOutputBufferLease = false,
        bool useApproxFrequencyDomainChroma = false,
        IVhsCudaRealFft? vhsCudaFft = null,
        Func<int, IVhsRealFftPlan>? vhsRealFftPlanFactory = null)
    {
        _loader = loader;
        _filters = filters;
        _filterOptions = filterOptions ?? new DecodeFilterOptions();
        _demodulator = new RfDemodulator(
            sampleRateHz,
            dspBackend,
            parallelizeVhsInverseStaging,
            vhsInverseCompanionWorkerThreads: vhsInverseCompanionWorkerThreads,
            approxProvider: approxProvider,
            vhsCudaFft: vhsCudaFft,
            vhsRealFftPlanFactory: vhsRealFftPlanFactory);
        _approxFilterBank = useImmutableApproxFilterBank
            && dspBackend == DspBackend.ApproxFast
            ? ApproxRfFilterBank.Create(filters, filters.RfVideo.Length)
            : null;
        _referenceFilters = filters.LdVideoBurst is null && filters.LdVideoPilot is null && !_filterOptions.LdClipDemodForVideo
            ? null
            : new RfVideoReferenceFilterSet(
                filters.LdVideoBurst,
                filters.LdVideoBurstOffset,
                filters.LdVideoPilot,
                _filterOptions.LdClipDemodForVideo);
        _cvbsOptions = cvbsOptions;
        if (cvbsOptions is not null && dspBackend == DspBackend.IppFast)
        {
            _cvbsIpp = new ThreadLocal<IppRealFft>(
                () => new IppRealFft(filters.VideoLowPass05.Length), trackAllValues: true);
        }
        _inputProcessor = inputProcessor;
        _reusableStreamInputLoader = !retainRfDiagnosticChannels
            && cvbsOptions is null
            && inputProcessor is null
            ? loader as IReusableRfSampleLoader
            : null;
        _diagnosticLogger = diagnosticLogger;
        _retainRfDiagnosticChannels = retainRfDiagnosticChannels;
        _useCompactApproxFloat32Outputs = useCompactApproxFloat32Outputs
            && dspBackend == DspBackend.ApproxFast
            && !retainRfDiagnosticChannels
            && !_filterOptions.ExportRawTbc
            && !_filters.ChromaBurstUsesDemodulatedVideo;
        _useDirectStreamOutputBufferLease = useDirectStreamOutputBufferLease
            && _useCompactApproxFloat32Outputs;
        _useApproxFrequencyDomainChroma = useApproxFrequencyDomainChroma
            && _useCompactApproxFloat32Outputs
            && upstreamBehaviorProfile == UpstreamBehaviorProfile.Current
            && _approxFilterBank is not null
            && !_approxFilterBank.ChromaBurst.IsEmpty
            && _filters.ChromaBurstSos is not null
            && _filterOptions.FmDemodulatorMode == RfFmDemodulatorMode.VhsRustApproximation
            && (_filterOptions.RfHighBoost is null
                || _filterOptions.RfHighBoost.Multiplier == 0.0)
            && !_filterOptions.UseChromaAfc
            && !_filters.ChromaBurstUsesDemodulatedVideo
            && _filters.ChromaBurstAudioNotch is null
            && _filters.ChromaBurstVideoNotch is null;
        _useCurrentChromaShiftDc =
            upstreamBehaviorProfile == UpstreamBehaviorProfile.Current;
        _useNumpyComplexVhsAnalytic = DspBackendKernelPolicy.UsesManagedExactSemantics(dspBackend);
        if (DspBackendKernelPolicy.UsesIpp(dspBackend, approxProvider))
        {
            _chromaBurstIppSos = _useApproxFrequencyDomainChroma
                ? null
                : IppSos32FilterPool.TryCreate(filters.ChromaBurstSos);
            _vhsEnvelopeIppSos = IppSos32FilterPool.TryCreate(filters.VhsEnvelopeSos);
        }

    }

    public IRfInputProcessor? InputProcessor => _inputProcessor;

    internal int RfHighPassOffset => _filters.RfHighPassOffset;

    internal bool RetainsRfDiagnosticChannels => _retainRfDiagnosticChannels;

    internal DspBackend ActiveDspBackend => _demodulator.DspBackend;

    internal bool UsesIppComplexFft => _demodulator.UsesIppComplexFft;

    internal bool CanOmitEnvelopeForOwnedImmediateLaserDisc =>
        _filterOptions.LdClipDemodForVideo
        && _retainRfDiagnosticChannels
        && _cvbsOptions is null
        && _demodulator.DspBackend is DspBackend.Exact or DspBackend.IppFast
        && _filterOptions.FmDemodulatorMode == RfFmDemodulatorMode.ConjugateProduct
        && (_filterOptions.RfHighBoost is null || _filterOptions.RfHighBoost.Multiplier == 0.0);

    private bool CanUseOwnedLaserDiscCuda =>
        CanOmitEnvelopeForOwnedImmediateLaserDisc
        && ActiveDspBackend == DspBackend.Exact
        && !RequiresSequentialBlockDecode;

    internal bool HasLaserDiscEfm => _filters.LdEfm is not null;

    internal Complex[]? LaserDiscCudaEfmFilter =>
        CanUseOwnedLaserDiscCuda
        && _filters.LdEfm is { Length: LaserDiscEfmScratchHandoff.BlockLength } filter
            ? filter
            : null;

    internal bool CanDeferOwnedLaserDiscPostFmVideo =>
        CanUseOwnedLaserDiscCuda
        && HasOwnedLaserDiscPostFmVideoGeometry
        && LaserDiscCudaVideo.SupportsFilters(_filters);

    internal bool CanCompactOwnedLaserDiscPostFmVideo =>
        ActiveDspBackend == DspBackend.IppFast
        && CanOmitEnvelopeForOwnedImmediateLaserDisc
        && !RequiresSequentialBlockDecode
        && HasOwnedLaserDiscPostFmVideoGeometry
        && _filters.Video.Length == LaserDiscEfmScratchHandoff.BlockLength
        && _filters.VideoLowPass05.Length == LaserDiscEfmScratchHandoff.BlockLength
        && _filters.VideoLowPass05Offset == 32;

    internal bool CanDeferOwnedCudaRfHighPass =>
        CanDeferOwnedLaserDiscPostFmVideo && !HasLaserDiscEfm && _filters.LdAnalogAudio is not null
        && _filters.RfHighPass.Length == LaserDiscEfmScratchHandoff.BlockLength;

    internal void EnableCudaIppRfFftIfAvailable(int workerThreads, CancellationToken cancellationToken)
    {
        const int audioFftLength = 1024;
        if (_filters.LdAnalogAudio is { Left.BinCount: audioFftLength, Right.BinCount: audioFftLength })
        {
            _demodulator.EnableCudaIppRfFftIfAvailable(
                LaserDiscEfmScratchHandoff.BlockLength, audioFftLength, workerThreads, cancellationToken);
        }
    }

    internal bool CanReuseOwnedExactLaserDiscS0 =>
        ActiveDspBackend == DspBackend.Exact
        && CanOmitEnvelopeForOwnedImmediateLaserDisc
        && !RequiresSequentialBlockDecode
        && HasOwnedLaserDiscPostFmVideoGeometry
        && _filters.Video.Length == LaserDiscEfmScratchHandoff.BlockLength
        && _filters.VideoLowPass05.Length == LaserDiscEfmScratchHandoff.BlockLength
        && _filters.VideoLowPass05Offset == 32
        && _filters.LdEfm is { Length: LaserDiscEfmScratchHandoff.BlockLength }
        && _filters.LdAnalogAudio is not null;

    internal bool CanProjectOwnedExactLdRawDemod =>
        CanReuseOwnedExactLaserDiscS0
        && _filterOptions.FmDemodulatorMode == RfFmDemodulatorMode.ConjugateProduct
        && _filterOptions.DiffDemodRepair is null
        && _filterOptions.SharpnessEq is null
        && _filterOptions.ChromaTrap is null;

    internal void EnableOwnedExactPostDemodPairedInverse()
        => _demodulator.EnableOwnedExactPostDemodPairedInverse();

    private bool HasOwnedLaserDiscPostFmVideoGeometry =>
        _demodulator.SampleRateHz == 40_000_000.0
        && Avx2.IsSupported && Fma.IsSupported
        && !_filterOptions.LdPalV4300DNotch
        && !_filterOptions.ExportRawTbc
        && _filterOptions.NonlinearDeemphasis is null
        && _filterOptions.SubDeemphasis is null
        && _filterOptions.BetamaxFscNotchHz is null
        && _filters.ChromaBurst is null && _filters.ChromaBurstSos is null
        && _referenceFilters is
        {
            ClipDemodForVideo: true,
            VideoBurst: { Length: LaserDiscEfmScratchHandoff.BlockLength },
            VideoBurstOffset: 40,
            VideoPilot: null
        };

    internal bool ParallelizesVhsInverseStaging =>
        _demodulator.ParallelizesVhsInverseStaging;

    internal int VhsInverseCompanionWorkerThreads =>
        _demodulator.VhsInverseCompanionWorkerThreads;

    internal bool IsVhsInverseCompanionSchedulerCreated =>
        _demodulator.IsVhsInverseCompanionSchedulerCreated;

    internal bool UsesIppVhsEnvelopeSos => _vhsEnvelopeIppSos is not null;

    internal int CreatedIppVhsEnvelopeSosContextCount =>
        _vhsEnvelopeIppSos?.CreatedContextCount ?? 0;

    internal int RetainedIppVhsEnvelopeSosContextCount =>
        _vhsEnvelopeIppSos?.RetainedContextCount ?? 0;

    internal bool RequiresSequentialBlockDecode => _filterOptions.SharpnessEq is not null;

    internal int RetainedStreamOutputBufferSetCount =>
        Volatile.Read(ref _retainedStreamOutputBufferSetCount);

    internal int CreatedStreamOutputBufferSetCount =>
        Volatile.Read(ref _createdStreamOutputBufferSetCount);

    internal bool UsesDirectStreamOutputBufferLease =>
        _useDirectStreamOutputBufferLease;

    internal bool UsesApproxFrequencyDomainChroma =>
        _useApproxFrequencyDomainChroma;

    internal IDisposable PushDiagnosticLogger(Action<string, string> diagnosticLogger)
    {
        ArgumentNullException.ThrowIfNull(diagnosticLogger);
        Action<string, string>? previous = _diagnosticLoggerOverride.Value;
        _diagnosticLoggerOverride.Value = diagnosticLogger;
        return new DiagnosticLoggerScope(this, previous);
    }

    public RfDemodulatedBlock? DecodeBlock(Stream stream, long sample, int blockLength)
    {
        return DecodeBlockWithInput(stream, sample, blockLength)?.Demodulated;
    }

    internal LaserDiscAnalogAudioBlock ApplyLaserDiscAnalogAudioPhase2(LaserDiscAnalogAudioBlock fieldAudio)
    {
        return _filters.LdAnalogAudio is null
            ? fieldAudio
            : LaserDiscAnalogAudioPhase2.Apply(fieldAudio, _filters.LdAnalogAudio);
    }


    internal LaserDiscAnalogAudioBlock ApplyLaserDiscAnalogAudioPhase2(
        LaserDiscAnalogAudioBlock fieldAudio,
        int workerBudget)
    {
        return _filters.LdAnalogAudio is null
            ? fieldAudio
            : LaserDiscAnalogAudioPhase2.ApplyForDecode(fieldAudio, _filters.LdAnalogAudio, workerBudget);
    }

    public RfPipelineBlock? DecodeBlockWithInput(Stream stream, long sample, int blockLength)
    {
        double[]? input = LoadBlockInput(stream, sample, blockLength);
        if (input is null)
        {
            return null;
        }

        return DecodePreparedBlock(input);
    }

    internal RfPipelineBlock? DecodeStreamBlockWithInput(
        Stream stream,
        long sample,
        int blockLength,
        Complex[]? rfMtfOverride = null,
        double[]? ownedImmediateEnvelopeShape = null,
        bool compactRfHighPass = false,
        bool projectRawDemod = false)
    {
        double[]? input = LoadStreamBlockInput(stream, sample, blockLength);
        if (input is null)
        {
            return null;
        }

        try
        {
            return DecodePreparedStreamBlock(input, rfMtfOverride: rfMtfOverride,
                ownedImmediateEnvelopeShape: ownedImmediateEnvelopeShape,
                compactRfHighPass: compactRfHighPass,
                projectRawDemod: projectRawDemod);
        }
        finally
        {
            ReturnStreamBlockInput(input);
        }
    }

    internal double[]? LoadBlockInput(Stream stream, long sample, int blockLength)
    {
        ExactBufferedCpuTail.Fence();
        double[]? loadedInput = _loader.Read(stream, sample, blockLength);
        return loadedInput is null
            ? null
            : _inputProcessor?.Process(loadedInput) ?? loadedInput;
    }

    internal double[]? LoadStreamBlockInput(
        Stream stream,
        long sample,
        int blockLength,
        bool parallelDecode = false)
    {
        bool reuse = CanReuseStreamBlockInput(parallelDecode);
        if (ExactBufferedCpuTail.IsActive)
        {
            if (!reuse && _inputProcessor is null
                && ExactBufferedCpuTail.TryLoad(_loader, sample, blockLength, out double[]? input))
            {
                return input;
            }

            ExactBufferedCpuTail.Fence();
        }

        return !reuse
            ? LoadBlockInput(stream, sample, blockLength)
            : _reusableStreamInputLoader!.ReadReusable(stream, sample, blockLength);
    }

    internal void ReturnStreamBlockInput(double[] input, bool parallelDecode = false)
    {
        if (CanReuseStreamBlockInput(parallelDecode))
        {
            _reusableStreamInputLoader!.ReturnReusable(input);
        }
    }

    private bool CanReuseStreamBlockInput(bool parallelDecode)
        => _reusableStreamInputLoader is not null
            && (parallelDecode || _reusableStreamInputLoader.ReuseForSequentialDecode);

    internal RfPipelineBlock DecodePreparedBlock(double[] input, bool reportDiagnostics = true)
        => DecodePreparedBlockCore(
            input,
            reportDiagnostics,
            retainRfDiagnosticChannels: true,
            reuseStreamOutputBuffers: false,
            includeAnalyticOutput: true);

    internal RfPipelineBlock DecodePreparedStreamBlock(
        double[] input,
        bool reportDiagnostics = true,
        Complex[]? rfMtfOverride = null,
        double[]? ownedImmediateEnvelopeShape = null,
        bool deferEfm = false,
        bool deferPostFmVideo = false,
        bool compactPostFmVideo = false,
        bool reuseOwnedLaserDiscS0 = false,
        RfDemodulator.DeferredLaserDiscHighPass[]? deferredHighPass = null,
        int deferredHighPassOrdinal = -1,
        bool compactRfHighPass = false,
        bool projectRawDemod = false)
        => DecodePreparedBlockCore(
            input,
            reportDiagnostics,
            _retainRfDiagnosticChannels,
            reuseStreamOutputBuffers: !_retainRfDiagnosticChannels,
            includeAnalyticOutput: !_filterOptions.LdClipDemodForVideo,
            rfMtfOverride,
            ownedImmediateEnvelopeShape,
            deferEfm,
            deferPostFmVideo,
            compactPostFmVideo,
            reuseOwnedLaserDiscS0,
            deferredHighPass,
            deferredHighPassOrdinal,
            compactRfHighPass,
            projectRawDemod);

    private RfPipelineBlock DecodePreparedBlockCore(
        double[] input,
        bool reportDiagnostics,
        bool retainRfDiagnosticChannels,
        bool reuseStreamOutputBuffers,
        bool includeAnalyticOutput,
        Complex[]? rfMtfOverride = null,
        double[]? ownedImmediateEnvelopeShape = null,
        bool deferEfm = false,
        bool deferPostFmVideo = false,
        bool compactPostFmVideo = false,
        bool reuseOwnedLaserDiscS0 = false,
        RfDemodulator.DeferredLaserDiscHighPass[]? deferredHighPass = null,
        int deferredHighPassOrdinal = -1,
        bool compactRfHighPass = false,
        bool projectRawDemod = false)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (deferredHighPass is not null
            && (!deferPostFmVideo || deferEfm || reuseOwnedLaserDiscS0 || !CanDeferOwnedCudaRfHighPass
                || (uint)deferredHighPassOrdinal >= (uint)deferredHighPass.Length))
        {
            throw new InvalidOperationException("RF high-pass deferral requires an owned CUDA video-only block.");
        }
        if (compactPostFmVideo
            && (deferEfm || deferPostFmVideo || !retainRfDiagnosticChannels
                || reuseStreamOutputBuffers || includeAnalyticOutput || !CanCompactOwnedLaserDiscPostFmVideo
                || input.Length != LaserDiscEfmScratchHandoff.BlockLength
                || ownedImmediateEnvelopeShape is not { Length: LaserDiscEfmScratchHandoff.BlockLength }))
        {
            throw new InvalidOperationException("Compact post-FM video requires a compatible private LD CPU block.");
        }

        if (compactRfHighPass
            && (deferEfm || deferPostFmVideo || deferredHighPass is not null || !retainRfDiagnosticChannels
                || reuseStreamOutputBuffers || includeAnalyticOutput || !CanCompactOwnedLaserDiscPostFmVideo
                || input.Length != LaserDiscEfmScratchHandoff.BlockLength
                || ownedImmediateEnvelopeShape is not { Length: LaserDiscEfmScratchHandoff.BlockLength }))
        {
            throw new InvalidOperationException("Compact RF high-pass requires a compatible private IPP LD block.");
        }

        if (projectRawDemod
            && (!CanProjectOwnedExactLdRawDemod || !retainRfDiagnosticChannels || includeAnalyticOutput
                || reuseStreamOutputBuffers || deferEfm || deferPostFmVideo || deferredHighPass is not null
                || compactPostFmVideo || compactRfHighPass
                || input.Length != LaserDiscEfmScratchHandoff.BlockLength
                || ownedImmediateEnvelopeShape is not { Length: LaserDiscEfmScratchHandoff.BlockLength }))
        {
            throw new InvalidOperationException("Raw demod projection requires a compatible private Exact LD block.");
        }

        if (deferPostFmVideo
            && (deferEfm != HasLaserDiscEfm || !retainRfDiagnosticChannels
                || reuseStreamOutputBuffers || includeAnalyticOutput || !CanDeferOwnedLaserDiscPostFmVideo
                || input.Length != LaserDiscEfmScratchHandoff.BlockLength
                || ownedImmediateEnvelopeShape is not { Length: LaserDiscEfmScratchHandoff.BlockLength }))
        {
            throw new InvalidOperationException("Post-FM video requires a compatible private LD CUDA block.");
        }

        if (_cvbsOptions is not null)
        {
            return new RfPipelineBlock(input, DecodeCvbsBlock(input));
        }

        StreamBlockOutputBuffers? streamOutputBuffers = reuseStreamOutputBuffers
            ? RentStreamOutputBuffers(input.Length)
            : null;
        bool useApproxFrequencyDomainChroma = _useApproxFrequencyDomainChroma
            && !retainRfDiagnosticChannels;
        float[]? approxFrequencyDomainChroma = useApproxFrequencyDomainChroma
            ? streamOutputBuffers?.Chroma ?? new float[input.Length]
            : null;
        bool keepCompactChroma = !retainRfDiagnosticChannels
            && !_filterOptions.UseChromaAfc
            && _filters.ChromaBurstSos is not null
            && !_filters.ChromaBurstUsesDemodulatedVideo
            && _filters.ChromaBurstAudioNotch is null
            && _filters.ChromaBurstVideoNotch is null;
        float[]? currentIppChromaDestination = keepCompactChroma
            && _useCurrentChromaShiftDc
            && ActiveDspBackend == DspBackend.IppFast
            && _filters.CurrentChromaBlockGain is not null
            ? streamOutputBuffers?.Chroma ?? new float[input.Length]
            : null;
        Complex[]? leasedInputSpectrum = null;
        try
        {
            Complex[]? inputSpectrum = null;
            if (_filters.LdEfm is not null || _filters.LdAnalogAudio is not null)
            {
                if (reuseOwnedLaserDiscS0 && !deferEfm && !deferPostFmVideo && !compactPostFmVideo
                    && retainRfDiagnosticChannels && !reuseStreamOutputBuffers && !includeAnalyticOutput
                    && CanReuseOwnedExactLaserDiscS0
                    && input.Length == LaserDiscEfmScratchHandoff.BlockLength
                    && ownedImmediateEnvelopeShape is { Length: LaserDiscEfmScratchHandoff.BlockLength })
                {
                    leasedInputSpectrum = ArrayPool<Complex>.Shared.Rent(input.Length);
                    if (leasedInputSpectrum.Length == input.Length)
                    {
                        PocketFftComplex.ForwardDuccRealFull(input, leasedInputSpectrum);
                        inputSpectrum = leasedInputSpectrum;
                    }
                }

                inputSpectrum ??= _demodulator.ForwardLaserDiscFullSpectrum(input);
            }
            // A new call-local holder never enters an output record or pool.
            // The original shared input Forward still precedes this allocation.
            LaserDiscEfmScratchHandoff? efmScratchHandoff = !deferEfm && _filters.LdEfm is not null
                && input.Length == LaserDiscEfmScratchHandoff.BlockLength
                && ownedImmediateEnvelopeShape is { Length: LaserDiscEfmScratchHandoff.BlockLength }
                && CanOmitEnvelopeForOwnedImmediateLaserDisc
                    ? new LaserDiscEfmScratchHandoff(_demodulator)
                    : null;
            RfDemodulatedBlock demodulated = _demodulator.DemodulateCoreForOwnedEfmScratch(
                efmScratchHandoff,
                input,
                _filters.RfVideo,
                _filters.RfHighPass,
                rfMtfOverride ?? _filters.RfMtf,
                _filters.Video,
                _filters.VideoLowPass05,
                _filters.VideoLowPass05Offset,
                _filterOptions.LdPalV4300DNotch,
                _filterOptions.RfHighBoost,
                _filterOptions.DiffDemodRepair,
                _filterOptions.ChromaTrap,
                _filterOptions.SharpnessEq,
                _filterOptions.NonlinearDeemphasis,
                _filterOptions.SubDeemphasis,
                _filterOptions.BetamaxFscNotchHz,
                _referenceFilters,
                _filterOptions.FmDemodulatorMode,
                _filters.VhsEnvelopeSos,
                _filters.VhsRfTopSos,
                inputSpectrum,
                includeRfHighPassOutput: retainRfDiagnosticChannels,
                includeAnalyticOutput: retainRfDiagnosticChannels && includeAnalyticOutput,
                includeDemodRawOutput: retainRfDiagnosticChannels || _filterOptions.ExportRawTbc,
                useNumpyComplexVhsAnalytic: _useNumpyComplexVhsAnalytic,
                outputBuffers: streamOutputBuffers?.Demodulated,
                vhsEnvelopeIppFilter: _vhsEnvelopeIppSos,
                ownedInput: input,
                ownedRfVideoFilter: _filters.RfVideo,
                ownedRfMtfFilter: rfMtfOverride ?? _filters.RfMtf,
                approxFilterBank: _approxFilterBank,
                useApproxRfMtfFilter: rfMtfOverride is null,
                approxChromaFilter: useApproxFrequencyDomainChroma
                    ? _approxFilterBank!.ChromaBurst
                    : default,
                approxChromaDestination: approxFrequencyDomainChroma,
                useApproxDirectFloat32DiffRepair:
                    useApproxFrequencyDomainChroma && _useDirectStreamOutputBufferLease,
                ownedImmediateLaserDiscEnvelopeShape: CanOmitEnvelopeForOwnedImmediateLaserDisc
                    ? ownedImmediateEnvelopeShape : null,
                deferPostFmVideo: deferPostFmVideo,
                compactPostFmVideo: compactPostFmVideo,
                deferredHighPass: deferredHighPass,
                deferredHighPassOrdinal: deferredHighPassOrdinal,
                compactRfHighPass: compactRfHighPass,
                projectRawDemod: projectRawDemod,
                currentIppChromaGain: _filters.CurrentChromaBlockGain,
                currentIppChromaDestination: currentIppChromaDestination);
            Complex[]? efmScratch = efmScratchHandoff?.Take(_demodulator);
            if (reportDiagnostics)
            {
                ReportDiagnostics(demodulated);
            }

            if (deferPostFmVideo)
            {
                // The CUDA wave consumes DemodRaw before field assembly quantizes it.
                QuantizeToFloat32InPlace(demodulated.RfHighPass);
            }
            else if (_filterOptions.LdClipDemodForVideo)
            {
                QuantizeLaserDiscVideoChannels(demodulated);
            }

            if (_filters.ChromaBurst is not null || _filters.ChromaBurstSos is not null)
            {
                float[]? frequencyDomainChroma = demodulated.ChromaFloat32 ?? approxFrequencyDomainChroma;
                float[]? currentChroma = frequencyDomainChroma is null
                    && _filters.CurrentChromaBlockGain is { } blockGain
                    ? DecodeCurrentChromaBlock(
                        _filters.ChromaBurstUsesDemodulatedVideo ? demodulated.Video : input,
                        blockGain,
                        _filters.ChromaOffsetSamples,
                        streamOutputBuffers?.Chroma)
                    : null;
                demodulated = keepCompactChroma
                    ? demodulated with
                    {
                        ChromaFloat32 = currentChroma ?? (frequencyDomainChroma is not null
                            ? ShiftFrequencyDomainChroma(
                                frequencyDomainChroma,
                                _filters,
                                _useCurrentChromaShiftDc)
                            : DecodeChromaBurstFloat32(
                                input,
                                _filters,
                                _useCurrentChromaShiftDc,
                                streamOutputBuffers?.Chroma,
                                _chromaBurstIppSos))
                    }
                    : demodulated with
                    {
                        Chroma = currentChroma is not null
                        ? Array.ConvertAll(currentChroma, static value => (double)value)
                        : _filterOptions.UseChromaAfc
                        ? input.ToArray()
                        : DecodeChromaBurst(
                            _filters.ChromaBurstUsesDemodulatedVideo
                                ? demodulated.Video
                                : input,
                            _filters,
                            _useCurrentChromaShiftDc,
                            _chromaBurstIppSos)
                    };
            }

            if (!deferEfm && _filters.LdEfm is not null)
            {
                inputSpectrum ??= _demodulator.ForwardLaserDiscFullSpectrum(input);
                demodulated = demodulated with
                {
                    Efm = efmScratch is null
                        ? DecodeEfmBlock(inputSpectrum, _filters.LdEfm)
                        : DecodeEfmBlockWithOwnedScratch(inputSpectrum, _filters.LdEfm, efmScratch)
                };
            }

            if (_filters.LdAnalogAudio is not null)
            {
                inputSpectrum ??= _demodulator.ForwardLaserDiscFullSpectrum(input);
                demodulated = demodulated with { AnalogAudio = DecodeAnalogAudioBlock(inputSpectrum, _filters.LdAnalogAudio) };
            }

            if (_filterOptions.ExportRawTbc)
            {
                demodulated = demodulated with { Video = demodulated.DemodRaw };
            }

            if (!retainRfDiagnosticChannels)
            {
                // VHS consumes these arrays only while decoding this block; field assembly needs the retained channels below.
                demodulated = demodulated with { DemodRaw = [], Analytic = [], RfHighPass = [] };
            }

            var pipelineBlock = new RfPipelineBlock(
                retainRfDiagnosticChannels ? input : [],
                demodulated);
            if (streamOutputBuffers is not null)
            {
                if (_useDirectStreamOutputBufferLease)
                {
                    pipelineBlock.AttachStreamOutputBufferLease(streamOutputBuffers);
                }
                else
                {
                    _streamOutputBufferLeases.Add(pipelineBlock, streamOutputBuffers);
                }

                streamOutputBuffers = null;
            }

            return pipelineBlock;
        }
        catch
        {
            if (streamOutputBuffers is not null)
            {
                ReturnStreamOutputBuffers(streamOutputBuffers);
            }

            throw;
        }
        finally
        {
            // S0 is read through CPU EFM and both analog channels. No output
            // record retains it, and another block must get its own lease.
            if (leasedInputSpectrum is not null)
            {
                ArrayPool<Complex>.Shared.Return(leasedInputSpectrum);
            }
        }
    }

    internal double[] CompleteDeferredCudaRfHighPass(RfDemodulator.DeferredLaserDiscHighPass work)
    {
        double[] result = _demodulator.CompleteDeferredLaserDiscHighPass(work, _filters.RfHighPass);
        QuantizeToFloat32InPlace(result);
        return result;
    }

    internal void ReportDeferredDiagnostics(RfPipelineBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        ReportDiagnostics(block.Demodulated);
    }

    internal void ReleaseStreamBlock(RfPipelineBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        if (_useDirectStreamOutputBufferLease)
        {
            if (block.TryTakeStreamOutputBufferLease(
                    _streamOutputBufferLeaseOwner) is { } directBuffers)
            {
                ReturnStreamOutputBuffers(directBuffers);
            }
        }
        else if (_streamOutputBufferLeases.TryGetValue(
                     block,
                     out StreamBlockOutputBuffers? buffers)
                 && _streamOutputBufferLeases.Remove(block))
        {
            ReturnStreamOutputBuffers(buffers);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _streamOutputBufferPoolDisposed, 1) != 0)
        {
            return;
        }

        while (_streamOutputBufferPool.TryPop(out _))
        {
            Interlocked.Decrement(ref _retainedStreamOutputBufferSetCount);
        }

        try
        {
            _chromaBurstIppSos?.Dispose();
            try
            {
                _vhsEnvelopeIppSos?.Dispose();
            }
            finally
            {
                _demodulator.Dispose();
            }
        }
        finally
        {
            if (_cvbsIpp is not null)
            {
                foreach (IppRealFft fft in _cvbsIpp.Values)
                {
                    fft.Dispose();
                }
                _cvbsIpp.Dispose();
            }
            _inputProcessor?.Dispose();
        }
    }

    private StreamBlockOutputBuffers RentStreamOutputBuffers(int length)
    {
        while (_streamOutputBufferPool.TryPop(out StreamBlockOutputBuffers? buffers))
        {
            Interlocked.Decrement(ref _retainedStreamOutputBufferSetCount);
            if (buffers.Length == length)
            {
                return buffers;
            }
        }

        Interlocked.Increment(ref _createdStreamOutputBufferSetCount);
        return new StreamBlockOutputBuffers(
            length,
            _useCompactApproxFloat32Outputs,
            _streamOutputBufferLeaseOwner);
    }

    private void ReturnStreamOutputBuffers(StreamBlockOutputBuffers buffers)
    {
        if (Volatile.Read(ref _streamOutputBufferPoolDisposed) != 0)
        {
            return;
        }

        int retained = Interlocked.Increment(ref _retainedStreamOutputBufferSetCount);
        if (retained > MaximumRetainedStreamOutputBufferSets)
        {
            Interlocked.Decrement(ref _retainedStreamOutputBufferSetCount);
            return;
        }

        _streamOutputBufferPool.Push(buffers);
        if (Volatile.Read(ref _streamOutputBufferPoolDisposed) != 0
            && _streamOutputBufferPool.TryPop(out _))
        {
            Interlocked.Decrement(ref _retainedStreamOutputBufferSetCount);
        }
    }

    private void ReportDiagnostics(RfDemodulatedBlock demodulated)
    {
        if (demodulated.VhsWeakRfSignal)
        {
            (_diagnosticLoggerOverride.Value ?? _diagnosticLogger)?.Invoke(
                "WARNING",
                "RF signal is weak. Is your deck tracking properly?");
        }
    }

    private sealed class DiagnosticLoggerScope(
        RfBlockDecodePipeline owner,
        Action<string, string>? previous) : IDisposable
    {
        private RfBlockDecodePipeline? _owner = owner;

        public void Dispose()
        {
            RfBlockDecodePipeline? currentOwner = Interlocked.Exchange(ref _owner, null);
            if (currentOwner is not null)
            {
                currentOwner._diagnosticLoggerOverride.Value = previous;
            }
        }
    }

    private static double[] DecodeChromaBurst(
        ReadOnlySpan<double> input,
        DecodeFilterSet filters,
        bool useCurrentChromaShiftDc,
        IppSos32FilterPool? ippFilter = null)
    {
        bool retainFloat32 = filters.ChromaBurstSos is not null
            && !filters.ChromaBurstUsesDemodulatedVideo;
        double[] chroma = filters.ChromaBurstSos is not null
            ? retainFloat32
                ? ApplyFloat32SosToDouble(filters.ChromaBurstSos, input, ippFilter)
                : SosFilter.ApplyForwardBackward(filters.ChromaBurstSos, input)
            : FilterRealSignal(
                PocketFftComplex.ForwardReal(input),
                filters.ChromaBurst ?? throw new InvalidOperationException("A chroma burst filter is required."));
        if (filters.ChromaBurstAudioNotch is not null)
        {
            chroma = IirFilter.ApplyForwardBackward(filters.ChromaBurstAudioNotch, chroma);
            retainFloat32 = false;
        }

        if (filters.ChromaBurstVideoNotch is not null)
        {
            chroma = IirFilter.ApplyForwardBackward(filters.ChromaBurstVideoNotch, chroma);
            retainFloat32 = false;
        }

        if (retainFloat32)
        {
            return useCurrentChromaShiftDc
                ? VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32CurrentInPlace(
                    chroma,
                    filters.ChromaOffsetSamples)
                : VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32InPlace(
                    chroma,
                    filters.ChromaOffsetSamples);
        }

        return VhsChromaDecoder.ShiftChromaAndRemoveDcInPlace(
            chroma,
            filters.ChromaOffsetSamples);
    }

    internal static float[] DecodeCurrentChromaBlock(
        ReadOnlySpan<double> input, ReadOnlySpan<Complex> gain, int offset, float[]? destination = null)
    {
        float[] chroma = destination ?? new float[input.Length];
        PocketFftComplex.FilterDuccRealToSingle(input, gain, chroma.AsSpan(0, input.Length));
        return VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32CurrentInPlace(chroma, offset);
    }

    private static float[] ShiftFrequencyDomainChroma(
        float[] chroma,
        DecodeFilterSet filters,
        bool useCurrentChromaShiftDc)
        => useCurrentChromaShiftDc
            ? VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32CurrentInPlace(
                chroma,
                filters.ChromaOffsetSamples)
            : VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32InPlace(
                chroma,
                filters.ChromaOffsetSamples);

    private static float[] DecodeChromaBurstFloat32(
        ReadOnlySpan<double> input,
        DecodeFilterSet filters,
        bool useCurrentChromaShiftDc,
        float[]? destination = null,
        IppSos32FilterPool? ippFilter = null)
    {
        IReadOnlyList<SosSection> chromaBurstSos = filters.ChromaBurstSos
            ?? throw new InvalidOperationException("A float32 chroma burst SOS filter is required.");
        float[] chroma;
        if (destination is null)
        {
            chroma = SosFilter.ApplyForwardBackwardFloat32ToSingle(
                chromaBurstSos,
                input,
                ippFilter: ippFilter);
        }
        else
        {
            SosFilter.ApplyForwardBackwardFloat32ToSingle(
                chromaBurstSos,
                input,
                destination,
                ippFilter: ippFilter);
            chroma = destination;
        }

        return useCurrentChromaShiftDc
            ? VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32CurrentInPlace(
                chroma,
                filters.ChromaOffsetSamples)
            : VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32InPlace(
                chroma,
                filters.ChromaOffsetSamples);
    }

    private static double[] ApplyFloat32SosToDouble(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<double> input,
        IppSos32FilterPool? ippFilter)
    {
        var output = new double[input.Length];
        SosFilter.ApplyForwardBackwardFloat32(
            sections,
            input,
            output,
            ippFilter: ippFilter);
        return output;
    }

    private RfDemodulatedBlock DecodeCvbsBlock(ReadOnlySpan<double> input)
    {
        IppRealFft? ipp = _cvbsIpp?.Value;
        Complex[] inputHalfSpectrum = Forward(input);
        double[] reconstructedInput = InverseCvbs(inputHalfSpectrum, input.Length, ipp);
        Complex[] Forward(ReadOnlySpan<double> data)
        {
            if (ipp is null)
            {
                return PocketFftComplex.ForwardDuccReal(data);
            }

            var output = new Complex[ipp.SpectrumLength];
            ipp.Forward(data, output);
            return output;
        }
        double[] luma = _cvbsOptions!.AutoSync
            ? reconstructedInput
            : ConvertCvbsRawToHz(reconstructedInput, _cvbsOptions.VideoOutput);
        if (_filterOptions.ChromaTrap is not null)
        {
            luma = RfDemodulator.ApplyChromaTrap(luma, _demodulator.SampleRateHz, _filterOptions.ChromaTrap.FscHz);
        }

        if (_filterOptions.VideoNotchHz is { } notchHz)
        {
            luma = IirFilter.ApplyForwardBackward(
                IirFilterDesign.Notch(
                    notchHz / (_demodulator.SampleRateHz / 2.0),
                    _filterOptions.VideoNotchQ),
                luma);
        }

        Complex[] lumaSpectrum = Forward(luma);
        double[] video = luma.ToArray();
        double[] videoLowPass = FilterCvbsRealSignal(
            lumaSpectrum,
            _filters.VideoLowPass05,
            luma.Length,
            ipp);
        if (_filters.VideoLowPass05Offset != 0)
        {
            videoLowPass = FrequencyDomainFilter.Roll(videoLowPass, -_filters.VideoLowPass05Offset);
        }

        double[]? videoBurst = _filters.CvbsVideoBurst is null
            ? null
            : FilterCvbsRealSignal(lumaSpectrum, _filters.CvbsVideoBurst, luma.Length, ipp);
        if (videoBurst is not null)
        {
            for (int i = 0; i < videoBurst.Length; i++)
            {
                videoBurst[i] = (float)videoBurst[i];
            }
        }

        double[] envelope = new double[luma.Length];
        for (int i = 0; i < envelope.Length; i++)
        {
            envelope[i] = Math.Abs(luma[i]);
        }

        return new RfDemodulatedBlock(
            video,
            luma.ToArray(),
            [],
            envelope,
            videoLowPass,
            luma.ToArray(),
            VideoBurst: videoBurst);
    }

    public static double[] ConvertCvbsRawToHz(ReadOnlySpan<double> input, VideoOutputConverter converter)
    {
        var output = new double[input.Length];
        double whiteHz = converter.IreToHz(100.0);
        double syncHz = converter.IreToHz(converter.VSyncIre);
        for (int i = 0; i < output.Length; i++)
        {
            double luma = input[i] + (ushort.MaxValue / 2.0);
            luma /= 4.0 * ushort.MaxValue;
            luma *= whiteHz;
            luma += syncHz;
            output[i] = luma;
        }

        return output;
    }

    private static double[] FilterRealSignal(ReadOnlySpan<Complex> spectrum, ReadOnlySpan<Complex> filter)
    {
        if (filter.Length != spectrum.Length)
        {
            throw new ArgumentException("Frequency filter length must match input block length.", nameof(filter));
        }

        var filtered = new Complex[spectrum.Length];
        for (int i = 0; i < filtered.Length; i++)
        {
            filtered[i] = spectrum[i] * filter[i];
        }

        Complex[] complex = PocketFftComplex.Inverse(filtered);
        var real = new double[complex.Length];
        for (int i = 0; i < real.Length; i++)
        {
            real[i] = complex[i].Real;
        }

        return real;
    }

    private static double[] FilterCvbsRealSignal(
        ReadOnlySpan<Complex> halfSpectrum,
        ReadOnlySpan<Complex> fullFilter,
        int realLength, IppRealFft? ipp)
    {
        int expectedHalfLength = (realLength / 2) + 1;
        if (halfSpectrum.Length != expectedHalfLength)
        {
            throw new ArgumentException("Half-spectrum length must match the real input length.", nameof(halfSpectrum));
        }

        if (fullFilter.Length < expectedHalfLength)
        {
            throw new ArgumentException("Frequency filter is shorter than the real half-spectrum.", nameof(fullFilter));
        }

        var filtered = new Complex[expectedHalfLength];
        NumpyComplexMultiply.Apply(halfSpectrum, fullFilter[..expectedHalfLength], filtered);

        return InverseCvbs(filtered, realLength, ipp);
    }

    private static double[] InverseCvbs(ReadOnlySpan<Complex> input, int length, IppRealFft? ipp)
    {
        if (ipp is null)
        {
            return PocketFftComplex.InverseDuccReal(input, length);
        }

        var output = new double[length];
        ipp.Inverse(input, output);
        return output;
    }

    private short[] DecodeEfmBlock(ReadOnlySpan<Complex> spectrum, ReadOnlySpan<Complex> efmFilter)
    {
        Complex[] filtered = FilterLaserDiscSignal(spectrum, efmFilter);
        return ConvertEfmSamplesToInt16(filtered);
    }

    private short[] DecodeEfmBlockWithOwnedScratch(
        ReadOnlySpan<Complex> spectrum,
        ReadOnlySpan<Complex> efmFilter,
        Complex[]? scratch)
    {
        // Decline before any write; the old path retains its length exception.
        // Even same-start aliases would corrupt S0 before analog phase1 reads it.
        if (scratch is not { Length: LaserDiscEfmScratchHandoff.BlockLength }
            || scratch.Length != spectrum.Length
            || efmFilter.Length != spectrum.Length
            || MemoryMarshal.AsBytes(spectrum).Overlaps(MemoryMarshal.AsBytes(scratch.AsSpan()))
            || MemoryMarshal.AsBytes(efmFilter).Overlaps(MemoryMarshal.AsBytes(scratch.AsSpan())))
        {
            return DecodeEfmBlock(spectrum, efmFilter);
        }

        ComplexMultiply.Apply(spectrum, efmFilter, scratch);
        _demodulator.InverseLaserDiscFullSpectrumInPlace(
            scratch,
            useDuccExact: false);
        return ConvertEfmSamplesToInt16(scratch);
    }

    internal static short[] ConvertEfmSamplesToInt16(ReadOnlySpan<Complex> filtered)
    {
        var output = new short[filtered.Length];
        int index = 0;
        if (Avx2.IsSupported)
        {
            Vector256<double> minimum = Vector256.Create((double)short.MinValue);
            Vector256<double> maximum = Vector256.Create((double)short.MaxValue);
            ReadOnlySpan<double> components = MemoryMarshal.Cast<Complex, double>(filtered);
            ref double source = ref MemoryMarshal.GetReference(components);
            ref short destination = ref MemoryMarshal.GetArrayDataReference(output);
            int vectorizedEnd = output.Length - (output.Length % 4);
            for (; index < vectorizedEnd; index += 4)
            {
                nuint offset = (nuint)(index * 2);
                Vector256<double> lower = Vector256.LoadUnsafe(ref source, offset);
                Vector256<double> upper = Vector256.LoadUnsafe(ref source, offset + 4);
                Vector256<double> real = Avx2.Permute4x64(Avx.UnpackLow(lower, upper), 0xD8);
                if (Avx.MoveMask(Avx.Compare(real, real, FloatComparisonMode.UnorderedNonSignaling)) != 0)
                {
                    // Preserve Math.Clamp and unchecked cast behavior for every
                    // real NaN lane; imaginary components never affect EFM.
                    for (int lane = 0; lane < 4; lane++)
                    {
                        double clipped = Math.Clamp(filtered[index + lane].Real, short.MinValue, short.MaxValue);
                        output[index + lane] = (short)clipped;
                    }
                    continue;
                }

                real = Avx.Min(Avx.Max(real, minimum), maximum);
                Vector128<int> converted = Avx.ConvertToVector128Int32WithTruncation(real);
                Sse2.PackSignedSaturate(converted, Vector128<int>.Zero)
                    .GetLower().StoreUnsafe(ref destination, (nuint)index);
            }
        }

        for (; index < output.Length; index++)
        {
            double clipped = Math.Clamp(filtered[index].Real, short.MinValue, short.MaxValue);
            output[index] = (short)clipped;
        }

        return output;
    }

    private LaserDiscAnalogAudioBlock DecodeAnalogAudioBlock(
        ReadOnlySpan<Complex> spectrum,
        LaserDiscAnalogAudioFilterSet filters)
    {
        double[] left = DecodeAnalogAudioChannel(spectrum, filters.Left);
        double[] right = DecodeAnalogAudioChannel(spectrum, filters.Right);
        return new LaserDiscAnalogAudioBlock(left, right, filters.DecimationFactor);
    }

    private double[] DecodeAnalogAudioChannel(
        ReadOnlySpan<Complex> spectrum,
        LaserDiscAnalogAudioChannelFilter filter)
    {
        Complex[] sliced = DecodeFilterSetBuilder.SliceSpectrum(spectrum, filter.LowBin, filter.BinCount, spectrum.Length);
        if (filter.Stage1Filter is { } stage1 && stage1.Length == sliced.Length)
        {
            ComplexMultiply.ApplyInPlace(sliced, stage1);
        }
        else
        {
            // Preserve the original prefix/exception behavior for malformed lengths.
            for (int i = 0; i < sliced.Length; i++)
            {
                sliced[i] *= filter.Stage1Filter[i];
            }
        }

        _demodulator.InverseLaserDiscFullSpectrumInPlace(
            sliced,
            useDuccExact: false);
        double[] demodulated = PortedMath.UnwrapHilbert(sliced, filter.SliceSampleRateHz);
        for (int i = 0; i < demodulated.Length; i++)
        {
            demodulated[i] = (float)(demodulated[i] + filter.LowFrequencyHz);
        }

        return demodulated;
    }

    private Complex[] FilterLaserDiscSignal(
        ReadOnlySpan<Complex> spectrum,
        ReadOnlySpan<Complex> filter)
    {
        if (filter.Length != spectrum.Length)
        {
            throw new ArgumentException(
                "Frequency filter length must match input block length.",
                nameof(filter));
        }

        var filtered = new Complex[spectrum.Length];
        ComplexMultiply.Apply(spectrum, filter, filtered);

        _demodulator.InverseLaserDiscFullSpectrumInPlace(
            filtered,
            useDuccExact: false);
        return filtered;
    }

    private static void QuantizeLaserDiscVideoChannels(RfDemodulatedBlock block)
    {
        QuantizeToFloat32InPlace(block.Video);
        QuantizeToFloat32InPlace(block.DemodRaw);
        QuantizeToFloat32InPlace(block.VideoLowPass);
        if (block.LdRfHighPassFloat32 is null)
        {
            QuantizeToFloat32InPlace(block.RfHighPass);
        }
        if (block.VideoBurst is not null)
        {
            QuantizeToFloat32InPlace(block.VideoBurst);
        }

        if (block.VideoPilot is not null)
        {
            QuantizeToFloat32InPlace(block.VideoPilot);
        }
    }

    internal static unsafe void QuantizeToFloat32InPlace(Span<double> values)
    {
        int index = 0;
        if (Avx.IsSupported)
        {
            fixed (double* valuesPointer = values)
            {
                int vectorizedEnd = values.Length - (values.Length % 4);
                for (; index < vectorizedEnd; index += 4)
                {
                    Avx.Store(
                        valuesPointer + index,
                        Avx.ConvertToVector256Double(
                            Avx.ConvertToVector128Single(
                                Avx.LoadVector256(valuesPointer + index))));
                }
            }
        }

        for (; index < values.Length; index++)
        {
            values[index] = (float)values[index];
        }
    }

    internal sealed class StreamBlockOutputBuffers
    {
        private readonly object _leaseOwner;

        internal StreamBlockOutputBuffers(
            int length,
            bool useCompactApproxFloat32Outputs,
            object leaseOwner)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            ArgumentNullException.ThrowIfNull(leaseOwner);
            _leaseOwner = leaseOwner;
            Length = length;
            Demodulated = new RfDemodulatedBlockOutputBuffers(
                length,
                useCompactApproxFloat32Outputs);
            Chroma = new float[length];
        }

        internal int Length { get; }

        internal RfDemodulatedBlockOutputBuffers Demodulated { get; }

        internal float[] Chroma { get; }

        internal bool IsOwnedBy(object leaseOwner) =>
            ReferenceEquals(_leaseOwner, leaseOwner);
    }
}

public sealed record RfPipelineBlock(double[] Input, RfDemodulatedBlock Demodulated)
{
    private RfBlockDecodePipeline.StreamBlockOutputBuffers?
        _streamOutputBufferLease;

    private RfPipelineBlock(RfPipelineBlock original)
    {
        Input = original.Input;
        Demodulated = original.Demodulated;
    }

    internal void AttachStreamOutputBufferLease(
        RfBlockDecodePipeline.StreamBlockOutputBuffers buffers)
    {
        ArgumentNullException.ThrowIfNull(buffers);
        if (Interlocked.CompareExchange(
                ref _streamOutputBufferLease,
                buffers,
                comparand: null) is not null)
        {
            throw new InvalidOperationException(
                "The RF pipeline block already owns a stream output buffer lease.");
        }
    }

    internal RfBlockDecodePipeline.StreamBlockOutputBuffers?
        TryTakeStreamOutputBufferLease(object leaseOwner)
    {
        ArgumentNullException.ThrowIfNull(leaseOwner);
        RfBlockDecodePipeline.StreamBlockOutputBuffers? observed =
            Volatile.Read(ref _streamOutputBufferLease);
        if (observed is null || !observed.IsOwnedBy(leaseOwner))
        {
            return null;
        }

        return ReferenceEquals(
                Interlocked.CompareExchange(
                    ref _streamOutputBufferLease,
                    null,
                    observed),
                observed)
            ? observed
            : null;
    }

    public bool Equals(RfPipelineBlock? other) =>
        ReferenceEquals(this, other)
        || (other is not null
            && EqualityContract == other.EqualityContract
            && EqualityComparer<double[]>.Default.Equals(Input, other.Input)
            && EqualityComparer<RfDemodulatedBlock>.Default.Equals(
                Demodulated,
                other.Demodulated));

    public override int GetHashCode()
    {
        int hashCode = EqualityComparer<Type>.Default.GetHashCode(
            EqualityContract);
        hashCode = (hashCode * -1521134295)
            + EqualityComparer<double[]>.Default.GetHashCode(Input);
        return (hashCode * -1521134295)
            + EqualityComparer<RfDemodulatedBlock>.Default.GetHashCode(
                Demodulated);
    }

    public override string ToString() =>
        $"RfPipelineBlock {{ Input = {Input}, Demodulated = {Demodulated} }}";
}
