namespace VHSDecode.Core.HiFi;

internal sealed class Vhs8mmHiFiStreamingDecoder(HiFiBlockDecodeScheduler scheduler)
{
    internal async Task<HiFiStreamingDecodeResult> DecodeAsync(
        HiFiDecodeOptions options,
        IHiFiSampleReader input,
        HiFiOutputWriter output,
        TextWriter diagnostics,
        CancellationToken cancellationToken,
        IHiFiPreviewSink? previewSink,
        Func<TimeSpan>? elapsedProvider)
    {
        HiFiDecodePlan plan = HiFiDecodePlan.FromOptions(options);
        using var progressReporter = new HiFiProgressReporter(
            diagnostics,
            plan.InputRateHz,
            plan.FinalAudioRateHz,
            input.TotalSamples,
            elapsedProvider,
            options.ThreadsInteger > 0 && !options.GnuRadio && !options.Preview && previewSink is null
                ? HiFiTerminalProgress.TryCreate(diagnostics)
                : null);
        if (options.ThreadsInteger <= 0)
        {
            return await WaitWithoutDecoderWorkers(
                options,
                plan,
                input,
                diagnostics,
                progressReporter,
                cancellationToken);
        }

        return await scheduler.RunAsync(
            options, plan, input, output, diagnostics, progressReporter, previewSink, cancellationToken);
    }

    private static async Task<HiFiStreamingDecodeResult> WaitWithoutDecoderWorkers(
        HiFiDecodeOptions options,
        HiFiDecodePlan plan,
        IHiFiSampleReader input,
        TextWriter diagnostics,
        HiFiProgressReporter progressReporter,
        CancellationToken cancellationToken)
    {
        int idleBufferCount = options.ThreadsInteger == 0
            ? 2
            : options.ThreadsInteger == -1
                ? 1
                : 0;
        if (idleBufferCount > 0)
        {
            var framer = new HiFiBlockFramer(plan, input);
            for (int i = 0; i < idleBufferCount; i++)
            {
                HiFiDecodeJob job = framer.ReadNext(cancellationToken)
                    ?? throw new InvalidDataException("HiFi input ended without a terminal block.");
                progressReporter.ReportInput(
                    framer.InputSamplesRead,
                    framer.BlockCount);
                if (job.IsLastBlock)
                {
                    diagnostics.WriteLine();
                    diagnostics.WriteLine("Decode finishing up. Emptying the queue");
                    diagnostics.WriteLine();
                    break;
                }
            }
        }

        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("No HiFi decoder worker became available.");
    }
}
