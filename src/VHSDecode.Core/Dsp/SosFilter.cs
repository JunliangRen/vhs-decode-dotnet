using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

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
    internal readonly record struct FloatSosSection(
        float B0,
        float B1,
        float B2,
        float A0,
        float A1,
        float A2);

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

    public static double[] ApplyForwardBackwardFloat32(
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

        var output = new double[input.Length];
        ApplyForwardBackwardFloat32Core(sections, input, output, edge);
        return output;
    }

    internal static void ApplyForwardBackwardFloat32(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<double> input,
        Span<double> output,
        int? padLength = null,
        IppSos32FilterPool? ippFilter = null)
    {
        if (output.Length != input.Length)
        {
            throw new ArgumentException(
                "Float32 forward/backward output length must match the input length.",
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

        ApplyForwardBackwardFloat32Core(sections, input, output, edge, ippFilter);
    }

    internal static void ApplyForwardBackwardFloat32(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<float> input,
        Span<double> output,
        int? padLength = null,
        IppSos32FilterPool? ippFilter = null)
    {
        if (output.Length != input.Length)
        {
            throw new ArgumentException(
                "Float32 forward/backward output length must match the input length.",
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

        ApplyForwardBackwardFloat32Core(sections, input, output, edge, ippFilter);
    }

    internal static void ApplyForwardBackwardFloat32InPlace(
        IReadOnlyList<SosSection> sections,
        Span<double> samples,
        int? padLength = null,
        IppSos32FilterPool? ippFilter = null)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        int edge = padLength ?? DefaultPadLength(sections);
        if (edge < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(padLength));
        }

        ApplyForwardBackwardFloat32Core(sections, samples, samples, edge, ippFilter);
    }

    private static void ApplyForwardBackwardFloat32Core(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<double> input,
        Span<double> output,
        int edge,
        IppSos32FilterPool? ippFilter = null)
    {
        int extendedLength = checked(input.Length + (edge * 2));
        float[] rented = ArrayPool<float>.Shared.Rent(extendedLength);
        try
        {
            Span<float> extended = rented.AsSpan(0, extendedLength);
            if (edge == 0)
            {
                ConvertToFloat32(input, extended);
            }
            else
            {
                WriteOddExtensionFloat32(input, edge, extended);
            }

            ApplyForwardBackwardFloat32InPlace(sections, extended, ippFilter);

            ConvertToFloat64(extended.Slice(edge, input.Length), output);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rented);
        }
    }

    private static void ApplyForwardBackwardFloat32Core(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<float> input,
        Span<double> output,
        int edge,
        IppSos32FilterPool? ippFilter = null)
    {
        int extendedLength = checked(input.Length + (edge * 2));
        float[] rented = ArrayPool<float>.Shared.Rent(extendedLength);
        try
        {
            Span<float> extended = rented.AsSpan(0, extendedLength);
            if (edge == 0)
            {
                input.CopyTo(extended);
            }
            else
            {
                WriteOddExtensionFloat32(input, edge, extended);
            }

            ApplyForwardBackwardFloat32InPlace(sections, extended, ippFilter);

            ConvertToFloat64(extended.Slice(edge, input.Length), output);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rented);
        }
    }

    internal static float[] ApplyForwardBackwardFloat32ToSingle(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<double> input,
        int? padLength = null,
        IppSos32FilterPool? ippFilter = null)
    {
        if (input.IsEmpty)
        {
            return [];
        }

        var output = new float[input.Length];
        ApplyForwardBackwardFloat32ToSingle(sections, input, output, padLength, ippFilter);
        return output;
    }

    internal static void ApplyForwardBackwardFloat32ToSingle(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<double> input,
        Span<float> output,
        int? padLength = null,
        IppSos32FilterPool? ippFilter = null)
    {
        if (output.Length != input.Length)
        {
            throw new ArgumentException(
                "Float32 forward/backward output length must match the input length.",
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

        if (ippFilter is null && sections.Count == 4)
        {
            ApplyForwardBackwardFloat32ToSingleDirect(sections, input, output, edge);
            return;
        }

        int extendedLength = checked(input.Length + (edge * 2));
        float[] rented = ArrayPool<float>.Shared.Rent(extendedLength);
        try
        {
            Span<float> extended = rented.AsSpan(0, extendedLength);
            if (edge == 0)
            {
                ConvertToFloat32(input, extended);
            }
            else
            {
                WriteOddExtensionFloat32(input, edge, extended);
            }

            ApplyForwardBackwardFloat32InPlace(sections, extended, ippFilter);
            extended.Slice(edge, input.Length).CopyTo(output);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rented);
        }
    }

    private static void ApplyForwardBackwardFloat32ToSingleDirect(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<double> input,
        Span<float> output,
        int edge)
    {
        if (edge != 0 && input.Length <= edge)
        {
            throw new ArgumentException("Input length must be greater than pad length.");
        }

        Span<FloatSosSection> floatSections = stackalloc FloatSosSection[4];
        ConvertToFloat32(sections, floatSections);
        Span<float> zi = stackalloc float[8];
        Span<float> state = stackalloc float[8];
        SteadyStateInitialConditionsFloat32(floatSections, zi);

        int edgeStorageLength = checked(edge * 2);
        float[]? rentedEdges = null;
        try
        {
            Span<float> edgeStorage = edgeStorageLength <= 512
                ? stackalloc float[edgeStorageLength]
                : (rentedEdges = ArrayPool<float>.Shared.Rent(edgeStorageLength))
                    .AsSpan(0, edgeStorageLength);
            Span<float> left = edgeStorage[..edge];
            Span<float> right = edgeStorage[edge..];

            if (edge != 0)
            {
                float first = (float)input[0];
                for (int i = 0; i < edge; i++)
                {
                    left[i] = (2.0f * first) - (float)input[edge - i];
                }
            }

            ConvertToFloat32(input, output);

            if (edge != 0)
            {
                float last = (float)input[^1];
                for (int i = 0; i < edge; i++)
                {
                    right[i] = (2.0f * last) - (float)input[input.Length - 2 - i];
                }
            }

            ScaleInitialConditionsFloat32(zi, edge == 0 ? output[0] : left[0], state);
            FloatSosSection firstSection = floatSections[0];
            FloatSosSection secondSection = floatSections[1];
            FloatSosSection thirdSection = floatSections[2];
            FloatSosSection fourthSection = floatSections[3];
            float firstZ1 = state[0];
            float firstZ2 = state[1];
            float secondZ1 = state[2];
            float secondZ2 = state[3];
            float thirdZ1 = state[4];
            float thirdZ2 = state[5];
            float fourthZ1 = state[6];
            float fourthZ2 = state[7];
            for (int segment = 0; segment < 3; segment++)
            {
                Span<float> values = segment == 0 ? left : segment == 1 ? output : right;
                for (int sample = 0; sample < values.Length; sample++)
                {
                    float value = values[sample];
                    float filtered = (firstSection.B0 * value) + firstZ1;
                    firstZ1 = (firstSection.B1 * value) - (firstSection.A1 * filtered) + firstZ2;
                    firstZ2 = (firstSection.B2 * value) - (firstSection.A2 * filtered);

                    value = filtered;
                    filtered = (secondSection.B0 * value) + secondZ1;
                    secondZ1 = (secondSection.B1 * value) - (secondSection.A1 * filtered) + secondZ2;
                    secondZ2 = (secondSection.B2 * value) - (secondSection.A2 * filtered);

                    value = filtered;
                    filtered = (thirdSection.B0 * value) + thirdZ1;
                    thirdZ1 = (thirdSection.B1 * value) - (thirdSection.A1 * filtered) + thirdZ2;
                    thirdZ2 = (thirdSection.B2 * value) - (thirdSection.A2 * filtered);

                    value = filtered;
                    filtered = (fourthSection.B0 * value) + fourthZ1;
                    fourthZ1 = (fourthSection.B1 * value) - (fourthSection.A1 * filtered) + fourthZ2;
                    fourthZ2 = (fourthSection.B2 * value) - (fourthSection.A2 * filtered);
                    values[sample] = filtered;
                }
            }

            ScaleInitialConditionsFloat32(
                zi,
                edge == 0 ? output[^1] : right[^1],
                state);
            firstZ1 = state[0];
            firstZ2 = state[1];
            secondZ1 = state[2];
            secondZ2 = state[3];
            thirdZ1 = state[4];
            thirdZ2 = state[5];
            fourthZ1 = state[6];
            fourthZ2 = state[7];
            for (int segment = 2; segment >= 0; segment--)
            {
                Span<float> values = segment == 0 ? left : segment == 1 ? output : right;
                for (int sample = values.Length - 1; sample >= 0; sample--)
                {
                    float value = values[sample];
                    float filtered = (firstSection.B0 * value) + firstZ1;
                    firstZ1 = (firstSection.B1 * value) - (firstSection.A1 * filtered) + firstZ2;
                    firstZ2 = (firstSection.B2 * value) - (firstSection.A2 * filtered);

                    value = filtered;
                    filtered = (secondSection.B0 * value) + secondZ1;
                    secondZ1 = (secondSection.B1 * value) - (secondSection.A1 * filtered) + secondZ2;
                    secondZ2 = (secondSection.B2 * value) - (secondSection.A2 * filtered);

                    value = filtered;
                    filtered = (thirdSection.B0 * value) + thirdZ1;
                    thirdZ1 = (thirdSection.B1 * value) - (thirdSection.A1 * filtered) + thirdZ2;
                    thirdZ2 = (thirdSection.B2 * value) - (thirdSection.A2 * filtered);

                    value = filtered;
                    filtered = (fourthSection.B0 * value) + fourthZ1;
                    fourthZ1 = (fourthSection.B1 * value) - (fourthSection.A1 * filtered) + fourthZ2;
                    fourthZ2 = (fourthSection.B2 * value) - (fourthSection.A2 * filtered);
                    values[sample] = filtered;
                }
            }
        }
        finally
        {
            if (rentedEdges is not null)
            {
                ArrayPool<float>.Shared.Return(rentedEdges);
            }
        }
    }

    public static float[] ApplyForwardBackwardFloat32(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<float> input,
        int? padLength = null)
        => ApplyForwardBackwardFloat32(sections, input, padLength, groupInSixes: false);

    private static float[] ApplyForwardBackwardFloat32(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<float> input,
        int? padLength,
        bool groupInSixes)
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

        if (edge == 0)
        {
            float[] output = input.ToArray();
            ApplyForwardBackwardFloat32InPlace(sections, output, groupInSixes: groupInSixes);
            return output;
        }

        int extendedLength = checked(input.Length + (edge * 2));
        float[] rented = ArrayPool<float>.Shared.Rent(extendedLength);
        try
        {
            Span<float> extended = rented.AsSpan(0, extendedLength);
            WriteOddExtensionFloat32(input, edge, extended);
            ApplyForwardBackwardFloat32InPlace(sections, extended, groupInSixes: groupInSixes);
            return extended.Slice(edge, input.Length).ToArray();
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rented);
        }
    }

    private static void ApplyForwardBackwardFloat32InPlace(
        IReadOnlyList<SosSection> sections,
        Span<float> values,
        IppSos32FilterPool? ippFilter = null,
        bool groupInSixes = false)
    {
        if (ippFilter is not null)
        {
            ippFilter.ApplyForwardBackwardInPlace(values);
            return;
        }

        const int MaxStackSections = 32;
        Span<FloatSosSection> floatSections = sections.Count <= MaxStackSections
            ? stackalloc FloatSosSection[sections.Count]
            : new FloatSosSection[sections.Count];
        ConvertToFloat32(sections, floatSections);
        ApplyForwardBackwardFloat32InPlace(floatSections, values, groupInSixes);
    }

    private static void ApplyForwardBackwardFloat32InPlace(
        ReadOnlySpan<FloatSosSection> floatSections,
        Span<float> values,
        bool groupInSixes)
    {
        const int MaxStackSections = 32;
        int stateLength = checked(floatSections.Length * 2);
        Span<float> zi = floatSections.Length <= MaxStackSections
            ? stackalloc float[stateLength]
            : new float[stateLength];
        SteadyStateInitialConditionsFloat32(floatSections, zi);
        ApplyForwardBackwardFloat32InPlace(floatSections, zi, values, groupInSixes);
    }

    private static void ApplyForwardBackwardFloat32InPlace(
        ReadOnlySpan<FloatSosSection> floatSections,
        ReadOnlySpan<float> zi,
        Span<float> values,
        bool groupInSixes)
    {
        const int MaxStackSections = 32;
        Span<float> scaledZi = floatSections.Length <= MaxStackSections
            ? stackalloc float[zi.Length]
            : new float[zi.Length];
        ScaleInitialConditionsFloat32(zi, values[0], scaledZi);
        const int GroupSize = 6;
        if (!groupInSixes || floatSections.Length <= GroupSize)
        {
            ApplyForwardFloat32InPlace(floatSections, values, scaledZi);
            ScaleInitialConditionsFloat32(zi, values[^1], scaledZi);
            ApplyBackwardFloat32InPlace(floatSections, values, scaledZi);
            return;
        }

        // Keep the cascade order and precomputed initial states for each pass.
        // Specialized kernels reuse local state for each group.
        for (int section = 0; section < floatSections.Length; section += GroupSize)
        {
            int count = Math.Min(GroupSize, floatSections.Length - section);
            ApplyForwardFloat32InPlace(
                floatSections.Slice(section, count), values, scaledZi.Slice(2 * section, 2 * count));
        }

        ScaleInitialConditionsFloat32(zi, values[^1], scaledZi);
        for (int section = 0; section < floatSections.Length; section += GroupSize)
        {
            int count = Math.Min(GroupSize, floatSections.Length - section);
            ApplyBackwardFloat32InPlace(
                floatSections.Slice(section, count), values, scaledZi.Slice(2 * section, 2 * count));
        }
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

    private static void ApplyForwardFloat32InPlace(
        ReadOnlySpan<FloatSosSection> sections,
        Span<float> values,
        ReadOnlySpan<float> initialConditions)
    {
        if (initialConditions.Length != checked(sections.Length * 2))
        {
            throw new ArgumentException("Initial condition span must have shape [sections, 2].", nameof(initialConditions));
        }

        // Preserve sample-major order while keeping common recursive states in registers.
        if (sections.Length == 1)
        {
            FloatSosSection section = sections[0];
            float z1 = initialConditions[0];
            float z2 = initialConditions[1];
            for (int sample = 0; sample < values.Length; sample++)
            {
                float value = values[sample];
                float filtered = (section.B0 * value) + z1;
                z1 = (section.B1 * value) - (section.A1 * filtered) + z2;
                z2 = (section.B2 * value) - (section.A2 * filtered);
                values[sample] = filtered;
            }

            return;
        }

        if (sections.Length == 2)
        {
            FloatSosSection first = sections[0];
            FloatSosSection second = sections[1];
            float firstZ1 = initialConditions[0];
            float firstZ2 = initialConditions[1];
            float secondZ1 = initialConditions[2];
            float secondZ2 = initialConditions[3];
            for (int sample = 0; sample < values.Length; sample++)
            {
                float value = values[sample];
                float filtered = (first.B0 * value) + firstZ1;
                firstZ1 = (first.B1 * value) - (first.A1 * filtered) + firstZ2;
                firstZ2 = (first.B2 * value) - (first.A2 * filtered);

                value = filtered;
                filtered = (second.B0 * value) + secondZ1;
                secondZ1 = (second.B1 * value) - (second.A1 * filtered) + secondZ2;
                secondZ2 = (second.B2 * value) - (second.A2 * filtered);
                values[sample] = filtered;
            }

            return;
        }

        if (sections.Length == 4)
        {
            FloatSosSection first = sections[0];
            FloatSosSection second = sections[1];
            FloatSosSection third = sections[2];
            FloatSosSection fourth = sections[3];
            float firstZ1 = initialConditions[0];
            float firstZ2 = initialConditions[1];
            float secondZ1 = initialConditions[2];
            float secondZ2 = initialConditions[3];
            float thirdZ1 = initialConditions[4];
            float thirdZ2 = initialConditions[5];
            float fourthZ1 = initialConditions[6];
            float fourthZ2 = initialConditions[7];
            for (int sample = 0; sample < values.Length; sample++)
            {
                float value = values[sample];
                float filtered = (first.B0 * value) + firstZ1;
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
                values[sample] = filtered;
            }

            return;
        }

        if (sections.Length == 6)
        {
            FloatSosSection first = sections[0];
            FloatSosSection second = sections[1];
            FloatSosSection third = sections[2];
            FloatSosSection fourth = sections[3];
            FloatSosSection fifth = sections[4];
            FloatSosSection sixth = sections[5];
            float firstZ1 = initialConditions[0];
            float firstZ2 = initialConditions[1];
            float secondZ1 = initialConditions[2];
            float secondZ2 = initialConditions[3];
            float thirdZ1 = initialConditions[4];
            float thirdZ2 = initialConditions[5];
            float fourthZ1 = initialConditions[6];
            float fourthZ2 = initialConditions[7];
            float fifthZ1 = initialConditions[8];
            float fifthZ2 = initialConditions[9];
            float sixthZ1 = initialConditions[10];
            float sixthZ2 = initialConditions[11];
            for (int sample = 0; sample < values.Length; sample++)
            {
                float value = values[sample];
                float filtered = (first.B0 * value) + firstZ1;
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

                value = filtered;
                filtered = (fifth.B0 * value) + fifthZ1;
                fifthZ1 = (fifth.B1 * value) - (fifth.A1 * filtered) + fifthZ2;
                fifthZ2 = (fifth.B2 * value) - (fifth.A2 * filtered);

                value = filtered;
                filtered = (sixth.B0 * value) + sixthZ1;
                sixthZ1 = (sixth.B1 * value) - (sixth.A1 * filtered) + sixthZ2;
                sixthZ2 = (sixth.B2 * value) - (sixth.A2 * filtered);
                values[sample] = filtered;
            }

            return;
        }

        // Two floats per section keep the stack branch bounded to 256 bytes.
        Span<float> states = sections.Length <= 32
            ? stackalloc float[sections.Length * 2]
            : new float[sections.Length * 2];
        for (int sectionIndex = 0; sectionIndex < sections.Length; sectionIndex++)
        {
            int stateOffset = sectionIndex * 2;
            states[stateOffset] = initialConditions[stateOffset];
            states[stateOffset + 1] = initialConditions[stateOffset + 1];
        }

        ref float stateReference = ref MemoryMarshal.GetReference(states);
        for (int sample = 0; sample < values.Length; sample++)
        {
            float value = values[sample];
            for (int sectionIndex = 0; sectionIndex < sections.Length; sectionIndex++)
            {
                FloatSosSection section = sections[sectionIndex];
                int stateOffset = sectionIndex * 2;
                float filtered =
                    (section.B0 * value) + Unsafe.Add(ref stateReference, stateOffset);
                Unsafe.Add(ref stateReference, stateOffset) =
                    (section.B1 * value) - (section.A1 * filtered) +
                    Unsafe.Add(ref stateReference, stateOffset + 1);
                Unsafe.Add(ref stateReference, stateOffset + 1) =
                    (section.B2 * value) - (section.A2 * filtered);
                value = filtered;
            }

            values[sample] = value;
        }
    }

    private static void ApplyBackwardFloat32InPlace(
        ReadOnlySpan<FloatSosSection> sections,
        Span<float> values,
        ReadOnlySpan<float> initialConditions)
    {
        if (initialConditions.Length != checked(sections.Length * 2))
        {
            throw new ArgumentException("Initial condition span must have shape [sections, 2].", nameof(initialConditions));
        }

        if (sections.Length == 1)
        {
            FloatSosSection section = sections[0];
            float z1 = initialConditions[0];
            float z2 = initialConditions[1];
            for (int sample = values.Length - 1; sample >= 0; sample--)
            {
                float value = values[sample];
                float filtered = (section.B0 * value) + z1;
                z1 = (section.B1 * value) - (section.A1 * filtered) + z2;
                z2 = (section.B2 * value) - (section.A2 * filtered);
                values[sample] = filtered;
            }

            return;
        }

        if (sections.Length == 2)
        {
            FloatSosSection first = sections[0];
            FloatSosSection second = sections[1];
            float firstZ1 = initialConditions[0];
            float firstZ2 = initialConditions[1];
            float secondZ1 = initialConditions[2];
            float secondZ2 = initialConditions[3];
            for (int sample = values.Length - 1; sample >= 0; sample--)
            {
                float value = values[sample];
                float filtered = (first.B0 * value) + firstZ1;
                firstZ1 = (first.B1 * value) - (first.A1 * filtered) + firstZ2;
                firstZ2 = (first.B2 * value) - (first.A2 * filtered);

                value = filtered;
                filtered = (second.B0 * value) + secondZ1;
                secondZ1 = (second.B1 * value) - (second.A1 * filtered) + secondZ2;
                secondZ2 = (second.B2 * value) - (second.A2 * filtered);
                values[sample] = filtered;
            }

            return;
        }

        if (sections.Length == 4)
        {
            FloatSosSection first = sections[0];
            FloatSosSection second = sections[1];
            FloatSosSection third = sections[2];
            FloatSosSection fourth = sections[3];
            float firstZ1 = initialConditions[0];
            float firstZ2 = initialConditions[1];
            float secondZ1 = initialConditions[2];
            float secondZ2 = initialConditions[3];
            float thirdZ1 = initialConditions[4];
            float thirdZ2 = initialConditions[5];
            float fourthZ1 = initialConditions[6];
            float fourthZ2 = initialConditions[7];
            for (int sample = values.Length - 1; sample >= 0; sample--)
            {
                float value = values[sample];
                float filtered = (first.B0 * value) + firstZ1;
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
                values[sample] = filtered;
            }

            return;
        }

        if (sections.Length == 6)
        {
            FloatSosSection first = sections[0];
            FloatSosSection second = sections[1];
            FloatSosSection third = sections[2];
            FloatSosSection fourth = sections[3];
            FloatSosSection fifth = sections[4];
            FloatSosSection sixth = sections[5];
            float firstZ1 = initialConditions[0];
            float firstZ2 = initialConditions[1];
            float secondZ1 = initialConditions[2];
            float secondZ2 = initialConditions[3];
            float thirdZ1 = initialConditions[4];
            float thirdZ2 = initialConditions[5];
            float fourthZ1 = initialConditions[6];
            float fourthZ2 = initialConditions[7];
            float fifthZ1 = initialConditions[8];
            float fifthZ2 = initialConditions[9];
            float sixthZ1 = initialConditions[10];
            float sixthZ2 = initialConditions[11];
            for (int sample = values.Length - 1; sample >= 0; sample--)
            {
                float value = values[sample];
                float filtered = (first.B0 * value) + firstZ1;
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

                value = filtered;
                filtered = (fifth.B0 * value) + fifthZ1;
                fifthZ1 = (fifth.B1 * value) - (fifth.A1 * filtered) + fifthZ2;
                fifthZ2 = (fifth.B2 * value) - (fifth.A2 * filtered);

                value = filtered;
                filtered = (sixth.B0 * value) + sixthZ1;
                sixthZ1 = (sixth.B1 * value) - (sixth.A1 * filtered) + sixthZ2;
                sixthZ2 = (sixth.B2 * value) - (sixth.A2 * filtered);
                values[sample] = filtered;
            }

            return;
        }

        Span<float> states = sections.Length <= 32
            ? stackalloc float[sections.Length * 2]
            : new float[sections.Length * 2];
        for (int sectionIndex = 0; sectionIndex < sections.Length; sectionIndex++)
        {
            int stateOffset = sectionIndex * 2;
            states[stateOffset] = initialConditions[stateOffset];
            states[stateOffset + 1] = initialConditions[stateOffset + 1];
        }

        ref float stateReference = ref MemoryMarshal.GetReference(states);
        for (int sample = values.Length - 1; sample >= 0; sample--)
        {
            float value = values[sample];
            for (int sectionIndex = 0; sectionIndex < sections.Length; sectionIndex++)
            {
                FloatSosSection section = sections[sectionIndex];
                int stateOffset = sectionIndex * 2;
                float filtered =
                    (section.B0 * value) + Unsafe.Add(ref stateReference, stateOffset);
                Unsafe.Add(ref stateReference, stateOffset) =
                    (section.B1 * value) - (section.A1 * filtered) +
                    Unsafe.Add(ref stateReference, stateOffset + 1);
                Unsafe.Add(ref stateReference, stateOffset + 1) =
                    (section.B2 * value) - (section.A2 * filtered);
                value = filtered;
            }

            values[sample] = value;
        }
    }

    private static void ConvertToFloat32(
        IReadOnlyList<SosSection> sections,
        Span<FloatSosSection> output)
    {
        if (output.Length != sections.Count)
        {
            throw new ArgumentException(
                "Float SOS destination length must match the section count.",
                nameof(output));
        }

        for (int i = 0; i < sections.Count; i++)
        {
            SosSection section = sections[i];
            output[i] = new FloatSosSection(
                (float)section.B0,
                (float)section.B1,
                (float)section.B2,
                (float)section.A0,
                (float)section.A1,
                (float)section.A2);
        }
    }

    private static float[] ConvertToFloat32(ReadOnlySpan<double> input)
    {
        var output = new float[input.Length];
        ConvertToFloat32(input, output);
        return output;
    }

    private static unsafe void ConvertToFloat32(ReadOnlySpan<double> input, Span<float> output)
    {
        if (output.Length < input.Length)
        {
            throw new ArgumentException("Output span is shorter than the input span.", nameof(output));
        }

        int index = 0;
        if (Avx.IsSupported)
        {
            fixed (double* inputPointer = input)
            fixed (float* outputPointer = output)
            {
                int vectorizedEnd = input.Length - (input.Length % 4);
                for (; index < vectorizedEnd; index += 4)
                {
                    Sse.Store(
                        outputPointer + index,
                        Avx.ConvertToVector128Single(Avx.LoadVector256(inputPointer + index)));
                }
            }
        }

        for (; index < input.Length; index++)
        {
            output[index] = (float)input[index];
        }
    }

    private static unsafe void ConvertToFloat64(ReadOnlySpan<float> input, Span<double> output)
    {
        if (output.Length < input.Length)
        {
            throw new ArgumentException("Output span is shorter than the input span.", nameof(output));
        }

        int index = 0;
        if (Avx.IsSupported)
        {
            fixed (float* inputPointer = input)
            fixed (double* outputPointer = output)
            {
                int vectorizedEnd = input.Length - (input.Length % 4);
                for (; index < vectorizedEnd; index += 4)
                {
                    Avx.Store(
                        outputPointer + index,
                        Avx.ConvertToVector256Double(Sse.LoadVector128(inputPointer + index)));
                }
            }
        }

        for (; index < input.Length; index++)
        {
            output[index] = input[index];
        }
    }

    private static void SteadyStateInitialConditionsFloat32(
        ReadOnlySpan<FloatSosSection> sections,
        Span<float> zi)
    {
        if (zi.Length != checked(sections.Length * 2))
        {
            throw new ArgumentException("Initial condition span must have shape [sections, 2].", nameof(zi));
        }

        float scale = 1.0f;
        for (int i = 0; i < sections.Length; i++)
        {
            FloatSosSection section = sections[i];
            float firstTerm = section.B1 - (section.A1 * section.B0);
            float secondTerm = section.B2 - (section.A2 * section.B0);
            float numeratorSum = (0.0f + firstTerm) + secondTerm;
            float denominatorSum = (1.0f + section.A1) + section.A2;
            float z0 = numeratorSum / denominatorSum;
            float z1 = ((1.0f + section.A1) * z0) - firstTerm;
            int stateOffset = i * 2;
            zi[stateOffset] = scale * z0;
            zi[stateOffset + 1] = scale * z1;

            float numeratorDc = ((0.0f + section.B0) + section.B1) + section.B2;
            float denominatorDc = ((0.0f + section.A0) + section.A1) + section.A2;
            scale *= numeratorDc / denominatorDc;
        }
    }

    private static void ScaleInitialConditionsFloat32(
        ReadOnlySpan<float> zi,
        float scale,
        Span<float> output)
    {
        if (output.Length != zi.Length)
        {
            throw new ArgumentException(
                "Scaled initial condition span must match the source span.",
                nameof(output));
        }

        for (int i = 0; i < zi.Length; i += 2)
        {
            output[i] = zi[i] * scale;
            output[i + 1] = zi[i + 1] * scale;
        }
    }

    private static void WriteOddExtension(
        ReadOnlySpan<double> input,
        int edge,
        Span<double> output)
    {
        if (input.Length <= edge)
        {
            throw new ArgumentException("Input length must be greater than pad length.");
        }

        int outputLength = checked(input.Length + (edge * 2));
        if (output.Length < outputLength)
        {
            throw new ArgumentException("Output span is shorter than the extended input.", nameof(output));
        }

        double first = input[0];
        for (int i = 0; i < edge; i++)
        {
            output[i] = (2.0 * first) - input[edge - i];
        }

        input.CopyTo(output.Slice(edge, input.Length));

        double last = input[^1];
        for (int i = 0; i < edge; i++)
        {
            output[edge + input.Length + i] = (2.0 * last) - input[input.Length - 2 - i];
        }
    }

    private static void WriteOddExtensionFloat32(
        ReadOnlySpan<float> input,
        int edge,
        Span<float> output)
    {
        if (input.Length <= edge)
        {
            throw new ArgumentException("Input length must be greater than pad length.");
        }

        int outputLength = checked(input.Length + (edge * 2));
        if (output.Length < outputLength)
        {
            throw new ArgumentException("Output span is shorter than the extended input.", nameof(output));
        }

        WriteOddExtensionEdgesFloat32(input, output[..edge], output.Slice(edge + input.Length, edge));
        input.CopyTo(output.Slice(edge, input.Length));
    }

    private static void WriteOddExtensionEdgesFloat32(
        ReadOnlySpan<float> input,
        Span<float> left,
        Span<float> right)
    {
        float first = input[0];
        float last = input[^1];
        for (int i = 0; i < left.Length; i++)
        {
            left[i] = (2.0f * first) - input[left.Length - i];
            right[i] = (2.0f * last) - input[input.Length - 2 - i];
        }
    }

    private static void WriteOddExtensionFloat32(
        ReadOnlySpan<double> input,
        int edge,
        Span<float> output)
    {
        if (input.Length <= edge)
        {
            throw new ArgumentException("Input length must be greater than pad length.");
        }

        int outputLength = checked(input.Length + (edge * 2));
        if (output.Length < outputLength)
        {
            throw new ArgumentException("Output span is shorter than the extended input.", nameof(output));
        }

        float first = (float)input[0];
        for (int i = 0; i < edge; i++)
        {
            output[i] = (2.0f * first) - (float)input[edge - i];
        }

        ConvertToFloat32(input, output.Slice(edge, input.Length));

        float last = (float)input[^1];
        for (int i = 0; i < edge; i++)
        {
            output[edge + input.Length + i] = (2.0f * last) - (float)input[input.Length - 2 - i];
        }
    }
}
