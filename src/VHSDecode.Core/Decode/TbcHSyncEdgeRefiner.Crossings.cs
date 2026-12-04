using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed partial class TbcHSyncEdgeRefiner
{
    private bool TryRefineFromRightHSync(
        ReadOnlySpan<double> syncReference,
        int leftSearchStart,
        double threshold,
        int normalHSyncLength,
        int oneMicrosecond,
        double windowSamplesPerMicrosecond,
        double referenceLocation,
        VideoOutputConverter converter,
        out double refinedLocation,
        out double porchLevel)
    {
        refinedLocation = 0.0;
        porchLevel = 0.0;
        int rightSearchStart = leftSearchStart + normalHSyncLength - oneMicrosecond;
        if (rightSearchStart < 0 || rightSearchStart >= syncReference.Length - 1)
        {
            return false;
        }

        // v0.4.0's VHS Cython path rejects a forced rising-edge search when
        // the search already starts above the threshold.
        if (syncReference[rightSearchStart] > threshold)
        {
            return false;
        }

        int rightSearchCount = Math.Max(1, normalHSyncLength * 2);
        double? rightCrossing = PulseDetection.CalculateZeroCrossing(
            syncReference,
            rightSearchStart,
            threshold,
            edge: 1,
            count: Math.Min(rightSearchCount, syncReference.Length - rightSearchStart - 1));
        if (!rightCrossing.HasValue)
        {
            return false;
        }

        if (!TryConfirmRightHSync(
                syncReference,
                rightSearchStart,
                rightCrossing.Value,
                normalHSyncLength,
                windowSamplesPerMicrosecond,
                converter,
                out porchLevel))
        {
            return false;
        }

        double sampleRateMHz = (float)syncAnalyzer.SampleRateMHz;
        double candidate = rightCrossing.Value
            - normalHSyncLength
            + (2.25 * (sampleRateMHz / 40.0));
        if (Math.Abs(candidate - referenceLocation) >= windowSamplesPerMicrosecond * 2.0)
        {
            return false;
        }

        refinedLocation = candidate;
        return true;
    }

    private bool TryRefineFromRightHSync(
        ReadOnlySpan<float> syncReference,
        int leftSearchStart,
        double threshold,
        int normalHSyncLength,
        int oneMicrosecond,
        double windowSamplesPerMicrosecond,
        double referenceLocation,
        VideoOutputConverter converter,
        out double refinedLocation,
        out double porchLevel)
    {
        refinedLocation = 0.0;
        porchLevel = 0.0;
        int rightSearchStart = leftSearchStart + normalHSyncLength - oneMicrosecond;
        if (rightSearchStart < 0 || rightSearchStart >= syncReference.Length - 1)
        {
            return false;
        }

        if (syncReference[rightSearchStart] > threshold)
        {
            return false;
        }

        int rightSearchCount = Math.Max(1, normalHSyncLength * 2);
        double? rightCrossing = PulseDetection.CalculateZeroCrossing(
            syncReference,
            rightSearchStart,
            threshold,
            edge: 1,
            count: Math.Min(rightSearchCount, syncReference.Length - rightSearchStart - 1));
        if (!rightCrossing.HasValue)
        {
            return false;
        }

        if (!TryConfirmRightHSync(
                syncReference,
                rightSearchStart,
                rightCrossing.Value,
                normalHSyncLength,
                windowSamplesPerMicrosecond,
                converter,
                out porchLevel))
        {
            return false;
        }

        double sampleRateMHz = (float)syncAnalyzer.SampleRateMHz;
        double candidate = rightCrossing.Value
            - normalHSyncLength
            + (2.25 * (sampleRateMHz / 40.0));
        if (Math.Abs(candidate - referenceLocation) >= windowSamplesPerMicrosecond * 2.0)
        {
            return false;
        }

        refinedLocation = candidate;
        return true;
    }

    private static bool TryRefineLeftHSync(
        ReadOnlySpan<double> syncReference,
        int searchStart,
        double crossing,
        double windowSamplesPerMicrosecond,
        double previousPorchLevel,
        VideoOutputConverter converter,
        out double refinedLocation,
        out double porchLevel,
        out bool preserveProvisionalLocation)
    {
        refinedLocation = crossing;
        porchLevel = 0.0;
        preserveProvisionalLocation = false;
        if (!HSyncAreaLooksValid(
                syncReference,
                crossing,
                windowSamplesPerMicrosecond,
                endUsec: 3.5,
                minimumIre: -65.0,
                maximumIre: 110.0,
                converter)
            || !TryMeanRange(
                syncReference,
                crossing + windowSamplesPerMicrosecond,
                crossing + (2.5 * windowSamplesPerMicrosecond),
                out double syncLevel))
        {
            return false;
        }

        // Release 4.0 leaves the initial crossing in the working array while a
        // failed midpoint refinement is evaluated against the right-edge candidate.
        preserveProvisionalLocation = true;

        // v0.4.0's Cython c_max starts at NaN, so its back-porch branch is unreachable.
        if (previousPorchLevel > 0.0)
        {
            porchLevel = previousPorchLevel;
        }
        else if (!TryMeanRange(
            syncReference,
            crossing - windowSamplesPerMicrosecond,
            crossing - (0.5 * windowSamplesPerMicrosecond),
            out porchLevel))
        {
            return false;
        }

        double midpoint = (porchLevel + syncLevel) / 2.0;
        double? refinedCrossing = PulseDetection.CalculateZeroCrossing(
            syncReference,
            searchStart,
            midpoint,
            count: Math.Min(400, syncReference.Length - searchStart - 1));
        if (!refinedCrossing.HasValue || Math.Abs(refinedCrossing.Value - crossing) >= windowSamplesPerMicrosecond / 2.0)
        {
            if (previousPorchLevel <= 0.0)
            {
                return false;
            }

            refinedCrossing = PulseDetection.CalculateZeroCrossing(
                syncReference,
                searchStart,
                (previousPorchLevel + syncLevel) / 2.0,
                count: Math.Min(400, syncReference.Length - searchStart - 1));
            if (!refinedCrossing.HasValue
                || Math.Abs(refinedCrossing.Value - crossing) >= windowSamplesPerMicrosecond / 2.0)
            {
                return false;
            }

            porchLevel = previousPorchLevel;
        }

        refinedLocation = refinedCrossing.Value;
        return true;
    }

    private static bool TryRefineLeftHSync(
        ReadOnlySpan<float> syncReference,
        int searchStart,
        double crossing,
        double windowSamplesPerMicrosecond,
        double previousPorchLevel,
        VideoOutputConverter converter,
        out double refinedLocation,
        out double porchLevel,
        out bool preserveProvisionalLocation)
    {
        refinedLocation = crossing;
        porchLevel = 0.0;
        preserveProvisionalLocation = false;
        if (!HSyncAreaLooksValid(
                syncReference,
                crossing,
                windowSamplesPerMicrosecond,
                endUsec: 3.5,
                minimumIre: -65.0,
                maximumIre: 110.0,
                converter)
            || !TryMeanRange(
                syncReference,
                crossing + windowSamplesPerMicrosecond,
                crossing + (2.5 * windowSamplesPerMicrosecond),
                out double syncLevel))
        {
            return false;
        }

        preserveProvisionalLocation = true;
        if (previousPorchLevel > 0.0)
        {
            porchLevel = previousPorchLevel;
        }
        else if (!TryMeanRange(
            syncReference,
            crossing - windowSamplesPerMicrosecond,
            crossing - (0.5 * windowSamplesPerMicrosecond),
            out porchLevel))
        {
            return false;
        }

        double midpoint = (porchLevel + syncLevel) / 2.0;
        double? refinedCrossing = PulseDetection.CalculateZeroCrossing(
            syncReference,
            searchStart,
            midpoint,
            count: Math.Min(400, syncReference.Length - searchStart - 1));
        if (!refinedCrossing.HasValue
            || Math.Abs(refinedCrossing.Value - crossing) >= windowSamplesPerMicrosecond / 2.0)
        {
            if (previousPorchLevel <= 0.0)
            {
                return false;
            }

            refinedCrossing = PulseDetection.CalculateZeroCrossing(
                syncReference,
                searchStart,
                (previousPorchLevel + syncLevel) / 2.0,
                count: Math.Min(400, syncReference.Length - searchStart - 1));
            if (!refinedCrossing.HasValue
                || Math.Abs(refinedCrossing.Value - crossing) >= windowSamplesPerMicrosecond / 2.0)
            {
                return false;
            }

            porchLevel = previousPorchLevel;
        }

        refinedLocation = refinedCrossing.Value;
        return true;
    }

    private static bool TryConfirmRightHSync(
        ReadOnlySpan<double> syncReference,
        int rightSearchStart,
        double rightCrossing,
        int normalHSyncLength,
        double windowSamplesPerMicrosecond,
        VideoOutputConverter converter,
        out double porchLevel)
    {
        porchLevel = 0.0;
        double rightDerivedStart = rightCrossing - normalHSyncLength;
        if (!HSyncAreaLooksValid(
                syncReference,
                rightDerivedStart,
                windowSamplesPerMicrosecond,
                endUsec: 8.0,
                minimumIre: -65.0,
                maximumIre: 30.0,
                converter)
            || !TryMeanRange(syncReference, rightDerivedStart + windowSamplesPerMicrosecond, rightDerivedStart + (2.5 * windowSamplesPerMicrosecond), out double syncLevel)
            || !TryMeanRange(
                syncReference,
                rightDerivedStart + normalHSyncLength + windowSamplesPerMicrosecond,
                rightDerivedStart + normalHSyncLength + (2.0 * windowSamplesPerMicrosecond),
                out porchLevel))
        {
            return false;
        }

        double midpoint = (porchLevel + syncLevel) / 2.0;
        double? refinedRightCrossing = PulseDetection.CalculateZeroCrossing(
            syncReference,
            rightSearchStart,
            midpoint,
            count: Math.Min(400, syncReference.Length - rightSearchStart - 1));
        return refinedRightCrossing.HasValue
            && Math.Abs(refinedRightCrossing.Value - rightCrossing) < windowSamplesPerMicrosecond / 2.0;
    }

    private static bool TryConfirmRightHSync(
        ReadOnlySpan<float> syncReference,
        int rightSearchStart,
        double rightCrossing,
        int normalHSyncLength,
        double windowSamplesPerMicrosecond,
        VideoOutputConverter converter,
        out double porchLevel)
    {
        porchLevel = 0.0;
        double rightDerivedStart = rightCrossing - normalHSyncLength;
        if (!HSyncAreaLooksValid(
                syncReference,
                rightDerivedStart,
                windowSamplesPerMicrosecond,
                endUsec: 8.0,
                minimumIre: -65.0,
                maximumIre: 30.0,
                converter)
            || !TryMeanRange(
                syncReference,
                rightDerivedStart + windowSamplesPerMicrosecond,
                rightDerivedStart + (2.5 * windowSamplesPerMicrosecond),
                out double syncLevel)
            || !TryMeanRange(
                syncReference,
                rightDerivedStart + normalHSyncLength + windowSamplesPerMicrosecond,
                rightDerivedStart + normalHSyncLength + (2.0 * windowSamplesPerMicrosecond),
                out porchLevel))
        {
            return false;
        }

        double midpoint = (porchLevel + syncLevel) / 2.0;
        double? refinedRightCrossing = PulseDetection.CalculateZeroCrossing(
            syncReference,
            rightSearchStart,
            midpoint,
            count: Math.Min(400, syncReference.Length - rightSearchStart - 1));
        return refinedRightCrossing.HasValue
            && Math.Abs(refinedRightCrossing.Value - rightCrossing) < windowSamplesPerMicrosecond / 2.0;
    }
}
