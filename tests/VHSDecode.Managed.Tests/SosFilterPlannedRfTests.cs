using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class SosFilterPlannedRfTests
{
    [Theory]
    [InlineData(1, null)]
    [InlineData(2, 0)]
    [InlineData(4, null)]
    [InlineData(4, 0)]
    [InlineData(4, 270)]
    [InlineData(21, 20)]
    [InlineData(33, 7)]
    public void PlannedMixedPrecisionPathsPreservePerCallBits(int sectionCount, int? padLength)
    {
        SosSection[] sections = MakeSections(sectionCount);
        var plan = new SosFilter.Float32Plan(sections);
        double[] input = MakeInput(1_025);
        float[] singleInput = Array.ConvertAll(input, value => (float)value);
        var plannedSingle = new float[input.Length];
        var plannedDouble = new double[input.Length];

        float[] expectedSingle = SosFilter.ApplyForwardBackwardFloat32ToSingle(sections, input, padLength);
        plan.ApplyToSingle(input, plannedSingle, padLength);
        AssertEqualBits(expectedSingle, plannedSingle);

        double[] expectedDouble = SosFilter.ApplyForwardBackwardFloat32(sections, input, padLength);
        plan.ApplyToDouble(input, plannedDouble, padLength);
        AssertEqualBits(expectedDouble, plannedDouble);

        SosFilter.ApplyForwardBackwardFloat32(sections, singleInput, expectedDouble, padLength);
        plan.ApplyToDouble(singleInput, plannedDouble, padLength);
        AssertEqualBits(expectedDouble, plannedDouble);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    public void PlannedDoubleDestinationCanOverlapTheInput(int padLength)
    {
        SosSection[] sections = MakeSections(4);
        var plan = new SosFilter.Float32Plan(sections);
        double[] input = MakeInput(1_025);
        double[] expected = SosFilter.ApplyForwardBackwardFloat32(sections, input, padLength);
        var overlap = new double[input.Length + 1];
        input.CopyTo(overlap, 0);

        plan.ApplyToDouble(overlap.AsSpan(0, input.Length), overlap.AsSpan(1), padLength);

        Assert.Equal(BitConverter.DoubleToInt64Bits(input[0]), BitConverter.DoubleToInt64Bits(overlap[0]));
        AssertEqualBits(expected, overlap.AsSpan(1));
        plan.ApplyToDouble(input, input, padLength);
        AssertEqualBits(expected, input);
    }

    [Fact]
    public void RejectedMixedPrecisionPlansLeaveAllDestinationsUntouched()
    {
        var plan = new SosFilter.Float32Plan(MakeSections(4));
        double[] input = MakeInput(32);
        float[] singleInput = Array.ConvertAll(input, value => (float)value);
        var single = new float[input.Length];
        var wide = new double[input.Length];
        Array.Fill(single, 21.0f);
        Array.Fill(wide, -21.0);

        Assert.Equal("output", Assert.Throws<ArgumentException>(() => plan.ApplyToSingle(input, single.AsSpan(1))).ParamName);
        Assert.Equal("output", Assert.Throws<ArgumentException>(() => plan.ApplyToDouble(input, wide.AsSpan(1))).ParamName);
        Assert.Equal("output", Assert.Throws<ArgumentException>(() => plan.ApplyToDouble(singleInput, wide.AsSpan(1))).ParamName);
        Assert.Equal("padLength", Assert.Throws<ArgumentOutOfRangeException>(() => plan.ApplyToSingle(input, single, -1)).ParamName);
        Assert.Equal("padLength", Assert.Throws<ArgumentOutOfRangeException>(() => plan.ApplyToDouble(input, wide, -1)).ParamName);
        Assert.Throws<ArgumentException>(() => plan.ApplyToSingle(input, single, input.Length));
        Assert.Throws<ArgumentException>(() => plan.ApplyToDouble(input, wide, input.Length));
        Assert.Throws<ArgumentException>(() => plan.ApplyToDouble(singleInput, wide, singleInput.Length));

        plan.ApplyToSingle([], [], -1);
        plan.ApplyToDouble(ReadOnlySpan<double>.Empty, [], -1);
        plan.ApplyToDouble(ReadOnlySpan<float>.Empty, [], -1);
        Assert.All(single, value => Assert.Equal(21.0f, value));
        Assert.All(wide, value => Assert.Equal(-21.0, value));
    }

    [Fact]
    public void SharedCompactPlanKeepsConcurrentRfWorkerStateIndependent()
    {
        SosSection[] sections = MakeSections(4);
        var plan = new SosFilter.Float32Plan(sections);
        double[][] inputs = Enumerable.Range(0, 8).Select(i => MakeInput(1_025 + 27 * i, i)).ToArray();
        float[][] expectedSingle = inputs.Select(input => SosFilter.ApplyForwardBackwardFloat32ToSingle(sections, input)).ToArray();
        double[][] expectedDouble = inputs.Select(input => SosFilter.ApplyForwardBackwardFloat32(sections, input)).ToArray();

        Parallel.For(0, 32, iteration =>
        {
            int slot = iteration % inputs.Length;
            double[] input = inputs[slot];
            var single = new float[input.Length];
            var wide = new double[input.Length];
            plan.ApplyToSingle(input, single);
            plan.ApplyToDouble(input, wide);
            AssertEqualBits(expectedSingle[slot], single);
            AssertEqualBits(expectedDouble[slot], wide);
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(270)]
    public void WarmedPlanAllocatesNothingForCallerOwnedOutputs(int padding)
    {
        var plan = new SosFilter.Float32Plan(MakeSections(4));
        double[] input = MakeInput(32_768);
        float[] singleInput = Array.ConvertAll(input, value => (float)value);
        var single = new float[input.Length];
        var wide = new double[input.Length];

        void Apply()
        {
            plan.ApplyToSingle(input, single, padding);
            plan.ApplyToDouble(input, wide, padding);
            plan.ApplyToDouble(singleInput, wide, padding);
        }

        for (int i = 0; i < 8; i++)
        {
            Apply();
        }

        long minimum = long.MaxValue;
        for (int sample = 0; sample < 3; sample++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 4; i++)
            {
                Apply();
            }

            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, minimum);
    }

    private static SosSection[] MakeSections(int count)
        => Enumerable.Range(0, count)
            .Select(i => new SosSection(0.84, 0.01 * ((i % 3) - 1), 0.04, 1.0, -0.18, 0.06))
            .ToArray();

    private static double[] MakeInput(int count, int offset = 0)
    {
        var input = new double[count];
        for (int i = 0; i < count; i++)
        {
            input[i] = Math.Sin((i + offset) * 0.174) * 0.53 + Math.Cos(i * 0.078) * 0.17;
        }

        input[0] = -0.0;
        input[^1] = 1e-46;
        return input;
    }

    private static void AssertEqualBits(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(expected[i]), BitConverter.SingleToInt32Bits(actual[i]));
        }
    }

    private static void AssertEqualBits(ReadOnlySpan<double> expected, ReadOnlySpan<double> actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(BitConverter.DoubleToInt64Bits(expected[i]), BitConverter.DoubleToInt64Bits(actual[i]));
        }
    }
}
