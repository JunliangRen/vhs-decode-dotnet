using System.Runtime.ExceptionServices;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;

namespace VHSDecode.Core.Decode;

// Lives within one RF batch. Prepared RF inputs remain borrowed until EFM has joined.
internal struct LaserDiscCudaRfWave
{
    private const int BlockLength = LaserDiscEfmScratchHandoff.BlockLength;
    private readonly int[]? _ordinals;
    private readonly ILaserDiscCudaVideo? _video;
    private readonly bool _expectsEfm;
    private readonly CancellationToken? _highPassToken;
    private Task<short[][]>? _efmTask;

    private LaserDiscCudaRfWave(
        int[] ordinals, ILaserDiscCudaVideo? video, Task<short[][]>? efmTask,
        RfDemodulator.DeferredLaserDiscHighPass[]? highPassJobs, CancellationToken? highPassToken)
    {
        _ordinals = ordinals;
        _video = video;
        _efmTask = efmTask;
        _expectsEfm = efmTask is not null;
        HighPassJobs = highPassJobs;
        _highPassToken = highPassToken;
    }

    internal readonly bool DefersEfm => _expectsEfm;
    internal readonly bool DefersVideo => _video is not null;
    internal readonly bool HasDeferredWork => _ordinals is not null;
    internal RfDemodulator.DeferredLaserDiscHighPass[]? HighPassJobs { get; }

    internal static LaserDiscCudaRfWave Start(
        Stream stream,
        ILaserDiscCudaEfm? efm,
        ILaserDiscCudaVideo? video,
        CancellationToken? highPassToken,
        double[][] preparedInputs,
        ReadOnlySpan<int> missingOrdinals,
        bool firstMissWasSeeded,
        bool seedFailed)
    {
        if (seedFailed || (efm is null && video is null))
        {
            return default;
        }

        // The CPU has already finished the first miss if it accepted a seed.
        ReadOnlySpan<int> deferred = firstMissWasSeeded ? missingOrdinals[1..] : missingOrdinals;
        bool deferEfm = efm is not null && !deferred.IsEmpty;
        bool deferVideo = video is not null
            && deferred.Length is >= LaserDiscCudaVideo.MinBatchSize and <= LaserDiscCudaVideo.BatchCapacity;
        if (!deferEfm && !deferVideo)
        {
            return default;
        }

        CancellationToken? overlap = deferVideo && stream.CanSeek ? highPassToken : null;
        RfDemodulator.DeferredLaserDiscHighPass[]? highPassJobs = overlap.HasValue
            ? new RfDemodulator.DeferredLaserDiscHighPass[preparedInputs.Length] : null;
        int[] ordinals = deferred.ToArray();
        Task<short[][]>? efmTask = deferEfm ? StartEfm(efm!, preparedInputs, ordinals) : null;
        return new LaserDiscCudaRfWave(ordinals, deferVideo ? video : null, efmTask, highPassJobs, overlap);
    }

    // The worker closure belongs to a dispatched EFM task.
    private static Task<short[][]> StartEfm(ILaserDiscCudaEfm efm, double[][] preparedInputs, int[] ordinals)
        => Task.Run(() => efm.Process(preparedInputs, ordinals, ordinals.Length));

    internal void CompleteEfm(RfPipelineBlock[] decodedBlocks)
    {
        if (_efmTask is not { } task)
        {
            return;
        }

        short[][] efm = TbcFieldWorkerCompletion.Await(task);
        _efmTask = null;
        int[] ordinals = _ordinals!;
        if (efm.Length != ordinals.Length)
        {
            throw new InvalidOperationException("CUDA returned an incomplete LD EFM batch.");
        }

        for (int i = 0; i < ordinals.Length; i++)
        {
            if (efm[i] is not { Length: BlockLength } || decodedBlocks[ordinals[i]].Demodulated.Efm is not null)
            {
                throw new InvalidOperationException("CUDA returned invalid LD EFM block data.");
            }
        }

        for (int i = 0; i < ordinals.Length; i++)
        {
            int ordinal = ordinals[i];
            RfPipelineBlock block = decodedBlocks[ordinal];
            // The owned LD path retains RF channels and has no stream buffer lease.
            decodedBlocks[ordinal] = block with { Demodulated = block.Demodulated with { Efm = efm[i] } };
        }
    }

    internal void DrainEfm()
    {
        TbcFieldWorkerCompletion.Drain(_efmTask);
        _efmTask = null;
    }

    internal readonly void CompleteVideo(
        RfBlockDecodePipeline pipeline, RfPipelineBlock[] decodedBlocks, ParallelOptions parallelOptions)
    {
        if (_video is not { } video)
        {
            return;
        }

        int[] ordinals = _ordinals!;
        if (HighPassJobs is { } jobs && _highPassToken is { } cancellation)
        {
            CompleteVideoAndHighPass(pipeline, video, jobs, ordinals, decodedBlocks, parallelOptions, cancellation);
            return;
        }

        PublishVideo(ordinals, decodedBlocks, DecodeVideo(video, ordinals, decodedBlocks));
    }

    private readonly LaserDiscCudaVideoChannels[] DecodeVideo(
        ILaserDiscCudaVideo video, int[] ordinals, RfPipelineBlock[] decodedBlocks)
    {
        var rawByBlock = new double[decodedBlocks.Length][];
        foreach (int ordinal in ordinals)
        {
            RfDemodulatedBlock block = decodedBlocks[ordinal].Demodulated;
            if (block.DemodRaw.Length != BlockLength
                || block.Video.Length != 0 || block.VideoLowPass.Length != 0 || RfBlockOutputWindow.HasVideoBurst(block)
                || block.VideoFloat32 is not null || block.VideoLowPassFloat32 is not null
                || (!_expectsEfm ? block.Efm is not null : block.Efm is not { Length: BlockLength }))
            {
                throw new InvalidOperationException("CUDA LD video received an invalid deferred RF block.");
            }
            rawByBlock[ordinal] = block.DemodRaw;
        }

        LaserDiscCudaVideoChannels[] channels = video.Process(rawByBlock, ordinals);
        if (channels.Length != ordinals.Length)
        {
            throw new InvalidOperationException("CUDA returned an incomplete LD video wave.");
        }
        foreach (LaserDiscCudaVideoChannels output in channels)
        {
            if (output.Video is not { Length: BlockLength }
                || output.LowPass is not { Length: BlockLength }
                || output.Burst is not { Length: BlockLength }
                || ReferenceEquals(output.Video, output.LowPass) || ReferenceEquals(output.Video, output.Burst)
                || ReferenceEquals(output.LowPass, output.Burst))
            {
                throw new InvalidOperationException("CUDA returned invalid LD video channels.");
            }
        }

        return channels;
    }

    private static void PublishVideo(int[] ordinals, RfPipelineBlock[] decodedBlocks,
        LaserDiscCudaVideoChannels[] channels, double[][]? highPass = null)
    {
        for (int i = 0; i < ordinals.Length; i++)
        {
            int ordinal = ordinals[i];
            RfPipelineBlock block = decodedBlocks[ordinal];
            LaserDiscCudaVideoChannels output = channels[i];
            RfSamplePrecision.QuantizeToFloat32InPlace(block.Demodulated.DemodRaw);
            decodedBlocks[ordinal] = block with
            {
                Demodulated = block.Demodulated with
                {
                    VideoFloat32 = output.Video,
                    VideoLowPassFloat32 = output.LowPass,
                    LdVideoBurstFloat32 = output.Burst,
                    RfHighPass = highPass is null ? block.Demodulated.RfHighPass : highPass[i]
                }
            };
        }
    }

    private readonly void CompleteVideoAndHighPass(
        RfBlockDecodePipeline pipeline,
        ILaserDiscCudaVideo video,
        RfDemodulator.DeferredLaserDiscHighPass[] jobs,
        int[] ordinals,
        RfPipelineBlock[] decodedBlocks,
        ParallelOptions parallelOptions,
        CancellationToken cancellationToken)
    {
        double[][] ComputeHighPass()
        {
            var results = new double[ordinals.Length][];
            var failures = new ExceptionDispatchInfo?[ordinals.Length];
            ParallelWithDrain.For(0, ordinals.Length, parallelOptions, index =>
            {
                try
                {
                    results[index] = pipeline.CompleteDeferredCudaRfHighPass(jobs[ordinals[index]]);
                }
                catch (Exception exception)
                {
                    failures[index] = ExceptionDispatchInfo.Capture(exception);
                }
            });

            foreach (ExceptionDispatchInfo? failure in failures)
            {
                failure?.Throw();
            }
            return results;
        }

        Task<double[][]>? highPassTask = null;
        double[][]? highPass = null;
        try
        {
            highPassTask = Task.Run(ComputeHighPass);
        }
        catch (TaskSchedulerException)
        {
            highPass = ComputeHighPass();
        }

        LaserDiscCudaVideoChannels[]? channels = null;
        ExceptionDispatchInfo? videoFailure = null;
        try
        {
            channels = DecodeVideo(video, ordinals, decodedBlocks);
        }
        catch (Exception exception)
        {
            videoFailure = ExceptionDispatchInfo.Capture(exception);
        }

        highPass = FinishVideoAndHighPass(highPassTask, highPass, videoFailure, cancellationToken);
        PublishVideo(ordinals, decodedBlocks, channels!, highPass);
    }

    internal static double[][] FinishVideoAndHighPass(
        Task<double[][]>? highPassTask,
        double[][]? inlineHighPass,
        ExceptionDispatchInfo? videoFailure,
        CancellationToken cancellationToken)
    {
        // High-pass precedes CUDA in the serial wave. Drain accepted work before any publication.
        double[][] completed = inlineHighPass ?? TbcFieldWorkerCompletion.Await(highPassTask!);
        videoFailure?.Throw();
        cancellationToken.ThrowIfCancellationRequested();
        return completed;
    }
}
