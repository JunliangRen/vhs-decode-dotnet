using VHSDecode.Core.Dsp;
using static VHSDecode.Core.Decode.TbcVitsMetricProjection;
using static VHSDecode.Core.Decode.TbcVitsSampleReader;
using static VHSDecode.Core.Decode.TbcVitsStatistics;
using LaserDiscNtscLine19ColorInfo = VHSDecode.Core.Decode.TbcVitsMetrics.LaserDiscNtscLine19ColorInfo;

namespace VHSDecode.Core.Decode;

internal static class LaserDiscVitsMetrics
{
    internal static void AddVerboseMetrics(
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

        // Release 4.0 demodulates the combined buffer in the current field phase.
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

    internal static bool IsNtscLine19ColorGateValid(ushort[] samples, int start, int end)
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
}
