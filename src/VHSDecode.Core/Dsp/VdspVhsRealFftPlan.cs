using System.Numerics;
using System.Runtime.InteropServices;
using static VHSDecode.Core.Dsp.VdspFftNative;

namespace VHSDecode.Core.Dsp;

// Each RF workspace owns a setup and its split-complex scratch.
internal sealed unsafe class VdspVhsRealFftPlan : IVhsRealFftPlan
{
    private static readonly Lazy<string?> UnavailableReason = new(Probe);
    private readonly FftSetup _setup;
    private readonly nuint _log2Length;
    private readonly double[] _real;
    private readonly double[] _imaginary;

    internal static bool IsSupported => OperatingSystem.IsMacOS()
        && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    internal static bool IsAvailable() => UnavailableReason.Value is null;

    internal static void RequireAvailable()
    {
        if (UnavailableReason.Value is { } reason)
        {
            throw new PlatformNotSupportedException($"The explicit 'vdsp-fast' DSP backend is unavailable: {reason}");
        }
    }

    private static string? Probe()
    {
        if (!IsSupported)
        {
            return "Accelerate/vDSP requires native macOS ARM64.";
        }

        try
        {
            // Exercise the same 32 Ki-sample plan and all native entry points as the file decoder.
            const int length = 32 * 1024;
            using var plan = new VdspVhsRealFftPlan(length);
            var impulse = new double[length];
            var spectrum = new Complex[length / 2 + 1];
            impulse[0] = 1.0;
            plan.Forward(impulse, spectrum);
            plan.Inverse(spectrum, impulse);
            return Math.Abs(impulse[0] - 1.0) <= 1e-12 && Math.Abs(impulse[^1]) <= 1e-12
                ? null
                : "Accelerate failed the real FFT self-test.";
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException or InvalidOperationException)
        {
            return error.Message;
        }
    }

    internal VdspVhsRealFftPlan(int length)
    {
        if (!IsSupported)
        {
            throw new PlatformNotSupportedException("The vDSP FFT requires native macOS ARM64.");
        }

        if (length < 4 || !BitOperations.IsPow2(length))
        {
            throw new ArgumentOutOfRangeException(nameof(length), "vDSP requires a power of two of at least four.");
        }

        _log2Length = (nuint)BitOperations.Log2((uint)length);
        _real = new double[length / 2];
        _imaginary = new double[length / 2];
        _setup = CreateSetup(_log2Length, length);
    }

    public void Forward(ReadOnlySpan<double> input, Complex[] output)
    {
        ObjectDisposedException.ThrowIf(_setup.IsClosed, this);
        int half = _real.Length;
        ArgumentOutOfRangeException.ThrowIfNotEqual(input.Length, half * 2, nameof(input));
        ArgumentOutOfRangeException.ThrowIfLessThan(output.Length, half + 1, nameof(output));
        fixed (double* samples = input, real = _real, imaginary = _imaginary)
        {
            var split = new SplitComplex(real, imaginary);
            SplitInterleaved(samples, 2, &split, 1, (nuint)half);
            TransformReal(_setup, &split, 1, _log2Length, ForwardDirection);
        }

        // vDSP doubles the forward spectrum and packs Nyquist into the DC imaginary slot.
        output[0] = new Complex(_real[0] * 0.5, 0);
        for (int bin = 1; bin < half; bin++)
        {
            output[bin] = new Complex(_real[bin] * 0.5, _imaginary[bin] * 0.5);
        }

        output[half] = new Complex(_imaginary[0] * 0.5, 0);
    }

    public void ForwardOwned(double[] input, Complex[] output) => Forward(input, output);

    public void Inverse(ReadOnlySpan<Complex> input, double[] output)
    {
        ObjectDisposedException.ThrowIf(_setup.IsClosed, this);
        int half = _real.Length;
        ArgumentOutOfRangeException.ThrowIfLessThan(input.Length, half + 1, nameof(input));
        ArgumentOutOfRangeException.ThrowIfLessThan(output.Length, half * 2, nameof(output));
        _real[0] = input[0].Real;
        _imaginary[0] = input[half].Real;
        for (int bin = 1; bin < half; bin++)
        {
            _real[bin] = input[bin].Real;
            _imaginary[bin] = input[bin].Imaginary;
        }

        fixed (double* real = _real, imaginary = _imaginary)
        {
            var split = new SplitComplex(real, imaginary);
            TransformReal(_setup, &split, 1, _log2Length, InverseDirection);
        }

        // The spectrum is already unscaled. Normalize the inverse by 1/N.
        double scale = 1.0 / (half * 2);
        for (int index = 0; index < half; index++)
        {
            output[index * 2] = _real[index] * scale;
            output[index * 2 + 1] = _imaginary[index] * scale;
        }
    }

    public void Dispose() => _setup.Dispose();
}
