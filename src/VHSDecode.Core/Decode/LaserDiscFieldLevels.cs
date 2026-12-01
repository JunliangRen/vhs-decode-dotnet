using System.Text.Json;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

public sealed record LaserDiscVitsLevelSlice(
    int Line,
    double StartUsec,
    double LengthUsec,
    double Percentile);

public sealed record LaserDiscAgcOptions(
    double ColorBurstEndUsec,
    double ActiveVideoStartUsec,
    IReadOnlyList<LaserDiscVitsLevelSlice> WhiteSlices);

public sealed record LaserDiscRfMetricOptions(
    IReadOnlyList<LaserDiscVitsLevelSlice> WhiteSlices,
    LaserDiscVitsLevelSlice BlackSlice,
    int VideoWhiteDelaySamples,
    int VideoSyncDelaySamples);

internal sealed class LaserDiscFieldLevels(
    LaserDiscLineTiming lineTiming,
    TbcFrameSpec frameSpec,
    string system,
    LaserDiscAgcOptions? agcOptions,
    LaserDiscRfMetricOptions? rfMetricOptions)
{
    internal (VideoOutputConverter? Converter, bool Adjusted) ResolveAgcConverter(
        RfDecodedSpan span,
        IReadOnlyList<double> lineLocations,
        bool isFirstField,
        int initialSyncConfidence,
        VideoOutputConverter baseConverter,
        VideoOutputConverter? previousConverter,
        int fieldNumber,
        Action<string, string>? diagnosticLogger)
    {
        if (agcOptions is null)
        {
            return (null, false);
        }

        VideoOutputConverter current = previousConverter ?? baseConverter;
        if (!isFirstField || initialSyncConfidence <= 80)
        {
            return (previousConverter, false);
        }

        (double syncHz, double ire0Hz, double ire100Hz) = DetectAgcLevels(
            span,
            lineLocations,
            // v0.4.0's detectLevels uses rf.linelen for wow adjustment,
            // not the per-field pulse-derived mean line length.
            lineTiming.NominalLineLength,
            current,
            isFirstField);
        double syncIreDiff = Math.Abs(current.HzToIre(syncHz) - current.VSyncIre);
        double ire0Diff = Math.Abs(current.HzToIre(ire0Hz));
        double acceptableDifference = fieldNumber > 0 ? 2.0 : 0.5;
        if (Math.Max(syncIreDiff, ire0Diff) <= acceptableDifference)
        {
            return (current, false);
        }

        double hzIre = (ire100Hz - ire0Hz) / 100.0;
        if (!double.IsFinite(hzIre) || hzIre == 0.0)
        {
            return (current, false);
        }

        double vsyncIre = (syncHz - ire0Hz) / hzIre;
        if (!double.IsFinite(vsyncIre))
        {
            return (current, false);
        }

        if (vsyncIre > -20.0)
        {
            diagnosticLogger?.Invoke(
                "WARNING",
                FormatLaserDiscAgcMalfunctionWarning(fieldNumber, vsyncIre));
            return (current, false);
        }

        var adjustedConverter = new VideoOutputConverter(
            ire0Hz,
            hzIre,
            current.OutputZero,
            vsyncIre,
            current.OutputScale);
        return (adjustedConverter, true);
    }

    private static string FormatLaserDiscAgcMalfunctionWarning(int fieldNumber, double vsyncIre)
    {
        string roundedVsyncIre = Math.Round(vsyncIre, 2, MidpointRounding.ToEven)
            .ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture);
        return $"At field #{fieldNumber}, Auto-level detection malfunction "
            + $"(vsync IRE computed at {roundedVsyncIre}, nominal ~= -40), possible disk skipping";
    }

    internal (double SyncHz, double Ire0Hz, double Ire100Hz) DetectAgcLevels(
        RfDecodedSpan span,
        IReadOnlyList<double> lineLocations,
        double meanLineLength,
        VideoOutputConverter current,
        bool isFirstField)
    {
        ReadOnlySpan<double> syncReference = span.VideoLowPass is { Length: > 0 } lowPass
            ? lowPass
            : span.Video;
        int lineOffset = LaserDiscLineOffset(isFirstField);
        var syncLevels = new List<double>();
        var blankLevels = new List<double>();
        var whiteLevels = new List<double>();

        LaserDiscAgcOptions options = agcOptions!;
        foreach (LaserDiscVitsLevelSlice slice in options.WhiteSlices)
        {
            if (!TryGetLineSlice(
                    span.Video,
                    lineLocations,
                    slice.Line + lineOffset,
                    slice.StartUsec,
                    slice.LengthUsec,
                    out int start,
                    out int length))
            {
                continue;
            }

            double whiteHz = Percentile(span.Video.AsSpan(start, length), slice.Percentile);
            double whiteIre = current.HzToIre(whiteHz);
            if (whiteIre >= 95.0 && whiteIre <= 110.0)
            {
                whiteLevels.Add(whiteHz);
            }
        }

        int outputLines = Math.Min(frameSpec.OutputLineCount, lineLocations.Count - 1 - lineOffset);
        for (int line = 12; line < outputLines; line++)
        {
            int physicalLine = line + lineOffset;
            if (!TryGetLineSlice(syncReference, lineLocations, physicalLine, 0.25, 4.0, out int syncStart, out int syncLength)
                || !TryGetLineSlice(
                    syncReference,
                    lineLocations,
                    physicalLine,
                    options.ColorBurstEndUsec + 0.25,
                    options.ActiveVideoStartUsec - options.ColorBurstEndUsec - 0.5,
                    out int blankStart,
                    out int blankLength))
            {
                continue;
            }

            double thisLineLength = lineLocations[physicalLine] - lineLocations[physicalLine - 1];
            double adjustment = thisLineLength == 0.0 ? 0.0 : meanLineLength / thisLineLength;
            if (adjustment < 0.98 || adjustment > 1.02)
            {
                continue;
            }

            syncLevels.Add(NumbaReduction.MedianFloat32(syncReference.Slice(syncStart, syncLength)) / adjustment);
            blankLevels.Add(NumbaReduction.MedianFloat32(syncReference.Slice(blankStart, blankLength)) / adjustment);
        }

        double syncHz = syncLevels.Count > 0
            ? NumpyReduction.MedianFloat64(syncLevels.ToArray())
            : current.IreToHz(current.VSyncIre);
        double ire0Hz = blankLevels.Count > 0
            ? NumpyReduction.MedianFloat64(blankLevels.ToArray())
            : current.IreToHz(0.0);
        double ire100Hz = whiteLevels.Count > 0
            ? NumpyReduction.MedianFloat64(whiteLevels.ToArray())
            : current.IreToHz(100.0);
        return (syncHz, ire0Hz, ire100Hz);
    }

    private int LaserDiscLineOffset(bool isFirstField)
        => LaserDiscLineTiming.FieldLineOffset(FormatCatalog.ParentSystem(system) == "PAL", isFirstField);

    internal double? ComputeBlackToWhiteRfRatio(
        ReadOnlySpan<double> rawInput,
        ReadOnlySpan<ushort> output,
        IReadOnlyList<double> lineLocations,
        bool isFirstField,
        VideoOutputConverter converter)
    {
        if (rfMetricOptions is null || rawInput.IsEmpty || output.IsEmpty)
        {
            return null;
        }

        double? whiteRfLevel = null;
        foreach (LaserDiscVitsLevelSlice slice in rfMetricOptions.WhiteSlices)
        {
            if (!TryGetTbcMetricSlice(output, slice, out ReadOnlySpan<ushort> whiteOutput))
            {
                continue;
            }

            Span<double> whiteIreValues = whiteOutput.Length <= 1_024
                ? stackalloc double[whiteOutput.Length]
                : new double[whiteOutput.Length];
            for (int i = 0; i < whiteOutput.Length; i++)
            {
                whiteIreValues[i] = converter.OutputToIreWithUInt16Subtraction(whiteOutput[i]);
            }

            double whiteIre = NumpyReduction.MeanFloat64(whiteIreValues);
            if (whiteIre < 90.0 || whiteIre > 110.0)
            {
                continue;
            }

            if (TryGetRawRfMetricSlice(
                    rawInput,
                    lineLocations,
                    slice,
                    isFirstField,
                    rfMetricOptions.VideoWhiteDelaySamples,
                    out ReadOnlySpan<double> whiteRaw))
            {
                whiteRfLevel = NumpyReduction.MeanStandardDeviationFloat64(whiteRaw).StandardDeviation;
            }

            break;
        }

        if (!whiteRfLevel.HasValue || whiteRfLevel.Value == 0.0)
        {
            return null;
        }

        if (!TryGetRawRfMetricSlice(
                rawInput,
                lineLocations,
                rfMetricOptions.BlackSlice,
                isFirstField,
                rfMetricOptions.VideoSyncDelaySamples,
                out ReadOnlySpan<double> blackRaw))
        {
            return null;
        }

        double blackRfLevel = NumpyReduction.MeanStandardDeviationFloat64(blackRaw).StandardDeviation;
        double ratio = blackRfLevel / whiteRfLevel.Value;
        return double.IsFinite(ratio)
            ? Math.Round(ratio * 10_000.0, MidpointRounding.ToEven) / 10_000.0
            : null;
    }

    private bool TryGetTbcMetricSlice(
        ReadOnlySpan<ushort> output,
        LaserDiscVitsLevelSlice slice,
        out ReadOnlySpan<ushort> values)
    {
        double begin = ((slice.Line - 1) * frameSpec.OutputLineLength)
            + (slice.StartUsec * (frameSpec.OutputSampleRateHz / 1_000_000.0));
        int start = (int)Math.Round(begin, MidpointRounding.ToEven);
        int end = (int)Math.Round(
            begin + (slice.LengthUsec * (frameSpec.OutputSampleRateHz / 1_000_000.0)),
            MidpointRounding.ToEven);
        if (slice.Line <= 0 || start < 0 || end <= start || end > output.Length)
        {
            values = default;
            return false;
        }

        values = output.Slice(start, end - start);
        return true;
    }

    private bool TryGetRawRfMetricSlice(
        ReadOnlySpan<double> rawInput,
        IReadOnlyList<double> lineLocations,
        LaserDiscVitsLevelSlice slice,
        bool isFirstField,
        int delaySamples,
        out ReadOnlySpan<double> values)
    {
        int physicalLine = slice.Line + LaserDiscLineOffset(isFirstField);
        if (physicalLine <= 0 || physicalLine >= lineLocations.Count || slice.LengthUsec <= 0.0)
        {
            values = default;
            return false;
        }

        double begin = lineLocations[physicalLine]
            + (slice.StartUsec * lineTiming.SamplesPerMicrosecond(lineLocations, physicalLine));
        int start = (int)Math.Floor(begin) - delaySamples;
        int end = (int)Math.Floor(begin + lineTiming.UsecToSamples(slice.LengthUsec) + 1.0) - delaySamples;
        if (start < 0 || end <= start || end > rawInput.Length)
        {
            values = default;
            return false;
        }

        values = rawInput.Slice(start, end - start);
        return true;
    }

    private bool TryGetLineSlice(
        ReadOnlySpan<double> source,
        IReadOnlyList<double> lineLocations,
        int line,
        double startUsec,
        double lengthUsec,
        out int start,
        out int length)
    {
        start = 0;
        length = 0;
        if (line <= 0 || line >= lineLocations.Count || lengthUsec <= 0.0)
        {
            return false;
        }

        double lineSamplesPerUsec = lineTiming.SamplesPerMicrosecond(lineLocations, line);
        double begin = lineLocations[line] + (startUsec * lineSamplesPerUsec);
        double end = begin + lineTiming.UsecToSamples(lengthUsec) + 1.0;
        start = Math.Clamp((int)begin, 0, source.Length);
        int endIndex = Math.Clamp((int)end, start, source.Length);
        length = endIndex - start;
        return length > 0;
    }

    internal static double Percentile(ReadOnlySpan<double> values, double percentile)
    {
        if (percentile < 0.0 || percentile > 100.0 || double.IsNaN(percentile))
        {
            throw new ArgumentOutOfRangeException(nameof(percentile));
        }

        if (values.IsEmpty)
        {
            throw new IndexOutOfRangeException("Cannot compute a percentile of an empty array.");
        }

        // LD demodulation stores these slices as float32. NumPy keeps the
        // virtual index in float64 but weak-scalar interpolation in float32.
        var sorted = new float[values.Length];
        bool hasNaN = false;
        for (int i = 0; i < values.Length; i++)
        {
            sorted[i] = (float)values[i];
            hasNaN |= float.IsNaN(sorted[i]);
        }

        if (hasNaN)
        {
            return double.NaN;
        }

        Array.Sort(sorted);
        double quantile = percentile / 100.0;
        double position = (sorted.Length * quantile)
            + (1.0 + (quantile * -1.0))
            - 1.0;
        int left;
        int right;
        if (position >= sorted.Length - 1)
        {
            left = sorted.Length - 1;
            right = left;
        }
        else if (position < 0.0)
        {
            left = 0;
            right = 0;
        }
        else
        {
            left = (int)Math.Floor(position);
            right = left + 1;
        }

        double fraction = position - left;
        float difference = sorted[right] - sorted[left];
        float leftProduct = difference * (float)fraction;
        float result = sorted[left] + leftProduct;
        if (fraction >= 0.5)
        {
            float rightProduct = difference * (float)(1.0 - fraction);
            result = sorted[right] - rightProduct;
        }

        return result;
    }

    internal static LaserDiscRfMetricOptions? BuildRfMetricOptions(
        string commandName,
        FormatParameterSet parameters,
        DecodeFilterSet filters)
    {
        if (commandName != "ld")
        {
            return null;
        }

        List<LaserDiscVitsLevelSlice> whiteSlices = ReadLaserDiscVitsLevelSlices(
            parameters.SysParams,
            "LD_VITS_whitelocs",
            defaultPercentile: 50.0).ToList();
        LaserDiscVitsLevelSlice? blackSlice = ReadLaserDiscVitsLevelSlice(
            parameters.SysParams,
            "blacksnr_slice",
            defaultPercentile: 50.0);
        return whiteSlices.Count == 0 || blackSlice is null
            ? null
            : new LaserDiscRfMetricOptions(
                whiteSlices,
                blackSlice,
                (int)filters.LdVideoWhiteOffset,
                (int)filters.LdVideoSyncOffset);
    }

    internal static LaserDiscAgcOptions? BuildAgcOptions(
        string commandName,
        FormatParameterSet parameters,
        LaserDiscAudioOptions? audioOptions)
    {
        if (commandName != "ld" || audioOptions?.UseAgc != true)
        {
            return null;
        }

        double colorBurstEnd = ReadDoubleArrayValue(parameters.SysParams, "colorBurstUS", 1, fallback: 0.0);
        double activeVideoStart = ReadDoubleArrayValue(parameters.SysParams, "activeVideoUS", 0, fallback: colorBurstEnd + 1.0);
        var slices = new List<LaserDiscVitsLevelSlice>();
        slices.AddRange(ReadLaserDiscVitsLevelSlices(parameters.SysParams, "LD_VITS_whitelocs", defaultPercentile: 50.0));
        slices.AddRange(ReadLaserDiscVitsLevelSlices(parameters.SysParams, "LD_VITS_code_slices", defaultPercentile: 50.0));
        return new LaserDiscAgcOptions(colorBurstEnd, activeVideoStart, slices);
    }

    private static IEnumerable<LaserDiscVitsLevelSlice> ReadLaserDiscVitsLevelSlices(
        JsonElement element,
        string propertyName,
        double defaultPercentile)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement property) || property.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (JsonElement tuple in property.EnumerateArray())
        {
            if (tuple.ValueKind != JsonValueKind.Array || tuple.GetArrayLength() < 3)
            {
                continue;
            }

            yield return new LaserDiscVitsLevelSlice(
                tuple[0].GetInt32(),
                tuple[1].GetDouble(),
                tuple[2].GetDouble(),
                tuple.GetArrayLength() >= 4 ? tuple[3].GetDouble() : defaultPercentile);
        }
    }

    private static LaserDiscVitsLevelSlice? ReadLaserDiscVitsLevelSlice(
        JsonElement element,
        string propertyName,
        double defaultPercentile)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement tuple)
            || tuple.ValueKind != JsonValueKind.Array
            || tuple.GetArrayLength() < 3)
        {
            return null;
        }

        return new LaserDiscVitsLevelSlice(
            tuple[0].GetInt32(),
            tuple[1].GetDouble(),
            tuple[2].GetDouble(),
            tuple.GetArrayLength() >= 4 ? tuple[3].GetDouble() : defaultPercentile);
    }

    private static double ReadDoubleArrayValue(JsonElement element, string propertyName, int index, double fallback)
    {
        return element.TryGetProperty(propertyName, out JsonElement property)
            && property.ValueKind == JsonValueKind.Array
            && property.GetArrayLength() > index
            ? property[index].GetDouble()
            : fallback;
    }
}
