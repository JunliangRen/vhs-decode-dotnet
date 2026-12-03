using System.Buffers;

namespace VHSDecode.Core.Dsp;

public readonly record struct SosSection(
    double B0,
    double B1,
    double B2,
    double A0,
    double A1,
    double A2)
{
    public SosSection Normalize()
    {
        if (A0 == 0.0)
        {
            throw new ArgumentException("SOS denominator a0 must not be zero.");
        }

        return A0 == 1.0
            ? this
            : new SosSection(B0 / A0, B1 / A0, B2 / A0, 1.0, A1 / A0, A2 / A0);
    }

    public double DcGain => (B0 + B1 + B2) / (A0 + A1 + A2);
}

public static partial class SosFilter
{
    public static SosSection[] FromScipyArray(int order, ReadOnlySpan<double> flattened)
    {
        if (order < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(order));
        }

        if (flattened.Length != order * 6)
        {
            throw new ArgumentException("Flattened SOS filter length must be order * 6.", nameof(flattened));
        }

        var sections = new SosSection[order];
        for (int i = 0; i < sections.Length; i++)
        {
            int offset = i * 6;
            sections[i] = new SosSection(
                flattened[offset],
                flattened[offset + 1],
                flattened[offset + 2],
                flattened[offset + 3],
                flattened[offset + 4],
                flattened[offset + 5]).Normalize();
        }

        return sections;
    }

    public static double[] ApplyForward(IReadOnlyList<SosSection> sections, ReadOnlySpan<double> input)
    {
        double[,] zi = new double[sections.Count, 2];
        return ApplyForward(sections, input, zi);
    }

    public static double[] ApplyForward(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<double> input,
        double[,] initialConditions)
    {
        if (initialConditions.GetLength(0) != sections.Count || initialConditions.GetLength(1) != 2)
        {
            throw new ArgumentException("Initial condition array must have shape [sections, 2].", nameof(initialConditions));
        }

        double[] output = input.ToArray();
        ApplyForwardInPlace(sections, output, initialConditions);
        return output;
    }

    private static void ApplyForwardInPlace(
        IReadOnlyList<SosSection> sections,
        Span<double> output,
        double[,] initialConditions)
    {
        if (sections.Count == 2)
        {
            SosSection first = sections[0].Normalize();
            SosSection second = sections[1].Normalize();
            double firstZ1 = initialConditions[0, 0];
            double firstZ2 = initialConditions[0, 1];
            double secondZ1 = initialConditions[1, 0];
            double secondZ2 = initialConditions[1, 1];
            for (int sample = 0; sample < output.Length; sample++)
            {
                double value = output[sample];
                double filtered = (first.B0 * value) + firstZ1;
                firstZ1 = (first.B1 * value) - (first.A1 * filtered) + firstZ2;
                firstZ2 = (first.B2 * value) - (first.A2 * filtered);

                value = filtered;
                filtered = (second.B0 * value) + secondZ1;
                secondZ1 = (second.B1 * value) - (second.A1 * filtered) + secondZ2;
                secondZ2 = (second.B2 * value) - (second.A2 * filtered);
                output[sample] = filtered;
            }

            return;
        }

        if (sections.Count == 4)
        {
            SosSection first = sections[0].Normalize();
            SosSection second = sections[1].Normalize();
            SosSection third = sections[2].Normalize();
            SosSection fourth = sections[3].Normalize();
            double firstZ1 = initialConditions[0, 0];
            double firstZ2 = initialConditions[0, 1];
            double secondZ1 = initialConditions[1, 0];
            double secondZ2 = initialConditions[1, 1];
            double thirdZ1 = initialConditions[2, 0];
            double thirdZ2 = initialConditions[2, 1];
            double fourthZ1 = initialConditions[3, 0];
            double fourthZ2 = initialConditions[3, 1];
            for (int sample = 0; sample < output.Length; sample++)
            {
                double value = output[sample];
                double filtered = (first.B0 * value) + firstZ1;
                firstZ1 = (first.B1 * value) - (first.A1 * filtered) + firstZ2;
                firstZ2 = (first.B2 * value) - (first.A2 * filtered);

                value = filtered;
                filtered = (second.B0 * value) + secondZ1;
                secondZ1 = (second.B1 * value) - (second.A1 * filtered) + secondZ2;
                secondZ2 = (second.B2 * value) - (second.A2 * filtered);

                value = filtered;
                filtered = (third.B0 * value) + thirdZ1;
                thirdZ1 = (third.B1 * value) - (third.A1 * filtered) + thirdZ2;
                thirdZ2 = (third.B2 * value) - (third.A2 * filtered);

                value = filtered;
                filtered = (fourth.B0 * value) + fourthZ1;
                fourthZ1 = (fourth.B1 * value) - (fourth.A1 * filtered) + fourthZ2;
                fourthZ2 = (fourth.B2 * value) - (fourth.A2 * filtered);
                output[sample] = filtered;
            }

            return;
        }

        for (int sectionIndex = 0; sectionIndex < sections.Count; sectionIndex++)
        {
            SosSection section = sections[sectionIndex].Normalize();
            double z1 = initialConditions[sectionIndex, 0];
            double z2 = initialConditions[sectionIndex, 1];

            for (int i = 0; i < output.Length; i++)
            {
                double x = output[i];
                double y = (section.B0 * x) + z1;
                z1 = (section.B1 * x) - (section.A1 * y) + z2;
                z2 = (section.B2 * x) - (section.A2 * y);
                output[i] = y;
            }
        }
    }

    public static double[] ApplyForwardBackward(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<double> input,
        int? padLength = null)
    {
        if (input.IsEmpty)
        {
            return [];
        }

        int edge = padLength ?? DefaultPadLength(sections);
        if (edge < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(padLength));
        }

        if (edge != 0 && input.Length <= edge)
        {
            throw new ArgumentException("Input length must be greater than pad length.");
        }

        double[]? rented = null;
        try
        {
            int extendedLength = checked(input.Length + (edge * 2));
            double[] extendedArray;
            if (edge == 0)
            {
                extendedArray = input.ToArray();
            }
            else
            {
                rented = ArrayPool<double>.Shared.Rent(extendedLength);
                extendedArray = rented;
                WriteOddExtension(input, edge, extendedArray.AsSpan(0, extendedLength));
            }

            Span<double> extended = extendedArray.AsSpan(0, extendedLength);
            ApplyForwardBackwardInPlaceCore(sections, extended);

            if (edge == 0)
            {
                return extendedArray;
            }

            var trimmed = new double[input.Length];
            extended.Slice(edge, trimmed.Length).CopyTo(trimmed);
            return trimmed;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<double>.Shared.Return(rented);
            }
        }
    }

    internal static void ApplyForwardBackwardTo(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<double> input,
        Span<double> output,
        int? padLength = null)
    {
        if (output.Length != input.Length)
        {
            throw new ArgumentException(
                "SOS output length must match the input length.",
                nameof(output));
        }

        if (input.IsEmpty)
        {
            return;
        }

        int edge = padLength ?? DefaultPadLength(sections);
        if (edge < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(padLength));
        }

        if (edge != 0 && input.Length <= edge)
        {
            throw new ArgumentException("Input length must be greater than pad length.");
        }

        if (edge == 0)
        {
            input.CopyTo(output);
            ApplyForwardBackwardInPlaceCore(sections, output);
            return;
        }

        int extendedLength = checked(input.Length + (edge * 2));
        double[] rented = ArrayPool<double>.Shared.Rent(extendedLength);
        try
        {
            Span<double> extended = rented.AsSpan(0, extendedLength);
            WriteOddExtension(input, edge, extended);
            ApplyForwardBackwardInPlaceCore(sections, extended);
            extended.Slice(edge, output.Length).CopyTo(output);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(rented);
        }
    }

    private static void ApplyForwardBackwardInPlaceCore(
        IReadOnlyList<SosSection> sections,
        Span<double> samples)
    {
        double[,] zi = SteadyStateInitialConditions(sections);
        double[,] firstZi = ScaleInitialConditions(zi, samples[0]);
        ApplyForwardInPlace(sections, samples, firstZi);
        samples.Reverse();
        double[,] secondZi = ScaleInitialConditions(zi, samples[0]);
        ApplyForwardInPlace(sections, samples, secondZi);
        samples.Reverse();
    }

    public static int DefaultPadLength(IReadOnlyList<SosSection> sections)
    {
        int zerosAtOriginNumerator = sections.Count(section => section.B2 == 0.0);
        int zerosAtOriginDenominator = sections.Count(section => section.A2 == 0.0);
        return 3 * ((2 * sections.Count) + 1 - Math.Min(zerosAtOriginNumerator, zerosAtOriginDenominator));
    }

    public static double[,] SteadyStateInitialConditions(IReadOnlyList<SosSection> sections)
    {
        var zi = new double[sections.Count, 2];
        double scale = 1.0;
        for (int i = 0; i < sections.Count; i++)
        {
            SosSection section = sections[i].Normalize();
            double firstTerm = section.B1 - (section.A1 * section.B0);
            double secondTerm = section.B2 - (section.A2 * section.B0);
            double numeratorSum = (0.0 + firstTerm) + secondTerm;
            double denominatorSum = (1.0 + section.A1) + section.A2;
            double z0 = numeratorSum / denominatorSum;
            double z1 = ((1.0 + section.A1) * z0) - firstTerm;
            zi[i, 0] = scale * z0;
            zi[i, 1] = scale * z1;

            double numeratorDc = ((0.0 + section.B0) + section.B1) + section.B2;
            double denominatorDc = ((0.0 + section.A0) + section.A1) + section.A2;
            scale *= numeratorDc / denominatorDc;
        }

        return zi;
    }

    private static double[,] ScaleInitialConditions(double[,] zi, double scale)
    {
        var output = new double[zi.GetLength(0), zi.GetLength(1)];
        for (int i = 0; i < zi.GetLength(0); i++)
        {
            output[i, 0] = zi[i, 0] * scale;
            output[i, 1] = zi[i, 1] * scale;
        }

        return output;
    }
}
