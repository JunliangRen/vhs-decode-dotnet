using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Tbc;

internal struct TbcCvbsFieldOutput(TbcFrameSpec frameSpec, VideoOutputConverter converter)
{
    private double? _cvbsAgcGain;
    private double? _cvbsAcCorner;

    internal (double SyncLevel, double BlankLevel)? LastCvbsSyncLevels { get; private set; }

    internal CvbsAgcStatistics? CvbsAgcStatistics { get; private set; }

    internal TbcRenderedField? TryConvertReceiver(
        double[] resampled,
        VideoOutputConverter activeConverter,
        int fieldNumber,
        bool captureBlanking,
        TbcOutputPayload? rawPayload,
        ushort[]? outputDestination)
    {
        CvbsReceiver.Gates gates = CvbsReceiver.MeasureGates(resampled, frameSpec);
        float[]? blanking = captureBlanking
            ? CvbsReceiver.MeasureBlanking(resampled, frameSpec, gates)
            : null;
        double? measured = CvbsReceiver.EstimateCorner(resampled, frameSpec, gates);
        if (measured is { } corner)
        {
            _cvbsAcCorner = _cvbsAcCorner is { } previous ? previous + .08 * (corner - previous) : corner;
        }
        if (CvbsReceiver.RestoreLevels(resampled, frameSpec, gates, _cvbsAcCorner ?? 0, activeConverter))
        {
            VideoOutputConverter ireConverter = new(0, 1, converter.OutputZero,
                converter.VSyncIre, converter.OutputScale);
            int? phase = null;
            double? burst = null;
            if (frameSpec.System == "NTSC")
            {
                (phase, burst) = CvbsReceiver.RestoreNtscBurst(resampled, gates, fieldNumber);
            }
            ushort[] result = outputDestination ?? new ushort[resampled.Length];
            ireConverter.ConvertHz(resampled, result);
            return new TbcRenderedField(result, rawPayload, ireConverter)
            {
                CvbsFieldPhaseId = phase,
                CvbsBurstIre = burst,
                CvbsBlanking = blanking
            };
        }

        return null;
    }

    internal ushort[] ConvertClampAgc(double[] input, CvbsClampAgcOptions options)
    {
        if (frameSpec.OutputLineLength < 164 || frameSpec.OutputLineCount < 12)
        {
            return converter.ConvertHz(input);
        }

        double[] blankLevels = ClampLineMediansFloat32(input, 96, 164);
        double[] syncLevels = ClampLineMediansFloat32(input, 12, 72);
        int measuredStart = (frameSpec.OutputLineCount / 3) * 2;
        LastCvbsSyncLevels = (
            Median(syncLevels, measuredStart, frameSpec.OutputLineCount),
            Median(blankLevels, measuredStart, frameSpec.OutputLineCount));
        // Upstream stores the resampled field as float32, so every in-place
        // clamp operation rounds back to float32 before the next operation.
        var reduced = new float[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            reduced[i] = (float)input[i];
        }

        int lineLength = frameSpec.OutputLineLength;
        int lineCount = frameSpec.OutputLineCount;

        SubtractRange(reduced, 0, Math.Min(reduced.Length, (6 * lineLength) + 130), Median(blankLevels, 7, 12));
        for (int line = 7; line < lineCount - 5; line++)
        {
            int start = (line * lineLength) + 130;
            int end = Math.Min(reduced.Length, ((line + 1) * lineLength) + 130);
            double from = Median(blankLevels, line - 2, line + 3);
            double to = Median(blankLevels, line - 1, line + 4);
            SubtractLinear(reduced, start, end, from, to);
        }

        int tailStart = Math.Min(reduced.Length, ((lineCount - 5) * lineLength) + 130);
        SubtractRange(reduced, tailStart, reduced.Length, Median(blankLevels, lineCount - 9, lineCount - 5));

        double gain = options.SetGain != 0.0
            ? options.SetGain
            : ComputeCvbsAgcGain(blankLevels, syncLevels, options.Speed);
        double gainScale = gain * options.GainFactor;
        if (!double.IsFinite(gainScale) || gainScale == 0.0)
        {
            return converter.ConvertHz(input);
        }

        var output = new ushort[reduced.Length];
        for (int i = 0; i < reduced.Length; i++)
        {
            float divided = (float)(reduced[i] / gainScale);
            float value = divided - (float)converter.VSyncIre;
            output[i] = ClipToUInt16((value * converter.OutputScale) + converter.OutputZero);
        }

        return output;
    }

    private double ComputeCvbsAgcGain(double[] blankLevels, double[] syncLevels, double speed)
    {
        int start = 7;
        int end = frameSpec.OutputLineCount - 5;
        var vsyncs = new double[Math.Max(0, end - start)];
        for (int i = 0; i < vsyncs.Length; i++)
        {
            int line = start + i;
            vsyncs[i] = blankLevels[line] - syncLevels[line];
        }

        Array.Sort(vsyncs);
        double measured = Mean(vsyncs, vsyncs.Length / 4, (vsyncs.Length * 3) / 4) / -converter.VSyncIre;
        if (!_cvbsAgcGain.HasValue)
        {
            _cvbsAgcGain = measured;
            CvbsAgcStatistics = new CvbsAgcStatistics(measured, measured, measured, measured);
        }
        else
        {
            _cvbsAgcGain = (measured * speed) + (_cvbsAgcGain.Value * (1.0 - speed));
            CvbsAgcStatistics current = CvbsAgcStatistics
                ?? new CvbsAgcStatistics(measured, measured, _cvbsAgcGain.Value, _cvbsAgcGain.Value);
            CvbsAgcStatistics = current with
            {
                LowestDetectedGain = Math.Min(current.LowestDetectedGain, measured),
                HighestDetectedGain = Math.Max(current.HighestDetectedGain, measured),
                LowestUsedGain = Math.Min(current.LowestUsedGain, _cvbsAgcGain.Value),
                HighestUsedGain = Math.Max(current.HighestUsedGain, _cvbsAgcGain.Value)
            };
        }

        return _cvbsAgcGain.Value;
    }

    private double[] ClampLineMediansFloat32(double[] data, int start, int end)
    {
        var medians = new double[frameSpec.OutputLineCount];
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

        return medians;
    }

    private static double Mean(double[] sortedValues, int start, int end)
    {
        if (end <= start)
        {
            start = 0;
            end = sortedValues.Length;
        }

        double sum = 0.0;
        for (int i = start; i < end; i++)
        {
            sum += sortedValues[i];
        }

        return sum / (end - start);
    }

    private static double Median(double[] values, int start, int end)
    {
        start = Math.Clamp(start, 0, values.Length);
        end = Math.Clamp(end, start, values.Length);
        if (end <= start)
        {
            return 0.0;
        }

        return NumpyReduction.MedianFloat64(values.AsSpan(start, end - start));
    }

    private static void SubtractRange(float[] data, int start, int end, double value)
    {
        for (int i = start; i < end; i++)
        {
            data[i] = (float)(data[i] - value);
        }
    }

    private static void SubtractLinear(float[] data, int start, int end, double from, double to)
    {
        int count = end - start;
        if (count <= 0)
        {
            return;
        }

        if (count == 1)
        {
            data[start] = (float)(data[start] - from);
            return;
        }

        double step = (to - from) / (count - 1);
        for (int i = 0; i < count; i++)
        {
            double level = i == count - 1 ? to : from + (i * step);
            data[start + i] = (float)(data[start + i] - level);
        }
    }

    private static ushort ClipToUInt16(double value)
    {
        double rounded = value + 0.5;
        if (rounded <= 0.0)
        {
            return 0;
        }

        if (rounded >= ushort.MaxValue)
        {
            return ushort.MaxValue;
        }

        return (ushort)rounded;
    }
}
