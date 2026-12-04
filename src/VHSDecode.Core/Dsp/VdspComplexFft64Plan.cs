using System.Numerics;
using static VHSDecode.Core.Dsp.VdspFftNative;

namespace VHSDecode.Core.Dsp;

internal sealed unsafe class VdspComplexFft64Plan : IComplexFft64Plan
{
    private static readonly Lazy<string?> UnavailableReason = new(Probe);
    private readonly FftSetup _setup;
    private readonly nuint _log2Length;
    private readonly double[] _real;
    private readonly double[] _imaginary;

    public int Length { get; }

    internal static bool IsAvailable() => UnavailableReason.Value is null;

    internal static void RequireAvailable()
    {
        if (UnavailableReason.Value is { } reason)
        {
            throw new PlatformNotSupportedException($"The explicit 'vdsp-fast' complex FFT is unavailable: {reason}");
        }
    }

    internal VdspComplexFft64Plan(int length)
    {
        if (!VdspVhsRealFftPlan.IsSupported)
        {
            throw new PlatformNotSupportedException("The vDSP complex FFT requires native macOS ARM64.");
        }

        if (length < 4 || !BitOperations.IsPow2(length))
        {
            throw new ArgumentOutOfRangeException(nameof(length), "vDSP requires a power of two of at least four.");
        }

        Length = length;
        _log2Length = (nuint)BitOperations.Log2((uint)length);
        _real = new double[length];
        _imaginary = new double[length];
        _setup = CreateSetup(_log2Length, length);
    }

    public void Forward(ReadOnlySpan<Complex> input, Span<Complex> output)
        => Transform(input, output, ForwardDirection);

    public void Inverse(ReadOnlySpan<Complex> input, Span<Complex> output)
        => Transform(input, output, InverseDirection);

    public void Dispose() => _setup.Dispose();

    private void Transform(ReadOnlySpan<Complex> input, Span<Complex> output, int direction)
    {
        ObjectDisposedException.ThrowIf(_setup.IsClosed, this);
        ArgumentOutOfRangeException.ThrowIfNotEqual(input.Length, Length, nameof(input));
        ArgumentOutOfRangeException.ThrowIfLessThan(output.Length, Length, nameof(output));
        if (input.Overlaps(output[..Length], out int offset) && offset != 0)
        {
            throw new ArgumentException("Complex FFT input and output may be identical but must not partially overlap.", nameof(output));
        }

        fixed (Complex* source = input, destination = output)
        fixed (double* real = _real, imaginary = _imaginary)
        {
            var split = new SplitComplex(real, imaginary);
            SplitInterleaved((double*)source, 2, &split, 1, (nuint)Length);
            TransformComplex(_setup, &split, 1, _log2Length, direction);
            JoinInterleaved(&split, 1, (double*)destination, 2, (nuint)Length);
            if (direction == InverseDirection)
            {
                double scale = 1.0 / Length;
                MultiplyScalar((double*)destination, 1, &scale, (double*)destination, 1, (nuint)Length * 2);
            }
        }
    }

    private static string? Probe()
    {
        if (!VdspVhsRealFftPlan.IsSupported)
        {
            return "Accelerate/vDSP requires native macOS ARM64.";
        }

        try
        {
            const int length = 32 * 1024;
            using var plan = new VdspComplexFft64Plan(length);
            var impulse = new Complex[length];
            var sample = new Complex(1, -2);
            impulse[0] = sample;
            plan.Forward(impulse, impulse);
            bool forwardMatches = Complex.Abs(impulse[^1] - sample) <= 1e-12;
            plan.Inverse(impulse, impulse);
            return forwardMatches && Complex.Abs(impulse[0] - sample) <= 1e-12
                && Complex.Abs(impulse[^1]) <= 1e-12
                ? null
                : "Accelerate failed the complex FFT self-test.";
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException or InvalidOperationException or PlatformNotSupportedException)
        {
            return error.Message;
        }
    }
}
