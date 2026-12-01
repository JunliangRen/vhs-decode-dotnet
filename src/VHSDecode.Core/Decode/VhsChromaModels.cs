using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

public sealed record AutomaticChromaGainResult(double[] Samples, double MeanBurstRms);

public sealed record CurrentAutomaticChromaGainResult(
    double MeanBurstAmplitude,
    double NoiseFloor);

public sealed record ChromaBurstDemodulationResult(
    double PhaseDegrees,
    double PhaseOffsetDegrees,
    double Magnitude,
    double I,
    double Q)
{
    public int Start { get; init; }

    public int End { get; init; }

    public double Center { get; init; }

    public double Amplitude { get; init; }

    public double Dc { get; init; }

    public double FrequencyHz { get; init; }
}

internal readonly record struct ChromaBurstDemodulationValue(
    double PhaseDegrees,
    double PhaseOffsetDegrees,
    double Magnitude,
    double I,
    double Q)
{
    public int Start { get; init; }

    public int End { get; init; }

    public double Center { get; init; }

    public double Amplitude { get; init; }

    public double Dc { get; init; }

    public double FrequencyHz { get; init; }

    public ChromaBurstDemodulationResult ToPublicResult()
        => new(
            PhaseDegrees,
            PhaseOffsetDegrees,
            Magnitude,
            I,
            Q)
        {
            Start = Start,
            End = End,
            Center = Center,
            Amplitude = Amplitude,
            Dc = Dc,
            FrequencyHz = FrequencyHz
        };
}

public sealed record ChromaPhaseLine(
    int LineNumber,
    int PhaseRotation,
    double BurstPhaseDegrees = 0.0,
    double BurstPhaseOffsetDegrees = 0.0,
    double BurstMagnitude = 0.0,
    double I = 0.0,
    double Q = 0.0)
{
    public int BurstStart { get; init; }

    public int BurstEnd { get; init; }

    public double BurstCenter { get; init; }

    public double BurstAmplitude { get; init; }

    public double BurstDc { get; init; }

    public double BurstFrequencyHz { get; init; }

    internal double PhaseCorrectionRadians { get; init; }
}

public sealed record ChromaPhaseSequenceResult(
    int NextChromaRotationIndex,
    ChromaPhaseLine[] PhaseSequence,
    int BurstDetectedLine,
    double BurstMagnitudeAverage,
    double BurstPhaseAverageDegrees,
    double EvenBurstPhaseAverageDegrees,
    double OddBurstPhaseAverageDegrees);

public sealed record ChromaCarrierEstimate(
    double NominalCarrierHz,
    double PeakCarrierHz,
    double CarrierHz,
    double OffsetHz,
    double PhaseRadians);

public sealed record VhsChromaFieldOptions(
    string ColorSystem,
    int OutputLineLength,
    int OutputLineCount,
    double OutputSampleRateHz,
    double FscMHz,
    double ColorUnderCarrierHz,
    int BurstStart,
    int BurstEnd,
    double BurstAbsRef,
    int[]? ChromaRotation,
    bool DisableComb,
    bool DisablePhaseCorrection,
    bool EnableColorKiller,
    bool DetectChromaTrackPhase)
{
    public int WorkerThreads { get; init; } = 1;

    public TransferFunction? FinalFilter { get; init; }

    public IReadOnlyList<SosSection>? FinalSosFilter { get; init; }

    internal ChromaSuperGaussianFinalFilter? SuperGaussianFinalFilter
    {
        get;
        init;
    }

    public TransferFunction? ChromaDeemphasisFilter { get; init; }

    public TransferFunction? ChromaPreFilter { get; init; }

    public IReadOnlyList<SosSection>? ChromaPreSosFilter { get; init; }

    public TransferFunction? ChromaAudioNotchFilter { get; init; }

    public TransferFunction? ChromaVideoNotchFilter { get; init; }

    public int ChromaPreFilterMoveSamples { get; init; }

    public bool ChromaAfcTrackCarrier { get; init; }

    public double ChromaAfcLineFrequencyHz { get; init; }

    public double ChromaAfcFineTuneStepHz { get; init; }

    public ChromaAfcMeasurementFilterSet? ChromaAfcMeasurementFilters { get; init; }

    public double ChromaAfcPreFilterLowHz { get; init; }

    public double ChromaAfcPreFilterUpperRatio { get; init; }

    public int ChromaAfcPreFilterOrder { get; init; }

    public double ChromaAfcDecodeSampleRateHz { get; init; }

    public bool DisableBurstHsync { get; init; }

    public int? InitialChromaRotationIndex { get; init; }

    internal bool UseCurrentChromaProcessing { get; init; }

    internal int SyncTipLength { get; init; }

    internal int ChromaBurstFitMaximumIterations { get; init; } =
        CurrentChromaBurstFitter.DefaultMaximumIterations;

    internal double CtiMix { get; init; }

    internal long CtiWidth { get; init; } = 2;
}

public sealed record VhsChromaFieldResult(
    ushort[] Samples,
    int BurstDetectedLine,
    int? FieldPhaseId,
    int NextChromaRotationIndex,
    ChromaPhaseSequenceResult Phase)
{
    public ChromaCarrierEstimate? CarrierEstimate { get; init; }
}

internal sealed record VhsChromaPhaseAnalysis(
    ChromaPhaseSequenceResult Phase,
    double[][] Heterodyne,
    double HeterodyneCarrierHz,
    double HeterodynePhaseRadians);


public delegate ChromaBurstDemodulationResult ChromaBurstProbe(
    int lineNumber,
    int phaseRotation,
    double lineScale);
