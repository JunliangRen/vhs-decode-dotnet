using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Dsp.Ipp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.HiFi;
using VHSDecode.Core.Tbc;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;

namespace VHSDecode.Core.Decode;

public sealed class DecodeRunner
{
    private static readonly Func<CancellationToken, TbcFieldSequenceDecodeEngine> DefaultEngineFactory =
        cancellationToken => new TbcFieldSequenceDecodeEngine(cancellationToken: cancellationToken);
    private readonly Func<CancellationToken, TbcFieldSequenceDecodeEngine> _engineFactory;
    private readonly IHiFiCommandRunner _hiFiRunner;
    private readonly ICudaFastDecodeRunner _cudaFastRunner;
    private readonly Func<Complex[], TextWriter, CancellationToken, ILaserDiscCudaEfm> _laserDiscCudaEfmFactory;
    private readonly Func<DecodeFilterSet, TextWriter, CancellationToken, ILaserDiscCudaVideo> _laserDiscCudaVideoFactory;

    public DecodeRunner()
        : this(
            DefaultEngineFactory,
            new HiFiDecodeRunner(),
            new CudaFastDecodeRunner())
    {
    }

    internal DecodeRunner(Func<CancellationToken, TbcFieldSequenceDecodeEngine> engineFactory)
        : this(engineFactory, new HiFiDecodeRunner(), new CudaFastDecodeRunner())
    {
    }

    internal DecodeRunner(
        Func<CancellationToken, TbcFieldSequenceDecodeEngine> engineFactory,
        IHiFiCommandRunner hiFiRunner)
        : this(engineFactory, hiFiRunner, new CudaFastDecodeRunner())
    {
    }

    internal DecodeRunner(
        Func<CancellationToken, TbcFieldSequenceDecodeEngine> engineFactory,
        IHiFiCommandRunner hiFiRunner,
        ICudaFastDecodeRunner cudaFastRunner,
        Func<Complex[], TextWriter, CancellationToken, ILaserDiscCudaEfm>? laserDiscCudaEfmFactory = null,
        Func<DecodeFilterSet, TextWriter, CancellationToken, ILaserDiscCudaVideo>? laserDiscCudaVideoFactory = null)
    {
        ArgumentNullException.ThrowIfNull(engineFactory);
        ArgumentNullException.ThrowIfNull(hiFiRunner);
        ArgumentNullException.ThrowIfNull(cudaFastRunner);
        _engineFactory = engineFactory;
        _hiFiRunner = hiFiRunner;
        _cudaFastRunner = cudaFastRunner;
        _laserDiscCudaEfmFactory = laserDiscCudaEfmFactory ?? CudaFastNativeRuntime.CreateLaserDiscEfm;
        _laserDiscCudaVideoFactory = laserDiscCudaVideoFactory ?? CudaFastNativeRuntime.CreateLaserDiscVideo;
    }

    public int Run(
        ParsedCommand command,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (command.Get<bool>("help"))
        {
            output.Write(CommandHelpFormatter.Format(command.Spec, command.ProgramName));
            return 0;
        }

        if (command.Spec == CliSpecs.LaserDisc && command.Get<bool>("version"))
        {
            output.WriteLine(DecodeVersionInfo.Version);
            return 0;
        }

        if (command.Spec == CliSpecs.HiFi)
        {
            try
            {
                return _hiFiRunner.Run(command, output, error, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                output.WriteLine();
                output.WriteLine("Ctrl-C was pressed, stopping decode...");
                return 1;
            }
            catch (Exception ex) when (ex is ArgumentException
                or DivideByZeroException
                or FormatException
                or OverflowException
                or NotSupportedException
                or IppBackendUnavailableException
                or IOException)
            {
                error.WriteLine(ex.Message);
                return 1;
            }
        }

        if (command.Spec.Name is "vhs" or "cvbs"
            && (command.InputFile.Length == 0 || command.OutputBase.Length == 0))
        {
            return WriteInputOutputArgumentFailure(command, output);
        }

        bool cudaFastLaserDisc = command.Spec == CliSpecs.LaserDisc
            && string.Equals(
                command.Get<string>("dsp_backend"),
                DspBackendParser.CudaFastValue,
                StringComparison.OrdinalIgnoreCase);
        bool cudaFastLaserDiscVideoOnly = cudaFastLaserDisc && command.Get<bool>("noefm");
        if (cudaFastLaserDisc && command.Get<bool>("preview_server"))
        {
            error.WriteLine("'cuda-fast' does not support LaserDisc preview.");
            return 1;
        }

        ValidateRequiredPositionals(command);
        if (command.Spec == CliSpecs.LaserDisc
            && GetSystemConflict(command) is { } laserDiscSystemConflict)
        {
            output.WriteLine(laserDiscSystemConflict);
            return 1;
        }

        WriteEarlyCompatibilityWarnings(command, error);
        if (command.Spec.Name is "vhs" or "cvbs")
        {
            try
            {
                DecodeOutputPreflight.Validate(command);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                output.WriteLine(ex.Message);
                return 1;
            }

            if (GetSystemConflict(command) is { } systemConflict)
            {
                output.WriteLine(systemConflict);
                return 1;
            }
        }

        try
        {
            ValidateSystemSpecificOptions(command);
            if (command.Spec == CliSpecs.LaserDisc)
            {
                DecodeOutputPreflight.Validate(command);
                if (cudaFastLaserDisc)
                {
                    ValidateLaserDiscCudaOptions(command);
                }

                if (command.Get<bool>("pal") && command.Get<bool>("AC3"))
                {
                    output.WriteLine("ERROR: AC3 audio decoding is only supported for NTSC");
                    return 1;
                }
            }

            command = ResolveDefaultDspBackend(command);
            var runtimeReporter = new DecodeRuntimeReporter(output, error);
            var execution = new DecodeFileExecution(
                _engineFactory,
                _cudaFastRunner,
                _laserDiscCudaEfmFactory,
                _laserDiscCudaVideoFactory,
                ReferenceEquals(_engineFactory, DefaultEngineFactory));
            try
            {
                TbcFieldSequenceDecodeResult result = execution.Execute(
                    command, output, runtimeReporter, cudaFastLaserDisc, cudaFastLaserDiscVideoOnly, cancellationToken);

                if (result.Success && command.Spec == CliSpecs.Cvbs)
                {
                    runtimeReporter.WriteCvbsCompletion(
                        execution.CvbsStatistics);
                }
                else if (result.Success)
                {
                    runtimeReporter.WriteCompletionMessage(result.WrittenFieldCount);
                    if (result.TestLdf is { } testLdf)
                    {
                        runtimeReporter.CompleteTestLdfReport(testLdf);
                    }
                }
                else
                {
                    error.WriteLine(result.Message);
                }

                return result.Success ? 0 : 1;
            }
            catch (DecodeFieldReadException ex)
            {
                WriteRuntimeErrorReport(command, ex, error);
                return 1;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                WriteTerminationMessage(command.Spec, output, error);
                return 1;
            }
            finally
            {
                execution.Dispose();
                runtimeReporter.WriteStatistics();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            WriteTerminationMessage(command.Spec, output, error);
            return 1;
        }
        catch (Exception ex) when (ex is ArgumentException
            or FormatException
            or OverflowException
            or NotSupportedException
            or IppBackendUnavailableException
            or FormatParameterException)
        {
            if (ex is VhsFieldClassSelectionException fieldClassException)
            {
                string logPath = command.OutputBase + ".log";
                File.WriteAllText(logPath, string.Empty);
                foreach (DecodeInitializationDiagnostic diagnostic in fieldClassException.Diagnostics)
                {
                    DecodeSessionLogWriter.Append(logPath, diagnostic.Level, diagnostic.Message);
                    if (!string.Equals(diagnostic.Level, "DEBUG", StringComparison.OrdinalIgnoreCase))
                    {
                        error.WriteLine(diagnostic.Message);
                    }
                }
            }
            else if (ex is DecodeThreadInitializationException)
            {
                File.WriteAllText(command.OutputBase + ".log", string.Empty);
            }

            error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static void ValidateLaserDiscCudaOptions(ParsedCommand command)
    {
        if (command.Get<bool>("pal") || command.Get<bool>("ntscj"))
        {
            throw new NotSupportedException("'cuda-fast' LaserDisc currently supports NTSC only.");
        }

        if (command.Values["inputfreq"] is double inputFrequency && inputFrequency != FrequencyParser.DddMHz)
        {
            throw new NotSupportedException("'cuda-fast' LaserDisc requires 40 MSPS RF input.");
        }
    }

    private static ParsedCommand ResolveDefaultDspBackend(ParsedCommand command)
    {
        if (command.Spec.Name is not ("vhs" or "ld")
            || command.GetSource("dsp_backend") != ParsedOptionSource.Default
            || command.Get<bool>("preview_server"))
        {
            return command;
        }

        DspBackend backend = new FileDecodeRequest(command).ResolveBackend();
        return backend == DspBackend.Exact
            ? command
            : WithDspBackend(command, DspBackendParser.ToCommandLineValue(backend));
    }

    // Use the managed Exact signal semantics for the stages outside the required CUDA provider.
    internal static ParsedCommand WithDspBackend(ParsedCommand command, string backend)
    {
        var values = new Dictionary<string, object?>(command.Values, StringComparer.Ordinal)
        {
            ["dsp_backend"] = backend
        };
        return new ParsedCommand(command.Spec, values, [.. command.Positionals], command.ProgramName, command.OptionSources);
    }

    internal static bool HasStandardLaserDiscReadAheadOptions(ParsedCommand command)
        => command.Spec == CliSpecs.LaserDisc
            && command.Spec.Options.All(option =>
                option.Destination is "ntsc" or "start" or "start_fileloc" or "length"
                    or "threads" or "dsp_backend" or "ignoreleadout"
                || (command.GetSource(option.Destination) == ParsedOptionSource.Default
                    && command.Values.TryGetValue(option.Destination, out object? value)
                    && Equals(value, option.DefaultValue)));

    internal static string FormatIppDiagnostic(IppRuntimeInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Intel IPP DSP backend: {info.IppVersion} (target={info.IppTargetCpu}, enabled-features=0x{info.EnabledCpuFeatures:X16}, bridge-abi=0x{info.AbiVersion:X8})");
    }

    internal static string FormatApproxDiagnostic(
        DecodeExecutionOptions executionOptions)
    {
        ArgumentNullException.ThrowIfNull(executionOptions);
        if (executionOptions.DspBackend != DspBackend.ApproxFast
            || executionOptions.ApproxProvider is not { } provider
            || executionOptions.ApproxResampler is not { } resampler
            || executionOptions.ApproxPrecision is not { } precision)
        {
            throw new ArgumentException(
                "Approx diagnostics require a resolved approx-fast execution selection.",
                nameof(executionOptions));
        }

        string selection = executionOptions.ApproxProviderIsExplicit
            ? "explicit"
            : "automatic";
        string precisionDiagnostic = executionOptions.ApproxPrecisionIsExplicit
            || precision == ApproxPrecision.Aggressive
                ? $", precision={ApproxPrecisionParser.ToCommandLineValue(precision)}"
                : string.Empty;
        string message =
            $"Approx-fast DSP backend: contract={ApproximationContract.ForSelection(resampler, precision)}, provider={ApproxProviderParser.ToCommandLineValue(provider)}, resampler={ApproxResamplerParser.ToCommandLineValue(resampler)}{precisionDiagnostic}, selection={selection}, architecture={executionOptions.ApproxProviderProcessArchitecture}.";
        if (executionOptions.ApproxProviderFellBackFromIpp)
        {
            message += " Intel IPP was unavailable before decode initialization"
                + (string.IsNullOrWhiteSpace(executionOptions.ApproxProviderDiagnostic)
                    ? string.Empty
                    : $" ({executionOptions.ApproxProviderDiagnostic})")
                + "; fell back to the managed provider.";
        }
        else if (!executionOptions.ApproxProviderIsExplicit
            && provider == ApproxProvider.Managed
            && !string.IsNullOrWhiteSpace(executionOptions.ApproxProviderDiagnostic))
        {
            message += $" {executionOptions.ApproxProviderDiagnostic}";
        }

        return message;
    }

    private static void ValidateRequiredPositionals(ParsedCommand command)
    {
        if (command.Positionals.Count < 2)
        {
            throw new ArgumentException("the following arguments are required: infile, outfile");
        }
    }

    private static int WriteInputOutputArgumentFailure(ParsedCommand command, TextWriter output)
    {
        bool canUseInput = UpstreamIoArgumentValidator.ValidateInput(command.InputFile, output);
        if (canUseInput)
        {
            _ = UpstreamIoArgumentValidator.ValidateOutput(command.OutputBase, output);
        }

        output.Write(CommandHelpFormatter.Format(command.Spec, command.ProgramName));
        output.WriteLine("Input/output file error");
        output.WriteLine(UpstreamIoArgumentValidator.ValidateInput(command.InputFile, output)
            ? "Input file: OK"
            : $"ERROR: input file '{command.InputFile}' not found");
        output.WriteLine(UpstreamIoArgumentValidator.ValidateOutput(command.OutputBase, output)
            ? "Output file: OK"
            : $"ERROR: output file '{command.OutputBase}' is not writable");
        return 1;
    }

    private static void WriteEarlyCompatibilityWarnings(ParsedCommand command, TextWriter error)
    {
        if (command.Spec == CliSpecs.LaserDisc
            && command.Get<bool>("pal")
            && command.Get<bool>("ntsc_audio_rate"))
        {
            error.WriteLine("WARNING: --ntsc_audio_rate ignored for PAL (audio is already frame-locked at 44100hz)");
        }
    }

    public static void WriteCvbsAgcStatistics(CvbsAgcStatistics? statistics, TextWriter error)
    {
        if (statistics is null)
        {
            return;
        }

        error.WriteLine("Automatic gain control statistics:");
        error.WriteLine(" Lowest detected gain:   " + FormatPythonFloat(statistics.LowestDetectedGain));
        error.WriteLine(" Highest detected gain:  " + FormatPythonFloat(statistics.HighestDetectedGain));
        error.WriteLine(" Lowest used gain:       " + FormatPythonFloat(statistics.LowestUsedGain));
        error.WriteLine(" Highest used gain:      " + FormatPythonFloat(statistics.HighestUsedGain));
    }

    public static void WriteCompletionMessage(int writtenFieldCount, TextWriter error)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(writtenFieldCount);
        error.WriteLine();
        error.WriteLine(writtenFieldCount > 0
            ? "Completed: saving JSON and exiting."
            : "Completed without handling any frames.");
    }

    public static void WriteTerminationMessage(
        DecodeCommandSpec spec,
        TextWriter output,
        TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        TextWriter target = spec.Name == "ld" ? error : output;
        target.WriteLine();
        target.WriteLine("Terminated, saving JSON and exiting");
        target.Flush();
    }

    public static void WriteRuntimeErrorReport(
        ParsedCommand command,
        DecodeFieldReadException exception,
        TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(error);

        Exception cause = exception.InnerException ?? exception;
        error.WriteLine();
        error.WriteLine("ERROR - please paste the following into a bug report:");
        error.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"current sample: {exception.CurrentSampleText}"));
        error.WriteLine($"arguments: {PythonNamespaceFormatter.Format(command)}");
        error.WriteLine($"Exception: {cause.Message}  Traceback:");
        WritePythonStyleTraceback(exception, cause, error);
        error.Flush();
    }

    public static void WriteTestLdfReport(LdTestLdfWriteResult result, TextWriter error)
    {
        if (string.IsNullOrWhiteSpace(result.OutputPath))
        {
            return;
        }

        WriteTestLdfReportStart(result.OutputPath, result.StartSample, result.EndSample, error);
        WriteTestLdfReportCompletion(result, error);
    }

    internal static void WriteTestLdfReportStart(
        string outputPath,
        long startSample,
        long endSample,
        TextWriter error)
    {
        error.WriteLine();
        error.WriteLine($"Writing input samples to {outputPath}...");
        error.WriteLine($"  Start sample: {startSample}");
        error.WriteLine($"  End sample: {endSample}");
    }

    internal static void WriteTestLdfReportCompletion(LdTestLdfWriteResult result, TextWriter error)
    {
        if (result.EndSample <= result.StartSample)
        {
            error.WriteLine("WARNING: No samples to write");
            return;
        }

        if (result.ShortReadSample.HasValue)
        {
            error.WriteLine($"WARNING: Short read at sample {result.ShortReadSample.Value}");
        }

        error.WriteLine($"  Samples written: {result.SamplesWritten}");
        error.WriteLine($"Successfully wrote {result.OutputPath}");
    }

    private static string FormatPythonFloat(double value)
    {
        string formatted = value.ToString("R", CultureInfo.InvariantCulture);
        return formatted.Contains('E', StringComparison.Ordinal)
            ? formatted.Replace('E', 'e')
            : formatted;
    }

    private static void WritePythonStyleTraceback(
        DecodeFieldReadException exception,
        Exception cause,
        TextWriter error)
    {
        StackFrame[] wrapperFrames = new StackTrace(exception, true).GetFrames() ?? [];
        StackFrame[] causeFrames = new StackTrace(cause, true).GetFrames() ?? [];
        IEnumerable<StackFrame> orderedFrames = wrapperFrames.Length == 0
            ? causeFrames.Reverse()
            : wrapperFrames.Reverse().SkipLast(1).Concat(causeFrames.Reverse());

        foreach (StackFrame frame in orderedFrames)
        {
            string methodName = frame.GetMethod()?.Name ?? "<unknown>";
            string fileName = frame.GetFileName()
                ?? frame.GetMethod()?.DeclaringType?.FullName
                ?? "<unknown>";
            error.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  File \"{fileName}\", line {frame.GetFileLineNumber()}, in {methodName}"));
        }
    }

    private static void ValidateSystemSpecificOptions(ParsedCommand command)
    {
        if (command.Spec == CliSpecs.LaserDisc)
        {
            return;
        }

        string system = VideoSystemSelector.Select(command);
        if (command.Spec == CliSpecs.Vhs)
        {
            FormatCatalog.Default.GetTapeParameters(
                system,
                command.Get<string>("tape_format"),
                command.Get<string>("tape_speed"));
        }
        else if (command.Spec == CliSpecs.Cvbs)
        {
            FormatCatalog.Default.GetCvbsParameters(system);
            if (command.Get<bool>("chroma_trap"))
            {
                File.WriteAllText(command.OutputBase + ".log", string.Empty);
                throw new ArgumentException(
                    "ChromaSepClass.__init__() missing 1 required positional argument: 'logger'");
            }

            if (system is not ("PAL" or "NTSC"))
            {
                throw new ArgumentException($"('Unknown video system!', '{system}')");
            }
        }
    }

    private static string? GetSystemConflict(ParsedCommand command)
    {
        bool pal = command.Get<bool>("pal");
        bool ntsc = command.Get<bool>("ntsc");
        if (command.Spec == CliSpecs.LaserDisc)
        {
            bool ntscj = command.Get<bool>("ntscj");
            return pal && (ntsc || ntscj) ? "ERROR: Can only be PAL or NTSC" : null;
        }

        bool palm = command.Get<bool>("palm");
        if (pal && ntsc)
        {
            return "ERROR: Can only be PAL or NTSC";
        }

        if (palm && pal)
        {
            return "ERROR: Can only be PAL-M or PAL";
        }

        return palm && ntsc ? "ERROR: Can only be PAL-M or NTSC" : null;
    }
}
