using System.Numerics;

namespace VHSDecode.Core.HiFi;

public sealed partial class HiFiQuadratureDiscriminator
{
    private const int PhaseBatchSize = 512;

    private void BuildNativePhaseLookup(Span<float> phases, double phaseScale, HiFiPhaseKernel kernel)
    {
        Span<Complex> current = stackalloc Complex[PhaseBatchSize];
        Span<Complex> previous = stackalloc Complex[PhaseBatchSize];
        Span<double> angles = stackalloc double[PhaseBatchSize];
        for (int start = 0; start < phases.Length; start += PhaseBatchSize)
        {
            int length = Math.Min(PhaseBatchSize, phases.Length - start);
            for (int sample = 0; sample < length; sample++)
            {
                (current[sample], previous[sample]) = PhaseLookupPair(start + sample);
            }

            kernel(current[..length], previous[..length], angles[..length]);
            for (int sample = 0; sample < length; sample++)
            {
                double imaginary = HiFiNativePhase.Product(current[sample], previous[sample]).Imaginary;
                phases[start + sample] = GuardLookupPhase(imaginary, angles[sample], phaseScale);
            }
        }
    }

    private void DemodulateBatched(ReadOnlySpan<float> input, Span<float> output, HiFiPhaseKernel kernel)
    {
        Span<Complex> current = stackalloc Complex[PhaseBatchSize];
        Span<Complex> previous = stackalloc Complex[PhaseBatchSize];
        Span<double> angles = stackalloc double[PhaseBatchSize];
        double phaseScale = SampleRateHz / (Math.Tau * DeviationHz);
        int oscillatorLength = _inPhaseOscillator.Length;
        Complex previousIq = new(input[0] * _inPhaseOscillator[0], input[0] * _quadratureOscillator[0]);
        int oscillatorIndex = 0;
        int sign = 1;
        for (int start = 1; start < input.Length;)
        {
            int length = Math.Min(PhaseBatchSize, input.Length - start);
            for (int sample = 0; sample < length; sample++)
            {
                if (++oscillatorIndex == oscillatorLength)
                {
                    oscillatorIndex = 0;
                    sign = -sign;
                }

                double signedRf = input[start + sample] * sign;
                Complex currentIq = new(signedRf * _inPhaseOscillator[oscillatorIndex],
                    signedRf * _quadratureOscillator[oscillatorIndex]);
                current[sample] = currentIq;
                previous[sample] = previousIq;
                previousIq = currentIq;
            }

            kernel(current[..length], previous[..length], angles[..length]);
            for (int sample = 0; sample < length; sample++)
            {
                double value = angles[sample] * phaseScale;
                output[start + sample - 1] = (float)Math.Min(Math.Max(value, float.MinValue), float.MaxValue);
            }

            start += length;
        }
    }
}
