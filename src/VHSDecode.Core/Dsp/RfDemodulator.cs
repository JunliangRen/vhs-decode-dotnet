using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Dsp.Ipp;
using static VHSDecode.Core.Dsp.RfEnvelope;
using static VHSDecode.Core.Dsp.RfSpectrumFilter;
using static VHSDecode.Core.Dsp.VhsRfAnalyticSignal;

namespace VHSDecode.Core.Dsp;

public sealed class RfDemodulator : IDisposable
{
    internal readonly record struct DeferredLaserDiscHighPass(Complex[]? InputSpectrum, Complex[]? Scratch);

    private RfSharpnessEqualizer? _sharpnessEqualizer;
    private readonly RfDeemphasis _deemphasis;
    private readonly RfFmDemodulation _fmDemodulation;
    private readonly RfDemodulatorFftWorkspaces _fftWorkspaces;
    private bool _pairOwnedExactPostDemodInverse;
    private readonly bool _useResidentApproxSpectra;
    private readonly bool _useResidentApproxTimeDomain;

    public RfDemodulator(
        double sampleRateHz,
        DspBackend dspBackend = DspBackend.Exact)
        : this(
            sampleRateHz,
            dspBackend,
            parallelizeVhsInverseStaging: false,
            vhsInverseCompanionWorkerThreads: 0,
            approxProvider: null)
    {
    }

    public RfDemodulator(
        double sampleRateHz,
        DspBackend dspBackend,
        ApproxProvider approxProvider)
        : this(
            sampleRateHz,
            dspBackend,
            parallelizeVhsInverseStaging: false,
            vhsInverseCompanionWorkerThreads: 0,
            approxProvider: approxProvider)
    {
    }

    internal RfDemodulator(
        double sampleRateHz,
        DspBackend dspBackend,
        bool parallelizeVhsInverseStaging,
        int vhsInverseCompanionWorkerThreads = 1,
        ApproxProvider? approxProvider = null,
        bool useResidentApproxSpectra = true,
        bool useResidentApproxTimeDomain = true,
        IVhsCudaRealFft? vhsCudaFft = null,
        Func<int, IVhsRealFftPlan>? vhsRealFftPlanFactory = null)
    {
        if (sampleRateHz <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        if (!Enum.IsDefined(dspBackend))
        {
            throw new ArgumentOutOfRangeException(nameof(dspBackend));
        }

        if (approxProvider is { } provider && !Enum.IsDefined(provider))
        {
            throw new ArgumentOutOfRangeException(nameof(approxProvider));
        }

        if (dspBackend != DspBackend.ApproxFast && approxProvider is not null)
        {
            throw new ArgumentException(
                "An Approx provider can be supplied only for the approx-fast DSP backend.",
                nameof(approxProvider));
        }

        if (vhsCudaFft is not null && dspBackend != DspBackend.Exact)
        {
            throw new ArgumentException("VHS Current CUDA FFT requires the Exact managed complement.", nameof(vhsCudaFft));
        }

        if (vhsRealFftPlanFactory is not null
            && (vhsCudaFft is not null || dspBackend is not (DspBackend.Exact or DspBackend.IppFast)))
        {
            throw new ArgumentException("A VHS FP64 FFT plan factory requires a CPU Exact or IPP-fast decode.",
                nameof(vhsRealFftPlanFactory));
        }

        ApproxProvider? effectiveApproxProvider = dspBackend == DspBackend.ApproxFast
            ? approxProvider ?? VHSDecode.Core.Dsp.ApproxProvider.Managed
            : null;

        if (parallelizeVhsInverseStaging
            && vhsInverseCompanionWorkerThreads <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(vhsInverseCompanionWorkerThreads));
        }

        _deemphasis = new RfDeemphasis(sampleRateHz);
        _fmDemodulation = new RfFmDemodulation(sampleRateHz);
        SampleRateHz = sampleRateHz;
        DspBackend = dspBackend;
        ApproxProvider = effectiveApproxProvider;
        _useResidentApproxSpectra = useResidentApproxSpectra;
        _useResidentApproxTimeDomain = useResidentApproxSpectra
            && useResidentApproxTimeDomain;
        _fftWorkspaces = new RfDemodulatorFftWorkspaces(
            dspBackend,
            parallelizeVhsInverseStaging,
            vhsInverseCompanionWorkerThreads,
            effectiveApproxProvider,
            vhsCudaFft,
            vhsRealFftPlanFactory);
    }

    public double SampleRateHz { get; }

    public DspBackend DspBackend { get; }

    public ApproxProvider? ApproxProvider { get; }

    internal bool ParallelizesVhsInverseStaging => _fftWorkspaces.ParallelizesVhsInverseStaging;

    internal int VhsInverseCompanionWorkerThreads => _fftWorkspaces.VhsInverseCompanionWorkerThreads;

    internal bool IsVhsInverseCompanionSchedulerCreated => _fftWorkspaces.IsVhsInverseCompanionSchedulerCreated;

    internal bool UsesIppComplexFft => _fftWorkspaces.UsesIppComplexFft;

    internal void EnableCudaIppRfFftIfAvailable(
        int blockLength, int audioFftLength, int workerThreads, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_fftWorkspaces.IsDisposed, this);
        if (DspBackend != DspBackend.Exact || SampleRateHz != 40_000_000.0
            || ParallelizesVhsInverseStaging || UsesIppComplexFft)
        {
            throw new InvalidOperationException("The CUDA LD RF FFT provider requires the Exact CPU complement.");
        }

        _fftWorkspaces.TryEnableIppComplexFft(blockLength, audioFftLength, workerThreads, cancellationToken);
    }

    internal int NonlinearDeemphasisFilterPlanBuildCount => _deemphasis.NonlinearDeemphasisFilterPlanBuildCount;

    internal int SubDeemphasisFilterPlanBuildCount => _deemphasis.SubDeemphasisFilterPlanBuildCount;

    internal void FilterApproxRealFrequencyDomain(
        ReadOnlySpan<double> input,
        ReadOnlySpan<Complex32> halfSpectrumFilter,
        float[] destination)
    {
        ObjectDisposedException.ThrowIf(_fftWorkspaces.IsDisposed, this);
        ArgumentNullException.ThrowIfNull(destination);
        if (ApproxProvider is null)
        {
            throw new InvalidOperationException(
                "Frequency-domain float32 filtering is available only for the approx-fast backend.");
        }

        if (destination.Length != input.Length)
        {
            throw new ArgumentException(
                "Approx frequency-domain output length must match the input length.",
                nameof(destination));
        }

        using VhsRealFftWorkspaceLease workspaceLease =
            _fftWorkspaces.RentVhs(input.Length);
        VhsApproxFftWorkspace workspace = workspaceLease.Workspace.Approx!;
        workspace.Forward(input, ApproxSpectrumSlot.First);
        workspace.Multiply(
            ApproxSpectrumSlot.First,
            halfSpectrumFilter,
            ApproxSpectrumSlot.Second);
        workspace.Inverse(ApproxSpectrumSlot.Second, destination);
    }

    public void Dispose()
    {
        _fftWorkspaces.Dispose();
        GC.SuppressFinalize(this);
    }

    internal Complex[] ForwardLaserDiscFullSpectrum(ReadOnlySpan<double> input)
        => _fftWorkspaces.ForwardLaserDiscFullSpectrum(input);

    internal Complex[] InverseLaserDiscFullSpectrum(
        ReadOnlySpan<Complex> input,
        bool useDuccExact = true)
        => _fftWorkspaces.InverseLaserDiscFullSpectrum(input, useDuccExact);

    // Set by the standard private Exact runner before its first owned read.
    internal void EnableOwnedExactPostDemodPairedInverse()
        => _pairOwnedExactPostDemodInverse = true;

    private void InversePostDemodInPlace(Complex[] values, bool pairPackets)
    {
        if (!pairPackets || !PocketFftComplex.TryInverseDuccFirstPacketPairs32K(values))
        {
            InverseLaserDiscFullSpectrumInPlace(values);
        }
    }

    internal void InverseLaserDiscFullSpectrumInPlace(
        Complex[] values,
        bool useDuccExact = true)
        => _fftWorkspaces.InverseLaserDiscFullSpectrumInPlace(values, useDuccExact);

    public RfDemodulatedBlock Demodulate(
        ReadOnlySpan<double> input,
        ReadOnlySpan<Complex> rfVideoFilter,
        ReadOnlySpan<Complex> videoFilter)
    {
        return Demodulate(input, rfVideoFilter, IdentityFilter(input.Length), videoFilter, videoFilter, videoLowPassOffset: 0);
    }

    public RfDemodulatedBlock Demodulate(
        ReadOnlySpan<double> input,
        ReadOnlySpan<Complex> rfVideoFilter,
        ReadOnlySpan<Complex> videoFilter,
        ReadOnlySpan<Complex> videoLowPassFilter,
        int videoLowPassOffset = 0)
    {
        return Demodulate(input, rfVideoFilter, IdentityFilter(input.Length), videoFilter, videoLowPassFilter, videoLowPassOffset);
    }

    public RfDemodulatedBlock Demodulate(
        ReadOnlySpan<double> input,
        ReadOnlySpan<Complex> rfVideoFilter,
        ReadOnlySpan<Complex> rfHighPassFilter,
        ReadOnlySpan<Complex> videoFilter,
        ReadOnlySpan<Complex> videoLowPassFilter,
        int videoLowPassOffset = 0,
        bool removeLdPalV4300DSpur = false)
    {
        return Demodulate(
            input,
            rfVideoFilter,
            rfHighPassFilter,
            ReadOnlySpan<Complex>.Empty,
            videoFilter,
            videoLowPassFilter,
            videoLowPassOffset,
            removeLdPalV4300DSpur);
    }

    public RfDemodulatedBlock Demodulate(
        ReadOnlySpan<double> input,
        ReadOnlySpan<Complex> rfVideoFilter,
        ReadOnlySpan<Complex> rfHighPassFilter,
        ReadOnlySpan<Complex> rfMtfFilter,
        ReadOnlySpan<Complex> videoFilter,
        ReadOnlySpan<Complex> videoLowPassFilter,
        int videoLowPassOffset = 0,
        bool removeLdPalV4300DSpur = false,
        RfHighBoostOptions? rfHighBoost = null,
        DiffDemodRepairOptions? diffDemodRepair = null,
        ChromaTrapOptions? chromaTrap = null,
        SharpnessEqOptions? sharpnessEq = null,
        NonlinearDeemphasisOptions? nonlinearDeemphasis = null,
        SubDeemphasisOptions? subDeemphasis = null,
        double? betamaxFscNotchHz = null,
        RfVideoReferenceFilterSet? referenceFilters = null,
        RfFmDemodulatorMode fmDemodulatorMode = RfFmDemodulatorMode.ConjugateProduct,
        IReadOnlyList<SosSection>? vhsEnvelopeFilter = null,
        IReadOnlyList<SosSection>? vhsRfTopFilter = null,
        Complex[]? precomputedInputSpectrum = null,
        bool includeRfHighPassOutput = true,
        bool includeAnalyticOutput = true)
    {
        return DemodulateCore(
            input,
            rfVideoFilter,
            rfHighPassFilter,
            rfMtfFilter,
            videoFilter,
            videoLowPassFilter,
            videoLowPassOffset,
            removeLdPalV4300DSpur,
            rfHighBoost,
            diffDemodRepair,
            chromaTrap,
            sharpnessEq,
            nonlinearDeemphasis,
            subDeemphasis,
            betamaxFscNotchHz,
            referenceFilters,
            fmDemodulatorMode,
            vhsEnvelopeFilter,
            vhsRfTopFilter,
            precomputedInputSpectrum,
            includeRfHighPassOutput,
            includeAnalyticOutput,
            includeDemodRawOutput: true,
            useNumpyComplexVhsAnalytic: false);
    }

    internal RfDemodulatedBlock DemodulateCore(
        ReadOnlySpan<double> input,
        ReadOnlySpan<Complex> rfVideoFilter,
        ReadOnlySpan<Complex> rfHighPassFilter,
        ReadOnlySpan<Complex> rfMtfFilter,
        ReadOnlySpan<Complex> videoFilter,
        ReadOnlySpan<Complex> videoLowPassFilter,
        int videoLowPassOffset,
        bool removeLdPalV4300DSpur,
        RfHighBoostOptions? rfHighBoost,
        DiffDemodRepairOptions? diffDemodRepair,
        ChromaTrapOptions? chromaTrap,
        SharpnessEqOptions? sharpnessEq,
        NonlinearDeemphasisOptions? nonlinearDeemphasis,
        SubDeemphasisOptions? subDeemphasis,
        double? betamaxFscNotchHz,
        RfVideoReferenceFilterSet? referenceFilters,
        RfFmDemodulatorMode fmDemodulatorMode,
        IReadOnlyList<SosSection>? vhsEnvelopeFilter,
        IReadOnlyList<SosSection>? vhsRfTopFilter,
        Complex[]? precomputedInputSpectrum,
        bool includeRfHighPassOutput,
        bool includeAnalyticOutput,
        bool includeDemodRawOutput,
        bool useNumpyComplexVhsAnalytic,
        RfDemodulatedBlockOutputBuffers? outputBuffers = null,
        IppSos32FilterPool? vhsEnvelopeIppFilter = null,
        double[]? ownedInput = null,
        Complex[]? ownedRfVideoFilter = null,
        Complex[]? ownedRfMtfFilter = null,
        ApproxRfFilterBank? approxFilterBank = null,
        bool useApproxRfMtfFilter = false,
        ReadOnlySpan<Complex32> approxChromaFilter = default,
        float[]? approxChromaDestination = null,
        bool useApproxDirectFloat32DiffRepair = false,
        double[]? ownedImmediateLaserDiscEnvelopeShape = null)
    {
        return DemodulateCoreForOwnedEfmScratch(
            efmScratchHandoff: null,
            input: input,
            rfVideoFilter: rfVideoFilter,
            rfHighPassFilter: rfHighPassFilter,
            rfMtfFilter: rfMtfFilter,
            videoFilter: videoFilter,
            videoLowPassFilter: videoLowPassFilter,
            videoLowPassOffset: videoLowPassOffset,
            removeLdPalV4300DSpur: removeLdPalV4300DSpur,
            rfHighBoost: rfHighBoost,
            diffDemodRepair: diffDemodRepair,
            chromaTrap: chromaTrap,
            sharpnessEq: sharpnessEq,
            nonlinearDeemphasis: nonlinearDeemphasis,
            subDeemphasis: subDeemphasis,
            betamaxFscNotchHz: betamaxFscNotchHz,
            referenceFilters: referenceFilters,
            fmDemodulatorMode: fmDemodulatorMode,
            vhsEnvelopeFilter: vhsEnvelopeFilter,
            vhsRfTopFilter: vhsRfTopFilter,
            precomputedInputSpectrum: precomputedInputSpectrum,
            includeRfHighPassOutput: includeRfHighPassOutput,
            includeAnalyticOutput: includeAnalyticOutput,
            includeDemodRawOutput: includeDemodRawOutput,
            useNumpyComplexVhsAnalytic: useNumpyComplexVhsAnalytic,
            outputBuffers: outputBuffers,
            vhsEnvelopeIppFilter: vhsEnvelopeIppFilter,
            ownedInput: ownedInput,
            ownedRfVideoFilter: ownedRfVideoFilter,
            ownedRfMtfFilter: ownedRfMtfFilter,
            approxFilterBank: approxFilterBank,
            useApproxRfMtfFilter: useApproxRfMtfFilter,
            approxChromaFilter: approxChromaFilter,
            approxChromaDestination: approxChromaDestination,
            useApproxDirectFloat32DiffRepair: useApproxDirectFloat32DiffRepair,
            ownedImmediateLaserDiscEnvelopeShape: ownedImmediateLaserDiscEnvelopeShape);
    }

    internal RfDemodulatedBlock DemodulateCoreForOwnedEfmScratch(
        LaserDiscEfmScratchHandoff? efmScratchHandoff,
        ReadOnlySpan<double> input,
        ReadOnlySpan<Complex> rfVideoFilter,
        ReadOnlySpan<Complex> rfHighPassFilter,
        ReadOnlySpan<Complex> rfMtfFilter,
        ReadOnlySpan<Complex> videoFilter,
        ReadOnlySpan<Complex> videoLowPassFilter,
        int videoLowPassOffset,
        bool removeLdPalV4300DSpur,
        RfHighBoostOptions? rfHighBoost,
        DiffDemodRepairOptions? diffDemodRepair,
        ChromaTrapOptions? chromaTrap,
        SharpnessEqOptions? sharpnessEq,
        NonlinearDeemphasisOptions? nonlinearDeemphasis,
        SubDeemphasisOptions? subDeemphasis,
        double? betamaxFscNotchHz,
        RfVideoReferenceFilterSet? referenceFilters,
        RfFmDemodulatorMode fmDemodulatorMode,
        IReadOnlyList<SosSection>? vhsEnvelopeFilter,
        IReadOnlyList<SosSection>? vhsRfTopFilter,
        Complex[]? precomputedInputSpectrum,
        bool includeRfHighPassOutput,
        bool includeAnalyticOutput,
        bool includeDemodRawOutput,
        bool useNumpyComplexVhsAnalytic,
        RfDemodulatedBlockOutputBuffers? outputBuffers = null,
        IppSos32FilterPool? vhsEnvelopeIppFilter = null,
        double[]? ownedInput = null,
        Complex[]? ownedRfVideoFilter = null,
        Complex[]? ownedRfMtfFilter = null,
        ApproxRfFilterBank? approxFilterBank = null,
        bool useApproxRfMtfFilter = false,
        ReadOnlySpan<Complex32> approxChromaFilter = default,
        float[]? approxChromaDestination = null,
        bool useApproxDirectFloat32DiffRepair = false,
        double[]? ownedImmediateLaserDiscEnvelopeShape = null,
        bool deferPostFmVideo = false,
        bool compactPostFmVideo = false,
        DeferredLaserDiscHighPass[]? deferredHighPass = null,
        int deferredHighPassOrdinal = -1,
        bool compactRfHighPass = false,
        bool projectRawDemod = false,
        ReadOnlySpan<Complex> currentIppChromaGain = default,
        float[]? currentIppChromaDestination = null)
    {
        ObjectDisposedException.ThrowIf(_fftWorkspaces.IsDisposed, this);
        bool produceApproxChroma = !approxChromaFilter.IsEmpty
            || approxChromaDestination is not null;
        if (produceApproxChroma
            && (approxChromaFilter.IsEmpty || approxChromaDestination is null))
        {
            throw new ArgumentException(
                "Approx frequency-domain chroma requires both a filter and a destination.",
                nameof(approxChromaFilter));
        }

        if (approxChromaDestination is not null
            && approxChromaDestination.Length != input.Length)
        {
            throw new ArgumentException(
                "Approx frequency-domain chroma output length must match the input length.",
                nameof(approxChromaDestination));
        }

        if (outputBuffers is not null && outputBuffers.Length != input.Length)
        {
            throw new ArgumentException(
                "RF demodulation output buffer length must match the input length.",
                nameof(outputBuffers));
        }

        if (input.IsEmpty)
        {
            return new RfDemodulatedBlock([], [], [], [], [], []);
        }

        bool useVhsRealFft = fmDemodulatorMode == RfFmDemodulatorMode.VhsRustApproximation;
        bool useVhsComplexRfHighBoostPath = useVhsRealFft
            && !removeLdPalV4300DSpur
            && rfHighBoost is { Multiplier: not 0.0 }
            && vhsEnvelopeFilter is not null
            && vhsRfTopFilter is not null;
        bool useVhsRealRfPath = useVhsRealFft
            && !removeLdPalV4300DSpur
            && !useVhsComplexRfHighBoostPath
            && (rfHighBoost is null || rfHighBoost.Multiplier == 0.0 || vhsRfTopFilter is not null);
        using VhsRealFftWorkspaceLease? vhsRealFftWorkspaceLease = useVhsRealFft
            ? _fftWorkspaces.RentVhs(input.Length)
            : null;
        VhsRealFftWorkspace? vhsRealFftWorkspace = vhsRealFftWorkspaceLease?.Workspace;
        int vhsRealSpectrumLength = (input.Length / 2) + 1;
        Complex[]? analytic = null;
        bool vhsAnalyticComponentsReady = false;
        bool vhsWorkspaceComplexAnalyticReady = false;
        double[] rfHighPass;
        float[]? rfHighPassFloat32 = null;
        float[]? currentIppChroma = null;
        Complex[]? rfFilteredSpectrum = null;
        ReadOnlySpan<double> hilbertMultiplier = default;
        Complex[]? vhsRfFilteredHalf = null;
        ApproxSpectrumSlot? vhsRfFilteredApproxSlot = null;
        double[]? vhsEnvelopeSource = null;
        double[]? vhsRfFilteredReal = null;
        VhsApproxFftWorkspace? residentApprox = _useResidentApproxSpectra
            && useVhsRealRfPath
            && !useNumpyComplexVhsAnalytic
            && (rfHighBoost is null || rfHighBoost.Multiplier == 0.0)
                ? vhsRealFftWorkspace!.Approx
                : null;
        if (produceApproxChroma && residentApprox is null)
        {
            throw new InvalidOperationException(
                "Approx frequency-domain chroma requires resident float32 input spectra; no partial fallback was performed.");
        }
        bool useResidentApproxTimeDomain = _useResidentApproxTimeDomain
            && residentApprox is not null
            && vhsEnvelopeFilter is not null
            && outputBuffers?.VideoFloat32 is not null
            && outputBuffers.VideoLowPassFloat32 is not null
            && !includeAnalyticOutput
            && !includeDemodRawOutput
            && sharpnessEq is null
            && chromaTrap is null
            && nonlinearDeemphasis is null
            && subDeemphasis is null
            && betamaxFscNotchHz is null
            && referenceFilters?.ClipDemodForVideo != true;
        bool vhsApproxTimeDomainComponentsReady = false;
        if (residentApprox is not null && approxFilterBank is not null)
        {
            approxFilterBank.ValidateRealLength(input.Length);
        }
        if (useVhsComplexRfHighBoostPath)
        {
            VhsRealFftWorkspace workspace = vhsRealFftWorkspace!;
            // The complex path keeps the filtered spectrum alive while the other
            // full-length buffers are reused for inverse and analytic transforms.
            Complex[] inputSpectrum = workspace.DiffedAnalytic;
            PocketFftComplex.ForwardReal(input, inputSpectrum.AsSpan(0, input.Length));
            rfHighPass = includeRfHighPassOutput
                ? ExtractReal(PocketFftComplex.Inverse(ApplyNumpyRealFrequencyFilter(
                    inputSpectrum,
                    rfHighPassFilter,
                    input.Length)))
                : [];
            rfFilteredSpectrum = workspace.RfFilteredSpectrum;
            ApplyNumpyRealFrequencyFilter(
                inputSpectrum,
                rfVideoFilter,
                input.Length,
                rfFilteredSpectrum);
            if (!rfMtfFilter.IsEmpty)
            {
                ApplyNumpyRealFrequencyFilter(
                    rfFilteredSpectrum,
                    rfMtfFilter,
                    input.Length,
                    rfFilteredSpectrum);
            }

            hilbertMultiplier = GetVhsHilbertMultiplier(rfFilteredSpectrum.Length);
            BuildVhsComplexAnalyticSignal(rfFilteredSpectrum, hilbertMultiplier, workspace);
            analytic = workspace.FullAnalytic;
            vhsWorkspaceComplexAnalyticReady = true;
            vhsEnvelopeSource = workspace.Real;
            ExtractReal(
                analytic.AsSpan(0, input.Length),
                vhsEnvelopeSource.AsSpan(0, input.Length));
            PocketFftComplex.Inverse(
                rfFilteredSpectrum,
                workspace.DiffedAnalytic.AsSpan(0, input.Length));
            vhsRfFilteredReal = workspace.Imaginary;
            ExtractReal(
                workspace.DiffedAnalytic.AsSpan(0, input.Length),
                vhsRfFilteredReal.AsSpan(0, input.Length));
        }
        else if (useVhsRealRfPath)
        {
            VhsRealFftWorkspace workspace = vhsRealFftWorkspace!;
            VhsInverseCompanionWorkItem? stagedNumpyAnalytic = null;
            if (useNumpyComplexVhsAnalytic
                && ParallelizesVhsInverseStaging
                && sharpnessEq is null
                && ownedInput is not null
                && ownedRfVideoFilter is not null
                && ownedRfMtfFilter is not null
                && _fftWorkspaces.InverseCompanionScheduler is { } analyticScheduler
                && analyticScheduler.TryQueue(
                    () => BuildNumpyVhsComplexAnalyticSignal(
                        ownedInput,
                        ownedRfVideoFilter,
                        ownedRfMtfFilter,
                        workspace),
                    out VhsInverseCompanionWorkItem analyticWorkItem))
            {
                stagedNumpyAnalytic = analyticWorkItem;
            }

            try
            {
                if (residentApprox is not null)
                {
                    residentApprox.Forward(
                        input,
                        ApproxSpectrumSlot.First);

                    if (approxChromaDestination is not null)
                    {
                        residentApprox.Multiply(
                            ApproxSpectrumSlot.First,
                            approxChromaFilter,
                            ApproxSpectrumSlot.HilbertHalf);
                        residentApprox.Inverse(
                            ApproxSpectrumSlot.HilbertHalf,
                            approxChromaDestination);
                    }

                    if (includeRfHighPassOutput)
                    {
                        if (approxFilterBank is null)
                        {
                            residentApprox.Multiply(
                                ApproxSpectrumSlot.First,
                                rfHighPassFilter,
                                ApproxSpectrumSlot.Second);
                        }
                        else
                        {
                            residentApprox.Multiply(
                                ApproxSpectrumSlot.First,
                                approxFilterBank.RfHighPass,
                                ApproxSpectrumSlot.Second);
                        }
                        rfHighPass = new double[input.Length];
                        residentApprox.Inverse(
                            ApproxSpectrumSlot.Second,
                            rfHighPass);
                    }
                    else
                    {
                        rfHighPass = [];
                    }

                    if (approxFilterBank is null)
                    {
                        residentApprox.Multiply(
                            ApproxSpectrumSlot.First,
                            rfVideoFilter,
                            ApproxSpectrumSlot.Third);
                    }
                    else
                    {
                        residentApprox.Multiply(
                            ApproxSpectrumSlot.First,
                            approxFilterBank.RfVideo,
                            ApproxSpectrumSlot.Third);
                    }
                    vhsRfFilteredApproxSlot = ApproxSpectrumSlot.Third;
                    if (approxFilterBank is not null && useApproxRfMtfFilter)
                    {
                        if (!approxFilterBank.RfMtfIsIdentity)
                        {
                            residentApprox.Multiply(
                                ApproxSpectrumSlot.Third,
                                approxFilterBank.RfMtf,
                                ApproxSpectrumSlot.Second);
                            vhsRfFilteredApproxSlot = ApproxSpectrumSlot.Second;
                        }
                    }
                    else if (!rfMtfFilter.IsEmpty)
                    {
                        residentApprox.Multiply(
                            ApproxSpectrumSlot.Third,
                            rfMtfFilter,
                            ApproxSpectrumSlot.Second);
                        vhsRfFilteredApproxSlot = ApproxSpectrumSlot.Second;
                    }
                }
                else
                {
                    workspace.Forward(input, workspace.First);
                    Span<Complex> inputSpectrum = workspace.First.AsSpan(0, vhsRealSpectrumLength);
                    if (currentIppChromaDestination is not null && DspBackend == DspBackend.IppFast)
                    {
                        // Borrow these buffers before the subsequent RF stages fill them.
                        Span<Complex> filteredChroma = workspace.HilbertHalf.AsSpan(0, vhsRealSpectrumLength);
                        ApplyNumpyRealFrequencyFilter(inputSpectrum, currentIppChromaGain, input.Length, filteredChroma);
                        double[] chromaScratch = workspace.RawEnvelope;
                        workspace.Inverse(filteredChroma, chromaScratch);
                        workspace.NarrowTimeDomain(chromaScratch, currentIppChromaDestination);
                        currentIppChroma = currentIppChromaDestination;
                    }

                    if (includeRfHighPassOutput)
                    {
                        Span<Complex> rfHighPassSpectrum = workspace.Second.AsSpan(0, vhsRealSpectrumLength);
                        ApplyNumpyRealFrequencyFilter(
                            inputSpectrum,
                            rfHighPassFilter,
                            input.Length,
                            rfHighPassSpectrum,
                            workspace);
                        rfHighPass = new double[input.Length];
                        workspace.Inverse(rfHighPassSpectrum, rfHighPass);
                    }
                    else
                    {
                        rfHighPass = [];
                    }

                    vhsRfFilteredHalf = workspace.Third;
                    Span<Complex> initialRfFilteredHalf =
                        vhsRfFilteredHalf.AsSpan(0, vhsRealSpectrumLength);
                    ApplyNumpyRealFrequencyFilter(
                        inputSpectrum,
                        rfVideoFilter,
                        input.Length,
                        initialRfFilteredHalf,
                        workspace);
                    if (!rfMtfFilter.IsEmpty)
                    {
                        Complex[] mtfOutput = ReferenceEquals(vhsRfFilteredHalf, workspace.Third)
                            ? workspace.Second
                            : workspace.Third;
                        workspace.Multiply(
                            initialRfFilteredHalf,
                            rfMtfFilter[..vhsRealSpectrumLength],
                            mtfOutput.AsSpan(0, vhsRealSpectrumLength));
                        vhsRfFilteredHalf = mtfOutput;
                    }
                }
            }
            catch
            {
                DrainSpeculativeVhsAnalytic(stagedNumpyAnalytic);
                throw;
            }

            Span<Complex> rfFilteredHalf = vhsRfFilteredHalf is null
                ? Span<Complex>.Empty
                : vhsRfFilteredHalf.AsSpan(0, vhsRealSpectrumLength);

            if (useResidentApproxTimeDomain)
            {
                residentApprox!.Inverse(
                    vhsRfFilteredApproxSlot!.Value,
                    residentApprox.RealInput);
            }
            else
            {
                vhsRfFilteredReal = workspace.Real;
                vhsEnvelopeSource = vhsRfFilteredReal;
            }

            if (residentApprox is not null)
            {
                if (!useResidentApproxTimeDomain)
                {
                    residentApprox.Inverse(
                        vhsRfFilteredApproxSlot!.Value,
                        vhsRfFilteredReal!);
                }
            }
            else if (useNumpyComplexVhsAnalytic && ParallelizesVhsInverseStaging)
            {
                if (stagedNumpyAnalytic is not null)
                {
                    CompleteParallelVhsInverseStaging(
                        workspace,
                        vhsRfFilteredHalf!,
                        vhsRealSpectrumLength,
                        stagedNumpyAnalytic);
                }
                else
                {
                    ExceptionDispatchInfo? preparationFailure = null;
                    try
                    {
                        PrepareNumpyVhsComplexAnalyticSpectrum(
                            input,
                            rfVideoFilter,
                            rfMtfFilter,
                            workspace);
                    }
                    catch (Exception exception)
                    {
                        preparationFailure = ExceptionDispatchInfo.Capture(exception);
                    }

                    if (preparationFailure is not null)
                    {
                        // Preserve the serial path's real-inverse exception priority.
                        workspace.Inverse(rfFilteredHalf, vhsRfFilteredReal!);
                        preparationFailure.Throw();
                    }

                    RunParallelVhsInverseStaging(
                        workspace,
                        vhsRfFilteredHalf!,
                        vhsRealSpectrumLength,
                        input.Length);
                }

                analytic = workspace.FullAnalytic;
                vhsWorkspaceComplexAnalyticReady = true;
            }
            else if (ParallelizesVhsInverseStaging
                && DspBackend == DspBackend.IppFast
                && !useNumpyComplexVhsAnalytic
                && workspace.CanParallelizeIppInverseStaging
                && (rfHighBoost is null || rfHighBoost.Multiplier == 0.0))
            {
                ExceptionDispatchInfo? preparationFailure = null;
                try
                {
                    PrepareVhsAnalyticImaginarySpectrum(
                        rfFilteredHalf,
                        input.Length,
                        workspace);
                }
                catch (Exception exception)
                {
                    preparationFailure = ExceptionDispatchInfo.Capture(exception);
                }

                if (preparationFailure is not null)
                {
                    // Preserve the serial path's real-inverse exception priority.
                    workspace.Inverse(rfFilteredHalf, vhsRfFilteredReal!);
                    preparationFailure.Throw();
                }

                RunParallelIppVhsInverseStaging(
                    workspace,
                    vhsRfFilteredHalf!,
                    vhsRealSpectrumLength);
                vhsAnalyticComponentsReady = true;
            }
            else
            {
                workspace.Inverse(rfFilteredHalf, vhsRfFilteredReal!);
                if (useNumpyComplexVhsAnalytic)
                {
                    BuildNumpyVhsComplexAnalyticSignal(
                        input,
                        rfVideoFilter,
                        rfMtfFilter,
                        workspace);
                    analytic = workspace.FullAnalytic;
                    vhsWorkspaceComplexAnalyticReady = true;
                }
            }
        }
        else
        {
            Complex[] spectrum = precomputedInputSpectrum ?? ForwardLaserDiscFullSpectrum(input);
            if (spectrum.Length != input.Length)
            {
                throw new ArgumentException(
                    "Precomputed input spectrum length must match the RF block length.",
                    nameof(precomputedInputSpectrum));
            }

            bool usePairedRfInverse = projectRawDemod
                && DspBackend == DspBackend.Exact && !UsesIppComplexFft
                && input.Length == LaserDiscEfmScratchHandoff.BlockLength;
            Complex[]? rfHighPassSpectrum = null;
            if (includeRfHighPassOutput && deferredHighPass is null)
            {
                rfHighPassSpectrum = ApplyFrequencyFilter(spectrum, rfHighPassFilter);
                if (compactRfHighPass)
                {
                    InverseLaserDiscFullSpectrumInPlace(rfHighPassSpectrum);
                    rfHighPassFloat32 = ComplexRealExtractor.CreateFloat32(rfHighPassSpectrum);
                    rfHighPass = [];
                }
                else if (usePairedRfInverse && PocketFftComplex.TryInverseDuccFirstPacketPairs32K(rfHighPassSpectrum))
                {
                    rfHighPass = ExtractReal(rfHighPassSpectrum);
                }
                else
                {
                    rfHighPass = InverseAndExtractLaserDiscHighPass(rfHighPassSpectrum);
                }
            }
            else
            {
                rfHighPass = [];
            }

            if (removeLdPalV4300DSpur)
            {
                spectrum = RemoveLdPalV4300DSpur(spectrum, SampleRateHz);
            }

            // The extracted high-pass channel owns its real output; its complex
            // inverse buffer is now free for the RF video filter.
            rfFilteredSpectrum = rfHighPassSpectrum ?? new Complex[spectrum.Length];
            ApplyFrequencyFilter(spectrum, rfVideoFilter, rfFilteredSpectrum);
            if (!rfMtfFilter.IsEmpty)
            {
                MultiplyFrequencyFilterInPlace(rfFilteredSpectrum, rfMtfFilter);
            }

            hilbertMultiplier = GetVhsHilbertMultiplier(rfFilteredSpectrum.Length);
            // Streaming LD does not retain the analytic signal. Without RF boost,
            // no later stage needs this filtered spectrum before video replaces it.
            bool reuseFilteredSpectrum = !useVhsRealFft
                && !includeAnalyticOutput
                && (rfHighBoost is null || rfHighBoost.Multiplier == 0.0);
            Complex[] analyticSpectrum = reuseFilteredSpectrum
                ? rfFilteredSpectrum
                : rfFilteredSpectrum.ToArray();
            ApplyHilbertMultiplierInPlace(analyticSpectrum, hilbertMultiplier);
            if (!usePairedRfInverse || !reuseFilteredSpectrum
                || !PocketFftComplex.TryInverseDuccFirstPacketPairs32K(analyticSpectrum))
            {
                InverseLaserDiscFullSpectrumInPlace(analyticSpectrum);
            }
            analytic = analyticSpectrum;
        }

        if (analytic is null
            && !vhsAnalyticComponentsReady
            && vhsEnvelopeFilter is null
            && (vhsRfFilteredHalf is not null || vhsRfFilteredApproxSlot is not null)
            && vhsRfFilteredReal is not null)
        {
            if (vhsRfFilteredApproxSlot is { } filteredSlot)
            {
                residentApprox!.InverseHilbert(filteredSlot, vhsRealFftWorkspace!.Imaginary);
            }
            else
            {
                BuildVhsAnalyticImaginary(
                    vhsRfFilteredHalf!.AsSpan(0, vhsRealSpectrumLength),
                    input.Length,
                    vhsRealFftWorkspace!);
            }

            vhsAnalyticComponentsReady = true;
        }

        double[]? reusableEnvelope = outputBuffers?.Envelope is { Length: > 0 } candidate
            ? candidate
            : null;
        // The shape belongs to a closed LD cache domain, never an output pool.
        // A declined block computes its own original full Envelope instead.
        bool useOwnedEnvelopeShape = ownedImmediateLaserDiscEnvelopeShape is { Length: > 0 }
            && ownedImmediateLaserDiscEnvelopeShape.Length == input.Length
            && analytic is not null && analytic.Length == input.Length
            && outputBuffers is null
            && !includeAnalyticOutput
            && DspBackend is VHSDecode.Core.Dsp.DspBackend.Exact or VHSDecode.Core.Dsp.DspBackend.IppFast
            && referenceFilters?.ClipDemodForVideo == true
            && fmDemodulatorMode == RfFmDemodulatorMode.ConjugateProduct
            && !useResidentApproxTimeDomain && vhsEnvelopeSource is null
            && !vhsAnalyticComponentsReady
            && (rfHighBoost is null || rfHighBoost.Multiplier == 0.0);
        double[] envelope = useOwnedEnvelopeShape
            ? ownedImmediateLaserDiscEnvelopeShape!
            : useResidentApproxTimeDomain
            ? BuildVhsEnvelope(
                    residentApprox!.RealInput,
                    vhsEnvelopeFilter!,
                    residentApprox.RealOutput,
                    reusableEnvelope,
                    vhsEnvelopeIppFilter)
            : vhsEnvelopeSource is not null && vhsEnvelopeFilter is not null
                ? BuildVhsEnvelope(
                    vhsEnvelopeSource.AsSpan(0, input.Length),
                    vhsEnvelopeFilter,
                    vhsRealFftWorkspace!.RawEnvelope.AsSpan(0, input.Length),
                    reusableEnvelope,
                    vhsEnvelopeIppFilter)
            : vhsAnalyticComponentsReady
                ? BuildAnalyticMagnitudeEnvelope(
                        vhsRfFilteredReal!.AsSpan(0, input.Length),
                        vhsRealFftWorkspace!.Imaginary.AsSpan(0, input.Length),
                        reusableEnvelope)
                : BuildAnalyticMagnitudeEnvelope(
                        analytic ?? throw new InvalidOperationException("The analytic RF signal was not initialized."),
                        reusableEnvelope);
        bool vhsWeakRfSignal = false;
        if (vhsEnvelopeSource is not null || useResidentApproxTimeDomain)
        {
            for (int i = 0; i < envelope.Length; i++)
            {
                if (envelope[i] == 0.0)
                {
                    vhsWeakRfSignal = true;
                    break;
                }
            }
        }
        if (useVhsComplexRfHighBoostPath)
        {
            VhsRealFftWorkspace workspace = vhsRealFftWorkspace!;
            if (ApplyVhsComplexRfHighBoostIfPresent(
                rfFilteredSpectrum!,
                vhsRfFilteredReal!.AsSpan(0, input.Length),
                envelope,
                rfHighBoost,
                vhsRfTopFilter!,
                workspace))
            {
                BuildVhsComplexAnalyticSignal(
                    rfFilteredSpectrum,
                    hilbertMultiplier,
                    workspace);
                analytic = workspace.FullAnalytic;
            }
        }
        else if (vhsRfFilteredHalf is not null
            && vhsRfFilteredReal is not null
            && vhsRfTopFilter is not null
            && ApplyVhsRfHighBoostIfPresent(
                vhsRfFilteredHalf.AsSpan(0, vhsRealSpectrumLength),
                vhsRfFilteredReal.AsSpan(0, input.Length),
                envelope,
                rfHighBoost,
                vhsRfTopFilter,
                vhsRealFftWorkspace!))
        {
            ReadOnlySpan<Complex> boostedHalf = vhsRfFilteredHalf.AsSpan(0, vhsRealSpectrumLength);
            double[] boostedReal = vhsRealFftWorkspace!.Real;
            vhsRealFftWorkspace!.Inverse(boostedHalf, boostedReal);
            BuildVhsAnalyticImaginary(
                boostedHalf,
                input.Length,
                vhsRealFftWorkspace!);
            vhsAnalyticComponentsReady = true;
        }
        else if (rfFilteredSpectrum is not null
            && ApplyRfHighBoostIfPresent(rfFilteredSpectrum, envelope, rfHighBoost))
        {
            Complex[] analyticSpectrum = rfFilteredSpectrum.ToArray();
            ApplyHilbertMultiplierInPlace(analyticSpectrum, hilbertMultiplier);
            InverseLaserDiscFullSpectrumInPlace(analyticSpectrum);
            analytic = analyticSpectrum;
        }

        if (useResidentApproxTimeDomain)
        {
            residentApprox!.InverseHilbertInPlace(vhsRfFilteredApproxSlot!.Value);
            vhsApproxTimeDomainComponentsReady = true;
        }

        if (analytic is null
            && !vhsAnalyticComponentsReady
            && !vhsApproxTimeDomainComponentsReady
            && (vhsRfFilteredHalf is not null || vhsRfFilteredApproxSlot is not null)
            && vhsRfFilteredReal is not null)
        {
            if (vhsRfFilteredApproxSlot is { } filteredSlot)
            {
                residentApprox!.InverseHilbert(filteredSlot, vhsRealFftWorkspace!.Imaginary);
            }
            else
            {
                BuildVhsAnalyticImaginary(
                    vhsRfFilteredHalf!.AsSpan(0, vhsRealSpectrumLength),
                    input.Length,
                    vhsRealFftWorkspace!);
            }

            vhsAnalyticComponentsReady = true;
        }

        if (analytic is null
            && !vhsAnalyticComponentsReady
            && !vhsApproxTimeDomainComponentsReady)
        {
            throw new InvalidOperationException("The analytic RF signal was not initialized.");
        }

        double[] demodRaw;
        float[]? demodRawFloat32 = null;
        Complex[] analyticOutput;
        if (vhsApproxTimeDomainComponentsReady)
        {
            Span<float> real = residentApprox!.RealInput;
            Span<float> imaginary = residentApprox.RealOutput;
            demodRawFloat32 = outputBuffers!.VideoFloat32!;
            PortedMath.UnwrapHilbertVhsRustApproximation(
                real,
                imaginary,
                SampleRateHz,
                demodRawFloat32);
            if (produceApproxChroma && useApproxDirectFloat32DiffRepair)
            {
                _fmDemodulation.ApplyApproxDiffDemodRepairIfPresent(
                    demodRawFloat32,
                    real,
                    imaginary,
                    diffDemodRepair,
                    outputBuffers.VideoLowPassFloat32!);
            }
            else
            {
                _fmDemodulation.ApplyDiffDemodRepairIfPresent(
                    demodRawFloat32,
                    real,
                    imaginary,
                    diffDemodRepair,
                    vhsRealFftWorkspace!);
            }
            demodRaw = [];
            analyticOutput = [];
        }
        else if (vhsAnalyticComponentsReady)
        {
            ReadOnlySpan<double> real = vhsRfFilteredReal!.AsSpan(0, input.Length);
            ReadOnlySpan<double> imaginary = vhsRealFftWorkspace!.Imaginary.AsSpan(0, input.Length);
            if (includeDemodRawOutput)
            {
                demodRaw = _fmDemodulation.DemodulateAnalytic(real, imaginary, fmDemodulatorMode);
            }
            else
            {
                demodRaw = vhsRealFftWorkspace.RawEnvelope;
                _fmDemodulation.DemodulateAnalytic(
                    real,
                    imaginary,
                    fmDemodulatorMode,
                    demodRaw.AsSpan(0, input.Length));
            }

            _fmDemodulation.ApplyDiffDemodRepairIfPresent(
                demodRaw,
                real,
                imaginary,
                diffDemodRepair,
                fmDemodulatorMode,
                vhsRealFftWorkspace,
                preserveAnalyticComponents: includeAnalyticOutput);
            analyticOutput = includeAnalyticOutput
                ? MaterializeVhsAnalyticSignal(real, imaginary)
                : [];
        }
        else
        {
            if (!includeDemodRawOutput && vhsWorkspaceComplexAnalyticReady)
            {
                demodRaw = vhsRealFftWorkspace!.RawEnvelope;
                _fmDemodulation.DemodulateAnalytic(
                    analytic!.AsSpan(0, input.Length),
                    fmDemodulatorMode,
                    demodRaw);
            }
            else
            {
                demodRaw = _fmDemodulation.DemodulateAnalytic(analytic!, fmDemodulatorMode);
            }

            _fmDemodulation.ApplyDiffDemodRepairIfPresent(
                demodRaw,
                analytic!,
                diffDemodRepair,
                fmDemodulatorMode,
                vhsRealFftWorkspace?.DiffedAnalytic,
                vhsWorkspaceComplexAnalyticReady
                    ? vhsRealFftWorkspace!.Real
                    : null);
            analyticOutput = includeAnalyticOutput
                ? vhsWorkspaceComplexAnalyticReady
                    ? analytic!.AsSpan(0, input.Length).ToArray()
                    : analytic!
                : [];
        }
        if (sharpnessEq is not null)
        {
            demodRaw = ApplySharpnessEqStateful(demodRaw, sharpnessEq);
        }

        if (chromaTrap is not null)
        {
            demodRaw = ApplyChromaTrap(demodRaw, SampleRateHz, chromaTrap.FscHz);
        }

        if (compactPostFmVideo
            && (deferPostFmVideo || !useOwnedEnvelopeShape || useVhsRealFft
                || DspBackend is not (DspBackend.Exact or DspBackend.IppFast)
                || !Avx2.IsSupported || outputBuffers is not null
                || !includeDemodRawOutput || !includeRfHighPassOutput || includeAnalyticOutput
                || input.Length != LaserDiscEfmScratchHandoff.BlockLength
                || SampleRateHz != 40_000_000.0
                || nonlinearDeemphasis is not null || subDeemphasis is not null || betamaxFscNotchHz is not null
                || referenceFilters is not
                {
                    ClipDemodForVideo: true,
                    VideoBurst: { Length: LaserDiscEfmScratchHandoff.BlockLength },
                    VideoBurstOffset: 40,
                    VideoPilot: null
                }))
        {
            throw new InvalidOperationException("Compact post-FM video requires a compatible private LD CPU block.");
        }

        if (projectRawDemod
            && (DspBackend != DspBackend.Exact || useVhsRealFft || !useOwnedEnvelopeShape
                || !includeDemodRawOutput || includeAnalyticOutput || outputBuffers is not null
                || deferPostFmVideo || compactPostFmVideo || compactRfHighPass || deferredHighPass is not null
                || SampleRateHz != 40_000_000.0 || referenceFilters?.ClipDemodForVideo != true
                || fmDemodulatorMode != RfFmDemodulatorMode.ConjugateProduct
                || diffDemodRepair is not null || sharpnessEq is not null || chromaTrap is not null))
        {
            throw new InvalidOperationException("Raw demod projection requires a fresh private Exact LD FM array.");
        }

        if (deferPostFmVideo)
        {
            // The owned stream retains the pre-clip FM samples until its CUDA wave completes.
            if (!useOwnedEnvelopeShape || DspBackend != DspBackend.Exact
                || !includeDemodRawOutput || !includeRfHighPassOutput
                || demodRaw.Length != LaserDiscEfmScratchHandoff.BlockLength
                || outputBuffers is not null || efmScratchHandoff is not null)
            {
                throw new InvalidOperationException("Invalid private LD post-FM deferred block.");
            }

            if (deferredHighPass is not null)
            {
                if (precomputedInputSpectrum is not { Length: LaserDiscEfmScratchHandoff.BlockLength } source
                    || rfFilteredSpectrum is not { Length: LaserDiscEfmScratchHandoff.BlockLength } scratch
                    || !ReferenceEquals(analytic, scratch) || analyticOutput.Length != 0)
                {
                    throw new InvalidOperationException("Invalid owned RF high-pass scratch handoff.");
                }

                // FM is independent and analytic output is absent. Hand off the original arrays.
                deferredHighPass[deferredHighPassOrdinal] = new DeferredLaserDiscHighPass(source, scratch);
            }

            return new RfDemodulatedBlock(
                [], demodRaw, analyticOutput, envelope, [], rfHighPass,
                VhsWeakRfSignal: vhsWeakRfSignal);
        }

        bool pairOwnedPostDemodInverse = _pairOwnedExactPostDemodInverse
            && projectRawDemod && DspBackend == DspBackend.Exact && !UsesIppComplexFft
            && input.Length == LaserDiscEfmScratchHandoff.BlockLength && !useVhsRealFft && !compactPostFmVideo
            && nonlinearDeemphasis is null && subDeemphasis is null && videoLowPassOffset == 32
            && referenceFilters is { VideoBurst: { Length: LaserDiscEfmScratchHandoff.BlockLength },
                VideoBurstOffset: 40, VideoPilot: null };

        ReadOnlySpan<double> demodVideoSource = demodRaw;
        int demodVideoLength = demodRawFloat32?.Length
            ?? demodVideoSource.Length;
        double[]? clippedDemod = null;
        byte[]? rawDemodMask = null;
        if (projectRawDemod)
        {
            rawDemodMask = DemodVideoClipper.ProjectNyquistAndClipOwned(demodRaw, SampleRateHz);
        }
        else if (referenceFilters?.ClipDemodForVideo == true)
        {
            clippedDemod = ClipDemodForVideo(demodRaw, SampleRateHz);
            demodVideoSource = clippedDemod;
        }

        Complex[]? demodSpectrum = null;
        Complex[]? videoSpectrum = null;
        int activeSpectrumLength;
        bool useCompactApproxFloat32Outputs = residentApprox is not null
            && outputBuffers?.VideoFloat32 is not null
            && outputBuffers.VideoLowPassFloat32 is not null
            && nonlinearDeemphasis is null
            && subDeemphasis is null
            && betamaxFscNotchHz is null;
        float[]? videoFloat32 = null;
        double[] video;
        if (useVhsRealFft)
        {
            VhsRealFftWorkspace workspace = vhsRealFftWorkspace!;
            activeSpectrumLength = vhsRealSpectrumLength;
            if (residentApprox is not null)
            {
                if (demodRawFloat32 is not null)
                {
                    residentApprox.Forward(
                        demodRawFloat32,
                        ApproxSpectrumSlot.First);
                }
                else
                {
                    residentApprox.Forward(
                        demodVideoSource,
                        ApproxSpectrumSlot.First);
                }
                if (approxFilterBank is null)
                {
                    residentApprox.Multiply(
                        ApproxSpectrumSlot.First,
                        videoFilter,
                        ApproxSpectrumSlot.Second);
                }
                else
                {
                    residentApprox.Multiply(
                        ApproxSpectrumSlot.First,
                        approxFilterBank.Video,
                        ApproxSpectrumSlot.Second);
                }
                if (useCompactApproxFloat32Outputs)
                {
                    videoFloat32 = outputBuffers!.VideoFloat32!;
                    video = [];
                    residentApprox.Inverse(
                        ApproxSpectrumSlot.Second,
                        videoFloat32);
                }
                else
                {
                    video = outputBuffers?.Video is { Length: > 0 } reusableVideo
                        ? reusableVideo
                        : new double[demodVideoLength];
                    residentApprox.Inverse(
                        ApproxSpectrumSlot.Second,
                        video);
                }
            }
            else
            {
                demodSpectrum = workspace.First;
                videoSpectrum = workspace.Second;
                if (includeDemodRawOutput)
                {
                    workspace.Forward(demodVideoSource, demodSpectrum);
                }
                else
                {
                    workspace.ForwardOwned(clippedDemod ?? demodRaw, demodSpectrum);
                }

                ApplyNumpyRealFrequencyFilter(
                    demodSpectrum.AsSpan(0, activeSpectrumLength),
                    videoFilter,
                    demodVideoLength,
                    videoSpectrum.AsSpan(0, activeSpectrumLength),
                    workspace);
                video = outputBuffers?.Video is { Length: > 0 } reusableVideo
                    ? reusableVideo
                    : new double[demodVideoLength];
                workspace.Inverse(
                    videoSpectrum.AsSpan(0, activeSpectrumLength),
                    video);
            }
        }
        else
        {
            demodSpectrum = ForwardLaserDiscFullSpectrum(demodVideoSource);
            // The RF spectrum is dead after analytic demodulation. Keep this
            // block-local storage for the video and reference inverse transforms.
            videoSpectrum = rfFilteredSpectrum!;
            ApplyFrequencyFilter(demodSpectrum, videoFilter, videoSpectrum);
            activeSpectrumLength = demodSpectrum.Length;
            Complex[] videoComplex;
            if (nonlinearDeemphasis is null && subDeemphasis is null)
            {
                InversePostDemodInPlace(videoSpectrum, pairOwnedPostDemodInverse);
                videoComplex = videoSpectrum;
            }
            else
            {
                videoComplex = InverseLaserDiscFullSpectrum(videoSpectrum);
            }

            if (compactPostFmVideo)
            {
                videoFloat32 = LdCompactVideoExtractor.Create(videoComplex);
                video = [];
            }
            else
            {
                video = ExtractReal(videoComplex);
            }
        }

        ReadOnlySpan<Complex> activeVideoSpectrum;
        if (residentApprox is not null
            && (nonlinearDeemphasis is not null || subDeemphasis is not null))
        {
            videoSpectrum = vhsRealFftWorkspace!.Second;
            residentApprox.MaterializeSpectrum(
                ApproxSpectrumSlot.Second,
                videoSpectrum);
            activeVideoSpectrum = videoSpectrum.AsSpan(0, activeSpectrumLength);
        }
        else
        {
            activeVideoSpectrum = videoSpectrum is null
                ? ReadOnlySpan<Complex>.Empty
                : videoSpectrum.AsSpan(0, activeSpectrumLength);
        }

        _deemphasis.ApplyNonlinearDeemphasisIfPresent(video, activeVideoSpectrum, nonlinearDeemphasis, useVhsRealFft);
        _deemphasis.ApplySubDeemphasisIfPresent(
            video,
            activeVideoSpectrum,
            subDeemphasis,
            useVhsRealFft,
            vhsRealFftWorkspace);
        if (betamaxFscNotchHz is { } fscNotchHz)
        {
            ApplyBetamaxFscNotchInPlace(video, SampleRateHz, fscNotchHz);
        }

        float[]? videoLowPassFloat32 = null;
        double[] videoLowPass;
        if (useVhsRealFft)
        {
            if (residentApprox is not null)
            {
                if (approxFilterBank is null)
                {
                    residentApprox.Multiply(
                        ApproxSpectrumSlot.First,
                        videoLowPassFilter,
                        ApproxSpectrumSlot.Second);
                }
                else
                {
                    residentApprox.Multiply(
                        ApproxSpectrumSlot.First,
                        approxFilterBank.VideoLowPass05,
                        ApproxSpectrumSlot.Second);
                }
                if (useCompactApproxFloat32Outputs)
                {
                    videoLowPassFloat32 = outputBuffers!.VideoLowPassFloat32!;
                    videoLowPass = [];
                    residentApprox.Inverse(
                        ApproxSpectrumSlot.Second,
                        videoLowPassFloat32);
                }
                else
                {
                    videoLowPass = outputBuffers?.VideoLowPass is { Length: > 0 } reusableLowPass
                        ? reusableLowPass
                        : new double[demodVideoLength];
                    residentApprox.Inverse(
                        ApproxSpectrumSlot.Second,
                        videoLowPass);
                }
            }
            else
            {
                videoLowPass = outputBuffers?.VideoLowPass is { Length: > 0 } reusableLowPass
                    ? reusableLowPass
                    : new double[demodVideoLength];
                Span<Complex> videoLowPassSpectrum =
                    videoSpectrum!.AsSpan(0, activeSpectrumLength);
                ApplyNumpyRealFrequencyFilter(
                    demodSpectrum!.AsSpan(0, activeSpectrumLength),
                    videoLowPassFilter,
                    demodVideoLength,
                    videoLowPassSpectrum,
                    vhsRealFftWorkspace!);
                vhsRealFftWorkspace!.Inverse(videoLowPassSpectrum, videoLowPass);
            }
        }
        else
        {
            Complex[] videoLowPassSpectrum = videoSpectrum!;
            ApplyFrequencyFilter(demodSpectrum!, videoLowPassFilter, videoLowPassSpectrum);
            InversePostDemodInPlace(videoLowPassSpectrum, pairOwnedPostDemodInverse);
            if (compactPostFmVideo)
            {
                videoLowPassFloat32 = LdCompactVideoExtractor.Create(videoLowPassSpectrum);
                videoLowPass = [];
            }
            else
            {
                videoLowPass = ExtractReal(videoLowPassSpectrum);
            }
        }

        if (videoLowPassOffset != 0)
        {
            if (videoLowPassFloat32 is not null)
            {
                FrequencyDomainFilter.RollInPlace(
                    videoLowPassFloat32,
                    -videoLowPassOffset);
            }
            else
            {
                FrequencyDomainFilter.RollInPlace(videoLowPass, -videoLowPassOffset);
            }
        }

        ReadOnlySpan<Complex> referenceSpectrum = ReadOnlySpan<Complex>.Empty;
        if (useVhsRealFft
            && (referenceFilters?.VideoBurst is not null
                || referenceFilters?.VideoPilot is not null))
        {
            if (residentApprox is not null)
            {
                demodSpectrum = vhsRealFftWorkspace!.First;
                residentApprox.MaterializeSpectrum(
                    ApproxSpectrumSlot.First,
                    demodSpectrum);
            }

            referenceSpectrum = demodSpectrum!.AsSpan(0, activeSpectrumLength);
        }

        float[]? ldVideoBurstFloat32 = null;
        double[]? videoBurst;
        if (compactPostFmVideo)
        {
            RfVideoReferenceFilterSet ldReference = referenceFilters!;
            Complex[] filteredBurst = videoSpectrum!;
            ApplyFrequencyFilter(demodSpectrum!, ldReference.VideoBurst!, filteredBurst);
            InverseLaserDiscFullSpectrumInPlace(filteredBurst);
            ldVideoBurstFloat32 = LdCompactVideoExtractor.Create(filteredBurst);
            FrequencyDomainFilter.RollInPlace(ldVideoBurstFloat32, -ldReference.VideoBurstOffset);
            videoBurst = null;
        }
        else
        {
            videoBurst = useVhsRealFft
                ? DecodeRealReferenceIfPresent(
                    referenceSpectrum,
                    referenceFilters?.VideoBurst,
                    referenceFilters?.VideoBurstOffset ?? 0,
                    demodVideoLength)
                : DecodeReferenceIfPresent(
                    demodSpectrum!,
                    referenceFilters?.VideoBurst,
                    referenceFilters?.VideoBurstOffset ?? 0,
                    videoSpectrum!,
                    pairOwnedPostDemodInverse);
        }

        double[]? videoPilot = useVhsRealFft
            ? DecodeRealReferenceIfPresent(
                referenceSpectrum,
                referenceFilters?.VideoPilot,
                offset: 0,
                demodVideoLength)
            : DecodeReferenceIfPresent(
                demodSpectrum!,
                referenceFilters?.VideoPilot,
                offset: 0,
                videoSpectrum!);

        var result = new RfDemodulatedBlock(
            video,
            includeDemodRawOutput && rawDemodMask is null ? demodRaw : [],
            analyticOutput,
            envelope,
            videoLowPass,
            rfHighPass,
            VideoBurst: videoBurst,
            VideoPilot: videoPilot,
            VhsWeakRfSignal: vhsWeakRfSignal)
        {
            VideoFloat32 = videoFloat32,
            VideoLowPassFloat32 = videoLowPassFloat32,
            ChromaFloat32 = currentIppChroma,
            LdVideoBurstFloat32 = ldVideoBurstFloat32,
            LdRfHighPassFloat32 = rfHighPassFloat32,
            LdRawDemodNyquistMask = rawDemodMask
        };

        // The final LPF/Burst/Pilot readers and result construction completed.
        // Only this invocation's fresh full-complex D can become EFM storage.
        if (efmScratchHandoff is not null
            && useOwnedEnvelopeShape
            && !useVhsRealFft
            && input.Length == LaserDiscEfmScratchHandoff.BlockLength
            && demodSpectrum is { Length: LaserDiscEfmScratchHandoff.BlockLength })
        {
            efmScratchHandoff.Publish(this, demodSpectrum);
        }

        return result;
    }

    public static Complex[] RemoveLdPalV4300DSpur(ReadOnlySpan<Complex> spectrum, double sampleRateHz)
    {
        if (sampleRateHz <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        Complex[] output = spectrum.ToArray();
        if (output.Length == 0)
        {
            return output;
        }

        int start = Math.Clamp((int)(output.Length * (8_420_000.0 / sampleRateHz)), 0, output.Length);
        int end = Math.Clamp((int)(1.0 + (output.Length * (8_600_000.0 / sampleRateHz))), start, output.Length);
        int count = end - start;
        if (count <= 0)
        {
            return output;
        }

        var magnitudes = new double[count];
        for (int i = 0; i < magnitudes.Length; i++)
        {
            Complex value = output[start + i];
            double realSquared = value.Real * value.Real;
            double imaginarySquared = value.Imaginary * value.Imaginary;
            magnitudes[i] = Math.Sqrt(realSquared + imaginarySquared);
        }

        (double mean, double standardDeviation) = NumpyReduction.MeanStandardDeviationFloat64(magnitudes);
        double threshold = mean + (standardDeviation * 3.0);
        for (int i = 0; i < magnitudes.Length; i++)
        {
            if (magnitudes[i] > threshold)
            {
                int bin = start + i;
                ZeroMirroredBin(output, bin - 1);
                ZeroMirroredBin(output, bin);
                ZeroMirroredBin(output, bin + 1);
            }
        }

        return output;
    }

    public static void ReplaceSpikes(
        double[] demod,
        double[] demodDiffed,
        double maxValue,
        int replaceStart = 8,
        int replaceEnd = 30)
        => RfFmDemodulation.ReplaceSpikes(demod, demodDiffed, maxValue, replaceStart, replaceEnd);

    internal static void ReplaceSpikes(
        Span<float> demod,
        ReadOnlySpan<float> demodDiffed,
        double maxValue,
        int replaceStart = 8,
        int replaceEnd = 30)
        => RfFmDemodulation.ReplaceSpikes(demod, demodDiffed, maxValue, replaceStart, replaceEnd);

    internal void ApplyApproxDiffDemodRepairIfPresent(
        Span<float> demod,
        Span<float> real,
        Span<float> imaginary,
        DiffDemodRepairOptions? options,
        Span<float> demodDiffed)
        => _fmDemodulation.ApplyApproxDiffDemodRepairIfPresent(demod, real, imaginary, options, demodDiffed);

    public static double[] ApplyChromaTrap(ReadOnlySpan<double> luminance, double sampleRateHz, double fscHz)
        => ChromaTrapFilter.Apply(luminance, sampleRateHz, fscHz);

    public static double[] ApplyBetamaxFscNotch(
        ReadOnlySpan<double> video,
        double sampleRateHz,
        double fscHz)
    {
        TransferFunction notch = BuildBetamaxFscNotch(sampleRateHz, fscHz);
        int defaultPadLength = IirFilter.DefaultPadLength(notch);
        return video.Length > defaultPadLength
            ? IirFilter.ApplyForwardBackward(notch, video)
            : IirFilter.ApplyForwardBackward(notch, video, padLength: 0);
    }

    internal static void ApplyBetamaxFscNotchInPlace(
        Span<double> video,
        double sampleRateHz,
        double fscHz)
    {
        TransferFunction notch = BuildBetamaxFscNotch(sampleRateHz, fscHz);
        int defaultPadLength = IirFilter.DefaultPadLength(notch);
        if (video.Length > defaultPadLength)
        {
            IirFilter.ApplyForwardBackwardInPlace(notch, video);
        }
        else
        {
            IirFilter.ApplyForwardBackwardInPlace(notch, video, padLength: 0);
        }
    }

    private static TransferFunction BuildBetamaxFscNotch(
        double sampleRateHz,
        double fscHz)
    {
        if (sampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        double nyquistHz = sampleRateHz / 2.0;
        if (fscHz <= 0.0 || fscHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(fscHz), "Betamax fsc notch frequency must be between 0 Hz and Nyquist.");
        }

        return IirFilterDesign.Notch(fscHz / nyquistHz, q: 2.0);
    }

    public static double[] ApplySharpnessEq(
        ReadOnlySpan<double> demod,
        double sampleRateHz,
        SharpnessEqOptions options)
        => RfSharpnessEqualizer.ApplySharpnessEq(demod, sampleRateHz, options);

    internal double[] ApplySharpnessEqStateful(
        ReadOnlySpan<double> demod,
        SharpnessEqOptions options)
        => (_sharpnessEqualizer ??= new RfSharpnessEqualizer(SampleRateHz)).ApplyStateful(demod, options);

    public static double[] ApplyNonlinearDeemphasis(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        double sampleRateHz,
        NonlinearDeemphasisOptions options)
        => RfDeemphasis.ApplyNonlinearDeemphasis(video, videoSpectrum, sampleRateHz, options);

    public static double[] ApplySubDeemphasis(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        double sampleRateHz,
        SubDeemphasisOptions options)
        => RfDeemphasis.ApplySubDeemphasis(video, videoSpectrum, sampleRateHz, options);

    internal static double[] ApplyNonlinearDeemphasisReal(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        double sampleRateHz,
        NonlinearDeemphasisOptions options)
        => RfDeemphasis.ApplyNonlinearDeemphasisReal(video, videoSpectrum, sampleRateHz, options);

    internal static double[] ApplySubDeemphasisReal(
        ReadOnlySpan<double> video,
        ReadOnlySpan<Complex> videoSpectrum,
        double sampleRateHz,
        SubDeemphasisOptions options)
        => RfDeemphasis.ApplySubDeemphasisReal(video, videoSpectrum, sampleRateHz, options);

    internal static double[] BuildAnalyticMagnitude(ReadOnlySpan<double> input)
        => RfDeemphasis.BuildAnalyticMagnitude(input);

    internal static void BuildAnalyticMagnitudeWithWorkspace(
        ReadOnlySpan<double> input,
        double[] magnitude,
        Complex[] spectrum,
        Complex[] transformScratch)
        => RfDeemphasis.BuildAnalyticMagnitudeWithWorkspace(input, magnitude, spectrum, transformScratch);

    internal static Complex[] BuildNonlinearHighPassFilter(
        double sampleRateHz,
        int length,
        NonlinearDeemphasisOptions options)
        => RfDeemphasisFilterPlans.BuildNonlinearHighPassFilter(sampleRateHz, length, options);

    internal static Complex[] BuildNonlinearHighPassFilter(
        double sampleRateHz,
        int length,
        double highPassHz,
        double? bandPassUpperHz,
        int order)
        => RfDeemphasisFilterPlans.BuildNonlinearHighPassFilter(sampleRateHz, length, highPassHz, bandPassUpperHz, order);

    public static Complex[] IdentityFilter(int length)
    {
        var output = new Complex[length];
        Array.Fill(output, Complex.One);
        return output;
    }

    internal double[] CompleteDeferredLaserDiscHighPass(DeferredLaserDiscHighPass work, ReadOnlySpan<Complex> filter)
    {
        if (work.InputSpectrum is not { Length: LaserDiscEfmScratchHandoff.BlockLength } source
            || work.Scratch is not { Length: LaserDiscEfmScratchHandoff.BlockLength } scratch
            || ReferenceEquals(source, scratch))
        {
            throw new InvalidOperationException("Invalid deferred RF high-pass input.");
        }

        ApplyFrequencyFilter(source, filter, scratch);
        return InverseAndExtractLaserDiscHighPass(scratch);
    }

    private double[] InverseAndExtractLaserDiscHighPass(Complex[] spectrum)
    {
        InverseLaserDiscFullSpectrumInPlace(spectrum);
        return ExtractReal(spectrum);
    }

    private void RunParallelVhsInverseStaging(
        VhsRealFftWorkspace workspace,
        Complex[] rfFilteredHalf,
        int spectrumLength,
        int inputLength)
    {
        VhsInverseCompanionScheduler? scheduler =
            _fftWorkspaces.InverseCompanionScheduler;
        if (scheduler is null
            || !scheduler.TryQueue(
                () => CompleteNumpyVhsComplexAnalyticSignal(
                    workspace,
                    inputLength),
                out VhsInverseCompanionWorkItem analyticInverse))
        {
            workspace.Inverse(
                rfFilteredHalf.AsSpan(0, spectrumLength),
                workspace.Real);
            CompleteNumpyVhsComplexAnalyticSignal(workspace, inputLength);
            return;
        }

        CompleteParallelVhsInverseStaging(
            workspace,
            rfFilteredHalf,
            spectrumLength,
            analyticInverse);
    }

    private static void CompleteParallelVhsInverseStaging(
        VhsRealFftWorkspace workspace,
        Complex[] rfFilteredHalf,
        int spectrumLength,
        VhsInverseCompanionWorkItem analyticTransform)
    {
        try
        {
            ExceptionDispatchInfo? realInverseFailure = null;
            try
            {
                workspace.Inverse(
                    rfFilteredHalf.AsSpan(0, spectrumLength),
                    workspace.Real);
            }
            catch (Exception exception)
            {
                realInverseFailure = ExceptionDispatchInfo.Capture(exception);
            }

            try
            {
                analyticTransform.Wait();
            }
            catch when (realInverseFailure is not null)
            {
                // Serial execution would surface the real inverse failure first.
            }

            realInverseFailure?.Throw();
        }
        finally
        {
            analyticTransform.Dispose();
        }
    }

    private static void DrainSpeculativeVhsAnalytic(
        VhsInverseCompanionWorkItem? analyticTransform)
    {
        if (analyticTransform is null)
        {
            return;
        }

        try
        {
            analyticTransform.Wait();
        }
        catch
        {
            // An earlier primary-path failure retains serial exception priority.
        }
        finally
        {
            analyticTransform.Dispose();
        }
    }

    private void RunParallelIppVhsInverseStaging(
        VhsRealFftWorkspace workspace,
        Complex[] rfFilteredHalf,
        int spectrumLength)
    {
        VhsInverseCompanionScheduler? scheduler =
            _fftWorkspaces.InverseCompanionScheduler;
        if (scheduler is null
            || !scheduler.TryQueue(
                () => workspace.InverseCompanion(
                    workspace.HilbertHalf.AsSpan(0, spectrumLength),
                    workspace.Imaginary),
                out VhsInverseCompanionWorkItem analyticInverse))
        {
            workspace.Inverse(
                rfFilteredHalf.AsSpan(0, spectrumLength),
                workspace.Real);
            workspace.InverseCompanion(
                workspace.HilbertHalf.AsSpan(0, spectrumLength),
                workspace.Imaginary);
            return;
        }

        try
        {
            ExceptionDispatchInfo? realInverseFailure = null;
            try
            {
                workspace.Inverse(
                    rfFilteredHalf.AsSpan(0, spectrumLength),
                    workspace.Real);
            }
            catch (Exception exception)
            {
                realInverseFailure = ExceptionDispatchInfo.Capture(exception);
            }

            try
            {
                analyticInverse.Wait();
            }
            catch when (realInverseFailure is not null)
            {
                // Serial execution would surface the real inverse failure first.
            }

            realInverseFailure?.Throw();
        }
        finally
        {
            analyticInverse.Dispose();
        }
    }

    private static double[] ExtractReal(ReadOnlySpan<Complex> values)
        => ComplexRealExtractor.Create(values);

    private static void ExtractReal(
        ReadOnlySpan<Complex> values,
        Span<double> output)
    {
        if (output.Length != values.Length)
        {
            throw new ArgumentException(
                "Real output length must match the complex input length.",
                nameof(output));
        }

        for (int i = 0; i < output.Length; i++)
        {
            output[i] = values[i].Real;
        }
    }

    internal static double[] BuildVhsRawEnvelope(ReadOnlySpan<double> filteredReal)
        => RfEnvelope.BuildVhsRawEnvelope(filteredReal);

    private double[]? DecodeReferenceIfPresent(
        ReadOnlySpan<Complex> spectrum,
        Complex[]? filter,
        int offset,
        Complex[] filteredSpectrum,
        bool pairPackets = false)
    {
        if (filter is null)
        {
            return null;
        }

        ApplyFrequencyFilter(spectrum, filter, filteredSpectrum);
        InversePostDemodInPlace(filteredSpectrum, pairPackets);
        double[] output = ExtractReal(filteredSpectrum);

        if (offset != 0)
        {
            FrequencyDomainFilter.RollInPlace(output, -offset);
        }

        return output;
    }

    private static double[]? DecodeRealReferenceIfPresent(
        ReadOnlySpan<Complex> spectrum,
        Complex[]? filter,
        int offset,
        int realLength)
    {
        if (filter is null)
        {
            return null;
        }

        Complex[] filteredSpectrum = ApplyNumpyRealFrequencyFilter(
            spectrum,
            filter,
            realLength);
        double[] output = PocketFftReal.Inverse(filteredSpectrum, realLength);
        if (offset != 0)
        {
            FrequencyDomainFilter.RollInPlace(output, -offset);
        }

        return output;
    }

    private static double[] ClipDemodForVideo(ReadOnlySpan<double> demod, double sampleRateHz)
        => DemodVideoClipper.Create(demod, sampleRateHz);

    private static void MultiplyFrequencyFilterInPlace(Complex[] spectrum, ReadOnlySpan<Complex> filter)
    {
        if (filter.Length != spectrum.Length)
        {
            throw new ArgumentException("Frequency filter length must match input block length.", nameof(filter));
        }

        NumpyComplexMultiply.ApplyInPlace(spectrum, filter);
    }

    private static bool ApplyVhsRfHighBoostIfPresent(
        Span<Complex> rfFilteredHalfSpectrum,
        ReadOnlySpan<double> rfFiltered,
        ReadOnlySpan<double> envelope,
        RfHighBoostOptions? options,
        IReadOnlyList<SosSection> rfTopFilter,
        VhsRealFftWorkspace workspace)
    {
        if (rfFiltered.Length != envelope.Length
            || rfFilteredHalfSpectrum.Length != (rfFiltered.Length / 2) + 1)
        {
            throw new ArgumentException("VHS RF boost inputs must describe one real FFT block.");
        }

        // The filtered envelope owns its output, so this scratch is dead until demodulation.
        Span<double> highPart = workspace.RawEnvelope.AsSpan(0, rfFiltered.Length);
        if (!TryBuildVhsRfHighPart(
                rfFiltered,
                envelope,
                options,
                rfTopFilter,
                highPart))
        {
            return false;
        }

        if (workspace.First.Length < rfFilteredHalfSpectrum.Length)
        {
            throw new ArgumentException("RF high-boost spectrum buffer is too short.", nameof(workspace));
        }

        workspace.Forward(highPart, workspace.First);
        ReadOnlySpan<Complex> highPartSpectrum = workspace.First.AsSpan(0, rfFilteredHalfSpectrum.Length);
        for (int i = 0; i < rfFilteredHalfSpectrum.Length; i++)
        {
            rfFilteredHalfSpectrum[i] = new Complex(
                rfFilteredHalfSpectrum[i].Real + highPartSpectrum[i].Real,
                rfFilteredHalfSpectrum[i].Imaginary + highPartSpectrum[i].Imaginary);
        }

        return true;
    }

    internal sealed class VhsInverseCompanionScheduler : IDisposable
    {
        private readonly BlockingCollection<VhsInverseCompanionWorkItem> _queue;
        private readonly Thread[] _workers;
        private int _disposed;

        internal VhsInverseCompanionScheduler(int workerCount)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerCount);
            WorkerCount = workerCount;
            _queue = new BlockingCollection<VhsInverseCompanionWorkItem>(
                boundedCapacity: checked(workerCount * 2));
            _workers = new Thread[workerCount];
            int startedWorkers = 0;
            try
            {
                for (int i = 0; i < _workers.Length; i++)
                {
                    var worker = new Thread(ProcessQueue)
                    {
                        IsBackground = true,
                        Name = $"VHS inverse companion {i + 1}"
                    };
                    _workers[i] = worker;
                    worker.Start();
                    startedWorkers++;
                }
            }
            catch
            {
                _queue.CompleteAdding();
                for (int i = 0; i < startedWorkers; i++)
                {
                    _workers[i].Join();
                }

                _queue.Dispose();
                throw;
            }
        }

        internal int WorkerCount { get; }

        internal static VhsInverseCompanionScheduler? TryCreate(
            int workerCount)
        {
            try
            {
                return new VhsInverseCompanionScheduler(workerCount);
            }
            catch (Exception exception) when (
                exception is not OutOfMemoryException
                    and not AccessViolationException)
            {
                // Optional concurrency must not change decode startup behavior.
                return null;
            }
        }

        internal bool TryQueue(
            Action action,
            out VhsInverseCompanionWorkItem workItem)
        {
            ArgumentNullException.ThrowIfNull(action);
            var candidate = new VhsInverseCompanionWorkItem(action);
            try
            {
                if (Volatile.Read(ref _disposed) == 0
                    && _queue.TryAdd(candidate))
                {
                    workItem = candidate;
                    return true;
                }
            }
            catch (InvalidOperationException)
            {
                // Disposal completed or disposed the bounded queue between the state check and add.
            }

            candidate.Dispose();
            workItem = null!;
            return false;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _queue.CompleteAdding();
            foreach (Thread worker in _workers)
            {
                worker.Join();
            }

            _queue.Dispose();
        }

        private void ProcessQueue()
        {
            foreach (VhsInverseCompanionWorkItem workItem in
                     _queue.GetConsumingEnumerable())
            {
                workItem.Execute();
            }
        }
    }

    internal sealed class VhsInverseCompanionWorkItem : IDisposable
    {
        private readonly ManualResetEventSlim _completion = new(
            initialState: false,
            spinCount: 0);
        private Action? _action;
        private int _setCompleted;
        private ExceptionDispatchInfo? _failure;

        internal VhsInverseCompanionWorkItem(Action action)
        {
            _action = action;
        }

        internal void Execute()
        {
            try
            {
                Interlocked.Exchange(ref _action, null)?.Invoke();
            }
            catch (Exception exception)
            {
                _failure = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                _completion.Set();
                Volatile.Write(ref _setCompleted, 1);
            }
        }

        internal void Wait()
        {
            _completion.Wait();
            SpinWait spinner = default;
            while (Volatile.Read(ref _setCompleted) == 0)
            {
                spinner.SpinOnce();
            }

            _failure?.Throw();
        }

        public void Dispose()
            => _completion.Dispose();
    }

    private static bool ApplyVhsComplexRfHighBoostIfPresent(
        Complex[] rfFilteredSpectrum,
        ReadOnlySpan<double> rfFiltered,
        ReadOnlySpan<double> envelope,
        RfHighBoostOptions? options,
        IReadOnlyList<SosSection> rfTopFilter,
        VhsRealFftWorkspace workspace)
    {
        if (rfFiltered.Length != envelope.Length
            || rfFilteredSpectrum.Length != rfFiltered.Length)
        {
            throw new ArgumentException("VHS RF boost inputs must describe one complex FFT block.");
        }

        // The filtered envelope owns its output, so this scratch is dead until demodulation.
        Span<double> highPart = workspace.RawEnvelope.AsSpan(0, rfFiltered.Length);
        if (!TryBuildVhsRfHighPart(
                rfFiltered,
                envelope,
                options,
                rfTopFilter,
                highPart))
        {
            return false;
        }

        Span<Complex> highPartSpectrum = workspace.FullAnalytic.AsSpan(0, highPart.Length);
        PocketFftComplex.ForwardReal(highPart, highPartSpectrum);
        for (int i = 0; i < rfFilteredSpectrum.Length; i++)
        {
            rfFilteredSpectrum[i] = new Complex(
                rfFilteredSpectrum[i].Real + highPartSpectrum[i].Real,
                rfFilteredSpectrum[i].Imaginary + highPartSpectrum[i].Imaginary);
        }

        return true;
    }

    private static bool TryBuildVhsRfHighPart(
        ReadOnlySpan<double> rfFiltered,
        ReadOnlySpan<double> envelope,
        RfHighBoostOptions? options,
        IReadOnlyList<SosSection> rfTopFilter,
        Span<double> highPart)
    {
        if (options is null || options.Multiplier == 0.0)
        {
            return false;
        }

        for (int i = 0; i < envelope.Length; i++)
        {
            if (envelope[i] == 0.0)
            {
                return false;
            }
        }

        if (highPart.Length != rfFiltered.Length)
        {
            throw new ArgumentException(
                "VHS RF high-boost output must match the filtered RF input.",
                nameof(highPart));
        }

        float envelopeMean = NumpyReduction.MeanFloat32(envelope);
        float envelopeNumerator = envelopeMean * 0.9f;
        SosFilter.ApplyForwardBackwardTo(rfTopFilter, rfFiltered, highPart);
        for (int i = 0; i < highPart.Length; i++)
        {
            float envelopeScale = envelopeNumerator / (float)envelope[i];
            highPart[i] = (highPart[i] * envelopeScale) * options.Multiplier;
        }

        return true;
    }

    private bool ApplyRfHighBoostIfPresent(
        Complex[] rfFilteredSpectrum,
        ReadOnlySpan<double> envelope,
        RfHighBoostOptions? options)
    {
        if (options is null || options.Multiplier == 0.0)
        {
            return false;
        }

        double envelopeSum = 0.0;
        for (int i = 0; i < envelope.Length; i++)
        {
            if (envelope[i] == 0.0)
            {
                return false;
            }

            envelopeSum += envelope[i];
        }

        double envelopeMean = envelopeSum / envelope.Length;
        if (envelopeMean == 0.0)
        {
            return false;
        }

        Complex[] dataFilteredComplex = FastFourierTransform.Inverse(rfFilteredSpectrum);
        double[] dataFiltered = new double[dataFilteredComplex.Length];
        for (int i = 0; i < dataFiltered.Length; i++)
        {
            dataFiltered[i] = dataFilteredComplex[i].Real;
        }

        Complex[] rfTopFilter = BuildRfTopZeroPhaseResponse(options, dataFiltered.Length);
        Complex[] highPartSpectrum = ApplyFrequencyFilter(FastFourierTransform.Forward(dataFiltered), rfTopFilter);
        Complex[] highPartComplex = FastFourierTransform.Inverse(highPartSpectrum);
        double[] highPart = new double[highPartComplex.Length];
        for (int i = 0; i < highPart.Length; i++)
        {
            highPart[i] = highPartComplex[i].Real * ((envelopeMean * 0.9) / envelope[i]) * options.Multiplier;
        }

        Complex[] boostedSpectrum = FastFourierTransform.Forward(highPart);
        for (int i = 0; i < rfFilteredSpectrum.Length; i++)
        {
            rfFilteredSpectrum[i] += boostedSpectrum[i];
        }

        return true;
    }

    private Complex[] BuildRfTopZeroPhaseResponse(RfHighBoostOptions options, int length)
    {
        double nyquistHz = SampleRateHz / 2.0;
        if (options.LowHz <= 0.0 || options.LowHz >= options.HighHz || options.HighHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RF high boost band must be inside 0 Hz..Nyquist.");
        }

        Complex[] highPass = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthHighPass(order: 1, options.LowHz / nyquistHz),
            length);
        Complex[] lowPass = IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthLowPass(order: 1, options.HighHz / nyquistHz),
            length);
        var response = new Complex[length];
        for (int i = 0; i < response.Length; i++)
        {
            double magnitude = (highPass[i] * lowPass[i]).Magnitude;
            response[i] = new Complex(magnitude * magnitude, 0.0);
        }

        return response;
    }

    private static double[] ResampleLinear(ReadOnlySpan<double> input, int outputLength)
    {
        if (outputLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(outputLength));
        }

        if (input.IsEmpty)
        {
            return [];
        }

        if (input.Length == outputLength)
        {
            return input.ToArray();
        }

        var output = new double[outputLength];
        for (int i = 0; i < output.Length; i++)
        {
            double sourcePosition = (double)i * input.Length / output.Length;
            output[i] = SampleLinear(input, sourcePosition);
        }

        return output;
    }

    private static double SampleLinear(ReadOnlySpan<double> input, double position)
    {
        if (position <= 0.0)
        {
            return input[0];
        }

        int left = (int)Math.Floor(position);
        if (left >= input.Length - 1)
        {
            return input[^1];
        }

        double fraction = position - left;
        return input[left] + ((input[left + 1] - input[left]) * fraction);
    }

    private static void ZeroMirroredBin(Complex[] spectrum, int index)
    {
        if (index <= 0 || index >= spectrum.Length)
        {
            return;
        }

        spectrum[index] = Complex.Zero;
        int mirrored = spectrum.Length - index;
        if (mirrored > 0 && mirrored < spectrum.Length)
        {
            spectrum[mirrored] = Complex.Zero;
        }
    }
}
