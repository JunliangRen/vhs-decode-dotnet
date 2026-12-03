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

// Resolved once for a source. Runtime filters, input handles and field state belong to each session.
internal sealed record DecodeSessionSourceSettings(
    ParsedCommand Command,
    string System,
    FormatParameterSet Parameters,
    DecodeSessionRfPlan Rf,
    DecodeSessionTbcPlan Tbc,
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
    internal DecodeCommandSpec Spec => Command.Spec;
    internal string InputFile => Command.InputFile;
    internal string OutputBase => Command.OutputBase;
    internal ParsedOptionSource BackendSource => Command.GetSource("dsp_backend");

    internal DecodeSessionPlan BindWindow(FileDecodeWindow window, DecodeFilterSet? preparedFilters = null)
    {
        DecodeFilterSet filters = preparedFilters ?? DecodeFilterSetBuilder.BuildBasic(
            Parameters, Rf.DecodeRateMHz * 1_000_000.0, Rf.BlockLength, Rf.FilterOptions);
        return new DecodeSessionPlan(this, filters, window);
    }
}

internal sealed record DecodeSessionPlan(
    DecodeSessionSourceSettings Source,
    DecodeFilterSet Filters,
    FileDecodeWindow? Window)
{
    // Resolve the source window once the actual field geometry supplies its nominal sample count.
    internal DecodeRunBounds ResolveBounds(int nominalFieldSamples)
        => DecodeRunBounds.Resolve(Source.Command, Window, nominalFieldSamples, Source.Rf.SourceSamplesPerDecodeSample);
}
