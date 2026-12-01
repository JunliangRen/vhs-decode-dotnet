using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal static class VhsChromaPhaseAnalyzer
{
    internal static ChromaPhaseSequenceResult AnalyzeFieldPhase(
        ReadOnlySpan<double> chroma,
        VhsChromaFieldOptions options,
        IReadOnlyList<double> lineLocations,
        int inputLineLength,
        int? chromaRotationIndex = null,
        int previousBurstDetectedLine = 0,
        Func<double[], double[]>? burstFilter = null,
        int lineOffset = 0,
        double? previousChromaAfcCarrierHz = null,
        double previousChromaAfcPhaseRadians = 0.0)
        => AnalyzeFieldPhaseWithWorkspace(
            chroma.ToArray(),
            options,
            lineLocations,
            inputLineLength,
            chromaRotationIndex,
            previousBurstDetectedLine,
            burstFilter,
            lineOffset,
            previousChromaAfcCarrierHz,
            previousChromaAfcPhaseRadians).Phase;

    internal static VhsChromaPhaseAnalysis AnalyzeFieldPhaseWithWorkspace(
        double[] chromaField,
        VhsChromaFieldOptions options,
        IReadOnlyList<double> lineLocations,
        int inputLineLength,
        int? chromaRotationIndex = null,
        int previousBurstDetectedLine = 0,
        Func<double[], double[]>? burstFilter = null,
        int lineOffset = 0,
        double? previousChromaAfcCarrierHz = null,
        double previousChromaAfcPhaseRadians = 0.0,
        VhsChromaCarrierTableCache? carrierTableCache = null,
        bool useFloat32Samples = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(chromaField);
        VhsChromaGeometry.ValidateLineShape(chromaField.Length, options.OutputLineCount, options.OutputLineLength);
        VhsChromaGeometry.ValidateBurstRange(options.BurstStart, options.BurstEnd, options.OutputLineLength);

        double outputSampleRateMHz = options.FscMHz * 4.0;
        double phaseCarrierHz = options.ChromaAfcTrackCarrier
            ? previousChromaAfcCarrierHz ?? options.ColorUnderCarrierHz
            : options.ColorUnderCarrierHz;
        double phaseDriftRadians = options.ChromaAfcTrackCarrier
            ? previousChromaAfcPhaseRadians
            : 0.0;
        Func<double[], double[]>? effectiveBurstFilter = burstFilter;
        if (effectiveBurstFilter is null && options.FinalSosFilter is not null)
        {
            effectiveBurstFilter = useFloat32Samples
                ? values =>
                {
                    SosFilter.ApplyForwardBackwardFloat32InPlace(options.FinalSosFilter, values);
                    return values;
                }
            : values =>
            {
                SosFilter.ApplyForwardBackwardTo(
                    options.FinalSosFilter,
                    values,
                    values);
                return values;
            };
        }
        else if (effectiveBurstFilter is null && options.FinalFilter is not null)
        {
            effectiveBurstFilter = values => IirFilter.ApplyForwardBackward(options.FinalFilter, values);
        }

        double[][] heterodyne = carrierTableCache?.GetHeterodyne(
                chromaField.Length,
                options.FscMHz,
                phaseCarrierHz / 1_000_000.0,
                outputSampleRateMHz,
                phaseDriftRadians,
                options.WorkerThreads)
            ?? VhsChromaCarrier.BuildHeterodyneTable(
                chromaField.Length,
                options.FscMHz,
                phaseCarrierHz / 1_000_000.0,
                outputSampleRateMHz,
                phaseDriftRadians,
                options.WorkerThreads);
        (double[] burstSin, double[] burstCos) = carrierTableCache?.GetCarrierTables(
                chromaField.Length,
                options.FscMHz,
                outputSampleRateMHz,
                options.WorkerThreads,
                options.UseCurrentChromaProcessing)
            ?? VhsChromaCarrier.BuildCarrierTables(
                chromaField.Length,
                options.FscMHz,
                outputSampleRateMHz,
                options.WorkerThreads,
                options.UseCurrentChromaProcessing);
        ChromaPhaseSequenceResult result = VhsChromaPhaseSequenceBuilder.GetPhaseRotationSequenceCore(
            options.ChromaRotation,
            chromaRotationIndex,
            lineLocations,
            lineOffset,
            options.OutputLineCount,
            inputLineLength,
            (lineNumber, phaseRotation, lineScale) =>
            {
                ChromaBurstDemodulationValue burst = options.UseCurrentChromaProcessing
                    ? VhsChromaBurstAnalyzer.ProbeUpconvertedBurstCurrentCore(
                        chromaField,
                        heterodyne,
                        phaseRotation,
                        options.BurstStart,
                        options.BurstEnd,
                        burstSin,
                        burstCos,
                        lineNumber,
                        lineOffset,
                        options.OutputLineLength,
                        options.FscMHz * 1_000_000.0,
                        effectiveBurstFilter,
                        useFloat32Samples,
                        options.ChromaBurstFitMaximumIterations,
                        burstFilter is null ? carrierTableCache : null)
                    : VhsChromaBurstAnalyzer.ProbeUpconvertedBurstValue(
                        chromaField,
                        heterodyne,
                        phaseRotation,
                        options.BurstStart,
                        options.BurstEnd,
                        burstSin,
                        burstCos,
                        lineScale,
                        lineNumber,
                        lineOffset,
                        options.OutputLineLength,
                        effectiveBurstFilter,
                        useFloat32Samples);
                return VhsChromaPhaseSequenceBuilder.CreateChromaPhaseLine(
                    lineNumber,
                    phaseRotation,
                    in burst);
            },
            options.DetectChromaTrackPhase,
            rotationCheckStartLine: Math.Max(lineOffset, lineOffset + options.OutputLineCount - VhsChromaPhaseSequenceBuilder.BurstCheckSkipLines),
            options.EnableColorKiller,
            previousBurstDetectedLine,
            options.ColorSystem,
            options.UseCurrentChromaProcessing ? options.WorkerThreads : 1,
            fitPalHeadSwitch: options.UseCurrentChromaProcessing);
        return new VhsChromaPhaseAnalysis(
            result,
            heterodyne,
            phaseCarrierHz,
            phaseDriftRadians);
    }

    internal static double[] RefineLineLocationsFromBurst(
        IReadOnlyList<double> lineLocations,
        int outputLineLength,
        double fscRatio,
        ChromaPhaseSequenceResult phase,
        string colorSystem,
        bool useCurrentFrequencyDrift = false,
        double fscHz = 0.0)
    {
        ArgumentNullException.ThrowIfNull(lineLocations);
        ArgumentNullException.ThrowIfNull(phase);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputLineLength);
        if (!double.IsFinite(fscRatio) || fscRatio <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(fscRatio));
        }
        if (useCurrentFrequencyDrift
            && (!double.IsFinite(fscHz) || fscHz <= 0.0))
        {
            throw new ArgumentOutOfRangeException(nameof(fscHz));
        }

        var output = new double[lineLocations.Count];
        for (int i = 0; i < output.Length; i++)
        {
            output[i] = lineLocations[i];
        }

        if (phase.BurstDetectedLine == -1)
        {
            return output;
        }

        bool isNtsc = VhsChromaGeometry.IsNtsc(colorSystem);
        int burstTbcStart = Math.Max(9, phase.BurstDetectedLine);
        double inverseOutputLineLength = 1.0 / outputLineLength;
        double inverseFsc = useCurrentFrequencyDrift
            ? 1.0 / fscHz
            : 0.0;
        double phaseToSamplesFactor = useCurrentFrequencyDrift
            ? fscRatio / 360.0
            : 0.0;
        for (int phaseIndex = burstTbcStart; phaseIndex < phase.PhaseSequence.Length; phaseIndex++)
        {
            ChromaPhaseLine phaseLine = phase.PhaseSequence[phaseIndex];
            int lineNumber = phaseLine.LineNumber;
            if (lineNumber < 0 || lineNumber + 1 >= output.Length)
            {
                continue;
            }

            double targetPhase = isNtsc
                ? phase.BurstPhaseAverageDegrees
                : (lineNumber & 1) == 1
                    ? phase.OddBurstPhaseAverageDegrees
                    : phase.EvenBurstPhaseAverageDegrees;
            double phaseOffset = useCurrentFrequencyDrift && isNtsc
                ? 0.0
                : phaseLine.BurstPhaseOffsetDegrees;
            double phaseDelta = VhsChromaGeometry.PositiveDegrees(
                targetPhase - phaseLine.BurstPhaseDegrees + phaseOffset + 180.0) - 180.0;
            double lineLength = output[lineNumber + 1] - output[lineNumber];
            if (useCurrentFrequencyDrift)
            {
                double scale = lineLength * inverseOutputLineLength;
                double lineAdjustment =
                    phaseDelta * phaseToSamplesFactor;
                double frequencyOffset =
                    phaseLine.BurstFrequencyHz - fscHz;
                double burstCenterDistance =
                    Math.Truncate(phaseLine.BurstCenter) - output[lineNumber];
                double accumulatedDriftSamples =
                    (frequencyOffset * burstCenterDistance) * inverseFsc;
                double correctedAdjustment =
                    lineAdjustment - accumulatedDriftSamples;
                output[lineNumber] += correctedAdjustment * scale;
            }
            else
            {
                double scale = lineLength / outputLineLength;
                output[lineNumber] +=
                    (phaseDelta / 360.0) * fscRatio * scale;
            }
        }

        return output;
    }

    internal static double CurrentNtscChromaGroupDelayShiftSamples(
        VhsChromaFieldOptions options,
        double inputSampleRateHz,
        bool isFirstField,
        int fieldNumber)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.DisablePhaseCorrection || !VhsChromaGeometry.IsNtsc(options.ColorSystem))
        {
            return 0.0;
        }

        (_, double targetPhaseDegrees) = NtscFieldPhaseTarget(isFirstField, fieldNumber);
        // The pinned upstream expression tests phase-value truthiness. Both mapped
        // phases are non-zero, so every NTSC color-frame state uses the positive shift.
        int shiftDirection = targetPhaseDegrees != 0.0 ? 1 : -1;
        double delaySeconds = 1.0 / (2.0 * Math.PI * options.ColorUnderCarrierHz);
        return (delaySeconds * inputSampleRateHz) * shiftDirection;
    }

    internal static (int FieldPhaseId, double TargetPhaseDegrees) NtscFieldPhaseTarget(bool isFirstField, int fieldNumber)
    {
        bool secondColorFrame = ((fieldNumber / 2) & 1) == 1;
        return (isFirstField, secondColorFrame) switch
        {
            (true, false) => (1, -33.0),
            (false, true) => (2, 147.0),
            (true, true) => (3, 147.0),
            (false, false) => (4, -33.0)
        };
    }
}
