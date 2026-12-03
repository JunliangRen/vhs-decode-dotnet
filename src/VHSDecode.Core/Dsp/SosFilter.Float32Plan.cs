using System.Buffers;

namespace VHSDecode.Core.Dsp;

public static partial class SosFilter
{
    internal static float[] CreateFloat32InitialState(IReadOnlyList<SosSection> sections)
    {
        const int MaxStackSections = 32;
        Span<FloatSosSection> coefficients = sections.Count <= MaxStackSections
            ? stackalloc FloatSosSection[sections.Count]
            : new FloatSosSection[sections.Count];
        ConvertToFloat32(sections, coefficients);
        return CreateFloat32InitialState(coefficients);
    }

    private static float[] CreateFloat32InitialState(ReadOnlySpan<FloatSosSection> coefficients)
    {
        var initialState = new float[checked(2 * coefficients.Length)];
        SteadyStateInitialConditionsFloat32(coefficients, initialState);
        return initialState;
    }

    internal sealed class Float32Plan
    {
        private readonly FloatSosSection[] _sections;
        private readonly float[] _initialState;

        internal Float32Plan(IReadOnlyList<SosSection> sections)
        {
            SosSection[] snapshot = sections.ToArray();
            PadLength = DefaultPadLength(snapshot);
            _sections = new FloatSosSection[snapshot.Length];
            ConvertToFloat32(snapshot, _sections);
            _initialState = CreateFloat32InitialState(_sections);
        }

        internal int PadLength { get; }
        internal ReadOnlySpan<FloatSosSection> Sections => _sections;
        internal ReadOnlySpan<float> InitialState => _initialState;

        internal int RequiredScratchLength(int inputLength, int? padLength = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(inputLength);
            int edge = padLength ?? PadLength;
            ArgumentOutOfRangeException.ThrowIfNegative(edge, nameof(padLength));
            return inputLength == 0 || edge == 0 ? 0 : checked(inputLength + 2 * edge);
        }

        internal float[] Apply(ReadOnlySpan<float> input, bool groupInSixes = false)
        {
            if (input.IsEmpty)
            {
                return [];
            }

            var output = new float[input.Length];
            float[] rented = ArrayPool<float>.Shared.Rent(RequiredScratchLength(input.Length));
            try
            {
                Apply(input, output, rented, groupInSixes: groupInSixes);
                return output;
            }
            finally
            {
                ArrayPool<float>.Shared.Return(rented);
            }
        }

        // Padded application borrows scratch only for the two passes. The destination may overlap the input.
        internal void Apply(
            ReadOnlySpan<float> input,
            Span<float> output,
            Span<float> scratch,
            int? padLength = null,
            bool groupInSixes = false)
        {
            if (input.Length != output.Length)
            {
                throw new ArgumentException("Filter output length must match the input length.", nameof(output));
            }

            if (input.IsEmpty)
            {
                return;
            }

            int edge = padLength ?? PadLength;
            int length = RequiredScratchLength(input.Length, padLength);
            if (edge == 0)
            {
                input.CopyTo(output);
                Filter(output, groupInSixes);
                return;
            }

            if (scratch.Length < length)
            {
                throw new ArgumentException("Filter scratch is too short for the padded input.", nameof(scratch));
            }

            Span<float> extended = scratch[..length];
            if (extended.Overlaps(input) || extended.Overlaps(output))
            {
                throw new ArgumentException("Filter scratch must not overlap the input or output.", nameof(scratch));
            }

            WriteOddExtensionFloat32(input, edge, extended);
            Filter(extended, groupInSixes);
            extended.Slice(edge, input.Length).CopyTo(output);
        }

        private void Filter(Span<float> values, bool groupInSixes)
            => ApplyForwardBackwardFloat32InPlace(_sections, _initialState, values, groupInSixes);
    }
}
