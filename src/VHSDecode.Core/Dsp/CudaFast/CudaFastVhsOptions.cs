using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Formats;

namespace VHSDecode.Core.Dsp.CudaFast;

internal static class CudaFastVhsOptions
{
    internal static bool IsCurrentVhsCommand(ParsedCommand command)
        => command.Spec == CliSpecs.Vhs
            && UpstreamBehaviorProfileParser.Parse(command.Get<string>("compat_version")) == UpstreamBehaviorProfile.Current;

    internal static void ValidateCurrentCommand(ParsedCommand command)
    {
        if (!IsCurrentVhsCommand(command))
        {
            throw new ArgumentException("The CUDA VHS FFT route requires --compat-version current.", nameof(command));
        }

        if (command.Get<bool>("preview_server"))
        {
            throw new NotSupportedException("CUDA-fast VHS Current supports file decode only.");
        }

        _ = ResolveProfile(VideoSystemSelector.Select(command));
        string tapeFormat = command.Get<string>("tape_format").ToUpperInvariant();
        if (tapeFormat is not ("VHS" or "SVHS"))
        {
            throw new NotSupportedException("CUDA-fast Current file decode supports VHS and S-VHS tape formats.");
        }

        double inputRate = DecodeSessionFactory.SelectCommonSampleFrequencyMHz(command);
        if (!(Math.Abs(inputRate - FrequencyParser.DddMHz) <= 0.0000005
            || Math.Abs(inputRate - (FrequencyParser.DddMHz / 2.0)) <= 0.0000005))
        {
            throw new NotSupportedException("CUDA-fast Current file decode supports 20 or 40 MSPS RF input.");
        }

        if (command.Get<bool>(CliSpecs.DecodeAt20MspsDestination))
        {
            DecodeSessionFactory.ValidateTwentyMspsVhsMode(command, inputRate, DspBackend.CudaFast);
        }
    }

    internal static CudaFastProfile ResolveProfile(string system)
    {
        return FormatCatalog.NormalizeSystem(system) switch
        {
            "NTSC" => CudaFastProfile.Ntsc,
            "PAL" => CudaFastProfile.Pal,
            string unsupported => throw new NotSupportedException(
                $"'{DspBackendParser.CudaFastValue}' currently implements NTSC and PAL VHS only; system '{unsupported}' was not approximated.")
        };
    }

    internal static CudaFastTapeSpeed ResolveTapeSpeed(string tapeSpeed)
    {
        return FormatCatalog.NormalizeTapeSpeedName(tapeSpeed) switch
        {
            "sp" => CudaFastTapeSpeed.Sp,
            "lp" => CudaFastTapeSpeed.Lp,
            "ep" => CudaFastTapeSpeed.Ep,
            string unsupported => throw new NotSupportedException(
                $"'{DspBackendParser.CudaFastValue}' does not implement VHS tape speed '{unsupported}'.")
        };
    }
}
