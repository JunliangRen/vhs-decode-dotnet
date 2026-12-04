using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcHSyncEdgeAndRangeTests
{
    private static readonly VideoOutputConverter Converter = new(0.0, 1.0, 256, -40.0, 10.0);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RightEdgeCanRecoverAPreviouslyFilledLine(bool float32)
    {
        double[] waveform = Enumerable.Repeat(20.0, 260).ToArray();
        Array.Fill(waveform, -40.0, 101, 50);
        var span = new RfDecodedSpan(0, [], waveform, waveform, VideoLowPass: waveform)
        {
            VideoLowPassFloat32 = float32 ? waveform.Select(value => (float)value).ToArray() : null
        };
        var input = new LineLocationResult([101.0], [true]);
        var analyzer = new SyncAnalyzer(10_000_000.0, 10.0, 5.0, 2.5, 8.0);

        LineLocationResult left = Refine(HSyncRefineOptions.LeftOnly);
        LineLocationResult both = Refine(HSyncRefineOptions.Default);

        Assert.Equal(101.0, left.Locations[0]);
        Assert.True(left.Filled[0]);
        // The right midpoint is checked first; its position still comes from the original -20 crossing.
        double expected = (150.0 + (20.0 / 60.0)) - 50.0 + (2.25 * (10.0 / 40.0));
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(both.Locations[0]));
        Assert.False(both.Filled[0]);
        Assert.Equal(101.0, input.Locations[0]);
        Assert.True(input.Filled[0]);

        LineLocationResult Refine(HSyncRefineOptions options)
            => new TbcHSyncRefiner(analyzer, "NTSC", options, "vhs",
                UpstreamBehaviorProfile.V040, useApproxFloat32Sync: float32)
                .Refine(span, input, Converter, -20.0);
    }

    [Theory]
    [InlineData("cvbs", false)]
    [InlineData("vhs", true)]
    public void CompositeEdgeUsesConverterThresholdAndVhsUsesDetectedThreshold(string decodeType, bool filled)
    {
        double[] waveform = Enumerable.Repeat(20.0, 260).ToArray();
        Array.Fill(waveform, -40.0, 101, 50);
        var span = new RfDecodedSpan(0, [], waveform, waveform, VideoLowPass: waveform);
        var input = new LineLocationResult([101.0], [false]);
        var analyzer = new SyncAnalyzer(10_000_000.0, 10.0, 5.0, 2.5, 8.0);
        var refiner = new TbcHSyncRefiner(
            analyzer, "NTSC", HSyncRefineOptions.LeftOnly, decodeType,
            UpstreamBehaviorProfile.V040, useApproxFloat32Sync: false);

        LineLocationResult output = refiner.Refine(span, input, Converter, detectedSyncThreshold: 100.0);

        Assert.Equal(filled ? 101.0 : 100.5, output.Locations[0]);
        Assert.Equal(filled, output.Filled[0]);
    }

    [Theory]
    [InlineData("PAL", true)]
    [InlineData("SECAM", true)]
    [InlineData("NTSC", false)]
    [InlineData("PAL_M", false)]
    public void PalParentSystemAlsoSkipsTheTwoEarlierVSyncLines(string system, bool isPal)
    {
        var analyzer = new SyncAnalyzer(10_000_000.0, 10.0, 5.0, 2.5, 8.0);
        var refiner = new TbcHSyncRefiner(
            analyzer, system, HSyncRefineOptions.LeftOnly, "vhs",
            UpstreamBehaviorProfile.V040, useApproxFloat32Sync: false);
        double[] waveform = Enumerable.Repeat(20.0, 900).ToArray();
        double[] coordinates = Enumerable.Range(0, 8).Select(line => 61.0 + line * 100).ToArray();
        foreach (double coordinate in coordinates)
        {
            Array.Fill(waveform, -40.0, (int)coordinate, 50);
        }
        var span = new RfDecodedSpan(0, [], waveform, waveform, VideoLowPass: waveform);

        LineLocationResult output = refiner.Refine(
            span, new LineLocationResult(coordinates, new bool[coordinates.Length]), Converter, -20.0);

        Assert.Equal([false, isPal, isPal, true, true, true, true, false], output.Filled);
        Assert.Equal(coordinates[1] - (isPal ? 0.0 : 0.5), output.Locations[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnsearchableTapeLocationsRetainTheirBitsAndExistingFillState(bool float32)
    {
        var waveform = new double[40];
        var span = new RfDecodedSpan(0, [], waveform, waveform, VideoLowPass: waveform)
        {
            VideoLowPassFloat32 = float32 ? new float[40] : null
        };
        var analyzer = new SyncAnalyzer(1_000_000.0, 100.0, 4.0, 2.0, 20.0);
        var refiner = new TbcHSyncRefiner(
            analyzer, "NTSC", HSyncRefineOptions.Default, "vhs",
            UpstreamBehaviorProfile.Current, useApproxFloat32Sync: float32);
        double payloadNaN = BitConverter.Int64BitsToDouble(0x7ff8_0000_0000_0042);
        var input = new LineLocationResult([-1.0, payloadNaN, double.PositiveInfinity], [true, false, true]);

        LineLocationResult output = refiner.Refine(span, input, Converter, -20.0);

        Assert.Equal(Bits(input.Locations), Bits(output.Locations));
        Assert.Equal(input.Filled, output.Filled);
        Assert.NotSame(input.Locations, output.Locations);
        Assert.NotSame(input.Filled, output.Filled);
    }

    [Theory]
    [InlineData(272)]
    [InlineData(273)]
    [InlineData(314)]
    public void LaserDiscRangeBoundariesAndSerialFallbackPreserveCoordinatesAndFillBits(int lineCount)
    {
        const int lineLength = 100;
        const int first = 20;
        var analyzer = new SyncAnalyzer(1_000_000.0, lineLength, 4.0, 2.0, 20.0);
        var refiner = new TbcHSyncRefiner(
            analyzer, "NTSC", HSyncRefineOptions.Disabled, "ld",
            UpstreamBehaviorProfile.V040, useApproxFloat32Sync: false);
        double[] waveform = new double[lineCount * lineLength];
        double[] coordinates = Enumerable.Range(0, lineCount).Select(line => (double)(first + line * lineLength)).ToArray();
        foreach (double coordinate in coordinates)
        {
            Array.Fill(waveform, -40.0, (int)coordinate, 4);
        }
        var input = new LineLocationResult(coordinates, new bool[lineCount]);
        foreach (int line in new[] { 68, 136, 204 })
        {
            waveform[(int)coordinates[line] + 5] = 100.0;
            input.Filled[line - 1] = true;
        }
        coordinates[^1] = double.NaN;
        var span = new RfDecodedSpan(0, [], waveform, waveform, VideoLowPass: waveform);
        long[] beforeWaveform = Bits(waveform);
        long[] beforeCoordinates = Bits(coordinates);
        bool[] beforeFlags = input.Filled.ToArray();

        LineLocationResult serial = refiner.Refine(span, input, Converter, detectedSyncThreshold: 100.0);
        LineLocationResult requestedParallel = refiner.Refine(
            span, input, Converter, detectedSyncThreshold: 100.0, parallelizeLaserDiscLines: true);

        Assert.Equal(Bits(serial.Locations), Bits(requestedParallel.Locations));
        Assert.Equal(serial.Filled, requestedParallel.Filled);
        foreach (int line in new[] { 68, 136, 204 })
        {
            Assert.Equal(coordinates[line - 1], requestedParallel.Locations[line - 1]);
            Assert.True(requestedParallel.Filled[line - 1]);
            Assert.Equal(coordinates[line], requestedParallel.Locations[line]);
            Assert.True(requestedParallel.Filled[line]);
            Assert.Equal(coordinates[line + 1] - 0.5, requestedParallel.Locations[line + 1]);
            Assert.False(requestedParallel.Filled[line + 1]);
        }
        Assert.True(requestedParallel.Filled[^1]);
        Assert.Equal(beforeCoordinates, Bits(coordinates));
        Assert.Equal(beforeFlags, input.Filled);
        Assert.Equal(beforeWaveform, Bits(waveform));

        var shortLowPass = span with { VideoLowPass = waveform[..^1] };
        Assert.Same(input, refiner.Refine(shortLowPass, input, Converter, -20.0, parallelizeLaserDiscLines: true));
    }

    private static long[] Bits(double[] values) => Array.ConvertAll(values, BitConverter.DoubleToInt64Bits);
}
