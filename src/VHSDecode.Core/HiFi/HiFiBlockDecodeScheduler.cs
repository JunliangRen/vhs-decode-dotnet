using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace VHSDecode.Core.HiFi;

internal sealed record HiFiDecodeBlockResult(
    int BlockNumber,
    HiFiDecodedBlock Decoded);

internal sealed class HiFiBlockDecodeScheduler(
    Func<HiFiDecodeOptions, Action<float[]>?, IHiFiBlockDecoder> decoderFactory)
{
    internal async Task<HiFiStreamingDecodeResult> RunAsync(
        HiFiDecodeOptions options,
        HiFiDecodePlan plan,
        IHiFiSampleReader input,
        HiFiOutputWriter output,
        TextWriter diagnostics,
        HiFiProgressReporter progressReporter,
        IHiFiPreviewSink? previewSink,
        CancellationToken cancellationToken)
    {
        int workerCount = options.GnuRadio ? 1 : options.Threads;
        var jobs = Channel.CreateBounded<HiFiDecodeJob>(new BoundedChannelOptions(workerCount + 2)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true,
            SingleReader = workerCount == 1
        });
        var results = Channel.CreateBounded<HiFiDecodeBlockResult>(new BoundedChannelOptions(
            workerCount + 2)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = workerCount == 1,
            SingleReader = true
        });
        using var stopSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken stopToken = stopSource.Token;

        var framer = new HiFiBlockFramer(plan, input);
        var orderedAudio = new HiFiOrderedAudioWriter(
            options, plan, output, progressReporter, framer, previewSink);
        // Fill the bounded queues concurrently only for ordinary file decode.
        bool startConcurrently = !options.AutoFineTune && !options.GnuRadio
            && !options.Preview && previewSink is null
            && SynchronizationContext.Current is null && TaskScheduler.Current == TaskScheduler.Default;
        Task producer = ProduceBlocks(
            framer,
            jobs.Writer,
            progressReporter,
            stopSource,
            stopToken,
            startConcurrently);
        Func<bool>? canPairBlocks = previewSink is null ? orderedAudio.HasWrittenFirstBlock : null;
        Task[] workers = Enumerable.Range(0, workerCount)
            .Select(_ => DecodeBlocks(
                options,
                jobs.Reader,
                results.Writer,
                diagnostics,
                stopSource,
                stopToken,
                canPairBlocks,
                startConcurrently))
            .ToArray();
        Task resultCompletion = CompleteResults(workers, results.Writer, stopSource);

        try
        {
            await foreach (HiFiDecodeBlockResult result in results.Reader.ReadAllAsync(stopToken))
            {
                orderedAudio.Publish(result, stopToken);
            }

            await producer;
            await resultCompletion;
        }
        catch (Exception exception)
        {
            stopSource.Cancel();
            await ObserveFailure(producer);
            await ObserveFailure(resultCompletion);
            Exception? primaryFailure = PrimaryFailure(producer, workers);
            if (primaryFailure is not null
                && (exception is OperationCanceledException or ChannelClosedException))
            {
                ExceptionDispatchInfo.Capture(primaryFailure).Throw();
            }

            throw;
        }

        return orderedAudio.Complete();
    }

    private static async Task ProduceBlocks(
        HiFiBlockFramer framer,
        ChannelWriter<HiFiDecodeJob> writer,
        HiFiProgressReporter progressReporter,
        CancellationTokenSource stopSource,
        CancellationToken cancellationToken,
        bool startConcurrently)
    {
        if (startConcurrently)
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }

        Exception? failure = null;
        try
        {
            while (framer.ReadNext(cancellationToken) is { } job)
            {
                await writer.WriteAsync(job, cancellationToken);
                progressReporter.ReportInput(
                    framer.InputSamplesRead,
                    framer.BlockCount);
                if (job.IsLastBlock)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            stopSource.Cancel();
            throw;
        }
        finally
        {
            writer.TryComplete(failure);
        }
    }

    private async Task DecodeBlocks(
        HiFiDecodeOptions options,
        ChannelReader<HiFiDecodeJob> reader,
        ChannelWriter<HiFiDecodeBlockResult> writer,
        TextWriter diagnostics,
        CancellationTokenSource stopSource,
        CancellationToken cancellationToken,
        Func<bool>? canPairBlocks,
        bool startConcurrently)
    {
        if (startConcurrently)
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }

        try
        {
            using var gnuRadioSink = options.GnuRadio
                ? new HiFiGnuRadioSink(diagnostics, cancellationToken)
                : null;
            Action<float[]>? gnuRadioCallback = gnuRadioSink is null
                ? null
                : gnuRadioSink.Send;
            using IHiFiBlockDecoder decoder = decoderFactory(
                options,
                gnuRadioCallback);
            IHiFiStereoPairDecoder? pairDecoder = canPairBlocks is not null
                && decoder is IHiFiStereoPairDecoder { CanDecodeStereoPairs: true } stereo
                ? stereo : null;
            await foreach (HiFiDecodeJob job in reader.ReadAllAsync(cancellationToken))
            {
                // Pair only after output starts, and only with a job already queued.
                if (pairDecoder is not null && !job.IsLastBlock && canPairBlocks!()
                    && reader.TryRead(out HiFiDecodeJob? next))
                {
                    if (!next.IsLastBlock
                        && pairDecoder.TryDecodeStereoPair(job.Samples, next.Samples) is { } pair)
                    {
                        await WriteResult(job, pair.First);
                        await WriteResult(next, pair.Second);
                    }
                    else
                    {
                        await WriteResult(job, decoder.Decode(job.Samples));
                        await WriteResult(next, decoder.Decode(next.Samples));
                    }

                    continue;
                }

                await WriteResult(job, decoder.Decode(job.Samples));
            }

            ValueTask WriteResult(HiFiDecodeJob job, HiFiDecodedBlock decoded)
                => writer.WriteAsync(
                    new HiFiDecodeBlockResult(job.BlockNumber, HiFiDecodedBlockTrimmer.Trim(decoded, decoder.Plan, job)),
                    cancellationToken);
        }
        catch
        {
            stopSource.Cancel();
            throw;
        }
    }

    private static async Task CompleteResults(
        IReadOnlyList<Task> workers,
        ChannelWriter<HiFiDecodeBlockResult> writer,
        CancellationTokenSource stopSource)
    {
        Exception? failure = null;
        try
        {
            await Task.WhenAll(workers);
        }
        catch (Exception ex)
        {
            failure = ex;
            stopSource.Cancel();
        }
        finally
        {
            writer.TryComplete(failure);
        }
    }

    private static async Task ObserveFailure(Task task)
    {
        try
        {
            await task;
        }
        catch
        {
        }
    }

    private static Exception? PrimaryFailure(Task producer, IEnumerable<Task> workers)
    {
        IEnumerable<Task> tasks = new[] { producer }.Concat(workers);
        foreach (Task task in tasks)
        {
            Exception? failure = task.Exception?
                .Flatten()
                .InnerExceptions
                .FirstOrDefault(exception => exception is not OperationCanceledException);
            if (failure is not null)
            {
                return failure;
            }
        }

        return null;
    }
}
