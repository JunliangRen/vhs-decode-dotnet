using System.Collections.Concurrent;
using VHSDecode.Core.Dsp.CudaFast;

namespace VHSDecode.Core.Dsp;

internal sealed class VhsRealFftWorkspacePool : IDisposable
{
    // Bound idle scratch memory independently of the number of active RF workers.
    private const int MaximumRetainedWorkspaces = 16;
    private readonly ConcurrentStack<VhsRealFftWorkspace> _available = new();
    private readonly DspBackend _dspBackend;
    private readonly Func<int, IVhsRealFftPlan> _createFftPlan;
    private readonly bool _useCompanionPlan;
    private readonly ApproxProvider? _approxProvider;
    private readonly IVhsCudaRealFft? _cudaFft;
    private int _retainedCount;
    private int _disposed;

    public VhsRealFftWorkspacePool(
        DspBackend dspBackend,
        Func<int, IVhsRealFftPlan> createFftPlan,
        bool useCompanionPlan,
        ApproxProvider? approxProvider,
        IVhsCudaRealFft? cudaFft)
    {
        _cudaFft = cudaFft;
        _dspBackend = dspBackend;
        _createFftPlan = createFftPlan;
        _useCompanionPlan = useCompanionPlan;
        _approxProvider = approxProvider;
    }

    public VhsRealFftWorkspaceLease Rent(int realLength)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        while (_available.TryPop(out VhsRealFftWorkspace? workspace))
        {
            Interlocked.Decrement(ref _retainedCount);
            if (workspace.RealLength == realLength)
            {
                return new VhsRealFftWorkspaceLease(this, workspace);
            }

            workspace.Dispose();
        }

        return new VhsRealFftWorkspaceLease(
            this,
            new VhsRealFftWorkspace(
                realLength,
                _dspBackend,
                _createFftPlan,
                _useCompanionPlan,
                _approxProvider,
                _cudaFft));
    }

    public void Return(VhsRealFftWorkspace workspace)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            workspace.Dispose();
            return;
        }

        while (true)
        {
            int retained = Volatile.Read(ref _retainedCount);
            if (retained >= MaximumRetainedWorkspaces)
            {
                workspace.Dispose();
                return;
            }

            if (Interlocked.CompareExchange(
                ref _retainedCount,
                retained + 1,
                retained) == retained)
            {
                _available.Push(workspace);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    DrainAvailable();
                }

                return;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        DrainAvailable();
    }

    private void DrainAvailable()
    {
        while (_available.TryPop(out VhsRealFftWorkspace? workspace))
        {
            Interlocked.Decrement(ref _retainedCount);
            workspace.Dispose();
        }
    }
}

internal sealed class VhsRealFftWorkspaceLease : IDisposable
{
    private VhsRealFftWorkspacePool? _owner;
    private VhsRealFftWorkspace? _workspace;

    public VhsRealFftWorkspaceLease(
        VhsRealFftWorkspacePool owner,
        VhsRealFftWorkspace workspace)
    {
        _owner = owner;
        _workspace = workspace;
    }

    public VhsRealFftWorkspace Workspace =>
        _workspace ?? throw new ObjectDisposedException(nameof(VhsRealFftWorkspaceLease));

    public void Dispose()
    {
        VhsRealFftWorkspace? workspace = Interlocked.Exchange(ref _workspace, null);
        if (workspace is not null)
        {
            VhsRealFftWorkspacePool owner = _owner!;
            _owner = null;
            owner.Return(workspace);
        }
    }
}
