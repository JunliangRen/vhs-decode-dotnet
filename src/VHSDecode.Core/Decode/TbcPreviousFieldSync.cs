using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;

namespace VHSDecode.Core.Decode;

// Computes candidate timing from the preceding field without mutating its history.
internal static class TbcPreviousFieldSync
{
    internal static double? EstimateFirstHSync(
        TbcFieldGeometry geometry,
        double? previousFirstHSyncLocation,
        long? previousFirstHSyncReadLocation,
        long spanStartSample,
        double meanLineLength,
        bool isFirstField)
    {
        if (!previousFirstHSyncLocation.HasValue
            || !previousFirstHSyncReadLocation.HasValue
            || previousFirstHSyncLocation.Value <= 0.0
            || meanLineLength <= 0.0)
        {
            return null;
        }

        double estimatedFieldLines = geometry.FieldLineCount(geometry.IsNtsc ? !isFirstField : isFirstField);
        double lastFieldOffsetLines =
            (previousFirstHSyncReadLocation.Value - spanStartSample) / meanLineLength;
        return Math.Round(
            (lastFieldOffsetLines
                + estimatedFieldLines
                + (previousFirstHSyncLocation.Value / meanLineLength))
            * meanLineLength,
            MidpointRounding.AwayFromZero);
    }

    internal static Line0Resolution? TryEstimateLine0(
        TbcFieldGeometry geometry,
        in TbcFieldSyncSnapshot previous,
        IReadOnlyList<ClassifiedSyncPulse> classified,
        long spanStartSample,
        double meanLineLength,
        int currentFieldLines,
        bool isFirstField)
    {
        double? directPreviousLine0 = TryProjectCvbsPreviousLine0(
                geometry.DecodeType,
                previous.PreviousCvbsEndLineAbsoluteSample,
                spanStartSample)
            ?? TryProjectPalLaserDiscPreviousLine0(
                geometry.DecodeType,
                geometry.System,
                previous.PreviousLaserDiscPalEndLineAbsoluteSample,
                spanStartSample);
        if (directPreviousLine0.HasValue)
        {
            double projectedFirstHSyncLine = VBlankSyncResolver.FirstHSyncLine(
                geometry.System,
                geometry.NumPulses,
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
                    geometry.DecodeType, previous.PreviousFirstHSyncLocation, previous.PreviousSyncConfidence,
                    hasStrongLocalEstimate: false,
                    hasNextEstimate: false));
        }

        double? estimatedFirstHSyncValue = EstimateFirstHSync(
            geometry, previous.PreviousFirstHSyncLocation, previous.PreviousFirstHSyncReadLocation,
            spanStartSample,
            meanLineLength,
            isFirstField);
        if (!estimatedFirstHSyncValue.HasValue)
        {
            return null;
        }

        double firstHSyncLine = VBlankSyncResolver.FirstHSyncLine(
            geometry.System,
            geometry.NumPulses,
            isFirstField);
        double estimatedFirstHSync = estimatedFirstHSyncValue.Value;
        if (previous.PreviousHSyncDifference >= -0.5 && previous.PreviousHSyncDifference <= 0.5)
        {
            estimatedFirstHSync += meanLineLength * previous.PreviousHSyncDifference;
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
        bool preservePreviousProjection = geometry.DecodeType == "cvbs" && geometry.IsPal;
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
                geometry.DecodeType, previous.PreviousFirstHSyncLocation, previous.PreviousSyncConfidence,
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

    internal static int InitialLine0SyncConfidence(
        string? decodeType,
        double? previousFirstHSyncLocation,
        int? previousSyncConfidence,
        bool hasStrongLocalEstimate,
        bool hasNextEstimate)
    {
        if (decodeType is not ("ld" or "cvbs"))
        {
            return 100;
        }

        bool hasPreviousEstimate = previousFirstHSyncLocation is > 0.0
            && previousSyncConfidence.HasValue;
        return ResolveLegacyLine0SyncConfidence(
            hasStrongLocalEstimate,
            hasNextEstimate,
            hasPreviousEstimate,
            previousSyncConfidence ?? 100);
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
