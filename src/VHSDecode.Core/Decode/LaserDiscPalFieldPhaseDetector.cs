using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal sealed class LaserDiscPalFieldPhaseDetector(LaserDiscBurstAnalyzer burstAnalyzer)
{
    internal (int PhaseId, IReadOnlyDictionary<int, double>? LinePhaseAdjustments) DeterminePhase(
        ReadOnlySpan<double> video,
        ReadOnlySpan<double> burst,
        IReadOnlyList<double> lineLocations,
        bool isFirstField,
        double? medianBurstIre,
        double hzIre,
        double fscMHz,
        int fieldLineBoundary,
        int? previousFieldPhaseId,
        IReadOnlyDictionary<int, double>? previousLinePhaseAdjustments)
    {
        int followingPhase = previousFieldPhaseId.HasValue
            ? (previousFieldPhaseId.Value % 8) + 1
            : 1;
        int lineOffset = LaserDiscLineTiming.FieldLineOffset(isPal: true, isFirstField);
        double? burstLevelHz = burstAnalyzer.ComputePalBurstLevel(
            video,
            lineLocations,
            line: 6 + lineOffset,
            hzIre);
        if (!burstLevelHz.HasValue || !medianBurstIre.HasValue)
        {
            return (followingPhase, null);
        }

        double burstLevelIre = burstLevelHz.Value / hzIre;
        bool hasBurst;
        if (PulseDetection.InRange(
                burstLevelIre,
                medianBurstIre.Value * 0.8,
                medianBurstIre.Value * 1.2))
        {
            hasBurst = true;
        }
        else if (burstLevelIre < medianBurstIre.Value * 0.2)
        {
            hasBurst = false;
        }
        else
        {
            return (followingPhase, null);
        }

        int fourFieldPhase = (isFirstField, hasBurst) switch
        {
            (true, false) => 1,
            (false, true) => 2,
            (true, true) => 3,
            (false, false) => 4
        };

        int burstLineBoundary = fieldLineBoundary + lineOffset;
        var adjustments = new Dictionary<int, double>(4);
        int risingCount = 0;
        int count = 0;
        foreach (int baseLine in new[] { 7, 11, 15, 19 })
        {
            double previousAdjustment = previousLinePhaseAdjustments is not null
                && previousLinePhaseAdjustments.TryGetValue(baseLine, out double savedAdjustment)
                    ? savedAdjustment
                    : 0.0;
            if (!burstAnalyzer.TryComputeLine(
                    video,
                    burst,
                    lineLocations,
                    baseLine + lineOffset,
                    previousAdjustment,
                    burstLineBoundary,
                    fscMHz,
                    hzIre,
                    out bool rising,
                    out double phaseAdjustment))
            {
                continue;
            }

            adjustments[baseLine] = phaseAdjustment;
            risingCount += rising ? 1 : 0;
            count++;
        }

        if (count == 0 || (risingCount * 2) == count)
        {
            return (followingPhase, adjustments);
        }

        bool isFirstFour = (risingCount * 2) > count;
        if (fourFieldPhase == 2)
        {
            isFirstFour = !isFirstFour;
        }

        return (fourFieldPhase + (isFirstFour ? 0 : 4), adjustments);
    }
}
