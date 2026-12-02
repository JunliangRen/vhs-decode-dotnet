using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;

namespace VHSDecode.Core.Decode;

internal enum DecodeFileRoute
{
    ManagedCpu,
    NativeCuda,
    ManagedVhsCuda,
    ManagedLaserDiscCudaEfm,
    ManagedLaserDiscCudaVideo
}

internal readonly record struct DecodeFileExecutionPlan(
    ParsedCommand Command,
    ParsedCommand ManagedCommand,
    DspBackend Backend,
    DecodeFileRoute Route)
{
    internal bool UsesCudaLaserDisc =>
        Route is DecodeFileRoute.ManagedLaserDiscCudaEfm or DecodeFileRoute.ManagedLaserDiscCudaVideo;

    internal static bool RequestsCudaLaserDisc(ParsedCommand command)
        => command.Spec == CliSpecs.LaserDisc
            && string.Equals(command.Get<string>("dsp_backend"), DspBackendParser.CudaFastValue,
                StringComparison.OrdinalIgnoreCase);

    internal static DecodeFileExecutionPlan Resolve(
        FileDecodeRequest request,
        Func<bool>? ippProbe = null,
        Func<bool>? vdspProbe = null,
        Func<bool>? armPlProbe = null)
    {
        ParsedCommand command = request.Options;
        bool requestsCudaLaserDisc = RequestsCudaLaserDisc(command);
        bool useAutomatic = (command.Spec.Name is "vhs" or "ld")
            && command.GetSource("dsp_backend") == ParsedOptionSource.Default
            && !command.Get<bool>("preview_server");
        if (useAutomatic)
        {
            DspBackend automatic = request.ResolveBackend(ippProbe, vdspProbe, armPlProbe);
            if (automatic != DspBackend.Exact)
                command = WithBackend(command, automatic);
        }

        DspBackend backend = DspBackendParser.Parse(command.Get<string>("dsp_backend"));
        ValidateApproximateOptions(command, backend);
        if (requestsCudaLaserDisc)
        {
            return new(command, WithBackend(command, DspBackend.Exact), backend,
                command.Get<bool>("noefm")
                    ? DecodeFileRoute.ManagedLaserDiscCudaVideo
                    : DecodeFileRoute.ManagedLaserDiscCudaEfm);
        }

        if (backend != DspBackend.CudaFast)
            return new(command, command, backend, DecodeFileRoute.ManagedCpu);

        return CudaFastDecodeRunner.IsCurrentVhsCommand(command)
            ? new(command, WithBackend(command, DspBackend.Exact), backend, DecodeFileRoute.ManagedVhsCuda)
            : new(command, command, backend, DecodeFileRoute.NativeCuda);
    }

    private static void ValidateApproximateOptions(ParsedCommand command, DspBackend backend)
    {
        ApproxProviderResolver.EnsureOptionCompatible(
            backend, command.GetSource("approx_provider") != ParsedOptionSource.Default);
        ApproxResamplerResolver.EnsureOptionCompatible(
            backend, command.GetSource("approx_resampler") != ParsedOptionSource.Default);
        ApproxPrecisionResolver.EnsureOptionCompatible(
            backend, command.GetSource("approx_precision") != ParsedOptionSource.Default);
    }

    // Preserve option provenance for diagnostics and compat-version policy.
    private static ParsedCommand WithBackend(ParsedCommand command, DspBackend backend)
    {
        var values = new Dictionary<string, object?>(command.Values, StringComparer.Ordinal)
        {
            ["dsp_backend"] = DspBackendParser.ToCommandLineValue(backend)
        };
        return new ParsedCommand(command.Spec, values, [.. command.Positionals], command.ProgramName,
            command.OptionSources);
    }
}
