using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal enum DecodeSessionInputKind
{
    Native,
    Resampling,
    NativeVhs,
    HalfRateVhs,
    ScaledSigned8,
    VerifiedWrappedLaserDisc,
}

internal readonly record struct DecodeSessionInputPlan(
    DecodeSessionInputKind Kind,
    double InputRateMHz,
    bool FastContainerSeeking = false,
    bool ScaleSigned8ToPcm16 = false,
    bool PreferPyAvMappedRawFlacSeeking = false,
    bool PreferIndexedStaleRawFlacFallback = false);

internal sealed record DecodeSessionRfPlan(
    DecodeSessionInputPlan Input,
    double DecodeRateMHz,
    int BlockLength,
    int BlockCut,
    int BlockCutEnd)
{
    internal int SourceSamplesPerDecodeSample => Input.Kind == DecodeSessionInputKind.HalfRateVhs ? 2 : 1;

    internal DecodeFilterOptions FilterOptions { get; init; } = new();

    internal bool? CvbsAutoSync { get; init; }

    internal bool UseGnuRadioAfe { get; init; }
}

internal sealed record DecodeSessionTbcPlan(
    TbcDropoutDetectionOptions Dropout,
    TbcFieldOrderOptions FieldOrder,
    HSyncRefineOptions HSyncRefine,
    SyncDetectionOptions SyncDetection,
    double YCombLimitHz,
    Ire0AdjustOptions? Ire0Adjust,
    CvbsClampAgcOptions? CvbsClampAgc,
    TrackPhaseIre0OffsetOptions? TrackPhaseIre0Offset,
    TbcLineInterpolationMethod Interpolation,
    double WowLevelAdjustSmoothing,
    double NominalInputLineLength,
    double FramesPerSecond,
    bool ExportRaw,
    bool UseCvbsReceiver,
    bool RestoreVhdCvbsLuma,
    double? ActiveVideoStartUs);

internal sealed record DecodeSessionPlan(
    FileDecodeRequest Request,
    string System,
    FormatParameterSet Parameters,
    DecodeSessionRfPlan Rf,
    DecodeSessionTbcPlan Tbc,
    DecodeFilterSet Filters,
    VideoOutputConverter VideoOutput,
    DecodeExecutionOptions ExecutionOptions,
    ChromaDecodeOptions? ChromaOptions,
    LaserDiscAudioOptions? LaserDiscAudioOptions,
    double BlackIre,
    double LevelAdjust,
    string? TestLdfOutputPath,
    IReadOnlyList<DecodeInitializationDiagnostic> VhsParamsFileDiagnostics,
    bool EnforceVhsFieldClass,
    bool UseVhsCudaFft)
{
    internal DecodeCommandSpec Spec { get; } = Request.Options.Spec;

    internal string InputFile { get; } = Request.Options.InputFile;

    internal string OutputBase { get; } = Request.Options.OutputBase;

    internal ParsedOptionSource BackendSource { get; } = Request.Options.GetSource("dsp_backend");

    // Resolve the source window once the actual field geometry supplies its nominal sample count.
    internal DecodeRunBounds ResolveBounds(int nominalFieldSamples)
        => DecodeRunBounds.FromRequest(Request, nominalFieldSamples, Rf.SourceSamplesPerDecodeSample);
}
