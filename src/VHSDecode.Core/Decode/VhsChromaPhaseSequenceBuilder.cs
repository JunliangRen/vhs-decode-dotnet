using System.Runtime.ExceptionServices;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal static class VhsChromaPhaseSequenceBuilder
{
    internal delegate ChromaPhaseLine ChromaPhaseLineProbe(
        int lineNumber,
        int phaseRotation,
        double lineScale);

    private const double BurstMagnitudeThreshold = 2.5e4;
    internal const int BurstCheckSkipLines = 16;
    private const int MaximumBurstProbeWorkers =
        VhsChromaCarrierTableCache.BurstProbeBufferCapacity;
    private const double TrackChangeThresholdDegrees = 90.0;

    internal static ChromaPhaseSequenceResult GetPhaseRotationSequence(
        IReadOnlyList<int>? chromaRotation,
        int? chromaRotationIndex,
        IReadOnlyList<double> lineLocations,
        int lineOffset,
        int linesOut,
        int inputLineLength,
        ChromaBurstProbe burstProbe,
        bool detectChromaTrackPhase,
        int rotationCheckStartLine,
        bool enableColorKiller,
        int prevBurstDetectedLine,
        string colorSystem)
        => GetPhaseRotationSequence(
            chromaRotation,
            chromaRotationIndex,
            lineLocations,
            lineOffset,
            linesOut,
            inputLineLength,
            burstProbe,
            detectChromaTrackPhase,
            rotationCheckStartLine,
            enableColorKiller,
            prevBurstDetectedLine,
            colorSystem,
            workerThreads: 1);

    internal static ChromaPhaseSequenceResult GetPhaseRotationSequence(
        IReadOnlyList<int>? chromaRotation,
        int? chromaRotationIndex,
        IReadOnlyList<double> lineLocations,
        int lineOffset,
        int linesOut,
        int inputLineLength,
        ChromaBurstProbe burstProbe,
        bool detectChromaTrackPhase,
        int rotationCheckStartLine,
        bool enableColorKiller,
        int prevBurstDetectedLine,
        string colorSystem,
        int workerThreads,
        bool fitPalHeadSwitch = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lineOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(linesOut);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inputLineLength);
        ArgumentNullException.ThrowIfNull(burstProbe);

        return GetPhaseRotationSequenceCore(
            chromaRotation,
            chromaRotationIndex,
            lineLocations,
            lineOffset,
            linesOut,
            inputLineLength,
            (lineNumber, phaseRotation, lineScale) => ProbePhaseLine(
                lineNumber,
                phaseRotation,
                lineScale,
                burstProbe),
            detectChromaTrackPhase,
            rotationCheckStartLine,
            enableColorKiller,
            prevBurstDetectedLine,
            colorSystem,
            workerThreads,
            fitPalHeadSwitch);
    }

    internal static ChromaPhaseSequenceResult GetPhaseRotationSequenceCore(
        IReadOnlyList<int>? chromaRotation,
        int? chromaRotationIndex,
        IReadOnlyList<double> lineLocations,
        int lineOffset,
        int linesOut,
        int inputLineLength,
        ChromaPhaseLineProbe phaseLineProbe,
        bool detectChromaTrackPhase,
        int rotationCheckStartLine,
        bool enableColorKiller,
        int prevBurstDetectedLine,
        string colorSystem,
        int workerThreads,
        bool fitPalHeadSwitch = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lineOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(linesOut);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inputLineLength);
        ArgumentNullException.ThrowIfNull(phaseLineProbe);

        int end = checked(linesOut + lineOffset);
        if (lineLocations.Count <= end)
        {
            throw new ArgumentException("Line locations must include one entry past the last chroma output line.", nameof(lineLocations));
        }

        (int nextRotationIndex, ChromaPhaseLine[] phaseSequence) = BuildPhaseSequence(
            chromaRotation,
            chromaRotationIndex,
            lineLocations,
            lineOffset,
            inputLineLength,
            end,
            phaseLineProbe,
            detectChromaTrackPhase,
            rotationCheckStartLine,
            colorSystem,
            workerThreads,
            fitPalHeadSwitch);

        if (ShouldFlipTrackPhase(chromaRotation, phaseSequence, end, colorSystem))
        {
            (nextRotationIndex, phaseSequence) = BuildPhaseSequence(
                chromaRotation,
                nextRotationIndex,
                lineLocations,
                lineOffset,
                inputLineLength,
                end,
                phaseLineProbe,
                detectChromaTrackPhase,
                rotationCheckStartLine,
                colorSystem,
                workerThreads,
                fitPalHeadSwitch);
        }

        return SummarizePhaseSequence(
            nextRotationIndex,
            phaseSequence,
            end,
            enableColorKiller,
            prevBurstDetectedLine);
    }

    private static (int NextRotationIndex, ChromaPhaseLine[] PhaseSequence) BuildPhaseSequence(
        IReadOnlyList<int>? chromaRotation,
        int? chromaRotationStartingIndex,
        IReadOnlyList<double> lineLocations,
        int lineOffset,
        int inputLineLength,
        int lastLine,
        ChromaPhaseLineProbe phaseLineProbe,
        bool detectChromaTrackPhase,
        int rotationCheckStartLine,
        string colorSystem,
        int workerThreads,
        bool fitPalHeadSwitch)
    {
        bool hasRotation = chromaRotation is { Count: > 0 };
        bool doPhaseRotationCheck = detectChromaTrackPhase && hasRotation;
        fitPalHeadSwitch = fitPalHeadSwitch && doPhaseRotationCheck
            && chromaRotation is { Count: 2 }
            && string.Equals(colorSystem, "PAL", StringComparison.Ordinal);
        doPhaseRotationCheck &= !fitPalHeadSwitch;
        int startingIndex = chromaRotationStartingIndex ?? 0;
        int chromaRotationIndex;
        int trackRotation;
        if (hasRotation)
        {
            if (startingIndex < 0 || startingIndex >= chromaRotation!.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(chromaRotationStartingIndex));
            }

            chromaRotationIndex = startingIndex;
            trackRotation = chromaRotation[chromaRotationIndex];
        }
        else
        {
            chromaRotationIndex = 0;
            trackRotation = startingIndex;
        }

        var phaseSequence = new ChromaPhaseLine[Math.Max(0, lastLine - lineOffset)];
        int parallelPrefixLength = FillPhasePrefixParallel(
            lineLocations,
            lineOffset,
            inputLineLength,
            lastLine,
            phaseLineProbe,
            doPhaseRotationCheck ? rotationCheckStartLine : lastLine,
            trackRotation,
            workerThreads,
            phaseSequence);
        int currentPhase = 0;
        ChromaPhaseLine? nextLine = null;
        for (int lineNumber = lineOffset; lineNumber < lastLine; lineNumber++)
        {
            ChromaPhaseLine currentLine;
            int prefixIndex = lineNumber - lineOffset;
            if (prefixIndex < parallelPrefixLength)
            {
                currentLine = phaseSequence[prefixIndex];
                currentPhase = currentLine.PhaseRotation;
            }
            else if (nextLine is not null)
            {
                currentPhase = nextLine.PhaseRotation;
                currentLine = nextLine;
                nextLine = null;
            }
            else
            {
                currentPhase = VhsChromaGeometry.PositiveModulo(currentPhase + trackRotation, 4);
                currentLine = phaseLineProbe(
                    lineNumber,
                    currentPhase,
                    ComputeLineScale(lineLocations, lineNumber, inputLineLength, lastLine));
            }

            if (doPhaseRotationCheck
                && lineNumber >= rotationCheckStartLine
                && lineNumber < lastLine - 1)
            {
                int nextPhase = VhsChromaGeometry.PositiveModulo(currentPhase + trackRotation, 4);
                ChromaPhaseLine probedNextLine = phaseLineProbe(
                    lineNumber + 1,
                    nextPhase,
                    ComputeLineScale(lineLocations, lineNumber + 1, inputLineLength, lastLine));
                double comparisonBurst = VhsChromaGeometry.IsNtsc(colorSystem)
                    ? currentLine.BurstPhaseDegrees
                    : prefixIndex == 0
                        ? currentLine.BurstPhaseDegrees
                        : phaseSequence[prefixIndex - 1].BurstPhaseDegrees;
                double phaseDeltaQuadrant = Math.Abs(SignedPhaseDeltaDegrees(probedNextLine.BurstPhaseDegrees, comparisonBurst));
                if (phaseDeltaQuadrant > TrackChangeThresholdDegrees)
                {
                    chromaRotationIndex = VhsChromaGeometry.PositiveModulo(chromaRotationIndex + 1, 2);
                    trackRotation = chromaRotation![chromaRotationIndex];
                }
                else
                {
                    nextLine = probedNextLine;
                }
            }

            phaseSequence[prefixIndex] = currentLine;
        }

        if (fitPalHeadSwitch)
        {
            chromaRotationIndex = FitPalHeadSwitch(
                phaseSequence,
                chromaRotation!,
                chromaRotationIndex,
                rotationCheckStartLine,
                lineLocations,
                inputLineLength,
                lastLine,
                phaseLineProbe);
        }

        if (hasRotation && chromaRotationIndex == startingIndex)
        {
            chromaRotationIndex = VhsChromaGeometry.PositiveModulo(chromaRotationIndex + 1, 2);
        }

        return (chromaRotationIndex, phaseSequence);
    }

    private static int FitPalHeadSwitch(
        ChromaPhaseLine[] phaseSequence,
        IReadOnlyList<int> chromaRotation,
        int rotationIndex,
        int rotationCheckStartLine,
        IReadOnlyList<double> lineLocations,
        int inputLineLength,
        int lastLine,
        ChromaPhaseLineProbe probe)
    {
        const int referenceLines = 24;
        const double switchMargin = 0.5;
        const double degreesToRadians = Math.PI / 180.0;
        const double phaseStep = Math.PI / 2.0;
        if (phaseSequence.Length == 0)
        {
            return rotationIndex;
        }

        int regionStart = Math.Max(0, rotationCheckStartLine - phaseSequence[0].LineNumber);
        int regionLength = phaseSequence.Length - regionStart;
        if (regionLength < 2 || regionStart < referenceLines)
        {
            return rotationIndex;
        }

        ReadOnlySpan<ChromaPhaseLine> reference = phaseSequence.AsSpan(regionStart - referenceLines, referenceLines);
        Span<double> magnitudes = stackalloc double[referenceLines];
        for (int index = 0; index < reference.Length; index++)
        {
            magnitudes[index] = reference[index].BurstMagnitude;
        }

        double magnitudeReference = NumpyReduction.MedianFloat64(magnitudes);
        if (magnitudeReference <= 0.0)
        {
            return rotationIndex;
        }

        // The PAL V switch gives the even and odd lines separate burst phase trends.
        (double evenSlope, double evenIntercept) = FitPalBurstTrend(reference, parity: 0);
        (double oddSlope, double oddIntercept) = FitPalBurstTrend(reference, parity: 1);
        var weights = new double[regionLength];
        var residuals = new double[regionLength];
        var candidates = new double[regionLength * 4];
        var currentScore = new double[regionLength + 1];
        var phases = new int[regionLength];
        for (int index = 0; index < regionLength; index++)
        {
            ChromaPhaseLine line = phaseSequence[regionStart + index];
            double expected = (line.LineNumber & 1) == 0
                ? (evenSlope * line.LineNumber) + evenIntercept
                : (oddSlope * line.LineNumber) + oddIntercept;
            double weight = Math.Clamp(line.BurstMagnitude / magnitudeReference, 0.0, 1.5);
            weights[index] = weight < 0.3 ? 0.0 : weight;
            double unrotated = (line.BurstPhaseDegrees * degreesToRadians) + (line.PhaseRotation * phaseStep);
            residuals[index] = unrotated - expected;
            for (int phase = 0; phase < 4; phase++)
            {
                candidates[(index * 4) + phase] = Math.Cos(unrotated - (phase * phaseStep) - expected) * weights[index];
            }

            phases[index] = line.PhaseRotation;
            currentScore[index + 1] = currentScore[index] + candidates[(index * 4) + line.PhaseRotation];
        }

        int nextRotationIndex = (rotationIndex + 1) % 2;
        int nextTrackRotation = chromaRotation[nextRotationIndex];
        double bestScore = currentScore[^1] + switchMargin;
        int switchLine = -1;
        int startingPhase = 0;
        for (int candidate = 0; candidate < regionLength; candidate++)
        {
            for (int phase = 0; phase < 4; phase++)
            {
                double score = 0.0;
                for (int index = candidate; index < regionLength; index++)
                {
                    int nextPhase = VhsChromaGeometry.PositiveModulo(phase + (nextTrackRotation * (index - candidate)), 4);
                    score += candidates[(index * 4) + nextPhase];
                }

                score += currentScore[candidate];
                if (score > bestScore)
                {
                    bestScore = score;
                    switchLine = candidate;
                    startingPhase = phase;
                }
            }
        }

        if (switchLine < 0)
        {
            return rotationIndex;
        }

        for (int index = switchLine; index < regionLength; index++)
        {
            phases[index] = VhsChromaGeometry.PositiveModulo(startingPhase + (nextTrackRotation * (index - switchLine)), 4);
        }

        // A mid-line head switch can leave a strong burst that follows neither track.
        int firstReprobe = Math.Max(0, switchLine - 2);
        double correctionSin = 0.0;
        double correctionCos = 0.0;
        int correctionCount = 0;
        for (int index = firstReprobe; index < regionLength; index++)
        {
            double weight = weights[index];
            if (weight < 0.5)
            {
                continue;
            }

            double residual = residuals[index];
            if (Math.Abs(WrapPhaseRadians(residual - (phases[index] * phaseStep))) > 67.5 * degreesToRadians)
            {
                double minimumError = 45.0 * degreesToRadians;
                for (int phase = 0; phase < 4; phase++)
                {
                    double error = Math.Abs(WrapPhaseRadians(residual - (phase * phaseStep)));
                    if (error < minimumError)
                    {
                        minimumError = error;
                        phases[index] = phase;
                    }
                }
            }

            if (index >= switchLine)
            {
                (double sin, double cos) = Math.SinCos(residual - (phases[index] * phaseStep));
                correctionSin += weight * sin;
                correctionCos += weight * cos;
                correctionCount++;
            }
        }

        double correction = correctionCount >= 2 ? Math.Atan2(correctionSin, correctionCos) : 0.0;
        if (Math.Abs(correction) < 3.0 * degreesToRadians)
        {
            correction = 0.0;
        }

        for (int index = firstReprobe; index < regionLength; index++)
        {
            int absoluteIndex = regionStart + index;
            ChromaPhaseLine line = phaseSequence[absoluteIndex];
            if (index < switchLine && phases[index] == line.PhaseRotation)
            {
                continue;
            }

            phaseSequence[absoluteIndex] = probe(
                line.LineNumber,
                phases[index],
                ComputeLineScale(lineLocations, line.LineNumber, inputLineLength, lastLine)) with
            {
                PhaseCorrectionRadians = index >= switchLine ? correction : 0.0
            };
        }

        return nextRotationIndex;
    }

    private static (double Slope, double Intercept) FitPalBurstTrend(
        ReadOnlySpan<ChromaPhaseLine> reference,
        int parity)
    {
        // Both parities have twelve consecutive samples in the reference region.
        int first = (reference[0].LineNumber & 1) == parity ? 0 : 1;
        double meanLine = (reference[first].LineNumber + reference[reference.Length - 2 + first].LineNumber) / 2.0;
        double phase = 0.0;
        double phaseSum = 0.0;
        double sumCross = 0.0;
        double sumLineSquares = 0.0;
        double previousPhase = 0.0;
        for (int index = first; index < reference.Length; index += 2)
        {
            ChromaPhaseLine line = reference[index];
            double currentPhase = line.BurstPhaseDegrees * (Math.PI / 180.0);
            if (index == first)
            {
                phase = currentPhase;
            }
            else
            {
                double delta = currentPhase - previousPhase;
                double wrapped = WrapPhaseRadians(delta);
                phase += wrapped == -Math.PI && delta > 0.0 ? Math.PI : wrapped;
            }

            previousPhase = currentPhase;
            double centeredLine = line.LineNumber - meanLine;
            sumCross += centeredLine * phase;
            sumLineSquares += centeredLine * centeredLine;
            phaseSum += phase;
        }

        double slope = sumCross / sumLineSquares;
        return (slope, (phaseSum / (reference.Length / 2)) - (slope * meanLine));
    }

    private static double WrapPhaseRadians(double phase)
        => phase - (Math.Tau * Math.Floor((phase + Math.PI) / Math.Tau));

    private static int FillPhasePrefixParallel(
        IReadOnlyList<double> lineLocations,
        int lineOffset,
        int inputLineLength,
        int lastLine,
        ChromaPhaseLineProbe phaseLineProbe,
        int prefixEnd,
        int trackRotation,
        int workerThreads,
        ChromaPhaseLine[] destination)
    {
        int prefixLength = Math.Clamp(prefixEnd, lineOffset, lastLine) - lineOffset;
        int workerCount = Math.Min(
            Math.Min(workerThreads, prefixLength),
            MaximumBurstProbeWorkers);
        if (workerCount <= 1 || prefixLength < workerCount * 2)
        {
            return 0;
        }

        ExceptionDispatchInfo?[]? failures = null;
        Parallel.For(
            0,
            workerCount,
            new ParallelOptions { MaxDegreeOfParallelism = workerCount },
            workerIndex =>
            {
                int start = (prefixLength * workerIndex) / workerCount;
                int end = (prefixLength * (workerIndex + 1)) / workerCount;
                for (int prefixIndex = start; prefixIndex < end; prefixIndex++)
                {
                    try
                    {
                        int lineNumber = lineOffset + prefixIndex;
                        int phaseRotation = VhsChromaGeometry.PositiveModulo(
                            trackRotation * (prefixIndex + 1),
                            4);
                        destination[prefixIndex] = phaseLineProbe(
                            lineNumber,
                            phaseRotation,
                            ComputeLineScale(
                                lineLocations,
                                lineNumber,
                                inputLineLength,
                                lastLine));
                    }
                    catch (Exception exception)
                    {
                        ExceptionDispatchInfo?[] failureBuffer = Volatile.Read(ref failures)
                            ?? Interlocked.CompareExchange(
                                ref failures,
                                new ExceptionDispatchInfo?[prefixLength],
                                null)
                            ?? failures;
                        failureBuffer[prefixIndex] = ExceptionDispatchInfo.Capture(exception);
                    }
                }
            });

        if (failures is not null)
        {
            for (int prefixIndex = 0; prefixIndex < failures.Length; prefixIndex++)
            {
                failures[prefixIndex]?.Throw();
            }
        }

        return prefixLength;
    }

    private static ChromaPhaseLine ProbePhaseLine(
        int lineNumber,
        int currentPhase,
        double lineScale,
        ChromaBurstProbe burstProbe)
    {
        ChromaBurstDemodulationResult burst = burstProbe(lineNumber, currentPhase, lineScale);
        return new ChromaPhaseLine(
            lineNumber,
            currentPhase,
            burst.PhaseDegrees,
            burst.PhaseOffsetDegrees,
            burst.Magnitude,
            burst.I,
            burst.Q)
        {
            BurstStart = burst.Start,
            BurstEnd = burst.End,
            BurstCenter = burst.Center,
            BurstAmplitude = burst.Amplitude,
            BurstDc = burst.Dc,
            BurstFrequencyHz = burst.FrequencyHz
        };
    }

    internal static ChromaPhaseLine CreateChromaPhaseLine(
        int lineNumber,
        int currentPhase,
        in ChromaBurstDemodulationValue burst)
    {
        return new ChromaPhaseLine(
            lineNumber,
            currentPhase,
            burst.PhaseDegrees,
            burst.PhaseOffsetDegrees,
            burst.Magnitude,
            burst.I,
            burst.Q)
        {
            BurstStart = burst.Start,
            BurstEnd = burst.End,
            BurstCenter = burst.Center,
            BurstAmplitude = burst.Amplitude,
            BurstDc = burst.Dc,
            BurstFrequencyHz = burst.FrequencyHz
        };
    }

    private static double ComputeLineScale(
        IReadOnlyList<double> lineLocations,
        int lineNumber,
        int inputLineLength,
        int lastLine)
    {
        return lineNumber < lastLine - 1
            ? (lineLocations[lineNumber + 1] - lineLocations[lineNumber]) / inputLineLength
            : 1.0;
    }

    private static bool ShouldFlipTrackPhase(
        IReadOnlyList<int>? chromaRotation,
        IReadOnlyList<ChromaPhaseLine> phaseSequence,
        int end,
        string colorSystem)
    {
        if (chromaRotation is not { Count: > 0 })
        {
            return false;
        }

        int delta0 = 0;
        int delta90 = 0;
        int delta180 = 0;
        int delta270 = 0;
        int burstCheckEnd = end - BurstCheckSkipLines;
        for (int i = 1; i < phaseSequence.Count; i++)
        {
            ChromaPhaseLine previous = phaseSequence[i - 1];
            ChromaPhaseLine current = phaseSequence[i];
            if (current.LineNumber <= BurstCheckSkipLines || current.LineNumber >= burstCheckEnd)
            {
                continue;
            }

            double delta = VhsChromaGeometry.PositiveDegrees(current.BurstPhaseDegrees - previous.BurstPhaseDegrees);
            int bucket = (int)Math.Floor((delta + 45.0) / 90.0) % 4;
            if (bucket == 0)
            {
                delta0++;
            }
            else if (bucket == 1)
            {
                delta90++;
            }
            else if (bucket == 2)
            {
                delta180++;
            }
            else
            {
                delta270++;
            }
        }

        if (VhsChromaGeometry.IsNtsc(colorSystem))
        {
            return delta0 < delta180;
        }

        int alternating = delta90 + delta270;
        int repeatedOrInverted = delta0 + delta180;
        return alternating < repeatedOrInverted;
    }

    private static ChromaPhaseSequenceResult SummarizePhaseSequence(
        int nextRotationIndex,
        ChromaPhaseLine[] phaseSequence,
        int end,
        bool enableColorKiller,
        int prevBurstDetectedLine)
    {
        int burstCheckEnd = end - BurstCheckSkipLines;
        int burstDetectedLine = 0;
        double evenI = 0.0;
        double evenQ = 0.0;
        double oddI = 0.0;
        double oddQ = 0.0;
        int averageCount = 0;
        double burstMagnitudeAverage = 0.0;

        foreach (ChromaPhaseLine phaseLine in phaseSequence)
        {
            if (phaseLine.LineNumber <= BurstCheckSkipLines || phaseLine.LineNumber >= burstCheckEnd)
            {
                continue;
            }

            if (phaseLine.BurstMagnitude == 0.0)
            {
                continue;
            }

            double normalizedI = phaseLine.I / phaseLine.BurstMagnitude;
            double normalizedQ = phaseLine.Q / phaseLine.BurstMagnitude;
            averageCount++;
            burstMagnitudeAverage += phaseLine.BurstMagnitude;
            if (enableColorKiller
                && prevBurstDetectedLine == -1
                && burstDetectedLine == 0
                && phaseLine.BurstMagnitude > BurstMagnitudeThreshold)
            {
                burstDetectedLine = phaseLine.LineNumber;
            }

            if ((phaseLine.LineNumber & 1) == 1)
            {
                oddI += normalizedI;
                oddQ += normalizedQ;
            }
            else
            {
                evenI += normalizedI;
                evenQ += normalizedQ;
            }
        }

        if (averageCount == 0)
        {
            throw new InvalidOperationException("No valid chroma burst samples were available for phase averaging.");
        }

        burstMagnitudeAverage /= averageCount;
        if (enableColorKiller && burstMagnitudeAverage < BurstMagnitudeThreshold)
        {
            burstDetectedLine = -1;
        }

        return new ChromaPhaseSequenceResult(
            nextRotationIndex,
            phaseSequence,
            burstDetectedLine,
            burstMagnitudeAverage,
            VhsChromaGeometry.PositiveDegrees(Math.Atan2(evenQ + oddQ, evenI + oddI) * 180.0 / Math.PI),
            VhsChromaGeometry.PositiveDegrees(Math.Atan2(evenQ, evenI) * 180.0 / Math.PI),
            VhsChromaGeometry.PositiveDegrees(Math.Atan2(oddQ, oddI) * 180.0 / Math.PI));
    }

    private static double SignedPhaseDeltaDegrees(double current, double previous)
    {
        return VhsChromaGeometry.PositiveDegrees(current - previous + 180.0) - 180.0;
    }
}
