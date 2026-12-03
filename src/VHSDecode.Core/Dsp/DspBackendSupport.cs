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
        if (commandName == "vhs" && (vdspProbe ?? VdspVhsRealFftPlan.IsAvailable)())
        {
            return new(DspBackend.VdspFast, DspBackendSelectionReason.AutomaticNative);
        }

        if (commandName == "vhs" && (armPlProbe ?? ArmPlVhsRealFftPlan.IsAvailable)())
        {
            return new(DspBackend.ArmPlFast, DspBackendSelectionReason.AutomaticNative);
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

        if ((backend is DspBackend.VdspFast or DspBackend.ArmPlFast) && commandName != "vhs")
        {
            throw new NotSupportedException(
                $"The '{DspBackendParser.ToCommandLineValue(backend)}' DSP backend supports only the VHS RF decoder. Use '--dsp-backend exact' for this command.");
        }

        if (backend == DspBackend.IppFast
            && !commandName.Equals("vhs", StringComparison.Ordinal)
            && !commandName.Equals("ld", StringComparison.Ordinal)
            && !commandName.Equals("cvbs", StringComparison.Ordinal)
            && !commandName.Equals("hifi", StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                $"The explicit '{DspBackendParser.IppFastValue}' DSP backend does not yet contain accelerated kernels for the '{commandName}' command. "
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
}
