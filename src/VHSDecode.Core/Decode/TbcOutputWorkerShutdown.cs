using System.Runtime.ExceptionServices;

namespace VHSDecode.Core.Decode;

internal static class TbcOutputWorkerShutdown
{
    internal static ExceptionDispatchInfo? Stop(Task workerCompletion, Action signalStop)
    {
        ExceptionDispatchInfo? interruption = null;
        bool signaled = false;
        while (true)
        {
            try
            {
                if (!signaled)
                {
                    signalStop();
                    signaled = true;
                }

                TbcFieldWorkerCompletion.Await(workerCompletion);
                return interruption;
            }
            catch (ThreadInterruptedException exception)
            {
                // Finish the shutdown before the caller releases streams, queues or buffers.
                interruption ??= ExceptionDispatchInfo.Capture(exception);
            }
        }
    }
}
