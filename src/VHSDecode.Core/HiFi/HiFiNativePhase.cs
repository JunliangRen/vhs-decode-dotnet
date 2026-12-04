using System.Numerics;
using System.Runtime.InteropServices;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.HiFi;

internal delegate void HiFiPhaseKernel(
    ReadOnlySpan<Complex> current, ReadOnlySpan<Complex> previous, Span<double> angles);

internal readonly record struct HiFiNativePhaseProbe(HiFiPhaseKernel? Kernel, string? Error);

internal static unsafe class HiFiNativePhase
{
    private const string Accelerate = "/System/Library/Frameworks/Accelerate.framework/Accelerate";
    private static readonly Lazy<HiFiNativePhaseProbe> Vdsp = new(ProbeVdsp);
    private static readonly Lazy<HiFiNativePhaseProbe> ArmPl = new(ProbeArmPl);

    internal static DspBackend PlatformBackend
        => RuntimeInformation.ProcessArchitecture != Architecture.Arm64 ? DspBackend.Exact
            : OperatingSystem.IsMacOS() ? DspBackend.VdspFast
            : OperatingSystem.IsLinux() || OperatingSystem.IsWindows() ? DspBackend.ArmPlFast
            : DspBackend.Exact;

    internal static bool IsNative(DspBackend backend)
        => backend is DspBackend.VdspFast or DspBackend.ArmPlFast;

    internal static HiFiNativePhaseProbe Probe(DspBackend backend) => backend switch
    {
        DspBackend.VdspFast => Vdsp.Value,
        DspBackend.ArmPlFast => ArmPl.Value,
        _ => throw new ArgumentOutOfRangeException(nameof(backend))
    };

    internal static HiFiPhaseKernel Require(DspBackend backend, HiFiNativePhaseProbe probe)
        => probe.Kernel ?? throw new PlatformNotSupportedException(
            $"The explicit '{DspBackendParser.ToCommandLineValue(backend)}' HiFi DSP backend is unavailable: {probe.Error}");

    internal static Complex Product(Complex current, Complex previous)
        => new(Math.FusedMultiplyAdd(current.Real, previous.Real, current.Imaginary * previous.Imaginary),
            Math.FusedMultiplyAdd(current.Imaginary, previous.Real, -(current.Real * previous.Imaginary)));

    private static HiFiNativePhaseProbe ProbeVdsp()
        => PlatformBackend == DspBackend.VdspFast
            ? Load(Accelerate, "vvatan2", CreateVForcePhase)
            : new(null, "Accelerate vForce requires native macOS ARM64.");

    private static HiFiNativePhaseProbe ProbeArmPl()
    {
        if (PlatformBackend != DspBackend.ArmPlFast)
        {
            return new(null, "ArmPL requires native Linux or Windows ARM64.");
        }

        bool windows = OperatingSystem.IsWindows();
        string name = windows ? "armpl_lp64.dll" : "libarmpl_lp64.so";
        string? path = Environment.GetEnvironmentVariable("VHSDECODE_ARMPL_LIBRARY");
        string? root = Environment.GetEnvironmentVariable("ARMPL_DIR");
        if (string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(root))
        {
            path = Path.Combine(root, windows ? "bin" : "lib", name);
        }

        if (!string.IsNullOrWhiteSpace(path) && !Path.IsPathFullyQualified(path))
        {
            return new(null, "VHSDECODE_ARMPL_LIBRARY and ARMPL_DIR require absolute paths.");
        }

        string library = !string.IsNullOrWhiteSpace(path)
            ? path : ArmPlFftRuntime.FindStandardInstallation(name) ?? name;
        return Load(library, "cblas_zgbmv", CreateArmPlPhase);
    }

    internal static HiFiPhaseKernel CreateArmPlPhase(nint address)
    {
        var phase = new ArmPlPhase(address);
        phase.VerifyProducts();
        return phase.Apply;
    }

    internal static HiFiPhaseKernel CreateVForcePhase(nint address)
    {
        var phase = new VForcePhase(address);
        phase.VerifyAngles();
        return phase.Apply;
    }

    private static HiFiNativePhaseProbe Load(
        string path, string export, Func<nint, HiFiPhaseKernel> create)
    {
        if (!NativeLibrary.TryLoad(path, typeof(HiFiNativePhase).Assembly,
                DllImportSearchPath.SafeDirectories | DllImportSearchPath.UseDllDirectoryForDependencies,
                out nint handle))
        {
            return new(null, $"could not load '{path}' or its dependencies.");
        }

        bool keepLoaded = false;
        try
        {
            if (!NativeLibrary.TryGetExport(handle, export, out nint address))
            {
                return new(null, $"'{path}' does not export '{export}'.");
            }

            HiFiPhaseKernel kernel = create(address);
            ReadOnlySpan<Complex> current = [new(2, 1), new(3, -2), new(-2, 3), new(-1, -4)];
            ReadOnlySpan<Complex> previous = [new(-3, 1), new(2, 3), new(-2, 1), new(1, -2)];
            Span<double> output = stackalloc double[current.Length];
            kernel(current, previous, output);
            for (int i = 0; i < output.Length; i++)
            {
                Complex product = Product(current[i], previous[i]);
                double expected = Math.Atan2(product.Imaginary, product.Real);
                if (!double.IsFinite(output[i]) || Math.Abs(output[i] - expected) > 1e-12)
                {
                    return new(null, $"'{path}' failed the HiFi phase self-test.");
                }
            }

            keepLoaded = true; // The process-wide probe keeps this export available to all workers.
            return new(kernel, null);
        }
        catch (InvalidOperationException error)
        {
            return new(null, $"'{path}' failed the HiFi phase self-test: {error.Message}");
        }
        finally
        {
            if (!keepLoaded)
            {
                NativeLibrary.Free(handle);
            }
        }
    }

    private sealed class VForcePhase(nint address)
    {
        internal void VerifyAngles()
        {
            ReadOnlySpan<double> imaginary = [1, 2, -3];
            ReadOnlySpan<double> real = [2, -1, -4];
            Span<double> angles = stackalloc double[3];
            angles.Fill(double.NaN);
            Calculate(angles, imaginary, real);
            for (int i = 0; i < angles.Length; i++)
            {
                if (!double.IsFinite(angles[i]) || Math.Abs(angles[i] - Math.Atan2(imaginary[i], real[i])) > 1e-12)
                {
                    throw new InvalidOperationException("Accelerate vvatan2 did not produce the expected phases.");
                }
            }
        }

        internal void Apply(ReadOnlySpan<Complex> current, ReadOnlySpan<Complex> previous, Span<double> angles)
        {
            int count = current.Length;
            Span<double> imaginary = stackalloc double[count];
            Span<double> real = stackalloc double[count];
            for (int i = 0; i < count; i++)
            {
                Complex product = Product(current[i], previous[i]);
                imaginary[i] = product.Imaginary;
                real[i] = product.Real;
            }

            Calculate(angles, imaginary, real);

            for (int i = 0; i < count; i++)
            {
                double y = imaginary[i];
                double x = real[i];
                if (y == 0.0 || x == 0.0 || !double.IsFinite(y) || !double.IsFinite(x)
                    || !double.IsFinite(angles[i]))
                {
                    angles[i] = Math.Atan2(y, x);
                }
            }
        }

        private void Calculate(Span<double> angles, ReadOnlySpan<double> imaginary, ReadOnlySpan<double> real)
        {
            int count = real.Length;
            fixed (double* result = angles, y = imaginary, x = real)
            {
                ((delegate* unmanaged[Cdecl]<double*, double*, double*, int*, void>)address)(
                    result, y, x, &count);
            }
        }
    }

    private sealed class ArmPlPhase(nint address)
    {
        internal void VerifyProducts()
        {
            ReadOnlySpan<Complex> current = [new(2, 1), new(-2, 3), new(-1, -4)];
            ReadOnlySpan<Complex> previous = [new(-3, 1), new(-2, 1), new(1, -2)];
            Span<Complex> products = stackalloc Complex[current.Length];
            Multiply(current, previous, products);
            for (int i = 0; i < products.Length; i++)
            {
                // All probe products have nonzero real and imaginary parts, without
                // rounding ambiguity. Validate the raw vendor results before axis repair.
                if (products[i] != Product(current[i], previous[i]))
                {
                    throw new InvalidOperationException("ArmPL cblas_zgbmv did not produce the expected IQ products.");
                }
            }
        }

        private void Multiply(ReadOnlySpan<Complex> current, ReadOnlySpan<Complex> previous, Span<Complex> products)
        {
            int count = current.Length;
            Span<Complex> conjugated = stackalloc Complex[count];
            products.Clear();
            for (int i = 0; i < count; i++)
            {
                conjugated[i] = Complex.Conjugate(previous[i]);
            }

            // A diagonal band matrix computes one independent adjacent IQ product per sample.
            const int colMajor = 102;
            const int noTranspose = 111;
            Complex alpha = Complex.One;
            Complex beta = Complex.Zero;
            fixed (Complex* diagonal = conjugated, input = current, output = products)
            {
                var multiply = (delegate* unmanaged[Cdecl]<
                    int, int, int, int, int, int, Complex*, Complex*, int, Complex*, int, Complex*, Complex*, int, void>)address;
                multiply(colMajor, noTranspose, count, count, 0, 0, &alpha, diagonal, 1, input, 1, &beta, output, 1);
            }
        }

        internal void Apply(ReadOnlySpan<Complex> current, ReadOnlySpan<Complex> previous, Span<double> angles)
        {
            int count = current.Length;
            Span<Complex> products = stackalloc Complex[count];
            Multiply(current, previous, products);
            for (int i = 0; i < count; i++)
            {
                Complex product = products[i];
                Complex currentIq = current[i];
                Complex previousIq = previous[i];
                double absReal = Math.Abs(product.Real);
                double absImaginary = Math.Abs(product.Imaginary);
                // BLAS can skip zero operands and may use a different reduction order.
                // Preserve the original signed zeros and quadrant at the axes.
                if (!double.IsFinite(absReal) || !double.IsFinite(absImaginary)
                    || Math.Min(absReal, absImaginary) <= 1e-12 * Math.Max(absReal, absImaginary)
                    || !double.IsFinite(currentIq.Real) || !double.IsFinite(currentIq.Imaginary)
                    || !double.IsFinite(previousIq.Real) || !double.IsFinite(previousIq.Imaginary))
                {
                    product = Product(currentIq, previousIq);
                }

                angles[i] = Math.Atan2(product.Imaginary, product.Real);
            }
        }
    }
}
