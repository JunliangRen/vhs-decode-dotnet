using System.Diagnostics;
using System.Globalization;

namespace VHSDecode.Core.HiFi;

internal sealed class HiFiDecodeSession
{
    private readonly HiFiStreamingDecoder _streamingDecoder;
    private readonly Func<HiFiDecodeOptions, TextWriter, IHiFiSampleReader> _inputFactory;
    private readonly Func<HiFiDecodeOptions, HiFiOutputWriter> _outputFactory;
    private readonly Func<int, IHiFiPreviewSink?> _previewFactory;

    internal HiFiDecodeSession(
        HiFiStreamingDecoder streamingDecoder,
        Func<HiFiDecodeOptions, TextWriter, IHiFiSampleReader> inputFactory,
        Func<HiFiDecodeOptions, HiFiOutputWriter> outputFactory,
        Func<int, IHiFiPreviewSink?>? previewFactory)
    {
        _streamingDecoder = streamingDecoder ?? throw new ArgumentNullException(nameof(streamingDecoder));
        _inputFactory = inputFactory ?? throw new ArgumentNullException(nameof(inputFactory));
        _outputFactory = outputFactory ?? throw new ArgumentNullException(nameof(outputFactory));
        _previewFactory = previewFactory ?? HiFiPreviewSinkFactory.TryCreate;
    }

    internal void Run(HiFiDecodeOptions options, TextWriter output, CancellationToken cancellationToken)
    {
        if (options.BiasGuess)
        {
            HiFiDecodeOptions biasInputOptions = options with { InputFormatOverride = null };
            _ = HiFiBiasEstimator.Measure(
                options,
                () => _inputFactory(biasInputOptions, output),
                output,
                cancellationToken);
            // Release 4.0 workers build their AFE/FM path before receiving the measured standard.
        }

        using IHiFiPreviewSink? previewSink = options.Preview
            ? _previewFactory(options.AudioRateHz)
            : null;
        if (options.Preview && previewSink is null)
        {
            output.WriteLine("Import of sounddevice failed, preview is not available!");
        }

        if (options.GnuRadio)
        {
            output.WriteLine(
                $"Set gnuradio sample rate at {HiFiDecodePlan.FromOptions(options).IfRateHz} Hz, type float");
        }

        var stopwatch = Stopwatch.StartNew();
        output.WriteLine("Starting decode...");
        using IHiFiSampleReader input = _inputFactory(options, output);
        using HiFiOutputWriter audioOutput = _outputFactory(options);
        HiFiStreamingDecodeResult result = _streamingDecoder.Decode(
            options,
            input,
            audioOutput,
            output,
            cancellationToken,
            previewSink,
            () => stopwatch.Elapsed);

        output.WriteLine();
        output.WriteLine("Decode finishing up. Emptying the queue");
        output.WriteLine();
        audioOutput.Complete(result.LeftPeak, result.RightPeak, output);
        stopwatch.Stop();
        long elapsedSeconds = checked((long)Math.Round(
            stopwatch.Elapsed.TotalSeconds,
            MidpointRounding.ToEven));
        output.WriteLine();
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Decode finished, seconds elapsed: {elapsedSeconds}"));
        output.WriteLine("Decode finished successfully");
    }
}
