namespace VHSDecode.Core.Decode;

internal static class TbcFieldWorkerCompletion
{
    internal static TResult Await<TResult>(Task<TResult> task)
    {
        Await(task, out TResult result);
        return result;
    }

    internal static void Await<TResult>(Task<TResult> task, out TResult result)
    {
        result = default!;
        try
        {
            result = task.GetAwaiter().GetResult();
        }
        catch (ThreadInterruptedException)
        {
            Drain(task);
            if (task.IsCompletedSuccessfully)
            {
                // The caller still needs to release a result produced while it was interrupted.
                result = task.GetAwaiter().GetResult();
            }

            throw;
        }
    }

    internal static void Await(Task task)
    {
        try
        {
            task.GetAwaiter().GetResult();
        }
        catch (ThreadInterruptedException)
        {
            Drain(task);
            throw;
        }
    }

    internal static void Drain(Task? task)
    {
        if (task is null)
        {
            return;
        }

        while (true)
        {
            try
            {
                task.GetAwaiter().GetResult();
                return;
            }
            catch (ThreadInterruptedException)
            {
                if (task.IsCompleted)
                {
                    // The worker could have faulted while the caller was interrupted.
                    _ = task.Exception;
                    return;
                }
            }
            catch (Exception)
            {
                // The caller handles the primary failure in decode order.
                return;
            }
        }
    }
}
