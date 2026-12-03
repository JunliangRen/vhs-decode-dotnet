// Float32 mixed-radix complex FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftComplex32
{
    private readonly record struct Value(float Real, float Imaginary);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> LoadValueVector(Value[] values, int index)
    {
        ref Value valueReference = ref MemoryMarshal.GetArrayDataReference(values);
        ref float componentReference = ref Unsafe.As<Value, float>(ref valueReference);
        return Vector256.LoadUnsafe(
            ref componentReference,
            (nuint)(index * 2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreValueVector(
        Value[] values,
        int index,
        Vector256<float> vector)
    {
        ref Value valueReference = ref MemoryMarshal.GetArrayDataReference(values);
        ref float componentReference = ref Unsafe.As<Value, float>(ref valueReference);
        vector.StoreUnsafe(
            ref componentReference,
            (nuint)(index * 2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AreSafeForPass5Vector(
        Vector256<float> first,
        Vector256<float> second,
        Vector256<float> third,
        Vector256<float> fourth,
        Vector256<float> fifth)
    {
        Vector256<float> finite = Avx.And(
            Avx.Compare(
                Avx.And(first, FloatAbsoluteValueMask),
                FloatPass5MaximumSafeMagnitude,
                FloatComparisonMode.OrderedLessThanOrEqualNonSignaling),
            Avx.Compare(
                Avx.And(second, FloatAbsoluteValueMask),
                FloatPass5MaximumSafeMagnitude,
                FloatComparisonMode.OrderedLessThanOrEqualNonSignaling));
        finite = Avx.And(
            finite,
            Avx.Compare(
                Avx.And(third, FloatAbsoluteValueMask),
                FloatPass5MaximumSafeMagnitude,
                FloatComparisonMode.OrderedLessThanOrEqualNonSignaling));
        finite = Avx.And(
            finite,
            Avx.Compare(
                Avx.And(fourth, FloatAbsoluteValueMask),
                FloatPass5MaximumSafeMagnitude,
                FloatComparisonMode.OrderedLessThanOrEqualNonSignaling));
        finite = Avx.And(
            finite,
            Avx.Compare(
                Avx.And(fifth, FloatAbsoluteValueMask),
                FloatPass5MaximumSafeMagnitude,
                FloatComparisonMode.OrderedLessThanOrEqualNonSignaling));
        return Avx.MoveMask(finite) == 0xFF;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AreSafeForPass3Vector(
        Vector256<float> first,
        Vector256<float> second,
        Vector256<float> third)
    {
        Vector256<float> finite = Avx.And(
            Avx.Compare(
                Avx.And(first, FloatAbsoluteValueMask),
                FloatPass3MaximumSafeMagnitude,
                FloatComparisonMode.OrderedLessThanOrEqualNonSignaling),
            Avx.Compare(
                Avx.And(second, FloatAbsoluteValueMask),
                FloatPass3MaximumSafeMagnitude,
                FloatComparisonMode.OrderedLessThanOrEqualNonSignaling));
        finite = Avx.And(
            finite,
            Avx.Compare(
                Avx.And(third, FloatAbsoluteValueMask),
                FloatPass3MaximumSafeMagnitude,
                FloatComparisonMode.OrderedLessThanOrEqualNonSignaling));
        return Avx.MoveMask(finite) == 0xFF;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PairVector(
        out Vector256<float> sum,
        out Vector256<float> difference,
        Vector256<float> left,
        Vector256<float> right)
    {
        sum = Avx.Add(left, right);
        difference = Avx.Subtract(left, right);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PairVectorInPlace(
        ref Vector256<float> left,
        ref Vector256<float> right)
    {
        Vector256<float> originalLeft = left;
        left = Avx.Add(left, right);
        right = Avx.Subtract(originalLeft, right);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> SpecialMultiplyVector(
        Vector256<float> left,
        Vector256<float> right)
    {
        Vector256<float> leftReal = Avx.Permute(left, 0xA0);
        Vector256<float> leftImaginary = Avx.Permute(left, 0xF5);
        Vector256<float> rightReal = Avx.Permute(right, 0xA0);
        Vector256<float> rightImaginary = Avx.Permute(right, 0xF5);
        Vector256<float> real = Avx.Add(
            Avx.Multiply(leftReal, rightReal),
            Avx.Multiply(leftImaginary, rightImaginary));
        Vector256<float> imaginary = Avx.Subtract(
            Avx.Multiply(leftImaginary, rightReal),
            Avx.Multiply(leftReal, rightImaginary));
        return Avx.Blend(real, imaginary, 0xAA);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> RotateX90Vector(Vector256<float> value)
    {
        Vector256<float> swapped = Avx.Permute(value, 0xB1);
        return Avx.Xor(
            swapped,
            Vector256.Create(
                0.0f, -0.0f,
                0.0f, -0.0f,
                0.0f, -0.0f,
                0.0f, -0.0f));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> RotateX45Vector(Vector256<float> value)
    {
        const float HalfSqrt2 = 0.707106781186547524400844362104849f;
        Vector256<float> swapped = Avx.Permute(value, 0xB1);
        Vector256<float> combined = Avx.Blend(
            Avx.Add(value, swapped),
            Avx.Subtract(value, swapped),
            0xAA);
        return Avx.Multiply(Vector256.Create(HalfSqrt2), combined);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> RotateX135Vector(Vector256<float> value)
    {
        const float HalfSqrt2 = 0.707106781186547524400844362104849f;
        Vector256<float> swapped = Avx.Permute(value, 0xB1);
        Vector256<float> negated = Avx.Xor(
            value,
            Vector256.Create(-0.0f));
        Vector256<float> combined = Avx.Blend(
            Avx.Subtract(swapped, value),
            Avx.Subtract(Avx.Permute(negated, 0xB1), value),
            0xAA);
        return Avx.Multiply(Vector256.Create(HalfSqrt2), combined);
    }

    private static Value Add(Value left, Value right)
        => new(left.Real + right.Real, left.Imaginary + right.Imaginary);

    private static Value Subtract(Value left, Value right)
        => new(left.Real - right.Real, left.Imaginary - right.Imaginary);

    private static void Pair(out Value sum, out Value difference, Value left, Value right)
    {
        sum = Add(left, right);
        difference = Subtract(left, right);
    }

    private static void PairInPlace(ref Value left, ref Value right)
    {
        Value originalLeft = left;
        left = Add(left, right);
        right = Subtract(originalLeft, right);
    }

    private static Value SpecialMultiply(Value left, Value right)
    {
        return new Value(
            (left.Real * right.Real) + (left.Imaginary * right.Imaginary),
            (left.Imaginary * right.Real) - (left.Real * right.Imaginary));
    }

    private static Value RotateX90(Value value)
        => new(value.Imaginary, -value.Real);

    private static Value RotateX45(Value value)
    {
        const float HalfSqrt2 = 0.707106781186547524400844362104849f;
        return new Value(
            HalfSqrt2 * (value.Real + value.Imaginary),
            HalfSqrt2 * (value.Imaginary - value.Real));
    }

    private static Value RotateX135(Value value)
    {
        const float HalfSqrt2 = 0.707106781186547524400844362104849f;
        return new Value(
            HalfSqrt2 * (value.Imaginary - value.Real),
            HalfSqrt2 * (-value.Real - value.Imaginary));
    }
}
