using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal readonly record struct TbcFieldSyncSnapshot(
    double? PreviousFirstHSyncLocation,
    long? PreviousFirstHSyncReadLocation,
    int? PreviousSyncConfidence,
    double? PreviousLaserDiscPalEndLineAbsoluteSample,
    double? PreviousCvbsEndLineAbsoluteSample,
    bool? PreviousDetectedFirstField,
    double PreviousHSyncDifference);

internal sealed class TbcFieldSyncHistory(TbcFieldGeometry geometry)
{
    internal double? PreviousFirstHSyncLocation { get; private set; }
    internal long? PreviousFirstHSyncReadLocation { get; private set; }
    internal int? PreviousSyncConfidence { get; private set; }
    internal double? PreviousLaserDiscPalEndLineAbsoluteSample { get; private set; }
    internal double? PreviousCvbsEndLineAbsoluteSample { get; private set; }
    internal bool? PreviousDetectedFirstField { get; private set; }
    internal double PreviousHSyncDifference { get; private set; } = -1.0;

    internal TbcFieldSyncSnapshot Capture() => new(
        PreviousFirstHSyncLocation,
        PreviousFirstHSyncReadLocation,
        PreviousSyncConfidence,
        PreviousLaserDiscPalEndLineAbsoluteSample,
        PreviousCvbsEndLineAbsoluteSample,
        PreviousDetectedFirstField,
        PreviousHSyncDifference);

    internal void Restore(TbcFieldSyncSnapshot state)
    {
        PreviousFirstHSyncLocation = state.PreviousFirstHSyncLocation;
        PreviousFirstHSyncReadLocation = state.PreviousFirstHSyncReadLocation;
        PreviousSyncConfidence = state.PreviousSyncConfidence;
        PreviousLaserDiscPalEndLineAbsoluteSample = state.PreviousLaserDiscPalEndLineAbsoluteSample;
        PreviousCvbsEndLineAbsoluteSample = state.PreviousCvbsEndLineAbsoluteSample;
        PreviousDetectedFirstField = state.PreviousDetectedFirstField;
        PreviousHSyncDifference = state.PreviousHSyncDifference;
    }

    internal void DiscardCvbsContext(bool resetParity)
    {
        DiscardHorizontalSync();
        PreviousCvbsEndLineAbsoluteSample = null;
        if (resetParity)
        {
            PreviousDetectedFirstField = null;
        }
    }

    internal void DiscardLaserDiscContext()
    {
        DiscardHorizontalSync();
        PreviousLaserDiscPalEndLineAbsoluteSample = null;
        PreviousDetectedFirstField = null;
    }

    private void DiscardHorizontalSync()
    {
        PreviousFirstHSyncLocation = null;
        PreviousFirstHSyncReadLocation = null;
        PreviousSyncConfidence = null;
        PreviousHSyncDifference = -1.0;
    }

    // Observing cadence precedes line-zero recovery and can outlive a rejected span.
    internal void ObserveCadence(bool isFirstField) => PreviousDetectedFirstField = isFirstField;

    internal void CommitReconstruction(
        in TbcReconstructedField reconstructed, LineLocationResult lineLocations,
        int syncConfidence, bool isTape, bool useCvbsReceiver)
    {
        long startSample = reconstructed.Span.StartSample;
        if (!isTape)
        {
            CommitLocatedAnchor(startSample, reconstructed.Line0, reconstructed.MeanLineLength, reconstructed.Parity);
        }

        CommitSyncConfidence(syncConfidence);
        RecordEndLine(startSample, lineLocations, reconstructed.LineCount);
        if (useCvbsReceiver)
        {
            PreviousCvbsEndLineAbsoluteSample = startSample + reconstructed.Line0.Location
                + reconstructed.LineCount * reconstructed.MeanLineLength;
        }
    }

    internal void CommitSyncConfidence(int syncConfidence) => PreviousSyncConfidence = syncConfidence;

    internal void CommitLocatedAnchor(
        long spanStartSample,
        Line0Resolution resolution,
        double meanLineLength,
        FieldParityDetection parity)
    {
        double? estimatedFirstHSync = TbcPreviousFieldSync.EstimateFirstHSync(
            geometry, PreviousFirstHSyncLocation, PreviousFirstHSyncReadLocation,
            spanStartSample,
            meanLineLength,
            parity.IsFirstField);
        if (!resolution.UsedPreviousEstimate
            && estimatedFirstHSync.HasValue
            && double.IsFinite(resolution.UnalignedFirstHSyncLocation))
        {
            PreviousHSyncDifference =
                (resolution.UnalignedFirstHSyncLocation - estimatedFirstHSync.Value) / meanLineLength;
        }

        if (double.IsFinite(resolution.FirstHSyncLocation))
        {
            PreviousFirstHSyncReadLocation = spanStartSample;
            PreviousFirstHSyncLocation = resolution.FirstHSyncLocation;
        }

        PreviousDetectedFirstField = parity.IsFirstField;
    }

    private void RecordEndLine(long spanStartSample, LineLocationResult lineLocations, int fieldLineCount)
    {
        if (geometry.DecodeType != "cvbs" && !(geometry.DecodeType == "ld" && geometry.IsPal))
        {
            return;
        }

        double? endLine = (uint)fieldLineCount < (uint)lineLocations.Locations.Length
            && double.IsFinite(lineLocations.Locations[fieldLineCount])
                ? spanStartSample + lineLocations.Locations[fieldLineCount]
                : null;
        if (geometry.DecodeType == "cvbs")
        {
            PreviousCvbsEndLineAbsoluteSample = endLine;
        }
        else
        {
            PreviousLaserDiscPalEndLineAbsoluteSample = endLine;
        }
    }
}
