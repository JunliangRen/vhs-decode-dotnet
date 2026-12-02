using System.Numerics;
using System.Runtime.ExceptionServices;
using static VHSDecode.Core.Dsp.VhsRfAnalyticSignal;

namespace VHSDecode.Core.Dsp;

public sealed partial class RfDemodulator
{
    private void RunParallelVhsInverseStaging(
        VhsRealFftWorkspace workspace,
        Complex[] rfFilteredHalf,
        int spectrumLength,
        int inputLength)
    {
        VhsInverseCompanionScheduler? scheduler =
            _fftWorkspaces.InverseCompanionScheduler;
        if (scheduler is null
            || !scheduler.TryQueue(
                () => CompleteNumpyVhsComplexAnalyticSignal(
                    workspace,
                    inputLength),
                out VhsInverseCompanionWorkItem analyticInverse))
        {
            workspace.Inverse(
                rfFilteredHalf.AsSpan(0, spectrumLength),
                workspace.Real);
            CompleteNumpyVhsComplexAnalyticSignal(workspace, inputLength);
            return;
        }

        CompleteParallelVhsInverseStaging(
            workspace,
            rfFilteredHalf,
            spectrumLength,
            analyticInverse);
    }

    private static void CompleteParallelVhsInverseStaging(
        VhsRealFftWorkspace workspace,
        Complex[] rfFilteredHalf,
        int spectrumLength,
        VhsInverseCompanionWorkItem analyticTransform)
    {
        try
        {
            ExceptionDispatchInfo? realInverseFailure = null;
            try
            {
                workspace.Inverse(
                    rfFilteredHalf.AsSpan(0, spectrumLength),
                    workspace.Real);
            }
            catch (Exception exception)
            {
                realInverseFailure = ExceptionDispatchInfo.Capture(exception);
            }

            try
            {
                analyticTransform.Wait();
            }
            catch when (realInverseFailure is not null)
            {
                // Serial execution would surface the real inverse failure first.
            }

            realInverseFailure?.Throw();
        }
        finally
        {
            analyticTransform.Dispose();
        }
    }

    private static void DrainSpeculativeVhsAnalytic(
        VhsInverseCompanionWorkItem? analyticTransform)
    {
        if (analyticTransform is null)
        {
            return;
        }

        try
        {
            analyticTransform.Wait();
        }
        catch
        {
            // An earlier primary-path failure retains serial exception priority.
        }
        finally
        {
            analyticTransform.Dispose();
        }
    }

    private void RunParallelIppVhsInverseStaging(
        VhsRealFftWorkspace workspace,
        Complex[] rfFilteredHalf,
        int spectrumLength)
    {
        VhsInverseCompanionScheduler? scheduler =
            _fftWorkspaces.InverseCompanionScheduler;
        if (scheduler is null
            || !scheduler.TryQueue(
                () => workspace.InverseCompanion(
                    workspace.HilbertHalf.AsSpan(0, spectrumLength),
                    workspace.Imaginary),
                out VhsInverseCompanionWorkItem analyticInverse))
        {
            workspace.Inverse(
                rfFilteredHalf.AsSpan(0, spectrumLength),
                workspace.Real);
            workspace.InverseCompanion(
                workspace.HilbertHalf.AsSpan(0, spectrumLength),
                workspace.Imaginary);
            return;
        }

        try
        {
            ExceptionDispatchInfo? realInverseFailure = null;
            try
            {
                workspace.Inverse(
                    rfFilteredHalf.AsSpan(0, spectrumLength),
                    workspace.Real);
            }
            catch (Exception exception)
            {
                realInverseFailure = ExceptionDispatchInfo.Capture(exception);
            }

            try
            {
                analyticInverse.Wait();
            }
            catch when (realInverseFailure is not null)
            {
                // Serial execution would surface the real inverse failure first.
            }

            realInverseFailure?.Throw();
        }
        finally
        {
            analyticInverse.Dispose();
        }
    }
}
