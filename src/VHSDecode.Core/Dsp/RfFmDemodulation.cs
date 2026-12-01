using System.Numerics;

namespace VHSDecode.Core.Dsp;

internal sealed class RfFmDemodulation(double sampleRateHz)
{
    internal void ApplyDiffDemodRepairIfPresent(
        double[] demod,
        ReadOnlySpan<Complex> analytic,
        DiffDemodRepairOptions? options,
        RfFmDemodulatorMode fmDemodulatorMode,
        Complex[]? diffedWorkspace,
        double[]? demodDiffedWorkspace = null)
    {
        if (options is null || demod.Length <= 40)
        {
            return;
        }

        bool hasSpike = false;
        for (int i = 20; i < demod.Length - 20; i++)
        {
            if (demod[i] > options.MaxValue)
            {
                hasSpike = true;
                break;
            }
        }

        if (!hasSpike)
        {
            return;
        }

        Complex[] diffed = diffedWorkspace is not null && diffedWorkspace.Length >= analytic.Length
            ? diffedWorkspace
            : new Complex[analytic.Length];
        Span<Complex> activeDiffed = diffed.AsSpan(0, analytic.Length);
        // Descending traversal keeps this safe even if the source and workspace alias.
        for (int i = activeDiffed.Length - 1; i >= 1; i--)
        {
            activeDiffed[i] = analytic[i] - analytic[i - 1];
        }

        activeDiffed[0] = Complex.Zero;
        if (demodDiffedWorkspace is not null
            && demodDiffedWorkspace.Length == activeDiffed.Length
            && !ReferenceEquals(demod, demodDiffedWorkspace))
        {
            DemodulateAnalytic(
                activeDiffed,
                fmDemodulatorMode,
                demodDiffedWorkspace);
            ReplaceSpikes(demod, demodDiffedWorkspace, options.MaxValue);
        }
        else
        {
            double[] demodDiffed = DemodulateAnalytic(activeDiffed, fmDemodulatorMode);
            ReplaceSpikes(demod, demodDiffed, options.MaxValue);
        }
    }

    internal void ApplyApproxDiffDemodRepairIfPresent(
        Span<float> demod,
        Span<float> real,
        Span<float> imaginary,
        DiffDemodRepairOptions? options,
        Span<float> demodDiffed)
    {
        if (options is null || demod.Length <= 40)
        {
            return;
        }

        if (real.Length != demod.Length)
        {
            throw new ArgumentException("Real signal length must match demod length.", nameof(real));
        }

        if (imaginary.Length != demod.Length)
        {
            throw new ArgumentException("Imaginary signal length must match demod length.", nameof(imaginary));
        }

        if (demodDiffed.Length != demod.Length)
        {
            throw new ArgumentException("Diff demod length must match demod length.", nameof(demodDiffed));
        }

        if (demod.Overlaps(demodDiffed))
        {
            throw new ArgumentException("Diff demod scratch must not overlap demod.", nameof(demodDiffed));
        }

        bool hasSpike = false;
        for (int i = 20; i < demod.Length - 20; i++)
        {
            if (demod[i] > options.MaxValue)
            {
                hasSpike = true;
                break;
            }
        }

        if (!hasSpike)
        {
            return;
        }

        // These resident analytic buffers are dead after the initial demodulation.
        // Descending traversal therefore turns them into the Rust-style ediff1d
        // workspaces without another pair of block-sized buffers.
        for (int i = demod.Length - 1; i >= 1; i--)
        {
            real[i] -= real[i - 1];
            imaginary[i] -= imaginary[i - 1];
        }

        real[0] = 0.0f;
        imaginary[0] = 0.0f;
        PortedMath.UnwrapHilbertVhsRustApproximation(
            real,
            imaginary,
            sampleRateHz,
            demodDiffed);
        ReplaceSpikes(demod, demodDiffed, options.MaxValue);
    }

    internal void ApplyDiffDemodRepairIfPresent(
        Span<float> demod,
        ReadOnlySpan<float> real,
        ReadOnlySpan<float> imaginary,
        DiffDemodRepairOptions? options,
        VhsRealFftWorkspace workspace)
    {
        if (options is null || demod.Length <= 40)
        {
            return;
        }

        bool hasSpike = false;
        for (int i = 20; i < demod.Length - 20; i++)
        {
            if (demod[i] > options.MaxValue)
            {
                hasSpike = true;
                break;
            }
        }

        if (!hasSpike)
        {
            return;
        }

        double[] realFloat64 = workspace.Real;
        double[] imaginaryFloat64 = workspace.Imaginary;
        double[] demodFloat64 = workspace.RawEnvelope;
        workspace.WidenApproxTimeDomain(real, realFloat64);
        workspace.WidenApproxTimeDomain(imaginary, imaginaryFloat64);
        workspace.WidenApproxTimeDomain(demod, demodFloat64);
        ApplyDiffDemodRepairIfPresent(
            demodFloat64,
            realFloat64.AsSpan(0, real.Length),
            imaginaryFloat64.AsSpan(0, imaginary.Length),
            options,
            RfFmDemodulatorMode.VhsRustApproximation,
            workspace,
            preserveAnalyticComponents: false);
        workspace.NarrowTimeDomain(demodFloat64, demod);
    }

    internal void ApplyDiffDemodRepairIfPresent(
        double[] demod,
        ReadOnlySpan<double> real,
        ReadOnlySpan<double> imaginary,
        DiffDemodRepairOptions? options,
        RfFmDemodulatorMode fmDemodulatorMode,
        VhsRealFftWorkspace? workspace,
        bool preserveAnalyticComponents)
    {
        if (options is null || demod.Length <= 40)
        {
            return;
        }

        if (imaginary.Length != real.Length)
        {
            throw new ArgumentException("Real and imaginary signals must have matching lengths.", nameof(imaginary));
        }

        bool hasSpike = false;
        for (int i = 20; i < demod.Length - 20; i++)
        {
            if (demod[i] > options.MaxValue)
            {
                hasSpike = true;
                break;
            }
        }

        if (!hasSpike)
        {
            return;
        }

        Complex[]? diffedWorkspace = workspace?.DiffedAnalytic;
        Complex[] diffed = diffedWorkspace is not null && diffedWorkspace.Length >= real.Length
            ? diffedWorkspace
            : new Complex[real.Length];
        Span<Complex> activeDiffed = diffed.AsSpan(0, real.Length);
        for (int i = activeDiffed.Length - 1; i >= 1; i--)
        {
            activeDiffed[i] = new Complex(
                real[i] - real[i - 1],
                imaginary[i] - imaginary[i - 1]);
        }

        activeDiffed[0] = Complex.Zero;
        // RawEnvelope is free after envelope filtering unless compact output owns it.
        // In that compact case, Real is free only when no analytic output will escape.
        double[]? reusableDemodDiffed = workspace is null
            ? null
            : !ReferenceEquals(demod, workspace.RawEnvelope)
                ? workspace.RawEnvelope
                : preserveAnalyticComponents
                    ? null
                    : workspace.Real;
        if (reusableDemodDiffed is not null
            && fmDemodulatorMode == RfFmDemodulatorMode.VhsRustApproximation)
        {
            PortedMath.UnwrapHilbertVhsRustApproximation(
                activeDiffed,
                sampleRateHz,
                reusableDemodDiffed);
            ReplaceSpikes(demod, reusableDemodDiffed, options.MaxValue);
        }
        else
        {
            double[] demodDiffed = DemodulateAnalytic(activeDiffed, fmDemodulatorMode);
            ReplaceSpikes(demod, demodDiffed, options.MaxValue);
        }
    }

    internal double[] DemodulateAnalytic(
        ReadOnlySpan<Complex> analytic,
        RfFmDemodulatorMode mode)
    {
        return mode switch
        {
            RfFmDemodulatorMode.ConjugateProduct =>
                PortedMath.UnwrapHilbertConjugateProduct(analytic, sampleRateHz),
            RfFmDemodulatorMode.VhsRustApproximation =>
                PortedMath.UnwrapHilbertVhsRustApproximation(analytic, sampleRateHz),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
        };
    }

    internal double[] DemodulateAnalytic(
        ReadOnlySpan<double> real,
        ReadOnlySpan<double> imaginary,
        RfFmDemodulatorMode mode)
    {
        return mode switch
        {
            RfFmDemodulatorMode.VhsRustApproximation =>
                PortedMath.UnwrapHilbertVhsRustApproximation(real, imaginary, sampleRateHz),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
        };
    }

    internal void DemodulateAnalytic(
        ReadOnlySpan<Complex> analytic,
        RfFmDemodulatorMode mode,
        double[] output)
    {
        switch (mode)
        {
            case RfFmDemodulatorMode.VhsRustApproximation:
                PortedMath.UnwrapHilbertVhsRustApproximation(
                    analytic,
                    sampleRateHz,
                    output);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
        }
    }

    internal void DemodulateAnalytic(
        ReadOnlySpan<double> real,
        ReadOnlySpan<double> imaginary,
        RfFmDemodulatorMode mode,
        Span<double> output)
    {
        switch (mode)
        {
            case RfFmDemodulatorMode.VhsRustApproximation:
                PortedMath.UnwrapHilbertVhsRustApproximation(
                    real,
                    imaginary,
                    sampleRateHz,
                    output);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
        }
    }

    private static double Max(double[] values, int start, int end)
    {
        double max = double.NegativeInfinity;
        for (int i = start; i < end; i++)
        {
            max = Math.Max(max, values[i]);
        }

        return max;
    }

    private static float Max(ReadOnlySpan<float> values, int start, int end)
    {
        float max = float.NegativeInfinity;
        for (int i = start; i < end; i++)
        {
            if (values[i] > max)
            {
                max = values[i];
            }
        }

        return max;
    }

    internal static void ReplaceSpikes(
        double[] demod,
        double[] demodDiffed,
        double maxValue,
        int replaceStart = 8,
        int replaceEnd = 30)
    {
        if (demod.Length != demodDiffed.Length)
        {
            throw new ArgumentException("Diff demod length doesn't match demod length.", nameof(demodDiffed));
        }

        var toFix = new List<int>();
        for (int i = 0; i < demod.Length; i++)
        {
            if (demod[i] > maxValue)
            {
                toFix.Add(i);
            }
        }

        foreach (int i in toFix)
        {
            int start = Math.Max(i - replaceStart, 0);
            int end = Math.Min(i + replaceEnd, demodDiffed.Length - 1);
            if (start >= end)
            {
                continue;
            }

            if (Max(demodDiffed, start, end) < Max(demod, start, end))
            {
                Array.Copy(demodDiffed, start, demod, start, end - start);
            }
        }
    }

    internal static void ReplaceSpikes(
        Span<float> demod,
        ReadOnlySpan<float> demodDiffed,
        double maxValue,
        int replaceStart = 8,
        int replaceEnd = 30)
    {
        if (demod.Length != demodDiffed.Length)
        {
            throw new ArgumentException("Diff demod length doesn't match demod length.", nameof(demodDiffed));
        }

        var toFix = new List<int>();
        for (int i = 0; i < demod.Length; i++)
        {
            if (demod[i] > maxValue)
            {
                toFix.Add(i);
            }
        }

        foreach (int i in toFix)
        {
            int start = Math.Max(i - replaceStart, 0);
            int end = Math.Min(i + replaceEnd, demodDiffed.Length - 1);
            if (start >= end)
            {
                continue;
            }

            if (Max(demodDiffed, start, end) < Max(demod, start, end))
            {
                demodDiffed.Slice(start, end - start).CopyTo(demod.Slice(start, end - start));
            }
        }
    }
}
