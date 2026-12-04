using System.Buffers.Binary;
using System.Text.Json;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal static class TbcVitsSampleReader
{
    internal static bool TryReadMetricTbcSlice(
        DecodeSession session,
        TbcDecodedField field,
        double[]? rawTbcSamples,
        (int Line, double StartUsec, double LengthUsec) slice,
        out double[] values)
        => rawTbcSamples is null
            ? TryReadTbcSlice(field.Samples, session, slice.Line, slice.StartUsec, slice.LengthUsec, out values)
            : TryReadTbcSlice(rawTbcSamples, session, slice.Line, slice.StartUsec, slice.LengthUsec, out values);

    internal static bool TryReadMetricTbcSlice(
        DecodeSession session,
        TbcDecodedField field,
        double[]? rawTbcSamples,
        string propertyName,
        out double[] values)
    {
        values = [];
        return TryReadConfiguredSlice(session.Parameters.SysParams, propertyName, out var slice)
            && TryReadMetricTbcSlice(session, field, rawTbcSamples, slice, out values);
    }

    internal static bool TryReadPreTbcSlice(
        DecodeSession session,
        TbcDecodedField field,
        bool isFirstField,
        string propertyName,
        int delaySamples,
        double[]? source,
        out double[] values)
    {
        values = [];
        return TryReadConfiguredSlice(session.Parameters.SysParams, propertyName, out var slice)
            && TryReadPreTbcSlice(
                session, field, isFirstField, slice.Line, slice.StartUsec, slice.LengthUsec, delaySamples, source, out values);
    }

    internal static IEnumerable<(int Line, double StartUsec, double LengthUsec)> ReadSliceTuples(
        JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement property) || property.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (JsonElement tuple in property.EnumerateArray())
        {
            if (TryParseSlice(tuple, out var slice))
            {
                yield return slice;
            }
        }
    }

    private static bool TryReadConfiguredSlice(
        JsonElement element, string propertyName, out (int Line, double StartUsec, double LengthUsec) slice)
    {
        slice = default;
        return element.TryGetProperty(propertyName, out JsonElement property) && TryParseSlice(property, out slice);
    }

    private static bool TryParseSlice(
        JsonElement tuple, out (int Line, double StartUsec, double LengthUsec) slice)
    {
        slice = default;
        if (tuple.ValueKind != JsonValueKind.Array || tuple.GetArrayLength() < 3)
        {
            return false;
        }

        slice = (tuple[0].GetInt32(), tuple[1].GetDouble(), tuple[2].GetDouble());
        return true;
    }

    internal static bool TryReadTbcSlice(
        ushort[] samples,
        DecodeSession session,
        int line,
        double startUsec,
        double lengthUsec,
        out double[] values)
    {
        values = [];
        if (!TryGetTbcSliceRange(session, line, startUsec, lengthUsec, samples.Length, out int start, out int end))
        {
            return false;
        }

        values = new double[end - start];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = samples[start + i];
        }

        return true;
    }

    internal static bool TryReadTbcSlice(
        double[] samples,
        DecodeSession session,
        int line,
        double startUsec,
        double lengthUsec,
        out double[] values)
    {
        values = [];
        if (!TryGetTbcSliceRange(session, line, startUsec, lengthUsec, samples.Length, out int start, out int end))
        {
            return false;
        }

        values = samples[start..end];
        return true;
    }

    internal static double[]? ReadFloat32TbcPayload(TbcDecodedField field)
    {
        if (field.OutputPayload is not { SampleFormat: TbcOutputSampleFormat.Float32 } payload
            || payload.SampleCount != field.Samples.Length)
        {
            return null;
        }

        var samples = new double[payload.SampleCount];
        ReadOnlySpan<byte> bytes = payload.Bytes;
        for (int i = 0; i < samples.Length; i++)
        {
            int bits = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(i * sizeof(float), sizeof(float)));
            samples[i] = BitConverter.Int32BitsToSingle(bits);
        }

        return samples;
    }

    internal static bool TryGetTbcSliceRange(
        DecodeSession session,
        int line,
        double startUsec,
        double lengthUsec,
        int sampleLength,
        out int start,
        out int end)
    {
        start = 0;
        end = 0;
        double begin = ((line - 1) * session.TbcFrameSpec.OutputLineLength)
            + (startUsec * JsonDouble(session.Parameters.SysParams, "outfreq"));
        start = (int)Math.Round(begin, MidpointRounding.ToEven);
        end = (int)Math.Round(
            begin + (lengthUsec * JsonDouble(session.Parameters.SysParams, "outfreq")),
            MidpointRounding.ToEven);
        return line > 0 && start >= 0 && end > start && end <= sampleLength;
    }
    internal static bool TryReadPreTbcSlice(
        DecodeSession session,
        TbcDecodedField field,
        bool isFirstField,
        int line,
        double startUsec,
        double lengthUsec,
        int delaySamples,
        double[]? source,
        out double[] values)
    {
        values = [];
        if (source is null || source.Length == 0 || lengthUsec <= 0.0)
        {
            return false;
        }

        double[] lineLocations = field.LineLocations.Locations;
        int physicalLine = line + LaserDiscPreTbcLineOffset(session, isFirstField);
        if (physicalLine <= 0 || physicalLine >= lineLocations.Length)
        {
            return false;
        }

        double nominalSamplesPerUsec = session.DecodeSampleRateHz / 1_000_000.0;
        double localLineLength = physicalLine + 1 < lineLocations.Length
            ? (lineLocations[physicalLine + 1] - lineLocations[physicalLine - 1]) / 2.0
            : lineLocations[physicalLine] - lineLocations[physicalLine - 1];
        double linePeriodUsec = JsonDouble(session.Parameters.SysParams, "line_period");
        double startSamplesPerUsec = double.IsFinite(localLineLength) && localLineLength > 0.0 && linePeriodUsec > 0.0
            ? localLineLength / linePeriodUsec
            : nominalSamplesPerUsec;
        double begin = lineLocations[physicalLine] + (startUsec * startSamplesPerUsec) - delaySamples;
        double end = begin + (lengthUsec * nominalSamplesPerUsec) + 1.0;
        int start = (int)Math.Floor(begin);
        int endIndex = (int)Math.Floor(end);
        if (start < 0 || endIndex <= start || endIndex > source.Length)
        {
            return false;
        }

        values = new double[endIndex - start];
        Array.Copy(source, start, values, 0, values.Length);
        return true;
    }

    private static int LaserDiscPreTbcLineOffset(DecodeSession session, bool isFirstField)
        => string.Equals(session.System, "PAL", StringComparison.OrdinalIgnoreCase)
            ? isFirstField ? 2 : 3
            : 0;

    private static double JsonDouble(JsonElement element, string propertyName)
    {
        return element.GetProperty(propertyName).GetDouble();
    }
}
