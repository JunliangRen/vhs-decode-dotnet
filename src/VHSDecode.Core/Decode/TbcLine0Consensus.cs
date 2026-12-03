using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;

namespace VHSDecode.Core.Decode;

internal static class TbcLine0Consensus
{
    internal static VBlankPulseGroup? FindValidVBlankGroup(
        TbcFieldGeometry geometry,
        IReadOnlyList<ClassifiedSyncPulse> classified,
        double meanLineLength,
        double? minimumEqualizing1Start = null)
    {
        double? minimum = minimumEqualizing1Start;
        while (true)
        {
            int blankLengthThreshold = string.Equals(geometry.DecodeType, "vhs", StringComparison.Ordinal)
                ? 9
                : 12;
            VBlankPulseGroup? group = VBlankSyncResolver.FindFirstGroup(
                classified,
                minimum,
                blankLengthThreshold);
            if (group is null)
            {
                return null;
            }

            if (ShouldRetainVBlankGroup(
                geometry.DecodeType,
                group,
                meanLineLength,
                geometry.NumPulses))
            {
                return group;
            }

            minimum = group.Equalizing1Start;
        }
    }

    internal static bool ShouldRetainVBlankGroup(
        string? decodeType,
        VBlankPulseGroup group,
        double meanLineLength,
        int numEqualizingPulses)
        => string.Equals(decodeType, "vhs", StringComparison.Ordinal)
            || VBlankSyncResolver.HasValidStateMachineTiming(
                group,
                meanLineLength,
                numEqualizingPulses);

    internal static Line0Resolution? TryResolveInitialPalSecondFieldLine0(
        string? decodeType,
        string system,
        bool hasPreviousSync,
        VBlankPulseGroup? firstVBlank,
        int numEqualizingPulses,
        double nominalLineLength,
        bool estimatedFirstField)
    {
        if (decodeType is not ("cvbs" or "ld") || hasPreviousSync || estimatedFirstField)
        {
            return null;
        }

        VBlankSyncEstimate? local = TryResolvePalDirectLocalVBlankEstimate(
            decodeType,
            system,
            firstVBlank,
            numEqualizingPulses,
            nominalLineLength,
            isFirstField: false);
        if (local is null)
        {
            return null;
        }

        return new Line0Resolution(
            local.Line0Location,
            UsedFallback: false,
            ExpectedFirstField: null,
            ExpectedFirstFieldConfidence: 0,
            FirstHSyncLocation: local.FirstHSyncLocation,
            UnalignedFirstHSyncLocation: local.UnalignedFirstHSyncLocation,
            InitialSyncConfidence: 90);
    }

    internal static VBlankSyncEstimate? TryResolvePalDirectLocalVBlankEstimate(
        string? decodeType,
        string system,
        VBlankPulseGroup? firstVBlank,
        int numEqualizingPulses,
        double nominalLineLength,
        bool isFirstField)
    {
        if (decodeType is not ("cvbs" or "ld")
            || FormatCatalog.ParentSystem(system) != "PAL"
            || firstVBlank?.VSyncStart is not { } vSyncStart)
        {
            return null;
        }

        double firstBoundaryLines = isFirstField ? 0.5 : 1.0;
        double line0Location = Math.Truncate(
            vSyncStart
            - (((numEqualizingPulses / 2.0) + firstBoundaryLines) * nominalLineLength));
        double firstHSyncLine = VBlankSyncResolver.FirstHSyncLine(
            system,
            numEqualizingPulses,
            isFirstField);
        double firstHSyncLocation = line0Location + (firstHSyncLine * nominalLineLength);
        return new VBlankSyncEstimate(
            line0Location,
            firstHSyncLocation,
            firstHSyncLine,
            ValidDistanceCount: 6,
            UnalignedFirstHSyncLocation: firstHSyncLocation);
    }

    internal static VBlankSyncEstimate? TryResolvePalLaserDiscNextVBlankEstimate(
        string? decodeType,
        string system,
        VBlankPulseGroup? nextVBlank,
        int numEqualizingPulses,
        double nominalLineLength,
        double meanLineLength,
        bool isFirstField,
        int currentFieldLines)
    {
        if (decodeType != "ld"
            || FormatCatalog.ParentSystem(system) != "PAL"
            || nextVBlank is null
            || !double.IsFinite(meanLineLength)
            || meanLineLength <= 0.0
            || currentFieldLines <= 0)
        {
            return null;
        }

        VBlankSyncEstimate? nextLocal = TryResolvePalDirectLocalVBlankEstimate(
            decodeType,
            system,
            nextVBlank,
            numEqualizingPulses,
            nominalLineLength,
            !isFirstField);
        if (nextLocal is null)
        {
            return null;
        }

        double line0Location = Math.Round(
            nextLocal.Line0Location - (currentFieldLines * meanLineLength),
            MidpointRounding.ToEven);
        double firstHSyncLine = VBlankSyncResolver.FirstHSyncLine(
            system,
            numEqualizingPulses,
            isFirstField);
        double firstHSyncLocation = line0Location + (firstHSyncLine * meanLineLength);
        return new VBlankSyncEstimate(
            line0Location,
            firstHSyncLocation,
            firstHSyncLine,
            nextLocal.ValidDistanceCount,
            UnalignedFirstHSyncLocation: firstHSyncLocation);
    }

    internal static VBlankSyncEstimate? SelectSingleVBlankEstimate(VBlankSyncConsensus? consensus, bool hasPreviousSync)
    {
        if (consensus is null)
        {
            return null;
        }

        int firstCount = consensus.First?.ValidDistanceCount ?? 0;
        int lastCount = consensus.Last?.ValidDistanceCount ?? 0;
        if (firstCount == 6 || (!hasPreviousSync && firstCount > lastCount))
        {
            return consensus.First;
        }

        if (lastCount == 6 || (!hasPreviousSync && lastCount > firstCount))
        {
            return consensus.Last;
        }

        return null;
    }

    internal static bool UsesLegacyThreeWayLine0Consensus(string? decodeType)
        => !string.Equals(decodeType, "vhs", StringComparison.Ordinal);

    internal static bool UsesTransitionVBlankConsensus(string? decodeType)
        => string.Equals(decodeType, "vhs", StringComparison.Ordinal);

    internal static Line0Resolution SelectLegacyThreeWayLine0Consensus(
        VBlankSyncEstimate first,
        VBlankSyncEstimate next,
        Line0Resolution previous)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(previous);

        var candidates = new (double Location, int Source)[]
        {
            (first.Line0Location, 0),
            (next.Line0Location, 1),
            (previous.Location, 2)
        };
        Array.Sort(candidates, static (left, right) =>
        {
            int locationOrder = left.Location.CompareTo(right.Location);
            return locationOrder != 0
                ? locationOrder
                : left.Source.CompareTo(right.Source);
        });

        return candidates[1].Source switch
        {
            0 => FromVBlankEstimate(first),
            1 => FromVBlankEstimate(next),
            _ => previous with
            {
                UsedFallback = false,
                ExpectedFirstField = null,
                ExpectedFirstFieldConfidence = 0,
                UsedPreviousEstimate = false,
                InitialSyncConfidence = 100
            }
        };

        static Line0Resolution FromVBlankEstimate(VBlankSyncEstimate estimate) => new(
            estimate.Line0Location,
            UsedFallback: false,
            ExpectedFirstField: null,
            ExpectedFirstFieldConfidence: 0,
            UsedPreviousEstimate: false,
            FirstHSyncLocation: estimate.FirstHSyncLocation,
            UnalignedFirstHSyncLocation: estimate.UnalignedFirstHSyncLocation,
            InitialSyncConfidence: 100);
    }

    internal static double AlignFirstHSyncToValidPulses(
        IReadOnlyList<ClassifiedSyncPulse> classified,
        double firstHSyncLocation,
        double meanLineLength,
        double firstHSyncLine,
        int currentFieldLines)
    {
        double hSyncOffset = 0.0;
        int hSyncCount = 0;
        foreach (ClassifiedSyncPulse pulse in classified)
        {
            if (pulse.Kind != SyncPulseKind.HSync || !pulse.InOrder)
            {
                continue;
            }

            double line = ((pulse.Pulse.Start - firstHSyncLocation) / meanLineLength) + firstHSyncLine;
            int roundedLine = (int)Math.Round(line, MidpointRounding.AwayFromZero);
            if (roundedLine > currentFieldLines)
            {
                break;
            }

            if (roundedLine >= firstHSyncLine)
            {
                hSyncOffset += firstHSyncLocation
                    + (meanLineLength * (roundedLine - firstHSyncLine))
                    - pulse.Pulse.Start;
                hSyncCount++;
            }
        }

        return hSyncCount > 0
            ? firstHSyncLocation - (hSyncOffset / hSyncCount)
            : firstHSyncLocation;
    }
}
