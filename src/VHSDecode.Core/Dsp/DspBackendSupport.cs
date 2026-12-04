namespace VHSDecode.Core.Dsp;

internal enum DspBackendSelectionReason
{
    Explicit,
    AutomaticNative,
    AutomaticExactFallback
}

internal readonly record struct DspBackendSelection(DspBackend Backend, DspBackendSelectionReason Reason);

public static class DspBackendSupport
{
    internal static DspBackend SelectAutomaticCpuBackend(
        string commandName, Func<bool>? ippProbe = null, Func<bool>? vdspProbe = null, Func<bool>? armPlProbe = null)
        => ResolveAutomaticCpuBackend(commandName, ippProbe, vdspProbe, armPlProbe).Backend;

    internal static DspBackendSelection ResolveAutomaticCpuBackend(
        string commandName, Func<bool>? ippProbe = null, Func<bool>? vdspProbe = null, Func<bool>? armPlProbe = null)
    {
        if (commandName is "vhs" or "ld")
        {
            bool isLaserDisc = commandName == "ld";
            Func<bool> probeVdsp = vdspProbe ?? (isLaserDisc
                ? VdspComplexFft64Plan.IsAvailable
                : VdspVhsRealFftPlan.IsAvailable);
            if (probeVdsp())
            {
                return new(DspBackend.VdspFast, DspBackendSelectionReason.AutomaticNative);
            }

            Func<bool> probeArmPl = armPlProbe ?? (isLaserDisc
                ? ArmPlComplexFft64Plan.IsAvailable
                : ArmPlVhsRealFftPlan.IsAvailable);
            if (probeArmPl())
            {
                return new(DspBackend.ArmPlFast, DspBackendSelectionReason.AutomaticNative);
            }
        }

        return (ippProbe ?? (() => IppRuntime.TryProbe(out _)))()
            ? new(DspBackend.IppFast, DspBackendSelectionReason.AutomaticNative)
            : new(DspBackend.Exact, DspBackendSelectionReason.AutomaticExactFallback);
    }

    public static void EnsureCommandSupported(DspBackend backend, string commandName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandName);
        if (backend == DspBackend.Automatic || !Enum.IsDefined(backend))
        {
            throw new ArgumentOutOfRangeException(nameof(backend));
        }

        if (backend is DspBackend.IppFast or DspBackend.VdspFast or DspBackend.ArmPlFast
            && commandName is not ("vhs" or "ld" or "cvbs" or "hifi"))
        {
            throw new NotSupportedException(
                $"The explicit '{DspBackendParser.ToCommandLineValue(backend)}' DSP backend does not yet contain accelerated kernels for the '{commandName}' command. "
                + "Use '--dsp-backend exact'; no silent Exact fallback was performed.");
        }

        if (backend == DspBackend.CudaFast
            && !commandName.Equals("vhs", StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                $"The explicit '{DspBackendParser.CudaFastValue}' DSP backend currently supports only the 'vhs' command, not '{commandName}'. "
                + "Use '--dsp-backend exact' explicitly if CPU Exact decoding is required; no silent fallback was performed.");
        }

        if (backend == DspBackend.ApproxFast
            && !commandName.Equals("vhs", StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                $"The experimental '{DspBackendParser.ApproxFastValue}' DSP backend currently supports only the 'vhs' command, not '{commandName}'. "
                + "Use '--dsp-backend exact' explicitly for other decoders; no silent Exact fallback was performed.");
        }
    }

    internal static string FormatNativeVideoDiagnostic(DspBackend backend, string commandName)
    {
        string library = backend switch
        {
            DspBackend.VdspFast => "vDSP-fast: Accelerate",
            DspBackend.ArmPlFast => "ArmPL-fast: Arm Performance Libraries",
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        };
        string transform = commandName switch
        {
            "vhs" => "VHS real FFT",
            "cvbs" => "CVBS real FFT",
            "ld" => "LaserDisc full-complex FFT",
            _ => throw new ArgumentOutOfRangeException(nameof(commandName))
        };
        return $"{library} FP64 {transform} active.";
    }
}
