using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal readonly struct TbcFieldLineAlignment(
    double sampleRateHz,
    TbcFieldGeometry geometry,
    bool useCvbsReceiver,
    bool decodeLaserDiscVbi,
    bool decodeVbiData,
    TbcHSyncRefiner hSyncRefiner,
    LaserDiscPalPilotRefiner? palPilotRefiner)
{
    internal (LineLocationResult Aligned, LineLocationResult HSync) Refine(
        RfDecodedSpan span,
        double[] pulseReference,
        LineLocationResult lineLocations,
        VideoOutputConverter activeVideoOutput,
        double threshold,
        bool parallelizeLaserDiscLines)
    {
        if (decodeLaserDiscVbi)
        {
            lineLocations = LaserDiscLineLocationRepair.MarkDerivativeErrors(lineLocations);
        }

        if (useCvbsReceiver && hSyncRefiner.Enabled)
        {
            lineLocations = lineLocations with
            {
                Locations = CvbsReceiver.RefineHSync(pulseReference, lineLocations.Locations, sampleRateHz)
            };
        }
        else
        {
            lineLocations = hSyncRefiner.Refine(
                span, lineLocations, activeVideoOutput, threshold, parallelizeLaserDiscLines);
        }
        if (decodeLaserDiscVbi)
        {
            lineLocations = LaserDiscLineLocationRepair.MarkDerivativeErrors(lineLocations);
        }

        // NTSC burst repair uses this HSync result before any later geometry adjustments.
        LineLocationResult hSyncLineLocations = lineLocations;
        if (palPilotRefiner is { } pilotRefiner
            && geometry.IsPal
            && span.VideoPilot is { Length: > 0 } pilot
            && pilot.Length == span.Video.Length)
        {
            lineLocations = pilotRefiner.Refine(pilot, lineLocations);
        }
        if (decodeVbiData && geometry.IsPal)
        {
            lineLocations = LaserDiscLineLocationRepair.FixBadLines(
                lineLocations,
                geometry.System,
                markDerivativeErrors: decodeLaserDiscVbi);
        }

        return (lineLocations, hSyncLineLocations);
    }
}
