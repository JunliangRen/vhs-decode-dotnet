using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal sealed class LaserDiscFieldPayloadBuilder(
    double sampleRateHz,
    double nominalLineLength,
    bool isNtsc,
    IReadOnlyList<int> fieldLines,
    LaserDiscAnalogAudioOutputOptions? analogAudioOptions,
    LaserDiscRfTbcOptions? rfTbcOptions)
{
    internal bool HasAnalogAudio => analogAudioOptions is not null;

    internal bool WritesRfTbc => rfTbcOptions?.WriteRfTbc == true;

    internal static short[]? SliceFieldEfm(short[]? efm, IReadOnlyList<double> lineLocations, int lineCount)
    {
        if (efm is null)
        {
            return null;
        }

        if (lineLocations.Count < 2 || lineCount <= 0)
        {
            return [];
        }

        int endLine = Math.Min(lineCount + 1, lineLocations.Count - 1);
        if (endLine <= 1)
        {
            return [];
        }

        int start = Math.Clamp((int)lineLocations[1], 0, efm.Length);
        int end = Math.Clamp((int)lineLocations[endLine], start, efm.Length);
        var output = new short[end - start];
        Array.Copy(efm, start, output, 0, output.Length);
        return output;
    }

    internal short[]? DownscaleAnalogAudio(
        LaserDiscAnalogAudioBlock? audio,
        IReadOnlyList<double> lineLocations,
        int fieldLineCount,
        long fieldStartSample,
        int decodedFieldNumber,
        bool? isFirstField,
        long? previousStartSample,
        long previousFieldNumber,
        Action<string, string>? diagnosticLogger)
    {
        if (audio is null || analogAudioOptions is null || lineLocations.Count < 2)
        {
            return null;
        }

        double outputFrequency = analogAudioOptions.OutputFrequency;
        double timeOffset = 0.0;
        long absoluteFieldNumber = decodedFieldNumber;
        if (previousStartSample.HasValue
            && analogAudioOptions.FramesPerSecond > 0.0)
        {
            absoluteFieldNumber = LaserDiscAnalogAudioTiming.EstimateFieldNumber(
                previousFieldNumber,
                previousStartSample.Value,
                fieldStartSample,
                sampleRateHz,
                analogAudioOptions.FramesPerSecond);
            if (isFirstField.HasValue)
            {
                timeOffset = LaserDiscAnalogAudioTiming.ComputeTimeOffset(
                    absoluteFieldNumber,
                    isFirstField.Value,
                    fieldLines[0],
                    fieldLines[1],
                    analogAudioOptions.LinePeriodUs,
                    outputFrequency);
            }
        }

        if (outputFrequency < 0.0)
        {
            timeOffset = 0.0;
            outputFrequency = (1_000_000.0 / analogAudioOptions.LinePeriodUs) * -outputFrequency;
        }

        double frameTime = fieldLineCount / (1_000_000.0 / analogAudioOptions.LinePeriodUs);
        double soundGap = 1.0 / outputFrequency;
        double tickSpan = frameTime + (soundGap / 2.0) - timeOffset;
        int tickCount = tickSpan <= 0.0 ? 0 : checked((int)Math.Ceiling(tickSpan / soundGap));
        var ticks = new double[tickCount];
        for (int i = 0; i < ticks.Length; i++)
        {
            ticks[i] = timeOffset + (i * soundGap);
        }

        if (ticks.Length < 2)
        {
            return [];
        }

        double[] locations = new double[ticks.Length];
        double[] wowFactors = new double[ticks.Length];
        for (int i = 0; i < ticks.Length; i++)
        {
            double lineNumber = ((ticks[i] * 1_000_000.0) / analogAudioOptions.LinePeriodUs) + 1.0;
            int integerLine = (int)lineNumber;
            double lineLocationCurrent;
            double lineLocationNext;
            if (lineNumber < 0.0)
            {
                lineLocationCurrent = lineLocations[0] + (nominalLineLength * lineNumber);
                lineLocationNext = lineLocationCurrent + nominalLineLength;
            }
            else if (lineLocations.Count > lineNumber + 2.0)
            {
                lineLocationCurrent = lineLocations[integerLine];
                lineLocationNext = lineLocations[integerLine + 1];
            }
            else
            {
                lineLocationCurrent = lineLocations[^2];
                lineLocationNext = lineLocationCurrent + nominalLineLength;
            }

            double fraction = lineNumber - Math.Floor(lineNumber);
            double sampleLocation = lineLocationCurrent + ((lineLocationNext - lineLocationCurrent) * fraction);
            double wow = (lineLocationNext - lineLocationCurrent) / nominalLineLength;
            if (i > 0 && Math.Abs(wow - wowFactors[i - 1]) > 0.015)
            {
                wow = wowFactors[i - 1];
            }

            locations[i] = sampleLocation / audio.DecimationFactor;
            wowFactors[i] = wow;
        }

        var output = new short[(ticks.Length - 1) * 2];
        bool failed = false;
        for (int i = 0; i < ticks.Length - 1; i++)
        {
            int start = (int)locations[i];
            int end = (int)locations[i + 1];
            if (end <= start || end >= audio.Left.Length || end >= audio.Right.Length)
            {
                failed = true;
                continue;
            }

            ReadOnlySpan<double> leftSamples = audio.Left.AsSpan(start, end - start);
            ReadOnlySpan<double> rightSamples = audio.Right.AsSpan(start, end - start);
            double leftMean = audio.UsesFloat32Storage
                ? MeanAudioFloat32(leftSamples)
                : Mean(leftSamples);
            double rightMean = audio.UsesFloat32Storage
                ? MeanAudioFloat32(rightSamples)
                : Mean(rightSamples);
            double left = (leftMean * wowFactors[i])
                - analogAudioOptions.LeftCarrierHz;
            double right = (rightMean * wowFactors[i])
                - analogAudioOptions.RightCarrierHz;
            output[i * 2] = (short)-RescaleAndClipAudio(left);
            output[(i * 2) + 1] = (short)-RescaleAndClipAudio(right);
        }

        if (failed)
        {
            diagnosticLogger?.Invoke(
                "WARNING",
                "Analog audio processing error, muting samples");
        }

        return output;
    }

    internal short[]? BuildRfTbc(
        double[] input,
        IReadOnlyList<double> lineLocations,
        int fieldLineCount)
    {
        if (rfTbcOptions is null || !rfTbcOptions.WriteRfTbc)
        {
            return null;
        }

        if (input.Length == 0 || lineLocations.Count < 2)
        {
            return [];
        }

        int lineLength = Math.Max(
            1,
            (int)Math.Round(nominalLineLength, MidpointRounding.ToEven));
        int startLine = isNtsc ? 0 : 1;
        int lineCount = Math.Min(fieldLineCount, lineLocations.Count - startLine - 1);
        if (lineCount <= 0)
        {
            return [];
        }

        var output = new short[checked(lineLength * lineCount)];
        for (int lineIndex = 0; lineIndex < lineCount; lineIndex++)
        {
            int sourceLine = startLine + lineIndex;
            double begin = lineLocations[sourceLine] - rfTbcOptions.VideoWhiteOffsetSamples;
            double end = lineLocations[sourceLine + 1] - rfTbcOptions.VideoWhiteOffsetSamples;
            ScaleCubicToInt16(input, begin, end, output.AsSpan(lineIndex * lineLength, lineLength));
        }

        return output;
    }

    private static void ScaleCubicToInt16(ReadOnlySpan<double> source, double begin, double end, Span<short> destination)
    {
        if (destination.Length == 0)
        {
            return;
        }

        if (source.Length == 0)
        {
            destination.Clear();
            return;
        }

        double lineLength = end - begin;
        double factor = lineLength / destination.Length;
        for (int i = 0; i < destination.Length; i++)
        {
            double coordinate = (i * factor) + begin;
            int integerCoordinate = (int)Math.Truncate(coordinate);
            int start = integerCoordinate - 1;
            double p0 = SampleClamped(source, start);
            double p1 = SampleClamped(source, start + 1);
            double p2 = SampleClamped(source, start + 2);
            double p3 = SampleClamped(source, start + 3);
            double x = coordinate - integerCoordinate;
            double interpolated = p1 + (0.5 * x * (
                p2 - p0
                + (x * ((2.0 * p0) - (5.0 * p1) + (4.0 * p2) - p3
                + (x * ((3.0 * (p1 - p2)) + p3 - p0))))));
            destination[i] = RoundToInt16Wrapping(interpolated);
        }
    }

    private static double SampleClamped(ReadOnlySpan<double> source, int index)
    {
        return source[Math.Clamp(index, 0, source.Length - 1)];
    }

    private static short RoundToInt16Wrapping(double value)
    {
        if (!double.IsFinite(value))
        {
            return short.MinValue;
        }

        long rounded = checked((long)Math.Round(value, MidpointRounding.ToEven));
        return unchecked((short)rounded);
    }

    private static int RescaleAndClipAudio(double value)
    {
        int scaled = (int)Math.Round(value * 32767.0 / 371081.0, MidpointRounding.ToEven);
        return Math.Clamp(scaled, -32766, 32766);
    }

    internal static float MeanAudioFloat32(ReadOnlySpan<double> values)
    {
        float sum = 0.0f;
        for (int i = 0; i < values.Length; i++)
        {
            sum += (float)values[i];
        }

        return sum / values.Length;
    }

    private static double Mean(ReadOnlySpan<double> values)
    {
        double sum = 0.0;
        for (int i = 0; i < values.Length; i++)
        {
            sum += values[i];
        }

        return sum / values.Length;
    }
}
