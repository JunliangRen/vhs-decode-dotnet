using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Rf;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed class DecodeFileExecution(
    Func<CancellationToken, TbcFieldSequenceDecodeEngine> engineFactory,
    ICudaFastDecodeRunner cudaFastRunner,
    Func<Complex[], TextWriter, CancellationToken, ILaserDiscCudaEfm> laserDiscCudaEfmFactory,
    Func<DecodeFilterSet, TextWriter, CancellationToken, ILaserDiscCudaVideo> laserDiscCudaVideoFactory,
    bool useDefaultEngine) : IDisposable
{
    private DecodeSession? _session;
    private IVhsCudaRealFft? _currentVhsCudaFft;

    internal CvbsAgcStatistics? CvbsStatistics => _session?.TbcRenderer.CvbsAgcStatistics;

    internal TbcFieldSequenceDecodeResult Execute(
        ParsedCommand command,
        TextWriter output,
        DecodeRuntimeReporter runtimeReporter,
        bool cudaFastLaserDisc,
        bool cudaFastLaserDiscVideoOnly,
        CancellationToken cancellationToken)
    {
        DspBackend dspBackend = DspBackendParser.Parse(
            command.Get<string>("dsp_backend"));
        ApproxProviderResolver.EnsureOptionCompatible(
            dspBackend,
            command.GetSource("approx_provider")
                != ParsedOptionSource.Default);
        ApproxResamplerResolver.EnsureOptionCompatible(
            dspBackend,
            command.GetSource("approx_resampler")
                != ParsedOptionSource.Default);
        ApproxPrecisionResolver.EnsureOptionCompatible(
            dspBackend,
            command.GetSource("approx_precision")
                != ParsedOptionSource.Default);
        bool cudaFastVhsCurrent = dspBackend == DspBackend.CudaFast
            && CudaFastDecodeRunner.IsCurrentVhsCommand(command);
        TbcFieldSequenceDecodeResult result;
        if (dspBackend == DspBackend.CudaFast && !cudaFastLaserDisc && !cudaFastVhsCurrent)
        {
            result = cudaFastRunner.TryDecodeAndWrite(
                command,
                output,
                cancellationToken);
        }
        else
        {
            RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader? ownedReader = null;
            ParsedCommand sessionCommand = cudaFastLaserDisc || cudaFastVhsCurrent
                ? CreateManagedCudaComplementCommand(command)
                : command;
            if (cudaFastVhsCurrent)
            {
                CudaFastDecodeRunner.ValidateCurrentCommand(command);
                _currentVhsCudaFft = CudaFastNativeRuntime.CreateVhsRealFft(
                    DecodeSessionFactory.DefaultBlockLength, output, cancellationToken);
                _session = DecodeSessionFactory.CreateForVhsCudaCurrent(sessionCommand, _currentVhsCudaFft);
                output.WriteLine("CUDA-fast VHS Current: FP64 cuFFT real transforms with managed Current sync, TBC and chroma.");
            }
            else
            {
                _session = cudaFastLaserDisc || useDefaultEngine
                    ? CreatePrivateDefaultRunnerSession(sessionCommand, dspBackend == DspBackend.Exact, out ownedReader)
                    : DecodeSessionFactory.Create(sessionCommand);
            }
            // The original requested backend distinguishes CPU Exact from the CUDA complement.
            if (ownedReader is not null && command.Spec == CliSpecs.LaserDisc
                && !command.Get<bool>("preview_server") && _session.System == "NTSC")
            {
                if (dspBackend == DspBackend.IppFast)
                {
                    ownedReader.EnableCompactCpuPostFmVideoIfSupported();
                }
                else if (dspBackend == DspBackend.Exact)
                {
                    ownedReader.EnableExactLaserDiscS0ReuseIfSupported();
                }
            }
            if (cudaFastLaserDisc)
            {
                ownedReader = RequireLaserDiscCudaReader(_session, ownedReader);
                cancellationToken.ThrowIfCancellationRequested();
            }

            using ILaserDiscCudaEfm? cudaEfm = cudaFastLaserDisc && !cudaFastLaserDiscVideoOnly
                ? ownedReader!.AttachCudaEfm(filter => laserDiscCudaEfmFactory(filter, output, cancellationToken))
                : null;
            if (cudaEfm is not null)
            {
                output.WriteLine(cudaEfm.Diagnostic);
            }

            bool requireCudaVideo = cudaFastLaserDiscVideoOnly && !_session.RunBounds.RequestedFieldCount.IsZero;
            bool standardCudaLdOutput = (requireCudaVideo || cudaEfm is LaserDiscCudaEfm)
                && _session.RunBounds.RequestedFieldCount > 100
                && _session.InputFile != "-" && _session.TestLdfOutputPath is null
                && _session.StreamDecoder.WorkerThreads == 4 && _session.ChromaOptions is null
                && _session.ExecutionOptions is
                {
                    SuppressFileOutputs: false, Debug: false, WriteDebugData: false,
                    VerboseVits: false, UseProfiler: false
                }
                && _session.LaserDiscAudioOptions is
                {
                    DecodeAnalogAudio: true, WritePreEfm: false, WriteRfTbc: false, Ac3: false
                };
            bool overlapCudaRfHighPass = requireCudaVideo && standardCudaLdOutput
                && _session.LaserDiscAudioOptions is { DecodeDigitalAudio: false };
            using ILaserDiscCudaVideo? cudaVideo = cudaEfm is not null || requireCudaVideo
                ? ownedReader!.AttachCudaVideoIfSupported(
                    () => laserDiscCudaVideoFactory(_session.Filters, output, cancellationToken),
                    overlapCudaRfHighPass ? cancellationToken : null)
                : null;
            if (requireCudaVideo && cudaVideo is null)
            {
                throw new NotSupportedException(
                    "'cuda-fast' LaserDisc with --noEFM requires compatible NTSC video filters and AVX2/FMA.");
            }
            if (cudaVideo is not null)
            {
                output.WriteLine("CUDA-fast LD video: post-FM filtering in eligible RF batches.");
            }

            bool completeCudaMappedReadAhead = false;
            if (standardCudaLdOutput && useDefaultEngine
                && OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64
                && !command.Get<bool>("lowband")
                && _session.ExecutionOptions.UpstreamBehaviorProfile == UpstreamBehaviorProfile.V040
                && _session.TbcFieldDecoder.CanOverlapOwnedLaserDiscRenderDropout
                && ownedReader is not null
                && (ownedReader.CudaRfHighPassOverlapToken.HasValue
                    || (_session.LaserDiscAudioOptions is { DecodeDigitalAudio: true }
                        && ownedReader.CanPrepareCudaEfmIppRfFft)))
            {
                StaleRawFlacFallbackSampleLoader? cudaMappedFallback = null;
                if (ownedReader.CanPrepareCudaEfmIppRfFft && DecodeRunner.HasStandardLaserDiscReadAheadOptions(command))
                {
                    cudaMappedFallback = StaleRawFlacFallbackSampleLoader.GetMappedFallback(_session.Loader);
                }

                ownedReader.PrepareCudaIppRfFftOnFirstRead(cancellationToken, cudaMappedFallback);
                completeCudaMappedReadAhead = cudaMappedFallback is not null;
            }

            runtimeReporter.AttachSession(command, _session, dspBackend);

            bool overlapLaserDiscTail = ownedReader is not null
                && (dspBackend == DspBackend.Exact
                    || (dspBackend == DspBackend.IppFast && ownedReader.CompactCpuPostFmVideo
                        && _session.Filters.LdEfm is { Length: 32_768 }
                        && _session.Filters.LdAnalogAudio is not null))
                && command.Spec == CliSpecs.LaserDisc
                && _session.System == "NTSC" && _session.InputFile != "-" && _session.TestLdfOutputPath is null
                && _session.DecodeSampleRateHz == 40_000_000.0 && _session.BlockLength == 32_768
                && _session.StreamDecoder.BlockStride == 31_712 && _session.StreamDecoder.WorkerThreads == 4
                && _session.ChromaOptions is null
                && _session.ExecutionOptions is
                {
                    SuppressFileOutputs: false, Debug: false, WriteDebugData: false,
                    VerboseVits: false, UseProfiler: false
                }
                && _session.LaserDiscAudioOptions is
                {
                    DecodeDigitalAudio: true, DecodeAnalogAudio: true,
                    WritePreEfm: false, WriteRfTbc: false, Ac3: false
                };
            if (overlapLaserDiscTail && dspBackend == DspBackend.IppFast
                && _session.RunBounds.RequestedFieldCount > 100
                && _session.DropoutOptions is { Enabled: true, Mode: TbcDropoutDetectionMode.LaserDiscDemod })
            {
                ownedReader!.EnableCompactRfHighPass();
                if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64
                    && _session.ExecutionOptions.UpstreamBehaviorProfile == UpstreamBehaviorProfile.V040
                    && _session.StreamDecoder.PrefetchBlocks == 0
                    && DecodeRunner.HasStandardLaserDiscReadAheadOptions(command))
                {
                    StaleRawFlacFallbackSampleLoader.GetMappedFallback(_session.Loader)
                        ?.EnableMappedReadAhead(cancellationToken);
                }
            }

            if (overlapLaserDiscTail && dspBackend == DspBackend.Exact
                && ownedReader is { ReuseExactLaserDiscS0: true }
                && _session.Pipeline.CanProjectOwnedExactLdRawDemod
                && _session.RunBounds.RequestedFieldCount > 100
                && _session.DropoutOptions is { Enabled: true, Mode: TbcDropoutDetectionMode.LaserDiscDemod })
            {
                ownedReader.EnableExactRawDemodMask();
            }

            bool overlapExactBufferedCpuTail = false;
            if (overlapLaserDiscTail
                && dspBackend == DspBackend.Exact && ownedReader is { ReuseExactLaserDiscS0: true }
                && OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64
                && _session.RunBounds.RequestedFieldCount > 100
                && _session.ExecutionOptions.UpstreamBehaviorProfile == UpstreamBehaviorProfile.V040
                && _session.StreamDecoder.PrefetchBlocks == 0
                && _session.DropoutOptions is { Enabled: true, Mode: TbcDropoutDetectionMode.LaserDiscDemod }
                && DecodeRunner.HasStandardLaserDiscReadAheadOptions(command)
                && StaleRawFlacFallbackSampleLoader.GetMappedFallback(_session.Loader) is { } exactMappedFallback)
            {
                exactMappedFallback.EnableMappedReadAhead(cancellationToken);
                overlapExactBufferedCpuTail = true;
                if (ownedReader.ProjectExactRawDemod)
                {
                    _session.Pipeline.EnableOwnedExactPostDemodPairedInverse();
                    if (_session.ExecutionOptions.RequestedThreads == 6)
                    {
                        ownedReader.EnableExactMappedRfSix(exactMappedFallback);
                    }
                }
            }

            TbcFieldSequenceDecodeEngine engine = ownedReader is null
                ? engineFactory(cancellationToken)
                : TbcFieldSequenceDecodeEngine.CreateForOwnedDefaultImmediateLaserDisc(
                    ownedReader, cancellationToken, deferCompletionReport: cudaFastLaserDiscVideoOnly,
                    overlapLaserDiscTail: overlapLaserDiscTail,
                    completeCudaMappedReadAhead: completeCudaMappedReadAhead,
                    overlapExactBufferedCpuTail: overlapExactBufferedCpuTail);
            result = engine.TryDecodeAndWrite(_session);
            if (cudaFastLaserDiscVideoOnly && result.Success)
            {
                long processedBlocks = cudaVideo?.ProcessedBlocks ?? 0;
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"CUDA LD video blocks: {processedBlocks}"));
                if (requireCudaVideo && processedBlocks == 0)
                {
                    result = result with
                    {
                        Success = false,
                        Message = "CUDA-fast LaserDisc with --noEFM found no eligible RF batch for GPU video."
                    };
                }
            }
            else if (cudaEfm is not null && result.Success)
            {
                long processedBlocks = cudaEfm.ProcessedBlocks;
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
                        $"CUDA LD video blocks: {cudaVideo?.ProcessedBlocks ?? 0}"));
                }
            }
        }

        if (result.Success && _currentVhsCudaFft is not null)
        {
            long forward = _currentVhsCudaFft.ForwardCalls;
            long inverse = _currentVhsCudaFft.InverseCalls;
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"CUDA VHS Current FP64 FFTs: {forward} forward, {inverse} inverse."));
            if (result.WrittenFieldCount > 0 && (forward == 0 || inverse == 0))
            {
                result = result with
                {
                    Success = false,
                    Message = "CUDA-fast VHS Current wrote fields without completing its required GPU FFT stage."
                };
            }
        }

        return result;
    }

    public void Dispose()
    {
        try
        {
            _session?.Dispose();
        }
        finally
        {
            _currentVhsCudaFft?.Dispose();
        }
    }

    // Ordinary construction finishes before enabling the private owned reader.
    internal static DecodeSession CreatePrivateDefaultRunnerSession(
        ParsedCommand command,
        bool isRequestedExact,
        out RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader? ownedReader)
    {
        ownedReader = null;
        bool considerExactRfSix = isRequestedExact && command.Spec == CliSpecs.LaserDisc
            && command.GetSource("threads") == ParsedOptionSource.ExplicitValue
            && command.Get<BigInteger>("threads") == 6 && command.Get<BigInteger>("length") > 50
            && command.GetSource("ignoreleadout") == ParsedOptionSource.Default
            && command.Values.TryGetValue("ignoreleadout", out object? ignoreLeadOut) && ignoreLeadOut is false
            && command.InputFile != "-" && OperatingSystem.IsWindows()
            && RuntimeInformation.ProcessArchitecture == Architecture.X64 && Avx2.IsSupported && Fma.IsSupported
            && DecodeRunner.HasStandardLaserDiscReadAheadOptions(command);
        DecodeSession session = considerExactRfSix
            ? DecodeSessionFactory.CreateForPrivateExactLaserDiscRfSix(command)
            : DecodeSessionFactory.Create(command);
        try
        {
            if (session.Spec.Name == "ld"
                && !session.ExecutionOptions.SuppressFileOutputs
                && session.TbcFieldDecoder.CanOmitEnvelopeForImmediateLaserDiscField)
            {
                ownedReader = session.StreamDecoder.TryCreateOwnedImmediateLaserDiscFieldReader();
            }
            return session;
        }
        catch
        {
            try { session.Dispose(); }
            catch { /* Preserve private setup's primary failure. */ }
            throw;
        }
    }

    private static ParsedCommand CreateManagedCudaComplementCommand(ParsedCommand command)
        => DecodeRunner.WithDspBackend(command, DspBackendParser.ExactValue);

    private static RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader RequireLaserDiscCudaReader(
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
