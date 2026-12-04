using System.Numerics;

namespace VHSDecode.Core.Dsp;

internal sealed class ComplexFft64Pool(DspBackend backend, Func<int, IComplexFft64Plan> createPlan) : IDisposable
{
    private const int MaximumRetainedContexts = 32;
    private readonly object _sync = new();
    private readonly Dictionary<int, Stack<IComplexFft64Plan>> _available = [];
    private int _retainedContextCount;
    private bool _disposed;

    internal DspBackend Backend { get; } = backend;

    internal static ComplexFft64Pool CreatePrepared(
        DspBackend backend, Func<int, IComplexFft64Plan> createPlan,
        ReadOnlySpan<int> lengths, int contextsPerLength, CancellationToken cancellationToken)
    {
        var pool = new ComplexFft64Pool(backend, createPlan);
        try
        {
            foreach (int length in lengths)
            {
                var contexts = new Stack<IComplexFft64Plan>(contextsPerLength);
                pool._available.Add(length, contexts);
                for (int i = 0; i < contextsPerLength; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    contexts.Push(createPlan(length));
                    pool._retainedContextCount++;
                }
            }
            return pool;
        }
        catch
        {
            pool.Dispose();
            throw;
        }
    }

    internal int RetainedContextCount
    {
        get
        {
            lock (_sync)
            {
                return _retainedContextCount;
            }
        }
    }

    internal void Forward(ReadOnlySpan<Complex> input, Span<Complex> output)
    {
        using Lease lease = Rent(input.Length);
        lease.Context.Forward(input, output);
    }

    internal void Inverse(ReadOnlySpan<Complex> input, Span<Complex> output)
    {
        using Lease lease = Rent(input.Length);
        lease.Context.Inverse(input, output);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (Stack<IComplexFft64Plan> contexts in _available.Values)
            {
                while (contexts.TryPop(out IComplexFft64Plan? context))
                {
                    context.Dispose();
                }
            }

            _available.Clear();
            _retainedContextCount = 0;
        }
    }

    private Lease Rent(int length)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_available.TryGetValue(length, out Stack<IComplexFft64Plan>? contexts)
                && contexts.TryPop(out IComplexFft64Plan? context))
            {
                _retainedContextCount--;
                return new Lease(this, context);
            }
        }

        return new Lease(this, createPlan(length));
    }

    private void Return(IComplexFft64Plan context)
    {
        lock (_sync)
        {
            if (!_disposed && _retainedContextCount < MaximumRetainedContexts)
            {
                if (!_available.TryGetValue(context.Length, out Stack<IComplexFft64Plan>? contexts))
                {
                    contexts = new Stack<IComplexFft64Plan>();
                    _available.Add(context.Length, contexts);
                }

                contexts.Push(context);
                _retainedContextCount++;
                return;
            }
        }

        context.Dispose();
    }

    private sealed class Lease(ComplexFft64Pool owner, IComplexFft64Plan context) : IDisposable
    {
        private ComplexFft64Pool? _owner = owner;

        internal IComplexFft64Plan Context { get; } = context;

        public void Dispose()
        {
            ComplexFft64Pool? activeOwner = Interlocked.Exchange(ref _owner, null);
            activeOwner?.Return(Context);
        }
    }
}
