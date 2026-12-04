using VHSDecode.Core.Dsp.Ipp;

namespace VHSDecode.Core.HiFi;

public sealed partial class HiFiQuadratureDiscriminator
{
    private unsafe void DemodulateIpp(ReadOnlySpan<float> input, Span<float> output)
    {
        if (TryDemodulateLookup(input, output, requireUniform: false))
        {
            return;
        }

        const int batchSize = 512;
        double* imaginary = stackalloc double[batchSize];
        double* real = stackalloc double[batchSize];
        double* phase = stackalloc double[batchSize];
        double phaseScale = SampleRateHz / (Math.Tau * DeviationHz);
        int oscillatorLength = _inPhaseOscillator.Length;
        double previousI = input[0] * _inPhaseOscillator[0];
        double previousQ = input[0] * _quadratureOscillator[0];

        int oscillatorIndex = 0;
        int sign = 1;
        for (int start = 1; start < input.Length;)
        {
            int length = Math.Min(batchSize, input.Length - start);
            for (int j = 0; j < length; j++)
            {
                if (++oscillatorIndex == oscillatorLength)
                {
                    oscillatorIndex = 0;
                    sign = -sign;
                }

                double signedRf = input[start + j] * sign;
                double currentI = signedRf * _inPhaseOscillator[oscillatorIndex];
                double currentQ = signedRf * _quadratureOscillator[oscillatorIndex];
                imaginary[j] = Math.FusedMultiplyAdd(currentQ, previousI, -(currentI * previousQ));
                real[j] = Math.FusedMultiplyAdd(currentI, previousI, currentQ * previousQ);
                previousI = currentI;
                previousQ = currentQ;
            }

            IppStatus.ThrowIfFailed(IppNativeMethods.Atan2(imaginary, real, phase, length), "atan2_64f");
            for (int j = 0; j < length; j++)
            {
                // Keep the scalar behavior at signed zeros and non-finite phases.
                double angle = imaginary[j] == 0 || real[j] == 0 || !double.IsFinite(phase[j])
                    ? Math.Atan2(imaginary[j], real[j])
                    : phase[j];
                double value = angle * phaseScale;
                output[start + j - 1] = (float)Math.Min(Math.Max(value, float.MinValue), float.MaxValue);
            }

            start += length;
        }
    }
}
