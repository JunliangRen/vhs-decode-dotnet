using System.Numerics;
using System.Runtime.InteropServices;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Rf;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

public sealed record DecodeSession(
    DecodeCommandSpec Spec,
    string InputFile,
    string OutputBase,
    string System,
    FormatParameterSet Parameters,
    double BlackIre,
    double LevelAdjust,
    TbcDropoutDetectionOptions DropoutOptions,
    double DecodeSampleRateHz,
    int BlockLength,
    int BlockCut,
    int BlockCutEnd,
    IRfSampleLoader Loader,
    DecodeFilterSet Filters,
    DecodeFilterOptions FilterOptions,
    RfBlockDecodePipeline Pipeline,
    RfBlockStreamDecoder StreamDecoder,
    TbcFrameSpec TbcFrameSpec,
    VideoOutputConverter VideoOutput,
    TbcFieldRenderer TbcRenderer,
    HSyncRefineOptions HSyncRefineOptions,
    SyncDetectionOptions SyncDetectionOptions,
    TbcFieldDecodePipeline TbcFieldDecoder,
    TbcFieldOrderOptions FieldOrderOptions,
    DecodeExecutionOptions ExecutionOptions,
    DecodeRunBounds RunBounds,
    ChromaDecodeOptions? ChromaOptions,
    LaserDiscAudioOptions? LaserDiscAudioOptions,
    string? TestLdfOutputPath) : IDisposable
{
    private IRfSampleLoader _loader = Loader;

    public IRfSampleLoader Loader
    {
        get => _loader;
        init
        {
            _loader = value;
            MappedReadAhead = (value as IRfReadAheadSource)?.MappedReadAhead;
        }
    }

    internal IRfMappedReadAhead? MappedReadAhead { get; private init; } =
        (Loader as IRfReadAheadSource)?.MappedReadAhead;

    internal DecodeRuntimeReporter? RuntimeReporter { get; set; }
    internal bool UsesVhsCudaCurrentFft { get; init; }
    internal bool RestoreVhdCvbsLuma { get; init; }
    internal IReadOnlyList<DecodeInitializationDiagnostic> VhsParamsFileDiagnostics { get; set; } = [];

    public int SourceSamplesPerDecodeSample { get; init; } = 1;

    internal long ToSourceSampleLocation(long decodeSample)
    {
        if (SourceSamplesPerDecodeSample <= 0)
        {
            throw new InvalidOperationException(
                "The source/decode sample location scale must be positive.");
        }

        return checked(decodeSample * SourceSamplesPerDecodeSample);
    }

    public void Dispose()
    {
        try
        {
            TbcFieldDecoder.Dispose();
        }
        finally
        {
            try
            {
                StreamDecoder.Dispose();
            }
            finally
            {
                try
                {
                    Pipeline.Dispose();
                }
                finally
                {
                    if (Loader is IDisposable disposable)
                    {
                        disposable.Dispose();
                    }
                }
            }
        }
    }
}

public sealed record ChromaDecodeOptions(
    bool IsColorUnder,
    bool WriteChroma,
    bool SkipChroma,
    bool UseChromaAfc,
    bool DisableComb,
    bool ChromaDeemphasisFilter,
    bool ChromaAudioNotch,
    int ChromaOffsetSamples,
    bool DetectChromaTrackPhase,
    bool EnableColorKiller,
    bool DisableBurstHsync,
    bool DisablePhaseCorrection,
    bool UseOldRawChromaOutput)
{
    public double CtiMix { get; init; } = 1.0;

    public long CtiWidth { get; init; } = 2;
}

public sealed record DecodeExecutionOptions(
    int RequestedThreads,
    int WorkerThreads,
    BigInteger SeekFrame,
    bool WriteDebugData,
    bool Debug,
    string? DebugPlotPath,
    bool IgnoreLeadOut,
    bool VerboseVits,
    bool UseProfiler,
    bool CxAdcCompatibilityMode,
    DspBackend DspBackend,
    UpstreamBehaviorProfile UpstreamBehaviorProfile)
{
    public BigInteger RequestedThreadsInteger { get; init; } = new(RequestedThreads);

    public bool SuppressFileOutputs { get; init; }

    public ApproxProvider? ApproxProvider { get; init; }

    public ApproxResampler? ApproxResampler { get; init; }

    public ApproxPrecision? ApproxPrecision { get; init; }

    public bool ApproxPrecisionIsExplicit { get; init; }

    public bool ApproxProviderIsExplicit { get; init; }

    public bool ApproxProviderFellBackFromIpp { get; init; }

    public Architecture? ApproxProviderProcessArchitecture { get; init; }

    public string? ApproxProviderDiagnostic { get; init; }
}

internal sealed class DecodeThreadInitializationException(string message) : ArgumentException(message);

public sealed record LaserDiscAudioOptions(
    bool DecodeDigitalAudio,
    bool WritePreEfm,
    bool DecodeAnalogAudio,
    double AnalogAudioFrequency,
    bool UseNtscAudioRate,
    bool Ac3,
    bool WriteRfTbc,
    bool UseAgc,
    double? AudioFilterWidthHz)
{
    public BigInteger? AnalogAudioFrequencyInteger { get; init; }
}
