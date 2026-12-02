using static VHSDecode.Core.HiFi.BetaHiFiRfGeometry;

namespace VHSDecode.Core.HiFi;

internal static class BetaHiFiHeadTiming
{
    private const double FieldRate = 60_000.0 / 1001;

    internal static bool[] HeadsFromPower(BetaHiFiIqBlock block, BetaHiFiRfCalibration calibration)
    {
        bool[] coarse = CoarseHeads(block.Power, calibration.DominanceMidpointDb);
        if (!calibration.TimingAnchorUsable || coarse.Length == 0)
        {
            return coarse;
        }

        bool anchorA = calibration.TimingAnchorGroup == "A";
        double[] confidence = Confidence(block.InstantPower, calibration.CarrierReferencePower, anchorA);
        int[] edges = Edges(coarse);
        var refined = new List<int>(edges.Length);
        foreach (int edge in edges)
        {
            int lower = Math.Max(1, edge - 300);
            int upper = Math.Min(coarse.Length - 1, edge + 301);
            bool desiredOn = coarse[edge] == anchorA;
            int nearest = edge;
            int distance = int.MaxValue;
            int runStart = -1;
            for (int i = lower; i <= upper; i++)
            {
                bool desired = i < upper && (confidence[i] >= calibration.TimingAnchorThresholdDb) == desiredOn;
                if (desired && runStart < 0)
                {
                    runStart = i;
                }
                else if (!desired && runStart >= 0)
                {
                    if (runStart > lower && i - runStart >= 10 && Math.Abs(runStart - edge) < distance)
                    {
                        nearest = runStart;
                        distance = Math.Abs(runStart - edge);
                    }

                    runStart = -1;
                }
            }

            if (refined.Count > 0 && nearest <= refined[^1])
            {
                nearest = edge;
            }

            refined.Add(nearest);
        }

        var mask = new bool[coarse.Length];
        int previous = 0;
        bool state = coarse[0];
        foreach (int edge in refined)
        {
            Array.Fill(mask, state, previous, edge - previous);
            previous = edge;
            state = !state;
        }

        Array.Fill(mask, state, previous, mask.Length - previous);
        return mask;
    }

    internal static bool[] CoarseHeads(double[][] power, double midpoint)
    {
        double[] dominance = Dominance(power);
        for (int i = 0; i < dominance.Length; i++)
        {
            dominance[i] -= midpoint;
        }

        var candidates = new List<(int Start, int Sign)>();
        int start = 0;
        int Strength(double value) => value >= 3 ? 1 : value <= -3 ? -1 : 0;
        while (start < dominance.Length)
        {
            int sign = Strength(dominance[start]);
            int end = start + 1;
            while (end < dominance.Length && Strength(dominance[end]) == sign)
            {
                end++;
            }

            if (sign != 0 && end - start >= 75)
            {
                candidates.Add((start, sign));
            }

            start = end;
        }

        var selected = new bool[dominance.Length];
        if (selected.Length == 0)
        {
            return selected;
        }

        bool current = candidates.Count > 0 ? candidates[0].Sign > 0 : Quantile(dominance, .5) > 0;
        int last = 0;
        foreach ((int candidate, int sign) in candidates)
        {
            bool incoming = sign > 0;
            if (incoming == current)
            {
                continue;
            }

            int lower = Math.Max(last + 1, candidate - 250);
            int edge = candidate;
            for (int i = candidate; i >= Math.Max(1, lower); i--)
            {
                bool crossing = incoming ? dominance[i - 1] <= 0 && dominance[i] > 0 : dominance[i - 1] >= 0 && dominance[i] < 0;
                if (crossing)
                {
                    edge = i;
                    break;
                }
            }

            if (last > 0 && edge - last < .5 * IqRate / FieldRate)
            {
                continue;
            }

            Array.Fill(selected, current, last, edge - last);
            last = edge;
            current = incoming;
        }

        Array.Fill(selected, current, last, selected.Length - last);
        return selected;
    }

    internal static double[] Dominance(double[][] power)
    {
        int count = power[0].Length;
        var output = new double[count];
        for (int i = 0; i < count; i++)
        {
            output[i] = (Math.Log(Math.Max(power[0][i], FloatTiny)) + Math.Log(Math.Max(power[2][i], FloatTiny)) -
                Math.Log(Math.Max(power[1][i], FloatTiny)) - Math.Log(Math.Max(power[3][i], FloatTiny))) * (5 / Math.Log(10));
        }

        return output;
    }

    internal static double[] Confidence(float[][] instant, double[] reference, bool groupA)
    {
        int count = instant[0].Length;
        var output = new double[count];
        Span<float> median = stackalloc float[5];
        foreach (int branch in groupA ? new[] { 0, 2 } : new[] { 1, 3 })
        {
            for (int i = 0; i < count; i++)
            {
                for (int j = -2; j <= 2; j++)
                {
                    median[j + 2] = instant[branch][Math.Clamp(i + j, 0, count - 1)];
                }

                median.Sort();
                output[i] += 5 * Math.Log10(Math.Max(median[2], 1e-30) / reference[branch]);
            }
        }

        return output;
    }

    internal static int[] Edges(bool[] heads)
    {
        var edges = new List<int>();
        for (int i = 1; i < heads.Length; i++)
        {
            if (heads[i] != heads[i - 1])
            {
                edges.Add(i);
            }
        }

        return edges.ToArray();
    }

    internal static double Quantile(double[] values, double quantile)
    {
        if (values.Length == 0)
        {
            throw new InvalidDataException("Insufficient reliable Beta HiFi samples for calibration.");
        }

        Array.Sort(values);
        double position = (values.Length - 1) * quantile;
        int lower = (int)position;
        int upper = Math.Min(lower + 1, values.Length - 1);
        return values[lower] + (values[upper] - values[lower]) * (position - lower);
    }

    internal static void ValidateHeadCadence(int[] edges)
    {
        if (edges.Length < 8)
        {
            throw new InvalidDataException("Insufficient alternating Beta HiFi head switches for capture calibration.");
        }

        double expected = IqRate / FieldRate;
        int regular = Enumerable.Range(1, edges.Length - 1).Count(i => Math.Abs((edges[i] - edges[i - 1]) / expected - 1) <= .2);
        if (regular < .7 * (edges.Length - 1))
        {
            throw new InvalidDataException("RF power changes do not follow the expected NTSC Beta HiFi head cadence.");
        }
    }
}
