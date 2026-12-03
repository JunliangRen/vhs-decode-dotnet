using System.Numerics;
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
        private PendingCudaFirstRead? _pendingCudaFirstRead;
        private readonly record struct PendingCudaFirstRead(CancellationToken Cancellation, IRfMappedReadAhead? MappedFallback);
        private IRfMappedReadAhead? _exactRfSixMappedFallback;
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

        internal void EnableExactMappedRfSix(IRfMappedReadAhead mappedFallback)
        {
            if (!ProjectExactRawDemod || _exactRfSixMappedFallback is not null
                || Volatile.Read(ref _owner._hasStartedRead) != 0)
            {
                throw new InvalidOperationException("Exact RF width requires an unused projected LD reader.");
            }

            _exactRfSixMappedFallback = mappedFallback;
        }

        internal ParallelOptions? ActiveExactMappedRfSixOptions
            => _exactRfSixMappedFallback?.ActiveCompletion is not null ? ExactRfSixOptions : null;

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
            CancellationToken cancellationToken, IRfMappedReadAhead? mappedReadAheadFallback = null)
        {
            _owner.GuardOwnedDomain(this);
            if (((CudaRfHighPassOverlapToken is null || mappedReadAheadFallback is not null)
                    && !CanPrepareCudaEfmIppRfFft)
                || CompactCpuPostFmVideo || CompactRfHighPass || ReuseExactLaserDiscS0 || ProjectExactRawDemod
                || Volatile.Read(ref _owner._hasStartedRead) != 0)
            {
                throw new InvalidOperationException("The CUDA LD RF FFT provider must be selected before the first read.");
            }

            _pendingCudaFirstRead = new(cancellationToken, mappedReadAheadFallback);
        }

        internal RfDecodedSpanLease? Read(Stream stream, long begin, int length)
        {
            ObjectDisposedException.ThrowIf(_owner._spanBufferPool.IsClosed, _owner);
            _owner.GuardOwnedDomain(this);
            Interlocked.Exchange(ref _owner._hasStartedRead, 1);
            _owner.EnterOrdinaryCacheOperation();
            try
            {
                PrepareCudaFirstRead(stream);

                return _owner.ReadLeasedCore(stream, begin, length, SpanReadPlan.OwnedImmediateLaserDisc(this));
            }
            finally
            {
                _owner.ExitOrdinaryCacheOperation();
            }
        }

        private void PrepareCudaFirstRead(Stream stream)
        {
            if (_pendingCudaFirstRead is not { } preparation)
            {
                return;
            }

            _pendingCudaFirstRead = null;
            if (!stream.CanSeek)
            {
                return;
            }

            _owner._pipeline.EnableCudaIppRfFftIfAvailable(_owner.WorkerThreads, preparation.Cancellation);
            if (preparation.MappedFallback is { } mappedFallback && UsesCudaEfmIppRfFft)
            {
                // Arm before the first RF load, after the CPU RF FFT has been prepared.
                mappedFallback.EnableMappedReadAhead(preparation.Cancellation);
            }
        }
    }
}
