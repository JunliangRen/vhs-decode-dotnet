using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcFieldSyncAcquisitionTests
{
    private const int SampleRate = 4_000_000;
    private const int LineLength = 256;
    private const long StartSample = 20_000;

    [Fact]
    public void ExplicitThresholdBypassesDelayedCvbsMeasurementAndCurrentDetector()
    {
        var fixture = CreateFixture("vhs", new SyncDetectionOptions(true, 1, CvbsAutoSync: true), currentDetector: true);
        VideoOutputConverter outputBefore = fixture.Tracking.CurrentCvbsOutputConverter;
        fixture.Tracking.DelayedCvbsSyncLevels = (40.0, 120.0);
        double[] samples = [0.0, 0.0, -40.0, -40.0, -40.0, 0.0];
        var span = CreateSpan(samples);

        SyncPreparedSpan prepared = fixture.Acquisition.PrepareSpan(span, -23.0, null, null);
        TbcFieldSyncPulses result = fixture.Search.Search(prepared, fieldNumber: 0, laserDiscAgcConverter: null);

        Assert.Same(span, prepared.Span);
        Assert.True(prepared.ExplicitThreshold);
        Assert.False(prepared.UsedSavedLevels);
        Assert.Null(prepared.ConverterOverride);
        Assert.Null(result.VhsSync);
        Assert.Equal(-23.0, result.Threshold);
        Assert.Equal(new Pulse(2, 3), Assert.Single(result.RawPulses));
        Assert.Same(outputBefore, fixture.Tracking.CurrentCvbsOutputConverter);
    }

    [Theory]
    [InlineData(100.0, 100.0)]
    [InlineData(double.NaN, 100.0)]
    [InlineData(60.0, double.PositiveInfinity)]
    public void InvalidCvbsCalibrationLeavesPublishedConverterAlone(double tip, double blank)
    {
        var fixture = CreateFixture("cvbs", new SyncDetectionOptions(false, 1, CvbsAutoSync: true), canDeferCvbs: true);
        var published = new VideoOutputConverter(321.0, 2.0, 256, -40.0, 10.0);
        fixture.Tracking.CurrentCvbsOutputConverter = published;
        fixture.Tracking.DelayedCvbsSyncLevels = (tip, blank);

        SyncPreparedSpan prepared = fixture.Acquisition.PrepareSpan(CreateSpan([0.0]), null, null, null);

        Assert.Equal(-20.0, prepared.Threshold);
        Assert.Null(prepared.ConverterOverride);
        Assert.Same(published, fixture.Tracking.CurrentCvbsOutputConverter);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CvbsUsesTheDelayedMeasurementAndPublishesItOnlyForDeferredConversion(bool canDefer)
    {
        var fixture = CreateFixture("cvbs", new SyncDetectionOptions(false, 1, CvbsAutoSync: true), canDeferCvbs: canDefer);
        VideoOutputConverter outputBefore = fixture.Tracking.CurrentCvbsOutputConverter;
        fixture.Tracking.DelayedCvbsSyncLevels = (40.0, 120.0);

        SyncPreparedSpan prepared = fixture.Acquisition.PrepareSpan(CreateSpan([0.0]), null, null, null);

        var calibrated = Assert.IsType<VideoOutputConverter>(prepared.ConverterOverride);
        Assert.Equal(120.0, calibrated.Ire0);
        Assert.Equal(2.0, calibrated.HzIre);
        Assert.Equal(80.0, prepared.Threshold);
        Assert.Same(canDefer ? calibrated : outputBefore, fixture.Tracking.CurrentCvbsOutputConverter);
    }

    [Fact]
    public void CurrentVhsRequestsMeasurementAfterBadLocationsAndReusesItAfterTrustedLocations()
    {
        var fixture = CreateFixture("vhs", new SyncDetectionOptions(true, 1, UseSavedLevels: true), currentDetector: true);
        var span = CreateSpan([0.0]);
        SyncPreparedSpan cached = fixture.Acquisition.PrepareSpan(span, null, null, null);
        Assert.True(cached.UsedSavedLevels);
        Assert.Same(fixture.Tracking.CurrentVhsVideoOutput, cached.ConverterOverride);
        Assert.False(fixture.Acquisition.PrepareSpan(span, null, null, null, allowSavedLevels: false).UsedSavedLevels);

        fixture.Tracking.BeginVhsLineLocationComputation();
        Assert.False(fixture.Acquisition.PrepareSpan(span, null, null, null).UsedSavedLevels);

        bool[] errors = new bool[40];
        Array.Fill(errors, true, 0, 30);
        fixture.Tracking.CompleteVhsLineLocationComputation(errors, null);
        Assert.False(fixture.Acquisition.PrepareSpan(span, null, null, null).UsedSavedLevels);

        errors[29] = false;
        fixture.Tracking.CompleteVhsLineLocationComputation(errors, null);
        Assert.True(fixture.Acquisition.PrepareSpan(span, null, null, null).UsedSavedLevels);
    }

    [Theory]
    [InlineData(false, TbcFieldDecodeRecoveryKind.NoFirstHSync)]
    [InlineData(true, TbcFieldDecodeRecoveryKind.NoSyncPulses)]
    public void MissingVhsPulsesUseTheEstablishedSearchState(
        bool useFallbackVSync, TbcFieldDecodeRecoveryKind expectedAfterLock)
    {
        var fixture = CreateFixture("vhs", new SyncDetectionOptions(true, 1, UseFallbackVSync: useFallbackVSync));
        var missing = new SyncPreparedSpan(CreateSpan([0.0, 0.0, 0.0]), -20.0);

        var beforeLock = Assert.Throws<TbcFieldDecodeRecoveryException>(() => fixture.Search.Search(missing, 0, null));
        Assert.Equal(TbcFieldDecodeRecoveryKind.NoSyncPulses, beforeLock.Kind);
        Assert.False(fixture.Tracking.VhsPulseSearchInitialized);
        Assert.True(fixture.Tracking.VhsLineLocationIssues);

        var hasPulse = new SyncPreparedSpan(CreateSpan([0.0, -40.0, -40.0, -40.0, 0.0]), -20.0);
        Assert.Equal(new Pulse(1, 3), Assert.Single(fixture.Search.Search(hasPulse, 1, null).RawPulses));
        Assert.True(fixture.Tracking.VhsPulseSearchInitialized);

        var afterLock = Assert.Throws<TbcFieldDecodeRecoveryException>(() => fixture.Search.Search(missing, 2, null));
        Assert.Equal(expectedAfterLock, afterLock.Kind);
        Assert.True(fixture.Tracking.VhsPulseSearchInitialized);
        Assert.True(fixture.Tracking.VhsLineLocationIssues);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ApproximateVhsSearchRequiresTheExactFloat32BufferLength(bool supplyShortBuffer)
    {
        var fixture = CreateFixture("vhs", SyncDetectionOptions.Disabled, currentDetector: true, useApproxFloat32: true);
        RfDecodedSpan span = CreateSpan([0.0, -40.0, -40.0, -40.0, 0.0]) with
        {
            VideoLowPassFloat32 = supplyShortBuffer ? [0f] : null
        };
        SyncPreparedSpan prepared = fixture.Acquisition.PrepareSpan(span, null, null, null);

        var error = Assert.Throws<InvalidOperationException>(() => fixture.Search.Search(prepared, 0, null));

        Assert.Contains(supplyShortBuffer ? "buffer length did not match" : "did not provide a float32 low-pass", error.Message);
        Assert.False(fixture.Tracking.VhsPulseSearchInitialized);
        Assert.True(fixture.Tracking.VhsLineLocationIssues);
    }

    [Fact]
    public void ApproximateVhsRejectsExplicitThresholdBeforeReadingTheSyncBuffer()
    {
        var fixture = CreateFixture("vhs", SyncDetectionOptions.Disabled, currentDetector: true, useApproxFloat32: true);
        SyncPreparedSpan prepared = fixture.Acquisition.PrepareSpan(CreateSpan([0.0, -40.0, 0.0]), -20.0, null, null);

        var error = Assert.Throws<NotSupportedException>(() => fixture.Search.Search(prepared, 0, null));

        Assert.Contains("does not support an explicit sync threshold", error.Message);
        Assert.False(fixture.Tracking.VhsPulseSearchInitialized);
        Assert.True(fixture.Tracking.VhsLineLocationIssues);
    }

    [Fact]
    public void LaserDiscRetriesOnlyTheFirstAutomaticThresholdAndPublishesCalibrationForTheNextField()
    {
        var fixture = CreateFixture("ld", SyncDetectionOptions.Disabled);
        double[] samples = Enumerable.Repeat(100.0, 12 * LineLength).ToArray();
        for (int line = 1; line < 11; line++)
        {
            Array.Fill(samples, 60.0, line * LineLength, line == 5 ? 80 : 19);
        }

        RfDecodedSpan span = CreateSpan(samples);
        SyncPreparedSpan uncalibrated = fixture.Acquisition.PrepareSpan(span, null, null, null);
        Assert.Equal(-20.0, uncalibrated.Threshold);
        Assert.Throws<TbcFieldDecodeRecoveryException>(() => fixture.Search.Search(uncalibrated, 1, null));
        var explicitThreshold = fixture.Acquisition.PrepareSpan(span, -20.0, null, null);
        Assert.Throws<TbcFieldDecodeRecoveryException>(() => fixture.Search.Search(explicitThreshold, 0, null));
        Assert.Null(fixture.Tracking.LaserDiscSyncConverter);

        TbcFieldSyncPulses first = fixture.Search.Search(uncalibrated, 0, null);
        SyncPreparedSpan following = fixture.Acquisition.PrepareSpan(span, null, null, null);
        TbcFieldSyncPulses second = fixture.Search.Search(following, 1, null);

        Assert.Equal(10, first.RawPulses.Count);
        Assert.Equal(80.0, first.Threshold);
        Assert.Equal(first.Threshold, following.Threshold);
        Assert.Equal(first.RawPulses.ToArray(), second.RawPulses.ToArray());
        Assert.Same(fixture.Tracking.LaserDiscSyncConverter, first.VideoOutput);
        Assert.Same(first.VideoOutput, second.VideoOutput);

        var agc = new VideoOutputConverter(105.0, 1.125, 256, -40.0, 10.0);
        var withAgc = fixture.Acquisition.PrepareSpan(span, null, agc, null);
        Assert.Equal(82.5, withAgc.Threshold);
        Assert.Same(agc, fixture.Search.Search(withAgc, 1, agc).VideoOutput);
    }

    [Fact]
    public void CvbsTracksHorizontalCadenceAndReacquiresWhenTheOldAnchorLeavesTheWindow()
    {
        var fixture = CreateFixture("cvbs", SyncDetectionOptions.Disabled, useCvbsReceiver: true);
        const int firstLine = 10;
        const int edgeShift = 4;
        double[] video = Enumerable.Repeat(6500.0, 340 * LineLength).ToArray();
        for (int line = 0; line < 340; line++)
        {
            int start = line * LineLength + edgeShift;
            Array.Fill(video, -12_000.0, start, 19);
            Array.Clear(video, start + 19, 21);
        }
        RfDecodedSpan span = CreateSpan(video);
        fixture.Recovery.History.Restore(fixture.Recovery.History.Capture() with
        {
            PreviousCvbsEndLineAbsoluteSample = span.StartSample + firstLine * LineLength,
            PreviousDetectedFirstField = false
        });

        SyncPreparedSpan prepared = fixture.Acquisition.PrepareSpan(span, null, null, null);
        var receiver = Assert.IsType<CvbsReceiver.Sync>(prepared.ReceiverSync);
        TbcFieldSyncPulses tracked = fixture.Search.Search(prepared, 1, null);
        Assert.Same(receiver.Pulses, tracked.RawPulses);
        Assert.InRange(Assert.IsType<double>(tracked.CvbsLineZero), firstLine * LineLength, firstLine * LineLength + 8);
        var cadence = Assert.IsType<FieldParityDetection>(tracked.CvbsCadence);
        Assert.True(cadence.IsFirstField);
        Assert.Equal("CVBS horizontal cadence", cadence.Method);

        fixture.Recovery.History.Restore(fixture.Recovery.History.Capture() with
        {
            PreviousCvbsEndLineAbsoluteSample = span.StartSample + 60 * LineLength
        });
        TbcFieldSyncPulses restarted = fixture.Search.Search(prepared with { Threshold = -5000.0 }, 1, null);
        Assert.Null(restarted.CvbsLineZero);
        Assert.Null(restarted.CvbsCadence);
        Assert.NotSame(receiver.Pulses, restarted.RawPulses);
        Assert.Equal(receiver.Pulses.ToArray(), restarted.RawPulses.ToArray());
        Assert.Equal(receiver.Threshold, restarted.Threshold);
        Assert.Same(prepared.ConverterOverride, restarted.VideoOutput);

        fixture.Recovery.History.DiscardCvbsContext(resetParity: true);
        SyncPreparedSpan afterSeek = fixture.Acquisition.PrepareSpan(span, null, null, null);
        TbcFieldSyncPulses cold = fixture.Search.Search(afterSeek, 0, null);
        Assert.Same(afterSeek.ReceiverSync?.Pulses, cold.RawPulses);
        Assert.Equal(restarted.RawPulses.ToArray(), cold.RawPulses.ToArray());
        Assert.Null(cold.CvbsCadence);
    }

    private static RfDecodedSpan CreateSpan(double[] video)
        => new(StartSample, video, video, video, VideoLowPass: video);

    private static (
        TbcFieldSyncLevelAcquisition Acquisition,
        TbcFieldSyncPulseSearch Search,
        TbcFieldSyncTracking Tracking,
        TbcFieldSyncRecovery Recovery) CreateFixture(
            string decodeType,
            SyncDetectionOptions options,
            bool useCvbsReceiver = false,
            bool canDeferCvbs = false,
            bool currentDetector = false,
            bool useApproxFloat32 = false)
    {
        var analyzer = new SyncAnalyzer(SampleRate, 64.0, 4.7, 2.35, 27.3, 5);
        var converter = new VideoOutputConverter(0.0, 1.0, 256, -40.0, 10.0);
        var settings = new TbcFieldSyncSettings(
            decodeType, "PAL", currentDetector ? UpstreamBehaviorProfile.Current : UpstreamBehaviorProfile.V040,
            options, OutputLineCount: 313, InputBlockCutSamples: 0,
            UseCvbsReceiver: useCvbsReceiver, CanDeferCvbsOutputConversion: canDeferCvbs,
            DecodeLaserDiscVbi: false, DecodeVbiData: false, PreserveRawMetricSources: false,
            UseApproxFloat32Sync: useApproxFloat32, UseApproxFloat32FieldPayloads: false, Debug: false);
        var geometry = new TbcFieldGeometry(decodeType, settings.System, analyzer.NumPulses, settings.OutputLineCount);
        var recovery = new TbcFieldSyncRecovery(analyzer, geometry, useCvbsReceiver, false, 70, options);
        var tracking = new TbcFieldSyncTracking(converter, ire0Adjust: null, options.UseSavedLevels);
        var detector = currentDetector ? new VhsSyncDetector(19, 19, LineLength, 1.0) : null;
        var search = new TbcFieldSyncPulseSearch(analyzer, recovery, settings, converter, tracking, detector);
        var acquisition = new TbcFieldSyncLevelAcquisition(
            analyzer, settings, converter, tracking, search, currentDetector,
            serrationDetector: null, fieldLevelState: null);
        return (acquisition, search, tracking, recovery);
    }
}
