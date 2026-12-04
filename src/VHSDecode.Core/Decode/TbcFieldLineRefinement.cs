using VHSDecode.Core.Dsp;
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
    bool decodeLaserDiscVbi,
    TbcFieldGeometry geometry,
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
        int outputFirstLine = geometry.OutputFirstLine(reconstructed.Parity.IsFirstField);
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
            && geometry.IsNtsc)
        {
            double fscMHz = renderer.FrameSpec.OutputSampleRateHz / 4_000_000.0;
            lineLocations = TbcLineFscPhase.Shift(lineLocations, fscMHz, syncAnalyzer.SampleRateMHz);
            renderLineLocations = RenderLineLocations(lineLocations, outputFirstLine);
        }

        (LineLocationResult ntscBurstLineLocations, int? laserDiscFieldPhaseId) = RefineNtscBurstGeometry(
            reconstructed, lineLocations, parallelizeLaserDiscLines);
        if (!ReferenceEquals(ntscBurstLineLocations.Locations, lineLocations.Locations))
        {
            lineLocations = ntscBurstLineLocations;
            renderLineLocations = RenderLineLocations(lineLocations, outputFirstLine);
        }

        return new TbcFieldLineGeometry(
            lineLocations, renderLineLocations, outputFirstLine, chromaAnalysis, fieldTrackPhase, laserDiscFieldPhaseId);
    }

    private (LineLocationResult LineLocations, int? FieldPhaseId) RefineNtscBurstGeometry(
        in TbcReconstructedField reconstructed,
        LineLocationResult lineLocations,
        bool parallelizeLaserDiscLines)
    {
        RfDecodedSpan span = reconstructed.Span;
        (LineLocationResult refined, int? fieldPhaseId) = renderer.UseCvbsReceiver
            ? (lineLocations, null)
            : RefineLaserDiscNtscLineLocationsFromBurst(
                span, lineLocations, reconstructed.Parity.IsFirstField,
                reconstructed.ActiveVideoOutput, parallelizeLaserDiscLines);
        if (decodeLaserDiscVbi && ntscBurstOptions is not null && geometry.IsNtsc
            && span.VideoBurst is { Length: > 0 })
        {
            LineLocationResult shiftedBackup = TbcLineFscPhase.Shift(
                reconstructed.HSyncLineLocations, ntscBurstOptions.FscMHz, syncAnalyzer.SampleRateMHz);
            refined = LaserDiscLineLocationRepair.FixBadLines(refined, geometry.System, shiftedBackup);
        }

        return (refined, fieldPhaseId);
    }

    internal (LineLocationResult LineLocations, int? FieldPhaseId) RefineLaserDiscNtscLineLocationsFromBurst(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        bool? isFirstField,
        VideoOutputConverter converter,
        bool parallelizeLaserDiscLines = false)
    {
        if (ntscBurstOptions is null || !geometry.IsNtsc)
        {
            return (lineLocations, null);
        }

        return ntscBurstRefiner.Refine(
            span, lineLocations, isFirstField, converter.HzIre,
            geometry.FieldLineCount(isFirstField), ntscBurstOptions.FscMHz,
            parallelizeLaserDiscLines, ref fieldHistory.LaserDiscNtscPhaseAdjustMedian);
    }

    internal double[] RenderLineLocations(LineLocationResult lineLocations, int outputFirstLine)
        => geometry.CopyRenderLineLocations(lineLocations, outputFirstLine);
}
