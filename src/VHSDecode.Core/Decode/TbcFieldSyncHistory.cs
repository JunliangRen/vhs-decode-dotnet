using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;

namespace VHSDecode.Core.Decode;

internal readonly record struct TbcFieldSyncSnapshot(
    double? PreviousFirstHSyncLocation,
    long? PreviousFirstHSyncReadLocation,
    int? PreviousSyncConfidence,
    double? PreviousLaserDiscPalEndLineAbsoluteSample,
    double? PreviousCvbsEndLineAbsoluteSample,
    bool? PreviousDetectedFirstField,
    double PreviousHSyncDifference);

internal sealed class TbcFieldSyncHistory(string? decodeType, string system, int numPulses, int outputLineCount)
{
    internal IReadOnlyList<int> FieldLines { get; } = FormatCatalog.ParentSystem(system) == "NTSC"
        ? [outputLineCount, outputLineCount - 1]
        : [outputLineCount - 1, outputLineCount];

    internal int FieldLineCount(bool? isFirstField)
        => isFirstField.HasValue ? FieldLines[isFirstField.Value ? 0 : 1] : outputLineCount;

    internal double? PreviousFirstHSyncLocation { get; private set; }
    internal long? PreviousFirstHSyncReadLocation { get; private set; }
    internal int? PreviousSyncConfidence { get; set; }
    internal double? PreviousLaserDiscPalEndLineAbsoluteSample { get; private set; }
    internal double? PreviousCvbsEndLineAbsoluteSample { get; set; }
    internal bool? PreviousDetectedFirstField { get; set; }
    internal double PreviousHSyncDifference { get; private set; } = -1.0;

    internal TbcFieldSyncSnapshot Capture() => new(
        PreviousFirstHSyncLocation,
        PreviousFirstHSyncReadLocation,
        PreviousSyncConfidence,
        PreviousLaserDiscPalEndLineAbsoluteSample,
        PreviousCvbsEndLineAbsoluteSample,
        PreviousDetectedFirstField,
        PreviousHSyncDifference);

    internal void Restore(TbcFieldSyncSnapshot state)
    {
        PreviousFirstHSyncLocation = state.PreviousFirstHSyncLocation;
        PreviousFirstHSyncReadLocation = state.PreviousFirstHSyncReadLocation;
        PreviousSyncConfidence = state.PreviousSyncConfidence;
        PreviousLaserDiscPalEndLineAbsoluteSample = state.PreviousLaserDiscPalEndLineAbsoluteSample;
        PreviousCvbsEndLineAbsoluteSample = state.PreviousCvbsEndLineAbsoluteSample;
        PreviousDetectedFirstField = state.PreviousDetectedFirstField;
        PreviousHSyncDifference = state.PreviousHSyncDifference;
    }

    internal void DiscardCvbsContext(bool resetParity)
    {
        DiscardHorizontalSync();
        PreviousCvbsEndLineAbsoluteSample = null;
        if (resetParity)
        {
            PreviousDetectedFirstField = null;
        }
    }

    internal void DiscardLaserDiscContext()
    {
        DiscardHorizontalSync();
        PreviousLaserDiscPalEndLineAbsoluteSample = null;
        PreviousDetectedFirstField = null;
    }

    private void DiscardHorizontalSync()
    {
        PreviousFirstHSyncLocation = null;
        PreviousFirstHSyncReadLocation = null;
        PreviousSyncConfidence = null;
        PreviousHSyncDifference = -1.0;
    }

    internal void Update(
        long spanStartSample,
        Line0Resolution resolution,
        double meanLineLength,
        FieldParityDetection parity)
    {
        double? estimatedFirstHSync = EstimateFirstHSyncFromPrevious(
            spanStartSample,
            meanLineLength,
            parity.IsFirstField);
        if (!resolution.UsedPreviousEstimate
            && estimatedFirstHSync.HasValue
            && double.IsFinite(resolution.UnalignedFirstHSyncLocation))
        {
            PreviousHSyncDifference =
                (resolution.UnalignedFirstHSyncLocation - estimatedFirstHSync.Value) / meanLineLength;
        }

        if (double.IsFinite(resolution.FirstHSyncLocation))
        {
            PreviousFirstHSyncReadLocation = spanStartSample;
            PreviousFirstHSyncLocation = resolution.FirstHSyncLocation;
        }

        PreviousDetectedFirstField = parity.IsFirstField;
    }

    private double? EstimateFirstHSyncFromPrevious(
        long spanStartSample,
        double meanLineLength,
        bool isFirstField)
    {
        if (!PreviousFirstHSyncLocation.HasValue
            || !PreviousFirstHSyncReadLocation.HasValue
            || PreviousFirstHSyncLocation.Value <= 0.0
            || meanLineLength <= 0.0)
        {
            return null;
        }

        IReadOnlyList<int> fieldLines = FieldLines;
        double currentFieldLines = fieldLines[isFirstField ? 0 : 1];
        double previousFieldLines = fieldLines[isFirstField ? 1 : 0];
        double estimatedFieldLines = FormatCatalog.ParentSystem(system) == "NTSC"
            ? previousFieldLines
            : currentFieldLines;
        double lastFieldOffsetLines =
            (PreviousFirstHSyncReadLocation.Value - spanStartSample) / meanLineLength;
        return Math.Round(
            (lastFieldOffsetLines
                + estimatedFieldLines
                + (PreviousFirstHSyncLocation.Value / meanLineLength))
            * meanLineLength,
            MidpointRounding.AwayFromZero);
    }

    internal Line0Resolution? TryEstimateLine0FromPrevious(
        IReadOnlyList<ClassifiedSyncPulse> classified,
        long spanStartSample,
        double meanLineLength,
        int currentFieldLines,
        bool isFirstField)
    {
        double? directPreviousLine0 = TryProjectCvbsPreviousLine0(
                decodeType,
                PreviousCvbsEndLineAbsoluteSample,
                spanStartSample)
            ?? TryProjectPalLaserDiscPreviousLine0(
                decodeType,
                system,
                PreviousLaserDiscPalEndLineAbsoluteSample,
                spanStartSample);
        if (directPreviousLine0.HasValue)
        {
            double projectedFirstHSyncLine = VBlankSyncResolver.FirstHSyncLine(
                system,
                numPulses,
                isFirstField);
            double projectedFirstHSync =
                directPreviousLine0.Value + (projectedFirstHSyncLine * meanLineLength);
            return new Line0Resolution(
                directPreviousLine0.Value,
                UsedFallback: false,
                ExpectedFirstField: null,
                ExpectedFirstFieldConfidence: 0,
                UsedPreviousEstimate: true,
                FirstHSyncLocation: projectedFirstHSync,
                UnalignedFirstHSyncLocation: projectedFirstHSync,
                InitialSyncConfidence: InitialLine0SyncConfidence(
                    hasStrongLocalEstimate: false,
                    hasNextEstimate: false));
        }

        double? estimatedFirstHSyncValue = EstimateFirstHSyncFromPrevious(
            spanStartSample,
            meanLineLength,
            isFirstField);
        if (!estimatedFirstHSyncValue.HasValue)
        {
            return null;
        }

        double firstHSyncLine = VBlankSyncResolver.FirstHSyncLine(
            system,
            numPulses,
            isFirstField);
        double estimatedFirstHSync = estimatedFirstHSyncValue.Value;
        if (PreviousHSyncDifference >= -0.5 && PreviousHSyncDifference <= 0.5)
        {
            estimatedFirstHSync += meanLineLength * PreviousHSyncDifference;
        }

        if (estimatedFirstHSync <= 0.0)
        {
            estimatedFirstHSync = classified.Count > 0 ? classified[0].Pulse.Start : 0.0;
        }

        double unalignedFirstHSync = Math.Round(
            estimatedFirstHSync,
            MidpointRounding.AwayFromZero);
        // The PAL CVBS prevfield candidate is a direct end-of-field projection;
        // snapping it again can move it to the neighboring half-line pulse.
        bool preservePreviousProjection = decodeType == "cvbs"
            && FormatCatalog.ParentSystem(system) == "PAL";
        double firstHSync = preservePreviousProjection
            ? unalignedFirstHSync
            : TbcLine0Consensus.AlignFirstHSyncToValidPulses(
                classified,
                unalignedFirstHSync,
                meanLineLength,
                firstHSyncLine,
                currentFieldLines);
        return new Line0Resolution(
            firstHSync - (firstHSyncLine * meanLineLength),
            UsedFallback: false,
            ExpectedFirstField: null,
            ExpectedFirstFieldConfidence: 0,
            UsedPreviousEstimate: true,
            FirstHSyncLocation: firstHSync,
            UnalignedFirstHSyncLocation: unalignedFirstHSync,
            InitialSyncConfidence: InitialLine0SyncConfidence(
                hasStrongLocalEstimate: false,
                hasNextEstimate: false));
    }

    internal static double? TryProjectCvbsPreviousLine0(
        string? decodeType,
        double? previousEndLineAbsoluteSample,
        long spanStartSample)
    {
        if (decodeType != "cvbs"
            || previousEndLineAbsoluteSample is not { } previousEnd
            || !double.IsFinite(previousEnd))
        {
            return null;
        }

        double line0Location = previousEnd - spanStartSample;
        return double.IsFinite(line0Location) ? line0Location : null;
    }

    internal static double? TryProjectPalLaserDiscPreviousLine0(
        string? decodeType,
        string system,
        double? previousEndLineAbsoluteSample,
        long spanStartSample)
    {
        if (decodeType != "ld"
            || FormatCatalog.ParentSystem(system) != "PAL"
            || previousEndLineAbsoluteSample is not { } previousEnd
            || !double.IsFinite(previousEnd))
        {
            return null;
        }

        double line0Location = previousEnd - spanStartSample;
        return double.IsFinite(line0Location) ? line0Location : null;
    }

    internal void RecordEndLine(long spanStartSample, LineLocationResult lineLocations, int fieldLineCount)
    {
        if (decodeType != "cvbs" && !(decodeType == "ld" && FormatCatalog.ParentSystem(system) == "PAL"))
        {
            return;
        }

        double? endLine = (uint)fieldLineCount < (uint)lineLocations.Locations.Length
            && double.IsFinite(lineLocations.Locations[fieldLineCount])
                ? spanStartSample + lineLocations.Locations[fieldLineCount]
                : null;
        if (decodeType == "cvbs")
        {
            PreviousCvbsEndLineAbsoluteSample = endLine;
        }
        else
        {
            PreviousLaserDiscPalEndLineAbsoluteSample = endLine;
        }
    }

    internal int InitialLine0SyncConfidence(
        bool hasStrongLocalEstimate,
        bool hasNextEstimate)
    {
        if (decodeType is not ("ld" or "cvbs"))
        {
            return 100;
        }

        bool hasPreviousEstimate = PreviousFirstHSyncLocation is > 0.0
            && PreviousSyncConfidence.HasValue;
        return ResolveLegacyLine0SyncConfidence(
            hasStrongLocalEstimate,
            hasNextEstimate,
            hasPreviousEstimate,
            PreviousSyncConfidence ?? 100);
    }

    internal static int ResolveLegacyLine0SyncConfidence(
        bool hasStrongLocalEstimate,
        bool hasNextEstimate,
        bool hasPreviousEstimate,
        int previousConfidence,
        int nextConfidence = 100)
    {
        if (hasStrongLocalEstimate && hasNextEstimate && hasPreviousEstimate)
        {
            return 100;
        }

        if (hasStrongLocalEstimate)
        {
            return 90;
        }

        if (hasPreviousEstimate)
        {
            return Math.Max(Math.Clamp(previousConfidence, 0, 100) - 10, 10);
        }

        return hasNextEstimate
            ? Math.Clamp(nextConfidence, 0, 100)
            : 100;
    }
}
