using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VHSDecode.Core.HiFi;

public sealed partial class HiFiQuadratureDiscriminator
{
    // Use the batch kernel for custom oscillators with long periods.
    private const int MaxLookupOscillatorLength = 4096;
    private const double PhaseLookupGuard = 1e-12;

    private float[]? _phaseLookup;

    private float[] BuildPhaseLookup(double phaseScale)
    {
        var phases = new float[_inPhaseOscillator.Length * 2];
        if (_nativePhase is not null)
        {
            BuildNativePhaseLookup(phases, phaseScale, _nativePhase);
            return phases;
        }

        for (int position = 0; position < phases.Length; position++)
        {
            var (current, previous) = PhaseLookupPair(position);
            Complex product = HiFiNativePhase.Product(current, previous);
            phases[position] = GuardLookupPhase(product.Imaginary, Math.Atan2(product.Imaginary, product.Real), phaseScale);
        }

        return phases;
    }

    private (Complex Current, Complex Previous) PhaseLookupPair(int position)
    {
        int index = position / 2;
        int previous = index == 0 ? _inPhaseOscillator.Length - 1 : index - 1;
        // The oscillator alternates polarity at each period boundary.
        int sign = ((index == 0) ^ ((position & 1) != 0)) ? -1 : 1;
        return (new Complex(sign * _inPhaseOscillator[index], sign * _quadratureOscillator[index]),
            new Complex(_inPhaseOscillator[previous], _quadratureOscillator[previous]));
    }

    private static float GuardLookupPhase(double imaginary, double angle, double phaseScale)
    {
        // The common RF magnitude cancels in atan2. Reserve a margin around the
        // double-precision roundoff and any discontinuity before narrowing to float.
        double nominal = angle * phaseScale;
        double scaledGuard = PhaseLookupGuard * phaseScale;
        float low = (float)(nominal - scaledGuard);
        float high = (float)(nominal + scaledGuard);
        return Math.Abs(imaginary) <= PhaseLookupGuard
            || !double.IsFinite(angle)
            || BitConverter.SingleToInt32Bits(low) != BitConverter.SingleToInt32Bits(high)
            ? float.NaN : low;
    }

    private void DemodulateLookup(ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<float> phases, double phaseScale)
    {
        int oscillatorLength = _inPhaseOscillator.Length;
        int index = 0;
        float previousSample = input[0];
        uint previousBits = BitConverter.SingleToUInt32Bits(previousSample);
        bool previousIsSpecial = !IsFiniteNonzero(previousBits);
        for (int n = 1; n < input.Length; n++)
        {
            if (++index == oscillatorLength)
            {
                index = 0;
            }

            float sample = input[n];
            uint bits = BitConverter.SingleToUInt32Bits(sample);
            bool isSpecial = !IsFiniteNonzero(bits);
            int opposite = (int)((bits ^ previousBits) >> 31);
            float phase = phases[2 * index + opposite];
            // RF zeros, non-finite inputs and uncertain table entries use the scalar phase.
            output[n - 1] = isSpecial || previousIsSpecial || float.IsNaN(phase)
                ? DemodulateScalarPair(sample, previousSample, n, oscillatorLength, phaseScale)
                : phase;
            previousSample = sample;
            previousBits = bits;
            previousIsSpecial = isSpecial;
        }
    }

    private static bool IsFiniteNonzero(uint bits)
    {
        uint magnitude = bits & 0x7fff_ffffu;
        return magnitude - 1u < 0x7f7f_ffffu;
    }

    private float DemodulateScalarPair(float current, float previous, int position, int oscillatorLength, double phaseScale)
    {
        int index = position % oscillatorLength;
        int previousIndex = index == 0 ? oscillatorLength - 1 : index - 1;
        int sign = 1 - (2 * ((position / oscillatorLength) & 1));
        double signedRf = current * sign;
        double previousRf = previous * (index == 0 ? -sign : sign);
        double currentI = signedRf * _inPhaseOscillator[index];
        double currentQ = signedRf * _quadratureOscillator[index];
        double previousI = previousRf * _inPhaseOscillator[previousIndex];
        double previousQ = previousRf * _quadratureOscillator[previousIndex];
        double imaginary = Math.FusedMultiplyAdd(currentQ, previousI, -(currentI * previousQ));
        double real = Math.FusedMultiplyAdd(currentI, previousI, currentQ * previousQ);
        double value = Math.Atan2(imaginary, real) * phaseScale;
        return (float)Math.Min(Math.Max(value, float.MinValue), float.MaxValue);
    }


    private static bool HasUniformPhases(ReadOnlySpan<float> phases)
    {
        if (float.IsNaN(phases[0]) || float.IsNaN(phases[1]))
        {
            return false;
        }
        for (int index = 2; index < phases.Length; index++)
        {
            if (BitConverter.SingleToInt32Bits(phases[index]) != BitConverter.SingleToInt32Bits(phases[index & 1]))
            {
                return false;
            }
        }
        return true;
    }

    private void DemodulateUniformLookup(
        ReadOnlySpan<float> input, Span<float> output, float sameSign, float oppositeSign, double phaseScale)
    {
        const int lanes = 8;
        var magnitudeMask = Vector256.Create(0x7fff_ffff);
        var infinity = Vector256.Create(0x7f80_0000);
        var same = Vector256.Create(sameSign);
        var opposite = Vector256.Create(oppositeSign);
        ref int source = ref Unsafe.As<float, int>(ref MemoryMarshal.GetReference(input));
        ref float destination = ref MemoryMarshal.GetReference(output);
        int end = input.Length - 1;
        int n = 0;
        for (; n <= end - lanes; n += lanes)
        {
            var previous = Vector256.LoadUnsafe(ref source, (nuint)n);
            var current = Vector256.LoadUnsafe(ref source, (nuint)(n + 1));
            var previousMagnitude = previous & magnitudeMask;
            var currentMagnitude = current & magnitudeMask;
            var invalid = Vector256.Equals(Vector256.Min(previousMagnitude, currentMagnitude), Vector256<int>.Zero)
                | Vector256.GreaterThanOrEqual(Vector256.Max(previousMagnitude, currentMagnitude), infinity);

            if (Vector256.EqualsAll(invalid, Vector256<int>.Zero))
            {
                var changedSign = Vector256.LessThan(previous ^ current, Vector256<int>.Zero);
                Vector256.ConditionalSelect(changedSign.AsSingle(), opposite, same)
                    .StoreUnsafe(ref destination, (nuint)n);
            }
            else
            {
                for (int j = n; j < n + lanes; j++)
                {
                    output[j] = DemodulateScalarPair(input[j + 1], input[j], j + 1, _inPhaseOscillator.Length, phaseScale);
                }
            }
        }

        for (; n < end; n++)
        {
            output[n] = DemodulateScalarPair(input[n + 1], input[n], n + 1, _inPhaseOscillator.Length, phaseScale);
        }
    }


    private bool TryDemodulateLookup(ReadOnlySpan<float> input, Span<float> output, bool requireUniform)
    {
        if (DeviationHz <= 0 || _inPhaseOscillator.Length is 0 or > MaxLookupOscillatorLength)
        {
            return false;
        }

        double scale = SampleRateHz / (Math.Tau * DeviationHz);
        float[] phases = _phaseLookup ??= BuildPhaseLookup(scale);
        if (Avx2.IsSupported && HasUniformPhases(phases))
        {
            DemodulateUniformLookup(input, output, phases[0], phases[1], scale);
            return true;
        }

        if (requireUniform)
        {
            return false;
        }

        DemodulateLookup(input, output, phases, scale);
        return true;
    }
}
