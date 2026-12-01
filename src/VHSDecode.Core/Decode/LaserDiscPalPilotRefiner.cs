using System.Numerics;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

public sealed record LaserDiscPilotRefineOptions(double PilotMHz);

internal sealed class LaserDiscPalPilotRefiner(double sampleRateMHz, double nominalLineLength, double pilotMHz)
{
    internal double PilotMHz { get; } = pilotMHz;

    internal LineLocationResult Refine(ReadOnlySpan<double> pilot, LineLocationResult lineLocations)
    {
        double[] firstPass = RefinePass(pilot, lineLocations.Locations);
        double[] secondPass = RefinePass(pilot, firstPass);
        return lineLocations with { Locations = secondPass };
    }

    private double[] RefinePass(
        ReadOnlySpan<double> pilot,
        IReadOnlyList<double> lineLocations)
    {
        double[] output = lineLocations.ToArray();
        int lineCount = Math.Min(323, lineLocations.Count);
        if (lineCount <= 1 || PilotMHz <= 0.0)
        {
            return output;
        }

        var zeroCrossingPhases = new double[lineCount];
        var pilotHalfPeriods = new double[lineCount];
        for (int line = 0; line < lineCount; line++)
        {
            pilotHalfPeriods[line] = PilotHalfPeriodSamples(lineLocations, line);
            zeroCrossingPhases[line] = TryMeasurePhase(
                pilot,
                lineLocations,
                line,
                pilotHalfPeriods[line],
                out double phase)
                ? phase
                : line > 0 ? zeroCrossingPhases[line - 1] : 0.0;
        }

        double averagePhase = CircularAverageUnitPhase(zeroCrossingPhases);
        for (int line = 0; line < lineCount; line++)
        {
            if (double.IsFinite(output[line]))
            {
                output[line] += PhaseDistance(zeroCrossingPhases[line], averagePhase) * pilotHalfPeriods[line];
            }
        }

        return output;
    }

    private bool TryMeasurePhase(
        ReadOnlySpan<double> pilot,
        IReadOnlyList<double> lineLocations,
        int line,
        double pilotHalfPeriodSamples,
        out double phase)
    {
        phase = 0.0;
        if (pilotHalfPeriodSamples <= 0.0
            || !TryGetPilotSlice(
                pilot,
                lineLocations,
                line,
                out int start,
                out int length,
                out double lineOffset))
        {
            return false;
        }

        ReadOnlySpan<double> pilotSlice = pilot.Slice(start, length);
        int peak = MaxAbsIndex(pilotSlice);
        if (peak < 0 || peak >= pilotSlice.Length - 1)
        {
            return false;
        }

        double? zeroCrossing = PulseDetection.CalculateZeroCrossing(
            pilotSlice,
            peak,
            target: 0.0,
            count: Math.Min(16, pilotSlice.Length - peak - 1));
        if (!zeroCrossing.HasValue)
        {
            return false;
        }

        phase = (zeroCrossing.Value - lineOffset) / pilotHalfPeriodSamples;
        return double.IsFinite(phase);
    }

    private bool TryGetPilotSlice(
        ReadOnlySpan<double> source,
        IReadOnlyList<double> lineLocations,
        int line,
        out int start,
        out int length,
        out double lineOffset)
    {
        start = 0;
        length = 0;
        lineOffset = 0.0;
        if (line < 0 || line >= lineLocations.Count)
        {
            return false;
        }

        double lineStart = lineLocations[line];
        if (!double.IsFinite(lineStart))
        {
            return false;
        }

        (start, length, lineOffset) = SliceBounds(
            lineStart,
            sampleRateMHz,
            source.Length);
        return length > 1;
    }

    internal static (int Start, int Length, double LineOffset) SliceBounds(
        double lineStart,
        double sampleRateMHz,
        int sourceLength)
    {
        int start = Math.Clamp((int)Math.Floor(lineStart), 0, sourceLength);
        int end = Math.Clamp(
            (int)Math.Floor(lineStart + (6.0 * sampleRateMHz) + 1.0),
            start,
            sourceLength);
        return (start, end - start, lineStart - start);
    }

    private double PilotHalfPeriodSamples(IReadOnlyList<double> lineLocations, int line)
    {
        double lineSamplesPerUsec = line > 1
            ? SamplesPerUsecFromPreviousLine(lineLocations, line)
            : sampleRateMHz;
        return (lineSamplesPerUsec / PilotMHz) / 2.0;
    }

    private double SamplesPerUsecFromPreviousLine(IReadOnlyList<double> lineLocations, int line)
    {
        double lineLength = line < lineLocations.Count
            ? lineLocations[line] - lineLocations[line - 1]
            : nominalLineLength;
        if (!double.IsFinite(lineLength) || lineLength <= 0.0 || nominalLineLength <= 0.0)
        {
            return sampleRateMHz;
        }

        return sampleRateMHz / (lineLength / nominalLineLength);
    }

    private static int MaxAbsIndex(ReadOnlySpan<double> values)
    {
        int index = -1;
        double best = double.NegativeInfinity;
        for (int i = 0; i < values.Length; i++)
        {
            double value = Math.Abs(values[i]);
            if (value > best)
            {
                best = value;
                index = i;
            }
        }

        return index;
    }

    internal static double CircularAverageUnitPhase(ReadOnlySpan<double> phases)
    {
        Span<Complex> angles = phases.Length <= 512
            ? stackalloc Complex[phases.Length]
            : new Complex[phases.Length];
        for (int i = 0; i < phases.Length; i++)
        {
            double fraction = phases[i] - Math.Truncate(phases[i]);
            double angle = (fraction * Math.PI) * 2.0;
            angles[i] = new Complex(Math.Cos(angle), Math.Sin(angle));
        }

        Complex mean = NumpyReduction.MeanComplex128(angles);
        double average = Math.Atan2(mean.Imaginary, mean.Real) / Math.Tau;
        return average < 0.0 ? average + 1.0 : average;
    }

    private static double PhaseDistance(double phase, double center)
    {
        double distance = (phase - Math.Floor(phase)) - center;
        if (distance < -0.5)
        {
            distance += 1.0;
        }
        else if (distance > 0.5)
        {
            distance -= 1.0;
        }

        return distance;
    }
}
