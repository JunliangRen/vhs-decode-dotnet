using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed class LaserDiscBurstAnalyzer(LaserDiscLineTiming lineTiming, bool isCvbs)
{
    internal bool TryComputeLine(
        ReadOnlySpan<double> video,
        ReadOnlySpan<double> burst,
        IReadOnlyList<double> lineLocations,
        int line,
        double previousPhaseAdjustment,
        int fieldLineBoundary,
        double fscMHz,
        double hzIre,
        out bool rising,
        out double phaseAdjustment)
    {
        rising = false;
        phaseAdjustment = 0.0;
        if (fscMHz <= 0.0
            || line < 0
            || line >= lineLocations.Count)
        {
            return false;
        }

        double lineStart = lineLocations[line];
        if (!double.IsFinite(lineStart))
        {
            return false;
        }

        int start = (int)Math.Floor(lineStart);
        double startRemainder = lineStart - start;
        double lineSamplesPerUsec = lineTiming.SamplesPerMicrosecond(
            lineLocations,
            line,
            fieldLineBoundary);
        double fscMHzInv = 1.0 / fscMHz;
        int burstStartOffset = (int)((21.0 * fscMHzInv) * lineSamplesPerUsec);
        int burstEndOffset = (int)((28.0 * fscMHzInv) * lineSamplesPerUsec);
        int windowStart = start + burstStartOffset;
        int windowEnd = start + burstEndOffset;
        if (windowStart < 0 || windowStart >= burst.Length)
        {
            return false;
        }

        windowEnd = Math.Clamp(windowEnd, windowStart, burst.Length);
        int length = windowEnd - windowStart;
        if (length <= 1)
        {
            return false;
        }

        float[] burstArea = NumbaReduction.CenterFloat32(burst.Slice(windowStart, length));
        float threshold = NumbaReduction.StandardDeviationFloat32(burstArea);
        if (!double.IsFinite(threshold) || threshold <= 0.0)
        {
            return false;
        }

        if (windowStart < video.Length)
        {
            int demodLength = Math.Min(length, video.Length - windowStart);
            if (demodLength > 0 && hzIre != 0.0)
            {
                bool hasDemodInterference;
                if (isCvbs)
                {
                    double[] demodArea = NumbaReduction.CenterFloat64(video.Slice(windowStart, demodLength));
                    hasDemodInterference = NumbaReduction.MaxAbsFloat64(demodArea) > 30.0 * hzIre;
                }
                else
                {
                    float[] demodArea = NumbaReduction.CenterFloat32(video.Slice(windowStart, demodLength));
                    hasDemodInterference = NumbaReduction.MaxAbsFloat32(demodArea) > 30.0 * hzIre;
                }

                if (hasDemodInterference)
                {
                    return false;
                }
            }
        }

        double zeroCrossingBurstDivisor = (lineSamplesPerUsec * fscMHzInv) / 2.0;
        if (!double.IsFinite(zeroCrossingBurstDivisor) || zeroCrossingBurstDivisor <= 0.0)
        {
            return false;
        }

        double adjustedPhase = -previousPhaseAdjustment;
        bool[] isRising = new bool[16];
        float[] zeroCrossings = new float[16];
        int zeroCrossingCount = 0;
        int risingCount = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            (zeroCrossingCount, adjustedPhase, risingCount) = FindLaserDiscNtscBurstZeroCrossings(
                isRising,
                zeroCrossings,
                burstArea,
                threshold,
                burstStartOffset,
                startRemainder,
                zeroCrossingBurstDivisor,
                adjustedPhase);
        }

        rising = risingCount > (zeroCrossingCount / 2.0);
        phaseAdjustment = -adjustedPhase;
        return double.IsFinite(phaseAdjustment);
    }

    private static (int ZeroCrossingCount, double PhaseAdjustment, int RisingCount) FindLaserDiscNtscBurstZeroCrossings(
        bool[] isRising,
        float[] zeroCrossings,
        ReadOnlySpan<float> burstArea,
        float threshold,
        int burstStart,
        double startRemainder,
        double zeroCrossingBurstDivisor,
        double phaseAdjustment)
    {
        Array.Clear(isRising);
        Array.Clear(zeroCrossings);
        int zeroCrossingCount = 0;
        int end = Math.Max(0, burstArea.Length - 1);
        int position = 0;
        while (position < end && zeroCrossingCount < zeroCrossings.Length)
        {
            float centered = burstArea[position];
            if (MathF.Abs(centered) > threshold)
            {
                double? zeroCrossing = CalculateZeroCrossingFloat32(
                    burstArea,
                    position,
                    target: 0.0f,
                    count: 16);
                if (zeroCrossing.HasValue)
                {
                    isRising[zeroCrossingCount] = centered < 0.0;
                    zeroCrossings[zeroCrossingCount] = (float)zeroCrossing.Value;
                    zeroCrossingCount++;
                    position = (int)zeroCrossing.Value + 1;
                    continue;
                }

                break;
            }

            position++;
        }

        int risingCount = 0;
        if (zeroCrossingCount > 0)
        {
            double[] phaseDistances = new double[zeroCrossings.Length];
            for (int i = 0; i < zeroCrossings.Length; i++)
            {
                double zeroCrossingCycles = ((burstStart + (double)zeroCrossings[i] - startRemainder) / zeroCrossingBurstDivisor)
                    + phaseAdjustment;
                int roundedCycles = (int)(zeroCrossingCycles + 0.5);
                phaseDistances[i] = roundedCycles - zeroCrossingCycles;
                if (isRising[i] ^ ((roundedCycles & 1) != 0))
                {
                    risingCount++;
                }
            }

            phaseAdjustment += NumpyReduction.MedianFloat64(phaseDistances);
        }

        return (zeroCrossingCount, phaseAdjustment, risingCount);
    }

    private static double? CalculateZeroCrossingFloat32(
        ReadOnlySpan<float> data,
        int startOffset,
        float target,
        int count)
    {
        bool rising = data[startOffset] < target;
        int searchEnd = Math.Min(data.Length, startOffset + count + 1);
        int location = -1;
        for (int i = startOffset + 1; i < searchEnd; i++)
        {
            bool crossed = rising
                ? data[i - 1] < target && data[i] >= target
                : data[i - 1] > target && data[i] <= target;
            if (crossed)
            {
                location = i;
                break;
            }
        }

        if (location < 0)
        {
            return null;
        }

        double a = data[location - 1] - (double)target;
        double b = data[location] - (double)target;
        double fraction = b - a != 0.0 ? -a / (-a + b) : 0.0;
        return location - 1 + fraction;
    }

    internal double? ComputePalBurstLevel(
        ReadOnlySpan<double> video,
        IReadOnlyList<double> lineLocations,
        int line,
        double hzIre)
    {
        if (!TryGetBurstSlice(video, lineLocations, line, out int start, out int length))
        {
            return null;
        }

        if (isCvbs)
        {
            double[] burstArea = NumbaReduction.CenterFloat64(video.Slice(start, length));
            if (NumbaReduction.MaxFloat64(burstArea) > 30.0 * hzIre)
            {
                return null;
            }

            return NumbaReduction.StandardDeviationFloat64(burstArea) * Math.Sqrt(2.0);
        }

        float[] float32BurstArea = NumbaReduction.CenterFloat32(video.Slice(start, length));
        if (NumbaReduction.MaxFloat32(float32BurstArea) > 30.0 * hzIre)
        {
            return null;
        }

        return NumbaReduction.StandardDeviationFloat32(float32BurstArea) * Math.Sqrt(2.0);
    }

    internal double? ComputeMedianBurstIre(
        ReadOnlySpan<double> video,
        IReadOnlyList<double> lineLocations,
        bool? isFirstField,
        VideoOutputConverter converter,
        bool isPal)
    {
        if (video.IsEmpty || converter.HzIre == 0.0)
        {
            return null;
        }

        const int lineOffset = 0;
        int burstFieldLineBoundary = isFirstField == false ? 262 : 263;
        int endLineExclusive = isPal ? 313 : 264;
        var burstLevels = new List<double>(Math.Max(0, endLineExclusive - 11));
        for (int line = 11; line < endLineExclusive; line++)
        {
            if (!TryGetBurstSlice(
                    video,
                    lineLocations,
                    line + lineOffset,
                    out int start,
                    out int length,
                    burstFieldLineBoundary))
            {
                continue;
            }

            ReadOnlySpan<double> burstArea = video.Slice(start, length);
            double standardDeviation;
            if (isPal)
            {
                if (isCvbs)
                {
                    double[] centered = NumbaReduction.CenterFloat64(burstArea);
                    if (NumbaReduction.MaxFloat64(centered) > 30.0 * converter.HzIre)
                    {
                        continue;
                    }

                    standardDeviation = NumbaReduction.StandardDeviationFloat64(centered);
                }
                else
                {
                    float[] centered = NumbaReduction.CenterFloat32(burstArea);
                    if (NumbaReduction.MaxFloat32(centered) > 30.0 * converter.HzIre)
                    {
                        continue;
                    }

                    standardDeviation = NumbaReduction.StandardDeviationFloat32(centered);
                }
            }
            else
            {
                standardDeviation = isCvbs
                    ? NumbaReduction.StandardDeviationFloat64(burstArea)
                    : NumbaReduction.StandardDeviationFloat32(burstArea);
            }

            burstLevels.Add(standardDeviation * Math.Sqrt(2.0));
        }

        return burstLevels.Count == 0
            ? 0.0
            : NumpyReduction.MedianFloat64(burstLevels.ToArray()) / converter.HzIre;
    }

    private bool TryGetBurstSlice(
        ReadOnlySpan<double> source,
        IReadOnlyList<double> lineLocations,
        int line,
        out int start,
        out int length,
        int? fieldLineBoundary = null)
    {
        start = 0;
        length = 0;
        if (line <= 0 || line >= lineLocations.Count)
        {
            return false;
        }

        double lineSamplesPerUsec = lineTiming.SamplesPerMicrosecond(lineLocations, line, fieldLineBoundary);
        double begin = lineLocations[line] + (5.5 * lineSamplesPerUsec);
        double end = begin + lineTiming.UsecToSamples(2.4) + 1.0;
        start = Math.Clamp((int)begin, 0, source.Length);
        int endIndex = Math.Clamp((int)end, start, source.Length);
        length = endIndex - start;
        return length > 0;
    }
}
