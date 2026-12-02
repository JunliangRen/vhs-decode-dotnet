using System.Numerics;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Preview;

internal readonly record struct PreviewDecodeSourcePlan(
    FileDecodeRequest Template,
    DspBackendSelection BackendSelection,
    double SourceSampleRateHz)
{
    internal DspBackend Backend => BackendSelection.Backend;
}

internal static class PreviewDecodeCommandFactory
{
    internal const string DecodeAt20MspsOption = CliSpecs.DecodeAt20MspsDestination;

    internal static FileDecodeRequest CreateFastTemplate(FileDecodeRequest request)
        => PlanSource(request).Template;

    internal static PreviewDecodeSourcePlan PlanSource(
        FileDecodeRequest request,
        Func<bool>? ippProbe = null,
        Func<bool>? vdspProbe = null,
        Func<bool>? armPlProbe = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ParsedCommand command = request.Options;
        if (command.Spec.Name is not ("vhs" or "ld")
            || !BoolValue(command, "preview_server"))
        {
            throw new ArgumentException(
                "The preview server is supported only by the VHS and LaserDisc commands.",
                nameof(command));
        }

        if (command.Positionals.Count != 1 || string.IsNullOrWhiteSpace(command.InputFile))
        {
            throw new ArgumentException("Preview mode requires exactly one RF input file.");
        }

        DspBackendSelection backendSelection = request.ResolveBackendSelection(ippProbe, vdspProbe, armPlProbe);
        DspBackend selectedBackend = backendSelection.Backend;
        bool cudaFast = selectedBackend == DspBackend.CudaFast;
        if (cudaFast && command.Spec.Name != "vhs")
        {
            throw new NotSupportedException(
                "CUDA-fast preview currently supports the VHS command only; no CPU preview fallback was performed.");
        }

        if (cudaFast && command.GetSource("compat_version") != ParsedOptionSource.Default
            && UpstreamBehaviorProfileParser.Parse(command.Get<string>("compat_version")) == UpstreamBehaviorProfile.Current)
        {
            throw new NotSupportedException("CUDA-fast VHS Current supports file decode only.");
        }

        var values = new Dictionary<string, object?>(command.Values, StringComparer.Ordinal);
        var sources = new Dictionary<string, ParsedOptionSource>(command.OptionSources, StringComparer.Ordinal);
        Set(values, sources, "write_db", false);
        Set(values, sources, "debug", false);
        if (command.GetSource("threads") == ParsedOptionSource.Default)
        {
            Set(values, sources, "threads", Math.Max(1, Environment.ProcessorCount));
        }

        if (command.GetSource("dsp_backend") == ParsedOptionSource.Default)
        {
            Set(
                values,
                sources,
                "dsp_backend",
                DspBackendParser.ToCommandLineValue(selectedBackend));
        }

        double inputSampleRateMHz = request.PreviewSourceRateMHz;
        if (command.Spec.Name == "vhs")
        {
            ConfigureVhsPreview(command, selectedBackend, inputSampleRateMHz, values, sources);
        }
        else
        {
            ConfigureLaserDiscPreview(command, values, sources);
        }

        FileDecodeRequest template = request with
        {
            Options = new ParsedCommand(command.Spec, values, [command.InputFile], command.ProgramName, sources)
        };
        return new PreviewDecodeSourcePlan(template, backendSelection, inputSampleRateMHz * 1_000_000.0);
    }

    private static void ConfigureVhsPreview(
        ParsedCommand command,
        DspBackend backend,
        double inputSampleRateMHz,
        IDictionary<string, object?> values,
        IDictionary<string, ParsedOptionSource> sources)
    {
        Set(values, sources, "skip_chroma", false);
        Set(values, sources, "nodod", false);
        Set(values, sources, "disable_diff_demod", true);
        Set(values, sources, "skip_hsync_refine", true);
        Set(values, sources, "disable_comb", true);
        Set(values, sources, "detect_chroma_track_phase", false);
        Set(values, sources, "cti_mix", 0.0);
        if (backend != DspBackend.CudaFast && command.GetSource("compat_version") == ParsedOptionSource.Default)
        {
            Set(values, sources, "compat_version", "current");
        }

        if (string.Equals(
                command.Get<string>("tape_format"),
                "VHS",
                StringComparison.Ordinal)
            && Math.Abs(inputSampleRateMHz - FrequencyParser.DddMHz) <= 1e-9)
        {
            Set(values, sources, DecodeAt20MspsOption, true);
        }
        else if (string.Equals(
                command.Get<string>("tape_format"),
                "VHS",
                StringComparison.Ordinal)
            && Math.Abs(inputSampleRateMHz - (FrequencyParser.DddMHz / 2.0)) <= 1e-9)
        {
            Set(values, sources, DecodeAt20MspsOption, true);
            Set(values, sources, "no_resample", true);
        }
    }

    private static void ConfigureLaserDiscPreview(
        ParsedCommand command,
        IDictionary<string, object?> values,
        IDictionary<string, ParsedOptionSource> sources)
    {
        BigInteger seek = command.Get<BigInteger>("seek");
        if (seek >= BigInteger.Zero)
        {
            throw new ArgumentException(
                "--seek addresses LaserDisc program frame numbers and cannot define a seekable file timeline; use --start for preview mode.");
        }

        Set(values, sources, "noefm", true);
        Set(values, sources, "prefm", false);
        Set(values, sources, "daa", true);
        Set(values, sources, "AC3", false);
        Set(values, sources, "RF_TBC", false);
        Set(values, sources, "nodod", false);
        Set(values, sources, "verboseVITS", false);
        Set(values, sources, "use_profiler", false);
        Set(values, sources, "write_test_ldf", null);
        Set(values, sources, "ignoreleadout", true);
    }

    private static void Set(
        IDictionary<string, object?> values,
        IDictionary<string, ParsedOptionSource> sources,
        string name,
        object? value)
    {
        if (values.ContainsKey(name))
        {
            values[name] = value;
            sources[name] = ParsedOptionSource.Default;
        }
    }

    private static bool BoolValue(ParsedCommand command, string name)
        => command.Values.TryGetValue(name, out object? value)
            && value is true;
}
