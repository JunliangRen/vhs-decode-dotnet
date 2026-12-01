using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

public sealed record TbcDecodedField(
    long StartSample,
    ushort[] Samples,
    LineLocationResult LineLocations,
    SyncTiming Timing,
    double SyncThresholdHz,
    double MeanLineLength,
    int RawPulseCount,
    int ClassifiedPulseCount,
    bool? DetectedFirstField = null,
    int DetectedFirstFieldConfidence = 0,
    TbcDropoutMap? Dropouts = null,
    TbcOutputPayload? OutputPayload = null,
    short[]? Efm = null,
    short[]? AudioPcm = null,
    short[]? RfTbc = null,
    int EfmTValueCount = 0,
    int AudioSampleCount = 0,
    double? DiskLocation = null,
    double? MedianBurstIre = null,
    int? FieldPhaseId = null,
    IReadOnlyDictionary<string, double>? VitsMetrics = null,
    int[]? VbiData = null,
    double[]? ChromaBurstSamples = null,
    ushort[]? ChromaSamples = null,
    int? BurstStartLine = null,
    double[]? RawInputSamples = null,
    double[]? PreTbcVideoSamples = null,
    double? NextFieldOffsetSamples = null,
    double? NominalFieldLengthSamples = null,
    int SyncConfidence = 100,
    VideoOutputConverter? OutputConverter = null,
    double? BlackToWhiteRfRatio = null,
    bool LaserDiscAgcAdjusted = false)
{
    internal TbcDeferredRenderSource? DeferredRenderSource { get; init; }
    internal float[]? CvbsBlanking { get; init; }

    private TbcDecodedField(TbcDecodedField original)
        : base()
    {
        if (TbcDecodedFieldOutputBufferRegistry.WasPooled(original))
        {
            throw new InvalidOperationException("A field with pooled output buffers cannot be copied.");
        }

        StartSample = original.StartSample;
        Samples = original.Samples;
        LineLocations = original.LineLocations;
        Timing = original.Timing;
        SyncThresholdHz = original.SyncThresholdHz;
        MeanLineLength = original.MeanLineLength;
        RawPulseCount = original.RawPulseCount;
        ClassifiedPulseCount = original.ClassifiedPulseCount;
        DetectedFirstField = original.DetectedFirstField;
        DetectedFirstFieldConfidence = original.DetectedFirstFieldConfidence;
        Dropouts = original.Dropouts;
        OutputPayload = original.OutputPayload;
        Efm = original.Efm;
        AudioPcm = original.AudioPcm;
        RfTbc = original.RfTbc;
        EfmTValueCount = original.EfmTValueCount;
        AudioSampleCount = original.AudioSampleCount;
        DiskLocation = original.DiskLocation;
        MedianBurstIre = original.MedianBurstIre;
        FieldPhaseId = original.FieldPhaseId;
        VitsMetrics = original.VitsMetrics;
        VbiData = original.VbiData;
        ChromaBurstSamples = original.ChromaBurstSamples;
        ChromaSamples = original.ChromaSamples;
        BurstStartLine = original.BurstStartLine;
        RawInputSamples = original.RawInputSamples;
        PreTbcVideoSamples = original.PreTbcVideoSamples;
        NextFieldOffsetSamples = original.NextFieldOffsetSamples;
        NominalFieldLengthSamples = original.NominalFieldLengthSamples;
        SyncConfidence = original.SyncConfidence;
        OutputConverter = original.OutputConverter;
        BlackToWhiteRfRatio = original.BlackToWhiteRfRatio;
        LaserDiscAgcAdjusted = original.LaserDiscAgcAdjusted;
        DeferredRenderSource = original.DeferredRenderSource;
        CvbsBlanking = original.CvbsBlanking;
    }

    internal TbcFieldOutputBufferPool.TbcFieldOutputBufferLease? OutputBufferLease
        => TbcDecodedFieldOutputBufferRegistry.Get(this);

    internal void AttachOutputBuffers(
        TbcFieldOutputBufferPool.TbcFieldOutputBufferLease outputBufferLease)
        => TbcDecodedFieldOutputBufferRegistry.Attach(this, outputBufferLease);

    internal void RetainOutputBuffers()
        => TbcDecodedFieldOutputBufferRegistry.Retain(this);

    internal void ReleaseOutputBuffers()
        => TbcDecodedFieldOutputBufferRegistry.Release(this);
}

internal sealed record TbcDeferredRenderSource(
    double[] VideoHz,
    double[] LineLocations,
    int FirstLine,
    int FieldNumber);
