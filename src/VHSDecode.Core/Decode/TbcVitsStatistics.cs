using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal static class TbcVitsStatistics
{
    internal static double MeanPreTbcIreNumpyFloat32(
        IReadOnlyList<double> values,
        VideoOutputConverter converter)
    {
        if (values.Count == 0)
        {
            return 0.0;
        }

        float mean = PairwiseSumNumpyFloat32(values, 0, values.Count) / values.Count;
        return (mean - (float)converter.Ire0) / (float)converter.HzIre;
    }

    private static float PairwiseSumNumpyFloat32(
        IReadOnlyList<double> values,
        int start,
        int count)
    {
        // NumPy reduces float32 means recursively in 128-value blocks with eight accumulators.
        const int pairwiseBlockSize = 128;
        if (count < 8)
        {
            float sum = -0.0f;
            for (int i = 0; i < count; i++)
            {
                sum += (float)values[start + i];
            }

            return sum;
        }

        if (count <= pairwiseBlockSize)
        {
            Span<float> lanes = stackalloc float[8];
            for (int lane = 0; lane < lanes.Length; lane++)
            {
                lanes[lane] = (float)values[start + lane];
            }

            int index = 8;
            int vectorizedEnd = count - (count % lanes.Length);
            for (; index < vectorizedEnd; index += lanes.Length)
            {
                for (int lane = 0; lane < lanes.Length; lane++)
                {
                    lanes[lane] += (float)values[start + index + lane];
                }
            }

            float sum = ((lanes[0] + lanes[1]) + (lanes[2] + lanes[3]))
                + ((lanes[4] + lanes[5]) + (lanes[6] + lanes[7]));
            for (; index < count; index++)
            {
                sum += (float)values[start + index];
            }

            return sum;
        }

        int leftCount = count / 2;
        leftCount -= leftCount % 8;
        return PairwiseSumNumpyFloat32(values, start, leftCount)
            + PairwiseSumNumpyFloat32(values, start + leftCount, count - leftCount);
    }

    internal static double CalcPeakSnr(
        double[] outputValues,
        DecodeSession session,
        bool quantizedOutput = true)
    {
        double[] ireValues = ToIre(outputValues, session, quantizedOutput);
        double noise = StandardDeviation(ireValues);
        if (noise == 0.0)
        {
            return session.Spec.Name == "ld" ? double.PositiveInfinity : 0.0;
        }

        return 20.0 * Math.Log10(100.0 / noise);
    }

    internal static double MeanIreNumpyFloat64(
        double[] outputValues,
        DecodeSession session,
        bool quantizedOutput = true)
    {
        double[] ireValues = ToIre(
            outputValues,
            session,
            quantizedOutput,
            wrapQuantizedSubtraction: true);
        return NumpyReduction.MeanFloat64(ireValues);
    }

    internal static double MeanIreNumbaFloat64(
        double[] outputValues,
        DecodeSession session,
        bool quantizedOutput = true)
    {
        double[] ireValues = ToIre(
            outputValues,
            session,
            quantizedOutput,
            wrapQuantizedSubtraction: true);
        return NumbaReduction.MeanFloat64(ireValues);
    }

    internal static double MeanPostTbcIreNumpy(
        double[] outputValues,
        DecodeSession session,
        bool quantizedOutput)
    {
        double meanOutput = quantizedOutput
            ? NumpyReduction.MeanFloat64(outputValues)
            : NumpyReduction.MeanFloat32(outputValues);
        return ((meanOutput - session.VideoOutput.OutputZero) / session.VideoOutput.OutputScale)
            + session.VideoOutput.VSyncIre;
    }

    private static double[] ToIre(
        double[] outputValues,
        DecodeSession session,
        bool quantizedOutput = true,
        bool wrapQuantizedSubtraction = false)
    {
        var ire = new double[outputValues.Length];
        for (int i = 0; i < outputValues.Length; i++)
        {
            if (!quantizedOutput)
            {
                ire[i] = ((outputValues[i] - session.VideoOutput.OutputZero) / session.VideoOutput.OutputScale)
                    + session.VideoOutput.VSyncIre;
                continue;
            }

            ushort output = (ushort)Math.Clamp(outputValues[i], ushort.MinValue, ushort.MaxValue);
            if (wrapQuantizedSubtraction)
            {
                ire[i] = session.VideoOutput.OutputToIreWithUInt16Subtraction(output);
            }
            else
            {
                ire[i] = session.VideoOutput.OutputToIre(output);
            }
        }

        return ire;
    }

    internal static double StandardDeviation(IReadOnlyList<double> values)
        => StandardDeviationNumpyFloat64(values);

    internal static double StandardDeviationNumbaFloat64(ReadOnlySpan<double> values)
        => NumbaReduction.MeanStandardDeviationFloat64(values).StandardDeviation;

    internal static double StandardDeviationNumpyFloat64(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
        {
            return 0.0;
        }

        double mean = PairwiseSumNumpyFloat64(values, 0, values.Count) / values.Count;
        var squaredDistances = new double[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            double distance = values[i] - mean;
            squaredDistances[i] = distance * distance;
        }

        double variance = PairwiseSumNumpyFloat64(
            squaredDistances,
            0,
            squaredDistances.Length) / squaredDistances.Length;
        return Math.Sqrt(variance);
    }

    private static double PairwiseSumNumpyFloat64(
        IReadOnlyList<double> values,
        int start,
        int count)
    {
        const int pairwiseBlockSize = 128;
        if (count < 8)
        {
            double sum = -0.0;
            for (int i = 0; i < count; i++)
            {
                sum += values[start + i];
            }

            return sum;
        }

        if (count <= pairwiseBlockSize)
        {
            Span<double> lanes = stackalloc double[8];
            for (int lane = 0; lane < lanes.Length; lane++)
            {
                lanes[lane] = values[start + lane];
            }

            int index = 8;
            int vectorizedEnd = count - (count % lanes.Length);
            for (; index < vectorizedEnd; index += lanes.Length)
            {
                for (int lane = 0; lane < lanes.Length; lane++)
                {
                    lanes[lane] += values[start + index + lane];
                }
            }

            double sum = ((lanes[0] + lanes[1]) + (lanes[2] + lanes[3]))
                + ((lanes[4] + lanes[5]) + (lanes[6] + lanes[7]));
            for (; index < count; index++)
            {
                sum += values[start + index];
            }

            return sum;
        }

        int leftCount = count / 2;
        leftCount -= leftCount % 8;
        return PairwiseSumNumpyFloat64(values, start, leftCount)
            + PairwiseSumNumpyFloat64(values, start + leftCount, count - leftCount);
    }

    internal static bool InRange(double value, double minimum, double maximum)
        => value >= minimum && value <= maximum;
}
