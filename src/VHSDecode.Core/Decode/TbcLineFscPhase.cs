using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal static class TbcLineFscPhase
{
    internal static LineLocationResult Shift(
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
}
