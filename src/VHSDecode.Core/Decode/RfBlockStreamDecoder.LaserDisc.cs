using System.Numerics;
using System.Runtime.ExceptionServices;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Rf;

namespace VHSDecode.Core.Decode;

public sealed partial class RfBlockStreamDecoder
{
    internal static bool CanUseExactMappedRfSix(
        Stream stream,
        int blockCount,
        int missingBlockCount,
        bool firstMissingBlockSeedSucceeded,
        bool hasDeferredCudaWork)
        => missingBlockCount >= 7 && blockCount <= 64 && stream.CanSeek
            && firstMissingBlockSeedSucceeded && !hasDeferredCudaWork;

    internal sealed class OwnedImmediateLaserDiscFieldReader
    {
        private readonly RfBlockStreamDecoder _owner;
        private CancellationToken? _cudaIppRfFftPreparationToken;
        private StaleRawFlacFallbackSampleLoader? _cudaMappedReadAheadFallback;
        private StaleRawFlacFallbackSampleLoader? _exactRfSixMappedFallback;
        private static readonly ParallelOptions ExactRfSixOptions = new() { MaxDegreeOfParallelism = 6 };
        internal readonly double[] EnvelopeShape;

        internal OwnedImmediateLaserDiscFieldReader(RfBlockStreamDecoder owner, double[] envelopeShape)
        {
            _owner = owner;
            EnvelopeShape = envelopeShape;
        }

        internal ILaserDiscCudaEfm? CudaEfm { get; private set; }

        internal ILaserDiscCudaVideo? CudaVideo { get; private set; }

        internal bool CompactCpuPostFmVideo { get; private set; }

        internal bool CompactRfHighPass { get; private set; }

        internal void EnableCompactRfHighPass()
        {
            if (!CompactCpuPostFmVideo || CudaEfm is not null || CudaVideo is not null
                || !_owner._pipeline.HasLaserDiscEfm || Volatile.Read(ref _owner._hasStartedRead) != 0)
            {
                throw new InvalidOperationException("Compact RF high-pass requires an owned IPP LD EFM reader before its first read.");
            }

            CompactRfHighPass = true;
        }

        internal bool ProjectExactRawDemod { get; private set; }

        internal void EnableExactRawDemodMask()
        {
            if (!ReuseExactLaserDiscS0 || !_owner._pipeline.CanProjectOwnedExactLdRawDemod
                || _owner.WorkerThreads != 4 || _owner.PrefetchBlocks != 0
                || CompactCpuPostFmVideo || CompactRfHighPass || CudaEfm is not null || CudaVideo is not null
                || ProjectExactRawDemod || Volatile.Read(ref _owner._hasStartedRead) != 0)
            {
                throw new InvalidOperationException("A raw demod mask requires an unused private Exact LD reader.");
            }

            ProjectExactRawDemod = true;
        }

        internal void EnableExactMappedRfSix(StaleRawFlacFallbackSampleLoader mappedFallback)
        {
            if (!ProjectExactRawDemod || _exactRfSixMappedFallback is not null
                || Volatile.Read(ref _owner._hasStartedRead) != 0)
            {
                throw new InvalidOperationException("Exact RF width requires an unused projected LD reader.");
            }

            _exactRfSixMappedFallback = mappedFallback;
        }

        internal ParallelOptions? ActiveExactMappedRfSixOptions
            => _exactRfSixMappedFallback?.ActiveMappedReadAhead is not null ? ExactRfSixOptions : null;

        internal bool ReuseExactLaserDiscS0 { get; private set; }

        internal void EnableExactLaserDiscS0ReuseIfSupported()
        {
            if (CudaEfm is not null || CudaVideo is not null || CompactCpuPostFmVideo
                || Volatile.Read(ref _owner._hasStartedRead) != 0)
            {
                throw new InvalidOperationException("CPU Exact LD S0 reuse must be selected before the first RF read.");
            }

            ReuseExactLaserDiscS0 = _owner.WorkerThreads >= 2
                && _owner.BlockLength == LaserDiscEfmScratchHandoff.BlockLength
                && _owner.BlockStride == 31_712 && !_owner._useApproxFloat32FieldPayloads && !_owner._useApproxFloat32Sync
                && _owner._pipeline.CanReuseOwnedExactLaserDiscS0;
        }

        internal void EnableCompactCpuPostFmVideoIfSupported()
        {
            if (CudaEfm is not null || CudaVideo is not null || ReuseExactLaserDiscS0
                || Volatile.Read(ref _owner._hasStartedRead) != 0)
            {
                throw new InvalidOperationException("CPU compact LD video must be selected before the first RF read.");
            }

            CompactCpuPostFmVideo = _owner.WorkerThreads >= 2
                && _owner.BlockLength == LaserDiscEfmScratchHandoff.BlockLength
                && _owner.BlockStride == 31_712 && !_owner._useApproxFloat32FieldPayloads && !_owner._useApproxFloat32Sync
                && _owner._pipeline.CanCompactOwnedLaserDiscPostFmVideo;
        }

        internal void ValidateCompactCpuPostFmVideoWave(RfPipelineBlock[] decodedBlocks, int[] missingBlocks, int missingCount)
        {
            for (int i = 0; i < missingCount; i++)
            {
                RfDemodulatedBlock block = decodedBlocks[missingBlocks[i]].Demodulated;
                if (block.VideoFloat32 is null && block.VideoLowPassFloat32 is null && block.LdVideoBurstFloat32 is null)
                {
                    continue;
                }

                if (block.Video.Length != 0 || block.VideoLowPass.Length != 0 || block.VideoBurst is not null
                    || block.VideoPilot is not null
                    || block.VideoFloat32 is not { Length: LaserDiscEfmScratchHandoff.BlockLength }
                    || block.VideoLowPassFloat32 is not { Length: LaserDiscEfmScratchHandoff.BlockLength }
                    || block.LdVideoBurstFloat32 is not { Length: LaserDiscEfmScratchHandoff.BlockLength }
                    || ReferenceEquals(block.VideoFloat32, block.VideoLowPassFloat32)
                    || ReferenceEquals(block.VideoFloat32, block.LdVideoBurstFloat32)
                    || ReferenceEquals(block.VideoLowPassFloat32, block.LdVideoBurstFloat32))
                {
                    throw new InvalidOperationException("Invalid private LD compact CPU video channels.");
                }
            }
        }

        internal CancellationToken? CudaRfHighPassOverlapToken { get; private set; }

        internal ILaserDiscCudaVideo? AttachCudaVideoIfSupported(
            Func<ILaserDiscCudaVideo> factory, CancellationToken? highPassOverlapToken = null)
        {
            if (CudaVideo is not null || CompactCpuPostFmVideo || ReuseExactLaserDiscS0
                || Volatile.Read(ref _owner._hasStartedRead) != 0)
            {
                throw new InvalidOperationException("CUDA LD video must be attached before the first RF read.");
            }
            if (CudaEfm is null && _owner._pipeline.HasLaserDiscEfm)
            {
                throw new InvalidOperationException("CUDA LD video requires the CUDA EFM provider when EFM is enabled.");
            }

            if (!_owner._pipeline.CanDeferOwnedLaserDiscPostFmVideo
                || _owner._useApproxFloat32FieldPayloads || _owner._useApproxFloat32Sync)
            {
                return null;
            }

            CudaVideo = factory();
            if (highPassOverlapToken.HasValue && CudaVideo is LaserDiscCudaVideo && CudaEfm is null
                && _owner.WorkerThreads == 4 && _owner.BlockLength == BlockLengthForCudaVideo
                && _owner.BlockStride == 31_712 && _owner._pipeline.CanDeferOwnedCudaRfHighPass)
            {
                CudaRfHighPassOverlapToken = highPassOverlapToken;
            }
            return CudaVideo;
        }

        internal void CompleteCudaVideoWave(int[] ordinals, RfPipelineBlock[] decodedBlocks)
            => PublishCudaVideoWave(ordinals, decodedBlocks, DecodeCudaVideoWave(ordinals, decodedBlocks));

        internal LaserDiscCudaVideoChannels[] DecodeCudaVideoWave(int[] ordinals, RfPipelineBlock[] decodedBlocks)
        {
            var rawByBlock = new double[decodedBlocks.Length][];
            foreach (int ordinal in ordinals)
            {
                RfDemodulatedBlock block = decodedBlocks[ordinal].Demodulated;
                if (block.DemodRaw.Length != BlockLengthForCudaVideo
                    || block.Video.Length != 0 || block.VideoLowPass.Length != 0 || RfBlockOutputWindow.HasVideoBurst(block)
                    || block.VideoFloat32 is not null || block.VideoLowPassFloat32 is not null
                    || (CudaEfm is null ? block.Efm is not null : block.Efm is not { Length: BlockLengthForCudaVideo }))
                {
                    throw new InvalidOperationException("CUDA LD video received an invalid deferred RF block.");
                }
                rawByBlock[ordinal] = block.DemodRaw;
            }

            LaserDiscCudaVideoChannels[] channels = CudaVideo!.Process(rawByBlock, ordinals);
            if (channels.Length != ordinals.Length)
            {
                throw new InvalidOperationException("CUDA returned an incomplete LD video wave.");
            }
            foreach (LaserDiscCudaVideoChannels output in channels)
            {
                if (output.Video is not { Length: BlockLengthForCudaVideo }
                    || output.LowPass is not { Length: BlockLengthForCudaVideo }
                    || output.Burst is not { Length: BlockLengthForCudaVideo }
                    || ReferenceEquals(output.Video, output.LowPass) || ReferenceEquals(output.Video, output.Burst)
                    || ReferenceEquals(output.LowPass, output.Burst))
                {
                    throw new InvalidOperationException("CUDA returned invalid LD video channels.");
                }
            }

            return channels;
        }

        internal static void PublishCudaVideoWave(int[] ordinals, RfPipelineBlock[] decodedBlocks,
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

        private const int BlockLengthForCudaVideo = LaserDiscEfmScratchHandoff.BlockLength;

        // The runner owns the accelerator until its last field read has completed.
        internal ILaserDiscCudaEfm AttachCudaEfm(Func<Complex[], ILaserDiscCudaEfm> factory)
        {
            if (CudaEfm is not null || CompactCpuPostFmVideo || ReuseExactLaserDiscS0
                || Volatile.Read(ref _owner._hasStartedRead) != 0
                || _owner.WorkerThreads < 2 || _owner.BlockLength != LaserDiscEfmScratchHandoff.BlockLength
                || _owner._pipeline.LaserDiscCudaEfmFilter is not { } filter)
            {
                throw new NotSupportedException(
                    "LD cuda-fast requires the private parallel RF reader with a 32768-sample EFM filter.");
            }

            CudaEfm = factory(filter);
            return CudaEfm;
        }

        internal bool IsFor(RfBlockStreamDecoder owner) => ReferenceEquals(_owner, owner);

        internal bool CanPrepareCudaEfmIppRfFft =>
            CudaEfm is LaserDiscCudaEfm && CudaVideo is LaserDiscCudaVideo
            && _owner.WorkerThreads == 4 && _owner.PrefetchBlocks == 0
            && _owner.BlockLength == BlockLengthForCudaVideo && _owner.BlockStride == 31_712;

        internal bool UsesCudaEfmIppRfFft => CanPrepareCudaEfmIppRfFft && _owner._pipeline.UsesIppComplexFft;

        internal void PrepareCudaIppRfFftOnFirstRead(
            CancellationToken cancellationToken, StaleRawFlacFallbackSampleLoader? mappedReadAheadFallback = null)
        {
            _owner.GuardOwnedDomain(this);
            if (((CudaRfHighPassOverlapToken is null || mappedReadAheadFallback is not null)
                    && !CanPrepareCudaEfmIppRfFft)
                || CompactCpuPostFmVideo || CompactRfHighPass || ReuseExactLaserDiscS0 || ProjectExactRawDemod
                || Volatile.Read(ref _owner._hasStartedRead) != 0)
            {
                throw new InvalidOperationException("The CUDA LD RF FFT provider must be selected before the first read.");
            }

            _cudaIppRfFftPreparationToken = cancellationToken;
            _cudaMappedReadAheadFallback = mappedReadAheadFallback;
        }

        internal RfDecodedSpanLease? Read(Stream stream, long begin, int length)
        {
            ObjectDisposedException.ThrowIf(_owner._spanBufferPool.IsClosed, _owner);
            _owner.GuardOwnedDomain(this);
            Interlocked.Exchange(ref _owner._hasStartedRead, 1);
            _owner.EnterOrdinaryCacheOperation();
            try
            {
                if (_cudaIppRfFftPreparationToken is { } cancellationToken)
                {
                    _cudaIppRfFftPreparationToken = null;
                    StaleRawFlacFallbackSampleLoader? mappedReadAheadFallback = _cudaMappedReadAheadFallback;
                    _cudaMappedReadAheadFallback = null;
                    if (stream.CanSeek)
                    {
                        _owner._pipeline.EnableCudaIppRfFftIfAvailable(_owner.WorkerThreads, cancellationToken);
                        if (mappedReadAheadFallback is not null && UsesCudaEfmIppRfFft)
                        {
                            // Arm before this stream's first RF load, after the real complement was prepared.
                            mappedReadAheadFallback.EnableMappedReadAhead(cancellationToken);
                        }
                    }
                }

                return _owner.ReadLeasedCore(stream, begin, length, SpanReadPlan.OwnedImmediateLaserDisc(this));
            }
            finally
            {
                _owner.ExitOrdinaryCacheOperation();
            }
        }
    }

    private void CompleteCudaVideoAndHighPassWave(
        OwnedImmediateLaserDiscFieldReader reader,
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
                    results[index] = _pipeline.CompleteDeferredCudaRfHighPass(jobs[ordinals[index]]);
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
            channels = reader.DecodeCudaVideoWave(ordinals, decodedBlocks);
        }
        catch (Exception exception)
        {
            videoFailure = ExceptionDispatchInfo.Capture(exception);
        }

        highPass = FinishCudaVideoAndHighPass(highPassTask, highPass, videoFailure, cancellationToken);
        OwnedImmediateLaserDiscFieldReader.PublishCudaVideoWave(ordinals, decodedBlocks, channels!, highPass);
    }

    internal static double[][] FinishCudaVideoAndHighPass(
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

    private static void CompleteCudaEfmWave(
        short[][] efm, int[] ordinals, RfPipelineBlock[] decodedBlocks)
    {
        if (efm.Length != ordinals.Length)
        {
            throw new InvalidOperationException("CUDA returned an incomplete LD EFM batch.");
        }

        for (int i = 0; i < ordinals.Length; i++)
        {
            int ordinal = ordinals[i];
            RfPipelineBlock block = decodedBlocks[ordinal];
            if (efm[i] is not { Length: LaserDiscEfmScratchHandoff.BlockLength }
                || block.Demodulated.Efm is not null)
            {
                throw new InvalidOperationException("CUDA returned invalid LD EFM block data.");
            }

            // The owned LD path retains RF channels and has no stream buffer lease.
            decodedBlocks[ordinal] = block with { Demodulated = block.Demodulated with { Efm = efm[i] } };
        }
    }
}
