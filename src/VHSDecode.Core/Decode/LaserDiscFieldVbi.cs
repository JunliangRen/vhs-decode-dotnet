using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed class LaserDiscFieldVbi(
    LaserDiscLineTiming lineTiming,
    VideoOutputConverter videoOutput,
    bool isPal,
    bool enabled)
{
    internal int[]? Decode(
        ReadOnlySpan<double> video,
        LineLocationResult lineLocations,
        bool? isFirstField)
    {
        if (!enabled || video.IsEmpty)
        {
            return null;
        }

        int lineOffset = LaserDiscLineTiming.FieldLineOffset(isPal, isFirstField);
        var codes = new List<int>(3);
        foreach (int baseLine in new[] { 16, 17, 18 })
        {
            int line = baseLine + lineOffset;
            if (line < 0 || line >= lineLocations.Locations.Length)
            {
                continue;
            }

            int? code = DecodeLaserDiscPhillipsCode(video, lineLocations.Locations[line]);
            if (code.HasValue)
            {
                codes.Add(code.Value);
            }
        }

        return codes.Count > 0 ? codes.ToArray() : null;
    }

    private int? DecodeLaserDiscPhillipsCode(ReadOnlySpan<double> video, double lineStart)
    {
        if (!double.IsFinite(lineStart))
        {
            return null;
        }

        double threshold = videoOutput.IreToHz(50.0);
        int firstSearchStart = (int)(lineStart + lineTiming.UsecToSamples(2.0));
        int firstSearchCount = Math.Max(0, (int)lineTiming.UsecToSamples(12.0));
        double? current = TryZeroCrossing(video, firstSearchStart, threshold, firstSearchCount);
        var crossings = new List<(double Location, bool Bit)>(24);
        while (current.HasValue)
        {
            int sampleBefore = (int)(current.Value - lineTiming.UsecToSamples(0.5));
            if (sampleBefore < 0 || sampleBefore >= video.Length)
            {
                return null;
            }

            crossings.Add((current.Value, video[sampleBefore] < threshold));
            int nextStart = (int)(current.Value + lineTiming.UsecToSamples(1.9));
            int nextCount = Math.Max(0, (int)lineTiming.UsecToSamples(0.2));
            current = TryZeroCrossing(video, nextStart, threshold, nextCount);
        }

        if (crossings.Count != 24)
        {
            return null;
        }

        for (int i = 1; i < crossings.Count; i++)
        {
            double gapUs = (crossings[i].Location - crossings[i - 1].Location) / lineTiming.SampleRateMHz;
            if (gapUs <= 1.85 || gapUs >= 2.15)
            {
                return null;
            }
        }

        int lineCode = 0;
        for (int b = 0; b < crossings.Count; b += 4)
        {
            int nibble = 0;
            for (int i = 0; i < 4; i++)
            {
                nibble = (nibble << 1) | (crossings[b + i].Bit ? 1 : 0);
            }

            lineCode = (lineCode << 4) | nibble;
        }

        return lineCode;
    }

    private static double? TryZeroCrossing(ReadOnlySpan<double> data, int start, double threshold, int count)
    {
        if (start < 0 || start >= data.Length)
        {
            return null;
        }

        return PulseDetection.CalculateZeroCrossing(data, start, threshold, count: count);
    }
}
