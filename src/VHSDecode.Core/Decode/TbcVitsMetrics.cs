using System.Buffers.Binary;
using System.Text.Json;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal static class TbcVitsMetrics
{
    internal sealed record LaserDiscNtscLine19ColorInfo(double Level, double PhaseDegrees, double RawSnr);

    internal static IReadOnlyDictionary<string, double> ComputeBasicVitsMetrics(
        DecodeSession session,
        TbcDecodedField field,
        bool isFirstField,
        TbcDecodedField? previousField = null,
        int? fieldPhaseId = null,
        int? previousFieldPhaseId = null)
    {
        Dictionary<string, double> metrics = [];
        if (field.Samples.Length == 0)
        {
            return metrics;
        }

        double[]? rawTbcSamples = ReadFloat32TbcPayload(field);
        bool quantizedOutput = rawTbcSamples is null;
        bool verboseLaserDisc = session.Spec.Name == "ld" && session.ExecutionOptions.VerboseVits;
        if (verboseLaserDisc)
        {
            AddLaserDiscVerboseTbcMetrics(metrics, session, field, isFirstField, previousField, fieldPhaseId, previousFieldPhaseId);
        }

        foreach ((int line, double startUsec, double lengthUsec) in ReadSliceTuples(session.Parameters.SysParams, "LD_VITS_whitelocs"))
        {
            bool read = rawTbcSamples is null
                ? TryReadTbcSlice(field.Samples, session, line, startUsec, lengthUsec, out double[] values)
                : TryReadTbcSlice(rawTbcSamples, session, line, startUsec, lengthUsec, out values);
            if (!read)
            {
                continue;
            }

            double mean = MeanIreNumpyFloat64(values, session, quantizedOutput);
            if (mean is >= 90.0 and <= 110.0)
            {
                AddRawMetric(metrics, "wSNR", CalcPeakSnr(values, session, quantizedOutput));
                if (verboseLaserDisc)
                {
                    AddRawMetric(metrics, "whiteIRE", mean);
                    if (TryReadPreTbcSlice(
                            session,
                            field,
                            isFirstField,
                            line,
                            startUsec,
                            lengthUsec,
                            (int)session.Filters.LdVideoWhiteOffset,
                            field.RawInputSamples,
                            out double[] whiteRawValues))
                    {
                        AddRawMetric(metrics, "whiteRFLevel", StandardDeviation(whiteRawValues));
                    }
                }

                break;
            }
        }

        if (TryReadMetricTbcSlice(session, field, rawTbcSamples, "blacksnr_slice", out double[] blackValues))
        {
            if (verboseLaserDisc)
            {
                if (TryReadPreTbcSlice(
                        session,
                        field,
                        isFirstField,
                        "blacksnr_slice",
                        delaySamples: (int)session.Filters.LdVideoSyncOffset,
                        source: field.RawInputSamples,
                        out double[] blackRawValues))
                {
                    AddRawMetric(metrics, "blackLineRFLevel", StandardDeviation(blackRawValues));
                }

                if (TryReadPreTbcSlice(
                        session,
                        field,
                        isFirstField,
                        "blacksnr_slice",
                        delaySamples: 0,
                        source: field.PreTbcVideoSamples,
                        out double[] blackPreTbcValues))
                {
                    AddRawMetric(
                        metrics,
                        "blackLinePreTBCIRE",
                        MeanPreTbcIreNumpyFloat32(blackPreTbcValues, session.VideoOutput));
                }

                AddRawMetric(
                    metrics,
                    "blackLinePostTBCIRE",
                    MeanPostTbcIreNumpy(blackValues, session, quantizedOutput));
            }

            AddRawMetric(metrics, "bPSNR", CalcPeakSnr(blackValues, session, quantizedOutput));
        }

        if (verboseLaserDisc
            && metrics.TryGetValue("blackLineRFLevel", out double blackLineRfLevel)
            && metrics.TryGetValue("whiteRFLevel", out double whiteRfLevel)
            && whiteRfLevel != 0.0)
        {
            AddRawMetric(metrics, "blackToWhiteRFRatio", blackLineRfLevel / whiteRfLevel);
        }

        return RoundMetrics(metrics, verboseLaserDisc);
    }

    private static void AddLaserDiscVerboseTbcMetrics(
        Dictionary<string, double> metrics,
        DecodeSession session,
        TbcDecodedField field,
        bool isFirstField,
        TbcDecodedField? previousField,
        int? fieldPhaseId,
        int? previousFieldPhaseId)
    {
        if (string.Equals(session.System, "NTSC", StringComparison.OrdinalIgnoreCase))
        {
            AddLaserDiscNtscVerboseTbcMetrics(metrics, session, field, isFirstField, previousField, fieldPhaseId, previousFieldPhaseId);
        }
        else
        {
            AddLaserDiscPalVerboseTbcMetrics(metrics, session, field, isFirstField);
        }
    }

    private static void AddLaserDiscNtscVerboseTbcMetrics(
        Dictionary<string, double> metrics,
        DecodeSession session,
        TbcDecodedField field,
        bool isFirstField,
        TbcDecodedField? previousField,
        int? fieldPhaseId,
        int? previousFieldPhaseId)
    {
        if (TryReadTbcSlice(field.Samples, session, line: 11, startUsec: 15.0, lengthUsec: 40.0, out double[] whiteFlag)
            && InRange(MeanIreNumpyFloat64(whiteFlag, session), 92.0, 108.0))
        {
            AddRawMetric(metrics, "ntscWhiteFlagSNR", CalcPeakSnr(whiteFlag, session));
        }

        if (TryComputeNtscLine19ColorInfo(session, field.Samples, fieldPhaseId ?? field.FieldPhaseId ?? 1, previousSamples: null, previousFieldPhaseId: null, out LaserDiscNtscLine19ColorInfo colorInfo))
        {
            AddRawMetric(metrics, "ntscLine19ColorPhase", colorInfo.PhaseDegrees);
            AddRawMetric(metrics, "ntscLine19ColorRawSNR", colorInfo.RawSnr);
        }

        if (TryReadTbcSlice(field.Samples, session, line: 19, startUsec: 36.0, lengthUsec: 10.0, out double[] grey))
        {
            AddRawMetric(metrics, "greyPSNR", CalcPeakSnr(grey, session));
            AddRawMetric(metrics, "greyIRE", MeanIreNumbaFloat64(grey, session));
        }

        if (TryReadPreTbcSlice(
                session,
                field,
                isFirstField,
                line: 19,
                startUsec: 36.0,
                lengthUsec: 10.0,
                delaySamples: (int)session.Filters.LdVideoWhiteOffset,
                source: field.RawInputSamples,
                out double[] greyRawValues))
        {
            AddRawMetric(metrics, "greyRFLevel", StandardDeviation(greyRawValues));
        }

        if (!isFirstField
            && previousField is { Samples.Length: > 0 }
            && TryComputeNtscLine19ColorInfo(
                session,
                field.Samples,
                fieldPhaseId ?? field.FieldPhaseId ?? 1,
                previousField.Samples,
                previousFieldPhaseId ?? previousField.FieldPhaseId ?? 1,
                out LaserDiscNtscLine19ColorInfo color3dInfo))
        {
            AddRawMetric(metrics, "ntscLine19Burst70IRE", color3dInfo.Level);
            AddRawMetric(metrics, "ntscLine19Color3DRawSNR", color3dInfo.RawSnr);
            if (TryReadTbcSlice(field.Samples, session, line: 19, startUsec: 5.5, lengthUsec: 2.4, out double[] currentBurst)
                && TryReadTbcSlice(previousField.Samples, session, line: 19, startUsec: 5.5, lengthUsec: 2.4, out double[] previousBurst)
                && currentBurst.Length == previousBurst.Length)
            {
                var diff = new double[currentBurst.Length];
                for (int i = 0; i < diff.Length; i++)
                {
                    diff[i] = (currentBurst[i] - previousBurst[i]) / 2.0;
                }

                AddRawMetric(
                    metrics,
                    "ntscLine19Burst0IRE",
                    Math.Sqrt(2.0) * StandardDeviationNumbaFloat64(diff) / session.VideoOutput.OutputScale);
            }
        }
    }

    private static void AddLaserDiscPalVerboseTbcMetrics(
        Dictionary<string, double> metrics,
        DecodeSession session,
        TbcDecodedField field,
        bool isFirstField)
    {
        if (isFirstField)
        {
            if (TryReadTbcSlice(field.Samples, session, line: 13, startUsec: 20.2, lengthUsec: 3.0, out double[] grey))
            {
                AddRawMetric(metrics, "greyPSNR", CalcPeakSnr(grey, session));
                AddRawMetric(metrics, "greyIRE", MeanIreNumbaFloat64(grey, session));
            }
        }
        else if (TryReadTbcSlice(field.Samples, session, line: 13, startUsec: 36.0, lengthUsec: 20.0, out double[] burst50))
        {
            AddRawMetric(
                metrics,
                "palVITSBurst50Level",
                StandardDeviationNumbaFloat64(burst50) / session.VideoOutput.OutputScale);
        }
    }

    private static bool TryReadTbcSlice(
        DecodeSession session,
        TbcDecodedField field,
        string propertyName,
        out double[] values)
    {
        values = [];
        if (!session.Parameters.SysParams.TryGetProperty(propertyName, out JsonElement property)
            || property.ValueKind != JsonValueKind.Array
            || property.GetArrayLength() < 3)
        {
            return false;
        }

        return TryReadTbcSlice(
            field.Samples,
            session,
            property[0].GetInt32(),
            property[1].GetDouble(),
            property[2].GetDouble(),
            out values);
    }

    private static bool TryReadTbcSlice(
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

    private static bool TryReadTbcSlice(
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

    private static bool TryReadMetricTbcSlice(
        DecodeSession session,
        TbcDecodedField field,
        double[]? rawTbcSamples,
        string propertyName,
        out double[] values)
    {
        values = [];
        if (!session.Parameters.SysParams.TryGetProperty(propertyName, out JsonElement property)
            || property.ValueKind != JsonValueKind.Array
            || property.GetArrayLength() < 3)
        {
            return false;
        }

        int line = property[0].GetInt32();
        double startUsec = property[1].GetDouble();
        double lengthUsec = property[2].GetDouble();
        return rawTbcSamples is null
            ? TryReadTbcSlice(field.Samples, session, line, startUsec, lengthUsec, out values)
            : TryReadTbcSlice(rawTbcSamples, session, line, startUsec, lengthUsec, out values);
    }

    private static double[]? ReadFloat32TbcPayload(TbcDecodedField field)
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

    internal static bool TryComputeNtscLine19ColorInfo(
        DecodeSession session,
        ushort[] samples,
        int fieldPhaseId,
        ushort[]? previousSamples,
        int? previousFieldPhaseId,
        out LaserDiscNtscLine19ColorInfo info)
    {
        info = new LaserDiscNtscLine19ColorInfo(0.0, 0.0, 0.0);
        if (!TryGetTbcSliceRange(session, line: 19, startUsec: 14.0, lengthUsec: 18.0, samples.Length, out int gateStart, out int gateEnd)
            || !IsNtscLine19ColorGateValid(samples, gateStart, gateEnd))
        {
            return false;
        }

        if (!TryGetTbcSliceRange(session, line: 19, startUsec: 0.0, lengthUsec: 40.0, samples.Length, out int lineStart, out int lineEnd))
        {
            return false;
        }

        float[] cbuffer = BuildNtscCombBuffer(samples, lineStart, lineEnd);
        if (previousSamples is not null)
        {
            if (!TryGetTbcSliceRange(session, line: 19, startUsec: 14.0, lengthUsec: 18.0, previousSamples.Length, out int previousGateStart, out int previousGateEnd)
                || !IsNtscLine19ColorGateValid(previousSamples, previousGateStart, previousGateEnd)
                || !TryGetTbcSliceRange(session, line: 19, startUsec: 0.0, lengthUsec: 40.0, previousSamples.Length, out int previousLineStart, out int previousLineEnd))
            {
                return false;
            }

            float[] previousCbuffer = BuildNtscCombBuffer(previousSamples, previousLineStart, previousLineEnd);
            int length = Math.Min(cbuffer.Length, previousCbuffer.Length);
            if (length == 0)
            {
                return false;
            }

            if (cbuffer.Length != length)
            {
                Array.Resize(ref cbuffer, length);
            }

            for (int i = 0; i < length; i++)
            {
                cbuffer[i] = (cbuffer[i] - previousCbuffer[i]) / 2.0f;
            }
        }

        SplitNtscCombIq(cbuffer, line: 19, fieldPhaseId: fieldPhaseId, out float[] si, out float[] sq);
        const int statsStart = 110;
        const int statsEnd = 230;
        if (si.Length < statsEnd || sq.Length < statsEnd)
        {
            return false;
        }

        int count = statsEnd - statsStart;
        var chromaMagnitude = new float[count];
        for (int i = 0; i < count; i++)
        {
            int sourceIndex = statsStart + i;
            float iValue = si[sourceIndex];
            float qValue = sq[sourceIndex];
            chromaMagnitude[i] = MathF.Sqrt((iValue * iValue) + (qValue * qValue));
        }

        float siMean = NumpyReduction.MeanFloat32(si.AsSpan(statsStart, count));
        float sqMean = NumpyReduction.MeanFloat32(sq.AsSpan(statsStart, count));
        (float signal, float noise) = NumpyReduction.MeanStandardDeviationFloat32(chromaMagnitude);
        float phase = (MathF.Atan2(siMean, sqMean) * 180.0f) / (float)Math.PI;
        if (phase < 0.0)
        {
            phase += 360.0f;
        }

        float rawSnr = 20.0f * MathF.Log10(signal / noise);
        info = new LaserDiscNtscLine19ColorInfo(signal / (2.0 * session.VideoOutput.OutputScale), phase, rawSnr);
        return true;
    }

    private static bool IsNtscLine19ColorGateValid(ushort[] samples, int start, int end)
    {
        ushort min = ushort.MaxValue;
        ushort max = ushort.MinValue;
        for (int i = start; i < end; i++)
        {
            min = Math.Min(min, samples[i]);
            max = Math.Max(max, samples[i]);
        }

        return max < 100.0 && min > 40.0;
    }

    private static float[] BuildNtscCombBuffer(ushort[] samples, int start, int end)
    {
        var data = new float[end - start];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = samples[start + i];
        }

        var cbuffer = new float[data.Length];
        for (int i = 2; i < cbuffer.Length - 2; i++)
        {
            cbuffer[i] = ((data[i - 2] + data[i + 2]) / 2.0f) - data[i];
        }

        return cbuffer;
    }

    private static void SplitNtscCombIq(float[] cbuffer, int line, int fieldPhaseId, out float[] si, out float[] sq)
    {
        sq = new float[(cbuffer.Length + 1) / 2];
        si = new float[cbuffer.Length / 2];
        for (int i = 0; i < sq.Length; i++)
        {
            sq[i] = cbuffer[i * 2];
        }

        for (int i = 0; i < si.Length; i++)
        {
            si[i] = cbuffer[(i * 2) + 1];
        }

        bool linePhase = (line % 2) == 0
            ? fieldPhaseId is 1 or 4
            : fieldPhaseId is 2 or 3;
        if (!linePhase)
        {
            for (int i = 0; i < si.Length; i += 2)
            {
                si[i] = -si[i];
            }

            for (int i = 1; i < sq.Length; i += 2)
            {
                sq[i] = -sq[i];
            }
        }
        else
        {
            for (int i = 1; i < si.Length; i += 2)
            {
                si[i] = -si[i];
            }

            for (int i = 0; i < sq.Length; i += 2)
            {
                sq[i] = -sq[i];
            }
        }
    }

    private static double MeanPreTbcIreNumpyFloat32(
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

    private static bool TryGetTbcSliceRange(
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

    private static bool TryReadPreTbcSlice(
        DecodeSession session,
        TbcDecodedField field,
        bool isFirstField,
        string propertyName,
        int delaySamples,
        double[]? source,
        out double[] values)
    {
        values = [];
        if (!session.Parameters.SysParams.TryGetProperty(propertyName, out JsonElement property)
            || property.ValueKind != JsonValueKind.Array
            || property.GetArrayLength() < 3)
        {
            return false;
        }

        return TryReadPreTbcSlice(
            session,
            field,
            isFirstField,
            property[0].GetInt32(),
            property[1].GetDouble(),
            property[2].GetDouble(),
            delaySamples,
            source,
            out values);
    }

    private static bool TryReadPreTbcSlice(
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

    private static IEnumerable<(int Line, double StartUsec, double LengthUsec)> ReadSliceTuples(JsonElement element, string propertyName)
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

            yield return (tuple[0].GetInt32(), tuple[1].GetDouble(), tuple[2].GetDouble());
        }
    }

    private static double CalcPeakSnr(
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

    private static double MeanIreNumpyFloat64(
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

    private static double MeanIreNumbaFloat64(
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

    private static double MeanPostTbcIreNumpy(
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

    private static void AddRawMetric(Dictionary<string, double> metrics, string name, double value)
    {
        metrics[name] = value;
    }

    private static IReadOnlyDictionary<string, double> RoundMetrics(
        IReadOnlyDictionary<string, double> metrics,
        bool verbose)
    {
        IEnumerable<string> names = verbose ? metrics.Keys : ["wSNR", "bPSNR"];
        var roundedMetrics = new Dictionary<string, double>();
        foreach (string name in names)
        {
            if (!metrics.TryGetValue(name, out double value))
            {
                continue;
            }

            double rounded = RoundMetadataFloat(value, MetricRoundingPlaces(name));
            if (double.IsFinite(rounded))
            {
                roundedMetrics[name] = rounded;
            }
        }

        return roundedMetrics;
    }

    private static int MetricRoundingPlaces(string name)
    {
        if (name.Contains("Ratio", StringComparison.Ordinal))
        {
            return 4;
        }

        return name.Contains("Burst", StringComparison.Ordinal) ? 3 : 1;
    }

    private static double StandardDeviation(IReadOnlyList<double> values)
        => StandardDeviationNumpyFloat64(values);

    private static double StandardDeviationNumbaFloat64(ReadOnlySpan<double> values)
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

    private static bool InRange(double value, double minimum, double maximum)
        => value >= minimum && value <= maximum;

    private static int LaserDiscPreTbcLineOffset(DecodeSession session, bool isFirstField)
        => string.Equals(session.System, "PAL", StringComparison.OrdinalIgnoreCase)
            ? isFirstField ? 2 : 3
            : 0;

    internal static double RoundMetadataFloat(double value, int places)
    {
        double scale = Math.Pow(10.0, places);
        return Math.Round(value * scale, MidpointRounding.ToEven) / scale;
    }

    private static double JsonDouble(JsonElement element, string propertyName)
    {
        return element.GetProperty(propertyName).GetDouble();
    }
}
