using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VHSDecode.Core.Dsp;

// The serial LP64 ArmPL library provides the double-precision FFTW interface.
internal sealed unsafe class ArmPlVhsRealFftPlan : IVhsRealFftPlan
{
    private static readonly Lazy<(Library? Api, string? Error)> Availability = new(Probe);
    private static readonly object PlannerLock = new();
    private readonly Workspace _workspace;
    private readonly int _length;
    private readonly int _bins;

    internal static bool IsSupported => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
        && (OperatingSystem.IsLinux() || OperatingSystem.IsWindows());

    internal static bool IsAvailable() => Availability.Value.Api is not null;

    internal static void RequireAvailable() => _ = GetLibrary();

    internal ArmPlVhsRealFftPlan(int length) : this(length, GetLibrary()) { }

    private ArmPlVhsRealFftPlan(int length, Library api)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 2);
        _length = length;
        _bins = length / 2 + 1;
        _workspace = new Workspace(api, length, _bins);
    }

    public void Forward(ReadOnlySpan<double> input, Complex[] output)
    {
        ObjectDisposedException.ThrowIf(_workspace.IsClosed, this);
        ArgumentOutOfRangeException.ThrowIfNotEqual(input.Length, _length, nameof(input));
        ArgumentOutOfRangeException.ThrowIfLessThan(output.Length, _bins, nameof(output));
        double* buffer = _workspace.Buffer;
        input.CopyTo(new Span<double>(buffer, _length));
        _workspace.Forward();
        new ReadOnlySpan<Complex>(buffer, _bins).CopyTo(output);
        output[0] = new Complex(output[0].Real, 0);
        if ((_length & 1) == 0)
        {
            output[_bins - 1] = new Complex(output[_bins - 1].Real, 0);
        }

        GC.KeepAlive(_workspace);
    }

    public void ForwardOwned(double[] input, Complex[] output) => Forward(input, output);

    public void Inverse(ReadOnlySpan<Complex> input, double[] output)
    {
        ObjectDisposedException.ThrowIf(_workspace.IsClosed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(input.Length, _bins, nameof(input));
        ArgumentOutOfRangeException.ThrowIfLessThan(output.Length, _length, nameof(output));
        double* buffer = _workspace.Buffer;
        input[.._bins].CopyTo(new Span<Complex>(buffer, _bins));
        buffer[1] = 0;
        if ((_length & 1) == 0)
        {
            buffer[2 * _bins - 1] = 0;
        }

        _workspace.Inverse();
        var samples = new ReadOnlySpan<double>(buffer, _length);
        double scale = 1.0 / _length;
        var scaleVector = new Vector<double>(scale);
        int index = 0;
        for (; index <= _length - Vector<double>.Count; index += Vector<double>.Count)
        {
            (new Vector<double>(samples[index..]) * scaleVector).CopyTo(output.AsSpan(index));
        }

        for (; index < _length; index++)
        {
            output[index] = samples[index] * scale;
        }

        GC.KeepAlive(_workspace);
    }

    public void Dispose() => _workspace.Dispose();

    private static Library GetLibrary()
    {
        (Library? api, string? error) = Availability.Value;
        return api ?? throw new PlatformNotSupportedException(
            $"The explicit 'armpl-fast' DSP backend is unavailable: {error}");
    }

    private static (Library? Api, string? Error) Probe()
    {
        if (!IsSupported)
        {
            return (null, "ArmPL requires native Linux or Windows ARM64.");
        }

        string name = OperatingSystem.IsWindows() ? "armpl_lp64.dll" : "libarmpl_lp64.so";
        string? path = Environment.GetEnvironmentVariable("VHSDECODE_ARMPL_LIBRARY");
        string? root = Environment.GetEnvironmentVariable("ARMPL_DIR");
        if (string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(root))
        {
            path = Path.Combine(root, OperatingSystem.IsWindows() ? "bin" : "lib", name);
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            path = FindStandardInstallation(name);
        }

        if (!string.IsNullOrWhiteSpace(path) && !Path.IsPathFullyQualified(path))
        {
            return (null, "VHSDECODE_ARMPL_LIBRARY and ARMPL_DIR require absolute paths.");
        }

        if (!NativeLibrary.TryLoad(string.IsNullOrWhiteSpace(path) ? name : path,
                typeof(ArmPlVhsRealFftPlan).Assembly,
                DllImportSearchPath.SafeDirectories | DllImportSearchPath.UseDllDirectoryForDependencies,
                out nint handle))
        {
            return (null, $"could not load '{path ?? name}' or its dependencies. Set VHSDECODE_ARMPL_LIBRARY to the serial LP64 library.");
        }

        bool usable = false;
        try
        {
            var api = new Library(handle);
            const int length = 32 * 1024;
            using (var plan = new ArmPlVhsRealFftPlan(length, api))
            {
                var input = new double[length];
                var spectrum = new Complex[length / 2 + 1];
                input[0] = 1;
                plan.Forward(input, spectrum);
                plan.Inverse(spectrum, input);
                input[0] -= 1.0;
                if (!input.All(value => Math.Abs(value) <= 1e-12))
                {
                    return (null, "ArmPL failed the real FFT self-test.");
                }
            }

            usable = true; // Keep the library loaded for the lifetime of the process.
            return (api, null);
        }
        catch (Exception error) when (error is EntryPointNotFoundException or InvalidOperationException)
        {
            return (null, error.Message);
        }
        finally
        {
            if (!usable)
            {
                NativeLibrary.Free(handle);
            }
        }
    }

    private static string? FindStandardInstallation(string libraryName)
    {
        bool windows = OperatingSystem.IsWindows();
        string root = windows
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Arm Performance Libraries")
            : "/opt/arm";
        if (!Directory.Exists(root))
        {
            return null;
        }

        return Directory.EnumerateDirectories(root, "armpl_*", new EnumerationOptions { IgnoreInaccessible = true })
            .OrderDescending(StringComparer.OrdinalIgnoreCase)
            .Select(directory => Path.Combine(directory, windows ? "bin" : "lib", libraryName))
            .FirstOrDefault(File.Exists);
    }

    private sealed class Library(nint handle)
    {
        internal readonly delegate* unmanaged[Cdecl]<nuint, void*> Allocate =
            (delegate* unmanaged[Cdecl]<nuint, void*>)NativeLibrary.GetExport(handle, "fftw_malloc");
        internal readonly delegate* unmanaged[Cdecl]<void*, void> Free =
            (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(handle, "fftw_free");
        internal readonly delegate* unmanaged[Cdecl]<int, double*, double*, uint, nint> PlanForward =
            (delegate* unmanaged[Cdecl]<int, double*, double*, uint, nint>)NativeLibrary.GetExport(handle, "fftw_plan_dft_r2c_1d");
        internal readonly delegate* unmanaged[Cdecl]<int, double*, double*, uint, nint> PlanInverse =
            (delegate* unmanaged[Cdecl]<int, double*, double*, uint, nint>)NativeLibrary.GetExport(handle, "fftw_plan_dft_c2r_1d");
        internal readonly delegate* unmanaged[Cdecl]<nint, void> Execute =
            (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(handle, "fftw_execute");
        internal readonly delegate* unmanaged[Cdecl]<nint, void> Destroy =
            (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(handle, "fftw_destroy_plan");
    }

    private sealed class Workspace : SafeHandleZeroOrMinusOneIsInvalid
    {
        private const uint Estimate = 1 << 6; // FFTW_ESTIMATE
        private readonly Library _api;
        private readonly nint _forward;
        private readonly nint _inverse;

        internal Workspace(Library api, int length, int bins) : base(ownsHandle: true)
        {
            _api = api;
            SetHandle((nint)api.Allocate((nuint)bins * 2 * sizeof(double)));
            if (IsInvalid)
            {
                throw new InvalidOperationException("ArmPL could not allocate an FFT workspace.");
            }

            // FFTW planning and destruction are serialized. Each RF worker executes its own plans.
            lock (PlannerLock)
            {
                _forward = api.PlanForward(length, Buffer, Buffer, Estimate);
                _inverse = api.PlanInverse(length, Buffer, Buffer, Estimate);
            }

            if (_forward == 0 || _inverse == 0)
            {
                Dispose();
                throw new InvalidOperationException($"ArmPL could not create real FFT plans for {length} samples.");
            }
        }

        internal double* Buffer => (double*)handle;

        internal void Forward() => _api.Execute(_forward);

        internal void Inverse() => _api.Execute(_inverse);

        protected override bool ReleaseHandle()
        {
            lock (PlannerLock)
            {
                if (_forward != 0)
                {
                    _api.Destroy(_forward);
                }

                if (_inverse != 0)
                {
                    _api.Destroy(_inverse);
                }

                _api.Free(Buffer);
            }

            return true;
        }
    }
}
