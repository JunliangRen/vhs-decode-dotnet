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

        internal void ApplyToDouble(ReadOnlySpan<double> input, Span<double> output, int? padLength = null)
        {
            ValidateOutputLength(input.Length, output.Length);
            if (!input.IsEmpty)
            {
                ApplyForwardBackwardFloat32Core(
                    sections: null, input, output, GetPadLength(padLength), plan: this);
            }
        }

        internal void ApplyToDouble(ReadOnlySpan<float> input, Span<double> output, int? padLength = null)
        {
            ValidateOutputLength(input.Length, output.Length);
            if (!input.IsEmpty)
            {
                ApplyForwardBackwardFloat32Core(
                    sections: null, input, output, GetPadLength(padLength), plan: this);
            }
        }

        internal void ApplyToSingle(ReadOnlySpan<double> input, Span<float> output, int? padLength = null)
        {
            ValidateOutputLength(input.Length, output.Length);
            if (input.IsEmpty)
            {
                return;
            }

            int edge = GetPadLength(padLength);
            if (_sections.Length == 4)
            {
                ValidateDirectFloat32Padding(input.Length, edge);
                ApplyForwardBackwardFloat32ToSingleDirect(_sections, _initialState, input, output, edge);
                return;
            }

            ApplyForwardBackwardFloat32ToSinglePadded(sections: null, input, output, edge, plan: this);
        }

        private int GetPadLength(int? padLength)
        {
            int edge = padLength ?? PadLength;
            if (edge < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(padLength));
            }

            return edge;
        }

        private static void ValidateOutputLength(int inputLength, int outputLength)
        {
            if (outputLength != inputLength)
            {
                throw new ArgumentException(
                    "Float32 forward/backward output length must match the input length.", "output");
            }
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

        internal void Filter(Span<float> values, bool groupInSixes)
            => ApplyForwardBackwardFloat32InPlace(_sections, _initialState, values, groupInSixes);
    }
}
