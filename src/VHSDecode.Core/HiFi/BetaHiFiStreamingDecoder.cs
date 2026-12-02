namespace VHSDecode.Core.HiFi;

/// <summary>
/// Offline, bounded-memory Beta path. RF windows are independent; the audio
/// detector runs once, in order, across the complete recording. Temporary audio
/// files permit an exact two-pass notch and final common headroom without keeping
/// a whole recording (or its RF) resident in memory.
/// </summary>
internal sealed class BetaHiFiStreamingDecoder
{
    internal HiFiStreamingDecodeResult Decode(
        HiFiDecodeOptions options,
        IHiFiSampleReader input,
        HiFiOutputWriter output,
        TextWriter diagnostics,
        CancellationToken cancellationToken = default,
        Func<TimeSpan>? elapsedProvider = null)
    {
        var decoder = new BetaHiFiRfDecoder(options.InputRateHz,
            Math.Min(options.Threads, 4), options.HeadSwitchingInterpolation,
            options.DropoutCompensation != HiFiConstants.DropoutCompensationDisabled,
            options.DropoutCompensation == HiFiConstants.DropoutCompensationMute);
        var framer = new BetaHiFiBlockFramer(checked((int)options.InputRateHz), input);
        using var reporter = new HiFiProgressReporter(diagnostics, options.InputRateHz,
            BetaHiFiRfGeometry.AudioRate, input.TotalSamples, elapsedProvider, HiFiTerminalProgress.TryCreate(diagnostics));
        using FileStream native = CreateTemporaryFile();
        using FileStream compensated = CreateTemporaryFile();

        BetaHiFiNativeAudioSummary nativeAudio = BetaHiFiNativeAudioPass.Decode(
            decoder, framer, native, reporter, cancellationToken);
        return BetaHiFiAudioOutputPass.Write(
            options, native, compensated, nativeAudio, output, reporter, cancellationToken);
    }

    private static FileStream CreateTemporaryFile()
        => new(Path.Combine(Path.GetTempPath(), "vhsdecode-beta-" + Guid.NewGuid().ToString("N") + ".tmp"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20,
            FileOptions.DeleteOnClose | FileOptions.SequentialScan);
}
