using System.Globalization;
using System.Numerics;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Rf;

namespace VHSDecode.Core.Dsp.CudaFast;

internal readonly record struct CudaFastFileRunPlan(
    CudaFastProfile Profile,
    CudaFastTapeSpeed TapeSpeed,
    double DecodeSampleRateMhz,
    uint DeviceDecimationFactor,
    long SourceStart,
    long AvailableSourceSamples,
    int? RequestedFields,
    bool DecodeAt20Msps)
{
    private static readonly HashSet<string> SupportedExplicitOptions = new(
        StringComparer.Ordinal)
    {
        "dsp_backend",
        "compat_version",
        CliSpecs.DecodeAt20MspsDestination,
        "inputfreq",
        "length",
        "no_resample",
        "ntsc",
        "overwrite",
        "pal",
        "start",
        "start_fileloc",
        "system",
        "tape_format",
        "tape_speed",
        "threads"
    };

    internal static CudaFastFileRunPlan Create(ParsedCommand command)
    {
        ValidatedOptions options = ValidateCommand(command);
        double decodeSampleRateMhz = options.DecodeAt20Msps
            ? FrequencyParser.DddMHz / 2.0
            : FrequencyParser.DddMHz;
        uint deviceDecimationFactor = checked((uint)Math.Round(
            options.SourceSampleRateMhz / decodeSampleRateMhz,
            MidpointRounding.AwayFromZero));
        int nominalFieldSamples = EstimateNominalFieldSampleCount(
            options.Profile, options.SourceSampleRateMhz);
        DecodeRunBounds runBounds = DecodeRunBounds.FromCommand(command, nominalFieldSamples);
        if (!RfInputFile.TryGetCudaPhysicalSampleCount(command.InputFile, out long sourceSampleCount))
        {
            throw new NotSupportedException(
                $"'{DspBackendParser.CudaFastValue}' cannot determine the RF sample count for '{command.InputFile}'. "
                + "The first implementation supports native-rate .ldf/.flac and unpacked .s16/.raw/.r16/.u16/.rf/.s8/.r8/.u8 inputs.");
        }

        long sourceStart = runBounds.StartPosition.ResolveForRead();
        if (sourceStart < 0 || sourceStart >= sourceSampleCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(command),
                $"CUDA-fast start sample {sourceStart} is outside the input's {sourceSampleCount} samples.");
        }

        int? requestedFields = GetExplicitRequestedFieldCount(command, runBounds);
        // The native field limit counts valid fields. Keep all remaining RF available
        // so an invalid leader does not cut the search short.
        return new CudaFastFileRunPlan(
            options.Profile,
            options.TapeSpeed,
            decodeSampleRateMhz,
            deviceDecimationFactor,
            sourceStart,
            sourceSampleCount - sourceStart,
            requestedFields,
            options.DecodeAt20Msps);
    }

    internal static ValidatedOptions ValidateCommand(ParsedCommand command)
    {
        if (CudaFastVhsOptions.IsCurrentVhsCommand(command))
        {
            throw new NotSupportedException("CUDA-fast VHS --compat-version current requires the managed Current file decode path.");
        }

        if (command.Spec != CliSpecs.Vhs)
        {
            throw new NotSupportedException(
                $"'{DspBackendParser.CudaFastValue}' currently supports only the vhs command.");
        }

        foreach ((string destination, ParsedOptionSource source) in command.OptionSources)
        {
            if (source != ParsedOptionSource.Default
                && !SupportedExplicitOptions.Contains(destination))
            {
                OptionSpec? option = command.Spec.Options.FirstOrDefault(
                    candidate => candidate.Destination == destination);
                string displayName = option?.DisplayName ?? destination;
                throw new NotSupportedException(
                    $"'{DspBackendParser.CudaFastValue}' does not implement the explicit {displayName} option; it was not ignored and no CPU fallback was performed.");
            }
        }

        if (!string.Equals(
                command.Get<string>("tape_format"),
                "VHS",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"'{DspBackendParser.CudaFastValue}' currently implements VHS only; tape format '{command.Get<string>("tape_format")}' was not decoded with another profile.");
        }

        CudaFastProfile profile = CudaFastVhsOptions.ResolveProfile(VideoSystemSelector.Select(command));
        CudaFastTapeSpeed tapeSpeed = CudaFastVhsOptions.ResolveTapeSpeed(command.Get<string>("tape_speed"));

        double inputSampleRateMhz = ResolveInputSampleRateMhz(command);
        bool decodeAt20Msps = command.Get<bool>(CliSpecs.DecodeAt20MspsDestination);
        bool supportedInputRate = Math.Abs(inputSampleRateMhz - 40.0) <= 0.0000005
            || decodeAt20Msps
                && Math.Abs(inputSampleRateMhz - 20.0) <= 0.0000005;
        if (!supportedInputRate)
        {
            throw new NotSupportedException(
                decodeAt20Msps
                    ? $"'{DspBackendParser.CudaFastValue}' --decode-at-20msps accepts 40 or native 20 MSPS input only; selected input rate was {inputSampleRateMhz:R} MSPS."
                    : $"'{DspBackendParser.CudaFastValue}' currently accepts native-rate 40 MSPS input only; selected input rate was {inputSampleRateMhz:R} MSPS.");
        }

        return new ValidatedOptions(profile, tapeSpeed, inputSampleRateMhz, decodeAt20Msps);
    }

    private static int? GetExplicitRequestedFieldCount(
        ParsedCommand command,
        DecodeRunBounds runBounds)
    {
        if (command.GetSource("length") == ParsedOptionSource.Default)
        {
            return null;
        }

        BigInteger fields = runBounds.RequestedFieldCount;
        if (fields <= BigInteger.Zero)
        {
            throw new NotSupportedException(
                $"'{DspBackendParser.CudaFastValue}' does not yet emit an empty output for --length 0.");
        }

        if (fields > int.MaxValue)
        {
            throw new NotSupportedException(
                $"'{DspBackendParser.CudaFastValue}' explicit field count exceeds {int.MaxValue}.");
        }

        return (int)fields;
    }

    private static double ResolveInputSampleRateMhz(ParsedCommand command)
    {
        if (!command.Values.TryGetValue("inputfreq", out object? value)
            || value is null)
        {
            return FrequencyParser.DddMHz;
        }

        return Convert.ToDouble(value, CultureInfo.InvariantCulture);
    }

    private static int EstimateNominalFieldSampleCount(
        CudaFastProfile profile,
        double sourceSampleRateMhz)
    {
        double framesPerSecond = profile switch
        {
            CudaFastProfile.Pal => 25.0,
            CudaFastProfile.Ntsc => 30_000.0 / 1_001.0,
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        };
        return checked((int)(
            (sourceSampleRateMhz * 1_000_000.0) / (framesPerSecond * 2.0)) + 1);
    }

    internal readonly record struct ValidatedOptions(
        CudaFastProfile Profile,
        CudaFastTapeSpeed TapeSpeed,
        double SourceSampleRateMhz,
        bool DecodeAt20Msps);
}
