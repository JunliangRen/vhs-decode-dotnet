using System.Numerics;

namespace VHSDecode.Core.Dsp;

public sealed record DecodeFilterSet(
    Complex[] RfVideo,
    Complex[] RfHighPass,
    Complex[] RfMtf,
    Complex[] Video,
    Complex[] VideoLowPass,
    Complex[] VideoLowPass05,
    Complex[]? LdEfm,
    double[] RfVideoMagnitude,
    double[] RfHighPassMagnitude,
    double[] RfMtfMagnitude,
    double[] VideoMagnitude,
    double[] VideoLowPassMagnitude,
    double[] VideoLowPass05Magnitude,
    double[]? LdEfmMagnitude,
    LaserDiscAnalogAudioFilterSet? LdAnalogAudio = null,
    Complex[]? LdAc3 = null,
    double[]? LdAc3Magnitude = null,
    Complex[]? ChromaBurst = null,
    double[]? ChromaBurstMagnitude = null,
    int ChromaOffsetSamples = 0,
    Complex[]? LdVideoBurst = null,
    double[]? LdVideoBurstMagnitude = null,
    Complex[]? LdVideoPilot = null,
    double[]? LdVideoPilotMagnitude = null,
    Complex[]? CvbsVideoBurst = null,
    double[]? CvbsVideoBurstMagnitude = null,
    SosSection[]? ChromaBurstSos = null,
    TransferFunction? ChromaBurstAudioNotch = null,
    TransferFunction? ChromaBurstVideoNotch = null,
    SosSection[]? VhsEnvelopeSos = null,
    SosSection[]? VhsRfTopSos = null)
{
    public const int DefaultVideoLowPass05Offset = 32;

    public const int DefaultLdVideoBurstOffset = 40;

    public int VideoLowPass05Offset { get; init; }

    public int LdVideoBurstOffset { get; init; }

    public int RfHighPassOffset { get; init; }

    public double LdVideoWhiteOffset { get; init; }

    public double LdVideoSyncOffset { get; init; }

    public bool ChromaBurstUsesDemodulatedVideo { get; init; }

    internal Complex[]? CurrentChromaBlockGain { get; init; }
}

public sealed record DecodeFilterOptions(
    double? VideoNotchHz = null,
    double VideoNotchQ = 10.0,
    bool LdNtscColorNotch = false,
    bool LdPalV4300DNotch = false,
    bool LdVideoGroupDelayEqualizer = true,
    bool LdNtscAnalogAudioNotch = false,
    bool LdDecodeDigitalAudio = true,
    bool LdDecodeAnalogAudio = false,
    double? LdAudioFilterWidthHz = null,
    double? LdMtfLevel = null,
    double LdMtfOffset = 0.0,
    bool LdClipDemodForVideo = false,
    double FmAudioNotchQ = 0.0,
    RfHighBoostOptions? RfHighBoost = null,
    DiffDemodRepairOptions? DiffDemodRepair = null,
    double? BetamaxFscNotchHz = null,
    ChromaTrapOptions? ChromaTrap = null,
    SharpnessEqOptions? SharpnessEq = null,
    NonlinearDeemphasisOptions? NonlinearDeemphasis = null,
    SubDeemphasisOptions? SubDeemphasis = null,
    bool ExportRawTbc = false,
    bool UseChromaAfc = false,
    RfFmDemodulatorMode FmDemodulatorMode = RfFmDemodulatorMode.ConjugateProduct)
{
    internal bool UseCurrentVhsFilters { get; init; }
}

public enum RfFmDemodulatorMode
{
    ConjugateProduct,
    VhsRustApproximation
}

public sealed record RfHighBoostOptions(double Multiplier, double LowHz, double HighHz);

public sealed record DiffDemodRepairOptions(double MaxValue);

public sealed record ChromaTrapOptions(double FscHz);

public sealed record SharpnessEqOptions(double Level, double CornerHz, double TransitionHz, int OrderLimit);

public sealed record NonlinearDeemphasisOptions(
    double HighPassHz,
    double? BandPassUpperHz,
    int Order,
    double LimitLow,
    double LimitHigh);

public sealed record SubDeemphasisOptions(
    double HighPassHz,
    double? BandPassUpperHz,
    int Order,
    double AmplitudeLowPassHz,
    double Deviation,
    double ExponentialScaling,
    double? Scaling1,
    double? Scaling2,
    double? LogisticMid,
    double? LogisticRate,
    double? StaticFactor);

public sealed record ChromaAfcMeasurementFilterSet(
    SosSection[] HighPass,
    SosSection[] LowPass);

public sealed record LaserDiscAnalogAudioFilterSet(
    LaserDiscAnalogAudioChannelFilter Left,
    LaserDiscAnalogAudioChannelFilter Right,
    int DecimationFactor);

public sealed record LaserDiscAnalogAudioChannelFilter(
    int LowBin,
    int BinCount,
    double SliceSampleRateHz,
    double LowFrequencyHz,
    double CenterFrequencyHz,
    Complex[] Stage1Filter,
    Complex[] Stage2Filter);
