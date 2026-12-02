using System.Collections.Concurrent;

namespace VHSDecode.Core.Dsp;

internal static class ParallelWithDrain
{
    internal static void For(int fromInclusive, int toExclusive, ParallelOptions options, Action<int> body)
    {
        var batch = new Batch<int>(body);
        try
        {
            Parallel.For<Batch<int>?>(
                fromInclusive, toExclusive, options, batch.Enter, Batch<int>.Run, Batch<int>.Exit);
        }
        catch (ThreadInterruptedException)
        {
            batch.CloseAndDrain();
            throw;
        }
    }

    internal static void ForEach<T>(Partitioner<T> partitions, ParallelOptions options, Action<T> body)
    {
        var batch = new Batch<T>(body);
        try
        {
            Parallel.ForEach<T, Batch<T>?>(
                partitions, options, batch.Enter, Batch<T>.Run, Batch<T>.Exit);
        }
        catch (ThreadInterruptedException)
        {
            batch.CloseAndDrain();
            throw;
        }
    }

    internal static void Invoke(ParallelOptions options, Action first, Action second)
    {
        var batch = new ActionPair(first, second);
        try
        {
            Parallel.Invoke(options, batch.RunFirst, batch.RunSecond);
        }
        catch (ThreadInterruptedException)
        {
            batch.CloseAndDrain();
            throw;
        }
    }

    private sealed class Batch<T>(Action<T> body) : DrainableBatch
    {
        // Track each replica once, even when it runs many iterations.
        internal Batch<T>? Enter() => TryEnter() ? this : null;

        internal static Batch<T>? Run(T item, ParallelLoopState _, Batch<T>? active)
        {
            active?.Run(item);
            return active;
        }

        internal static void Exit(Batch<T>? active) => active?.Leave();

        private void Run(T item) => body(item);
    }

    private sealed class ActionPair(Action first, Action second) : DrainableBatch
    {
        internal void RunFirst() => Run(first);

        internal void RunSecond() => Run(second);

        private void Run(Action action)
        {
            if (!TryEnter())
            {
                return;
            }

            try
            {
                action();
            }
            finally
            {
                Leave();
            }
        }
    }

    private abstract class DrainableBatch
    {
        private int _active;
        private int _closed;

        protected bool TryEnter()
        {
            Interlocked.Increment(ref _active);
            if (Volatile.Read(ref _closed) == 0)
            {
                return true;
            }

            Leave();
            return false;
        }

        protected void Leave() => Interlocked.Decrement(ref _active);

        internal void CloseAndDrain()
        {
            // An interrupted parallel join may leave queued workers.
            // Later workers may run, but they must not enter the action.
            Interlocked.Exchange(ref _closed, 1);
            var spin = new SpinWait();
            while (Volatile.Read(ref _active) != 0)
            {
                try
                {
                    spin.SpinOnce();
                }
                catch (ThreadInterruptedException)
                {
                    // Keep waiting for workers that already borrowed the buffers.
                }
            }
        }
    }
}
