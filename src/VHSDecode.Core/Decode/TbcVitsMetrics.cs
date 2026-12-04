using static VHSDecode.Core.Decode.TbcVitsMetricProjection;
using static VHSDecode.Core.Decode.TbcVitsSampleReader;
using static VHSDecode.Core.Decode.TbcVitsStatistics;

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
            LaserDiscVitsMetrics.AddVerboseMetrics(metrics, session, field, isFirstField, previousField, fieldPhaseId, previousFieldPhaseId);
        }

        foreach ((int line, double startUsec, double lengthUsec) in ReadSliceTuples(session.Parameters.SysParams, "LD_VITS_whitelocs"))
        {
            if (!TryReadMetricTbcSlice(session, field, rawTbcSamples, (line, startUsec, lengthUsec), out double[] values))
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

    internal static bool TryComputeNtscLine19ColorInfo(
        DecodeSession session,
        ushort[] samples,
        int fieldPhaseId,
        ushort[]? previousSamples,
        int? previousFieldPhaseId,
        out LaserDiscNtscLine19ColorInfo info)
        => LaserDiscVitsMetrics.TryComputeNtscLine19ColorInfo(session, samples, fieldPhaseId, previousSamples, previousFieldPhaseId, out info);

    internal static double StandardDeviationNumpyFloat64(IReadOnlyList<double> values)
        => TbcVitsStatistics.StandardDeviationNumpyFloat64(values);

    internal static double RoundMetadataFloat(double value, int places)
        => TbcVitsMetricProjection.RoundMetadataFloat(value, places);
}
