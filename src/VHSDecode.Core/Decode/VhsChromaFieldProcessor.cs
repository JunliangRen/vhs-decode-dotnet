using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal static class VhsChromaFieldProcessor
{
    internal sealed record Preparation(
        double[]? MutableChromaField,
        ChromaCarrierEstimate? CarrierEstimate,
        double TrackedCarrierHz,
        double PhaseDriftRadians,
        bool IsNeutral);

    internal static VhsChromaFieldResult DecodeWithPhase(
        ReadOnlySpan<double> chroma,
        VhsChromaFieldOptions options,
        ChromaPhaseSequenceResult phase,
        bool? isFirstField,
        int fieldNumber,
        Func<double[], double[]>? finalFilter,
        int lineOffset,
        double? previousChromaAfcCarrierHz,
        double previousChromaAfcPhaseRadians,
        VhsChromaPhaseAnalysis? preparedAnalysis,
        double[]? ownedChromaInput = null,
        ushort[]? outputDestination = null)
    {
        Preparation preparation = Prepare(
            chroma,
            options,
            phase,
            previousChromaAfcCarrierHz,
            previousChromaAfcPhaseRadians,
            ownedChromaInput,
            outputDestination);
        return Complete(
            chroma,
            options,
            phase,
            isFirstField,
            fieldNumber,
            finalFilter,
            lineOffset,
            preparedAnalysis,
            preparation,
            ownedChromaInput,
            outputDestination);
    }

    internal static Preparation Prepare(
        ReadOnlySpan<double> chroma,
        VhsChromaFieldOptions options,
        ChromaPhaseSequenceResult phase,
        double? previousChromaAfcCarrierHz,
        double previousChromaAfcPhaseRadians,
        double[]? ownedChromaInput,
        ushort[]? outputDestination)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(phase);
        VhsChromaGeometry.ValidateLineShape(chroma.Length, options.OutputLineCount, options.OutputLineLength);
        VhsChromaGeometry.ValidateBurstRange(options.BurstStart, options.BurstEnd, options.OutputLineLength);
        if (outputDestination is not null && outputDestination.Length != chroma.Length)
        {
            throw new ArgumentException(
                "Output destination length must match chroma length.",
                nameof(outputDestination));
        }

        if (phase.BurstDetectedLine == -1)
        {
            return new Preparation(
                MutableChromaField: null,
                CarrierEstimate: null,
                TrackedCarrierHz: 0.0,
                PhaseDriftRadians: 0.0,
                IsNeutral: true);
        }

        double[]? mutableChromaField = VhsChromaFilters.ApplyConfiguredChromaPreFilter(
            chroma,
            options,
            previousChromaAfcCarrierHz);
        mutableChromaField ??= ownedChromaInput;
        ReadOnlySpan<double> chromaField = mutableChromaField is null
            ? chroma
            : mutableChromaField;
        ReadOnlySpan<double> carrierProbe = chromaField;
        if (options.ChromaAfcTrackCarrier && options.ChromaAfcMeasurementFilters is { } measurementFilters)
        {
            double[] filteredCarrierProbe = SosFilter.ApplyForwardBackwardFloat32(
                measurementFilters.HighPass,
                carrierProbe);
            SosFilter.ApplyForwardBackwardFloat32InPlace(
                measurementFilters.LowPass,
                filteredCarrierProbe);
            carrierProbe = filteredCarrierProbe;
        }

        ChromaCarrierEstimate? carrierEstimate = options.ChromaAfcTrackCarrier
            ? VhsChromaCarrier.EstimateChromaCarrier(
                carrierProbe,
                options.FscMHz * 4_000_000.0,
                options.ColorUnderCarrierHz,
                options.ChromaAfcLineFrequencyHz,
                options.ChromaAfcFineTuneStepHz)
            : null;
        double trackedCarrierHz = carrierEstimate?.CarrierHz
            ?? previousChromaAfcCarrierHz
            ?? options.ColorUnderCarrierHz;
        double phaseDriftRadians = carrierEstimate?.PhaseRadians
            ?? previousChromaAfcPhaseRadians;
        return new Preparation(
            mutableChromaField,
            carrierEstimate,
            trackedCarrierHz,
            phaseDriftRadians,
            IsNeutral: false);
    }

    internal static VhsChromaFieldResult Complete(
        ReadOnlySpan<double> chroma,
        VhsChromaFieldOptions options,
        ChromaPhaseSequenceResult phase,
        bool? isFirstField,
        int fieldNumber,
        Func<double[], double[]>? finalFilter,
        int lineOffset,
        VhsChromaPhaseAnalysis? preparedAnalysis,
        Preparation preparation,
        double[]? ownedChromaInput,
        ushort[]? outputDestination)
    {
        if (preparation.IsNeutral)
        {
            ushort[] neutral = outputDestination ?? new ushort[chroma.Length];
            neutral.AsSpan().Fill((ushort)VhsChromaOutput.S16AbsMax);
            return new VhsChromaFieldResult(
                neutral,
                phase.BurstDetectedLine,
                null,
                phase.NextChromaRotationIndex,
                phase);
        }

        double[]? mutableChromaField = preparation.MutableChromaField;
        ReadOnlySpan<double> chromaField = mutableChromaField is null
            ? chroma
            : mutableChromaField;
        double outputSampleRateMHz = options.FscMHz * 4.0;
        ChromaCarrierEstimate? carrierEstimate = preparation.CarrierEstimate;
        double trackedCarrierHz = preparation.TrackedCarrierHz;
        double phaseDriftRadians = preparation.PhaseDriftRadians;
        bool usePhaseCompensation = VhsChromaGeometry.IsNtsc(options.ColorSystem)
            && !options.DisablePhaseCorrection
            && isFirstField.HasValue;
        double[][]? heterodyne = null;
        if (!usePhaseCompensation)
        {
            heterodyne = preparedAnalysis is not null
                && preparedAnalysis.HeterodyneCarrierHz == trackedCarrierHz
                && preparedAnalysis.HeterodynePhaseRadians == phaseDriftRadians
                && preparedAnalysis.Heterodyne.Length == 4
                && preparedAnalysis.Heterodyne[0].Length == chromaField.Length
                    ? preparedAnalysis.Heterodyne
                    : VhsChromaCarrier.BuildHeterodyneTable(
                        chromaField.Length,
                        options.FscMHz,
                        trackedCarrierHz / 1_000_000.0,
                        outputSampleRateMHz,
                        phaseDriftRadians,
                        options.WorkerThreads);
        }

        double[]? burstDeemphasizedChroma = null;
        if (VhsChromaGeometry.IsNtsc(options.ColorSystem))
        {
            if (mutableChromaField is not null)
            {
                VhsChromaFilters.ApplyBurstDeemphasisInPlace(
                    mutableChromaField,
                    lineOffset,
                    options.OutputLineCount,
                    options.OutputLineLength,
                    options.BurstStart,
                    options.BurstEnd,
                    samplesAfterBurst:
                        options.UseCurrentChromaProcessing ? 4 : 5);
                burstDeemphasizedChroma = mutableChromaField;
            }
            else
            {
                burstDeemphasizedChroma = VhsChromaFilters.ApplyBurstDeemphasis(
                    chromaField,
                    lineOffset,
                    options.OutputLineCount,
                    options.OutputLineLength,
                    options.BurstStart,
                    options.BurstEnd,
                    samplesAfterBurst:
                        options.UseCurrentChromaProcessing ? 4 : 5);
            }

            chromaField = burstDeemphasizedChroma;
        }

        double[] upconverted;
        int? fieldPhaseId = null;
        if (usePhaseCompensation)
        {
            (fieldPhaseId, double targetPhase) = VhsChromaPhaseAnalyzer.NtscFieldPhaseTarget(
                isFirstField.GetValueOrDefault(),
                fieldNumber);
            if (options.UseCurrentChromaProcessing)
            {
                upconverted = burstDeemphasizedChroma!;
                VhsChromaUpconversion.UpconvertChromaPhaseCompensatedCurrentInPlace(
                    upconverted,
                    lineOffset,
                    options.OutputLineLength,
                    phase.PhaseSequence,
                    options.ColorUnderCarrierHz,
                    options.FscMHz * 1_000_000.0,
                    targetPhaseEvenDegrees: targetPhase,
                    targetPhaseOddDegrees: targetPhase);
            }
            else
            {
                upconverted = VhsChromaUpconversion.UpconvertChromaPhaseCompensated(
                    chromaField,
                    lineOffset,
                    options.OutputLineLength,
                    phase.PhaseSequence,
                    options.ColorUnderCarrierHz,
                    options.FscMHz,
                    targetPhaseEvenDegrees: targetPhase,
                    targetPhaseOddDegrees: targetPhase);
            }
        }
        else
        {
            if (finalFilter is null
                && ownedChromaInput is not null
                && mutableChromaField is not null
                && VhsChromaUpconversion.TryUpconvertChromaInPlace(
                    mutableChromaField,
                    lineOffset,
                    options.OutputLineLength,
                    phase.PhaseSequence,
                    heterodyne!,
                    options.UseCurrentChromaProcessing))
            {
                upconverted = mutableChromaField;
            }
            else
            {
                upconverted = VhsChromaUpconversion.UpconvertChromaCore(
                    chromaField,
                    lineOffset,
                    options.OutputLineLength,
                    phase.PhaseSequence,
                    heterodyne!,
                    options.UseCurrentChromaProcessing);
            }
        }

        if (finalFilter is not null)
        {
            upconverted = finalFilter(upconverted);
        }
        else if (options.SuperGaussianFinalFilter is not null)
        {
            upconverted =
                options.SuperGaussianFinalFilter.ApplyInPlace(
                    upconverted,
                    options.WorkerThreads);
        }
        else if (options.FinalSosFilter is not null)
        {
            SosFilter.ApplyForwardBackwardFloat32InPlace(options.FinalSosFilter, upconverted);
        }
        else if (options.FinalFilter is not null)
        {
            upconverted = IirFilter.ApplyForwardBackward(options.FinalFilter, upconverted);
        }

        if (options.ChromaDeemphasisFilter is not null)
        {
            upconverted = IirFilter.ApplyForward(options.ChromaDeemphasisFilter, upconverted);
        }

        bool retainFloat32 = finalFilter is null
            && options.ChromaDeemphasisFilter is null
            && (options.SuperGaussianFinalFilter is not null
                || options.FinalSosFilter is not null
                || options.FinalFilter is null);

        ushort[] gained;
        if (options.UseCurrentChromaProcessing)
        {
            double[] currentChroma = upconverted;
            if (!options.DisableComb)
            {
                bool isNtsc = VhsChromaGeometry.IsNtsc(options.ColorSystem);
                if (finalFilter is not null)
                {
                    // A custom filter may retain or share its returned array.
                    currentChroma = isNtsc
                        ? VhsChromaOutput.ApplyNtscComb(
                            currentChroma,
                            options.OutputLineLength,
                            retainFloat32)
                        : VhsChromaOutput.ApplyPalComb(
                            currentChroma,
                            options.OutputLineLength,
                            retainFloat32);
                }
                else if (isNtsc)
                {
                    VhsChromaOutput.ApplyNtscCombInPlace(
                        currentChroma,
                        options.OutputLineLength,
                        retainFloat32);
                }
                else
                {
                    VhsChromaOutput.ApplyPalCombInPlace(
                        currentChroma,
                        options.OutputLineLength,
                        retainFloat32);
                }
            }

            CurrentAutomaticChromaGainResult gain =
                VhsChromaGain.ApplyCurrentAutomaticChromaGainInPlace(
                    currentChroma,
                    options.BurstAbsRef,
                    phase.PhaseSequence,
                    phase.BurstDetectedLine,
                    options.SyncTipLength,
                    workerThreads: options.WorkerThreads,
                    lineOffset: lineOffset,
                    lineLength: options.OutputLineLength);
            if (options.CtiMix != 0.0)
            {
                ChromaTransientImprovement.ApplyInPlace(
                    currentChroma,
                    checked(lineOffset * options.OutputLineLength),
                    options.OutputLineLength,
                    gain.NoiseFloor,
                    options.CtiWidth,
                    options.CtiMix,
                    options.WorkerThreads);
            }

            if (outputDestination is null)
            {
                gained = VhsChromaOutput.ChromaToU16(currentChroma);
            }
            else
            {
                VhsChromaOutput.ChromaToU16(currentChroma, outputDestination);
                gained = outputDestination;
            }
        }
        else
        {
            if (options.DisableComb)
            {
                gained = outputDestination is null
                    ? VhsChromaGain.ApplyAutomaticChromaGainToU16(
                        upconverted,
                        options.BurstAbsRef,
                        options.BurstStart,
                        options.BurstEnd,
                        options.OutputLineLength,
                        options.OutputLineCount,
                        phase.BurstDetectedLine,
                        useFloat32Rms: retainFloat32)
                    : VhsChromaGain.ApplyAutomaticChromaGainToU16(
                        upconverted,
                        options.BurstAbsRef,
                        options.BurstStart,
                        options.BurstEnd,
                        options.OutputLineLength,
                        options.OutputLineCount,
                        phase.BurstDetectedLine,
                        useFloat32Rms: retainFloat32,
                        output: outputDestination);
            }
            else
            {
                gained = outputDestination is null
                    ? VhsChromaGain.ApplyAutomaticChromaGainWithCombToU16(
                        upconverted,
                        options.BurstAbsRef,
                        options.BurstStart,
                        options.BurstEnd,
                        options.OutputLineLength,
                        options.OutputLineCount,
                        phase.BurstDetectedLine,
                        VhsChromaGeometry.IsNtsc(options.ColorSystem) ? 1 : 2,
                        retainFloat32,
                        useFloat32Rms: retainFloat32)
                    : VhsChromaGain.ApplyAutomaticChromaGainWithCombToU16(
                        upconverted,
                        options.BurstAbsRef,
                        options.BurstStart,
                        options.BurstEnd,
                        options.OutputLineLength,
                        options.OutputLineCount,
                        phase.BurstDetectedLine,
                        VhsChromaGeometry.IsNtsc(options.ColorSystem) ? 1 : 2,
                        retainFloat32,
                        useFloat32Rms: retainFloat32,
                        output: outputDestination);
            }
        }

        return new VhsChromaFieldResult(
            gained,
            phase.BurstDetectedLine,
            fieldPhaseId,
            phase.NextChromaRotationIndex,
            phase)
        {
            CarrierEstimate = carrierEstimate
        };
    }
}
