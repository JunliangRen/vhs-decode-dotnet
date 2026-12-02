namespace VHSDecode.Core.Tbc;

public sealed record Ire0AdjustOptions(
    bool BackPorch,
    bool HSync,
    int BackPorchStart,
    int BackPorchEnd,
    int Padding = 4);

public sealed record CvbsClampAgcOptions(
    double Speed,
    double GainFactor,
    double SetGain);

public sealed record CvbsAgcStatistics(
    double LowestDetectedGain,
    double HighestDetectedGain,
    double LowestUsedGain,
    double HighestUsedGain);

public sealed record TrackPhaseIre0OffsetOptions(
    int TrackPhase,
    double Offset0Hz,
    double Offset1Hz)
{
    public double GetOffsetHz(int fieldNumber, int? trackPhaseOverride = null)
    {
        int phase = (trackPhaseOverride ?? TrackPhase) ^ (fieldNumber & 1);
        return phase == 0 ? Offset0Hz : Offset1Hz;
    }
}

public sealed record TbcRenderedField(
    ushort[] Samples,
    TbcOutputPayload? OutputPayload = null,
    VideoOutputConverter? OutputConverter = null)
{
    internal int? CvbsFieldPhaseId { get; init; }
    internal double? CvbsBurstIre { get; init; }
    internal float[]? CvbsBlanking { get; init; }
}
