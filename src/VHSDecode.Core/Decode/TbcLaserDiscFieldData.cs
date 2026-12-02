using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal readonly record struct TbcLaserDiscSideData(
    short[]? Efm,
    short[]? AnalogAudio,
    short[]? RfTbc,
    int[]? Vbi,
    double? MedianBurstIre,
    int? FieldPhaseId);

// Resolves the field side data while the RF span is still available.
internal sealed class TbcLaserDiscFieldData(
    TbcFieldRenderer renderer,
    string? decodeType,
    string system,
    bool decodeLaserDiscVbi,
    bool decodeVbiData,
    TbcFieldSyncHistory history,
    TbcFieldHistory fieldHistory,
    LaserDiscFieldPayloadBuilder payload,
    LaserDiscFieldVbi vbi,
    LaserDiscPalFieldPhaseDetector palPhaseDetector,
    LaserDiscBurstAnalyzer burstAnalyzer)
{
    internal bool WritesRfTbc => payload.WritesRfTbc;
    internal bool HasAnalogAudio => payload.HasAnalogAudio;

    internal TbcLaserDiscSideData Build(
        in TbcReconstructedField reconstructed,
        in TbcFieldLineGeometry lines,
        int fieldNumber,
        VideoOutputConverter converter,
        Action<string, string>? diagnosticLogger)
    {
        RfDecodedSpan span = reconstructed.Span;
        IReadOnlyList<double> lineLocations = lines.LineLocations.Locations;
        bool? isFirstField = reconstructed.Parity.IsFirstField;
        int lineCount = reconstructed.LineCount;
        short[]? efm = LaserDiscFieldPayloadBuilder.SliceFieldEfm(span.Efm, lineLocations, lineCount);
        short[]? analogAudio = DownscaleAnalogAudio(
            span.AnalogAudio, lineLocations, lineCount, span.StartSample, fieldNumber, isFirstField, diagnosticLogger);
        short[]? rfTbc = payload.BuildRfTbc(span.Input, lineLocations, lineCount);
        int[]? vbiData = vbi.Decode(span.Video, lines.LineLocations, isFirstField);
        IReadOnlyList<double> burstLevelLineLocations = decodeLaserDiscVbi && FormatCatalog.ParentSystem(system) == "NTSC"
            ? reconstructed.HSyncLineLocations.Locations
            : lineLocations;
        double? medianBurstIre = ComputeLaserDiscMedianBurstIre(
            span.Video, burstLevelLineLocations, isFirstField, converter);
        int? phaseId = lines.LaserDiscFieldPhaseId
            ?? DetermineLaserDiscPalFieldPhase(span, lines.LineLocations, isFirstField, medianBurstIre, converter);
        return new TbcLaserDiscSideData(efm, analogAudio, rfTbc, vbiData, medianBurstIre, phaseId);
    }

    internal int? DetermineLaserDiscPalFieldPhase(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        bool? isFirstField,
        double? medianBurstIre,
        VideoOutputConverter converter)
    {
        if (decodeType is not ("ld" or "cvbs")
            || FormatCatalog.ParentSystem(system) != "PAL"
            || !isFirstField.HasValue
            || span.VideoBurst is not { Length: > 0 } burst
            || burst.Length != span.Video.Length
            || converter.HzIre == 0.0)
        {
            return null;
        }

        (int phaseId, IReadOnlyDictionary<int, double>? adjustments) = palPhaseDetector.DeterminePhase(
            span.Video,
            burst,
            lineLocations.Locations,
            isFirstField.Value,
            medianBurstIre,
            converter.HzIre,
            renderer.FrameSpec.OutputSampleRateHz / 4_000_000.0,
            history.FieldLineCount(isFirstField),
            fieldHistory.PreviousLaserDiscPalFieldPhaseId,
            fieldHistory.PreviousLaserDiscPalPhaseAdjustments);
        fieldHistory.CommitLaserDiscPalPhase(phaseId, adjustments);
        return phaseId;
    }

    internal double? ComputeLaserDiscMedianBurstIre(
        ReadOnlySpan<double> video,
        IReadOnlyList<double> lineLocations,
        bool? isFirstField,
        VideoOutputConverter converter)
        => decodeVbiData
            ? burstAnalyzer.ComputeMedianBurstIre(
                video, lineLocations, isFirstField, converter, FormatCatalog.ParentSystem(system) == "PAL")
            : null;

    internal short[]? DownscaleAnalogAudio(
        LaserDiscAnalogAudioBlock? audio,
        IReadOnlyList<double> lineLocations,
        int fieldLineCount,
        long fieldStartSample,
        int decodedFieldNumber,
        bool? isFirstField,
        Action<string, string>? diagnosticLogger)
        => payload.DownscaleAnalogAudio(
            audio, lineLocations, fieldLineCount, fieldStartSample, decodedFieldNumber, isFirstField,
            fieldHistory.PreviousAnalogAudioStartSample, fieldHistory.PreviousAnalogAudioFieldNumber, diagnosticLogger);

    internal int LaserDiscLineOffset(bool? isFirstField)
        => LaserDiscLineTiming.FieldLineOffset(FormatCatalog.ParentSystem(system) == "PAL", isFirstField);
}
