using System.Numerics;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using static VHSDecode.Core.Decode.DecodeOptionValues;

namespace VHSDecode.Core.Decode;

internal static class DecodeExecutionOptionPolicy
{
    internal static DecodeExecutionOptions BuildExecutionOptions(
        ParsedCommand command,
        ApproxProviderSelection? approxProviderSelection,
        ApproxResampler? approxResampler,
        ApproxPrecision? approxPrecision)
    {
        BigInteger requestedThreadsInteger = command.Get<BigInteger>("threads");
        string? debugPlotPath = NullableString(command, "debug_plot");
        bool threadsIgnored = command.Spec.Name == "vhs" && debugPlotPath is not null;
        if (!threadsIgnored && command.Spec.Name == "vhs" && requestedThreadsInteger < BigInteger.Zero)
        {
            throw new DecodeThreadInitializationException("max_workers must be greater than 0");
        }

        if (!threadsIgnored && requestedThreadsInteger > int.MaxValue)
        {
            // v0.4.0 eagerly starts this many DemodCache workers and eventually
            // surfaces threading.Thread.start()'s platform failure.
            throw new DecodeThreadInitializationException("can't start new thread");
        }

        int requestedThreads = requestedThreadsInteger > int.MaxValue
            ? int.MaxValue
            : requestedThreadsInteger < int.MinValue
                ? int.MinValue
                : (int)requestedThreadsInteger;
        int workerThreads = threadsIgnored || requestedThreadsInteger < BigInteger.Zero
            ? 0
            : requestedThreads;

        return new DecodeExecutionOptions(
            RequestedThreads: requestedThreads,
            WorkerThreads: workerThreads,
            SeekFrame: NullableInteger(command, "seek") ?? -BigInteger.One,
            WriteDebugData: BoolValueOrDefault(command, "write_db"),
            Debug: BoolValueOrDefault(command, "debug"),
            DebugPlotPath: debugPlotPath,
            IgnoreLeadOut: BoolValueOrDefault(command, "ignoreleadout"),
            VerboseVits: command.Spec.Name == "ld"
                ? command.Get<bool>("verboseVITS")
                : BoolValueOrDefault(command, "verboseVITS"),
            UseProfiler: BoolValueOrDefault(command, "use_profiler"),
            CxAdcCompatibilityMode: command.Spec.Name == "vhs" && command.Get<bool>("cxadc"),
            DspBackend: DspBackendParser.Parse(command.Get<string>("dsp_backend")),
            UpstreamBehaviorProfile: SelectedUpstreamBehaviorProfile(command))
        {
            RequestedThreadsInteger = requestedThreadsInteger,
            SuppressFileOutputs = IsPreviewServer(command),
            ApproxProvider = approxProviderSelection?.Provider,
            ApproxResampler = approxResampler,
            ApproxPrecision = approxPrecision,
            ApproxPrecisionIsExplicit =
                command.GetSource("approx_precision") != ParsedOptionSource.Default,
            ApproxProviderIsExplicit = approxProviderSelection?.IsExplicit ?? false,
            ApproxProviderFellBackFromIpp =
                approxProviderSelection?.FellBackFromIpp ?? false,
            ApproxProviderProcessArchitecture =
                approxProviderSelection?.ProcessArchitecture,
            ApproxProviderDiagnostic = approxProviderSelection?.Diagnostic
        };
    }

    internal static bool IsPreviewServer(ParsedCommand command)
        => command.Spec.Name is "vhs" or "ld"
            && BoolValueOrDefault(command, "preview_server");

    internal static UpstreamBehaviorProfile SelectedUpstreamBehaviorProfile(
        ParsedCommand command)
    {
        return UpstreamBehaviorProfileParser.Parse(
            command.Values.TryGetValue("compat_version", out object? compatibilityVersion)
                && compatibilityVersion is string profileValue
                    ? profileValue
                    : UpstreamBehaviorProfileParser.V040Value);
    }
}
