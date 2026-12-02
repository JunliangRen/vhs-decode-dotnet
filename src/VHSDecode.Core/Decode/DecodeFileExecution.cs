using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;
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
        DecodeFileExecutionPlan plan,
        TextWriter output,
        DecodeRuntimeReporter runtimeReporter,
        CancellationToken cancellationToken)
    {
        return plan.Route == DecodeFileRoute.NativeCuda
            ? cudaFastRunner.TryDecodeAndWrite(plan.Command, output, cancellationToken)
            : ExecuteManaged(plan, output, runtimeReporter, cancellationToken);
    }

    private TbcFieldSequenceDecodeResult ExecuteManaged(
        DecodeFileExecutionPlan plan,
        TextWriter output,
        DecodeRuntimeReporter runtimeReporter,
        CancellationToken cancellationToken)
    {
        DecodeSession session = OpenManagedSession(plan, output, cancellationToken, out var reader);
        DecodeLaserDiscFileReadPlan.ConfigureReader(plan, session, reader);

        bool cudaVideoOnly = plan.Route == DecodeFileRoute.ManagedLaserDiscCudaVideo;
        using var cuda = plan.UsesCudaLaserDisc ? OpenLaserDiscCuda() : null;
        runtimeReporter.AttachSession(plan.Command, session, plan.Backend);
        var readPlan = DecodeLaserDiscFileReadPlan.Prepare(plan, session, reader, cancellationToken);
        TbcFieldSequenceDecodeEngine engine = reader is null
            ? engineFactory(cancellationToken)
            : TbcFieldSequenceDecodeEngine.CreateForOwnedDefaultImmediateLaserDisc(
                reader, cancellationToken, deferCompletionReport: cudaVideoOnly,
                overlapLaserDiscTail: readPlan.OverlapTail,
                completeCudaMappedReadAhead: cuda?.CompleteMappedReadAhead ?? false,
                overlapExactBufferedCpuTail: readPlan.OverlapExactBufferedCpuTail);

        TbcFieldSequenceDecodeResult result = engine.TryDecodeAndWrite(session);
        return cuda is null ? VerifyVhsCudaResult(result, output) : cuda.VerifyResult(result, output);

        DecodeLaserDiscCudaFileRun OpenLaserDiscCuda()
        {
            reader = DecodeLaserDiscCudaFileRun.RequireReader(session, reader);
            cancellationToken.ThrowIfCancellationRequested();
            var run = new DecodeLaserDiscCudaFileRun(session, reader, cudaVideoOnly);
            try
            {
                run.Attach(plan.Command, output, useDefaultEngine, laserDiscCudaEfmFactory,
                    laserDiscCudaVideoFactory, cancellationToken);
                return run;
            }
            catch
            {
                run.Dispose();
                throw;
            }
        }
    }

    private DecodeSession OpenManagedSession(
        DecodeFileExecutionPlan plan, TextWriter output, CancellationToken cancellationToken,
        out RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader? reader)
    {
        if (plan.Route == DecodeFileRoute.ManagedVhsCuda)
        {
            reader = null;
            CudaFastDecodeRunner.ValidateCurrentCommand(plan.Command);
            _currentVhsCudaFft = CudaFastNativeRuntime.CreateVhsRealFft(
                DecodeSessionFactory.DefaultBlockLength, output, cancellationToken);
            _session = DecodeSessionFactory.CreateForVhsCudaCurrent(plan.ManagedCommand, _currentVhsCudaFft);
            output.WriteLine("CUDA-fast VHS Current: FP64 cuFFT real transforms with managed Current sync, TBC and chroma.");
            return _session;
        }

        reader = null;
        _session = plan.UsesCudaLaserDisc || useDefaultEngine
            ? CreatePrivateDefaultRunnerSession(plan.ManagedCommand, plan.Backend == DspBackend.Exact, out reader)
            : DecodeSessionFactory.Create(plan.ManagedCommand);
        return _session;
    }

    private TbcFieldSequenceDecodeResult VerifyVhsCudaResult(TbcFieldSequenceDecodeResult result, TextWriter output)
    {
        if (!result.Success || _currentVhsCudaFft is null)
            return result;

        long forward = _currentVhsCudaFft.ForwardCalls;
        long inverse = _currentVhsCudaFft.InverseCalls;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"CUDA VHS Current FP64 FFTs: {forward} forward, {inverse} inverse."));
        return result.WrittenFieldCount > 0 && (forward == 0 || inverse == 0)
            ? result with
            {
                Success = false,
                Message = "CUDA-fast VHS Current wrote fields without completing its required GPU FFT stage."
            }
            : result;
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
}
