using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal readonly record struct TbcFieldSyncPulses(
    double[] PulseReference,
    IReadOnlyList<Pulse> RawPulses,
    VhsSyncDetectionResult? VhsSync,
    VideoOutputConverter VideoOutput,
    double Threshold,
    double? CvbsLineZero,
    FieldParityDetection? CvbsCadence);

internal sealed class TbcFieldSyncPulseSearch(
    SyncAnalyzer syncAnalyzer,
    TbcFieldSyncRecovery recovery,
    TbcFieldSyncSettings settings,
    VideoOutputConverter videoOutput,
    TbcFieldSyncTracking tracking,
    VhsSyncDetector? vhsSyncDetector)
{
    private readonly bool _isVhs = string.Equals(settings.DecodeType, "vhs", StringComparison.Ordinal);
    private readonly bool _isCvbs = string.Equals(settings.DecodeType, "cvbs", StringComparison.Ordinal);
    private readonly bool _isLaserDisc = string.Equals(settings.DecodeType, "ld", StringComparison.Ordinal);

    internal TbcFieldSyncPulses Search(
        SyncPreparedSpan prepared,
        int fieldNumber,
        VideoOutputConverter? laserDiscAgcConverter)
    {
        RfDecodedSpan span = prepared.Span;
        if (_isVhs)
        {
            tracking.BeginVhsLineLocationComputation();
        }

        double threshold = prepared.Threshold;
        if (settings.UseApproxFloat32Sync && prepared.ExplicitThreshold)
        {
            throw new NotSupportedException(
                "The aggressive Approx float32 sync path does not support an explicit sync threshold; no partial fallback was performed.");
        }

        VideoOutputConverter activeVideoOutput = prepared.ConverterOverride
            ?? laserDiscAgcConverter
            ?? tracking.LaserDiscSyncConverter
            ?? videoOutput;
        double[] pulseReference = span.VideoLowPass ?? span.Video;
        VhsSyncDetectionResult? currentVhsSync = null;
        IReadOnlyList<Pulse> rawPulses;
        if (prepared.ReceiverSync is { } receiverSync)
        {
            rawPulses = receiverSync.Pulses;
        }
        else if (vhsSyncDetector is not null && !prepared.ExplicitThreshold)
        {
            currentVhsSync = SearchCurrentVhs(
                vhsSyncDetector, span, pulseReference, !prepared.UsedSavedLevels, activeVideoOutput);
            rawPulses = currentVhsSync.Pulses.Select(static pulse => new Pulse(pulse.Start, pulse.Length)).ToArray();
            activeVideoOutput = tracking.ApplyCurrentVhsLevels(currentVhsSync, activeVideoOutput);
            threshold = activeVideoOutput.IreToHz(activeVideoOutput.VSyncIre / 2.0);
        }
        else
        {
            rawPulses = FindRawPulses(pulseReference, threshold);
        }

        if (_isLaserDisc && rawPulses.Count == 0 && fieldNumber == 0 && !prepared.ExplicitThreshold)
        {
            double ire0 = LaserDiscFieldLevels.Percentile(pulseReference, 15.0);
            activeVideoOutput = tracking.ApplyLaserDiscSyncLevel(ire0, activeVideoOutput);
            threshold = activeVideoOutput.IreToHz(-20.0);
            rawPulses = FindRawPulses(pulseReference, threshold);
        }

        (double? trackedCvbsLineZero, bool? trackedParity, bool acquiredVBlank) = TrackCvbs(
            prepared, pulseReference, ref rawPulses, ref threshold);

        if (_isCvbs && prepared.ReceiverSync is null && !trackedCvbsLineZero.HasValue)
        {
            CvbsPulseDetectionResult? cvbsPulses = CvbsPulseDetector.Refine(
                pulseReference, rawPulses, threshold, syncAnalyzer, activeVideoOutput);
            rawPulses = cvbsPulses?.Pulses ?? [];
            threshold = cvbsPulses?.Threshold ?? threshold;
        }
        else if (_isLaserDisc)
        {
            CvbsPulseDetectionResult? laserDiscPulses = CvbsPulseDetector.RefineLaserDisc(
                pulseReference, rawPulses, threshold, syncAnalyzer, activeVideoOutput);
            rawPulses = laserDiscPulses?.Pulses ?? [];
            threshold = laserDiscPulses?.Threshold ?? threshold;
        }

        if (rawPulses.Count == 0 && !trackedCvbsLineZero.HasValue)
        {
            bool recoverAsMissingFieldStart = _isVhs
                && tracking.VhsPulseSearchInitialized
                && !settings.SyncDetection.UseFallbackVSync;
            throw recovery.CreateFailure(
                recoverAsMissingFieldStart
                    ? TbcFieldDecodeRecoveryKind.NoFirstHSync
                    : TbcFieldDecodeRecoveryKind.NoSyncPulses,
                recoverAsMissingFieldStart
                    ? "No field start was detected after VHS pulse search initialization."
                    : "No sync pulses were detected in the decoded span.");
        }

        if (_isVhs)
        {
            tracking.VhsPulseSearchInitialized = true;
        }

        FieldParityDetection? cvbsCadence = trackedParity is { } tracked
            ? new FieldParityDetection(
                tracked, 100, acquiredVBlank ? "CVBS vertical pulse cadence" : "CVBS horizontal cadence")
            : null;
        return new TbcFieldSyncPulses(
            pulseReference, rawPulses, currentVhsSync, activeVideoOutput,
            threshold, trackedCvbsLineZero, cvbsCadence);
    }

    private VhsSyncDetectionResult SearchCurrentVhs(
        VhsSyncDetector detector, RfDecodedSpan span, double[] pulseReference, bool detectLevels,
        VideoOutputConverter activeVideoOutput)
    {
        if (!settings.UseApproxFloat32Sync)
        {
            return detector.Detect(
                pulseReference,
                detectLevels,
                syncTipEstimate: activeVideoOutput.Ire0,
                blankingEstimate: activeVideoOutput.IreToHz(activeVideoOutput.VSyncIre));
        }

        float[] float32PulseReference = span.VideoLowPassFloat32
            ?? throw new InvalidOperationException(
                "The aggressive Approx sync contract did not provide a float32 low-pass field buffer.");
        if (float32PulseReference.Length != span.SampleCount)
        {
            throw new InvalidOperationException(
                "The aggressive Approx float32 sync buffer length did not match the decoded field span.");
        }

        return detector.DetectApproxFloat32(
            float32PulseReference,
            detectLevels,
            syncTipEstimate: activeVideoOutput.Ire0,
            blankingEstimate: activeVideoOutput.IreToHz(activeVideoOutput.VSyncIre));
    }

    private (double? LineZero, bool? Parity, bool AcquiredVBlank) TrackCvbs(
        SyncPreparedSpan prepared,
        double[] pulseReference,
        ref IReadOnlyList<Pulse> pulses,
        ref double threshold)
    {
        CvbsReceiver.VBlankAcquisition? acquisition = prepared.ReceiverSync?.Acquisition;
        double? trackedLineZero = acquisition?.LineZero;
        bool? trackedParity = acquisition?.IsFirstField;
        if (settings.UseCvbsReceiver && recovery.History.PreviousCvbsEndLineAbsoluteSample is { } expected
            && recovery.History.PreviousDetectedFirstField is { } previousParity)
        {
            double syncSpan = prepared.ReceiverSync is { } levels ? levels.Blank - levels.Tip : 0;
            trackedLineZero = CvbsReceiver.TrackLineZero(
                pulseReference, expected - prepared.Span.StartSample,
                syncAnalyzer.NominalLineLength, syncAnalyzer.SampleRateHz,
                recovery.Geometry.FieldLineCount(!previousParity), syncSpan);
            if (trackedLineZero.HasValue)
            {
                trackedParity = !previousParity;
            }
            else if (AcquireCvbsSync(pulseReference, forceVBlankAcquisition: true) is { } reacquired)
            {
                // After loss of horizontal lock, select the separator for vertical acquisition.
                pulses = reacquired.Pulses;
                threshold = reacquired.Threshold;
                acquisition = reacquired.Acquisition;
                trackedLineZero = acquisition?.LineZero;
                trackedParity = acquisition?.IsFirstField;
            }
        }

        return (trackedLineZero, trackedParity, acquisition is not null);
    }

    internal CvbsReceiver.Sync? AcquireCvbsSync(double[] pulseReference, bool forceVBlankAcquisition)
    {
        bool acquireVBlank = forceVBlankAcquisition || recovery.History.PreviousCvbsEndLineAbsoluteSample is null;
        return CvbsReceiver.AcquireSync(pulseReference,
            syncAnalyzer.SampleRateHz, syncAnalyzer.NominalLineLength,
            acquireVBlank ? FirstCvbsBlanking : null,
            acquireVBlank ? RecoverCvbsBlanking : null);
    }

    private CvbsReceiver.VBlankAcquisition? RecoverCvbsBlanking(IReadOnlyList<Pulse> pulses)
        => CvbsReceiver.RecoverBlanking(pulses, syncAnalyzer, settings.System);

    private double? FirstCvbsBlanking(IReadOnlyList<Pulse> pulses)
    {
        SyncTiming timing = syncAnalyzer.EstimateTiming(pulses);
        IReadOnlyList<ClassifiedSyncPulse> refined = syncAnalyzer.RefinePulses(pulses, timing);
        return TbcLine0Consensus.FindValidVBlankGroup(
            recovery.Geometry, refined, syncAnalyzer.NominalLineLength)?.Equalizing1Start;
    }

    private IReadOnlyList<Pulse> FindRawPulses(ReadOnlySpan<double> syncReference, double threshold)
    {
        if (_isVhs)
        {
            return PulseDetection.FindPulses(
                syncReference,
                threshold,
                minimumSyncLength: Math.Max(0, (int)Math.Ceiling(syncAnalyzer.UsecToSamples(syncAnalyzer.EqualizingPulseUs) / 8.0)),
                maximumSyncLength: Math.Max(1, (int)(syncAnalyzer.NominalLineLength * 5.0)));
        }

        if (_isCvbs || _isLaserDisc)
        {
            return PulseDetection.FindPulses(
                syncReference,
                threshold,
                minimumSyncLength: 0,
                maximumSyncLength: 5000);
        }

        return syncAnalyzer.FindRawPulses(
            syncReference,
            threshold,
            minimumPulseUs: Math.Max(0.1, syncAnalyzer.EqualizingPulseUs - 1.0),
            maximumPulseUs: syncAnalyzer.VSyncPulseUs + 2.0);
    }
}
