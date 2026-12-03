using System.Globalization;
using System.Numerics;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Rf;

namespace VHSDecode.Core.Decode;

internal sealed class DecodeLaserDiscCudaFileRun(
    DecodeSession session,
    RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader reader,
    bool videoOnly) : IDisposable
{
    private ILaserDiscCudaEfm? _efm;
    private ILaserDiscCudaVideo? _video;
    private readonly bool _requiresVideo = videoOnly && !session.RunBounds.RequestedFieldCount.IsZero;

    internal bool CompleteMappedReadAhead { get; private set; }

    internal static DecodeLaserDiscCudaFileRun Open(
        DecodeSession session,
        RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader? reader,
        bool videoOnly,
        ParsedCommand command,
        TextWriter output,
        bool useDefaultEngine,
        Func<Complex[], TextWriter, CancellationToken, ILaserDiscCudaEfm> laserDiscCudaEfmFactory,
        Func<DecodeFilterSet, TextWriter, CancellationToken, ILaserDiscCudaVideo> laserDiscCudaVideoFactory,
        CancellationToken cancellationToken)
    {
        var ownedReader = RequireReader(session, reader);
        cancellationToken.ThrowIfCancellationRequested();
        var run = new DecodeLaserDiscCudaFileRun(session, ownedReader, videoOnly);
        try
        {
            run.Attach(command, output, useDefaultEngine, laserDiscCudaEfmFactory,
                laserDiscCudaVideoFactory, cancellationToken);
            return run;
        }
        catch
        {
            try
            {
                run.Dispose();
            }
            catch
            {
                // The startup fault remains primary after both providers are released.
            }
            throw;
        }
    }

    private void Attach(
        ParsedCommand command, TextWriter output, bool useDefaultEngine,
        Func<Complex[], TextWriter, CancellationToken, ILaserDiscCudaEfm> laserDiscCudaEfmFactory,
        Func<DecodeFilterSet, TextWriter, CancellationToken, ILaserDiscCudaVideo> laserDiscCudaVideoFactory,
        CancellationToken cancellationToken)
    {
        _efm = !videoOnly
            ? reader.AttachCudaEfm(filter => laserDiscCudaEfmFactory(filter, output, cancellationToken))
            : null;
        if (_efm is not null)
        {
            output.WriteLine(_efm.Diagnostic);
        }

        var plan = LaserDiscCudaFilePlan.Create(session, _requiresVideo, _efm is LaserDiscCudaEfm);
        _video = _efm is not null || _requiresVideo
            ? reader.AttachCudaVideoIfSupported(
                () => laserDiscCudaVideoFactory(session.Filters, output, cancellationToken),
                plan.OverlapHighPass ? cancellationToken : null)
            : null;
        if (_requiresVideo && _video is null)
        {
            throw new NotSupportedException(
                "'cuda-fast' LaserDisc with --noEFM requires compatible NTSC video filters and AVX2/FMA.");
        }
        if (_video is not null)
        {
            output.WriteLine("CUDA-fast LD video: post-FM filtering in eligible RF batches.");
        }

        if (plan.AllowsFirstReadPreparation(session, command, useDefaultEngine)
            && (reader.CudaRfHighPassOverlapToken.HasValue
                || (session.LaserDiscAudioOptions is { DecodeDigitalAudio: true }
                    && reader.CanPrepareCudaEfmIppRfFft)))
        {
            IRfMappedReadAhead? cudaMappedFallback = null;
            if (reader.CanPrepareCudaEfmIppRfFft && DecodeRunner.HasStandardLaserDiscReadAheadOptions(command))
            {
                cudaMappedFallback = session.MappedReadAhead;
            }

            reader.PrepareCudaIppRfFftOnFirstRead(cancellationToken, cudaMappedFallback);
            CompleteMappedReadAhead = cudaMappedFallback is not null;
        }
    }

    internal TbcFieldSequenceDecodeResult VerifyResult(TbcFieldSequenceDecodeResult result, TextWriter output)
    {
        if (videoOnly && result.Success)
        {
            long processedBlocks = _video?.ProcessedBlocks ?? 0;
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"CUDA LD video blocks: {processedBlocks}"));
            if (_requiresVideo && processedBlocks == 0)
            {
                result = result with
                {
                    Success = false,
                    Message = "CUDA-fast LaserDisc with --noEFM found no eligible RF batch for GPU video."
                };
            }
        }
        else if (_efm is not null && result.Success)
        {
            long processedBlocks = _efm.ProcessedBlocks;
            if (result.WrittenFieldCount > 0 && processedBlocks == 0)
            {
                result = result with
                {
                    Success = false,
                    Message = "CUDA-fast LaserDisc wrote fields without processing any EFM blocks on the GPU."
                };
            }
            else
            {
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"CUDA LD EFM blocks: {processedBlocks}"));
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"CUDA LD video blocks: {_video?.ProcessedBlocks ?? 0}"));
            }
        }

        return result;
    }

    public void Dispose()
    {
        try
        {
            _video?.Dispose();
        }
        finally
        {
            _efm?.Dispose();
        }
    }

    private static RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader RequireReader(
        DecodeSession session,
        RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader? ownedReader)
    {
        if (session.System != "NTSC"
            || session.DecodeSampleRateHz != 40_000_000.0
            || session.StreamDecoder.BlockLength != 32_768
            || session.StreamDecoder.BlockStride != 31_712
            || session.StreamDecoder.WorkerThreads < 2
            || ownedReader is null)
        {
            throw new NotSupportedException(
                "'cuda-fast' LaserDisc requires the NTSC 40 MSPS immediate field path with at least two RF worker threads.");
        }

        return ownedReader;
    }
}
