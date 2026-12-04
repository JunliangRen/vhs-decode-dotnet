using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed partial class TbcHSyncEdgeRefiner
{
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
