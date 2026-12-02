using static VHSDecode.Core.HiFi.BetaHiFiRfGeometry;
using static VHSDecode.Core.HiFi.BetaHiFiHeadTiming;

namespace VHSDecode.Core.HiFi;

internal readonly record struct BetaHiFiGap(int Left, int Right, int Events);

internal sealed record BetaHiFiRfCalibration(
    double DominanceMidpointDb,
    double DominanceP10Db,
    double DominanceP90Db,
    double[] CarrierReferencePower,
    string TimingAnchorGroup,
    double TimingAnchorThresholdDb,
    bool TimingAnchorUsable,
    BetaHiFiGap AToBGap,
    BetaHiFiGap BToAGap,
    int CalibrationSwitchCount,
    double HeadAFraction);

/// <summary>Capture-local calibration learned once from the initial RF windows.</summary>
internal static class BetaHiFiRfCalibrator
{
    internal static BetaHiFiRfCalibration Calibrate(
        IReadOnlyList<BetaHiFiIqBlock> blocks,
        IReadOnlyList<int> emitRfSamples,
        BetaHiFiRfGeometry geometry,
        BetaHiFiHeadRepair repair)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(emitRfSamples);
        if (blocks.Count == 0 || blocks.Count != emitRfSamples.Count)
        {
            throw new ArgumentException("Calibration requires matching IQ blocks and central RF counts.");
        }

        int count = 0;
        var lengths = new int[blocks.Count];
        for (int b = 0; b < blocks.Count; b++)
        {
            ValidateBlock(blocks[b]);
            geometry.ValidateEmission(blocks[b], emitRfSamples[b]);
            lengths[b] = Math.Min(checked((int)Math.Round(emitRfSamples[b] * (IqRate / geometry.InputRateHz))), 6 * IqRate - count);
            count += lengths[b];
        }

        if (count < IqRate / 4)
        {
            throw new InvalidDataException("Beta HiFi calibration needs at least 250 ms of RF containing alternating heads.");
        }

        float[][] fm = Enumerable.Range(0, 4).Select(_ => new float[count]).ToArray();
        double[][] power = Enumerable.Range(0, 4).Select(_ => new double[count]).ToArray();
        float[][] instant = Enumerable.Range(0, 4).Select(_ => new float[count]).ToArray();
        int position = 0;
        for (int b = 0; b < blocks.Count; b++)
        {
            for (int k = 0; k < 4; k++)
            {
                blocks[b].FmHz[k].AsSpan(ContextIqSamples, lengths[b]).CopyTo(fm[k].AsSpan(position));
                blocks[b].Power[k].AsSpan(ContextIqSamples, lengths[b]).CopyTo(power[k].AsSpan(position));
                blocks[b].InstantPower[k].AsSpan(ContextIqSamples, lengths[b]).CopyTo(instant[k].AsSpan(position));
            }

            position += lengths[b];
        }

        var combined = new BetaHiFiIqBlock(fm, power, instant, 0);
        double[] dominance = Dominance(power);
        double[] steadyDominance = dominance.AsSpan(50_000).ToArray();
        double p10 = Quantile(steadyDominance, .1);
        double p90 = Quantile(steadyDominance, .9);
        if (!double.IsFinite(p10) || !double.IsFinite(p90) || p90 - p10 <= 10)
        {
            throw new InvalidDataException("No usable alternating NTSC Beta HiFi carriers: insufficient two-head power separation.");
        }

        double midpoint = (p10 + p90) / 2;
        bool[] coarse = CoarseHeads(power, midpoint);
        int[] edges = Edges(coarse);
        ValidateHeadCadence(edges);
        bool[] valid = new bool[count];
        Array.Fill(valid, true, 50_000, count - 50_000 - 5000);
        foreach (int edge in edges)
        {
            Array.Fill(valid, false, Math.Max(0, edge - 500), Math.Min(count, edge + 500) - Math.Max(0, edge - 500));
        }

        var references = new double[4];
        for (int branch = 0; branch < 4; branch++)
        {
            bool groupA = branch is 0 or 2;
            double[] selected = Enumerable.Range(0, count).Where(i => valid[i] && coarse[i] == groupA).Select(i => power[branch][i]).ToArray();
            references[branch] = Quantile(selected, .9);
            if (!double.IsFinite(references[branch]) || references[branch] <= FloatTiny * 10)
            {
                throw new InvalidDataException("Beta HiFi carrier reference power is absent or nonfinite.");
            }
        }

        bool anchorA = true;
        double bestSeparation = double.NegativeInfinity;
        double threshold = 0;
        foreach (bool groupA in new[] { true, false })
        {
            double[] confidence = Confidence(instant, references, groupA);
            double active = Quantile(Enumerable.Range(0, count).Where(i => valid[i] && coarse[i] == groupA).Select(i => confidence[i]).ToArray(), .1);
            double inactive = Quantile(Enumerable.Range(0, count).Where(i => valid[i] && coarse[i] != groupA).Select(i => confidence[i]).ToArray(), .9);
            if (active - inactive > bestSeparation)
            {
                bestSeparation = active - inactive;
                anchorA = groupA;
                threshold = (active + inactive) / 2;
            }
        }

        var calibration = new BetaHiFiRfCalibration(midpoint, p10, p90, references, anchorA ? "A" : "B", threshold,
            bestSeparation >= 8, default, default, edges.Length, coarse.Count(x => x) / (double)count);
        bool[] heads = HeadsFromPower(combined, calibration);
        (double[] left, double[] right) = repair.SelectAndRepair(combined, heads, calibration);
        return calibration with
        {
            AToBGap = BetaHiFiHeadRepair.LearnGap(left, right, heads, incomingA: false),
            BToAGap = BetaHiFiHeadRepair.LearnGap(left, right, heads, incomingA: true),
            CalibrationSwitchCount = Edges(heads).Length,
            HeadAFraction = heads.Count(x => x) / (double)count
        };
    }
}
