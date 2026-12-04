using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal readonly struct LaserDiscHSyncRefiner(double sampleRateMHz, bool isPal)
{
    internal LineLocationResult Refine(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        VideoOutputConverter converter,
        bool parallelizeLines)
    {
        if (span.VideoLowPass is not { Length: > 0 } syncReference
            || syncReference.Length != span.Video.Length)
        {
            return lineLocations;
        }

        double threshold = converter.IreToHz(converter.VSyncIre / 2.0);
        int searchCount = Math.Max(1, (int)(sampleRateMHz * 2.0));
        var refined = lineLocations.Locations.ToArray();
        var filled = lineLocations.Filled.ToArray();
        // Only the stock NTSC line window uses the four-range scheduler.
        if (parallelizeLines && refined.Length == 273 && filled.Length == 273)
        {
            RefineParallel(
                syncReference, refined, filled, sampleRateMHz, threshold, searchCount, isPal, converter);
        }
        else
        {
            RefineRange(
                syncReference, refined, filled, 0, refined.Length,
                sampleRateMHz, threshold, searchCount, isPal, converter);
        }

        return new LineLocationResult(refined, filled);
    }

    private static void RefineParallel(
        double[] syncReference,
        double[] refined,
        bool[] filled,
        double sampleRateMHz,
        double threshold,
        int searchCount,
        bool isPal,
        VideoOutputConverter converter)
    {
        LaserDiscLineRanges.Run(refined.Length, (start, end) =>
            RefineRange(
                syncReference, refined, filled, start, end,
                sampleRateMHz, threshold, searchCount, isPal, converter));
    }

    private static void RefineRange(
        ReadOnlySpan<double> syncReference,
        double[] refined,
        bool[] filled,
        int start,
        int end,
        double sampleRateMHz,
        double threshold,
        int searchCount,
        bool isPal,
        VideoOutputConverter converter)
    {
        for (int line = start; line < end; line++)
        {
            if (TbcHSyncRefiner.IsVSyncLine(line, isPal))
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
}
