using static VHSDecode.Core.HiFi.BetaHiFiHeadTiming;

namespace VHSDecode.Core.HiFi;

internal readonly struct BetaHiFiHeadRepair(bool dropoutCompensation, bool muteDropouts)
{
    internal (double[] Left, double[] Right) SelectAndRepair(BetaHiFiIqBlock block, bool[] heads, BetaHiFiRfCalibration calibration)
    {
        int count = block.Length;
        if (heads.Length != count)
        {
            throw new ArgumentException("Beta head mask length must match IQ.");
        }

        var left = new double[count];
        var right = new double[count];
        foreach (int channel in new[] { 0, 1 })
        {
            double[] audio = channel == 0 ? left : right;
            var bad = new bool[count];
            for (int i = 0; i < count; i++)
            {
                int branch = 2 * channel + (heads[i] ? 0 : 1);
                double value = block.FmHz[branch][i];
                audio[i] = value;
                double selectedPower = block.Power[branch][i];
                bad[i] = !double.IsFinite(value) || Math.Abs(value) > 112_500 ||
                    !double.IsFinite(selectedPower) || selectedPower <= calibration.CarrierReferencePower[branch] * Math.Pow(10, -2.4);
            }

            if (dropoutCompensation)
            {
                RepairInvalid(audio, bad, muteDropouts);
            }

            for (int i = 0; i < count; i++)
            {
                if (!double.IsFinite(audio[i]))
                {
                    audio[i] = 0;
                }
            }
        }

        return (left, right);
    }

    internal static void RepairInvalid(double[] audio, bool[] bad, bool muteOnly = false)
    {
        if (audio.Length != bad.Length)
        {
            throw new ArgumentException("Invalid-sample mask must match the audio length.");
        }

        int start = 0;
        while (start < audio.Length)
        {
            if (!bad[start])
            {
                start++;
                continue;
            }

            int end = start + 1;
            while (end < audio.Length && bad[end])
            {
                end++;
            }

            bool hasLeft = start > 0 && !bad[start - 1];
            bool hasRight = end < audio.Length && !bad[end];
            double left = hasLeft ? audio[start - 1] : 0;
            double right = hasRight ? audio[end] : 0;
            if (!muteOnly && end - start <= 40 && hasLeft && hasRight)
            {
                for (int i = start; i < end; i++)
                {
                    double weight = (i - start + 1.0) / (end - start + 1);
                    audio[i] = left * (1 - weight) + right * weight;
                }
            }
            else
            {
                Array.Clear(audio, start, end - start);
                int width = Math.Min(25, (end - start) / 2);
                for (int i = 0; i < width; i++)
                {
                    if (hasLeft)
                    {
                        audio[start + i] = left * (1 - (i + 1.0) / width);
                    }

                    if (hasRight)
                    {
                        audio[end - width + i] = right * (i / (double)width);
                    }
                }
            }

            start = end;
        }
    }

    internal static BetaHiFiGap LearnGap(double[] left, double[] right, bool[] heads, bool incomingA)
    {
        int[] edges = Edges(heads).Where(i => heads[i] == incomingA && i > 102 && i < heads.Length - 103).ToArray();
        // Short captures with no repeated evidence must not invent a repair window.
        if (edges.Length < 4)
        {
            return new BetaHiFiGap(0, 0, edges.Length);
        }

        double[][] profiles = [new double[201], new double[201]];
        for (int channel = 0; channel < 2; channel++)
        {
            double[] audio = channel == 0 ? left : right;
            for (int offset = -100; offset <= 100; offset++)
            {
                double[] values = edges.Select(edge => Math.Abs(audio[edge + offset + 1] - 2 * audio[edge + offset] + audio[edge + offset - 1])).ToArray();
                profiles[channel][offset + 100] = Quantile(values, .5);
            }
        }

        double[] thresholds = profiles.Select(profile => Math.Max(1000, 3 * Quantile(Enumerable.Range(-100, 201).Where(x => Math.Abs(x) >= 60).Select(x => profile[x + 100]).ToArray(), .5))).ToArray();
        int first = int.MaxValue;
        int last = int.MinValue;
        for (int offset = -60; offset <= 60; offset++)
        {
            if (profiles[0][offset + 100] > thresholds[0] || profiles[1][offset + 100] > thresholds[1])
            {
                first = Math.Min(first, offset);
                last = Math.Max(last, offset);
            }
        }

        if (first == int.MaxValue || last - first + 9 > 80)
        {
            return new BetaHiFiGap(0, 0, edges.Length);
        }

        return new BetaHiFiGap(first - 4, last + 5, edges.Length);
    }

    internal static void ApplyGaps(double[] left, double[] right, bool[] heads, BetaHiFiRfCalibration calibration,
        BetaHiFiIqBlock? reliabilityBlock = null)
    {
        int lastEnd = -1;
        foreach (int edge in Edges(heads))
        {
            BetaHiFiGap gap = heads[edge] ? calibration.BToAGap : calibration.AToBGap;
            if (gap.Left == gap.Right)
            {
                continue;
            }

            int start = edge + gap.Left;
            int end = edge + gap.Right;
            if (start < 1 || end >= left.Length || start <= lastEnd || end <= start)
            {
                continue;
            }

            int greatestEnd = end;
            for (int channel = 0; channel < 2; channel++)
            {
                double[] audio = channel == 0 ? left : right;
                int channelStart = start;
                int channelEnd = end;
                if (reliabilityBlock is not null)
                {
                    (channelStart, channelEnd) = RefineGapAnchors(left, right, heads, reliabilityBlock,
                        calibration, start, end, channel);
                }

                double anchorLeft = audio[channelStart - 1];
                double anchorRight = audio[channelEnd];
                for (int i = channelStart; i < channelEnd; i++)
                {
                    double weight = (i - channelStart + 1.0) / (channelEnd - channelStart + 1);
                    audio[i] = anchorLeft * (1 - weight) + anchorRight * weight;
                }

                greatestEnd = Math.Max(greatestEnd, channelEnd);
            }

            lastEnd = greatestEnd;
        }
    }

    /// <summary>
    /// A median learned gap can leave a rare demodulation glitch as its interpolation
    /// anchor. Only an already identified handoff may grow, and only when weak actual
    /// IQ power corroborates abnormal outward curvature. Strong-RF musical transients
    /// and curvature pointing into the concealed interval do not trigger this repair.
    /// Each audio channel is assessed separately so a damaged carrier cannot expand
    /// the other channel's otherwise valid programme concealment.
    /// </summary>
    internal static (int Start, int End) RefineGapAnchors(
        double[] left, double[] right, bool[] heads, BetaHiFiIqBlock block,
        BetaHiFiRfCalibration calibration, int start, int end, int channel = 0)
    {
        if (channel is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(channel));
        }

        if (start < 1 || end >= left.Length || end <= start || end - start > 80)
        {
            return (start, end);
        }

        int FindAnchor(int anchor, int direction)
        {
            // All baseline and derivative samples point away from the learned gap.
            // The largest search plus baseline reach is less than 100 microseconds.
            if (anchor + direction * 50 < 0 || anchor + direction * 50 >= left.Length)
            {
                return anchor;
            }

            double Curvature(int sample)
            {
                double[] audio = channel == 0 ? left : right;
                return Math.Abs(audio[sample] - 2 * audio[sample + direction] + audio[sample + 2 * direction]);
            }

            double Confidence(int sample)
            {
                int branch = (heads[sample] ? 0 : 1) + 2 * channel;
                double current = 10 * Math.Log10(Math.Max(block.InstantPower[branch][sample], 1e-30)
                    / calibration.CarrierReferencePower[branch]);
                Span<float> median = stackalloc float[5];
                for (int i = 0; i < median.Length; i++)
                {
                    median[i] = block.InstantPower[branch][sample + i * direction];
                }

                median.Sort();
                double outward = 10 * Math.Log10(Math.Max(median[2], 1e-30)
                    / calibration.CarrierReferencePower[branch]);
                return Math.Min(current, outward);
            }

            double[] baseline = Enumerable.Range(8, 25).Select(i => Curvature(anchor + i * direction)).ToArray();
            double threshold = Math.Max(10_000, 6 * Quantile(baseline, .5));

            if (Confidence(anchor) >= -8 || Curvature(anchor) <= threshold)
            {
                return anchor;
            }

            for (int shift = 1; shift <= 16; shift++)
            {
                int candidate = anchor + direction * shift;
                int length = direction < 0 ? end - (candidate + 1) : candidate - start;
                if (length > 80)
                {
                    break;
                }

                if (Confidence(candidate) < -6)
                {
                    continue;
                }

                bool reliable = true;
                for (int i = 0; i < 3 && reliable; i++)
                {
                    if (Curvature(candidate + i * direction) > threshold)
                    {
                        reliable = false;
                    }
                }

                if (reliable)
                {
                    return candidate;
                }
            }

            return anchor;
        }

        start = FindAnchor(start - 1, -1) + 1;
        end = FindAnchor(end, 1);
        return (start, end);
    }
}
