using System.Buffers;

namespace VHSDecode.Core.Dsp;

public static partial class SosFilter
{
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
        IReadOnlyList<SosSection>? sections,
        ReadOnlySpan<double> input,
        Span<double> output,
        int edge,
        IppSos32FilterPool? ippFilter = null,
        Float32Plan? plan = null)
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

            ApplyPaddedFloat32(sections, extended, ippFilter, plan);

            ConvertToFloat64(extended.Slice(edge, input.Length), output);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rented);
        }
    }

    private static void ApplyForwardBackwardFloat32Core(
        IReadOnlyList<SosSection>? sections,
        ReadOnlySpan<float> input,
        Span<double> output,
        int edge,
        IppSos32FilterPool? ippFilter = null,
        Float32Plan? plan = null)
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

            ApplyPaddedFloat32(sections, extended, ippFilter, plan);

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

        ApplyForwardBackwardFloat32ToSinglePadded(sections, input, output, edge, ippFilter);
    }

    private static void ApplyForwardBackwardFloat32ToSinglePadded(
        IReadOnlyList<SosSection>? sections,
        ReadOnlySpan<double> input,
        Span<float> output,
        int edge,
        IppSos32FilterPool? ippFilter = null,
        Float32Plan? plan = null)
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

            ApplyPaddedFloat32(sections, extended, ippFilter, plan);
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
        ValidateDirectFloat32Padding(input.Length, edge);
        Span<FloatSosSection> floatSections = stackalloc FloatSosSection[4];
        ConvertToFloat32(sections, floatSections);
        Span<float> zi = stackalloc float[8];
        SteadyStateInitialConditionsFloat32(floatSections, zi);
        ApplyForwardBackwardFloat32ToSingleDirect(floatSections, zi, input, output, edge);
    }

    private static void ValidateDirectFloat32Padding(int inputLength, int edge)
    {
        if (edge != 0 && inputLength <= edge)
        {
            throw new ArgumentException("Input length must be greater than pad length.");
        }
    }

    private static void ApplyForwardBackwardFloat32ToSingleDirect(
        ReadOnlySpan<FloatSosSection> floatSections,
        ReadOnlySpan<float> zi,
        ReadOnlySpan<double> input,
        Span<float> output,
        int edge)
    {
        Span<float> state = stackalloc float[8];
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

    private static void ApplyPaddedFloat32(
        IReadOnlyList<SosSection>? sections, Span<float> values,
        IppSos32FilterPool? ippFilter, Float32Plan? plan)
    {
        if (plan is null)
        {
            ApplyForwardBackwardFloat32InPlace(sections!, values, ippFilter);
        }
        else
        {
            plan.Filter(values, groupInSixes: false);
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
}
