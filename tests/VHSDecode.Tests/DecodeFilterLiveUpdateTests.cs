using System.Buffers.Binary;
using System.Numerics;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class DecodeFilterLiveUpdateTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LaserDiscMtfUpdateKeepsSessionArraysAndHonorsCacheInvalidation(bool invalidateCachedBlocks)
    {
        using DecodeSession session = CreateLaserDiscSession();
        using MemoryStream input = CreateLaserDiscInput(session.BlockLength);
        RfDecodedSpan first = Assert.IsType<RfDecodedSpan>(session.StreamDecoder.Read(input, 0, 64));
        RfDecodedBlockCache cache = session.StreamDecoder.BlockCache;
        RfPipelineBlock originalBlock = Assert.Single(cache.RetainedDecodedBlocks);
        Complex[] response = session.Filters.RfMtf;
        double[] magnitude = session.Filters.RfMtfMagnitude;
        const double targetMtf = 0.25;
        Complex[] expected = DecodeFilterSetBuilder.BuildLaserDiscMtf(
            session.Parameters, session.FilterOptions, targetMtf, session.DecodeSampleRateHz, session.BlockLength);
        Assert.False(expected.AsSpan().SequenceEqual(response));

        TbcSequenceNavigation.ApplyLaserDiscMtf(session, targetMtf, invalidateCachedBlocks);

        Assert.Same(response, session.Filters.RfMtf);
        Assert.Same(magnitude, session.Filters.RfMtfMagnitude);
        Assert.Equal(expected, response);
        Assert.Equal(expected.Select(value => value.Magnitude), magnitude);
        if (invalidateCachedBlocks)
        {
            Assert.True(cache.IsUnused);
        }
        else
        {
            Assert.Same(originalBlock, Assert.Single(cache.RetainedDecodedBlocks));
        }

        RfDecodedSpan next = Assert.IsType<RfDecodedSpan>(session.StreamDecoder.Read(input, 0, 64));
        RfPipelineBlock nextBlock = Assert.Single(cache.RetainedDecodedBlocks);
        if (invalidateCachedBlocks)
        {
            Assert.NotSame(originalBlock, nextBlock);
            Assert.False(first.Video.AsSpan().SequenceEqual(next.Video));
        }
        else
        {
            Assert.Same(originalBlock, nextBlock);
            Assert.Equal(first.Video, next.Video);
        }
    }

    [Fact]
    public void InvalidLaserDiscMtfLeavesResponsesAndCachedBlockUntouched()
    {
        using DecodeSession session = CreateLaserDiscSession();
        using MemoryStream input = CreateLaserDiscInput(session.BlockLength);
        Assert.NotNull(session.StreamDecoder.Read(input, 0, 64));
        RfDecodedBlockCache cache = session.StreamDecoder.BlockCache;
        RfPipelineBlock originalBlock = Assert.Single(cache.RetainedDecodedBlocks);
        Complex[] response = session.Filters.RfMtf.ToArray();
        double[] magnitude = session.Filters.RfMtfMagnitude.ToArray();

        ArgumentOutOfRangeException failure = Assert.Throws<ArgumentOutOfRangeException>(() =>
            TbcSequenceNavigation.ApplyLaserDiscMtf(session, double.NaN, invalidateCachedBlocks: true));

        Assert.Equal("targetMtf", failure.ParamName);
        Assert.Equal(response, session.Filters.RfMtf);
        Assert.Equal(magnitude, session.Filters.RfMtfMagnitude);
        Assert.Same(originalBlock, Assert.Single(cache.RetainedDecodedBlocks));
    }

    [Theory]
    [InlineData("PAL", "current", "32", 32_000_000.0, 626_953.0, 1_300_000.0)]
    [InlineData("NTSC", "v0.4.0", "40", 40_000_000.0, 629_370.6293706294, 1_200_000.0)]
    public void VhsAfcRuntimeUsesDecodeRateAndLeavesTheConfiguredPreFilterAlone(
        string system,
        string profile,
        string frequencyMHz,
        double decodeRateHz,
        double nominalCarrierHz,
        double nominalHighCutoffHz)
    {
        ParsedCommand command = new CommandLineParser().Parse(CliSpecs.Vhs, [
            "--system", system, "--compat-version", profile, "--dsp-backend", "exact",
            "--cafc", "--frequency", frequencyMHz, "--no_resample", "input.s16", "out"
        ]);
        using DecodeSession session = DecodeSessionFactory.Create(command, blockLength: 4096);
        VhsChromaFieldOptions options = Assert.IsType<VhsChromaFieldOptions>(session.TbcFieldDecoder.ChromaFieldOptions);
        IReadOnlyList<SosSection> configured =
            Assert.IsAssignableFrom<IReadOnlyList<SosSection>>(options.ChromaPreSosFilter);
        const int order = 4;
        const double lowCutoffHz = 60_000.0;
        double upperRatio = nominalHighCutoffHz / nominalCarrierHz;
        Assert.True(options.ChromaAfcTrackCarrier);
        Assert.Equal(decodeRateHz, options.ChromaAfcDecodeSampleRateHz);
        Assert.Equal(nominalCarrierHz, options.ColorUnderCarrierHz);
        Assert.Equal(order, options.ChromaAfcPreFilterOrder);
        Assert.Equal(lowCutoffHz, options.ChromaAfcPreFilterLowHz);
        Assert.Equal(upperRatio, options.ChromaAfcPreFilterUpperRatio);

        double previousCarrierHz = nominalCarrierHz * 1.25;
        double nyquistHz = decodeRateHz / 2.0;
        SosSection[] coefficients = IirFilterDesign.ButterworthBandPassSos(
            order, lowCutoffHz / nyquistHz, nominalHighCutoffHz / nyquistHz);
        SosSection[] retuned = IirFilterDesign.ButterworthBandPassSos(
            order, lowCutoffHz / nyquistHz, previousCarrierHz * upperRatio / nyquistHz);
        var chroma = new double[512];
        for (int i = 0; i < chroma.Length; i++)
        {
            chroma[i] = Math.Sin(2.0 * Math.PI * i / 61.0) + 0.5 * Math.Cos(2.0 * Math.PI * i / 21.0);
        }

        VhsChromaFieldOptions fixedBand = options with { ChromaAfcTrackCarrier = false };
        double[] original = VhsChromaFilters.ApplyChromaPreFilter(chroma, fixedBand);
        double[] expected = VhsChromaFilters.ApplyChromaPreFilter(chroma, fixedBand with { ChromaPreSosFilter = retuned });
        double[] tracked = VhsChromaFilters.ApplyChromaPreFilter(chroma, options, previousCarrierHz);

        Assert.Equal(expected, tracked);
        Assert.False(original.AsSpan().SequenceEqual(tracked));
        Assert.Same(configured, options.ChromaPreSosFilter);
        Assert.Equal(coefficients, configured);
    }

    private static DecodeSession CreateLaserDiscSession()
    {
        ParsedCommand command = new CommandLineParser().Parse(CliSpecs.LaserDisc, [
            "--NTSC", "--dsp-backend", "exact", "--threads", "1", "--noEFM",
            "--disable_analog_audio", "input.s16", "out"
        ]);
        return DecodeSessionFactory.Create(command, blockLength: 4096);
    }

    private static MemoryStream CreateLaserDiscInput(int blockLength)
    {
        var bytes = new byte[blockLength * sizeof(short)];
        for (int i = 0; i < blockLength; i++)
        {
            double phase = 2.0 * Math.PI * i;
            short sample = (short)(12_000.0 * Math.Sin(0.21 * phase) + 4_000.0 * Math.Cos(0.19 * phase));
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * sizeof(short), sizeof(short)), sample);
        }

        return new MemoryStream(bytes);
    }
}
