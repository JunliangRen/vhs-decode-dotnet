using System.Globalization;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.HiFi;

internal interface IHiFiCommandRunner
{
    int Run(
        ParsedCommand command,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken);
}

internal sealed class HiFiDecodeRunner : IHiFiCommandRunner
{
    private readonly HiFiDecodeSession _session;

    public HiFiDecodeRunner()
        : this(
            new HiFiStreamingDecoder(),
            HiFiInputReader.Open,
            options => new HiFiOutputWriter(options),
            HiFiPreviewSinkFactory.TryCreate)
    {
    }

    internal HiFiDecodeRunner(
        HiFiStreamingDecoder streamingDecoder,
        Func<HiFiDecodeOptions, TextWriter, IHiFiSampleReader> inputFactory,
        Func<HiFiDecodeOptions, HiFiOutputWriter> outputFactory,
        Func<int, IHiFiPreviewSink?>? previewFactory = null)
    {
        _session = new HiFiDecodeSession(streamingDecoder, inputFactory, outputFactory, previewFactory);
    }

    public int Run(
        ParsedCommand command,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (command.Spec != CliSpecs.HiFi)
        {
            throw new ArgumentException("Parsed command is not a HiFi decode command.", nameof(command));
        }

        HiFiDecodeOptions options = HiFiDecodeOptions.FromCommand(command);
        DspBackendSupport.EnsureCommandSupported(options.DspBackend, command.Spec.Name);
        if (!options.Gui && !options.Overwrite && File.Exists(options.OutputFile))
        {
            output.WriteLine(
                "Existing decode files found, remove them or run command with --overwrite");
            output.WriteLine("\t " + options.OutputFile);
            return 1;
        }

        output.WriteLine("Initializing ...");
        if (options.Gui)
        {
            output.WriteLine(
                "PyQt5/PyQt6 is not installed, can not use graphical UI, "
                + "falling back to command line interface..");
        }

        bool inputValid = UpstreamIoArgumentValidator.ValidateInput(options.InputFile, output);
        bool outputValid = inputValid
            && UpstreamIoArgumentValidator.ValidateOutput(options.OutputFile, output);
        if (!inputValid || !outputValid)
        {
            output.Write(CommandHelpFormatter.Format(command.Spec, command.ProgramName));
            bool inputStillValid = UpstreamIoArgumentValidator.ValidateInput(options.InputFile, output);
            output.WriteLine(inputStillValid
                ? $"ERROR: output file '{options.OutputFile}' cannot be created nor overwritten"
                : "ERROR: input file not found");
            return 1;
        }

        options = ResolveDspBackend(command, options, output);
        ReportFormatAndValidate(options, output);
        _session.Run(options, output, cancellationToken);
        return 0;
    }

    internal static HiFiDecodeOptions ResolveDspBackend(
        ParsedCommand command,
        HiFiDecodeOptions options,
        TextWriter output,
        DspBackend? platformBackend = null,
        Func<DspBackend, HiFiNativePhaseProbe>? nativeProbe = null)
    {
        bool supportsAcceleratedPhase = options.TapeFormat != "betamax"
            && options.DemodType == HiFiConstants.DemodQuadrature;
        bool isAutomatic = command.GetSource("dsp_backend") == ParsedOptionSource.Default;
        if (!supportsAcceleratedPhase && (options.DspBackend == DspBackend.IppFast
            || HiFiNativePhase.IsNative(options.DspBackend)))
        {
            throw new NotSupportedException(
                $"HiFi {DspBackendParser.ToCommandLineValue(options.DspBackend)} requires quadrature demodulation.");
        }

        DspBackend candidate = isAutomatic && supportsAcceleratedPhase
            ? platformBackend ?? HiFiNativePhase.PlatformBackend
            : options.DspBackend;
        if (HiFiNativePhase.IsNative(candidate))
        {
            HiFiNativePhaseProbe probe = (nativeProbe ?? HiFiNativePhase.Probe)(candidate);
            if (isAutomatic && probe.Kernel is null)
            {
                return options;
            }

            _ = HiFiNativePhase.Require(candidate, probe);
            string implementation = candidate == DspBackend.VdspFast
                ? "Accelerate vForce vvatan2" : "ArmPL cblas_zgbmv phase products";
            output.WriteLine(
                $"HiFi DSP backend: {DspBackendParser.ToCommandLineValue(candidate)} ({implementation}).");
            return options with { DspBackend = candidate };
        }

        if (supportsAcceleratedPhase && isAutomatic
            && IppRuntime.TryProbe(out var ippInfo) && ippInfo is { SupportsAtan2: true })
        {
            options = options with { DspBackend = DspBackend.IppFast };
        }

        if (options.DspBackend == DspBackend.IppFast)
        {
            output.WriteLine(DecodeRunner.FormatIppDiagnostic(IppRuntime.RequireHiFiQuadrature()));
        }

        return options;
    }

    private static void ReportFormatAndValidate(HiFiDecodeOptions options, TextWriter output)
    {
        string system = options.Standard == "p" ? "PAL" : "NTSC";
        string format = options.TapeFormat == "betamax" ? "Betamax HiFi" : options.TapeFormat == "vhs" ? "VHS" : "8mm";
        output.WriteLine($"{system} {format} format selected, Audio mode is {options.AudioMode}");
        if (options.TapeFormat == "betamax")
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Beta HiFi: capture-local four-carrier calibration (48 kHz); "
                + $"deemphasis {(options.EnableDeemphasis ? "on" : "off")}, "
                + $"dynamics {(options.EnableExpander ? "on" : "off")}, "
                + $"reference offset {options.BetaReferenceOffsetDb:F2} dB."));
        }
        else
        {
            HiFiDecodePreflightResult preflight = HiFiDecodePreflight.Build(options);
            if (preflight.HasRateSyncWarning)
            {
                output.WriteLine(HiFiDecodePreflight.FormatRateSyncWarning(options));
            }

            HiFiDecodePreflight.ValidateSharedMemorySize(preflight);
        }
        _ = options.AudioRateHz;
    }
}
