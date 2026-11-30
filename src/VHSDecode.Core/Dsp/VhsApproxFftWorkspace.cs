using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.Dsp.Ipp;

namespace VHSDecode.Core.Dsp;

internal enum ApproxSpectrumSlot
{
    First,
    Second,
    Third,
    HilbertHalf
}

internal sealed class VhsApproxFftWorkspace : IDisposable
{
    private static readonly Vector128<float> ApproxHilbertNegateRealMask128 =
        Vector128.Create(0, int.MinValue, 0, int.MinValue).AsSingle();
    private static readonly Vector256<float> ApproxHilbertNegateRealMask256 =
        Vector256.Create(
            0,
            int.MinValue,
            0,
            int.MinValue,
            0,
            int.MinValue,
            0,
            int.MinValue).AsSingle();

    private readonly IppRealFft32? _ippFft;
    private readonly Complex32[] _first;
    private readonly Complex32[] _second;
    private readonly Complex32[] _third;
    private readonly Complex32[] _hilbertHalf;

    public VhsApproxFftWorkspace(int realLength, ApproxProvider provider)
    {
        RealLength = realLength;
        RealInput = new float[realLength];
        RealOutput = new float[realLength];
        _first = new Complex32[SpectrumLength];
        _second = new Complex32[SpectrumLength];
        _third = new Complex32[SpectrumLength];
        _hilbertHalf = new Complex32[SpectrumLength];
        if (provider == ApproxProvider.Ipp)
        {
            _ippFft = new IppRealFft32(realLength);
        }
    }

    private int RealLength { get; }
    private int SpectrumLength => RealLength / 2 + 1;

    public float[] RealInput { get; }
    public float[] RealOutput { get; }

    public void Forward(
        ReadOnlySpan<double> input,
        ApproxSpectrumSlot outputSlot)
    {
        if (input.Length != RealLength)
        {
            throw new ArgumentException(
                "Approx FFT input length does not match the workspace length.",
                nameof(input));
        }

        RfSamplePrecision.Narrow(input, RealInput);
        Forward(RealInput, outputSlot);
    }

    public void Forward(
        ReadOnlySpan<float> input,
        ApproxSpectrumSlot outputSlot)
    {
        if (input.Length != RealLength)
        {
            throw new ArgumentException(
                "Approx FFT input length does not match the workspace length.",
                nameof(input));
        }

        Complex32[] output = GetSpectrum(outputSlot);
        if (_ippFft is not null)
        {
            _ippFft.Forward(input, output);
            return;
        }

        PocketFftReal32.ForwardPowerOfTwo(
            input,
            RealOutput,
            output);
    }

    public void Inverse(
        ApproxSpectrumSlot inputSlot,
        Span<double> output)
    {
        if (output.Length < RealLength)
        {
            throw new ArgumentException(
                "Approx inverse FFT output is shorter than the workspace length.",
                nameof(output));
        }

        Inverse(inputSlot, RealOutput);
        RfSamplePrecision.Widen(RealOutput, output[..RealLength]);
    }

    public void Inverse(
        ApproxSpectrumSlot inputSlot,
        Span<float> output)
    {
        if (output.Length < RealLength)
        {
            throw new ArgumentException(
                "Approx inverse FFT output is shorter than the workspace length.",
                nameof(output));
        }

        Inverse(inputSlot, RealOutput);
        RealOutput.AsSpan(0, RealLength).CopyTo(output);
    }

    public void Inverse(
        ApproxSpectrumSlot inputSlot,
        float[] output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (output.Length != RealLength)
        {
            throw new ArgumentException(
                "Approx inverse FFT output length must match the workspace length.",
                nameof(output));
        }

        Complex32[] input = GetSpectrum(inputSlot);
        if (_ippFft is not null)
        {
            _ippFft.Inverse(input, output);
            return;
        }

        PocketFftReal32.InversePowerOfTwo(input, output);
    }

    public void Multiply(
        ApproxSpectrumSlot leftSlot,
        ReadOnlySpan<Complex> right,
        ApproxSpectrumSlot outputSlot)
    {
        if (right.IsEmpty)
        {
            Complex32[] source = GetSpectrum(leftSlot);
            Complex32[] destination = GetSpectrum(outputSlot);
            if (!ReferenceEquals(source, destination))
            {
                source.CopyTo(destination, 0);
            }

            return;
        }

        if (right.Length != SpectrumLength && right.Length != RealLength)
        {
            throw new ArgumentException(
                "Frequency filter length must match the real block or half-spectrum length.",
                nameof(right));
        }

        Complex32[] left = GetSpectrum(leftSlot);
        Complex32[] output = GetSpectrum(outputSlot);
        for (int index = 0; index < SpectrumLength; index++)
        {
            float leftReal = left[index].Real;
            float leftImaginary = left[index].Imaginary;
            float rightReal = (float)right[index].Real;
            float rightImaginary = (float)right[index].Imaginary;
            output[index] = new Complex32(
                (leftReal * rightReal) - (leftImaginary * rightImaginary),
                (leftReal * rightImaginary) + (leftImaginary * rightReal));
        }
    }

    public void Multiply(
        ApproxSpectrumSlot leftSlot,
        ReadOnlySpan<Complex32> right,
        ApproxSpectrumSlot outputSlot)
    {
        if (right.Length != SpectrumLength)
        {
            throw new ArgumentException(
                "Float32 frequency filter length must match the real half-spectrum length.",
                nameof(right));
        }

        Complex32[] left = GetSpectrum(leftSlot);
        Complex32[] output = GetSpectrum(outputSlot);
        for (int index = 0; index < SpectrumLength; index++)
        {
            float leftReal = left[index].Real;
            float leftImaginary = left[index].Imaginary;
            float rightReal = right[index].Real;
            float rightImaginary = right[index].Imaginary;
            output[index] = new Complex32(
                (leftReal * rightReal) - (leftImaginary * rightImaginary),
                (leftReal * rightImaginary) + (leftImaginary * rightReal));
        }
    }

    public void InverseHilbert(ApproxSpectrumSlot filteredSlot, Span<double> imaginary)
    {
        Complex32[] filtered = GetSpectrum(filteredSlot);
        Complex32[] hilbert = GetSpectrum(ApproxSpectrumSlot.HilbertHalf);
        hilbert[0] = default;
        for (int index = 1; index < SpectrumLength - 1; index++)
        {
            hilbert[index] = new Complex32(
                filtered[index].Imaginary,
                -filtered[index].Real);
        }

        hilbert[^1] = default;
        Inverse(ApproxSpectrumSlot.HilbertHalf, imaginary);
    }

    public void InverseHilbertInPlace(ApproxSpectrumSlot filteredSlot)
    {
        // The real inverse has consumed the filtered bins; reuse them for the imaginary inverse.
        PrepareHilbertSpectrumInPlace(GetSpectrum(filteredSlot));
        Inverse(filteredSlot, RealOutput);
    }

    public void MaterializeSpectrum(
        ApproxSpectrumSlot sourceSlot,
        Span<Complex> destination)
    {
        if (destination.Length < SpectrumLength)
        {
            throw new ArgumentException(
                "Approx spectrum destination is shorter than the real half-spectrum.",
                nameof(destination));
        }

        Complex32[] source = GetSpectrum(sourceSlot);
        for (int index = 0; index < SpectrumLength; index++)
        {
            destination[index] = new Complex(
                source[index].Real,
                source[index].Imaginary);
        }
    }

    private Complex32[] GetSpectrum(ApproxSpectrumSlot slot)
        => slot switch
        {
            ApproxSpectrumSlot.First => _first,
            ApproxSpectrumSlot.Second => _second,
            ApproxSpectrumSlot.Third => _third,
            ApproxSpectrumSlot.HilbertHalf => _hilbertHalf,
            _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, null)
        };

    public void Forward(
        ReadOnlySpan<double> input,
        Span<Complex> output)
    {
        if (input.Length != RealLength)
        {
            throw new ArgumentException(
                "Approx FFT input length does not match the workspace length.",
                nameof(input));
        }

        if (output.Length < SpectrumLength)
        {
            throw new ArgumentException(
                "Approx FFT output is shorter than the real half-spectrum.",
                nameof(output));
        }

        Forward(input, ApproxSpectrumSlot.First);
        MaterializeSpectrum(ApproxSpectrumSlot.First, output);
    }

    public void Inverse(
        ReadOnlySpan<Complex> input,
        Span<double> output)
    {
        if (input.Length != SpectrumLength)
        {
            throw new ArgumentException(
                "Approx inverse FFT input length does not match the workspace half-spectrum.",
                nameof(input));
        }

        if (output.Length < RealLength)
        {
            throw new ArgumentException(
                "Approx inverse FFT output is shorter than the workspace length.",
                nameof(output));
        }

        Complex32[] spectrum = GetSpectrum(ApproxSpectrumSlot.First);
        for (int index = 0; index < SpectrumLength; index++)
        {
            spectrum[index] = new Complex32(
                (float)input[index].Real,
                (float)input[index].Imaginary);
        }

        Inverse(ApproxSpectrumSlot.First, output);
    }

    public static void Multiply(
        ReadOnlySpan<Complex> left,
        ReadOnlySpan<Complex> right,
        Span<Complex> output)
    {
        if (left.Length != right.Length || left.Length != output.Length)
        {
            throw new ArgumentException(
                "Approx complex multiply spans must have identical lengths.");
        }

        for (int index = 0; index < output.Length; index++)
        {
            float leftReal = (float)left[index].Real;
            float leftImaginary = (float)left[index].Imaginary;
            float rightReal = (float)right[index].Real;
            float rightImaginary = (float)right[index].Imaginary;
            output[index] = new Complex(
                (leftReal * rightReal) - (leftImaginary * rightImaginary),
                (leftReal * rightImaginary) + (leftImaginary * rightReal));
        }
    }

    internal static unsafe void PrepareHilbertSpectrumInPlace(
        Span<Complex32> spectrum)
    {
        if (spectrum.Length < 2)
        {
            throw new ArgumentException(
                "A real half-spectrum must contain DC and Nyquist bins.",
                nameof(spectrum));
        }

        int nyquistIndex = spectrum.Length - 1;
        int index = 1;
        fixed (Complex32* spectrumPointer = spectrum)
        {
            float* values = (float*)spectrumPointer;
            if (Avx.IsSupported)
            {
                for (; index + 3 < nyquistIndex; index += 4)
                {
                    Vector256<float> bins = Avx.LoadVector256(values + (index * 2));
                    Vector256<float> swapped = Avx.Permute(bins, 0xB1);
                    Avx.Store(
                        values + (index * 2),
                        Avx.Xor(swapped, ApproxHilbertNegateRealMask256));
                }
            }

            if (Sse.IsSupported)
            {
                for (; index + 1 < nyquistIndex; index += 2)
                {
                    Vector128<float> bins = Sse.LoadVector128(values + (index * 2));
                    Vector128<float> swapped = Sse.Shuffle(bins, bins, 0xB1);
                    Sse.Store(
                        values + (index * 2),
                        Sse.Xor(swapped, ApproxHilbertNegateRealMask128));
                }
            }
        }

        for (; index < nyquistIndex; index++)
        {
            Complex32 value = spectrum[index];
            spectrum[index] = new Complex32(
                value.Imaginary,
                -value.Real);
        }

        spectrum[0] = default;
        spectrum[nyquistIndex] = default;
    }

    public void Dispose() => _ippFft?.Dispose();
}
