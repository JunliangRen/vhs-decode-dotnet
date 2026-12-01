using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

public sealed record HSyncRefineOptions(bool Enabled, bool UseRightHSync)
{
    public static HSyncRefineOptions Default { get; } = new(true, true);

    public static HSyncRefineOptions LeftOnly { get; } = new(true, false);

    public static HSyncRefineOptions Disabled { get; } = new(false, false);
}

internal sealed class TbcHSyncRefiner(
    SyncAnalyzer syncAnalyzer,
    string system,
    HSyncRefineOptions options,
    string? decodeType,
    UpstreamBehaviorProfile upstreamBehaviorProfile,
    bool useApproxFloat32Sync)
{
    internal bool Enabled => options.Enabled;

    internal LineLocationResult Refine(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        VideoOutputConverter converter,
        double detectedSyncThreshold,
        bool parallelizeLaserDiscLines = false)
    {
        if (parallelizeLaserDiscLines)
        {
            return RefineLaserDiscLineLocationsFromHSyncParallel(span, lineLocations, converter);
        }

        if (string.Equals(decodeType, "ld", StringComparison.Ordinal))
        {
            return RefineLaserDiscLineLocationsFromHSync(span, lineLocations, converter);
        }

        if (useApproxFloat32Sync)
        {
            if (!options.Enabled)
            {
                return lineLocations;
            }

            float[] float32SyncReference = span.VideoLowPassFloat32
                ?? throw new InvalidOperationException(
                    "The aggressive Approx sync contract did not provide a float32 low-pass field buffer.");
            if (float32SyncReference.Length != span.SampleCount)
            {
                throw new InvalidOperationException(
                    "The aggressive Approx float32 HSync buffer length did not match the decoded field span.");
            }

            return RefineLineLocationsFromHSyncFloat32(
                float32SyncReference,
                lineLocations,
                converter,
                detectedSyncThreshold);
        }

        if (!options.Enabled
            || span.VideoLowPass is not { Length: > 0 } syncReference
            || syncReference.Length != span.Video.Length)
        {
            return lineLocations;
        }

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
            if (IsVSyncLine(line))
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

    private LineLocationResult RefineLineLocationsFromHSyncFloat32(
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
            if (IsVSyncLine(line))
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

    private LineLocationResult RefineLaserDiscLineLocationsFromHSync(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        VideoOutputConverter converter)
    {
        if (span.VideoLowPass is not { Length: > 0 } syncReference
            || syncReference.Length != span.Video.Length)
        {
            return lineLocations;
        }

        double sampleRateMHz = syncAnalyzer.SampleRateMHz;
        double threshold = converter.IreToHz(converter.VSyncIre / 2.0);
        int searchCount = Math.Max(1, (int)(sampleRateMHz * 2.0));
        var refined = lineLocations.Locations.ToArray();
        var filled = lineLocations.Filled.ToArray();
        for (int line = 0; line < refined.Length; line++)
        {
            if (IsVSyncLine(line))
            {
                filled[line] = true;
                continue;
            }

            double originalLocation = refined[line];
            int searchStart = (int)(originalLocation - sampleRateMHz);
            double? crossing = searchStart >= 0 && searchStart < syncReference.Length
                ? PulseDetection.CalculateZeroCrossing(
                    syncReference,
                    searchStart,
                    threshold,
                    count: Math.Min(searchCount, syncReference.Length - searchStart - 1))
                : null;
            if (!crossing.HasValue || filled[line])
            {
                filled[line] = true;
                refined[line] = originalLocation;
                continue;
            }

            refined[line] = crossing.Value;
            if (!LaserDiscHSyncAreaLooksValid(syncReference, crossing.Value, sampleRateMHz, converter)
                || !TryTruncatedMedianRange(
                    syncReference,
                    crossing.Value + (8.0 * sampleRateMHz),
                    crossing.Value + (9.0 * sampleRateMHz),
                    out double porchLevel)
                || !TryTruncatedMedianRange(
                    syncReference,
                    crossing.Value + sampleRateMHz,
                    crossing.Value + (2.5 * sampleRateMHz),
                    out double syncLevel))
            {
                filled[line] = true;
                refined[line] = originalLocation;
                continue;
            }

            double? refinedCrossing = PulseDetection.CalculateZeroCrossing(
                syncReference,
                searchStart,
                (porchLevel + syncLevel) / 2.0,
                count: Math.Min(400, syncReference.Length - searchStart - 1));
            if (refinedCrossing.HasValue
                && Math.Abs(refinedCrossing.Value - crossing.Value) < sampleRateMHz / 2.0)
            {
                refined[line] = refinedCrossing.Value;
            }
            else
            {
                filled[line] = true;
                refined[line] = originalLocation;
            }
        }

        return new LineLocationResult(refined, filled);
    }

    private LineLocationResult RefineLaserDiscLineLocationsFromHSyncParallel(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        VideoOutputConverter converter)
    {
        if (lineLocations.Locations.Length != 273 || lineLocations.Filled.Length != 273
            || span.VideoLowPass is not { Length: > 0 } syncReference
            || syncReference.Length != span.Video.Length)
        {
            return RefineLaserDiscLineLocationsFromHSync(span, lineLocations, converter);
        }

        double sampleRateMHz = syncAnalyzer.SampleRateMHz;
        double threshold = converter.IreToHz(converter.VSyncIre / 2.0);
        int searchCount = Math.Max(1, (int)(sampleRateMHz * 2.0));
        var refined = lineLocations.Locations.ToArray();
        var filled = lineLocations.Filled.ToArray();
        LaserDiscLineRanges.Run(refined.Length, (start, end) =>
        {
            for (int line = start; line < end; line++)
            {
                if (IsVSyncLine(line))
                {
                    filled[line] = true;
                    continue;
                }

                double originalLocation = refined[line];
                int searchStart = (int)(originalLocation - sampleRateMHz);
                double? crossing = searchStart >= 0 && searchStart < syncReference.Length
                    ? PulseDetection.CalculateZeroCrossing(
                        syncReference,
                        searchStart,
                        threshold,
                        count: Math.Min(searchCount, syncReference.Length - searchStart - 1))
                    : null;
                if (!crossing.HasValue || filled[line])
                {
                    filled[line] = true;
                    refined[line] = originalLocation;
                    continue;
                }

                refined[line] = crossing.Value;
                if (!LaserDiscHSyncAreaLooksValid(syncReference, crossing.Value, sampleRateMHz, converter)
                    || !TryTruncatedMedianRange(
                        syncReference,
                        crossing.Value + (8.0 * sampleRateMHz),
                        crossing.Value + (9.0 * sampleRateMHz),
                        out double porchLevel)
                    || !TryTruncatedMedianRange(
                        syncReference,
                        crossing.Value + sampleRateMHz,
                        crossing.Value + (2.5 * sampleRateMHz),
                        out double syncLevel))
                {
                    filled[line] = true;
                    refined[line] = originalLocation;
                    continue;
                }

                double? refinedCrossing = PulseDetection.CalculateZeroCrossing(
                    syncReference,
                    searchStart,
                    (porchLevel + syncLevel) / 2.0,
                    count: Math.Min(400, syncReference.Length - searchStart - 1));
                if (refinedCrossing.HasValue
                    && Math.Abs(refinedCrossing.Value - crossing.Value) < sampleRateMHz / 2.0)
                {
                    refined[line] = refinedCrossing.Value;
                }
                else
                {
                    filled[line] = true;
                    refined[line] = originalLocation;
                }
            }
        });

        return new LineLocationResult(refined, filled);
    }

    private static bool LaserDiscHSyncAreaLooksValid(
        ReadOnlySpan<double> source,
        double crossing,
        double sampleRateMHz,
        VideoOutputConverter converter)
    {
        int start = Math.Clamp((int)(crossing - (0.75 * sampleRateMHz)), 0, source.Length);
        int end = Math.Clamp((int)(crossing + (8.0 * sampleRateMHz)), start, source.Length);
        if (end <= start)
        {
            return false;
        }

        double minimum = double.PositiveInfinity;
        double maximum = double.NegativeInfinity;
        for (int i = start; i < end; i++)
        {
            minimum = Math.Min(minimum, source[i]);
            maximum = Math.Max(maximum, source[i]);
        }

        return minimum >= converter.IreToHz(-55.0)
            && maximum <= converter.IreToHz(30.0);
    }

    private static bool TryTruncatedMedianRange(
        ReadOnlySpan<double> source,
        double start,
        double end,
        out double median)
    {
        int startIndex = Math.Clamp((int)start, 0, source.Length);
        int endIndex = Math.Clamp((int)end, startIndex, source.Length);
        if (endIndex <= startIndex)
        {
            median = 0.0;
            return false;
        }

        median = NumbaReduction.MedianFloat32(source[startIndex..endIndex]);
        return true;
    }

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

    private bool IsVSyncLine(int line)
    {
        return (line >= 3 && line <= 6)
            || (FormatCatalog.ParentSystem(system) == "PAL" && line >= 1 && line <= 2);
    }

    private static bool HSyncAreaLooksValid(
        ReadOnlySpan<double> syncReference,
        double crossing,
        double windowSamplesPerMicrosecond,
        double endUsec,
        double minimumIre,
        double maximumIre,
        VideoOutputConverter converter)
    {
        int start = Math.Clamp(
            (int)Math.Round(crossing - (0.75 * windowSamplesPerMicrosecond), MidpointRounding.AwayFromZero),
            0,
            syncReference.Length);
        int end = Math.Clamp(
            (int)Math.Round(crossing + (endUsec * windowSamplesPerMicrosecond), MidpointRounding.AwayFromZero),
            start,
            syncReference.Length);
        if (end <= start)
        {
            return false;
        }

        double minimum = double.PositiveInfinity;
        double maximum = double.NegativeInfinity;
        for (int i = start; i < end; i++)
        {
            minimum = Math.Min(minimum, syncReference[i]);
            maximum = Math.Max(maximum, syncReference[i]);
        }

        return minimum >= converter.IreToHz(minimumIre)
            && maximum <= converter.IreToHz(maximumIre);
    }

    private static bool HSyncAreaLooksValid(
        ReadOnlySpan<float> syncReference,
        double crossing,
        double windowSamplesPerMicrosecond,
        double endUsec,
        double minimumIre,
        double maximumIre,
        VideoOutputConverter converter)
    {
        int start = Math.Clamp(
            (int)Math.Round(crossing - (0.75 * windowSamplesPerMicrosecond), MidpointRounding.AwayFromZero),
            0,
            syncReference.Length);
        int end = Math.Clamp(
            (int)Math.Round(crossing + (endUsec * windowSamplesPerMicrosecond), MidpointRounding.AwayFromZero),
            start,
            syncReference.Length);
        if (end <= start)
        {
            return false;
        }

        double minimum = double.PositiveInfinity;
        double maximum = double.NegativeInfinity;
        for (int i = start; i < end; i++)
        {
            minimum = Math.Min(minimum, syncReference[i]);
            maximum = Math.Max(maximum, syncReference[i]);
        }

        return minimum >= converter.IreToHz(minimumIre)
            && maximum <= converter.IreToHz(maximumIre);
    }

    private static bool TryMeanRange(
        ReadOnlySpan<double> source,
        double start,
        double end,
        out double mean)
    {
        int startIndex = Math.Clamp((int)Math.Round(start, MidpointRounding.AwayFromZero), 0, source.Length);
        int endIndex = Math.Clamp((int)Math.Round(end, MidpointRounding.AwayFromZero), startIndex, source.Length);
        if (endIndex <= startIndex)
        {
            mean = 0.0;
            return false;
        }

        double sum = 0.0;
        for (int i = startIndex; i < endIndex; i++)
        {
            sum += source[i];
        }

        mean = sum / (endIndex - startIndex);
        return true;
    }

    private static bool TryMeanRange(
        ReadOnlySpan<float> source,
        double start,
        double end,
        out double mean)
    {
        int startIndex = Math.Clamp(
            (int)Math.Round(start, MidpointRounding.AwayFromZero),
            0,
            source.Length);
        int endIndex = Math.Clamp(
            (int)Math.Round(end, MidpointRounding.AwayFromZero),
            startIndex,
            source.Length);
        if (endIndex <= startIndex)
        {
            mean = 0.0;
            return false;
        }

        double sum = 0.0;
        for (int i = startIndex; i < endIndex; i++)
        {
            sum += source[i];
        }

        mean = sum / (endIndex - startIndex);
        return true;
    }
}
