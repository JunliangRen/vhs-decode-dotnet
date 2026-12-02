using System.Runtime.InteropServices;
using System.Security.Cryptography;
using VHSDecode.Core.Tbc;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcLineResamplingPlanTests
{
    [Theory]
    [InlineData(TbcLineInterpolationMethod.Linear, TbcSampleResamplingKernel.KaiserSinc16, "19296CB33DBC5BB841C1DCBFD974F44584BB3EBC8C8D38A4FE0D413D931EDA9A")]
    [InlineData(TbcLineInterpolationMethod.Linear, TbcSampleResamplingKernel.CatmullRom4Float32, "C3396183518CA9090AF08E804138BC9560C8A456B23A2859231FA2EE51F27194")]
    [InlineData(TbcLineInterpolationMethod.Quadratic, TbcSampleResamplingKernel.KaiserSinc16, "A7D0664A3A4C9ACE6E62B96F5194A59A96AD239D2DDF556249BECE8AA23B0AD7")]
    [InlineData(TbcLineInterpolationMethod.Quadratic, TbcSampleResamplingKernel.CatmullRom4Float32, "921383274089E71EFC173727E14FEB24DA25801A750C582B7E7EA99CAB375362")]
    [InlineData(TbcLineInterpolationMethod.Cubic, TbcSampleResamplingKernel.KaiserSinc16, "CF1E7608164B73D630BD1506CD0C7E48A2C8A8F1926BB0E3628A5BD4C3426E68")]
    [InlineData(TbcLineInterpolationMethod.Cubic, TbcSampleResamplingKernel.CatmullRom4Float32, "C788BFB0B72741ADEA8E401CACCA0374DC59D2EEEEF068F5C6C016F3969BC890")]
    public void ShiftedOddLinesWithShortInputPreserveBaselineAndPlanReuse(
        TbcLineInterpolationMethod interpolation,
        TbcSampleResamplingKernel kernel,
        string shiftedBaselineHash)
    {
        const int OutputLineLength = 9;
        const int FirstLine = 1;
        const int LineCount = 3;
        const int SamplesPerLine = 5;
        const double Shift = 2.125;
        const double Unwritten = -777.0;
        double[] lineLocations = [-12.25, -4.25, 3.5, 12.75, 25.5];
        double[] source = Enumerable.Range(0, 11).Select(index => ((index * 13 % 29) - 14) / 16.0).ToArray();
        var resampler = new TbcLineResampler(
            OutputLineLength, interpolation, wowLevelAdjustSmoothing: 0.75, nominalInputLineLength: 8.0);
        using TbcLineResampler.ResamplingPlan plan = resampler.PrepareLineResampling(
            lineLocations, FirstLine, LineCount);
        double[] unshifted = resampler.ResamplePrepared(source, plan, kernel);
        double[] shifted = resampler.ResamplePreparedShifted(source, plan, Shift, kernel);
        var reused = new double[plan.DestinationLength];
        resampler.ResamplePreparedShifted(source, plan, Shift, reused, kernel);

        // The baseline hashes cover a plan whose shifted samples cross both ends of the RF buffer.
        Assert.Equal(shiftedBaselineHash, Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(shifted.AsSpan()))));
        Assert.Equal(shifted, reused);

        var preparedPrefixes = Enumerable.Repeat(Unwritten, plan.DestinationLength).ToArray();
        var computedPrefixes = preparedPrefixes.ToArray();
        resampler.ResamplePreparedLinePrefixes(source, plan, SamplesPerLine, preparedPrefixes, kernel);
        resampler.ResampleLinePrefixes(source, lineLocations, FirstLine, LineCount, SamplesPerLine, computedPrefixes, kernel);
        Assert.Equal(preparedPrefixes, computedPrefixes);
        for (int line = 0; line < LineCount; line++)
        {
            int start = line * OutputLineLength;
            Assert.Equal(unshifted.AsSpan(start, SamplesPerLine), computedPrefixes.AsSpan(start, SamplesPerLine));
            Assert.All(computedPrefixes[(start + SamplesPerLine)..(start + OutputLineLength)],
                sample => Assert.Equal(Unwritten, sample));
        }

        if (kernel == TbcSampleResamplingKernel.CatmullRom4Float32)
        {
            float[] floatSource = Array.ConvertAll(source, static sample => (float)sample);
            var converter = new VideoOutputConverter(ire0: 0, hzIre: 1, outputZero: 512, vsyncIre: -4, outputScale: 128);
            Assert.Equal(unshifted, resampler.ResamplePrepared(floatSource, plan, kernel));
            Assert.Equal(
                resampler.ResamplePreparedToUInt16(source, plan, converter, kernel),
                resampler.ResamplePreparedToUInt16(floatSource, plan, converter, kernel));
        }
        else
        {
            using TbcLineResampler.ResamplingPlan singleLine = resampler.PrepareLineResampling(lineLocations, FirstLine, 1);
            Assert.Equal(resampler.ResamplePrepared(source, singleLine), resampler.ResampleLine(source, lineLocations, FirstLine));
        }
    }

    [Theory]
    [InlineData(TbcLineInterpolationMethod.Linear)]
    [InlineData(TbcLineInterpolationMethod.Cubic)]
    public void PooledAndSplinePlansRejectForeignOwnersAndRepeatedDisposalIsSafe(TbcLineInterpolationMethod interpolation)
    {
        var owner = new TbcLineResampler(9, interpolation);
        var foreign = new TbcLineResampler(9, interpolation);
        double[] locations = [-2.5, 4.75, 11.125];
        double[] source = [-0.5, 0.0, 0.5, 1.0];
        using TbcLineResampler.ResamplingPlan plan = owner.PrepareLineResampling(locations, firstLine: 1, lineCount: 1);

        Assert.Throws<ArgumentException>("owner", () => foreign.ResamplePrepared(source, plan));
        double[] expected = owner.ResamplePrepared(source, plan);
        plan.Dispose();
        plan.Dispose();
        Assert.Throws<ObjectDisposedException>(() => owner.ResamplePreparedShifted(source, plan, sourcePositionShift: 0.25));

        using TbcLineResampler.ResamplingPlan next = owner.PrepareLineResampling(locations, firstLine: 1, lineCount: 1);
        Assert.Equal(expected, owner.ResamplePrepared(source, next));
    }

    [Theory]
    [InlineData(TbcLineInterpolationMethod.Linear, TbcSampleResamplingKernel.KaiserSinc16)]
    [InlineData(TbcLineInterpolationMethod.Linear, TbcSampleResamplingKernel.CatmullRom4Float32)]
    [InlineData(TbcLineInterpolationMethod.Quadratic, TbcSampleResamplingKernel.KaiserSinc16)]
    [InlineData(TbcLineInterpolationMethod.Quadratic, TbcSampleResamplingKernel.CatmullRom4Float32)]
    public void EmptyOutputAtNonzeroStartRetainsPrefixHistoryContract(
        TbcLineInterpolationMethod interpolation,
        TbcSampleResamplingKernel kernel)
    {
        const int OutputLineLength = 9;
        const int FirstLine = 2;
        var resampler = new TbcLineResampler(OutputLineLength, interpolation, wowLevelAdjustSmoothing: 0.75);
        double[] locations = [-2.5, 4.75, 11.125];
        double[] source = [-0.5, 0.0, 0.5, 1.0];
        using TbcLineResampler.ResamplingPlan plan = resampler.PrepareLineResampling(locations, FirstLine, lineCount: 0);

        Assert.Equal(FirstLine * OutputLineLength, plan.PrefixSamples);
        Assert.Equal(0, plan.DestinationLength);
        Assert.Empty(resampler.ResamplePrepared(source, plan, kernel));
        Assert.Empty(resampler.ResamplePreparedShifted(source, plan, sourcePositionShift: 0.25, kernel));
        resampler.ResamplePreparedLinePrefixes(source, plan, samplesPerLine: 5, [], kernel);
        resampler.ResampleLinePrefixes(source, locations, FirstLine, lineCount: 0, samplesPerLine: 5, [], kernel);
    }
}
