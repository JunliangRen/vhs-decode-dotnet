namespace VHSDecode.Core.Tbc;

internal readonly struct TbcFieldLevelConverter(
    TbcFrameSpec frameSpec,
    VideoOutputConverter converter,
    Ire0AdjustOptions? ire0Adjust,
    TrackPhaseIre0OffsetOptions? trackPhaseIre0Offset,
    bool exportRawTbc)
{
    internal VideoOutputConverter CreateConverter(
        double[] resampled,
        int fieldNumber,
        VideoOutputConverter? converterOverride,
        int? trackPhaseOverride,
        Action<string, string>? diagnosticLogger)
    {
        VideoOutputConverter baseConverter = converterOverride ?? converter;
        if (ire0Adjust is null && trackPhaseIre0Offset is null)
        {
            return baseConverter;
        }

        double ire0 = baseConverter.Ire0;
        double hzIre = baseConverter.HzIre;
        if (ire0Adjust is not null && resampled.Length == frameSpec.FieldSampleCount)
        {
            int backPorchStart = ire0Adjust.BackPorchStart + ire0Adjust.Padding;
            int backPorchEnd = ire0Adjust.BackPorchEnd - ire0Adjust.Padding;
            if (ire0Adjust.BackPorch && IsValidLineRange(backPorchStart, backPorchEnd))
            {
                ire0 = MeanMiddleThirdFloat32(LineMediansFloat32(resampled, backPorchStart, backPorchEnd));
                if (!exportRawTbc)
                {
                    diagnosticLogger?.Invoke(
                        "DEBUG",
                        FormattableString.Invariant($"calculated ire0: {ire0:F2}"));
                }
            }

            int hsyncStart = ire0Adjust.Padding;
            int hsyncEnd = ire0Adjust.BackPorchStart - ire0Adjust.Padding;
            if (ire0Adjust.HSync && IsValidLineRange(hsyncStart, hsyncEnd))
            {
                double hsyncLevel = MeanMiddleThirdFloat32(LineMediansFloat32(resampled, hsyncStart, hsyncEnd));
                double measuredHzIre = (float)(
                    ((float)ire0 - (float)hsyncLevel) / (float)-baseConverter.VSyncIre);
                if (!exportRawTbc)
                {
                    diagnosticLogger?.Invoke(
                        "DEBUG",
                        FormattableString.Invariant($"calculated hz_ire: {measuredHzIre:F2}"));
                }

                if (double.IsFinite(measuredHzIre) && measuredHzIre != 0.0)
                {
                    hzIre = measuredHzIre;
                }
            }
        }

        if (trackPhaseIre0Offset is not null)
        {
            ire0 += trackPhaseIre0Offset.GetOffsetHz(fieldNumber, trackPhaseOverride);
        }

        return new VideoOutputConverter(
            ire0,
            hzIre,
            baseConverter.OutputZero,
            baseConverter.VSyncIre,
            baseConverter.OutputScale);
    }

    private bool IsValidLineRange(int start, int end)
    {
        return start >= 0 && end > start && end <= frameSpec.OutputLineLength;
    }

    private float[] LineMediansFloat32(double[] data, int start, int end)
    {
        var medians = new float[frameSpec.OutputLineCount];
        int width = end - start;
        var scratch = new float[width];
        for (int line = 0; line < frameSpec.OutputLineCount; line++)
        {
            int lineStart = (line * frameSpec.OutputLineLength) + start;
            for (int i = 0; i < width; i++)
            {
                scratch[i] = (float)data[lineStart + i];
            }

            Array.Sort(scratch);
            int middle = scratch.Length / 2;
            medians[line] = scratch.Length % 2 == 0
                ? (scratch[middle - 1] + scratch[middle]) / 2.0f
                : scratch[middle];
        }

        Array.Sort(medians);
        return medians;
    }

    private static float MeanMiddleThirdFloat32(float[] sortedValues)
    {
        int start = sortedValues.Length / 3;
        int end = (sortedValues.Length * 2) / 3;
        if (end <= start)
        {
            start = 0;
            end = sortedValues.Length;
        }

        return PairwiseSumFloat32(sortedValues.AsSpan(start, end - start)) / (end - start);
    }

    private static float PairwiseSumFloat32(ReadOnlySpan<float> values)
    {
        const int blockSize = 128;
        if (values.Length < 8)
        {
            float result = -0.0f;
            for (int i = 0; i < values.Length; i++)
            {
                result += values[i];
            }

            return result;
        }

        if (values.Length <= blockSize)
        {
            Span<float> accumulators = stackalloc float[8];
            values[..8].CopyTo(accumulators);
            int index = 8;
            int vectorEnd = values.Length - (values.Length % 8);
            for (; index < vectorEnd; index += 8)
            {
                for (int lane = 0; lane < accumulators.Length; lane++)
                {
                    accumulators[lane] += values[index + lane];
                }
            }

            float left = (accumulators[0] + accumulators[1])
                + (accumulators[2] + accumulators[3]);
            float right = (accumulators[4] + accumulators[5])
                + (accumulators[6] + accumulators[7]);
            float result = left + right;
            for (; index < values.Length; index++)
            {
                result += values[index];
            }

            return result;
        }

        int midpoint = values.Length / 2;
        midpoint -= midpoint % 8;
        return PairwiseSumFloat32(values[..midpoint])
            + PairwiseSumFloat32(values[midpoint..]);
    }
}
