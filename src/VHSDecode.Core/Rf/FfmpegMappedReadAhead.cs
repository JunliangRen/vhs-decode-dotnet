using System.ComponentModel;
using System.Diagnostics;

namespace VHSDecode.Core.Rf;

// A generation owns its exact pipe, child process and input pump until the
// foreground can release it. A failed or timed-out seek must not open a new one.
internal sealed class FfmpegMappedReadAhead(
    BoundedPcmReadAheadStream output,
    Process? process,
    CancellationTokenSource? inputCancellation,
    Task? inputPump)
{
    private Task<Exception?>? _close;

    internal BoundedPcmReadAheadStream Output => output;
    internal bool IsClosing => _close is not null;
    internal Exception? Close(bool requireCompletion, out bool release)
    {
        release = false;
        output.RequestStop();
        Task<Exception?>? close = _close;
        if (close is null)
        {
            close = _close = Task.Run(() => FinishReadAheadProcessAsync(output, process, inputCancellation, inputPump));
        }
        else if (!requireCompletion && !close.IsCompleted)
        {
            // Disposal after a failed read or finish must preserve the primary
            // result and leave the already-started cleanup in charge.
            return null;
        }

        Exception? failure;
        try
        {
            failure = close.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is TimeoutException or IOException or InvalidOperationException
            or Win32Exception or AggregateException)
        {
            failure = error;
        }

        release = close.IsCompletedSuccessfully && (failure is null || !requireCompletion);
        return failure;
    }

    private static async Task<Exception?> FinishReadAheadProcessAsync(
        BoundedPcmReadAheadStream output, Process? process, CancellationTokenSource? inputCancellation, Task? inputPump)
    {
        Exception? failure = null;
        try
        {
            inputCancellation?.Cancel();
        }
        catch (Exception error) when (error is AggregateException or ObjectDisposedException)
        {
            failure = error;
        }

        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or AggregateException)
        {
            if (!ReadAheadProcessHasExited(process) || error is AggregateException)
            {
                failure ??= error;
                // Tree enumeration can fail even when the direct child still
                // accepts termination. Do not signal another process.
                try
                {
                    if (process is { HasExited: false })
                    {
                        process.Kill();
                    }
                }
                catch (Exception retryError) when (retryError is Win32Exception or InvalidOperationException)
                {
                    // The existing failure records the failed tree stop.
                }
            }
        }

        try
        {
            output.Dispose();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            failure ??= error;
        }

        try
        {
            await output.Producer.ConfigureAwait(false);
            if (inputPump is not null)
            {
                await inputPump.ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or Win32Exception)
        {
            failure ??= error;
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    await WaitForReadAheadProcessExitAsync(process).ConfigureAwait(false);
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException)
                {
                    failure ??= error;
                }

                process.Dispose();
            }

            inputCancellation?.Dispose();
        }

        return failure;
    }

    private static async Task WaitForReadAheadProcessExitAsync(Process process)
    {
        while (true)
        {
            try
            {
                // Keep the original child owned after a foreground timeout.
                // This also drains the old stderr reader before releasing it.
                await process.WaitForExitAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception error) when ((error is Win32Exception or InvalidOperationException)
                && !ReadAheadProcessHasExited(process))
            {
                await Task.Delay(250).ConfigureAwait(false);
            }
        }
    }

    private static bool ReadAheadProcessHasExited(Process? process)
    {
        try
        {
            return process is { HasExited: true };
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
