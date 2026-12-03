using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal sealed class TbcFieldReadPosition(
    TbcFieldGeometry geometry,
    double nominalLineLength,
    int inputBlockCutSamples,
    bool useCvbsReceiver)
{
    internal double NextOffsetSamples(
        IReadOnlyList<ClassifiedSyncPulse> classified,
        IReadOnlyList<double> lineLocations,
        double firstHSyncLocation,
        double line0Location,
        double meanLineLength,
        int currentFieldLines,
        bool isFirstField)
    {
        if (useCvbsReceiver)
        {
            // Leave a consistent lead-in for the following vertical interval.
            // A spurious broad pulse later in this span must not move the read.
            return Math.Max(1, line0Location + (currentFieldLines - 13) * meanLineLength + inputBlockCutSamples);
        }
        if (string.Equals(geometry.DecodeType, "vhs", StringComparison.Ordinal)
            && double.IsFinite(firstHSyncLocation))
        {
            double fromResolvedVBlank = ComputeVhsNextFieldOffsetSamples(
                geometry.System,
                geometry.NumPulses,
                isFirstField,
                currentFieldLines,
                meanLineLength,
                firstHSyncLocation,
                nominalLineLength,
                inputBlockCutSamples);
            if (double.IsFinite(fromResolvedVBlank) && fromResolvedVBlank > 0.0)
            {
                return fromResolvedVBlank;
            }
        }

        double? nextVBlankLine0 = FindNextVBlankLine0(classified, line0Location, meanLineLength);
        if (nextVBlankLine0.HasValue)
        {
            double fromVBlank = nextVBlankLine0.Value
                - (8.0 * nominalLineLength)
                + inputBlockCutSamples;
            if (double.IsFinite(fromVBlank) && fromVBlank > 0.0)
            {
                return fromVBlank;
            }
        }

        int fallbackLine = Math.Max(0, geometry.OutputLineCount - 7);
        if (lineLocations.Count > fallbackLine)
        {
            double fromLineLocations = lineLocations[fallbackLine];
            if (double.IsFinite(fromLineLocations) && fromLineLocations > 0.0)
            {
                return fromLineLocations + inputBlockCutSamples;
            }
        }

        return Math.Max(
            1.0,
            line0Location + (fallbackLine * meanLineLength) + inputBlockCutSamples);
    }

    internal static double ComputeVhsNextFieldOffsetSamples(
        string system,
        int numEqualizingPulses,
        bool isFirstField,
        int currentFieldLines,
        double meanLineLength,
        double firstHSyncLocation,
        double nominalLineLength,
        int inputBlockCutSamples)
    {
        if (!double.IsFinite(nominalLineLength) || nominalLineLength <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(nominalLineLength));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(inputBlockCutSamples);
        double nextFieldLocation = VBlankSyncResolver.NextFieldLocation(
            system,
            numEqualizingPulses,
            isFirstField,
            currentFieldLines,
            meanLineLength,
            firstHSyncLocation);
        return nextFieldLocation
            - (8.0 * nominalLineLength)
            + inputBlockCutSamples;
    }

    private double? FindNextVBlankLine0(
        IReadOnlyList<ClassifiedSyncPulse> classified,
        double line0Location,
        double meanLineLength)
    {
        VBlankPulseGroup? group = FindNextVBlankGroup(classified, line0Location, meanLineLength);
        if (group is null)
        {
            return null;
        }

        double firstLocation;
        int pulseType;
        if (group.VSyncStart.HasValue)
        {
            firstLocation = group.VSyncStart.Value;
            pulseType = (int)SyncPulseKind.VSync;
        }
        else
        {
            firstLocation = group.Equalizing1Start;
            pulseType = (int)SyncPulseKind.Equalizing;
        }

        double inputLineLength = nominalLineLength;
        double distanceFromLine1 = ((pulseType - 1) * geometry.NumPulses) * 0.5;
        double distanceFromPreviousHSync = (firstLocation - group.PreviousHSync) / inputLineLength;
        long halfLineDistance = checked((long)Math.Round(
            distanceFromPreviousHSync * 2.0,
            MidpointRounding.ToEven));

        bool isPal = geometry.IsPal;
        bool firstField = (halfLineDistance & 1L) == (isPal ? 1L : 0L);
        if ((((long)(distanceFromLine1 * 2.0)) & 1L) != 0L)
        {
            firstField = !firstField;
        }

        double equalizingGap = isPal
            ? firstField ? 0.5 : 1.0
            : firstField ? 1.0 : 0.5;
        return Math.Truncate(
            firstLocation - ((equalizingGap + distanceFromLine1) * inputLineLength));
    }

    internal double? FindNextVBlankEqualizing1(
        IReadOnlyList<ClassifiedSyncPulse> classified,
        double line0Location,
        double meanLineLength)
        => FindNextVBlankGroup(classified, line0Location, meanLineLength)?.Equalizing1Start;

    private VBlankPulseGroup? FindNextVBlankGroup(
        IReadOnlyList<ClassifiedSyncPulse> classified,
        double line0Location,
        double meanLineLength)
        => TbcLine0Consensus.FindValidVBlankGroup(
            geometry, classified, meanLineLength, line0Location + (40.0 * meanLineLength));
}
