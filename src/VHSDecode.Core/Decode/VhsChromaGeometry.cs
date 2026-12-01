namespace VHSDecode.Core.Decode;

internal static class VhsChromaGeometry
{
    internal const int StartingLine = 16;

    internal static (int Start, int End) GetLineRange(int sampleCount, int lineOffset, int lineLength, int lineNumber)
    {
        int lineIndex = lineNumber - lineOffset;
        if (lineIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lineNumber), "Chroma phase line is before the configured line offset.");
        }

        int lineStart = checked(lineIndex * lineLength);
        int lineEnd = lineStart + lineLength;
        if (lineEnd > sampleCount)
        {
            throw new ArgumentOutOfRangeException(nameof(lineNumber), "Chroma phase line exceeds the chroma field length.");
        }

        return (lineStart, lineEnd);
    }

    internal static (int Start, int End) GetNumpySliceRange(
        int sampleCount,
        int lineOffset,
        int lineLength,
        int lineNumber)
    {
        int start = checked((lineNumber - lineOffset) * lineLength);
        int end = checked(start + lineLength);
        start = NormalizeNumpySliceBoundary(start, sampleCount);
        end = NormalizeNumpySliceBoundary(end, sampleCount);
        return end > start ? (start, end) : (start, start);
    }

    internal static (int Start, int End) GetNumpySliceRange(
        int sampleCount,
        int start,
        int end)
    {
        start = NormalizeNumpySliceBoundary(start, sampleCount);
        end = NormalizeNumpySliceBoundary(end, sampleCount);
        return end > start ? (start, end) : (start, start);
    }

    private static int NormalizeNumpySliceBoundary(int index, int length)
    {
        if (index < 0)
        {
            index += length;
        }

        return Math.Clamp(index, 0, length);
    }

    internal static int NormalizeNumpyIndex(int index, int length)
    {
        if (index < 0)
        {
            index += length;
        }

        if ((uint)index >= (uint)length)
        {
            throw new IndexOutOfRangeException("Chroma phase index is outside the output field.");
        }

        return index;
    }

    internal static void ValidateLineShape(int sampleCount, int lines, int lineLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lines);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lineLength);
        if (sampleCount < checked(lines * lineLength))
        {
            throw new ArgumentException("Chroma sample count is shorter than the requested line geometry.");
        }
    }

    internal static void ValidateBurstRange(int burstStart, int burstEnd, int lineLength)
    {
        if (burstStart < 0 || burstEnd < burstStart || burstEnd > lineLength)
        {
            throw new ArgumentOutOfRangeException(nameof(burstStart), "Burst range must fit inside one output line.");
        }
    }

    internal static int PositiveModulo(int value, int modulo)
    {
        int result = value % modulo;
        return result < 0 ? result + modulo : result;
    }

    internal static double PositiveDegrees(double degrees)
    {
        double result = degrees % 360.0;
        return result < 0.0 ? result + 360.0 : result;
    }

    internal static bool IsNtsc(string colorSystem)
    {
        return string.Equals(colorSystem, "NTSC", StringComparison.OrdinalIgnoreCase);
    }
}
