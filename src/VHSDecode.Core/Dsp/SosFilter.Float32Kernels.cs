using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace VHSDecode.Core.Dsp;

public static partial class SosFilter
{
    internal readonly record struct FloatSosSection(
        float B0,
        float B1,
        float B2,
        float A0,
        float A1,
        float A2);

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
}
