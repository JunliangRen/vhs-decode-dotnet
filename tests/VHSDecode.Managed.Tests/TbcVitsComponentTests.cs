using System.Text.Json;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcVitsComponentTests
{
    [Fact]
    public void ConfiguredSliceListKeepsValidEntriesInOrderAndIgnoresShortTuples()
    {
        using JsonDocument config = JsonDocument.Parse("""
            {"white":[null,[19,1.25,3.5],{},[20,1.0],[23,0,2.0,100]],"wrong":"type"}
            """);

        Assert.Equal(
            [(19, 1.25, 3.5), (23, 0.0, 2.0)],
            TbcVitsSampleReader.ReadSliceTuples(config.RootElement, "white"));
        Assert.Empty(TbcVitsSampleReader.ReadSliceTuples(config.RootElement, "wrong"));
        Assert.Empty(TbcVitsSampleReader.ReadSliceTuples(config.RootElement, "missing"));
    }

    [Fact]
    public void Float32PayloadUsesRawCodesOnlyWhenItsShapeMatchesTheField()
    {
        using DecodeSession session = CreateSession("NTSC");
        ushort[] quantized = [15, 75, 210, 490];
        double[] original = [19.123456, 81.25, 220.5, 491.25];
        var payload = new TbcOutputPayload(
            TbcOutputWriter.ToLittleEndianFloat32Bytes(original), TbcOutputSampleFormat.Float32);
        TbcDecodedField field = BuildField(quantized) with { OutputPayload = payload };
        double[] raw = Assert.IsType<double[]>(TbcVitsSampleReader.ReadFloat32TbcPayload(field));
        double[] widened = original.Select(value => (double)(float)value).ToArray();
        Assert.Equal(widened, raw);

        var slice = (Line: 1, StartUsec: 0.0, LengthUsec: 0.2);
        Assert.True(TbcVitsSampleReader.TryReadMetricTbcSlice(session, field, raw, slice, out double[] rawWindow));
        Assert.Equal(widened[..3], rawWindow);

        var shortField = field with { Samples = quantized[..^1] };
        Assert.Null(TbcVitsSampleReader.ReadFloat32TbcPayload(shortField));
        Assert.True(TbcVitsSampleReader.TryReadMetricTbcSlice(session, shortField, null, slice, out double[] u16Window));
        Assert.Equal([15.0, 75.0, 210.0], u16Window);
        Assert.False(TbcVitsSampleReader.TryReadMetricTbcSlice(session, shortField, raw, "no_vits_slice", out double[] missing));
        Assert.Empty(missing);
        Assert.False(TbcVitsSampleReader.TryReadTbcSlice(
            quantized[..^2], session, slice.Line, slice.StartUsec, slice.LengthUsec, out double[] shortWindow));
        Assert.Empty(shortWindow);
        Assert.False(TbcVitsSampleReader.TryGetTbcSliceRange(session, 0, 0.0, 0.2, quantized.Length, out _, out _));
    }

    [Theory]
    [InlineData("PAL", true, 3, 0.0, 0)]
    [InlineData("PAL", false, 4, 0.0, 0)]
    [InlineData("NTSC", false, 1, 0.0, 0)]
    [InlineData("PAL", true, 3, 1.5, 2)]
    [InlineData("PAL", false, 4, 1.5, 2)]
    [InlineData("NTSC", false, 1, 1.5, 2)]
    public void PreTbcSlicesUseTheLocalLineClockForTheStartAndNominalRateForTheLength(
        string system,
        bool isFirstField,
        int expectedPhysicalLine,
        double startUsec,
        int expectedLocalOffset)
    {
        using DecodeSession session = CreateSession(system);
        double[] source = Enumerable.Range(0, 650).Select(sample => sample * 0.5).ToArray();
        double[] locations = [0.0, 100.0, 200.0, 300.0, 400.0, 500.0];
        TbcDecodedField field = BuildField([70]) with { LineLocations = new LineLocationResult(locations, new bool[6]) };
        const int nominalSampleCount = 10;
        double lengthUsec = nominalSampleCount / (session.DecodeSampleRateHz / 1_000_000.0);
        const int delay = 3;
        int expectedStart = 100 * expectedPhysicalLine + expectedLocalOffset - delay;

        Assert.True(TbcVitsSampleReader.TryReadPreTbcSlice(
            session, field, isFirstField, 1, startUsec, lengthUsec, delay, source, out double[] window));
        Assert.Equal(source.AsSpan(expectedStart, nominalSampleCount + 1).ToArray(), window);
        Assert.False(TbcVitsSampleReader.TryReadPreTbcSlice(
            session, field, isFirstField, 1, startUsec, lengthUsec, delay, source[..expectedStart], out double[] tooShort));
        Assert.Empty(tooShort);
        Assert.False(TbcVitsSampleReader.TryReadPreTbcSlice(
            session, field, isFirstField, 1, startUsec, lengthUsec, delay, null, out double[] missing));
        Assert.Empty(missing);
    }

    [Fact]
    public void Float32IreAndQuantizedMeanKeepTheirDistinctSubtractionRules()
    {
        using DecodeSession session = CreateSession("NTSC");
        ushort value = (ushort)(session.VideoOutput.OutputZero - 1);
        double expectedRaw = ((value - session.VideoOutput.OutputZero) / session.VideoOutput.OutputScale)
            + session.VideoOutput.VSyncIre;
        double expectedQuantized = session.VideoOutput.OutputToIreWithUInt16Subtraction(value);

        Assert.Equal(expectedRaw, TbcVitsStatistics.MeanIreNumpyFloat64([value], session, quantizedOutput: false));
        Assert.Equal(expectedQuantized, TbcVitsStatistics.MeanIreNumpyFloat64([value], session));
        Assert.Equal(expectedQuantized, TbcVitsStatistics.MeanIreNumbaFloat64([value], session));
        Assert.NotEqual(expectedRaw, expectedQuantized);
    }

    [Fact]
    public void MetricProjectionKeepsConfiguredKeyOrderPrecisionAndFiniteValues()
    {
        var raw = new Dictionary<string, double>
        {
            ["blackToWhiteRFRatio"] = 1.23456,
            ["bPSNR"] = 28.375,
            ["greyIRE"] = double.NaN,
            ["ntscLine19Burst70IRE"] = 0.12549,
            ["wSNR"] = 40.125,
            ["quiet"] = double.PositiveInfinity
        };

        var basic = TbcVitsMetricProjection.RoundMetrics(raw, verbose: false);
        var verbose = TbcVitsMetricProjection.RoundMetrics(raw, verbose: true);

        Assert.Equal(["wSNR", "bPSNR"], basic.Keys);
        Assert.Equal(["blackToWhiteRFRatio", "bPSNR", "ntscLine19Burst70IRE", "wSNR"], verbose.Keys);
        Assert.Equal(40.1, basic["wSNR"]);
        Assert.Equal(28.4, basic["bPSNR"]);
        Assert.Equal(1.2346, verbose["blackToWhiteRFRatio"]);
        Assert.Equal(0.125, verbose["ntscLine19Burst70IRE"]);
        Assert.DoesNotContain("greyIRE", verbose.Keys);
        Assert.DoesNotContain("quiet", verbose.Keys);
    }

    [Theory]
    [InlineData(40, false)]
    [InlineData(41, true)]
    [InlineData(99, true)]
    [InlineData(100, false)]
    public void NtscColorGateUsesStrictRawU16CodeBounds(ushort value, bool accepted)
    {
        ushort[] samples = [0, 70, value, 70, 200];
        Assert.Equal(accepted, LaserDiscVitsMetrics.IsNtscLine19ColorGateValid(samples, 1, 4));
    }

    [Fact]
    public void SecondNtscFieldUsesValidHistoryAndCurrentPhaseForColorMetrics()
    {
        using DecodeSession session = CreateSession("NTSC", verbose: true);
        ushort[] current = BuildColorField(session, seed: 1);
        ushort[] previous = BuildColorField(session, seed: 2);
        TbcDecodedField field = BuildField(current) with { FieldPhaseId = 1 };
        TbcDecodedField history = BuildField(previous) with { FieldPhaseId = 4 };

        var first = TbcVitsMetrics.ComputeBasicVitsMetrics(session, field, isFirstField: true, history);
        var second = TbcVitsMetrics.ComputeBasicVitsMetrics(session, field, isFirstField: false, history);
        var differentOldPhase = TbcVitsMetrics.ComputeBasicVitsMetrics(
            session, field, isFirstField: false, history, previousFieldPhaseId: 2);
        var noHistory = TbcVitsMetrics.ComputeBasicVitsMetrics(session, field, isFirstField: false);

        Assert.Contains("ntscLine19ColorPhase", first.Keys);
        Assert.DoesNotContain("ntscLine19Color3DRawSNR", first.Keys);
        Assert.Contains("ntscLine19Burst70IRE", second.Keys);
        Assert.Contains("ntscLine19Color3DRawSNR", second.Keys);
        Assert.Equal(second.ToArray(), differentOldPhase.ToArray());
        Assert.DoesNotContain("ntscLine19Color3DRawSNR", noHistory.Keys);

        Assert.True(TbcVitsSampleReader.TryGetTbcSliceRange(session, 19, 14.0, 18.0, previous.Length, out int gate, out _));
        previous[gate] = 100;
        var failedGate = TbcVitsMetrics.ComputeBasicVitsMetrics(session, field, isFirstField: false, history);
        Assert.DoesNotContain("ntscLine19Color3DRawSNR", failedGate.Keys);
        Assert.Equal(noHistory.ToArray(), failedGate.ToArray());
    }

    private static ushort[] BuildColorField(DecodeSession session, ulong seed)
    {
        ushort[] result = Enumerable.Repeat((ushort)70, session.TbcFrameSpec.FieldSampleCount).ToArray();
        Assert.True(TbcVitsSampleReader.TryGetTbcSliceRange(session, 19, 0.0, 40.0, result.Length, out int start, out int end));
        for (int index = start; index < end; index++)
        {
            seed = unchecked((seed * 6_364_136_223_846_793_005UL) + 1_442_695_040_888_963_407UL);
            result[index] = (ushort)(41 + (seed >> 32) % 59);
        }

        return result;
    }

    private static TbcDecodedField BuildField(ushort[] samples)
        => new(0, samples, new LineLocationResult([], []),
            new SyncTiming(0.0, 0.0, 0.0, new SyncRange(0.0, 0.0), new SyncRange(0.0, 0.0), new SyncRange(0.0, 0.0)),
            0.0, 0.0, 0, 0);

    private static DecodeSession CreateSession(string system, bool verbose = false)
    {
        string[] options = [system == "NTSC" ? "--NTSC" : "--PAL", "--noEFM", "--disable_analog_audio",
            "--dsp-backend", "exact", "--threads", "1"];
        return DecodeSessionFactory.Create(new CommandLineParser().Parse(
            CliSpecs.LaserDisc, verbose ? [.. options, "--verboseVITS", "input.s16", "outbase"] : [.. options, "input.s16", "outbase"]));
    }
}
