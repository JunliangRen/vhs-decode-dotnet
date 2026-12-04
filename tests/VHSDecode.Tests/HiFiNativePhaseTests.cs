using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.HiFi;
using Xunit;

namespace VHSDecode.Tests;

public sealed class HiFiNativePhaseTests
{
    [Theory]
    [InlineData(DspBackend.VdspFast)]
    [InlineData(DspBackend.ArmPlFast)]
    public void AutomaticHiFiUsesThePlatformKernelForVhsAnd8mm(DspBackend backend)
    {
        foreach (string[] format in new[] { Array.Empty<string>(), new[] { "--8mm" } })
        {
            ParsedCommand command = Parse(format);
            using var diagnostics = new StringWriter();
            int probes = 0;
            HiFiDecodeOptions result = HiFiDecodeRunner.ResolveDspBackend(
                command, HiFiDecodeOptions.FromCommand(command), diagnostics, backend, candidate =>
                {
                    Assert.Equal(backend, candidate);
                    probes++;
                    return new(CalculatePhase, null);
                });
            Assert.Equal(1, probes);
            Assert.Equal(backend, result.DspBackend);
            Assert.Contains("HiFi DSP backend: " + DspBackendParser.ToCommandLineValue(backend),
                diagnostics.ToString());
        }
    }

    [Theory]
    [InlineData(DspBackend.VdspFast)]
    [InlineData(DspBackend.ArmPlFast)]
    public void HiFiOnlyFallsBackToExactWhenSelectionIsAutomatic(DspBackend backend)
    {
        string name = DspBackendParser.ToCommandLineValue(backend);
        var automatic = Parse();
        var explicitlyExact = Parse("--dsp-backend", "exact");
        var explicitlyNative = Parse("--dsp-backend", name);
        static HiFiNativePhaseProbe Unavailable(DspBackend _) => new(null, "phase library missing");
        Assert.Equal(DspBackend.Exact, HiFiDecodeRunner.ResolveDspBackend(
            automatic, HiFiDecodeOptions.FromCommand(automatic), TextWriter.Null, backend, Unavailable).DspBackend);
        Assert.Equal(DspBackend.Exact, HiFiDecodeRunner.ResolveDspBackend(
            explicitlyExact, HiFiDecodeOptions.FromCommand(explicitlyExact), TextWriter.Null, backend, UnexpectedProbe)
            .DspBackend);
        var error = Assert.Throws<PlatformNotSupportedException>(() => HiFiDecodeRunner.ResolveDspBackend(
            explicitlyNative, HiFiDecodeOptions.FromCommand(explicitlyNative), TextWriter.Null, backend, Unavailable));
        Assert.Contains(name, error.Message);
        Assert.Contains("phase library missing", error.Message);
    }

    [Theory]
    [InlineData(DspBackend.VdspFast)]
    [InlineData(DspBackend.ArmPlFast)]
    public void NonQuadratureAndBetamaxHiFiKeepExact(DspBackend backend)
    {
        string name = DspBackendParser.ToCommandLineValue(backend);
        foreach (string[] route in new[] { new[] { "--demod", "hilbert" }, new[] { "--ntsc", "--betamax" } })
        {
            ParsedCommand automatic = Parse(route);
            Assert.Equal(DspBackend.Exact, HiFiDecodeRunner.ResolveDspBackend(
                automatic, HiFiDecodeOptions.FromCommand(automatic), TextWriter.Null, backend, UnexpectedProbe)
                .DspBackend);
        }

        ParsedCommand hilbert = Parse("--demod", "hilbert", "--dsp-backend", name);
        var error = Assert.Throws<NotSupportedException>(() => HiFiDecodeRunner.ResolveDspBackend(
            hilbert, HiFiDecodeOptions.FromCommand(hilbert), TextWriter.Null, backend, UnexpectedProbe));
        Assert.Contains("requires quadrature demodulation", error.Message);

        ParsedCommand betamax = Parse("--ntsc", "--betamax", "--dsp-backend", name);
        Assert.Throws<ArgumentException>(() => HiFiDecodeOptions.FromCommand(betamax));
    }

    [Fact]
    public void NativeHiFiBuildsOneGuardedPhaseTableAndReusesIt()
    {
        float[] input = CreateRf(1800);
        input[512] = -0.0f;
        input[513] = float.NegativeInfinity;
        input[1025] = float.NaN;
        float[] expected = new float[input.Length];
        var exact = new HiFiQuadratureDiscriminator(192_000, 11_731, 2_500, 511);
        exact.Demodulate(input, expected);

        int phaseValues = 0;
        var native = new HiFiQuadratureDiscriminator(192_000, 11_731, 2_500, 511, Calculate);
        float[] actual = new float[input.Length];
        native.Demodulate(input, actual);
        Assert.Equal(2 * native.InPhaseOscillator.Length, phaseValues);
        AssertSameSamples(expected, actual);

        native.Demodulate(input, actual);
        Assert.Equal(2 * native.InPhaseOscillator.Length, phaseValues);
        AssertSameSamples(expected, actual);

        void Calculate(ReadOnlySpan<Complex> current, ReadOnlySpan<Complex> previous, Span<double> result)
        {
            Assert.InRange(current.Length, 1, 512);
            phaseValues += current.Length;
            CalculatePhase(current, previous, result);
        }
    }

    [Fact]
    public void NativeHiFiBatchesLongOscillatorsAndKeepsSpecialAndTailSamples()
    {
        float[] input = CreateRf(1031);
        input[1] = -0.0f;
        input[511] = float.PositiveInfinity;
        input[512] = float.NaN;
        input[513] = 0.0f;
        input[1028] = float.NegativeInfinity;
        float[] expected = new float[input.Length];
        float[] actual = new float[input.Length];
        expected[^1] = actual[^1] = 19.25f;
        var exact = new HiFiQuadratureDiscriminator(192_000, 11_731, 2_500, 8191);
        exact.Demodulate(input, expected);

        var batches = new List<int>();
        var native = new HiFiQuadratureDiscriminator(192_000, 11_731, 2_500, 8191, Calculate);
        native.Demodulate(input, actual);
        Assert.Equal(new[] { 512, 512, 6 }, batches);
        AssertSameSamples(expected, actual);

        void Calculate(ReadOnlySpan<Complex> current, ReadOnlySpan<Complex> previous, Span<double> result)
        {
            batches.Add(current.Length);
            CalculatePhase(current, previous, result);
        }
    }

    [Fact]
    public unsafe void ArmPlNativeProbeRejectsAKernelThatDidNotWriteItsProducts()
    {
        nint noOp = (nint)(delegate* unmanaged[Cdecl]<
            int, int, int, int, int, int, Complex*, Complex*, int, Complex*, int, Complex*, Complex*, int, void>)&NoOp;
        var error = Assert.Throws<InvalidOperationException>(() => HiFiNativePhase.CreateArmPlPhase(noOp));
        Assert.Contains("did not produce the expected IQ products", error.Message);
    }

    [Fact]
    public unsafe void ArmPlPhaseUsesTheDiagonalCblasAbiAndRepairsZeroAndNonfinitePairs()
    {
        nint address = (nint)(delegate* unmanaged[Cdecl]<
            int, int, int, int, int, int, Complex*, Complex*, int, Complex*, int, Complex*, Complex*, int, void>)&DiagonalCblas;
        HiFiPhaseKernel kernel = HiFiNativePhase.CreateArmPlPhase(address);
        ReadOnlySpan<Complex> current = [new(2, 1), new(-0.0, 0.0), new(0, -0.0), new(double.NaN, 0)];
        ReadOnlySpan<Complex> previous = [new(-3, 1), new(1, 0), new(-1, -0.0), new(1, 2)];
        Span<double> expected = stackalloc double[current.Length];
        Span<double> actual = stackalloc double[current.Length];
        CalculatePhase(current, previous, expected);
        kernel(current, previous, actual);
        for (int i = 0; i < current.Length; i++)
        {
            Assert.Equal(BitConverter.DoubleToInt64Bits(expected[i]), BitConverter.DoubleToInt64Bits(actual[i]));
        }
    }

    [Fact]
    public unsafe void VForceRawProbeRejectsNaNsBeforeManagedRepair()
    {
        nint address = (nint)(delegate* unmanaged[Cdecl]<double*, double*, double*, int*, void>)&ReturnNanAngles;
        var error = Assert.Throws<InvalidOperationException>(() => HiFiNativePhase.CreateVForcePhase(address));
        Assert.Contains("vvatan2", error.Message, StringComparison.Ordinal);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void ReturnNanAngles(double* output, double* imaginary, double* real, int* count)
    {
        new Span<double>(output, *count).Fill(double.NaN);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void NoOp(
        int order, int transpose, int rows, int columns, int below, int above,
        Complex* alpha, Complex* matrix, int matrixStride, Complex* input, int inputStride,
        Complex* beta, Complex* output, int outputStride)
    {
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void DiagonalCblas(
        int order, int transpose, int rows, int columns, int below, int above,
        Complex* alpha, Complex* matrix, int matrixStride, Complex* input, int inputStride,
        Complex* beta, Complex* output, int outputStride)
    {
        if (order != 102 || transpose != 111 || rows != columns || below != 0 || above != 0
            || matrixStride != 1 || inputStride != 1 || outputStride != 1
            || *alpha != Complex.One || *beta != Complex.Zero)
        {
            return;
        }

        for (int i = 0; i < rows; i++)
        {
            // A BLAS implementation can eliminate zero products. This emulates
            // that behavior to exercise the original phase's axis and NaN rules.
            output[i] = input[i] == Complex.Zero || !double.IsFinite(input[i].Real)
                ? Complex.Zero : matrix[i] * input[i];
        }
    }

    [Theory]
    [InlineData(DspBackend.VdspFast, "VHSDECODE_REQUIRE_VDSP", 511, 2)]
    [InlineData(DspBackend.VdspFast, "VHSDECODE_REQUIRE_VDSP", 8191, 3)]
    [InlineData(DspBackend.ArmPlFast, "VHSDECODE_REQUIRE_ARMPL", 511, 2)]
    [InlineData(DspBackend.ArmPlFast, "VHSDECODE_REQUIRE_ARMPL", 8191, 3)]
    public void InstalledVendorKernelIsUsedByTheQuadratureDiscriminator(
        DspBackend backend, string requireVariable, int oscillatorLength, int expectedCalls)
    {
        HiFiPhaseKernel installed = RequireInstalledBackend(backend, requireVariable);

        int calls = 0;
        var exact = new HiFiQuadratureDiscriminator(192_000, 11_731, 2_500, oscillatorLength);
        var native = new HiFiQuadratureDiscriminator(192_000, 11_731, 2_500, oscillatorLength, VerifyVendor);
        float[] input = CreateRf(1031);
        input[1] = -0.0f;
        input[511] = float.NegativeInfinity;
        input[512] = float.NaN;
        input[513] = 0.0f;
        float[] expected = new float[input.Length];
        float[] actual = new float[input.Length];
        exact.Demodulate(input, expected);
        native.Demodulate(input, actual);
        Assert.Equal(expectedCalls, calls);
        for (int i = 0; i < actual.Length; i++)
        {
            if (expected[i] == 0.0f || !float.IsFinite(expected[i]))
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(expected[i]), BitConverter.SingleToInt32Bits(actual[i]));
            }
            else
            {
                Assert.InRange(Math.Abs(actual[i] - expected[i]), 0f, 1e-5f);
            }
        }

        void VerifyVendor(ReadOnlySpan<Complex> current, ReadOnlySpan<Complex> previous, Span<double> result)
        {
            calls++;
            installed(current, previous, result);
            for (int i = 0; i < result.Length; i++)
            {
                Complex product = HiFiNativePhase.Product(current[i], previous[i]);
                double phase = Math.Atan2(product.Imaginary, product.Real);
                if (double.IsNaN(phase))
                {
                    Assert.True(double.IsNaN(result[i]));
                }
                else
                {
                    Assert.InRange(Math.Abs(result[i] - phase), 0.0, 1e-12);
                }
            }
        }
    }

    [Theory]
    [InlineData(DspBackend.VdspFast, "VHSDECODE_REQUIRE_VDSP", false)]
    [InlineData(DspBackend.VdspFast, "VHSDECODE_REQUIRE_VDSP", true)]
    [InlineData(DspBackend.ArmPlFast, "VHSDECODE_REQUIRE_ARMPL", false)]
    [InlineData(DspBackend.ArmPlFast, "VHSDECODE_REQUIRE_ARMPL", true)]
    public void NativeHiFiCliMatchesExactAndReportsItsBackend(
        DspBackend backend, string requireVariable, bool video8)
    {
        _ = RequireInstalledBackend(backend, requireVariable);
        string directory = Directory.CreateTempSubdirectory("vhs-native-hifi-").FullName;
        try
        {
            string input = Path.Combine(directory, "capture.s16");
            if (video8)
            {
                HiFiRunnerTests.WriteNtsc8mmHiFiRf(input);
            }
            else
            {
                HiFiRunnerTests.WritePalVhsHiFiRf(input);
            }

            string backendName = DspBackendParser.ToCommandLineValue(backend);
            byte[] reference = Decode("exact", Path.Combine(directory, "exact.wav"));
            byte[] forced = Decode(backendName, Path.Combine(directory, "native.wav"));
            byte[] automatic = Decode(null, Path.Combine(directory, "auto.wav"));
            Assert.Equal(forced, automatic);

            const int expectedAudioFrames = 22_796;
            Assert.Equal(44 + expectedAudioFrames * 6, reference.Length);
            Assert.Equal(reference.AsSpan(0, 44).ToArray(), forced.AsSpan(0, 44).ToArray());
            Assert.Equal(48_000, BinaryPrimitives.ReadInt32LittleEndian(forced.AsSpan(24)));
            Assert.Equal(24, BinaryPrimitives.ReadInt16LittleEndian(forced.AsSpan(34)));
            int[] exactPcm = HiFiRunnerTests.ReadPcm24(reference);
            int[] nativePcm = HiFiRunnerTests.ReadPcm24(forced);
            Assert.Contains(nativePcm, value => Math.Abs(value) > 100);
            Assert.Equal(expectedAudioFrames * 2, nativePcm.Length);
            double squaredDelta = 0;
            int maximumDelta = 0;
            for (int i = 0; i < nativePcm.Length; i++)
            {
                int delta = nativePcm[i] - exactPcm[i];
                maximumDelta = Math.Max(maximumDelta, Math.Abs(delta));
                squaredDelta += (double)delta * delta;
            }

            Assert.InRange(maximumDelta, 0, 32);
            Assert.InRange(Math.Sqrt(squaredDelta / nativePcm.Length), 0.0, 3.0);

            byte[] Decode(string? requestedBackend, string path)
            {
                string[] format = video8 ? ["--ntsc", "--8mm"] : ["--pal"];
                string[] device = requestedBackend is null ? [] : ["--dsp-backend", requestedBackend];
                ParsedCommand command = new CommandLineParser().Parse(CliSpecs.HiFi,
                    [
                        .. format, .. device, "--frequency", "6", "--threads", "1",
                        "--raw_format", "s16le", "--audio_mode", "s", "--audio_rate", "48000",
                        "--resampler_quality", "low", "--doc", "off", "--head_switching_interpolation", "off",
                        "--expander", "off", "--deemphasis", "off", "--NR_spectral_amount", "0",
                        input, path
                    ]);
                using var output = new StringWriter();
                using var errors = new StringWriter();
                int result = new DecodeRunner().Run(command, output, errors, TestContext.Current.CancellationToken);
                Assert.Equal(0, result);
                Assert.Empty(errors.ToString());
                string message = "HiFi DSP backend: " + backendName;
                if (requestedBackend == "exact")
                {
                    Assert.DoesNotContain(message, output.ToString());
                }
                else
                {
                    Assert.Contains(message, output.ToString());
                }

                return File.ReadAllBytes(path);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static HiFiPhaseKernel RequireInstalledBackend(DspBackend backend, string requireVariable)
    {
        Assert.SkipUnless(backend == HiFiNativePhase.PlatformBackend, "This backend requires its native ARM64 host.");
        HiFiNativePhaseProbe probe = HiFiNativePhase.Probe(backend);
        TestCapability.Require(probe.Kernel is not null,
            Environment.GetEnvironmentVariable(requireVariable) == "1",
            probe.Error ?? "The native HiFi phase kernel is unavailable.");
        return HiFiNativePhase.Require(backend, probe);
    }

    private static ParsedCommand Parse(params string[] options)
        => new CommandLineParser().Parse(CliSpecs.HiFi, [.. options, "input.s16", "output.wav"]);

    private static HiFiNativePhaseProbe UnexpectedProbe(DspBackend _)
        => throw new InvalidOperationException("This command should preserve the selected Exact backend.");

    private static void CalculatePhase(
        ReadOnlySpan<Complex> current, ReadOnlySpan<Complex> previous, Span<double> result)
    {
        for (int i = 0; i < current.Length; i++)
        {
            Complex product = HiFiNativePhase.Product(current[i], previous[i]);
            result[i] = Math.Atan2(product.Imaginary, product.Real);
        }
    }

    private static float[] CreateRf(int length)
        => Enumerable.Range(0, length).Select(i => (float)(Math.Sin(i * 0.217 + 0.1) + 0.12)).ToArray();

    private static void AssertSameSamples(float[] expected, float[] actual)
        => Assert.Equal(expected.Select(BitConverter.SingleToInt32Bits),
            actual.Select(BitConverter.SingleToInt32Bits));
}
