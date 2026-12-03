using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed record TbcFieldDecodeState(
    (double SyncLevel, double BlankLevel)? LastDetectedSyncLevels,
    bool VhsLineLocationIssues,
    (double SyncLevel, double BlankLevel)? DelayedCvbsSyncLevels,
    VideoOutputConverter CurrentCvbsOutputConverter,
    VideoOutputConverter CurrentVhsVideoOutput,
    long? PreviousAnalogAudioStartSample,
    long PreviousAnalogAudioFieldNumber,
    VhsFieldChromaState Chroma,
    VideoOutputConverter? LaserDiscAgcConverter,
    VideoOutputConverter? LaserDiscSyncConverter,
    TbcFieldSyncSnapshot SyncHistory,
    double LaserDiscNtscPhaseAdjustMedian,
    int? PreviousLaserDiscPalFieldPhaseId,
    IReadOnlyDictionary<int, double>? PreviousLaserDiscPalPhaseAdjustments,
    int PreviousLaserDiscSkipCheckScore,
    bool VhsPulseSearchInitialized = false,
    int? PreviousVhsFieldNumber = null,
    long? PreviousVhsFieldReadLocation = null);

internal sealed class TbcFieldHistory(
    TbcFieldSynchronizer synchronizer, TbcFieldSyncHistory syncHistory, VhsFieldChroma chroma)
{
    private double _laserDiscNtscPhaseAdjustMedian;

    internal long? PreviousAnalogAudioStartSample { get; private set; }
    internal long PreviousAnalogAudioFieldNumber { get; private set; }
    internal VideoOutputConverter? LaserDiscAgcConverter { get; set; }
    internal ref double LaserDiscNtscPhaseAdjustMedian => ref _laserDiscNtscPhaseAdjustMedian;
    internal int? PreviousLaserDiscPalFieldPhaseId { get; private set; }
    internal IReadOnlyDictionary<int, double>? PreviousLaserDiscPalPhaseAdjustments { get; private set; }
    internal int PreviousLaserDiscSkipCheckScore { get; set; }
    internal int? PreviousVhsFieldNumber { get; private set; }
    internal long? PreviousVhsFieldReadLocation { get; private set; }

    internal TbcFieldDecodeState Capture()
        => new(
            synchronizer.LastDetectedSyncLevels,
            synchronizer.VhsLineLocationIssues,
            synchronizer.DelayedCvbsSyncLevels,
            synchronizer.CurrentCvbsOutputConverter,
            synchronizer.CurrentVhsVideoOutput,
            PreviousAnalogAudioStartSample,
            PreviousAnalogAudioFieldNumber,
            chroma.Capture(),
            LaserDiscAgcConverter,
            synchronizer.LaserDiscSyncConverter,
            syncHistory.Capture(),
            _laserDiscNtscPhaseAdjustMedian,
            PreviousLaserDiscPalFieldPhaseId,
            PreviousLaserDiscPalPhaseAdjustments,
            PreviousLaserDiscSkipCheckScore,
            synchronizer.VhsPulseSearchInitialized,
            PreviousVhsFieldNumber,
            PreviousVhsFieldReadLocation);

    internal void RestoreForRetry(TbcFieldDecodeState state)
    {
        synchronizer.LastDetectedSyncLevels = state.LastDetectedSyncLevels;
        synchronizer.VhsLineLocationIssues = state.VhsLineLocationIssues;
        synchronizer.DelayedCvbsSyncLevels = state.DelayedCvbsSyncLevels;
        synchronizer.CurrentCvbsOutputConverter = state.CurrentCvbsOutputConverter;
        synchronizer.CurrentVhsVideoOutput = state.CurrentVhsVideoOutput;
        CommitAnalogAudio(state.PreviousAnalogAudioStartSample, state.PreviousAnalogAudioFieldNumber);
        chroma.Restore(state.Chroma);
        // Retain the AGC calibration found by the first attempt for its retry.
        LaserDiscAgcConverter ??= state.LaserDiscAgcConverter;
        synchronizer.LaserDiscSyncConverter = state.LaserDiscSyncConverter;
        syncHistory.Restore(state.SyncHistory);
        _laserDiscNtscPhaseAdjustMedian = state.LaserDiscNtscPhaseAdjustMedian;
        CommitLaserDiscPalPhase(state.PreviousLaserDiscPalFieldPhaseId, state.PreviousLaserDiscPalPhaseAdjustments);
        PreviousLaserDiscSkipCheckScore = state.PreviousLaserDiscSkipCheckScore;
        synchronizer.VhsPulseSearchInitialized = state.VhsPulseSearchInitialized;
        PreviousVhsFieldNumber = state.PreviousVhsFieldNumber;
        PreviousVhsFieldReadLocation = state.PreviousVhsFieldReadLocation;
    }

    internal void ResetCvbsSync(bool useReceiver)
    {
        syncHistory.DiscardCvbsContext(useReceiver);
        DiscardLaserDiscPhase();
    }

    internal void ResetLaserDiscSync()
    {
        syncHistory.DiscardLaserDiscContext();
        DiscardLaserDiscPhase();
    }

    private void DiscardLaserDiscPhase()
    {
        _laserDiscNtscPhaseAdjustMedian = 0.0;
        CommitLaserDiscPalPhase(null, null);
        PreviousLaserDiscSkipCheckScore = 0;
    }

    internal void CommitLaserDiscPalPhase(int? phase, IReadOnlyDictionary<int, double>? adjustments)
    {
        PreviousLaserDiscPalFieldPhaseId = phase;
        PreviousLaserDiscPalPhaseAdjustments = adjustments;
    }

    internal void CommitAnalogAudio(long? startSample, long writtenFieldNumber)
    {
        PreviousAnalogAudioStartSample = startSample;
        PreviousAnalogAudioFieldNumber = writtenFieldNumber;
    }

    internal void CommitVhsField(long startSample, int fieldNumber)
    {
        PreviousVhsFieldNumber = fieldNumber;
        PreviousVhsFieldReadLocation = startSample;
    }

    internal void RejectVhsReconstruction()
    {
        // The sync anchor adopted during location survives a VHS short read.
        PreviousVhsFieldNumber = null;
        PreviousVhsFieldReadLocation = null;
        chroma.ResetBurstDetection();
    }

    internal void CommitDecodedField(
        in TbcReconstructedField reconstructed, LineLocationResult lineLocations,
        int syncConfidence, bool isTape, bool useCvbsReceiver)
        => syncHistory.CommitReconstruction(reconstructed, lineLocations, syncConfidence, isTape, useCvbsReceiver);
}
