namespace VHSDecode.Core.Dsp;

internal sealed class RfSharpnessEqualizer(double sampleRateHz)
{
    private SharpnessEqOptions? _sharpnessLeadingOptions;
    private TransferFunction? _sharpnessLeadingFilter;
    private double[]? _sharpnessLeadingState;

    internal static double[] ApplySharpnessEq(
        ReadOnlySpan<double> demod,
        double sampleRateHz,
        SharpnessEqOptions options)
    {
        if (options.Level == 0.0)
        {
            return demod.ToArray();
        }

        TransferFunction highPass = BuildSharpnessHighPass(sampleRateHz, options);
        double[] leadingState = IirFilter.SteadyStateInitialConditions(highPass);
        return ApplySharpnessEqCore(demod, options, highPass, leadingState, out _);
    }

    internal double[] ApplyStateful(
        ReadOnlySpan<double> demod,
        SharpnessEqOptions options)
    {
        if (options.Level == 0.0)
        {
            return demod.ToArray();
        }

        if (_sharpnessLeadingFilter is null || _sharpnessLeadingOptions != options)
        {
            TransferFunction filter = BuildSharpnessHighPass(sampleRateHz, options);
            double[] leadingState = IirFilter.SteadyStateInitialConditions(filter);
            _sharpnessLeadingFilter = filter;
            _sharpnessLeadingOptions = options;
            _sharpnessLeadingState = leadingState;
        }

        double[] output = ApplySharpnessEqCore(
            demod,
            options,
            _sharpnessLeadingFilter,
            _sharpnessLeadingState!,
            out double[] finalState);
        _sharpnessLeadingState = finalState;
        return output;
    }

    private static TransferFunction BuildSharpnessHighPass(
        double sampleRateHz,
        SharpnessEqOptions options)
    {
        if (sampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        double nyquistHz = sampleRateHz / 2.0;
        if (options.CornerHz <= 0.0 || options.CornerHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Sharpness EQ corner must be between 0 Hz and Nyquist.");
        }

        if (options.OrderLimit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Sharpness EQ order limit must be positive.");
        }

        if (options.TransitionHz <= 0.0 || options.CornerHz + options.TransitionHz >= nyquistHz)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Sharpness EQ transition must end below Nyquist.");
        }

        (int designedOrder, double normalizedCutoff) = IirFilterDesign.ButterworthLowPassOrder(
            options.CornerHz / nyquistHz,
            (options.CornerHz + options.TransitionHz) / nyquistHz,
            passRippleDb: 3.0,
            stopAttenuationDb: 30.0);
        int order = Math.Min(designedOrder, options.OrderLimit);
        return IirFilterDesign.ButterworthHighPassTransferFunction(order, normalizedCutoff);
    }

    private static double[] ApplySharpnessEqCore(
        ReadOnlySpan<double> demod,
        SharpnessEqOptions options,
        TransferFunction highPass,
        double[] leadingState,
        out double[] finalLeadingState)
    {
        int defaultPadLength = IirFilter.DefaultPadLength(highPass);
        double[] highBand = demod.Length > defaultPadLength
            ? IirFilter.ApplyForwardBackward(highPass, demod)
            : IirFilter.ApplyForwardBackward(highPass, demod, padLength: 0);
        int overlap = Math.Min(10, demod.Length);
        if (overlap > 0)
        {
            double[] leading = IirFilter.ApplyForward(
                highPass,
                demod[..overlap],
                leadingState,
                out finalLeadingState);
            Array.Copy(leading, highBand, overlap);
        }
        else
        {
            finalLeadingState = leadingState.ToArray();
        }

        var output = demod.ToArray();
        for (int i = 0; i < output.Length; i++)
        {
            double amplified = options.OrderLimit * highBand[i];
            double sharpened = options.Level * amplified;
            output[i] = sharpened + output[i];
        }

        return output;
    }
}
