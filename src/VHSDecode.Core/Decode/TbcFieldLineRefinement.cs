using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal readonly record struct TbcFieldLineGeometry(
    LineLocationResult LineLocations,
    double[] RenderLineLocations,
    int FirstLine,
    VhsChromaPhaseAnalysis? ChromaAnalysis,
    int? TrackPhase,
    int? LaserDiscFieldPhaseId);

internal sealed class TbcFieldLineRefinement(
    SyncAnalyzer syncAnalyzer,
    TbcFieldRenderer renderer,
    TbcFieldPayloadPreparation payloadPreparation,
    VhsFieldChroma chroma,
    string? decodeType,
    string system,
    bool decodeLaserDiscVbi,
    TbcFieldSyncHistory history,
    TbcFieldHistory fieldHistory,
    LaserDiscNtscBurstRefiner ntscBurstRefiner,
    LaserDiscNtscBurstRefineOptions? ntscBurstOptions)
{
    internal double? NtscBurstFrequencyMHz => ntscBurstOptions?.FscMHz;

    internal TbcFieldLineGeometry Refine(
        in TbcReconstructedField reconstructed, bool parallelizeLaserDiscLines)
    {
        RfDecodedSpan span = reconstructed.Span;
        LineLocationResult lineLocations = reconstructed.LineLocations;
        FieldParityDetection parity = reconstructed.Parity;
        VideoOutputConverter activeVideoOutput = reconstructed.ActiveVideoOutput;
        LineLocationResult laserDiscHSyncLineLocations = reconstructed.HSyncLineLocations;
        int outputFirstLine = OutputFirstLine(parity.IsFirstField);
        double[] renderLineLocations = RenderLineLocations(lineLocations, outputFirstLine);
        payloadPreparation.EnsureVhsRenderPayloadMaterialized(
            span,
            renderLineLocations,
            outputFirstLine,
            sourcePositionShift: 0.0);
        (VhsChromaPhaseAnalysis? chromaAnalysis, int? fieldTrackPhase, double[]? refinedLocations) = chroma.PreparePhase(
            span.Chroma, lineLocations.Locations, renderLineLocations, syncAnalyzer.NominalLineLength);
        if (refinedLocations is not null)
        {
            lineLocations = lineLocations with { Locations = refinedLocations };
            renderLineLocations = RenderLineLocations(lineLocations, outputFirstLine);
        }

        if (string.Equals(decodeType, "vhs", StringComparison.Ordinal)
            && FormatCatalog.ParentSystem(system) == "NTSC")
        {
            double fscMHz = renderer.FrameSpec.OutputSampleRateHz / 4_000_000.0;
            lineLocations = LaserDiscNtscBurstRefiner.ShiftFscPhase(lineLocations, fscMHz, syncAnalyzer.SampleRateMHz);
            renderLineLocations = RenderLineLocations(lineLocations, outputFirstLine);
        }

        int? laserDiscFieldPhaseId = null;
        (LineLocationResult ntscBurstLineLocations, laserDiscFieldPhaseId) = renderer.UseCvbsReceiver
            ? (lineLocations, null)
            : RefineLaserDiscNtscLineLocationsFromBurst(
                span, lineLocations, parity.IsFirstField, activeVideoOutput, parallelizeLaserDiscLines);
        if (decodeLaserDiscVbi
            && ntscBurstOptions is not null
            && FormatCatalog.ParentSystem(system) == "NTSC"
            && span.VideoBurst is { Length: > 0 })
        {
            LineLocationResult shiftedBackup = LaserDiscNtscBurstRefiner.ShiftFscPhase(
                laserDiscHSyncLineLocations, ntscBurstOptions.FscMHz, syncAnalyzer.SampleRateMHz);
            ntscBurstLineLocations = LaserDiscLineLocationRepair.FixBadLines(
                ntscBurstLineLocations,
                system,
                shiftedBackup);
        }
        if (!ReferenceEquals(ntscBurstLineLocations.Locations, lineLocations.Locations))
        {
            lineLocations = ntscBurstLineLocations;
            renderLineLocations = RenderLineLocations(lineLocations, outputFirstLine);
        }

        return new TbcFieldLineGeometry(
            lineLocations, renderLineLocations, outputFirstLine, chromaAnalysis, fieldTrackPhase, laserDiscFieldPhaseId);
    }

    internal (LineLocationResult LineLocations, int? FieldPhaseId) RefineLaserDiscNtscLineLocationsFromBurst(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        bool? isFirstField,
        VideoOutputConverter converter,
        bool parallelizeLaserDiscLines = false)
    {
        if (ntscBurstOptions is null || FormatCatalog.ParentSystem(system) != "NTSC")
        {
            return (lineLocations, null);
        }

        return ntscBurstRefiner.Refine(
            span, lineLocations, isFirstField, converter.HzIre,
            history.FieldLineCount(isFirstField), ntscBurstOptions.FscMHz,
            parallelizeLaserDiscLines, ref fieldHistory.LaserDiscNtscPhaseAdjustMedian);
    }

    private int OutputFirstLine(bool? isFirstField)
    {
        if (FormatCatalog.ParentSystem(system) == "NTSC")
        {
            return 1;
        }

        return isFirstField == false ? 4 : 3;
    }

    internal double[] RenderLineLocations(LineLocationResult lineLocations, int outputFirstLine)
    {
        int requiredLocations = checked(outputFirstLine + renderer.FrameSpec.OutputLineCount + 1);
        if (lineLocations.Locations.Length < requiredLocations)
        {
            throw new InvalidOperationException(
                $"Field has {lineLocations.Locations.Length} line locations but {requiredLocations} are required for TBC output.");
        }

        return lineLocations.Locations.ToArray();
    }
}
