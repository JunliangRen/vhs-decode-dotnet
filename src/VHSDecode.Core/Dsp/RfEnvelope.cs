using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.Dsp.Ipp;

namespace VHSDecode.Core.Dsp;

internal static class RfEnvelope
{
    private static readonly Vector128<float> FloatAbsoluteValueMask =
        Vector128.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFU));
    private static readonly Vector256<float> FloatAbsoluteValueMask256 =
        Vector256.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFU));

    internal static double[] BuildAnalyticMagnitudeEnvelope(
        ReadOnlySpan<Complex> analytic,
        double[]? destination = null)
    {
        double[] envelope = destination ?? new double[analytic.Length];
        if (envelope.Length != analytic.Length)
        {
            throw new ArgumentException(
                "Envelope output length must match the analytic signal length.",
                nameof(destination));
        }

        for (int i = 0; i < envelope.Length; i++)
        {
            envelope[i] = analytic[i].Magnitude;
        }

        return envelope;
    }

    internal static double[] BuildAnalyticMagnitudeEnvelope(
        ReadOnlySpan<double> real,
        ReadOnlySpan<double> imaginary,
        double[]? destination = null)
    {
        if (imaginary.Length != real.Length)
        {
            throw new ArgumentException("Real and imaginary signals must have matching lengths.", nameof(imaginary));
        }

        double[] envelope = destination ?? new double[real.Length];
        if (envelope.Length != real.Length)
        {
            throw new ArgumentException(
                "Envelope output length must match the analytic signal length.",
                nameof(destination));
        }

        for (int i = 0; i < envelope.Length; i++)
        {
            envelope[i] = new Complex(real[i], imaginary[i]).Magnitude;
        }

        return envelope;
    }

    internal static double[] BuildVhsEnvelope(
        ReadOnlySpan<double> filteredReal,
        IReadOnlyList<SosSection> envelopeFilter,
        Span<double> rawEnvelope,
        double[]? destination = null,
        IppSos32FilterPool? ippFilter = null,
        SosFilter.Float32Plan? sosPlan = null)
    {
        if (filteredReal.IsEmpty)
        {
            return destination ?? [];
        }

        double[] envelope = destination ?? new double[filteredReal.Length];
        if (envelope.Length != filteredReal.Length)
        {
            throw new ArgumentException(
                "Envelope output length must match the filtered RF input.",
                nameof(destination));
        }

        FillVhsRawEnvelope(filteredReal, rawEnvelope);
        if (sosPlan is null)
        {
            SosFilter.ApplyForwardBackwardFloat32(envelopeFilter, rawEnvelope, envelope, ippFilter: ippFilter);
        }
        else
        {
            sosPlan.ApplyToDouble(rawEnvelope, envelope);
        }
        return envelope;
    }

    internal static double[] BuildVhsEnvelope(
        ReadOnlySpan<float> filteredReal,
        IReadOnlyList<SosSection> envelopeFilter,
        Span<float> rawEnvelope,
        double[]? destination = null,
        IppSos32FilterPool? ippFilter = null,
        SosFilter.Float32Plan? sosPlan = null)
    {
        if (filteredReal.IsEmpty)
        {
            return destination ?? [];
        }

        double[] envelope = destination ?? new double[filteredReal.Length];
        if (envelope.Length != filteredReal.Length)
        {
            throw new ArgumentException(
                "Envelope output length must match the filtered RF input.",
                nameof(destination));
        }

        FillVhsRawEnvelope(filteredReal, rawEnvelope);
        if (sosPlan is null)
        {
            SosFilter.ApplyForwardBackwardFloat32(envelopeFilter, rawEnvelope, envelope, ippFilter: ippFilter);
        }
        else
        {
            sosPlan.ApplyToDouble(rawEnvelope, envelope);
        }
        return envelope;
    }

    internal static double[] BuildVhsRawEnvelope(ReadOnlySpan<double> filteredReal)
    {
        if (filteredReal.IsEmpty)
        {
            return [];
        }

        var rawEnvelope = new double[filteredReal.Length];
        FillVhsRawEnvelope(filteredReal, rawEnvelope);
        return rawEnvelope;
    }

    private static unsafe void FillVhsRawEnvelope(
        ReadOnlySpan<double> filteredReal,
        Span<double> rawEnvelope)
    {
        if (rawEnvelope.Length != filteredReal.Length)
        {
            throw new ArgumentException("VHS envelope output length must match the filtered RF input.", nameof(rawEnvelope));
        }

        if (filteredReal.IsEmpty)
        {
            return;
        }

        int shift = 4 % rawEnvelope.Length;
        int split = rawEnvelope.Length - shift;
        int i = 0;
        if (Avx.IsSupported)
        {
            fixed (double* inputPointer = filteredReal)
            fixed (double* outputPointer = rawEnvelope)
            {
                int vectorizedEnd = split - (split % 4);
                for (; i < vectorizedEnd; i += 4)
                {
                    Vector128<float> values = Avx.ConvertToVector128Single(
                        Avx.LoadVector256(inputPointer + i));
                    Avx.Store(
                        outputPointer + i + shift,
                        Avx.ConvertToVector256Double(Sse.And(values, FloatAbsoluteValueMask)));
                }
            }
        }

        for (; i < split; i++)
        {
            rawEnvelope[i + shift] = MathF.Abs((float)filteredReal[i]);
        }

        for (int wrapIndex = split; wrapIndex < rawEnvelope.Length; wrapIndex++)
        {
            rawEnvelope[wrapIndex - split] = MathF.Abs((float)filteredReal[wrapIndex]);
        }
    }

    private static unsafe void FillVhsRawEnvelope(
        ReadOnlySpan<float> filteredReal,
        Span<float> rawEnvelope)
    {
        if (rawEnvelope.Length != filteredReal.Length)
        {
            throw new ArgumentException(
                "VHS envelope output length must match the filtered RF input.",
                nameof(rawEnvelope));
        }

        if (filteredReal.IsEmpty)
        {
            return;
        }

        int shift = 4 % rawEnvelope.Length;
        int split = rawEnvelope.Length - shift;
        int i = 0;
        if (Avx.IsSupported)
        {
            fixed (float* inputPointer = filteredReal)
            fixed (float* outputPointer = rawEnvelope)
            {
                int vectorizedEnd = split - (split % 8);
                for (; i < vectorizedEnd; i += 8)
                {
                    Avx.Store(
                        outputPointer + i + shift,
                        Avx.And(
                            Avx.LoadVector256(inputPointer + i),
                            FloatAbsoluteValueMask256));
                }
            }
        }

        for (; i < split; i++)
        {
            rawEnvelope[i + shift] = MathF.Abs(filteredReal[i]);
        }

        for (int wrapIndex = split; wrapIndex < rawEnvelope.Length; wrapIndex++)
        {
            rawEnvelope[wrapIndex - split] = MathF.Abs(filteredReal[wrapIndex]);
        }
    }
}
