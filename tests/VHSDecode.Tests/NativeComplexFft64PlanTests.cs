using System.Numerics;
using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class NativeComplexFft64PlanTests
{
    [Theory]
    [InlineData("vdsp")]
    [InlineData("armpl")]
    public void FullSpectrumUsesUnscaledForwardAndNormalizedInverse(string backend)
    {
        const int length = 8;
        using IComplexFft64Plan plan = CreateRequiredPlan(backend, length);
        Assert.Equal(length, plan.Length);
        Complex amplitude = new(1.25, -0.75);
        var impulse = new Complex[length];
        impulse[1] = amplitude;
        Complex sentinel = new(31, -17);
        Complex[] spectrum = Enumerable.Repeat(sentinel, length + 2).ToArray();

        plan.Forward(impulse, spectrum);
        for (int k = 0; k < length; k++)
        {
            Complex expected = amplitude * Complex.FromPolarCoordinates(1, -Math.Tau * k / length);
            Assert.InRange(Complex.Abs(spectrum[k] - expected), 0, 4e-14);
        }

        Assert.Equal(amplitude, impulse[1]);
        Assert.All(impulse.Where((_, index) => index != 1), value => Assert.Equal(Complex.Zero, value));
        Assert.Equal(new[] { sentinel, sentinel }, spectrum[length..]);
        Complex[] unmodifiedSpectrum = (Complex[])spectrum.Clone();
        Complex[] restored = Enumerable.Repeat(sentinel, length + 1).ToArray();
        plan.Inverse(spectrum.AsSpan(0, length), restored);
        AssertSameWithinTolerance(impulse, restored.AsSpan(0, length));
        Assert.Equal(unmodifiedSpectrum, spectrum);
        Assert.Equal(sentinel, restored[length]);
    }

    [Theory]
    [InlineData("vdsp", 512)]
    [InlineData("armpl", 512)]
    [InlineData("vdsp", 32_768)]
    [InlineData("armpl", 32_768)]
    public void InPlaceComplexTransformMatchesTheManagedReference(string backend, int length)
    {
        using IComplexFft64Plan plan = CreateRequiredPlan(backend, length);
        Complex[] input = CreateSignal(length);
        Complex[] expected = PocketFftComplex.Forward(input);
        Complex[] inPlace = [.. input, new Complex(31, -17)];
        plan.Forward(inPlace.AsSpan(0, length), inPlace);
        AssertSameWithinTolerance(expected, inPlace.AsSpan(0, length));
        Assert.Equal(new Complex(31, -17), inPlace[length]);

        plan.Inverse(inPlace.AsSpan(0, length), inPlace);
        AssertSameWithinTolerance(input, inPlace.AsSpan(0, length));
        Assert.Equal(new Complex(31, -17), inPlace[length]);
    }

    [Theory]
    [InlineData("vdsp")]
    [InlineData("armpl")]
    public void ValidatesBufferLengthsAliasesAndDisposal(string backend)
    {
        const int length = 8;
        using IComplexFft64Plan plan = CreateRequiredPlan(backend, length);
        Complex[] input = CreateSignal(length + 1);
        Complex[] unchanged = (Complex[])input.Clone();
        var output = new Complex[length];

        Assert.Throws<ArgumentOutOfRangeException>(() => plan.Forward(input, output));
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.Inverse(input.AsSpan(0, length), output.AsSpan(1)));
        Assert.Throws<ArgumentException>(() => plan.Forward(input.AsSpan(0, length), input.AsSpan(1)));
        Assert.Throws<ArgumentException>(() => plan.Inverse(input.AsSpan(1), input.AsSpan(0, length)));
        Assert.Equal(unchanged, input);

        plan.Dispose();
        plan.Dispose();
        Assert.Throws<ObjectDisposedException>(() => plan.Forward(input.AsSpan(0, length), output));
        Assert.Throws<ObjectDisposedException>(() => plan.Inverse(input.AsSpan(0, length), output));
    }

    [Theory]
    [InlineData("vdsp")]
    [InlineData("armpl")]
    public void IndependentWorkersCanPlanAndExecuteAtTheSameTime(string backend)
    {
        using IComplexFft64Plan setup = CreateRequiredPlan(backend, 8);
        int[] lengths = [32, 64, 128, 256];
        var outputs = new Complex[lengths.Length][];
        Parallel.For(0, lengths.Length, worker =>
        {
            int length = lengths[worker];
            using IComplexFft64Plan plan = CreatePlan(backend, length);
            Complex[] input = CreateSignal(length);
            plan.Forward(input, input);
            plan.Inverse(input, input);
            outputs[worker] = input;
        });

        for (int worker = 0; worker < lengths.Length; worker++)
        {
            AssertSameWithinTolerance(CreateSignal(lengths[worker]), outputs[worker]);
        }
    }

    [Fact]
    public void NativeComplexAvailabilityMatchesPlatformRules()
    {
        if (!VdspVhsRealFftPlan.IsSupported)
        {
            Assert.False(VdspComplexFft64Plan.IsAvailable());
            Assert.Contains("'vdsp-fast' complex FFT", Assert.Throws<PlatformNotSupportedException>(
                VdspComplexFft64Plan.RequireAvailable).Message);
        }

        if (!ArmPlFftRuntime.IsSupported)
        {
            Assert.False(ArmPlComplexFft64Plan.IsAvailable());
            Assert.Contains("'armpl-fast' complex FFT", Assert.Throws<PlatformNotSupportedException>(
                ArmPlComplexFft64Plan.RequireAvailable).Message);
        }
    }

    private static IComplexFft64Plan CreateRequiredPlan(string backend, int length)
    {
        if (backend == "vdsp")
        {
            if (Environment.GetEnvironmentVariable("VHSDECODE_REQUIRE_VDSP") == "1")
            {
                VdspComplexFft64Plan.RequireAvailable();
            }

            TestCapability.Require(VdspComplexFft64Plan.IsAvailable(), false, "vDSP complex FFT is unavailable.");
        }
        else
        {
            if (Environment.GetEnvironmentVariable("VHSDECODE_REQUIRE_ARMPL") == "1")
            {
                ArmPlComplexFft64Plan.RequireAvailable();
            }

            TestCapability.Require(ArmPlComplexFft64Plan.IsAvailable(), false, "ArmPL complex FFT is unavailable.");
        }

        return CreatePlan(backend, length);
    }

    private static IComplexFft64Plan CreatePlan(string backend, int length)
        => backend == "vdsp" ? new VdspComplexFft64Plan(length) : new ArmPlComplexFft64Plan(length);

    private static Complex[] CreateSignal(int length)
    {
        var signal = new Complex[length];
        for (int i = 0; i < length; i++)
        {
            signal[i] = new Complex(
                Math.Sin(0.087 * i) + 0.125 * (i % 7 - 3),
                0.75 * Math.Cos(0.371 * i) - 0.0625 * (i % 11 - 5));
        }

        return signal;
    }

    private static void AssertSameWithinTolerance(ReadOnlySpan<Complex> expected, ReadOnlySpan<Complex> actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            double error = Complex.Abs(actual[i] - expected[i]);
            double bound = 2.5e-11 * Math.Max(1, Complex.Abs(expected[i]));
            Assert.True(error <= bound, $"Complex bin or sample {i}: error {error:R} exceeds {bound:R}.");
        }
    }
}
