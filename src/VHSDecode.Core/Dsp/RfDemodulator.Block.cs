using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Runtime.Intrinsics.X86;
using static VHSDecode.Core.Dsp.RfEnvelope;
using static VHSDecode.Core.Dsp.RfSpectrumFilter;
using static VHSDecode.Core.Dsp.VhsRfAnalyticSignal;

namespace VHSDecode.Core.Dsp;

public sealed partial class RfDemodulator
{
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
        SosFilter.Float32Plan? vhsEnvelopeSosPlan = null,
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
                    vhsEnvelopeIppFilter,
                    vhsEnvelopeSosPlan)
            : vhsEnvelopeSource is not null && vhsEnvelopeFilter is not null
                ? BuildVhsEnvelope(
                    vhsEnvelopeSource.AsSpan(0, input.Length),
                    vhsEnvelopeFilter,
                    vhsRealFftWorkspace!.RawEnvelope.AsSpan(0, input.Length),
                    reusableEnvelope,
                    vhsEnvelopeIppFilter,
                    vhsEnvelopeSosPlan)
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
            if (RfHighBoost.ApplyVhsComplexRfHighBoostIfPresent(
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
            && RfHighBoost.ApplyVhsRfHighBoostIfPresent(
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
            && RfHighBoost.ApplyRfHighBoostIfPresent(rfFilteredSpectrum, envelope, rfHighBoost, SampleRateHz))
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

        var analyticInput = new RfAnalyticInput(
            input.Length,
            analytic,
            vhsRfFilteredReal,
            vhsRealFftWorkspace,
            residentApprox,
            vhsApproxTimeDomainComponentsReady,
            vhsAnalyticComponentsReady,
            vhsWorkspaceComplexAnalyticReady);
        FmSamples fm = DemodulateFmSamples(
            in analyticInput,
            outputBuffers,
            diffDemodRepair,
            fmDemodulatorMode,
            produceApproxChroma && useApproxDirectFloat32DiffRepair,
            includeAnalyticOutput,
            includeDemodRawOutput);
        double[] demodRaw = fm.Raw;
        Complex[] analyticOutput = fm.Analytic;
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

        var videoInput = new PostFmVideoInput(
            input.Length,
            demodRaw,
            fm.RawFloat32,
            rfFilteredSpectrum,
            vhsRealFftWorkspace,
            residentApprox,
            approxFilterBank,
            outputBuffers,
            vhsRealSpectrumLength,
            useVhsRealFft,
            includeDemodRawOutput,
            projectRawDemod,
            compactPostFmVideo);
        PostFmVideoChannels channels = FilterPostFmVideo(
            in videoInput,
            videoFilter,
            videoLowPassFilter,
            videoLowPassOffset,
            nonlinearDeemphasis,
            subDeemphasis,
            betamaxFscNotchHz,
            referenceFilters);

        var result = new RfDemodulatedBlock(
            channels.Video,
            includeDemodRawOutput && channels.RawDemodMask is null ? demodRaw : [],
            analyticOutput,
            envelope,
            channels.VideoLowPass,
            rfHighPass,
            VideoBurst: channels.VideoBurst,
            VideoPilot: channels.VideoPilot,
            VhsWeakRfSignal: vhsWeakRfSignal)
        {
            VideoFloat32 = channels.VideoFloat32,
            VideoLowPassFloat32 = channels.VideoLowPassFloat32,
            ChromaFloat32 = currentIppChroma,
            LdVideoBurstFloat32 = channels.LdVideoBurstFloat32,
            LdRfHighPassFloat32 = rfHighPassFloat32,
            LdRawDemodNyquistMask = channels.RawDemodMask
        };

        // The final LPF/Burst/Pilot readers and result construction completed.
        // Only this invocation's fresh full-complex D can become EFM storage.
        if (efmScratchHandoff is not null
            && useOwnedEnvelopeShape
            && !useVhsRealFft
            && input.Length == LaserDiscEfmScratchHandoff.BlockLength
            && channels.DemodSpectrum is { Length: LaserDiscEfmScratchHandoff.BlockLength } demodSpectrum)
        {
            efmScratchHandoff.Publish(this, demodSpectrum);
        }

        return result;
    }
}
