using System.Numerics;
using System.Runtime.InteropServices;

namespace VHSDecode.Core.Dsp;

// The serial LP64 library and planner lock are shared by real and complex FFT workers.
internal static unsafe class ArmPlFftRuntime
{
    private static readonly Lazy<(Library? Api, string? Error)> Availability = new(Probe);

    internal const uint Estimate = 1 << 6; // FFTW_ESTIMATE
    internal static object PlannerLock { get; } = new();

    internal static bool IsSupported => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
        && (OperatingSystem.IsLinux() || OperatingSystem.IsWindows());

    internal static bool IsAvailable() => Availability.Value.Api is not null;

    internal static Library GetLibrary()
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
                typeof(ArmPlFftRuntime).Assembly,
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

    internal static string? FindStandardInstallation(string libraryName)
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

    internal sealed class Library(nint handle)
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

        private readonly nint _complexPlanner = NativeLibrary.TryGetExport(handle, "fftw_plan_dft_1d", out nint planner)
            ? planner : 0;

        internal delegate* unmanaged[Cdecl]<int, Complex*, Complex*, int, uint, nint> RequireComplexPlanner()
            => _complexPlanner != 0
                ? (delegate* unmanaged[Cdecl]<int, Complex*, Complex*, int, uint, nint>)_complexPlanner
                : throw new EntryPointNotFoundException("The ArmPL library does not export fftw_plan_dft_1d.");

    }
}
