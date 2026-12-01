using System.Runtime.ExceptionServices;

namespace VHSDecode.Core.Decode;

internal static class TbcFieldWorkerCompletion
{
    internal static TResult Await<TResult>(Task<TResult> task)
    {
        ExceptionDispatchInfo? interruption = null;
        TResult result;
        while (true)
        {
            try
            {
                result = task.GetAwaiter().GetResult();
                break;
            }
            catch (ThreadInterruptedException error) when (!task.IsCompleted)
            {
                interruption ??= ExceptionDispatchInfo.Capture(error);
            }
            catch (Exception) when (interruption is not null)
            {
                interruption.Throw();
                throw;
            }
        }

        interruption?.Throw();
        return result;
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
            catch (ThreadInterruptedException) when (!task.IsCompleted)
            {
                // The worker may still be using a borrowed input or output buffer.
            }
            catch (Exception)
            {
                // The caller handles the primary failure in decode order.
                return;
            }
        }
    }
}
