using System.Buffers;
using System.Numerics;
using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Rf;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

public sealed record CvbsDecodeOptions(bool AutoSync, VideoOutputConverter VideoOutput);

public sealed class RfBlockDecodePipeline : IDisposable
{
    internal const int MaximumRetainedStreamOutputBufferSets = RfStreamOutputBufferPool.MaximumRetainedSets;
    private readonly IRfSampleLoader _loader;
    private readonly DecodeFilterSet _filters;
    private readonly DecodeFilterOptions _filterOptions;
    private readonly RfDemodulator _demodulator;
    private readonly ApproxRfFilterBank? _approxFilterBank;
    private readonly RfVideoReferenceFilterSet? _referenceFilters;
    private readonly CvbsRfBlockStage? _cvbsStage;
    private readonly LaserDiscRfBlockStage _laserDiscStage;
    private readonly VhsRfChromaDecoder _vhsChroma;
    private readonly IRfInputProcessor? _inputProcessor;
    private readonly IReusableRfSampleLoader? _reusableStreamInputLoader;
    private readonly Action<string, string>? _diagnosticLogger;
    private readonly AsyncLocal<Action<string, string>?> _diagnosticLoggerOverride = new();
    private readonly bool _retainRfDiagnosticChannels;
    private readonly bool _useApproxFrequencyDomainChroma;
    private readonly bool _useNumpyComplexVhsAnalytic;
    private readonly IppSos32FilterPool? _chromaBurstIppSos;
    private readonly IppSos32FilterPool? _vhsEnvelopeIppSos;
    private readonly SosFilter.Float32Plan? _vhsEnvelopeSosPlan;
    private readonly RfStreamOutputBufferPool _streamOutputPool;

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
        Func<int, IVhsRealFftPlan>? vhsRealFftPlanFactory = null,
        bool useOwnedVhsSosPlans = false,
        bool useArmComplexFft = false)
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
            vhsRealFftPlanFactory: vhsRealFftPlanFactory,
            useArmComplexFft: useArmComplexFft);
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
        _cvbsStage = cvbsOptions is null
            ? null
            : new CvbsRfBlockStage(cvbsOptions, filters, _filterOptions, sampleRateHz, dspBackend);
        _laserDiscStage = new LaserDiscRfBlockStage(_demodulator, filters.LdAnalogAudio);
        _inputProcessor = inputProcessor;
        _reusableStreamInputLoader = !retainRfDiagnosticChannels
            && cvbsOptions is null
            && inputProcessor is null
            ? loader as IReusableRfSampleLoader
            : null;
        _diagnosticLogger = diagnosticLogger;
        _retainRfDiagnosticChannels = retainRfDiagnosticChannels;
        bool compactApproxFloat32Outputs = useCompactApproxFloat32Outputs
            && dspBackend == DspBackend.ApproxFast
            && !retainRfDiagnosticChannels
            && !_filterOptions.ExportRawTbc
            && !_filters.ChromaBurstUsesDemodulatedVideo;
        _streamOutputPool = new RfStreamOutputBufferPool(
            compactApproxFloat32Outputs, useDirectStreamOutputBufferLease && compactApproxFloat32Outputs);
        _useApproxFrequencyDomainChroma = useApproxFrequencyDomainChroma
            && compactApproxFloat32Outputs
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
        _useNumpyComplexVhsAnalytic = DspBackendKernelPolicy.UsesManagedExactSemantics(dspBackend);
        if (DspBackendKernelPolicy.UsesIpp(dspBackend, approxProvider))
        {
            _chromaBurstIppSos = _useApproxFrequencyDomainChroma
                ? null
                : IppSos32FilterPool.TryCreate(filters.ChromaBurstSos);
            _vhsEnvelopeIppSos = IppSos32FilterPool.TryCreate(filters.VhsEnvelopeSos);
        }

        if (useOwnedVhsSosPlans && _vhsEnvelopeIppSos is null && filters.VhsEnvelopeSos is { } envelopeSos)
        {
            _vhsEnvelopeSosPlan = new SosFilter.Float32Plan(envelopeSos);
        }

        SosFilter.Float32Plan? chromaSosPlan = useOwnedVhsSosPlans
            && _chromaBurstIppSos is null
            && !_useApproxFrequencyDomainChroma
            && !_filterOptions.UseChromaAfc
            && !filters.ChromaBurstUsesDemodulatedVideo
            && filters.CurrentChromaBlockGain is null
            && filters.ChromaBurstSos is { } chromaSos
                ? new SosFilter.Float32Plan(chromaSos)
                : null;
        _vhsChroma = new VhsRfChromaDecoder(
            filters,
            _filterOptions.UseChromaAfc,
            _useApproxFrequencyDomainChroma,
            upstreamBehaviorProfile == UpstreamBehaviorProfile.Current,
            _chromaBurstIppSos,
            chromaSosPlan);
    }

    public IRfInputProcessor? InputProcessor => _inputProcessor;

    internal int RfHighPassOffset => _filters.RfHighPassOffset;

    internal bool RetainsRfDiagnosticChannels => _retainRfDiagnosticChannels;

    internal DspBackend ActiveDspBackend => _demodulator.DspBackend;

    internal bool UsesIppComplexFft => _demodulator.UsesIppComplexFft;

    internal DspBackend? ComplexFftBackend => _demodulator.ComplexFftBackend;

    internal bool CanOmitEnvelopeForOwnedImmediateLaserDisc =>
        _filterOptions.LdClipDemodForVideo
        && _retainRfDiagnosticChannels
        && _cvbsStage is null
        && _demodulator.CanOmitOwnedLaserDiscEnvelope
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

    internal bool UsesManagedVhsEnvelopeSosPlan => _vhsEnvelopeSosPlan is not null;

    internal bool UsesManagedVhsChromaSosPlan => _vhsChroma.UsesManagedSosPlan;

    internal int CreatedIppVhsEnvelopeSosContextCount =>
        _vhsEnvelopeIppSos?.CreatedContextCount ?? 0;

    internal int RetainedIppVhsEnvelopeSosContextCount =>
        _vhsEnvelopeIppSos?.RetainedContextCount ?? 0;

    internal bool RequiresSequentialBlockDecode => _filterOptions.SharpnessEq is not null;

    internal int RetainedStreamOutputBufferSetCount => _streamOutputPool.RetainedCount;

    internal int CreatedStreamOutputBufferSetCount => _streamOutputPool.CreatedCount;

    internal bool UsesDirectStreamOutputBufferLease => _streamOutputPool.UsesDirectLease;

    internal LaserDiscRfBlockStage LaserDiscStage => _laserDiscStage;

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
        in RfOwnedBlockDecodeOptions ownedOptions = default)
    {
        double[]? input = LoadStreamBlockInput(stream, sample, blockLength);
        if (input is null)
        {
            return null;
        }

        try
        {
            return DecodePreparedStreamBlock(input, rfMtfOverride: rfMtfOverride, ownedOptions: in ownedOptions);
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
        in RfOwnedBlockDecodeOptions ownedOptions = default)
        => DecodePreparedBlockCore(
            input,
            reportDiagnostics,
            _retainRfDiagnosticChannels,
            reuseStreamOutputBuffers: !_retainRfDiagnosticChannels,
            includeAnalyticOutput: !_filterOptions.LdClipDemodForVideo,
            rfMtfOverride,
            in ownedOptions);

    private RfPipelineBlock DecodePreparedBlockCore(
        double[] input,
        bool reportDiagnostics,
        bool retainRfDiagnosticChannels,
        bool reuseStreamOutputBuffers,
        bool includeAnalyticOutput,
        Complex[]? rfMtfOverride = null,
        in RfOwnedBlockDecodeOptions ownedOptions = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        double[]? ownedImmediateEnvelopeShape = ownedOptions.EnvelopeShape;
        RfDemodulator.DeferredLaserDiscHighPass[]? deferredHighPass = ownedOptions.DeferredHighPass;
        int deferredHighPassOrdinal = ownedOptions.DeferredHighPassOrdinal;
        bool deferEfm = ownedOptions.DeferEfm;
        bool deferPostFmVideo = ownedOptions.DeferPostFmVideo;
        bool compactPostFmVideo = ownedOptions.CompactPostFmVideo;
        bool reuseOwnedLaserDiscS0 = ownedOptions.ReuseExactLaserDiscS0;
        bool compactRfHighPass = ownedOptions.CompactRfHighPass;
        bool projectRawDemod = ownedOptions.ProjectRawDemod;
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

        if (_cvbsStage is not null)
        {
            return new RfPipelineBlock(input, _cvbsStage.Decode(input));
        }

        RfStreamOutputBufferPool.BufferSet? streamOutputBuffers = reuseStreamOutputBuffers
            ? _streamOutputPool.Rent(input.Length)
            : null;
        Complex[]? leasedInputSpectrum = null;
        try
        {
            float[]? reusableChroma = streamOutputBuffers?.Chroma;
            VhsRfChromaDecoder.BlockPlan chromaPlan = _vhsChroma.PrepareBlock(
                input.Length, retainRfDiagnosticChannels, _demodulator, reusableChroma);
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
                vhsEnvelopeSosPlan: _vhsEnvelopeSosPlan,
                ownedInput: input,
                ownedRfVideoFilter: _filters.RfVideo,
                ownedRfMtfFilter: rfMtfOverride ?? _filters.RfMtf,
                approxFilterBank: _approxFilterBank,
                useApproxRfMtfFilter: rfMtfOverride is null,
                approxChromaFilter: chromaPlan.UseApproxFrequencyDomainChroma
                    ? _approxFilterBank!.ChromaBurst
                    : default,
                approxChromaDestination: chromaPlan.ApproxDestination,
                useApproxDirectFloat32DiffRepair:
                    chromaPlan.UseApproxFrequencyDomainChroma && _streamOutputPool.UsesDirectLease,
                ownedImmediateLaserDiscEnvelopeShape: CanOmitEnvelopeForOwnedImmediateLaserDisc
                    ? ownedImmediateEnvelopeShape : null,
                deferPostFmVideo: deferPostFmVideo,
                compactPostFmVideo: compactPostFmVideo,
                deferredHighPass: deferredHighPass,
                deferredHighPassOrdinal: deferredHighPassOrdinal,
                compactRfHighPass: compactRfHighPass,
                projectRawDemod: projectRawDemod,
                currentIppChromaGain: _filters.CurrentChromaBlockGain,
                currentIppChromaDestination: chromaPlan.CurrentIppDestination);
            Complex[]? efmScratch = efmScratchHandoff?.Take(_demodulator);
            if (reportDiagnostics)
            {
                ReportDiagnostics(demodulated);
            }

            if (deferPostFmVideo)
            {
                // The CUDA wave consumes DemodRaw before field assembly quantizes it.
                RfSamplePrecision.QuantizeToFloat32InPlace(demodulated.RfHighPass);
            }
            else if (_filterOptions.LdClipDemodForVideo)
            {
                LaserDiscRfBlockStage.QuantizeVideoChannels(demodulated);
            }

            demodulated = _vhsChroma.Decode(input, demodulated, in chromaPlan, reusableChroma);

            if (!deferEfm && _filters.LdEfm is not null)
            {
                inputSpectrum ??= _demodulator.ForwardLaserDiscFullSpectrum(input);
                demodulated = demodulated with
                {
                    Efm = efmScratch is null
                        ? _laserDiscStage.DecodeEfmBlock(inputSpectrum, _filters.LdEfm)
                        : _laserDiscStage.DecodeEfmBlockWithOwnedScratch(inputSpectrum, _filters.LdEfm, efmScratch)
                };
            }

            if (_filters.LdAnalogAudio is not null)
            {
                inputSpectrum ??= _demodulator.ForwardLaserDiscFullSpectrum(input);
                demodulated = demodulated with { AnalogAudio = _laserDiscStage.DecodeAnalogAudioBlock(inputSpectrum, _filters.LdAnalogAudio) };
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
                _streamOutputPool.Publish(pipelineBlock, streamOutputBuffers);
                streamOutputBuffers = null;
            }

            return pipelineBlock;
        }
        catch
        {
            if (streamOutputBuffers is not null)
            {
                _streamOutputPool.Return(streamOutputBuffers);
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
        RfSamplePrecision.QuantizeToFloat32InPlace(result);
        return result;
    }

    internal void ReportDeferredDiagnostics(RfPipelineBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        ReportDiagnostics(block.Demodulated);
    }

    internal void ReleaseStreamBlock(RfPipelineBlock block)
        => _streamOutputPool.Release(block);

    public void Dispose()
    {
        if (!_streamOutputPool.TryClose())
        {
            return;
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
            _cvbsStage?.Dispose();
            _inputProcessor?.Dispose();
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

    public static double[] ConvertCvbsRawToHz(ReadOnlySpan<double> input, VideoOutputConverter converter)
        => CvbsRfBlockStage.ConvertCvbsRawToHz(input, converter);
}
