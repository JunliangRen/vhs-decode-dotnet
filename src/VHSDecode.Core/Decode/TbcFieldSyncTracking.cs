using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed class TbcFieldSyncTracking(
    VideoOutputConverter videoOutput,
    Ire0AdjustOptions? ire0Adjust,
    bool useSavedLevels)
{
    private VideoOutputConverter _currentCvbsOutputConverter = videoOutput;

    internal (double SyncLevel, double BlankLevel)? LastDetectedSyncLevels { get; set; }
    internal (double SyncLevel, double BlankLevel)? DelayedCvbsSyncLevels { get; set; }
    internal VideoOutputConverter CurrentVhsVideoOutput { get; set; } = videoOutput;
    internal VideoOutputConverter? LaserDiscSyncConverter { get; set; }
    internal bool VhsLineLocationIssues { get; set; }
    internal bool VhsPulseSearchInitialized { get; set; }

    internal VideoOutputConverter CurrentCvbsOutputConverter
    {
        get => Volatile.Read(ref _currentCvbsOutputConverter);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            Volatile.Write(ref _currentCvbsOutputConverter, value);
        }
    }

    internal bool CanUseSavedLevels(bool allowSavedLevels)
        => allowSavedLevels && useSavedLevels && !VhsLineLocationIssues;

    internal void BeginVhsLineLocationComputation()
    {
        // A field that exits before producing trustworthy line locations needs a new measurement.
        VhsLineLocationIssues = true;
    }

    internal void CompleteVhsLineLocationComputation(
        ReadOnlySpan<bool> lineLocationErrors,
        Action<string, string>? diagnosticLogger)
    {
        int errorCount = 0;
        foreach (bool error in lineLocationErrors)
        {
            if (error)
            {
                errorCount++;
            }
        }

        VhsLineLocationIssues = errorCount >= 30;
        if (VhsLineLocationIssues && useSavedLevels)
        {
            diagnosticLogger?.Invoke(
                "DEBUG",
                "Possible sync issues, re-running level detection on next field!");
        }
    }

    internal VideoOutputConverter ApplyCurrentVhsLevels(
        VhsSyncDetectionResult detection, VideoOutputConverter current)
        => detection.Pulses.Count == 0
            ? current
            : ApplyCurrentVhsLevels(detection.SyncTipLevel, detection.BlankLevel, current);

    internal VideoOutputConverter ApplyCurrentVhsVSyncLevels(
        VhsVSyncLevelRefinementResult refinement, VideoOutputConverter current)
        => ApplyCurrentVhsLevels(refinement.SyncTipLevel, refinement.BlankLevel, current);

    private VideoOutputConverter ApplyCurrentVhsLevels(
        double syncTip, double blanking, VideoOutputConverter current)
    {
        if (ire0Adjust is not { } adjustment)
        {
            return current;
        }

        double ire0 = adjustment.BackPorch ? blanking : current.Ire0;
        double hzIre = adjustment.HSync ? (blanking - syncTip) / -current.VSyncIre : current.HzIre;
        CurrentVhsVideoOutput = new VideoOutputConverter(
            ire0, hzIre, current.OutputZero, current.VSyncIre, current.OutputScale);
        return CurrentVhsVideoOutput;
    }

    internal VideoOutputConverter ApplyLaserDiscSyncLevel(double ire0, VideoOutputConverter current)
    {
        LaserDiscSyncConverter = new VideoOutputConverter(
            ire0, current.HzIre, current.OutputZero, current.VSyncIre, current.OutputScale);
        return LaserDiscSyncConverter;
    }
}
