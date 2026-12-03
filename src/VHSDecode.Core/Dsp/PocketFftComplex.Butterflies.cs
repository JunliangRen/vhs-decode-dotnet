// Radix-2/4/8 complex FFT adapted from pocketfft's BSD-3-Clause implementation.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VHSDecode.Core.Dsp;

public static partial class PocketFftComplex
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Value Add(Value left, Value right)
        => new(left.Real + right.Real, left.Imaginary + right.Imaginary);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Value Subtract(Value left, Value right)
        => new(left.Real - right.Real, left.Imaginary - right.Imaginary);

    private static Value Scale(Value value, double scale)
        => new(value.Real * scale, value.Imaginary * scale);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pair(out Value sum, out Value difference, Value left, Value right)
    {
        sum = Add(left, right);
        difference = Subtract(left, right);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pair(
        out Vector256<double> sum,
        out Vector256<double> difference,
        Vector256<double> left,
        Vector256<double> right)
    {
        sum = Avx.Add(left, right);
        difference = Avx.Subtract(left, right);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PairInPlace(ref Value left, ref Value right)
    {
        Value originalLeft = left;
        left = Add(left, right);
        right = Subtract(originalLeft, right);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PairInPlace(
        ref Vector256<double> left,
        ref Vector256<double> right)
    {
        Vector256<double> originalLeft = left;
        left = Avx.Add(left, right);
        right = Avx.Subtract(originalLeft, right);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> LoadTwoValues(ref Value start, int index)
    {
        ref byte address = ref Unsafe.As<Value, byte>(ref Unsafe.Add(ref start, index));
        return Unsafe.ReadUnaligned<Vector256<double>>(ref address);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTwoValues(
        ref Value start,
        int index,
        Vector256<double> value)
    {
        ref byte address = ref Unsafe.As<Value, byte>(ref Unsafe.Add(ref start, index));
        Unsafe.WriteUnaligned(ref address, value);
    }

    private static Value SpecialMultiply(Value left, Value right, bool forward)
    {
        return forward
            ? new Value(
                (left.Real * right.Real) + (left.Imaginary * right.Imaginary),
                (left.Imaginary * right.Real) - (left.Real * right.Imaginary))
            : new Value(
                (left.Real * right.Real) - (left.Imaginary * right.Imaginary),
                (left.Real * right.Imaginary) + (left.Imaginary * right.Real));
    }

    private static Value RotateX90(Value value, bool forward)
        => forward
            ? new Value(value.Imaginary, -value.Real)
            : new Value(-value.Imaginary, value.Real);

    private static Value RotateX45(Value value, bool forward)
    {
        const double HalfSqrt2 = 0.707106781186547524400844362104849;
        return forward
            ? new Value(
                HalfSqrt2 * (value.Real + value.Imaginary),
                HalfSqrt2 * (value.Imaginary - value.Real))
            : new Value(
                HalfSqrt2 * (value.Real - value.Imaginary),
                HalfSqrt2 * (value.Imaginary + value.Real));
    }

    private static Value RotateX135(Value value, bool forward)
    {
        const double HalfSqrt2 = 0.707106781186547524400844362104849;
        return forward
            ? new Value(
                HalfSqrt2 * (value.Imaginary - value.Real),
                HalfSqrt2 * (-value.Real - value.Imaginary))
            : new Value(
                HalfSqrt2 * (-value.Real - value.Imaginary),
                HalfSqrt2 * (value.Real - value.Imaginary));
    }

    private sealed partial class Plan
    {
        private static void Pass2(
            int ido,
            int l1,
            ReadOnlySpan<Value> input,
            Span<Value> output,
            Value[] twiddles,
            bool forward)
        {
            for (int k = 0; k < l1; k++)
            {
                Value left = input[InputIndex(0, 0, k, ido, 2)];
                Value right = input[InputIndex(0, 1, k, ido, 2)];
                Pair(out Value sum, out Value difference, left, right);
                output[OutputIndex(0, k, 0, ido, l1)] = sum;
                output[OutputIndex(0, k, 1, ido, l1)] = difference;
                for (int i = 1; i < ido; i++)
                {
                    left = input[InputIndex(i, 0, k, ido, 2)];
                    right = input[InputIndex(i, 1, k, ido, 2)];
                    output[OutputIndex(i, k, 0, ido, l1)] = Add(left, right);
                    output[OutputIndex(i, k, 1, ido, l1)] = SpecialMultiply(
                        Subtract(left, right),
                        Twiddle(twiddles, 0, i, ido),
                        forward);
                }
            }
        }

        private static void Pass4(
            int ido,
            int l1,
            ReadOnlySpan<Value> input,
            Span<Value> output,
            Value[] twiddles,
            bool forward)
        {
            for (int k = 0; k < l1; k++)
            {
                Pass4FirstIndex(ido, l1, input, output, k, forward);
                for (int i = 1; i < ido; i++)
                {
                    Value c0 = input[InputIndex(i, 0, k, ido, 4)];
                    Value c1 = input[InputIndex(i, 1, k, ido, 4)];
                    Value c2 = input[InputIndex(i, 2, k, ido, 4)];
                    Value c3 = input[InputIndex(i, 3, k, ido, 4)];
                    Pair(out Value t2, out Value t1, c0, c2);
                    Pair(out Value t3, out Value t4, c1, c3);
                    t4 = RotateX90(t4, forward);
                    output[OutputIndex(i, k, 0, ido, l1)] = Add(t2, t3);
                    output[OutputIndex(i, k, 1, ido, l1)] = SpecialMultiply(
                        Add(t1, t4),
                        Twiddle(twiddles, 0, i, ido),
                        forward);
                    output[OutputIndex(i, k, 2, ido, l1)] = SpecialMultiply(
                        Subtract(t2, t3),
                        Twiddle(twiddles, 1, i, ido),
                        forward);
                    output[OutputIndex(i, k, 3, ido, l1)] = SpecialMultiply(
                        Subtract(t1, t4),
                        Twiddle(twiddles, 2, i, ido),
                        forward);
                }
            }
        }

        private static void Pass4FirstIndex(
            int ido,
            int l1,
            ReadOnlySpan<Value> input,
            Span<Value> output,
            int k,
            bool forward)
        {
            Pair(
                out Value t2,
                out Value t1,
                input[InputIndex(0, 0, k, ido, 4)],
                input[InputIndex(0, 2, k, ido, 4)]);
            Pair(
                out Value t3,
                out Value t4,
                input[InputIndex(0, 1, k, ido, 4)],
                input[InputIndex(0, 3, k, ido, 4)]);
            t4 = RotateX90(t4, forward);
            Pair(out Value output0, out Value output2, t2, t3);
            Pair(out Value output1, out Value output3, t1, t4);
            output[OutputIndex(0, k, 0, ido, l1)] = output0;
            output[OutputIndex(0, k, 1, ido, l1)] = output1;
            output[OutputIndex(0, k, 2, ido, l1)] = output2;
            output[OutputIndex(0, k, 3, ido, l1)] = output3;
        }
    }
}
