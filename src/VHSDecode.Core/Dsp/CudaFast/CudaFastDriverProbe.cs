using System.Runtime.InteropServices;

namespace VHSDecode.Core.Dsp.CudaFast;

internal sealed record CudaFastDriverProbeResult(bool IsAvailable, string Diagnostic);

internal static class CudaFastDriverProbe
{
    internal static CudaFastDriverProbeResult Probe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new(false, "CUDA-fast currently supports Windows x64 only.");
        }

        if (!Environment.Is64BitProcess)
        {
            return new(false, "CUDA-fast requires a 64-bit process.");
        }

        string driverPath = Path.Combine(Environment.SystemDirectory, "nvcuda.dll");
        if (!File.Exists(driverPath))
        {
            return new(false, "the NVIDIA CUDA driver library nvcuda.dll was not found.");
        }

        nint handle = 0;
        try
        {
            handle = NativeLibrary.Load(driverPath);
            var initialize = GetDriverExport<CuInitDelegate>(handle, "cuInit");
            var getVersion = GetDriverExport<CuDriverGetVersionDelegate>(
                handle,
                "cuDriverGetVersion");
            var getDeviceCount = GetDriverExport<CuDeviceGetCountDelegate>(
                handle,
                "cuDeviceGetCount");
            var getDevice = GetDriverExport<CuDeviceGetDelegate>(handle, "cuDeviceGet");
            var getDeviceAttribute = GetDriverExport<CuDeviceGetAttributeDelegate>(
                handle,
                "cuDeviceGetAttribute");
            int status = initialize(0);
            if (status != 0)
            {
                return new(false, $"cuInit failed with CUDA status {status}.");
            }
            status = getVersion(out int version);
            if (status != 0)
            {
                return new(false, $"cuDriverGetVersion failed with CUDA status {status}.");
            }
            if (version < 13_000)
            {
                return new(
                    false,
                    $"the installed NVIDIA driver exposes CUDA {version / 1000}.{(version % 1000) / 10}, but CUDA 13 or newer is required.");
            }
            status = getDeviceCount(out int count);
            if (status != 0 || count <= 0)
            {
                return new(
                    false,
                    status == 0
                        ? "the NVIDIA driver reported no CUDA devices."
                        : $"cuDeviceGetCount failed with CUDA status {status}.");
            }

            status = getDevice(out int device, 0);
            if (status != 0)
            {
                return new(false, $"cuDeviceGet(0) failed with CUDA status {status}.");
            }

            const int ComputeCapabilityMajorAttribute = 75;
            const int ComputeCapabilityMinorAttribute = 76;
            status = getDeviceAttribute(
                out int computeMajor,
                ComputeCapabilityMajorAttribute,
                device);
            if (status != 0)
            {
                return new(
                    false,
                    $"reading CUDA device 0 compute-capability major failed with status {status}.");
            }
            status = getDeviceAttribute(
                out int computeMinor,
                ComputeCapabilityMinorAttribute,
                device);
            if (status != 0)
            {
                return new(
                    false,
                    $"reading CUDA device 0 compute-capability minor failed with status {status}.");
            }

            return EvaluateCapabilities(
                version,
                count,
                computeMajor,
                computeMinor);
        }
        catch (Exception ex) when (ex is DllNotFoundException
            or BadImageFormatException
            or EntryPointNotFoundException)
        {
            return new(false, ex.Message);
        }
        finally
        {
            if (handle != 0)
            {
                NativeLibrary.Free(handle);
            }
        }
    }

    internal static CudaFastDriverProbeResult EvaluateCapabilities(
        int driverVersion,
        int deviceCount,
        int computeMajor,
        int computeMinor)
    {
        if (driverVersion < 13_000)
        {
            return new(
                false,
                $"the installed NVIDIA driver exposes CUDA {driverVersion / 1000}.{(driverVersion % 1000) / 10}, but CUDA 13 or newer is required.");
        }

        if (deviceCount <= 0)
        {
            return new(false, "the NVIDIA driver reported no CUDA devices.");
        }

        if (computeMajor < 7 || (computeMajor == 7 && computeMinor < 5))
        {
            return new(
                false,
                $"CUDA device 0 has compute capability {computeMajor}.{computeMinor}; CUDA-fast requires 7.5 or newer.");
        }

        return new(
            true,
            $"CUDA driver {driverVersion / 1000}.{(driverVersion % 1000) / 10} reported {deviceCount} device(s); device 0 has compute capability {computeMajor}.{computeMinor}.");
    }

    private static TDelegate GetDriverExport<TDelegate>(nint handle, string name)
        where TDelegate : Delegate
        => Marshal.GetDelegateForFunctionPointer<TDelegate>(NativeLibrary.GetExport(handle, name));

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CuInitDelegate(uint flags);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CuDriverGetVersionDelegate(out int version);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CuDeviceGetCountDelegate(out int count);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CuDeviceGetDelegate(out int device, int ordinal);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CuDeviceGetAttributeDelegate(
        out int value,
        int attribute,
        int device);
}
