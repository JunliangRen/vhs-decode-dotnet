using System.Numerics;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Dsp.Ipp;
using VhsInverseCompanionScheduler = VHSDecode.Core.Dsp.RfDemodulator.VhsInverseCompanionScheduler;

namespace VHSDecode.Core.Dsp;

internal sealed class RfDemodulatorFftWorkspaces : IDisposable
{
    private readonly VhsRealFftWorkspacePool _vhsRealFftWorkspacePool;
    private IppComplexFft64Pool? _ippComplexFftPool;
    private readonly Lazy<VhsInverseCompanionScheduler?>? _vhsInverseCompanionScheduler;
    private readonly int _vhsInverseCompanionWorkerThreads;
    private int _disposed;

    internal RfDemodulatorFftWorkspaces(
        DspBackend dspBackend,
        bool parallelizeVhsInverseStaging,
        int vhsInverseCompanionWorkerThreads,
        ApproxProvider? effectiveApproxProvider,
        IVhsCudaRealFft? vhsCudaFft,
        Func<int, IVhsRealFftPlan>? vhsRealFftPlanFactory)
    {
        if (DspBackendKernelPolicy.UsesIpp(dspBackend, effectiveApproxProvider))
        {
            _ = IppRuntime.RequireAvailable();
        }

        if (dspBackend == DspBackend.IppFast)
        {
            _ippComplexFftPool = new IppComplexFft64Pool();
        }

        ParallelizesVhsInverseStaging = parallelizeVhsInverseStaging;
        Func<int, IVhsRealFftPlan> createFftPlan = vhsRealFftPlanFactory ?? (dspBackend switch
        {
            DspBackend.IppFast => VhsRealFftPlans.CreateIpp,
            DspBackend.VdspFast => length => new VdspVhsRealFftPlan(length),
            DspBackend.ArmPlFast => length => new ArmPlVhsRealFftPlan(length),
            _ => VhsRealFftPlans.CreateManaged
        });
        _vhsRealFftWorkspacePool = new VhsRealFftWorkspacePool(
            dspBackend,
            createFftPlan,
            useCompanionPlan: dspBackend == DspBackend.IppFast && parallelizeVhsInverseStaging,
            effectiveApproxProvider,
            vhsCudaFft);
        _vhsInverseCompanionWorkerThreads = parallelizeVhsInverseStaging
            ? vhsInverseCompanionWorkerThreads
            : 0;
        _vhsInverseCompanionScheduler = parallelizeVhsInverseStaging
            ? new Lazy<VhsInverseCompanionScheduler?>(
                () => VhsInverseCompanionScheduler.TryCreate(
                    vhsInverseCompanionWorkerThreads),
                LazyThreadSafetyMode.ExecutionAndPublication)
            : null;
    }

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal VhsRealFftWorkspaceLease RentVhs(int length) => _vhsRealFftWorkspacePool.Rent(length);

    internal VhsInverseCompanionScheduler? InverseCompanionScheduler => _vhsInverseCompanionScheduler?.Value;

    internal bool ParallelizesVhsInverseStaging { get; }

    internal int VhsInverseCompanionWorkerThreads =>
        _vhsInverseCompanionScheduler is { IsValueCreated: true }
            ? _vhsInverseCompanionScheduler.Value?.WorkerCount ?? 0
            : _vhsInverseCompanionWorkerThreads;

    internal bool IsVhsInverseCompanionSchedulerCreated =>
        _vhsInverseCompanionScheduler is { IsValueCreated: true }
            && _vhsInverseCompanionScheduler.Value is not null;

    internal bool UsesIppComplexFft => _ippComplexFftPool is not null;

    internal void TryEnableIppComplexFft(
        int blockLength, int audioFftLength, int workerThreads, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IppRuntime.TryProbe(out _))
        {
            try
            {
                _ippComplexFftPool = IppComplexFft64Pool.CreatePrepared(
                    [blockLength, audioFftLength], workerThreads, cancellationToken);
            }
            catch (Exception exception) when (exception is IppBackendUnavailableException
                || exception is IppNativeException
                {
                    Operation: "cfft64_create",
                    StatusCode: IppStatus.UnsupportedLength or IppStatus.UnsupportedCpu
                })
            {
                // Optional IPP setup could not complete. The first RF read still uses DUCC.
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    internal Complex[] ForwardLaserDiscFullSpectrum(ReadOnlySpan<double> input)
    {
        if (_ippComplexFftPool is null)
        {
            return PocketFftComplex.ForwardDuccRealFull(input);
        }

        Complex[] output = IppComplexInputStager.Create(input);
        _ippComplexFftPool.Forward(output, output);
        return output;
    }

    internal Complex[] InverseLaserDiscFullSpectrum(
        ReadOnlySpan<Complex> input,
        bool useDuccExact = true)
    {
        if (_ippComplexFftPool is null)
        {
            return useDuccExact
                ? PocketFftComplex.InverseDucc(input)
                : PocketFftComplex.Inverse(input);
        }

        var output = new Complex[input.Length];
        _ippComplexFftPool.Inverse(input, output);
        return output;
    }

    internal void InverseLaserDiscFullSpectrumInPlace(
        Complex[] values,
        bool useDuccExact = true)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (_ippComplexFftPool is null)
        {
            if (useDuccExact)
            {
                PocketFftComplex.InverseDuccInPlace(values);
            }
            else
            {
                PocketFftComplex.Inverse(values, values);
            }
            return;
        }

        _ippComplexFftPool.Inverse(values, values);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                if (_vhsInverseCompanionScheduler is { IsValueCreated: true })
                {
                    _vhsInverseCompanionScheduler.Value?.Dispose();
                }
            }
            finally
            {
                try
                {
                    _ippComplexFftPool?.Dispose();
                }
                finally
                {
                    _vhsRealFftWorkspacePool.Dispose();
                }
            }
        }
    }
}
