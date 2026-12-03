using System.Runtime.InteropServices;
using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class PocketFftReal32WorkspaceTests
{
    private static readonly Complex32 WorkspaceSentinel = new(-57.25f, 23.75f);
    private const float OutputSentinel = -193.5f;

    [Theory(DisplayName = "Concurrent real FFT calls with separate workspaces preserve allocating bits")]
    [InlineData(462)]
    [InlineData(36_960)]
    public void SeparateWorkspacesPreserveAllocatingBits(int length)
    {
        const int lanes = 4;
        int halfLength = length / 2;
        float[][] inputs = Enumerable.Range(0, lanes)
            .Select(lane => CreateSignal(length, lane))
            .ToArray();
        var spectra = new Complex32[lanes][];
        var output = new float[lanes][];

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = lanes,
            CancellationToken = TestContext.Current.CancellationToken
        };
        Parallel.For(0, lanes, options, lane =>
        {
            var complexInput = FilledWorkspace(halfLength);
            var scratch = FilledWorkspace(halfLength);
            var spectrum = FilledWorkspace(halfLength + 1);
            float[] samples = new float[length];
            Array.Fill(samples, OutputSentinel);

            PocketFftReal32.ForwardAnyLength(
                inputs[lane], complexInput, scratch, spectrum, workerThreads: 2);
            PocketFftReal32.InverseAnyLength(
                spectrum, length, complexInput, scratch, samples, workerThreads: 2);

            // Both returned buffers must remain valid when the same scratch
            // services another transform for the cached plan.
            var otherSpectrum = new Complex32[halfLength + 1];
            PocketFftReal32.ForwardAnyLength(
                inputs[(lane + 1) % lanes], complexInput, scratch, otherSpectrum, workerThreads: 2);
            spectra[lane] = spectrum;
            output[lane] = samples;
        });

        for (int lane = 0; lane < lanes; lane++)
        {
            float[] original = CreateSignal(length, lane);
            Complex32[] expectedSpectrum = PocketFftReal32.ForwardAnyLength(original, workerThreads: 1);
            float[] expectedOutput = PocketFftReal32.InverseAnyLength(expectedSpectrum, length, workerThreads: 1);
            Assert.Equal(
                MemoryMarshal.Cast<Complex32, uint>(expectedSpectrum).ToArray(),
                MemoryMarshal.Cast<Complex32, uint>(spectra[lane]).ToArray());
            Assert.Equal(
                MemoryMarshal.Cast<float, uint>(expectedOutput).ToArray(),
                MemoryMarshal.Cast<float, uint>(output[lane]).ToArray());
            Assert.Equal(
                MemoryMarshal.Cast<float, uint>(original).ToArray(),
                MemoryMarshal.Cast<float, uint>(inputs[lane]).ToArray());
        }
    }

    [Theory(DisplayName = "Invalid real FFT buffer lengths fail before mutating caller buffers")]
    [InlineData(false, "complexInput")]
    [InlineData(false, "transformScratch")]
    [InlineData(false, "output")]
    [InlineData(true, "input")]
    [InlineData(true, "complexInput")]
    [InlineData(true, "transformScratch")]
    [InlineData(true, "output")]
    public void InvalidWorkspaceLengthPreservesBuffers(bool inverse, string parameter)
    {
        const int length = 462;
        int halfLength = length / 2;
        float[] timeInput = CreateSignal(length, lane: 0);
        Complex32[] spectrum = FilledWorkspace(halfLength + 1 - (parameter == "input" ? 1 : 0));
        Complex32[] complexInput = FilledWorkspace(halfLength - (parameter == "complexInput" ? 1 : 0));
        Complex32[] scratch = FilledWorkspace(halfLength - (parameter == "transformScratch" ? 1 : 0));

        if (inverse)
        {
            float[] output = new float[length - (parameter == "output" ? 1 : 0)];
            Array.Fill(output, OutputSentinel);
            Assert.Throws<ArgumentException>(parameter,
                () => PocketFftReal32.InverseAnyLength(spectrum, length, complexInput, scratch, output));
            Assert.All(output, sample => Assert.Equal(OutputSentinel, sample));
        }
        else
        {
            Complex32[] output = FilledWorkspace(halfLength + 1 - (parameter == "output" ? 1 : 0));
            Assert.Throws<ArgumentException>(parameter,
                () => PocketFftReal32.ForwardAnyLength(timeInput, complexInput, scratch, output));
            Assert.All(output, sample => Assert.Equal(WorkspaceSentinel, sample));
        }

        Assert.All(spectrum, sample => Assert.Equal(WorkspaceSentinel, sample));
        Assert.All(complexInput, sample => Assert.Equal(WorkspaceSentinel, sample));
        Assert.All(scratch, sample => Assert.Equal(WorkspaceSentinel, sample));
    }

    private static Complex32[] FilledWorkspace(int length)
    {
        var workspace = new Complex32[length];
        Array.Fill(workspace, WorkspaceSentinel);
        return workspace;
    }

    private static float[] CreateSignal(int length, int lane)
    {
        var input = new float[length];
        for (int i = 0; i < input.Length; i++)
        {
            input[i] = ((i * (7 + lane) % 313) - 156) / 32.0f;
        }

        input[lane] = -0.0f;
        input[^1] = -float.Epsilon;
        return input;
    }
}
