using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcFieldLineGeometryTests
{
    private static readonly VideoOutputConverter Converter = new(0.0, 1.0, 256, -40.0, 10.0);

    [Theory]
    [InlineData("PAL", true, 3)]
    [InlineData("PAL", false, 4)]
    [InlineData("PAL", null, 3)]
    [InlineData("SECAM", false, 4)]
    [InlineData("NTSC", null, 1)]
    [InlineData("PAL_M", false, 1)]
    public void RenderGeometryKeepsTheSystemFirstLineAndFullOwnedLookahead(string system, bool? first, int expected)
    {
        var geometry = new TbcFieldGeometry("vhs", system, numPulses: 5, outputLineCount: 7);
        int firstOutputLine = geometry.OutputFirstLine(first);
        int required = firstOutputLine + geometry.OutputLineCount + 1;
        double[] coordinates = Enumerable.Range(0, required + 2).Select(line => 32.0 + 100.0 * line).ToArray();
        var measured = new LineLocationResult(coordinates, new bool[coordinates.Length]);

        double[] output = geometry.CopyRenderLineLocations(measured, firstOutputLine);

        Assert.Equal(expected, firstOutputLine);
        Assert.NotSame(coordinates, output);
        Assert.Equal(Bits(coordinates), Bits(output));
        Assert.Equal(coordinates[^1], output[^1]);
        coordinates[^1] = -7.0;
        Assert.NotEqual(coordinates[^1], output[^1]);
        var tooShort = new LineLocationResult(new double[required - 1], new bool[required - 1]);
        var error = Assert.Throws<InvalidOperationException>(() =>
            geometry.CopyRenderLineLocations(tooShort, firstOutputLine));
        Assert.Contains($"{required} are required for TBC output", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    public void InvalidFscPreservesTheInputAndDoesNotCopy(double fscMHz)
    {
        var input = new LineLocationResult([100.0, 200.0], [false, true]);

        Assert.Same(input, TbcLineFscPhase.Shift(input, fscMHz, 40.0));
    }

    [Fact]
    public void FscShiftPreservesCoordinatesOrderFillIdentityAndPrecision()
    {
        var input = new LineLocationResult([100.25, double.NaN, 200.5], [false, true, false]);
        const double fscMHz = 3.5795454545454546;
        const double inputRateMHz = 20.0;
        double offset = ((117.25 / 360.0) / fscMHz) * inputRateMHz;

        LineLocationResult shifted = TbcLineFscPhase.Shift(input, fscMHz, inputRateMHz);

        Assert.Equal(BitConverter.DoubleToInt64Bits(100.25 - offset), BitConverter.DoubleToInt64Bits(shifted.Locations[0]));
        Assert.True(double.IsNaN(shifted.Locations[1]));
        Assert.Equal(BitConverter.DoubleToInt64Bits(200.5 - offset), BitConverter.DoubleToInt64Bits(shifted.Locations[2]));
        Assert.Equal(Bits([100.25, double.NaN, 200.5]), Bits(input.Locations));
        Assert.Same(input.Filled, shifted.Filled);
        Assert.NotSame(input.Locations, shifted.Locations);
    }

    [Theory]
    [InlineData("PAL", true)]
    [InlineData("PAL", false)]
    [InlineData("NTSC", true)]
    public void LaserDiscRetainsTheHSyncSnapshotBeforePalPilotAndBadLineRepair(string system, bool hasMatchingPilot)
    {
        const int lineLength = 100;
        const int lineCount = 14;
        var analyzer = new SyncAnalyzer(1_000_000.0, lineLength, 4.0, 2.0, 20.0);
        var geometry = new TbcFieldGeometry("ld", system, numPulses: 5, outputLineCount: 7);
        var hSync = new TbcHSyncRefiner(
            analyzer, system, HSyncRefineOptions.Default, "ld", UpstreamBehaviorProfile.V040, useApproxFloat32Sync: false);
        var pilot = new LaserDiscPalPilotRefiner(1.0, lineLength, 0.25);
        var align = new TbcFieldLineAlignment(
            analyzer.SampleRateHz, geometry, useCvbsReceiver: false, decodeLaserDiscVbi: true, decodeVbiData: true,
            hSync, pilot);
        double[] video = new double[lineCount * lineLength];
        var pilotSamples = new double[hasMatchingPilot ? video.Length : video.Length - 1];
        double[] positions = new double[lineCount];
        for (int line = 0; line < lineCount; line++)
        {
            int start = 20 + line * lineLength;
            positions[line] = start;
            Array.Fill(video, -40.0, start, 4);
            pilotSamples[start + 1 + line % 3] = 10.0;
            pilotSamples[start + 2 + line % 3] = -8.0;
        }
        positions[9] += 14.0;
        var input = new LineLocationResult(positions, new bool[lineCount]);
        long[] before = Bits(positions);
        var span = new RfDecodedSpan(0, [], video, video, VideoLowPass: video, VideoPilot: pilotSamples);

        (LineLocationResult aligned, LineLocationResult beforeColor) =
            align.Refine(span, video, input, Converter, -20.0, parallelizeLaserDiscLines: false);

        LineLocationResult expectedHSync = LaserDiscLineLocationRepair.MarkDerivativeErrors(hSync.Refine(
            span, LaserDiscLineLocationRepair.MarkDerivativeErrors(input), Converter, -20.0));
        Assert.Equal(Bits(expectedHSync.Locations), Bits(beforeColor.Locations));
        Assert.Equal(expectedHSync.Filled, beforeColor.Filled);
        Assert.True(beforeColor.Filled[9]);
        Assert.Equal(positions[9], beforeColor.Locations[9]);
        if (system == "PAL")
        {
            LineLocationResult afterPilot = hasMatchingPilot ? pilot.Refine(pilotSamples, expectedHSync) : expectedHSync;
            LineLocationResult expected = LaserDiscLineLocationRepair.FixBadLines(
                afterPilot, system, markDerivativeErrors: true);
            Assert.Equal(Bits(expected.Locations), Bits(aligned.Locations));
            Assert.Equal(expected.Filled, aligned.Filled);
            Assert.NotEqual(beforeColor.Locations[9], aligned.Locations[9]);
        }
        else
        {
            Assert.Same(beforeColor, aligned);
        }
        Assert.Equal(before, Bits(input.Locations));
        Assert.DoesNotContain(true, input.Filled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CvbsReceiverUsesItsPulseReferenceInsteadOfTheGenericLowPass(bool enabled)
    {
        const int lineLength = 256;
        const int lineCount = 150;
        var analyzer = new SyncAnalyzer(4_000_000.0, 64.0, 4.7, 2.35, 27.3);
        var geometry = new TbcFieldGeometry("cvbs", "PAL", numPulses: 5, outputLineCount: 313);
        var refiner = new TbcHSyncRefiner(
            analyzer, geometry.System, enabled ? HSyncRefineOptions.Default : HSyncRefineOptions.Disabled,
            "cvbs", UpstreamBehaviorProfile.V040, useApproxFloat32Sync: false);
        var align = new TbcFieldLineAlignment(
            analyzer.SampleRateHz, geometry, useCvbsReceiver: true, decodeLaserDiscVbi: false, decodeVbiData: false,
            refiner, palPilotRefiner: null);
        var waveform = new double[(lineCount + 1) * lineLength];
        var coords = new double[lineCount];
        for (int line = 0; line < lineCount; line++)
        {
            int start = lineLength + line * lineLength;
            coords[line] = start;
            Array.Fill(waveform, -12_000.0, start + 3, 19);
        }
        var input = new LineLocationResult(coords, new bool[lineCount]);
        var silence = new double[waveform.Length];
        var span = new RfDecodedSpan(0, [], silence, silence, VideoLowPass: silence);

        (LineLocationResult aligned, LineLocationResult beforeColor) =
            align.Refine(span, waveform, input, Converter, -20.0, parallelizeLaserDiscLines: false);

        Assert.Same(aligned, beforeColor);
        if (enabled)
        {
            long[] expected = Bits(CvbsReceiver.RefineHSync(waveform, coords, analyzer.SampleRateHz));
            Assert.Equal(expected, Bits(aligned.Locations));
            Assert.NotEqual(Bits(coords)[40], Bits(aligned.Locations)[40]);
            Assert.Same(input.Filled, aligned.Filled);
        }
        else
        {
            Assert.Same(input, aligned);
        }
    }

    private static long[] Bits(double[] values) => Array.ConvertAll(values, BitConverter.DoubleToInt64Bits);
}
