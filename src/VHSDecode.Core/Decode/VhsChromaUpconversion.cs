using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal static class VhsChromaUpconversion
{
    internal static double[] UpconvertChroma(
        ReadOnlySpan<double> chroma,
        int lineOffset,
        int lineLength,
        IReadOnlyList<ChromaPhaseLine> phaseRotationSequence,
        IReadOnlyList<double[]> chromaHeterodyne)
        => UpconvertChromaCore(
            chroma,
            lineOffset,
            lineLength,
            phaseRotationSequence,
            chromaHeterodyne,
            useCurrentChromaProcessing: false);

    internal static double[] UpconvertChromaCore(
        ReadOnlySpan<double> chroma,
        int lineOffset,
        int lineLength,
        IReadOnlyList<ChromaPhaseLine> phaseRotationSequence,
        IReadOnlyList<double[]> chromaHeterodyne,
        bool useCurrentChromaProcessing)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lineOffset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lineLength);

        double[] output = new double[chroma.Length];
        foreach (ChromaPhaseLine phaseLine in phaseRotationSequence)
        {
            if (useCurrentChromaProcessing && phaseLine.LineNumber < lineOffset)
            {
                continue;
            }

            (int lineStart, int lineEnd) = VhsChromaGeometry.GetNumpySliceRange(
                chroma.Length,
                lineOffset,
                lineLength,
                phaseLine.LineNumber);
            if (phaseLine.PhaseRotation < 0 || phaseLine.PhaseRotation >= chromaHeterodyne.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(phaseRotationSequence), "Chroma phase rotation index has no heterodyne table.");
            }

            double[] heterodyne = chromaHeterodyne[phaseLine.PhaseRotation];
            double[]? quadrature = GetChromaQuadrature(phaseLine, chromaHeterodyne, useCurrentChromaProcessing);
            if (heterodyne.Length < chroma.Length || (quadrature is not null && quadrature.Length < chroma.Length))
            {
                throw new ArgumentException("Chroma heterodyne table is shorter than the chroma field.", nameof(chromaHeterodyne));
            }

            MixChromaLine(
                chroma,
                output,
                lineStart,
                lineEnd,
                heterodyne,
                quadrature,
                phaseLine.PhaseCorrectionRadians);
        }

        return output;
    }

    internal static bool TryUpconvertChromaInPlace(
        double[] chroma,
        int lineOffset,
        int lineLength,
        IReadOnlyList<ChromaPhaseLine> phaseRotationSequence,
        IReadOnlyList<double[]> chromaHeterodyne,
        bool useCurrentChromaProcessing = false)
    {
        ArgumentNullException.ThrowIfNull(chroma);
        ArgumentNullException.ThrowIfNull(phaseRotationSequence);
        ArgumentNullException.ThrowIfNull(chromaHeterodyne);
        ArgumentOutOfRangeException.ThrowIfNegative(lineOffset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lineLength);

        int wrapIndex = -1;
        int firstRangeStart = 0;
        int previousEnd = 0;
        bool hasNonEmptyRange = false;
        for (int phaseIndex = 0; phaseIndex < phaseRotationSequence.Count; phaseIndex++)
        {
            ChromaPhaseLine phaseLine = phaseRotationSequence[phaseIndex];
            if (useCurrentChromaProcessing && phaseLine.LineNumber < lineOffset)
            {
                continue;
            }

            (int lineStart, int lineEnd) = VhsChromaGeometry.GetNumpySliceRange(
                chroma.Length,
                lineOffset,
                lineLength,
                phaseLine.LineNumber);
            if (phaseLine.PhaseRotation < 0
                || phaseLine.PhaseRotation >= chromaHeterodyne.Count)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(phaseRotationSequence),
                    "Chroma phase rotation index has no heterodyne table.");
            }

            double[] heterodyne = chromaHeterodyne[phaseLine.PhaseRotation];
            double[]? quadrature = GetChromaQuadrature(phaseLine, chromaHeterodyne, useCurrentChromaProcessing);
            if (heterodyne.Length < chroma.Length || (quadrature is not null && quadrature.Length < chroma.Length))
            {
                throw new ArgumentException(
                    "Chroma heterodyne table is shorter than the chroma field.",
                    nameof(chromaHeterodyne));
            }

            if (ReferenceEquals(heterodyne, chroma) || ReferenceEquals(quadrature, chroma))
            {
                return false;
            }

            if (lineEnd == lineStart)
            {
                continue;
            }

            if (!hasNonEmptyRange)
            {
                firstRangeStart = lineStart;
                hasNonEmptyRange = true;
            }
            else if (lineStart < previousEnd)
            {
                if (wrapIndex >= 0 || lineEnd > firstRangeStart)
                {
                    return false;
                }

                wrapIndex = phaseIndex;
            }

            if (wrapIndex >= 0 && lineEnd > firstRangeStart)
            {
                return false;
            }

            previousEnd = lineEnd;
        }

        foreach (ChromaPhaseLine phaseLine in phaseRotationSequence)
        {
            if (useCurrentChromaProcessing && phaseLine.LineNumber < lineOffset)
            {
                continue;
            }

            (int lineStart, int lineEnd) = VhsChromaGeometry.GetNumpySliceRange(
                chroma.Length,
                lineOffset,
                lineLength,
                phaseLine.LineNumber);
            MixChromaLine(
                chroma,
                chroma,
                lineStart,
                lineEnd,
                chromaHeterodyne[phaseLine.PhaseRotation],
                GetChromaQuadrature(phaseLine, chromaHeterodyne, useCurrentChromaProcessing),
                phaseLine.PhaseCorrectionRadians);
        }

        int clearCursor = 0;
        int sortedStart = wrapIndex < 0 ? 0 : wrapIndex;
        ClearGaps(sortedStart, phaseRotationSequence.Count, ref clearCursor);
        if (wrapIndex >= 0)
        {
            ClearGaps(0, wrapIndex, ref clearCursor);
        }

        chroma.AsSpan(clearCursor).Clear();
        return true;

        void ClearGaps(int startIndex, int endIndex, ref int cursor)
        {
            for (int phaseIndex = startIndex; phaseIndex < endIndex; phaseIndex++)
            {
                ChromaPhaseLine phaseLine = phaseRotationSequence[phaseIndex];
                if (useCurrentChromaProcessing && phaseLine.LineNumber < lineOffset)
                {
                    continue;
                }

                (int lineStart, int lineEnd) = VhsChromaGeometry.GetNumpySliceRange(
                    chroma.Length,
                    lineOffset,
                    lineLength,
                    phaseLine.LineNumber);
                if (lineEnd == lineStart)
                {
                    continue;
                }

                chroma.AsSpan(cursor, lineStart - cursor).Clear();
                cursor = lineEnd;
            }
        }
    }

    private static double[]? GetChromaQuadrature(
        ChromaPhaseLine phaseLine,
        IReadOnlyList<double[]> chromaHeterodyne,
        bool useCurrentChromaProcessing)
        => useCurrentChromaProcessing && phaseLine.PhaseCorrectionRadians != 0.0
            ? chromaHeterodyne[(phaseLine.PhaseRotation + 1) % 4]
            : null;

    private static void MixChromaLine(
        ReadOnlySpan<double> chroma,
        Span<double> output,
        int lineStart,
        int lineEnd,
        double[] heterodyne,
        double[]? quadrature,
        double correction)
    {
        if (quadrature is null)
        {
            for (int index = lineStart; index < lineEnd; index++)
            {
                output[index] = (float)(chroma[index] * heterodyne[index]);
            }

            return;
        }

        (double sin, double cos) = Math.SinCos(correction);
        for (int index = lineStart; index < lineEnd; index++)
        {
            double wave = (heterodyne[index] * cos) + (quadrature[index] * sin);
            output[index] = (float)(chroma[index] * wave);
        }
    }

    internal static double[] UpconvertChromaPhaseCompensated(
        ReadOnlySpan<double> chroma,
        int lineOffset,
        int lineLength,
        IReadOnlyList<ChromaPhaseLine> phaseRotationSequence,
        double colorUnderCarrierHz,
        double fscMHz,
        double targetPhaseEvenDegrees,
        double targetPhaseOddDegrees)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lineOffset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lineLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fscMHz);

        const double HalfPi = 1.5707963267948966;
        const double DegreesToRadians = 0.017453292519943295;
        const double HalfPiPerMegahertz = 1.5707963267948965e-6;

        double[] output = new double[chroma.Length];
        double carrierTerm = colorUnderCarrierHz * HalfPiPerMegahertz;
        double carrierRatio = carrierTerm / fscMHz;
        double hetCoefficient = carrierRatio + HalfPi;
        double twiceCoefficient = hetCoefficient * 2.0;
        double thriceCoefficient = hetCoefficient * 3.0;
        double fourTimesCoefficient = hetCoefficient * 4.0;

        foreach (ChromaPhaseLine phaseLine in phaseRotationSequence)
        {
            int lineStart = checked((phaseLine.LineNumber - lineOffset) * lineLength);
            int lineEnd = checked(lineStart + lineLength);
            double targetPhaseDegrees = phaseLine.LineNumber % 2 == 0
                ? targetPhaseEvenDegrees
                : targetPhaseOddDegrees;
            double phaseTerm = phaseLine.PhaseRotation * HalfPi;
            double theta = Math.FusedMultiplyAdd(lineStart, hetCoefficient, phaseTerm);
            theta = Math.FusedMultiplyAdd(
                targetPhaseDegrees + phaseLine.BurstPhaseDegrees,
                DegreesToRadians,
                theta);

            if (lineStart < 0 || lineEnd > chroma.Length)
            {
                for (int edgeIndex = lineStart; edgeIndex < lineEnd; edgeIndex++)
                {
                    int sampleIndex = VhsChromaGeometry.NormalizeNumpyIndex(edgeIndex, chroma.Length);
                    output[sampleIndex] = (double)(float)(chroma[sampleIndex] * -Math.Cos(theta));
                    theta += hetCoefficient;
                }

                continue;
            }

            // Numba/LLVM vectorizes the reflected phase-list specialization in four lanes.
            int vectorCount = (lineEnd - lineStart) & ~3;
            int vectorEnd = lineStart + vectorCount;
            double theta0 = theta + (hetCoefficient * 0.0);
            double theta1 = theta + hetCoefficient;
            double theta2 = theta + twiceCoefficient;
            double theta3 = theta + thriceCoefficient;
            int i = lineStart;
            for (; i < vectorEnd; i += 4)
            {
                output[i] = (double)(float)(chroma[i] * -Math.Cos(theta0));
                output[i + 1] = (double)(float)(chroma[i + 1] * -Math.Cos(theta1));
                output[i + 2] = (double)(float)(chroma[i + 2] * -Math.Cos(theta2));
                output[i + 3] = (double)(float)(chroma[i + 3] * -Math.Cos(theta3));
                theta0 += fourTimesCoefficient;
                theta1 += fourTimesCoefficient;
                theta2 += fourTimesCoefficient;
                theta3 += fourTimesCoefficient;
            }

            theta += hetCoefficient * vectorCount;
            for (; i < lineEnd; i++)
            {
                output[i] = (double)(float)(chroma[i] * -Math.Cos(theta));
                theta += hetCoefficient;
            }
        }

        return output;
    }

    internal static void UpconvertChromaPhaseCompensatedCurrentInPlace(
        Span<double> chroma,
        int lineOffset,
        int lineLength,
        IReadOnlyList<ChromaPhaseLine> phaseRotationSequence,
        double colorUnderCarrierHz,
        double fscHz,
        double targetPhaseEvenDegrees,
        double targetPhaseOddDegrees)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lineOffset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lineLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fscHz);
        ArgumentNullException.ThrowIfNull(phaseRotationSequence);

        double degreesToRadians = Math.PI / 180.0;
        double piOverTwo = Math.PI / 2.0;
        double nominalCoefficient =
            piOverTwo * (1.0 + (colorUnderCarrierHz / fscHz));
        double targetPhaseEvenRadians =
            targetPhaseEvenDegrees * degreesToRadians;
        double targetPhaseOddRadians =
            targetPhaseOddDegrees * degreesToRadians;
        double coefficientStepFactor =
            piOverTwo / (fscHz * lineLength);

        for (int phaseIndex = 0;
            phaseIndex < phaseRotationSequence.Count;
            phaseIndex++)
        {
            ChromaPhaseLine currentBurst =
                phaseRotationSequence[phaseIndex];
            if (currentBurst.LineNumber < lineOffset)
            {
                continue;
            }

            double currentFrequencyRatio =
                currentBurst.BurstFrequencyHz / fscHz;
            double currentHeterodyneHz =
                currentFrequencyRatio * colorUnderCarrierHz;
            double nextHeterodyneHz;
            if (phaseIndex < phaseRotationSequence.Count - 1)
            {
                ChromaPhaseLine nextBurst =
                    phaseRotationSequence[phaseIndex + 1];
                double nextFrequencyRatio =
                    nextBurst.BurstFrequencyHz / fscHz;
                nextHeterodyneHz =
                    nextFrequencyRatio * colorUnderCarrierHz;
            }
            else
            {
                nextHeterodyneHz = currentHeterodyneHz;
            }

            int lineStart = checked(
                (currentBurst.LineNumber - lineOffset) * lineLength);
            int lineEnd = checked(lineStart + lineLength);
            if (lineStart < 0 || lineEnd > chroma.Length)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(phaseRotationSequence),
                    "Current chroma phase line exceeds the output field.");
            }

            double targetPhaseRadians =
                (currentBurst.LineNumber & 1) != 0
                    ? targetPhaseOddRadians
                    : targetPhaseEvenRadians;
            double thetaZero =
                (nominalCoefficient * lineStart)
                + ((currentBurst.PhaseRotation * piOverTwo)
                    + targetPhaseRadians
                    + (currentBurst.BurstPhaseDegrees
                        * degreesToRadians));
            double alpha =
                piOverTwo * (1.0 + (currentHeterodyneHz / fscHz));
            double deltaCoefficient =
                (nextHeterodyneHz - currentHeterodyneHz)
                * coefficientStepFactor;
            double beta = 0.5 * deltaCoefficient;
            double dc = currentBurst.BurstDc;
            for (int sample = 0; sample < lineLength; sample++)
            {
                double localIndex = sample;
                double theta =
                    (thetaZero + (alpha * localIndex))
                    + (beta * (localIndex * localIndex));
                int outputIndex = lineStart + sample;
                chroma[outputIndex] = (float)(
                    ((float)chroma[outputIndex] * -Math.Cos(theta))
                    - dc);
            }
        }
    }
}
