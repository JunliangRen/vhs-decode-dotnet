using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcFormatAncillaryTests
{
    private const int VbiLineLength = 2_560;
    private const int VbiSampleRateMHz = 40;
    private static readonly VideoOutputConverter Converter = new(
        ire0: 0.0, hzIre: 1.0, outputZero: 0, vsyncIre: -40.0, outputScale: 1.0);

    [Theory]
    [InlineData(false, false, 0xAAAAAA, 0x555555)]
    [InlineData(true, true, 0x555555, null)]
    [InlineData(true, false, 0xAAAAAA, null)]
    [InlineData(true, null, 0x555555, null)]
    public void VbiDecodesTheDataLinesForTheStandardAndParity(
        bool isPal, bool? firstField, int firstCode, int? secondCode)
    {
        var locations = VbiLineLocations();
        var video = new double[locations.Locations.Length * VbiLineLength];
        Array.Fill(video, 100.0);
        PaintVbiCode(video, 16, 0xAAAAAA);
        PaintVbiCode(video, 18, 0x555555);
        PaintVbiCode(video, 21, 0xAAAAAA);

        var decoder = new LaserDiscFieldVbi(new(VbiSampleRateMHz, VbiLineLength), Converter, isPal, enabled: true);
        int[] expected = secondCode is int code ? [firstCode, code] : [firstCode];

        Assert.Equal(expected, decoder.Decode(video, locations, firstField));
    }

    [Fact]
    public void VbiOmitsDisabledMissingAndUnlocatedData()
    {
        var locations = VbiLineLocations();
        var video = new double[locations.Locations.Length * VbiLineLength];
        Array.Fill(video, 100.0);
        PaintVbiCode(video, 18, 0x555555);

        var timing = new LaserDiscLineTiming(VbiSampleRateMHz, VbiLineLength);
        var disabled = new LaserDiscFieldVbi(timing, Converter, isPal: true, enabled: false);
        var enabled = new LaserDiscFieldVbi(timing, Converter, isPal: true, enabled: true);

        Assert.Null(disabled.Decode(video, locations, isFirstField: true));
        Assert.Null(enabled.Decode([], locations, isFirstField: true));
        locations.Locations[18] = double.NaN;
        Assert.Null(enabled.Decode(video, locations, isFirstField: true));
    }

    [Fact]
    public void EfmStartsAtSecondAnchorAndClampsTheEndToAvailableSamples()
    {
        short[] efm = [10, 20, 30, 40, 50];
        double[] locations = [0.0, 1.9, 3.1, 99.0];

        Assert.Equal(new short[] { 20, 30 }, LaserDiscFieldPayloadBuilder.SliceFieldEfm(efm, locations, 1));
        Assert.Equal(new short[] { 20, 30, 40, 50 }, LaserDiscFieldPayloadBuilder.SliceFieldEfm(efm, locations, 3));
        Assert.Empty(LaserDiscFieldPayloadBuilder.SliceFieldEfm(efm, locations, 0)!);
        Assert.Empty(LaserDiscFieldPayloadBuilder.SliceFieldEfm(efm, [0.0, 4.0, 2.0], 1)!);
        Assert.Null(LaserDiscFieldPayloadBuilder.SliceFieldEfm(null, locations, 3));
    }

    [Fact]
    public void RfTbcUsesStandardSpecificStartingAnchorAndAvailableLinePairs()
    {
        var options = new LaserDiscRfTbcOptions(WriteRfTbc: true, VideoWhiteOffsetSamples: 1.0);
        var ntsc = new LaserDiscFieldPayloadBuilder(40_000_000, 4, isNtsc: true, [2, 1], null, options);
        var pal = new LaserDiscFieldPayloadBuilder(40_000_000, 4, isNtsc: false, [1, 2], null, options);
        double[] rf = [10.0, 20.0, 30.0, 40.0, 50.0, 60.0, 70.0, 80.0];
        double[] locations = [0.0, 4.0, 8.0];

        Assert.Equal(new short[] { 10, 10, 20, 30, 40, 50, 60, 70 },
            ntsc.BuildRfTbc(rf, locations, fieldLineCount: 2));
        Assert.Equal(new short[] { 40, 50, 60, 70 }, pal.BuildRfTbc(rf, locations, fieldLineCount: 2));
        Assert.Empty(pal.BuildRfTbc(rf, [0.0, 4.0], fieldLineCount: 2)!);
    }

    [Fact]
    public void TapeDropoutScanStartsAtTheParityAdjustedLineAndSplitsCrossLineRanges()
    {
        var history = new TbcFieldSyncHistory("vhs", "PAL", numPulses: 5, outputLineCount: 6);
        var spec = new TbcFrameSpec("PAL", 100, 6, 1_000_000.0, null, null, null, null);
        var options = TbcDropoutDetectionOptions.DefaultDdd with { AbsoluteThreshold = 0.5 };
        var detector = new TbcFieldDropoutDetector(
            history, spec, options, isPal: true, sampleRateHz: 1_000_000.0, sampleRateMHz: 1.0, rfHighPassOffset: 0);
        var locations = new LineLocationResult([0.0, 100.0, 200.0, 300.0, 400.0, 500.0, 600.0, 700.0], []);
        var timing = new SyncTiming(100.0, 0.0, 0.0, default, default, default);
        var envelope = new double[700];
        Array.Fill(envelope, 1.0);
        Array.Clear(envelope, 350, 25);
        Array.Clear(envelope, 480, 40);
        var span = new RfDecodedSpan(0, [], [], [], Envelope: envelope);

        var first = Assert.IsType<TbcDropoutMap>(detector.Detect(span, locations, timing, true, Converter));
        var second = Assert.IsType<TbcDropoutMap>(detector.Detect(span, locations, timing, false, Converter));

        Assert.Equal(new[] { 1, 2, 3 }, first.FieldLine);
        Assert.Equal(new[] { 50, 80, 0 }, first.StartX);
        Assert.Equal(new[] { 75, 100, 20 }, first.EndX);
        Assert.Equal(new[] { 1, 2 }, second.FieldLine);
        Assert.Equal(new[] { 80, 0 }, second.StartX);
        Assert.Equal(new[] { 100, 20 }, second.EndX);
        Assert.Same(TbcDropoutMap.Empty, detector.Detect(span with { Envelope = null }, locations, timing, true, Converter));
    }

    private static LineLocationResult VbiLineLocations()
        => new(Enumerable.Range(0, 22).Select(line => (double)(line * VbiLineLength)).ToArray(), []);

    private static void PaintVbiCode(double[] video, int line, int code)
    {
        int start = line * VbiLineLength;
        int next = start + (4 * VbiSampleRateMHz);
        for (int bit = 23; bit >= 0; bit--)
        {
            bool one = ((code >> bit) & 1) != 0;
            Array.Fill(video, one ? 0.0 : 100.0, start, next - start);
            start = next;
            next += 2 * VbiSampleRateMHz;
        }

        Array.Fill(video, (code & 1) != 0 ? 100.0 : 0.0, start, ((line + 1) * VbiLineLength) - start);
    }
}
