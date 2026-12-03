// Radix-2/4/8 complex FFT adapted from pocketfft's BSD-3-Clause implementation.
using System.Numerics;

namespace VHSDecode.Core.Dsp;

public static partial class PocketFftComplex
{
    internal static Complex[] ForwardDuccReal(ReadOnlySpan<double> input)
    {
        ValidateLength(input.Length, nameof(input));
        var output = new Complex[(input.Length / 2) + 1];
        ForwardDuccReal(input, output);
        return output;
    }

    private static void ForwardDuccReal(ReadOnlySpan<double> input, Span<Complex> output)
    {
        int length = input.Length;
        int complexLength = length / 2;
        Span<Complex> transformed = EnsureCapacity(ref _realInput, complexLength).AsSpan(0, complexLength);
        for (int i = 0; i < complexLength; i++)
        {
            transformed[i] = new Complex(input[2 * i], input[(2 * i) + 1]);
        }

        TransformDuccRealPackedInPlace(transformed, forward: true);
        SinCos2PiByN roots = Roots.GetOrAdd(length, static value => new SinCos2PiByN(value));
        Value[]? cachedRoots = length == 32_768 ? DuccReal32KRoots.Value : null;
        output[0] = new Complex(transformed[0].Real + transformed[0].Imaginary, 0.0);
        for (int i = 1, xi = complexLength - 1; i <= xi; i++, xi--)
        {
            Complex left = transformed[i];
            Complex right = transformed[xi];
            Value even = new(
                left.Real + right.Real,
                left.Imaginary - right.Imaginary);
            Value odd = new(
                left.Imaginary + right.Imaginary,
                right.Real - left.Real);
            Value root = cachedRoots is null ? roots.Get(i) : cachedRoots[i];
            Value rotated = SpecialMultiply(odd, root, forward: true);
            output[i] = new Complex(
                0.5 * (even.Real + rotated.Real),
                0.5 * (even.Imaginary + rotated.Imaginary));
            output[xi] = new Complex(
                0.5 * (even.Real - rotated.Real),
                0.5 * (rotated.Imaginary - even.Imaginary));
        }

        output[^1] = new Complex(transformed[0].Real - transformed[0].Imaginary, 0.0);
    }

    internal static Complex[] ForwardDuccRealFull(ReadOnlySpan<double> input)
    {
        ValidateLength(input.Length, nameof(input));
        int packedLength = input.Length / 2;
        ValidateLength(packedLength, nameof(input));
        Complex[] packed = EnsureCapacity(ref _realInput, packedLength);
        var output = new Complex[input.Length];
        // The packed staging buffer is thread-local and does not escape. Both
        // FFT paths permit an in-place transform, so no half-spectrum copy is needed.
        ForwardDuccRealFull(input, output, packed.AsSpan(0, packedLength));
        return output;
    }

    internal static void ForwardDuccRealFull(ReadOnlySpan<double> input, Span<Complex> output)
    {
        ValidateLength(input.Length, nameof(input));
        int packedLength = input.Length / 2;
        ValidateLength(packedLength, nameof(input));
        Complex[] packed = EnsureCapacity(ref _realInput, packedLength);
        ForwardDuccRealFull(input, output, packed.AsSpan(0, packedLength));
    }

    internal static void ForwardDuccRealFull(
        ReadOnlySpan<double> input,
        Span<Complex> output,
        Span<Complex> transformScratch)
    {
        ValidateLength(input.Length, nameof(input));
        if (output.Length != input.Length)
        {
            throw new ArgumentException(
                "Full-spectrum output length must match the real input length.",
                nameof(output));
        }

        int length = input.Length;
        int complexLength = length / 2;
        ValidateLength(complexLength, nameof(input));
        if (transformScratch.Length < complexLength)
        {
            throw new ArgumentException(
                "Real FFT scratch must hold the packed complex transform.",
                nameof(transformScratch));
        }

        if (output.Overlaps(transformScratch[..complexLength]))
        {
            throw new ArgumentException(
                "Full-spectrum output and real FFT scratch must not overlap.",
                nameof(transformScratch));
        }

        Complex[] complexInput = EnsureCapacity(ref _realInput, complexLength);
        for (int i = 0; i < complexLength; i++)
        {
            complexInput[i] = new Complex(input[2 * i], input[(2 * i) + 1]);
        }

        Span<Complex> transformed = transformScratch[..complexLength];
        if (complexLength > 10_000)
        {
            TransformDuccPacketized(
                complexInput.AsSpan(0, complexLength),
                forward: true,
                transformed);
        }
        else
        {
            Plans.GetOrAdd(complexLength, static value => new Plan(value))
                .Transform(complexInput.AsSpan(0, complexLength), transformed, forward: true);
        }

        SinCos2PiByN roots = Roots.GetOrAdd(length, static value => new SinCos2PiByN(value));
        output[0] = new Complex(transformed[0].Real + transformed[0].Imaginary, 0.0);
        for (int i = 1, xi = complexLength - 1; i <= xi; i++, xi--)
        {
            Complex left = transformed[i];
            Complex right = transformed[xi];
            Value even = new(
                left.Real + right.Real,
                left.Imaginary - right.Imaginary);
            Value odd = new(
                left.Imaginary + right.Imaginary,
                right.Real - left.Real);
            Value root = roots.Get(i);
            Value rotated = SpecialMultiply(odd, root, forward: true);
            output[i] = new Complex(
                0.5 * (even.Real + rotated.Real),
                0.5 * (even.Imaginary + rotated.Imaginary));
            output[xi] = new Complex(
                0.5 * (even.Real - rotated.Real),
                0.5 * (rotated.Imaginary - even.Imaginary));
        }

        output[complexLength] = new Complex(
            transformed[0].Real - transformed[0].Imaginary,
            0.0);
        for (int i = 1; i < complexLength; i++)
        {
            output[^i] = Complex.Conjugate(output[i]);
        }

        // scipy.fft.fft(real) preserves negative imaginary zero at both real-only bins.
        output[0] = new Complex(output[0].Real, -0.0);
        output[complexLength] = new Complex(output[complexLength].Real, -0.0);
    }

    internal static double[] InverseDuccReal(ReadOnlySpan<Complex> input, int outputLength)
    {
        ReadOnlySpan<Complex> transformed = InverseDuccRealPacked(input, outputLength);
        var output = new double[outputLength];
        for (int i = 0; i < transformed.Length; i++)
        {
            output[2 * i] = transformed[i].Real;
            output[(2 * i) + 1] = transformed[i].Imaginary;
        }

        return output;
    }

    internal static void FilterDuccRealToSingle(
        ReadOnlySpan<double> input,
        ReadOnlySpan<Complex> gain,
        Span<float> output)
    {
        ValidateLength(input.Length, nameof(input));
        int halfLength = (input.Length / 2) + 1;
        if (gain.Length < halfLength)
        {
            throw new ArgumentException("Frequency filter is shorter than the real half-spectrum.", nameof(gain));
        }

        if (output.Length != input.Length)
        {
            throw new ArgumentException("Filter output length must match the real input length.", nameof(output));
        }

        Span<Complex> spectrum = EnsureCapacity(ref _realHalfSpectrum, halfLength).AsSpan(0, halfLength);
        ForwardDuccReal(input, spectrum);
        NumpyComplexMultiply.ApplyInPlace(spectrum, gain[..halfLength]);
        ReadOnlySpan<Complex> transformed = InverseDuccRealPacked(spectrum, input.Length);
        for (int i = 0; i < transformed.Length; i++)
        {
            output[2 * i] = (float)transformed[i].Real;
            output[(2 * i) + 1] = (float)transformed[i].Imaginary;
        }
    }

    private static ReadOnlySpan<Complex> InverseDuccRealPacked(ReadOnlySpan<Complex> input, int outputLength)
    {
        ValidateLength(outputLength, nameof(outputLength));
        if (input.Length != (outputLength / 2) + 1)
        {
            throw new ArgumentException(
                "Half-spectrum length does not match the requested real output length.",
                nameof(input));
        }

        int complexLength = outputLength / 2;
        Span<Complex> packedSpectrum = EnsureCapacity(ref _realInput, complexLength).AsSpan(0, complexLength);
        packedSpectrum[0] = new Complex(
            0.5 * (input[0].Real + input[^1].Real),
            0.5 * (input[0].Real - input[^1].Real));
        SinCos2PiByN roots = Roots.GetOrAdd(outputLength, static value => new SinCos2PiByN(value));
        Value[]? cachedRoots = outputLength == 32_768 ? DuccReal32KRoots.Value : null;
        for (int i = 1, xi = complexLength - 1; i <= xi; i++, xi--)
        {
            Complex left = input[i];
            Complex right = input[xi];
            Value even = new(
                left.Real + right.Real,
                left.Imaginary - right.Imaginary);
            Value rotated = new(
                left.Real - right.Real,
                left.Imaginary + right.Imaginary);
            Value root = cachedRoots is null ? roots.Get(i) : cachedRoots[i];
            Value odd = SpecialMultiply(rotated, root, forward: false);
            packedSpectrum[i] = new Complex(
                0.5 * (even.Real - odd.Imaginary),
                0.5 * (even.Imaginary + odd.Real));
            packedSpectrum[xi] = new Complex(
                0.5 * (even.Real + odd.Imaginary),
                0.5 * (odd.Real - even.Imaginary));
        }

        TransformDuccRealPackedInPlace(packedSpectrum, forward: false);
        return packedSpectrum;
    }

    private static void TransformDuccRealPackedInPlace(Span<Complex> packed, bool forward)
    {
        if (packed.Length > 10_000)
        {
            TransformDuccPacketized(packed, forward, packed);
        }
        else
        {
            ValidateLength(packed.Length, nameof(packed));
            Plans.GetOrAdd(packed.Length, static length => new Plan(length)).Transform(packed, packed, forward);
        }
    }

    private static Value[] CreateDuccReal32KRoots()
    {
        SinCos2PiByN roots = Roots.GetOrAdd(32_768, static length => new SinCos2PiByN(length));
        var values = new Value[(32_768 / 4) + 1];
        for (int i = 1; i < values.Length; i++)
        {
            values[i] = roots.Get(i);
        }

        return values;
    }
}
