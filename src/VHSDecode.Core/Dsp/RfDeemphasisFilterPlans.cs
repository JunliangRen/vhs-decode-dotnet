using System.Numerics;

namespace VHSDecode.Core.Dsp;

internal sealed class RfDeemphasisFilterPlans(double sampleRateHz)
{
    private sealed record DeemphasisFilterPlan<TKey>(
        int Length,
        TKey Key,
        Complex[] HighPass);

    private readonly record struct SubDeemphasisFilterKey(
        double HighPassHz,
        double? BandPassUpperHz,
        int Order);

    private readonly object _nonlinearDeemphasisFilterPlanLock = new();
    private readonly object _subDeemphasisFilterPlanLock = new();
    private DeemphasisFilterPlan<NonlinearDeemphasisOptions>? _nonlinearDeemphasisFilterPlan;
    private DeemphasisFilterPlan<SubDeemphasisFilterKey>? _subDeemphasisFilterPlan;
    private int _nonlinearDeemphasisFilterPlanBuildCount;
    private int _subDeemphasisFilterPlanBuildCount;

    internal int NonlinearDeemphasisFilterPlanBuildCount =>
        Volatile.Read(ref _nonlinearDeemphasisFilterPlanBuildCount);

    internal int SubDeemphasisFilterPlanBuildCount =>
        Volatile.Read(ref _subDeemphasisFilterPlanBuildCount);

    internal ReadOnlySpan<Complex> GetNonlinearDeemphasisFilter(
        int length,
        NonlinearDeemphasisOptions options)
    {
        DeemphasisFilterPlan<NonlinearDeemphasisOptions>? plan =
            Volatile.Read(ref _nonlinearDeemphasisFilterPlan);
        if (plan is not null && plan.Length == length && plan.Key == options)
        {
            return plan.HighPass;
        }

        lock (_nonlinearDeemphasisFilterPlanLock)
        {
            plan = _nonlinearDeemphasisFilterPlan;
            if (plan is not null && plan.Length == length && plan.Key == options)
            {
                return plan.HighPass;
            }

            plan = new DeemphasisFilterPlan<NonlinearDeemphasisOptions>(
                length,
                options,
                BuildNonlinearHighPassFilter(sampleRateHz, length, options));
            Volatile.Write(ref _nonlinearDeemphasisFilterPlan, plan);
            _nonlinearDeemphasisFilterPlanBuildCount++;
            return plan.HighPass;
        }
    }

    internal ReadOnlySpan<Complex> GetSubDeemphasisFilter(
        int length,
        SubDeemphasisOptions options)
    {
        var key = new SubDeemphasisFilterKey(
            options.HighPassHz,
            options.BandPassUpperHz,
            options.Order);
        DeemphasisFilterPlan<SubDeemphasisFilterKey>? plan =
            Volatile.Read(ref _subDeemphasisFilterPlan);
        if (plan is not null && plan.Length == length && plan.Key == key)
        {
            return plan.HighPass;
        }

        lock (_subDeemphasisFilterPlanLock)
        {
            plan = _subDeemphasisFilterPlan;
            if (plan is not null && plan.Length == length && plan.Key == key)
            {
                return plan.HighPass;
            }

            plan = new DeemphasisFilterPlan<SubDeemphasisFilterKey>(
                length,
                key,
                BuildNonlinearHighPassFilter(
                    sampleRateHz,
                    length,
                    options.HighPassHz,
                    options.BandPassUpperHz,
                    options.Order));
            Volatile.Write(ref _subDeemphasisFilterPlan, plan);
            _subDeemphasisFilterPlanBuildCount++;
            return plan.HighPass;
        }
    }

    internal static Complex[] BuildNonlinearHighPassFilter(
        double sampleRateHz,
        int length,
        NonlinearDeemphasisOptions options)
    {
        return BuildNonlinearHighPassFilter(sampleRateHz, length, options.HighPassHz, options.BandPassUpperHz, options.Order);
    }

    internal static Complex[] BuildNonlinearHighPassFilter(
        double sampleRateHz,
        int length,
        double highPassHz,
        double? bandPassUpperHz,
        int order)
    {
        if (sampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        double nyquistHz = sampleRateHz / 2.0;
        if (highPassHz <= 0.0 || highPassHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(highPassHz), "Nonlinear high-pass frequency must be between 0 Hz and Nyquist.");
        }

        if (bandPassUpperHz is not { } upperHz)
        {
            return IirFilterDesign.FrequencyResponse(
                IirFilterDesign.ButterworthHighPass(order, highPassHz / nyquistHz),
                length);
        }

        if (upperHz <= highPassHz || upperHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(bandPassUpperHz), "Nonlinear band-pass upper frequency must be above the high-pass frequency and below Nyquist.");
        }

        return IirFilterDesign.FrequencyResponse(
            IirFilterDesign.ButterworthBandPass(order, highPassHz / nyquistHz, upperHz / nyquistHz),
            length);
    }
}
