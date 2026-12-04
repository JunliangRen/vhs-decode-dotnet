using System.Numerics;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Dsp.Ipp;
using static VHSDecode.Core.Dsp.RfEnvelope;
using static VHSDecode.Core.Dsp.RfSpectrumFilter;
using static VHSDecode.Core.Dsp.VhsRfAnalyticSignal;

namespace VHSDecode.Core.Dsp;

public sealed partial class RfDemodulator : IDisposable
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
        Func<int, IVhsRealFftPlan>? vhsRealFftPlanFactory = null,
        bool useArmComplexFft = false)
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
            vhsRealFftPlanFactory,
            useArmComplexFft);
    }

    public double SampleRateHz { get; }

    public DspBackend DspBackend { get; }

    public ApproxProvider? ApproxProvider { get; }

    internal bool ParallelizesVhsInverseStaging => _fftWorkspaces.ParallelizesVhsInverseStaging;

    internal int VhsInverseCompanionWorkerThreads => _fftWorkspaces.VhsInverseCompanionWorkerThreads;

    internal bool IsVhsInverseCompanionSchedulerCreated => _fftWorkspaces.IsVhsInverseCompanionSchedulerCreated;

    internal DspBackend? ComplexFftBackend => _fftWorkspaces.ComplexFftBackend;

    internal bool UsesIppComplexFft => ComplexFftBackend == DspBackend.IppFast;

    internal bool CanOmitOwnedLaserDiscEnvelope =>
        DspBackend == DspBackend.Exact || ComplexFftBackend is DspBackend.IppFast
            or DspBackend.VdspFast or DspBackend.ArmPlFast;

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
