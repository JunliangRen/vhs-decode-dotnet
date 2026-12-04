namespace VHSDecode.Core.Decode;

internal static class TbcVitsMetricProjection
{
    internal static void AddRawMetric(Dictionary<string, double> metrics, string name, double value)
    {
        metrics[name] = value;
    }

    internal static IReadOnlyDictionary<string, double> RoundMetrics(
        IReadOnlyDictionary<string, double> metrics,
        bool verbose)
    {
        IEnumerable<string> names = verbose ? metrics.Keys : ["wSNR", "bPSNR"];
        var roundedMetrics = new Dictionary<string, double>();
        foreach (string name in names)
        {
            if (!metrics.TryGetValue(name, out double value))
            {
                continue;
            }

            double rounded = RoundMetadataFloat(value, MetricRoundingPlaces(name));
            if (double.IsFinite(rounded))
            {
                roundedMetrics[name] = rounded;
            }
        }

        return roundedMetrics;
    }

    private static int MetricRoundingPlaces(string name)
    {
        if (name.Contains("Ratio", StringComparison.Ordinal))
        {
            return 4;
        }

        return name.Contains("Burst", StringComparison.Ordinal) ? 3 : 1;
    }

    internal static double RoundMetadataFloat(double value, int places)
    {
        double scale = Math.Pow(10.0, places);
        return Math.Round(value * scale, MidpointRounding.ToEven) / scale;
    }
}
