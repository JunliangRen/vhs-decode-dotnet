namespace VHSDecode.Core.Dsp;

public enum DspBackend
{
    /// <summary>Selects the backend at the TBC file preview entry point.</summary>
    Automatic = -1,
    Exact = 0,
    IppFast = 1,
    CudaFast = 2,
    ApproxFast = 3,
    VdspFast = 4,
    ArmPlFast = 5
}

public static class DspBackendParser
{
    public const string ExactValue = "exact";
    public const string IppFastValue = "ipp-fast";
    public const string CudaFastValue = "cuda-fast";
    public const string ApproxFastValue = "approx-fast";
    public const string VdspFastValue = "vdsp-fast";
    public const string ArmPlFastValue = "armpl-fast";

    public static DspBackend Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (TryParse(value, out DspBackend backend))
        {
            return backend;
        }

        throw new ArgumentException(
            $"Unknown DSP backend '{value}'. Expected '{ExactValue}', '{IppFastValue}', '{CudaFastValue}', '{ApproxFastValue}', '{VdspFastValue}', or '{ArmPlFastValue}'.",
            nameof(value));
    }

    public static bool TryParse(string? value, out DspBackend backend)
    {
        if (value is not null)
        {
            if (value.Equals(ExactValue, StringComparison.OrdinalIgnoreCase))
            {
                backend = DspBackend.Exact;
                return true;
            }

            if (value.Equals(IppFastValue, StringComparison.OrdinalIgnoreCase))
            {
                backend = DspBackend.IppFast;
                return true;
            }

            if (value.Equals(CudaFastValue, StringComparison.OrdinalIgnoreCase))
            {
                backend = DspBackend.CudaFast;
                return true;
            }

            if (value.Equals(ApproxFastValue, StringComparison.OrdinalIgnoreCase))
            {
                backend = DspBackend.ApproxFast;
                return true;
            }

            if (value.Equals(VdspFastValue, StringComparison.OrdinalIgnoreCase))
            {
                backend = DspBackend.VdspFast;
                return true;
            }

            if (value.Equals(ArmPlFastValue, StringComparison.OrdinalIgnoreCase))
            {
                backend = DspBackend.ArmPlFast;
                return true;
            }
        }

        backend = default;
        return false;
    }

    public static string ToCommandLineValue(DspBackend backend)
        => backend switch
        {
            DspBackend.Exact => ExactValue,
            DspBackend.IppFast => IppFastValue,
            DspBackend.CudaFast => CudaFastValue,
            DspBackend.ApproxFast => ApproxFastValue,
            DspBackend.VdspFast => VdspFastValue,
            DspBackend.ArmPlFast => ArmPlFastValue,
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        };
}

public static class DspBackendKernelPolicy
{
    // vDSP and ArmPL replace only the VHS real transforms.
    internal static bool UsesManagedExactSemantics(DspBackend backend)
        => backend is DspBackend.Exact or DspBackend.VdspFast or DspBackend.ArmPlFast;

    public static bool UsesIpp(
        DspBackend backend,
        ApproxProvider? approxProvider = null)
        => backend == DspBackend.IppFast
            || (backend == DspBackend.ApproxFast
                && approxProvider == ApproxProvider.Ipp);
}
