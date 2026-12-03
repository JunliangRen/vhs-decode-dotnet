using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class SosFilterPlanTests
{
    [Theory]
    [InlineData(0, null)]
    [InlineData(1, 0)]
    [InlineData(2, 5)]
    [InlineData(4, null)]
    [InlineData(6, 0)]
    [InlineData(11, null)]
    [InlineData(22, null)]
    [InlineData(33, 7)]
    public void PlannedDestinationMatchesPerCallFloat32Bits(int sectionCount, int? padLength)
    {
        SosSection[] sections = MakeSections(sectionCount);
        var plan = new SosFilter.Float32Plan(sections);
        float[] input = MakeInput(513);
        float[] expected = SosFilter.ApplyForwardBackwardFloat32(sections, input, padLength);
        float[] destination = new float[input.Length];
        float[] scratch = new float[plan.RequiredScratchLength(input.Length, padLength) + 11];
        Array.Fill(scratch, float.NaN);

        plan.Apply(input, destination, scratch, padLength);

        AssertSameBits(expected, destination);
        Assert.All(scratch[^11..], sample => Assert.True(float.IsNaN(sample)));
        if (!padLength.HasValue)
        {
            AssertSameBits(expected, plan.Apply(input));
        }
    }

    [Fact]
    public void ConstructionCapturesMutableSectionsAndKeepsTheLegacyFloat32Coefficients()
    {
        // The tiny nonzero double coefficients round to zero as float, but still affect padding.
        SosSection[] original =
        [
            new(0.75, -0.125, double.Epsilon, 2.0, -0.125, 0.0),
            new(0.5, 0.125, 0.0, 1.0, -0.25, double.Epsilon),
        ];
        var plan = new SosFilter.Float32Plan(original);
        float[] input = MakeInput(513);
        float[] expected = SosFilter.ApplyForwardBackwardFloat32(original, input);
        int pad = SosFilter.DefaultPadLength(original);

        original[0] = new SosSection(0.25, 0, 0, 1, 0, 0);
        original[1] = new SosSection(0.25, 0, 0, 1, 0, 0);
        Assert.NotEqual(pad, SosFilter.DefaultPadLength(original));
        Assert.Equal(pad, plan.PadLength);
        AssertSameBits(expected, plan.Apply(input));
        Assert.NotEqual(BitConverter.SingleToInt32Bits(expected[0]),
            BitConverter.SingleToInt32Bits(SosFilter.ApplyForwardBackwardFloat32(original, input)[0]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public void BorrowedScratchAllowsOverlappingInputAndOutput(int padLength)
    {
        SosSection[] sections = MakeSections(4);
        var plan = new SosFilter.Float32Plan(sections);
        float[] input = MakeInput(513);
        float[] expected = SosFilter.ApplyForwardBackwardFloat32(sections, input, padLength);
        float[] shared = new float[input.Length + 1];
        input.CopyTo(shared, 0);
        float[] scratch = new float[plan.RequiredScratchLength(input.Length, padLength)];

        plan.Apply(shared.AsSpan(0, input.Length), shared.AsSpan(1), scratch, padLength);

        Assert.Equal(BitConverter.SingleToInt32Bits(input[0]), BitConverter.SingleToInt32Bits(shared[0]));
        AssertSameBits(expected, shared.AsSpan(1));
    }

    [Fact]
    public void RejectedBuffersDoNotMutateInputOrDestination()
    {
        var plan = new SosFilter.Float32Plan(MakeSections(4));
        float[] input = MakeInput(128);
        float[] destination = new float[input.Length];
        Array.Fill(destination, 99f);

        int scratchLength = plan.RequiredScratchLength(input.Length);
        Assert.Equal("output", Assert.Throws<ArgumentException>(
            () => plan.Apply(input, destination.AsSpan(1), new float[scratchLength])).ParamName);
        Assert.Equal("scratch", Assert.Throws<ArgumentException>(
            () => plan.Apply(input, destination, new float[scratchLength - 1])).ParamName);
        Assert.Equal("padLength", Assert.Throws<ArgumentOutOfRangeException>(
            () => plan.Apply(input, destination, [], -1)).ParamName);

        float[] aliased = new float[scratchLength + input.Length];
        input.CopyTo(aliased, 0);
        Assert.Equal("scratch", Assert.Throws<ArgumentException>(
            () => plan.Apply(aliased.AsSpan(0, input.Length), destination, aliased)).ParamName);
        Assert.Equal("scratch", Assert.Throws<ArgumentException>(
            () => plan.Apply(input, aliased.AsSpan(input.Length, input.Length), aliased)).ParamName);
        AssertSameBits(input, aliased.AsSpan(0, input.Length));
        Assert.All(destination, sample => Assert.Equal(99f, sample));

        int shortInputLength = plan.PadLength;
        float[] shortOutput = new float[shortInputLength];
        Assert.Throws<ArgumentException>(() => plan.Apply(input.AsSpan(0, shortInputLength), shortOutput,
            new float[plan.RequiredScratchLength(shortInputLength)]));
        Assert.All(shortOutput, sample => Assert.Equal(0f, sample));
        Assert.Throws<ArgumentException>(() => plan.Apply(input.AsSpan(0, shortInputLength)));
        Assert.Empty(plan.Apply([]));
        plan.Apply([], [], []);
    }

    [Fact]
    public void SharedPlanDoesNotRetainScaledStateOrScratchBetweenCalls()
    {
        SosSection[] sections = MakeSections(11);
        var plan = new SosFilter.Float32Plan(sections);
        float[][] inputs = Enumerable.Range(0, 12).Select(i => MakeInput(513 + (i * 185), i)).ToArray();
        float[][] expected = inputs.Select(input => SosFilter.ApplyForwardBackwardFloat32(sections, input)).ToArray();

        Parallel.For(0, 48, iteration =>
        {
            int slot = iteration % inputs.Length;
            float[] input = inputs[slot];
            var output = new float[input.Length];
            var scratch = new float[plan.RequiredScratchLength(input.Length)];
            Array.Fill(scratch, -83.0f);

            plan.Apply(input, output, scratch);
            AssertSameBits(expected[slot], output);
            Array.Fill(scratch, 12.0f);
            AssertSameBits(expected[slot], plan.Apply(input));
        });
    }

    private static SosSection[] MakeSections(int count)
        => Enumerable.Range(0, count)
            .Select(i => new SosSection(0.86, 0.02 * ((i % 3) - 1), 0.03, 1.0, -0.16, 0.065))
            .ToArray();

    private static float[] MakeInput(int length, int offset = 0)
    {
        float[] input = Enumerable.Range(0, length)
            .Select(i => (float)(Math.Sin((i + offset) * 0.219) + 0.33 * Math.Cos((i - offset) * 0.071)))
            .ToArray();
        input[0] = -0.0f;
        input[^1] = float.Epsilon;
        return input;
    }

    private static void AssertSameBits(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(expected[i]), BitConverter.SingleToInt32Bits(actual[i]));
        }
    }
}
