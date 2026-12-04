using System.Runtime.InteropServices;
using System.Security.Cryptography;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed class TbcFieldSyncLevelAcquisition(
    SyncAnalyzer syncAnalyzer,
    TbcFieldSyncSettings settings,
    VideoOutputConverter videoOutput,
    TbcFieldSyncTracking tracking,
    TbcFieldSyncPulseSearch pulseSearch,
    bool useCurrentVhsDetector,
    VsyncSerrationDetector? serrationDetector,
    VhsFieldLevelState? fieldLevelState)
{
    private readonly bool _isVhs = string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal);
    private readonly bool _isLaserDisc = string.Equals(settings.DecodeType, "ld", StringComparison.Ordinal);
    private readonly ExactLengthDoubleWorkspaceCache _dcOffsetLowPassWorkspaces = new(2);
    private readonly TbcVhsSerrationLevels _serration = new(
        syncAnalyzer, settings.SyncDetection, settings.UpstreamBehaviorProfile,
        videoOutput, serrationDetector, fieldLevelState);

    internal VsyncSerrationDetector? SerrationDetector => _serration.Detector;
    internal VhsFieldLevelState? FieldLevelState => _serration.FieldLevelState;

    internal SyncPreparedSpan PrepareSpan(
        RfDecodedSpan span,
        double? explicitThreshold,
        VideoOutputConverter? laserDiscAgcConverter,
        Action<string, string>? diagnosticLogger,
        bool allowSavedLevels = true,
        bool fallbackToSavedLevels = true)
    {
        if (explicitThreshold.HasValue)
        {
            return new SyncPreparedSpan(span, explicitThreshold.Value, ExplicitThreshold: true);
        }

        if (settings.UseCvbsReceiver
            && pulseSearch.AcquireCvbsSync(span.VideoLowPass ?? span.Video, forceVBlankAcquisition: false) is { } receiverSync)
        {
            var converter = new VideoOutputConverter(receiverSync.Blank,
                (receiverSync.Blank - receiverSync.Tip) / -videoOutput.VSyncIre,
                videoOutput.OutputZero, videoOutput.VSyncIre, videoOutput.OutputScale);
            return new SyncPreparedSpan(span, receiverSync.Threshold, ConverterOverride: converter)
            {
                ReceiverSync = receiverSync
            };
        }

        VideoOutputConverter? converterOverride = settings.SyncDetection.CvbsAutoSync
            ? MeasureCvbsConverter(span)
            : null;
        VideoOutputConverter thresholdConverter = converterOverride
            ?? laserDiscAgcConverter
            ?? tracking.LaserDiscSyncConverter
            ?? videoOutput;
        double defaultThreshold = thresholdConverter.IreToHz(
            _isLaserDisc ? -20.0 : thresholdConverter.VSyncIre / 2.0);

        if (useCurrentVhsDetector)
        {
            return new SyncPreparedSpan(span, defaultThreshold,
                UsedSavedLevels: tracking.CanUseSavedLevels(allowSavedLevels),
                ConverterOverride: tracking.CurrentVhsVideoOutput);
        }

        if (!settings.SyncDetection.DetectLevels)
        {
            return new SyncPreparedSpan(span, defaultThreshold, ConverterOverride: converterOverride);
        }

        ReadOnlySpan<double> syncReference = span.VideoLowPass is { Length: > 0 } lowPass ? lowPass : span.Video;
        if (settings.Debug && _isVhs)
        {
            string hash = Convert.ToHexString(MD5.HashData(MemoryMarshal.AsBytes(syncReference))).ToLowerInvariant();
            diagnosticLogger?.Invoke("DEBUG", "Hashed field sync reference " + hash);
        }

        if (tracking.CanUseSavedLevels(allowSavedLevels) && tracking.LastDetectedSyncLevels is { } savedLevels)
        {
            return PrepareSyncSpanFromLevels(span, savedLevels, usedSavedLevels: true);
        }

        double referenceSyncLevel = videoOutput.IreToHz(videoOutput.VSyncIre);
        TbcVhsLevelSelection? initial = _serration.Measure(
            syncReference, referenceSyncLevel, diagnosticLogger, out var pendingSerrationLevels);
        if (initial is { } initialSelection)
        {
            return PrepareVhsLevels(span, initialSelection, defaultThreshold);
        }

        if (_isVhs)
        {
            TbcVhsLevelSelection fallback = _serration.SearchFallback(
                syncReference, referenceSyncLevel, pendingSerrationLevels, tracking.LastDetectedSyncLevels,
                fallbackToSavedLevels, diagnosticLogger);
            return PrepareVhsLevels(span, fallback, defaultThreshold);
        }

        (double SyncLevel, double BlankLevel)? levels = LevelDetection.FindSyncLevels(
            syncReference, syncAnalyzer.NominalLineLength, settings.SyncDetection.LevelDetectDivisor);
        if (levels.HasValue)
        {
            tracking.LastDetectedSyncLevels = levels.Value;
            return PrepareSyncSpanFromLevels(span, levels.Value, usedSavedLevels: false);
        }

        return fallbackToSavedLevels && tracking.LastDetectedSyncLevels is { } previousLevels
            ? PrepareSyncSpanFromLevels(span, previousLevels, usedSavedLevels: true)
            : new SyncPreparedSpan(span, defaultThreshold);
    }

    private VideoOutputConverter? MeasureCvbsConverter(RfDecodedSpan span)
    {
        ReadOnlySpan<double> syncReference = span.VideoLowPass is { Length: > 0 } lowPass ? lowPass : span.Video;
        CvbsSyncLevels? levels = tracking.DelayedCvbsSyncLevels is { } delayed
            ? new CvbsSyncLevels(delayed.SyncLevel, delayed.BlankLevel)
            : CvbsSyncLevelDetector.Find(syncReference, syncAnalyzer);
        if (levels is not { } measured)
        {
            return null;
        }

        double hzIre = (measured.BlankLevel - measured.SyncLevel) / -videoOutput.VSyncIre;
        if (!double.IsFinite(hzIre) || hzIre == 0.0)
        {
            return null;
        }

        var converter = new VideoOutputConverter(
            measured.BlankLevel, hzIre, videoOutput.OutputZero, videoOutput.VSyncIre, videoOutput.OutputScale);
        if (settings.CanDeferCvbsOutputConversion)
        {
            tracking.CurrentCvbsOutputConverter = converter;
        }
        return converter;
    }

    private SyncPreparedSpan PrepareVhsLevels(
        RfDecodedSpan span, TbcVhsLevelSelection selection, double defaultThreshold)
    {
        if (selection.Levels is not { } levels)
        {
            return new SyncPreparedSpan(span, defaultThreshold);
        }

        if (selection.Source != TbcVhsLevelSource.Nominal)
        {
            tracking.LastDetectedSyncLevels = levels;
        }

        return PrepareSyncSpanFromLevels(span, levels, selection.Source == TbcVhsLevelSource.Saved);
    }

    internal SyncPreparedSpan PrepareSyncSpanFromLevels(
        RfDecodedSpan span,
        (double SyncLevel, double BlankLevel) levels,
        bool usedSavedLevels)
    {
        bool normalizeTapeSyncReference = _isVhs;
        if (!settings.SyncDetection.ClampDcOffset && !normalizeTapeSyncReference)
        {
            return new SyncPreparedSpan(span, SyncThresholdFromLevels(levels), usedSavedLevels);
        }

        double dcOffset = videoOutput.Ire0 - levels.BlankLevel;
        if (!double.IsFinite(dcOffset) || dcOffset == 0.0)
        {
            return new SyncPreparedSpan(span, SyncThresholdFromLevels(levels), usedSavedLevels);
        }

        var adjustedLevels = (levels.SyncLevel + dcOffset, levels.BlankLevel + dcOffset);
        bool deferVideoDcOffset = settings.SyncDetection.ClampDcOffset
            && span.DeferredVhsPayload is not null;
        return new SyncPreparedSpan(
            span with
            {
                Video = settings.SyncDetection.ClampDcOffset
                    ? deferVideoDcOffset
                        ? span.Video
                        : AddDcOffset(span.Video, dcOffset)
                    : span.Video,
                VideoLowPass = normalizeTapeSyncReference
                    ? AddDcOffsetToLowPass(span.VideoLowPass ?? span.Video, dcOffset)
                    : span.VideoLowPass is null
                        ? null
                        : AddDcOffsetToLowPass(span.VideoLowPass, dcOffset)
            },
            SyncThresholdFromLevels(adjustedLevels),
            usedSavedLevels,
            DeferredVideoDcOffset: deferVideoDcOffset ? dcOffset : 0.0);
    }

    internal static double[] AddDcOffset(double[] input, double offset)
    {
        double[] output = new double[input.Length];
        for (int i = 0; i < output.Length; i++)
        {
            output[i] = input[i] + offset;
        }

        return output;
    }

    private double[] AddDcOffsetToLowPass(double[] input, double offset)
    {
        double[] output = _dcOffsetLowPassWorkspaces.Get(input.Length);
        for (int i = 0; i < output.Length; i++)
        {
            output[i] = input[i] + offset;
        }

        return output;
    }

    private static double SyncThresholdFromLevels((double SyncLevel, double BlankLevel) levels)
        => (levels.SyncLevel + levels.BlankLevel) / 2.0;
}
