using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

public sealed record LaserDiscNtscBurstRefineOptions(double FscMHz);

internal sealed class LaserDiscNtscBurstRefiner(
    LaserDiscBurstAnalyzer burstAnalyzer,
    LaserDiscLineTiming lineTiming)
{
    internal (LineLocationResult LineLocations, int? FieldPhaseId) Refine(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        bool? isFirstField,
        double hzIre,
        int fieldLineBoundary,
        double fscMHz,
        bool parallelizeLaserDiscLines,
        ref double phaseAdjustmentMedian)
    {
        if (span.VideoBurst is not { Length: > 0 } burst
            || burst.Length != span.Video.Length
            || fscMHz <= 0.0)
        {
            return (lineLocations, null);
        }

        int lineLimit = Math.Min(266, lineLocations.Locations.Length);
        if (lineLimit == 0)
        {
            return (ShiftFscPhase(lineLocations, fscMHz, lineTiming.SampleRateMHz), null);
        }

        var phaseAdjustments = new Dictionary<int, double>(lineLimit);
        int risingEvenLineCount = 0;
        double previousPhaseAdjustment = phaseAdjustmentMedian;
        if (parallelizeLaserDiscLines && lineLocations.Locations.Length == 273 && lineLocations.Filled.Length == 273)
        {
            var results = SearchLinesInParallel(
                span.Video,
                burst,
                lineLocations.Locations,
                lineLimit,
                previousPhaseAdjustment,
                fieldLineBoundary,
                fscMHz,
                hzIre);
            for (int line = 0; line < lineLimit; line++)
            {
                (bool found, bool rising, double phaseAdjustment) = results[line];
                if (!found)
                {
                    continue;
                }

                phaseAdjustments[line] = phaseAdjustment / 2.0;
                if ((line & 1) == 0 && rising)
                {
                    risingEvenLineCount++;
                }
            }
        }
        else
        {
            for (int line = 0; line < lineLimit; line++)
            {
                if (!burstAnalyzer.TryComputeLine(
                     span.Video,
                     burst,
                     lineLocations.Locations,
                     line,
                     previousPhaseAdjustment,
                     fieldLineBoundary,
                     fscMHz,
                     hzIre,
                     out bool rising,
                     out double phaseAdjustment))
                {
                    continue;
                }

                phaseAdjustments[line] = phaseAdjustment / 2.0;
                if ((line & 1) == 0 && rising)
                {
                    risingEvenLineCount++;
                }
            }
        }

        bool[] burstErrors = lineLocations.Filled.ToArray();
        for (int line = 1; line < lineLimit; line++)
        {
            if (!phaseAdjustments.ContainsKey(line))
            {
                burstErrors[line] = true;
            }
        }

        LineLocationResult burstLineLocations = lineLocations with { Filled = burstErrors };

        if (phaseAdjustments.Count == 0)
        {
            return (ShiftFscPhase(burstLineLocations, fscMHz, lineTiming.SampleRateMHz), 1);
        }

        bool field14 = risingEvenLineCount > (phaseAdjustments.Count / 4);
        phaseAdjustmentMedian = NumpyReduction.MedianFloat64(phaseAdjustments.Values.ToArray()) * 2.0;

        var sampleAdjustments = new Dictionary<int, double>(phaseAdjustments.Count);
        double fscMHzInv = 1.0 / fscMHz;
        for (int line = 0; line < lineLimit; line++)
        {
            if (!phaseAdjustments.TryGetValue(line, out double adjustment)
                || burstErrors[line]
                || !double.IsFinite(lineLocations.Locations[line]))
            {
                continue;
            }

            double lineSamplesPerUsec = lineTiming.SamplesPerMicrosecond(
                lineLocations.Locations,
                line,
                fieldLineBoundary);
            double sampleAdjustment = adjustment * lineSamplesPerUsec * fscMHzInv;
            if (double.IsFinite(sampleAdjustment))
            {
                sampleAdjustments[line] = sampleAdjustment;
            }
        }

        if (sampleAdjustments.Count == 0)
        {
            return (ShiftFscPhase(burstLineLocations, fscMHz, lineTiming.SampleRateMHz), 1);
        }

        double medianAdjustment = NumpyReduction.MedianFloat64(sampleAdjustments.Values.ToArray());
        double lastValidAdjustment = medianAdjustment;
        double[] refined = lineLocations.Locations.ToArray();
        for (int line = 0; line < lineLimit; line++)
        {
            if (!double.IsFinite(refined[line]))
            {
                continue;
            }

            if (sampleAdjustments.TryGetValue(line, out double adjustment)
                && PulseDetection.InRange(adjustment - medianAdjustment, -2.0, 2.0))
            {
                refined[line] += adjustment;
                lastValidAdjustment = adjustment;
            }
            else
            {
                refined[line] += lastValidAdjustment;
            }
        }

        int? fieldPhaseId = isFirstField.HasValue
            ? FieldPhaseId(isFirstField.Value, field14)
            : null;
        return (ShiftFscPhase(burstLineLocations with { Locations = refined }, fscMHz, lineTiming.SampleRateMHz),
            fieldPhaseId);
    }

    internal (bool Found, bool Rising, double PhaseAdjustment)[] SearchLinesInParallel(
        double[] video,
        double[] burst,
        double[] lineLocations,
        int lineLimit,
        double previousPhaseAdjustment,
        int fieldLineBoundary,
        double fscMHz,
        double hzIre)
    {
        var results = new (bool Found, bool Rising, double PhaseAdjustment)[lineLimit];
        LaserDiscLineRanges.Run(lineLimit, (start, end) =>
        {
            for (int line = start; line < end; line++)
            {
                bool found = burstAnalyzer.TryComputeLine(
                    video,
                    burst,
                    lineLocations,
                    line,
                    previousPhaseAdjustment,
                    fieldLineBoundary,
                    fscMHz,
                    hzIre,
                    out bool rising,
                    out double phaseAdjustment);
                results[line] = (found, rising, phaseAdjustment);
            }
        });
        return results;
    }

    internal static LineLocationResult ShiftFscPhase(
        LineLocationResult lineLocations,
        double fscMHz,
        double sampleRateMHz)
    {
        const double FscPhaseDegrees = 117.25;
        if (!double.IsFinite(fscMHz) || fscMHz <= 0.0)
        {
            return lineLocations;
        }

        double shiftSamples = ((FscPhaseDegrees / 360.0) / fscMHz)
            * sampleRateMHz;
        double[] shifted = lineLocations.Locations
            .Select(location => location - shiftSamples)
            .ToArray();
        return lineLocations with { Locations = shifted };
    }

    private static int FieldPhaseId(bool isFirstField, bool field14)
    {
        return (isFirstField, field14) switch
        {
            (true, true) => 1,
            (false, false) => 2,
            (true, false) => 3,
            (false, true) => 4
        };
    }
}
