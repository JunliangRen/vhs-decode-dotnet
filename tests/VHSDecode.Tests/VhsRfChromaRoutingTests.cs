using System.Buffers.Binary;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Rf;
using Xunit;

namespace VHSDecode.Tests;

public sealed class VhsRfChromaRoutingTests
{
    private const int Length = 1024;
    private const double SampleRateHz = 40_000_000.0;

    [Theory]
    [InlineData(UpstreamBehaviorProfile.V040)]
    [InlineData(UpstreamBehaviorProfile.Current)]
    public void AfcStreamChromaSurvivesReuseOfPooledRawInput(UpstreamBehaviorProfile profile)
    {
        var options = new DecodeFilterOptions(UseChromaAfc: true,
            FmDemodulatorMode: RfFmDemodulatorMode.VhsRustApproximation)
        {
            UseCurrentVhsFilters = profile == UpstreamBehaviorProfile.Current
        };
        FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
        DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(parameters, SampleRateHz, Length, options);
        Assert.NotNull(filters.ChromaBurstSos);
        Assert.Null(filters.CurrentChromaBlockGain);

        var loader = new Int16SampleLoader();
        var reusable = new double[Length];
        loader.ReturnReusable(reusable);
        using var pipeline = new RfBlockDecodePipeline(loader, filters, SampleRateHz, options,
            retainRfDiagnosticChannels: false, dspBackend: DspBackend.Exact, upstreamBehaviorProfile: profile);
        short[] firstSamples = BuildSignal();
        short[] secondSamples = firstSamples.Select(static sample => (short)-sample).ToArray();
        using MemoryStream stream = OpenInput(firstSamples, secondSamples);
        double[] firstExpected = firstSamples.Select(static sample => (double)sample).ToArray();
        double[] secondExpected = secondSamples.Select(static sample => (double)sample).ToArray();

        RfPipelineBlock first = Assert.IsType<RfPipelineBlock>(pipeline.DecodeStreamBlockWithInput(stream, 0, Length));
        try
        {
            Assert.Empty(first.Input);
            Assert.Empty(first.Demodulated.Analytic);
            Assert.Null(first.Demodulated.ChromaFloat32);
            double[] chroma = Assert.IsType<double[]>(first.Demodulated.Chroma);
            Assert.NotSame(reusable, chroma);
            Assert.Equal(firstExpected, reusable);
            Assert.Equal(firstExpected, chroma);

            RfPipelineBlock second = Assert.IsType<RfPipelineBlock>(
                pipeline.DecodeStreamBlockWithInput(stream, Length, Length));
            try
            {
                Assert.Equal(secondExpected, reusable);
                Assert.Equal(secondExpected, second.Demodulated.Chroma);
                Assert.Equal(firstExpected, chroma);
                Assert.Null(second.Demodulated.ChromaFloat32);
            }
            finally
            {
                pipeline.ReleaseStreamBlock(second);
            }
        }
        finally
        {
            pipeline.ReleaseStreamBlock(first);
        }
    }

    [Fact]
    public void TypeCChromaFromDemodulatedVideoStaysDoubleInCompactStreamBlocks()
    {
        FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters("PAL", "TYPEC", "sp");
        var options = new DecodeFilterOptions(FmDemodulatorMode: RfFmDemodulatorMode.VhsRustApproximation);
        DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(parameters, SampleRateHz, Length, options);
        Assert.True(filters.ChromaBurstUsesDemodulatedVideo);
        SosSection[] burstSos = Assert.IsType<SosSection[]>(filters.ChromaBurstSos);
        Assert.Null(filters.ChromaBurstAudioNotch);
        Assert.Null(filters.ChromaBurstVideoNotch);
        using var pipeline = new RfBlockDecodePipeline(new Int16SampleLoader(), filters, SampleRateHz, options,
            retainRfDiagnosticChannels: false, dspBackend: DspBackend.Exact);
        double[] input = BuildSignal().Select(static sample => (double)sample).ToArray();

        RfPipelineBlock full = pipeline.DecodePreparedBlock(input.ToArray(), reportDiagnostics: false);
        double[] expected = ExtractChroma(full.Demodulated.Video);
        double[] rawRfControl = ExtractChroma(input);
        RfPipelineBlock compact = pipeline.DecodePreparedStreamBlock(input, reportDiagnostics: false);
        try
        {
            Assert.Empty(compact.Input);
            Assert.Empty(compact.Demodulated.Analytic);
            Assert.Null(compact.Demodulated.ChromaFloat32);
            double[] chroma = Assert.IsType<double[]>(compact.Demodulated.Chroma);
            Assert.Equal(Length, chroma.Length);
            Assert.Equal(expected, chroma);
            Assert.False(rawRfControl.AsSpan().SequenceEqual(chroma));
        }
        finally
        {
            pipeline.ReleaseStreamBlock(compact);
        }

        double[] ExtractChroma(double[] samples) => VhsChromaDecoder.ShiftChromaAndRemoveDcInPlace(
            SosFilter.ApplyForwardBackward(burstSos, samples),
            filters.ChromaOffsetSamples);
    }

    [Fact]
    public void LaserDiscWithoutTapeChromaLeavesBothChromaChannelsAbsent()
    {
        FormatParameterSet parameters = FormatCatalog.Default.GetLaserDiscParameters("NTSC", lowBand: false);
        var options = new DecodeFilterOptions(LdDecodeDigitalAudio: false, LdDecodeAnalogAudio: false);
        DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(parameters, SampleRateHz, Length, options);
        using var pipeline = new RfBlockDecodePipeline(new Int16SampleLoader(), filters, SampleRateHz, options,
            retainRfDiagnosticChannels: false, dspBackend: DspBackend.Exact);
        double[] input = BuildSignal().Select(static sample => (double)sample).ToArray();

        RfPipelineBlock block = pipeline.DecodePreparedStreamBlock(input, reportDiagnostics: false);
        try
        {
            Assert.Null(block.Demodulated.Chroma);
            Assert.Null(block.Demodulated.ChromaFloat32);
            Assert.Equal(Length, block.Demodulated.Video.Length);
        }
        finally
        {
            pipeline.ReleaseStreamBlock(block);
        }
    }

    private static short[] BuildSignal()
        => Enumerable.Range(0, Length)
            .Select(static i => (short)(13_000.0 * Math.Sin(i * 0.625) + 1_700.0 * Math.Cos(i * 0.099)))
            .ToArray();

    private static MemoryStream OpenInput(short[] first, short[] second)
    {
        var bytes = new byte[(first.Length + second.Length) * sizeof(short)];
        for (int i = 0; i < first.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * sizeof(short)), first[i]);
        }
        for (int i = 0; i < second.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan((first.Length + i) * sizeof(short)), second[i]);
        }

        return new MemoryStream(bytes, writable: false);
    }
}
