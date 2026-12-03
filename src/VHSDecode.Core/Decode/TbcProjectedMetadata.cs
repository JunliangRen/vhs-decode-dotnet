using System.Globalization;
using System.Numerics;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal enum TbcMetadataFormat
{
    LaserDisc,
    Vhs,
    Cvbs
}

internal readonly record struct TbcProjectedField(
    int OutputIndex,
    TbcFieldMetadata Metadata,
    VideoOutputConverter? OutputConverter);

internal sealed record TbcFieldMetadata(
    TbcMetadataFormat Format,
    int SequenceNumber,
    bool IsFirstField,
    int SyncConfidence,
    double DiskLocation,
    long FileLocation,
    int FieldPhaseId)
{
    internal bool DetectedFirstField { get; init; }
    internal bool IsDuplicateField { get; init; }
    internal int BurstStartLine { get; init; }
    internal int? DecodeFaults { get; init; }
    internal double MedianBurstIre { get; init; }
    internal int AudioSampleCount { get; init; }
    internal int EfmTValueCount { get; init; }
    internal IReadOnlyDictionary<string, double>? VitsMetrics { get; init; }
    internal int[]? VbiData { get; init; }
    internal LaserDiscVbiInterpretation? VerboseVbi { get; init; }
    internal TbcDropoutMap? Dropouts { get; init; }
}

internal readonly record struct TbcPcmAudioMetadata(BigInteger? IntegerSampleRate, double? FractionalSampleRate)
{
    internal const int Bits = 16;

    internal double? SqliteSampleRate
    {
        get
        {
            double? rate = IntegerSampleRate switch
            {
                { } integer when integer <= long.MaxValue => (double)(long)integer,
                { } integer => double.Parse(integer.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
                _ => FractionalSampleRate
            };
            return rate is { } value && double.IsFinite(value) ? value : null;
        }
    }
}

internal sealed record TbcCaptureMetadata(
    TbcPcmAudioMetadata PcmAudio,
    int FieldCount,
    string System,
    string GitBranch,
    string GitCommit,
    int Width,
    int Height,
    double SampleRate,
    double BlackIre,
    double WhiteIre,
    double BlankingIre,
    int? ColourBurstStart,
    int? ColourBurstEnd,
    int? ActiveVideoStart,
    int? ActiveVideoEnd,
    TbcApproximationMetadata? Approximation);

internal readonly record struct TbcApproximationMetadata(
    string Contract,
    string Provider,
    string Resampler,
    string? Precision,
    bool ProviderIsExplicit,
    bool ProviderFellBackFromIpp,
    string? ProviderFallbackReason,
    string? ProviderArchitecture);
