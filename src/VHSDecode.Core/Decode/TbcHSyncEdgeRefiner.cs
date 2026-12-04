using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed partial class TbcHSyncEdgeRefiner(
    SyncAnalyzer syncAnalyzer,
    bool isPal,
    HSyncRefineOptions options,
    string? decodeType,
    UpstreamBehaviorProfile upstreamBehaviorProfile)
{
    internal LineLocationResult Refine(
        ReadOnlySpan<double> syncReference,
        LineLocationResult lineLocations,
        VideoOutputConverter converter,
        double detectedSyncThreshold)
    {
        double threshold = string.Equals(decodeType, "vhs", StringComparison.Ordinal)
            ? detectedSyncThreshold
            : converter.IreToHz(converter.VSyncIre / 2.0);
        int oneMicrosecond = Math.Max(1, (int)syncAnalyzer.SampleRateMHz);
        // Upstream keeps the search indices integral, but Current uses the
        // Cython float sample rate for measurement windows and tolerances.
        double windowSamplesPerMicrosecond = decodeType == "vhs"
            && upstreamBehaviorProfile == UpstreamBehaviorProfile.Current
            ? (double)(float)syncAnalyzer.SampleRateMHz
            : oneMicrosecond;
        int normalHSyncLength = Math.Max(1, (int)syncAnalyzer.UsecToSamples(syncAnalyzer.HSyncPulseUs));
        int searchCount = Math.Max(1, oneMicrosecond * 2);
        double[] refined = lineLocations.Locations.ToArray();
        bool[] filled = lineLocations.Filled.ToArray();
        double previousPorchLevel = -1.0;

        for (int line = 0; line < refined.Length; line++)
        {
            if (TbcHSyncRefiner.IsVSyncLine(line, isPal))
            {
                filled[line] = true;
                continue;
            }

            if (!double.IsFinite(refined[line]))
            {
                continue;
            }

            int searchStart = (int)Math.Round(refined[line] - oneMicrosecond, MidpointRounding.AwayFromZero);
            if (searchStart < 0 || searchStart >= syncReference.Length - 1)
            {
                continue;
            }

            double? crossing = PulseDetection.CalculateZeroCrossing(
                syncReference,
                searchStart,
                threshold,
                count: Math.Min(searchCount, syncReference.Length - searchStart - 1));
            double originalLocation = refined[line];
            double rightReferenceLocation = originalLocation;
            if (crossing.HasValue && !filled[line])
            {
                bool leftRefined = TryRefineLeftHSync(
                    syncReference,
                    searchStart,
                    crossing.Value,
                    windowSamplesPerMicrosecond,
                    previousPorchLevel,
                    converter,
                    out double refinedLocation,
                    out double porchLevel,
                    out bool preserveProvisionalLocation);
                if (leftRefined)
                {
                    refined[line] = refinedLocation;
                    rightReferenceLocation = refinedLocation;
                    filled[line] = lineLocations.Filled[line];
                    if (porchLevel > 0.0)
                    {
                        previousPorchLevel = porchLevel;
                    }
                }
                else
                {
                    filled[line] = true;
                    refined[line] = originalLocation;
                    if (preserveProvisionalLocation)
                    {
                        rightReferenceLocation = refinedLocation;
                    }
                }
            }
            else
            {
                filled[line] = true;
                refined[line] = originalLocation;
            }

            if (options.UseRightHSync
                && TryRefineFromRightHSync(
                    syncReference,
                    searchStart,
                    threshold,
                    normalHSyncLength,
                    oneMicrosecond,
                    windowSamplesPerMicrosecond,
                    rightReferenceLocation,
                    converter,
                    out double rightRefinedLocation,
                    out double rightPorchLevel))
            {
                refined[line] = rightRefinedLocation;
                filled[line] = false;
                if (rightPorchLevel > 0.0)
                {
                    previousPorchLevel = rightPorchLevel;
                }
            }
        }

        return new LineLocationResult(refined, filled);
    }

    internal LineLocationResult Refine(
        ReadOnlySpan<float> syncReference,
        LineLocationResult lineLocations,
        VideoOutputConverter converter,
        double detectedSyncThreshold)
    {
        int oneMicrosecond = Math.Max(1, (int)syncAnalyzer.SampleRateMHz);
        // Upstream keeps the search indices integral, but Current uses the
        // Cython float sample rate for measurement windows and tolerances.
        double windowSamplesPerMicrosecond = decodeType == "vhs"
            && upstreamBehaviorProfile == UpstreamBehaviorProfile.Current
            ? (double)(float)syncAnalyzer.SampleRateMHz
            : oneMicrosecond;
        int normalHSyncLength = Math.Max(1, (int)syncAnalyzer.UsecToSamples(syncAnalyzer.HSyncPulseUs));
        int searchCount = Math.Max(1, oneMicrosecond * 2);
        double[] refined = lineLocations.Locations.ToArray();
        bool[] filled = lineLocations.Filled.ToArray();
        double previousPorchLevel = -1.0;

        for (int line = 0; line < refined.Length; line++)
        {
            if (TbcHSyncRefiner.IsVSyncLine(line, isPal))
            {
                filled[line] = true;
                continue;
            }

            if (!double.IsFinite(refined[line]))
            {
                continue;
            }

            int searchStart = (int)Math.Round(
                refined[line] - oneMicrosecond,
                MidpointRounding.AwayFromZero);
            if (searchStart < 0 || searchStart >= syncReference.Length - 1)
            {
                continue;
            }

            double? crossing = PulseDetection.CalculateZeroCrossing(
                syncReference,
                searchStart,
                detectedSyncThreshold,
                count: Math.Min(searchCount, syncReference.Length - searchStart - 1));
            double originalLocation = refined[line];
            double rightReferenceLocation = originalLocation;
            if (crossing.HasValue && !filled[line])
            {
                bool leftRefined = TryRefineLeftHSync(
                    syncReference,
                    searchStart,
                    crossing.Value,
                    windowSamplesPerMicrosecond,
                    previousPorchLevel,
                    converter,
                    out double refinedLocation,
                    out double porchLevel,
                    out bool preserveProvisionalLocation);
                if (leftRefined)
                {
                    refined[line] = refinedLocation;
                    rightReferenceLocation = refinedLocation;
                    filled[line] = lineLocations.Filled[line];
                    if (porchLevel > 0.0)
                    {
                        previousPorchLevel = porchLevel;
                    }
                }
                else
                {
                    filled[line] = true;
                    refined[line] = originalLocation;
                    if (preserveProvisionalLocation)
                    {
                        rightReferenceLocation = refinedLocation;
                    }
                }
            }
            else
            {
                filled[line] = true;
                refined[line] = originalLocation;
            }

            if (options.UseRightHSync
                && TryRefineFromRightHSync(
                    syncReference,
                    searchStart,
                    detectedSyncThreshold,
                    normalHSyncLength,
                    oneMicrosecond,
                    windowSamplesPerMicrosecond,
                    rightReferenceLocation,
                    converter,
                    out double rightRefinedLocation,
                    out double rightPorchLevel))
            {
                refined[line] = rightRefinedLocation;
                filled[line] = false;
                if (rightPorchLevel > 0.0)
                {
                    previousPorchLevel = rightPorchLevel;
                }
            }
        }

        return new LineLocationResult(refined, filled);
    }
}
