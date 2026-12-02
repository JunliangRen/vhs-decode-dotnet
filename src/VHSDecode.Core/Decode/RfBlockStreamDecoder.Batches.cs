using System.Numerics;
using System.Runtime.ExceptionServices;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;

namespace VHSDecode.Core.Decode;

public sealed partial class RfBlockStreamDecoder
{
    private readonly record struct StagedVhsBlocks(
        RfPipelineBlock[] Decoded, RfPipelineBlock[] DeferredReleases);

    private bool TryReadSerialBlocks(
        Stream stream,
        RfReadWindow window,
        RfDecodedSpanAssembler output,
        bool compactRfHighPass,
        bool projectRawDemod)
    {
        long firstBlock = window.FirstBlock;
        long lastBlock = window.LastBlock;
        if (_pipeline.RequiresSequentialBlockDecode)
        {
            BlockCache.PruneSequentialBefore(firstBlock);
        }

        List<RfPipelineBlock> deferredReleases = _serialDeferredReleases;
        try
        {
            for (long block = firstBlock; block <= lastBlock; block++)
            {
                if (_pipeline.RequiresSequentialBlockDecode
                    && BlockCache.LastSequentialBlock is { } lastDecoded
                    && block > lastDecoded + 1)
                {
                    for (long warmBlock = lastDecoded + 1; warmBlock < block; warmBlock++)
                    {
                        long warmSample = checked(warmBlock * BlockStride);
                        RfPipelineBlock? warmed = _pipeline.DecodeStreamBlockWithInput(
                            stream,
                            warmSample,
                            BlockLength,
                            ownedOptions: new(
                                EnvelopeShape: _ownedImmediateReader?.EnvelopeShape,
                                CompactRfHighPass: compactRfHighPass,
                                ProjectRawDemod: projectRawDemod));
                        if (warmed is null)
                        {
                            return false;
                        }

                        BlockCache.StoreSequential(warmBlock, warmed);
                    }
                }

                RfPipelineBlock? pipelineBlock;
                if (_pipeline.RequiresSequentialBlockDecode
                    && BlockCache.TryGetSequential(block, out RfPipelineBlock? cachedBlock))
                {
                    pipelineBlock = cachedBlock;
                }
                else if (!_pipeline.RequiresSequentialBlockDecode
                    && TryTakeDecodedBlock(block, out cachedBlock, deferredReleases))
                {
                    pipelineBlock = cachedBlock;
                }
                else
                {
                    _prefetcher.Cancel();
                    long sample = checked(block * BlockStride);
                    pipelineBlock = _pipeline.DecodeStreamBlockWithInput(
                        stream,
                        sample,
                        BlockLength,
                        LaserDiscCompatibilityMtfForBlock(block),
                        ownedOptions: new(
                            EnvelopeShape: _ownedImmediateReader?.EnvelopeShape,
                            CompactRfHighPass: compactRfHighPass,
                            ProjectRawDemod: projectRawDemod));
                    if (pipelineBlock is not null && _pipeline.RequiresSequentialBlockDecode)
                    {
                        BlockCache.StoreSequential(block, pipelineBlock);
                    }
                    else if (pipelineBlock is not null)
                    {
                        BlockCache.StoreDecoded(block, pipelineBlock, deferredReleases);
                    }
                }

                if (pipelineBlock is null)
                {
                    return false;
                }

                output.AppendBlock(pipelineBlock);
                ReleaseDeferredBlocks(deferredReleases);
            }
        }
        finally
        {
            ReleaseDeferredBlocks(deferredReleases);
        }

        return true;
    }

    private bool TryReadParallelBlocks(
        Stream stream,
        RfReadWindow window,
        RfDecodedSpanAssembler output,
        OwnedImmediateLaserDiscFieldReader? ownedReader,
        bool stageVhsPayload,
        out StagedVhsBlocks? staged)
    {
        staged = null;
        int blockCount = checked((int)(window.LastBlock - window.FirstBlock + 1));
        var missingBlocks = new int[blockCount];
        var decodedBlocks = new RfPipelineBlock[blockCount];
        List<RfPipelineBlock> deferredReleases = [];
        int decodedMissingCount = 0;
        int cachedMissingCount = 0;
        try
        {
            if (!TryDecodeMissingBlocks(
                    stream, window.FirstBlock, ownedReader, decodedBlocks, missingBlocks, deferredReleases,
                    out int missingBlockCount, out ParallelOptions? assemblyOptions))
            {
                return false;
            }

            decodedMissingCount = missingBlockCount;
            for (int i = 0; i < missingBlockCount; i++)
            {
                int blockIndex = missingBlocks[i];
                BlockCache.StoreDecoded(
                    window.FirstBlock + blockIndex, decodedBlocks[blockIndex], deferredReleases);
                cachedMissingCount++;
            }

            output.AppendBlocksParallel(decodedBlocks, assemblyOptions!, stageVhsPayload);
            if (stageVhsPayload)
            {
                staged = new StagedVhsBlocks(decodedBlocks, TransferStagedBlocks(decodedBlocks, deferredReleases));
            }

            return true;
        }
        finally
        {
            for (int i = cachedMissingCount; i < decodedMissingCount; i++)
            {
                _pipeline.ReleaseStreamBlock(decodedBlocks[missingBlocks[i]]);
            }

            foreach (RfPipelineBlock block in deferredReleases)
            {
                _pipeline.ReleaseStreamBlock(block);
            }
        }
    }

    private static RfPipelineBlock[] TransferStagedBlocks(
        RfPipelineBlock[] decodedBlocks, List<RfPipelineBlock> deferredReleases)
    {
        if (deferredReleases.Count == 0)
        {
            return [];
        }

        var currentBlocks = new HashSet<RfPipelineBlock>(decodedBlocks, ReferenceEqualityComparer.Instance);
        var heldBlocks = new List<RfPipelineBlock>();
        for (int i = deferredReleases.Count - 1; i >= 0; i--)
        {
            RfPipelineBlock block = deferredReleases[i];
            if (currentBlocks.Contains(block))
            {
                heldBlocks.Add(block);
            }
        }

        // Materialize the transfer before giving up the batch's ownership.
        RfPipelineBlock[] transferred = heldBlocks.ToArray();
        if (transferred.Length == 0)
        {
            return transferred;
        }

        for (int i = deferredReleases.Count - 1; i >= 0; i--)
        {
            if (currentBlocks.Contains(deferredReleases[i]))
            {
                deferredReleases.RemoveAt(i);
            }
        }

        return transferred;
    }

    // Owns prepared inputs and unpublished results until the entire batch succeeds.
    private bool TryDecodeMissingBlocks(
        Stream stream,
        long firstBlock,
        OwnedImmediateLaserDiscFieldReader? ownedReader,
        RfPipelineBlock[] decodedBlocks,
        int[] missingBlocks,
        List<RfPipelineBlock> deferredReleases,
        out int decodedMissingCount,
        out ParallelOptions? parallelOptions)
    {
        int blockCount = decodedBlocks.Length;
        decodedMissingCount = 0;
        bool compactRfHighPass = ownedReader?.CompactRfHighPass == true;
        bool projectRawDemod = ownedReader?.ProjectExactRawDemod == true;
        var preparedInputs = new double[blockCount][];
        int missingBlockCount = 0;
        Complex[]?[]? laserDiscCompatibilityMtf =
            _activeLaserDiscCompatibilityMtf is null
                ? null
                : new Complex[]?[blockCount];
        if (laserDiscCompatibilityMtf is not null)
        {
            for (int i = 0; i < blockCount; i++)
            {
                laserDiscCompatibilityMtf[i] =
                    LaserDiscCompatibilityMtfForBlock(firstBlock + i);
            }
        }

        parallelOptions = null;
        Task<RfPipelineBlock>? seedTask = null;
        Task<short[][]>? efmTask = null;
        int seedBlockIndex = -1;
        ExceptionDispatchInfo? seedFailure = null;
        bool compactPostFmVideo = ownedReader?.CompactCpuPostFmVideo == true;
        bool reuseExactLaserDiscS0 = ownedReader?.ReuseExactLaserDiscS0 == true;
        bool canSeedCpuBlock = DspBackendKernelPolicy.UsesManagedExactSemantics(_pipeline.ActiveDspBackend)
            || (compactPostFmVideo && !_pipeline.HasLaserDiscEfm);
        bool missingBlocksDecoded = false;
        try
        {
            for (int i = 0; i < blockCount; i++)
            {
                long block = firstBlock + i;
                if (TryTakeDecodedBlock(
                        block,
                        out RfPipelineBlock cachedBlock,
                        deferredReleases))
                {
                    decodedBlocks[i] = cachedBlock;
                    continue;
                }

                _prefetcher.Cancel();
                long sample = checked((firstBlock + i) * BlockStride);
                double[]? preparedInput = _pipeline.LoadStreamBlockInput(
                    stream,
                    sample,
                    BlockLength,
                    parallelDecode: true);
                if (preparedInput is null)
                {
                    return false;
                }

                preparedInputs[i] = preparedInput;
                missingBlocks[missingBlockCount++] = i;
                if (missingBlockCount == 1 && i + 1 < blockCount
                    && ownedReader is not null
                    && canSeedCpuBlock
                    && BlockLength == 32_768 && preparedInput.Length == BlockLength
                    && ownedReader.EnvelopeShape.Length == BlockLength)
                {
                    Complex[]? seedMtf = laserDiscCompatibilityMtf?[i];
                    if (seedMtf is null || seedMtf.Length == BlockLength)
                    {
                        double[] seedInput = preparedInput;
                        Complex[]? seedFilter = seedMtf;
                        double[] seedEnvelopeShape = ownedReader.EnvelopeShape;
                        try
                        {
                            seedTask = Task.Run(() => _pipeline.DecodePreparedStreamBlock(
                                seedInput,
                                rfMtfOverride: seedFilter,
                                ownedOptions: new(
                                    EnvelopeShape: seedEnvelopeShape,
                                    CompactPostFmVideo: compactPostFmVideo,
                                    ReuseExactLaserDiscS0: reuseExactLaserDiscS0,
                                    CompactRfHighPass: compactRfHighPass,
                                    ProjectRawDemod: projectRawDemod)));
                            seedBlockIndex = i;
                        }
                        catch (TaskSchedulerException)
                        {
                            // Optional early submission failed. The normal wave still owns this miss.
                        }
                    }
                }
            }

            if (seedTask is not null)
            {
                try
                {
                    TbcFieldWorkerCompletion.Await(seedTask, out decodedBlocks[seedBlockIndex]);
                }
                catch (Exception exception)
                {
                    // Report the fault from its original ordinal only after all reads succeeded.
                    seedFailure = ExceptionDispatchInfo.Capture(exception);
                }

                seedTask = null;
            }

            ILaserDiscCudaEfm? cudaEfm = ownedReader?.CudaEfm;
            int firstCudaOrdinal = seedBlockIndex >= 0 ? 1 : 0;
            int cudaBlockCount = missingBlockCount - firstCudaOrdinal;
            bool deferEfm = seedFailure is null && cudaEfm is not null && cudaBlockCount > 0;
            bool deferPostFmVideo = seedFailure is null && ownedReader?.CudaVideo is not null
                && cudaBlockCount is >= LaserDiscCudaVideo.MinBatchSize and <= LaserDiscCudaVideo.BatchCapacity;
            CancellationToken? highPassToken = deferPostFmVideo && stream.CanSeek
                ? ownedReader!.CudaRfHighPassOverlapToken : null;
            RfDemodulator.DeferredLaserDiscHighPass[]? highPassJobs = highPassToken.HasValue
                ? new RfDemodulator.DeferredLaserDiscHighPass[decodedBlocks.Length] : null;
            int[]? cudaOrdinals = null;
            if (deferEfm || deferPostFmVideo)
            {
                // The first miss may already have been decoded by the CPU seed task.
                int[] ordinals = missingBlocks[firstCudaOrdinal..missingBlockCount];
                cudaOrdinals = ordinals;
                if (deferEfm)
                {
                    efmTask = Task.Run(() => cudaEfm!.Process(preparedInputs, ordinals, ordinals.Length));
                }
            }
            parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(WorkerThreads, blockCount)
            };
            ParallelOptions computeOptions = CanUseExactMappedRfSix(
                    stream, blockCount, missingBlockCount,
                    seedBlockIndex >= 0 && seedBlockIndex == missingBlocks[0] && seedFailure is null,
                    deferEfm || deferPostFmVideo)
                && ownedReader?.ActiveExactMappedRfSixOptions is { } exactRfSixOptions
                    ? exactRfSixOptions : parallelOptions;
            ParallelWithDrain.For(
                0,
                missingBlockCount,
                computeOptions,
                missingIndex =>
                {
                    int blockIndex = missingBlocks[missingIndex];
                    if (blockIndex == seedBlockIndex)
                    {
                        seedFailure?.Throw();
                        return;
                    }

                    decodedBlocks[blockIndex] = _pipeline.DecodePreparedStreamBlock(
                        preparedInputs[blockIndex],
                        rfMtfOverride: laserDiscCompatibilityMtf?[blockIndex],
                        ownedOptions: new(
                            EnvelopeShape: _ownedImmediateReader?.EnvelopeShape,
                            DeferEfm: deferEfm,
                            DeferPostFmVideo: deferPostFmVideo,
                            CompactPostFmVideo: compactPostFmVideo,
                            ReuseExactLaserDiscS0: reuseExactLaserDiscS0,
                            DeferredHighPass: highPassJobs,
                            DeferredHighPassOrdinal: blockIndex,
                            CompactRfHighPass: compactRfHighPass,
                            ProjectRawDemod: projectRawDemod));
                });
            if (efmTask is not null)
            {
                short[][] completedEfm = TbcFieldWorkerCompletion.Await(efmTask);
                efmTask = null;
                CompleteCudaEfmWave(completedEfm, cudaOrdinals!, decodedBlocks);
            }

            if (deferPostFmVideo)
            {
                if (highPassJobs is not null && highPassToken is { } cancellationToken)
                {
                    CompleteCudaVideoAndHighPassWave(
                        ownedReader!, highPassJobs, cudaOrdinals!, decodedBlocks, parallelOptions, cancellationToken);
                }
                else
                {
                    ownedReader!.CompleteCudaVideoWave(cudaOrdinals!, decodedBlocks);
                }
            }

            if (compactPostFmVideo)
            {
                ownedReader!.ValidateCompactCpuPostFmVideoWave(decodedBlocks, missingBlocks, missingBlockCount);
            }

            missingBlocksDecoded = true;
        }
        finally
        {
            if (seedTask is not null)
            {
                try
                {
                    TbcFieldWorkerCompletion.Await(seedTask, out decodedBlocks[seedBlockIndex]);
                }
                catch
                {
                    // A later read failed or returned null. Keep that outcome and observe the seed fault.
                }
            }

            // Retain the primary RF failure, but join CUDA before returning its inputs.
            TbcFieldWorkerCompletion.Drain(efmTask);

            for (int i = 0; i < missingBlockCount; i++)
            {
                _pipeline.ReturnStreamBlockInput(
                    preparedInputs[missingBlocks[i]],
                    parallelDecode: true);
            }

            if (!missingBlocksDecoded)
            {
                for (int i = 0; i < missingBlockCount; i++)
                {
                    RfPipelineBlock? decoded = decodedBlocks[missingBlocks[i]];
                    if (decoded is not null)
                    {
                        _pipeline.ReleaseStreamBlock(decoded);
                    }
                }
            }
        }

        decodedMissingCount = missingBlockCount;
        return true;
    }
}
