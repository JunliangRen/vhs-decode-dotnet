// Radix-2/4/8 complex FFT adapted from pocketfft's BSD-3-Clause implementation.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.InteropServices;

namespace VHSDecode.Core.Dsp;

public static partial class PocketFftComplex
{
    private static Complex[] TransformDuccPacketized(ReadOnlySpan<Complex> input, bool forward)
    {
        var output = new Complex[input.Length];
        TransformDuccPacketized(input, forward, output);
        return output;
    }

    private static void TransformDuccPacketized(
        ReadOnlySpan<Complex> input,
        bool forward,
        Span<Complex> output)
    {
        ValidateLength(input.Length, nameof(input));
        if (input.Length <= 10_000)
        {
            throw new ArgumentException(
                "DUCC packetization is only used for transforms longer than 10000 samples.",
                nameof(input));
        }

        if (output.Length != input.Length)
        {
            throw new ArgumentException("FFT output length must match the input length.", nameof(output));
        }

        int length = input.Length;
        DuccPacketPlan packetPlan = DuccPacketPlans.GetOrAdd(
            length,
            static value => new DuccPacketPlan(value));
        int firstPacketLength = packetPlan.FirstPacketLength;
        int secondPacketLength = packetPlan.SecondPacketLength;
        Complex[] stage = EnsureCapacity(ref _packetStage, length);
        Complex[] firstPacketBuffer = EnsureCapacity(ref _packetFirst, firstPacketLength);
        Span<Complex> firstPacket = firstPacketBuffer.AsSpan(0, firstPacketLength);
        Span<Complex> firstInput = firstPacketLength == 128
            ? MemoryMarshal.Cast<Value, Complex>(EnsureCapacity(ref _planScratch, 128).AsSpan(0, 128))
            : firstPacket;
        for (int i = 0; i < secondPacketLength; i++)
        {
            for (int m = 0; m < firstPacketLength; m++)
            {
                firstInput[m] = input[i + (secondPacketLength * m)];
            }

            packetPlan.FirstPlan.TransformPacket(firstInput, firstPacket, forward);
            for (int m = 0; m < firstPacketLength; m++)
            {
                Complex value = firstPacket[m];
                if (i != 0 && m != 0)
                {
                    Value root = packetPlan.Twiddles[(i * firstPacketLength) + m];
                    Value multiplied = SpecialMultiply(
                        new Value(value.Real, value.Imaginary),
                        root,
                        forward);
                    value = new Complex(multiplied.Real, multiplied.Imaginary);
                }

                stage[i + (secondPacketLength * m)] = value;
            }
        }

        // The first pass consumed all input, so each stage row can now be reused,
        // including when the caller's input and output alias.
        for (int k = 0; k < firstPacketLength; k++)
        {
            Span<Complex> row = stage.AsSpan(k * secondPacketLength, secondPacketLength);
            packetPlan.SecondPlan.TransformPacket(row, row, forward);
        }

        // Tile the final copy for contiguous output writes. Use active packet
        // dimensions: retained TLS stage capacity can belong to a larger FFT.
        const int tileLength = 16;
        for (int rowStart = 0; rowStart < secondPacketLength; rowStart += tileLength)
        {
            int rowEnd = Math.Min(rowStart + tileLength, secondPacketLength);
            for (int columnStart = 0; columnStart < firstPacketLength; columnStart += tileLength)
            {
                int columnEnd = Math.Min(columnStart + tileLength, firstPacketLength);
                for (int row = rowStart; row < rowEnd; row++)
                {
                    int outputOffset = row * firstPacketLength;
                    for (int column = columnStart; column < columnEnd; column++)
                    {
                        output[outputOffset + column] = stage[column * secondPacketLength + row];
                    }
                }
            }
        }

    }

    private sealed class DuccPacketPlan
    {
        internal DuccPacketPlan(int length)
        {
            int firstPacketLength = 1;
            int secondPacketLength = 1;
            for (int remaining = length; remaining > 1; remaining >>= 1)
            {
                if (firstPacketLength > secondPacketLength)
                {
                    secondPacketLength <<= 1;
                }
                else
                {
                    firstPacketLength <<= 1;
                }
            }

            FirstPacketLength = firstPacketLength;
            SecondPacketLength = secondPacketLength;
            FirstPlan = RootedPlans.GetOrAdd(
                (firstPacketLength, length),
                static key => new Plan(key.Length, key.RootLength));
            SecondPlan = RootedPlans.GetOrAdd(
                (secondPacketLength, length),
                static key => new Plan(key.Length, key.RootLength));
            SinCos2PiByN roots = Roots.GetOrAdd(length, static value => new SinCos2PiByN(value));
            // Use the same scalar root construction as DUCC's packet path once,
            // then share these immutable values across transforms and workers.
            Twiddles = new Value[length];
            for (int i = 1; i < secondPacketLength; i++)
            {
                int offset = i * firstPacketLength;
                for (int m = 1; m < firstPacketLength; m++)
                {
                    Twiddles[offset + m] = roots.Get(m * i);
                }
            }
        }

        internal int FirstPacketLength { get; }

        internal int SecondPacketLength { get; }

        internal Plan FirstPlan { get; }

        internal Plan SecondPlan { get; }

        internal Value[] Twiddles { get; }
    }

    [ThreadStatic]
    private static Complex[]? _pairedInverseFirstInputs;

    // A decline leaves the input intact for the ordinary inverse. The final
    // copy is the first write to the caller's array.
    internal static bool TryInverseDuccFirstPacketPairs32K(Complex[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Length != 32_768 || !Avx.IsSupported || !OperatingSystem.IsWindows()
            || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return false;
        }

        const int firstLength = 256;
        const int secondLength = 128;
        DuccPacketPlan plan = DuccPacketPlans.GetOrAdd(
            values.Length, static length => new DuccPacketPlan(length));
        System.Diagnostics.Debug.Assert(plan.FirstPacketLength == firstLength && plan.SecondPacketLength == secondLength);
        Complex[] stage = EnsureCapacity(ref _packetStage, values.Length);
        Complex[] paired = EnsureCapacity(ref _pairedInverseFirstInputs, 2 * firstLength);
        Complex[] scratch = EnsureCapacity(ref _packetFirst, firstLength);
        Span<Value> first = MemoryMarshal.Cast<Complex, Value>(paired.AsSpan(0, firstLength));
        Span<Value> second = MemoryMarshal.Cast<Complex, Value>(paired.AsSpan(firstLength, firstLength));
        Span<Value> packetScratch = MemoryMarshal.Cast<Complex, Value>(scratch.AsSpan(0, firstLength));
        ref Value inputStart = ref MemoryMarshal.GetReference(MemoryMarshal.Cast<Complex, Value>(values.AsSpan()));
        ref Value stageStart = ref MemoryMarshal.GetReference(MemoryMarshal.Cast<Complex, Value>(stage.AsSpan()));
        ref Value firstStart = ref MemoryMarshal.GetReference(first);
        ref Value secondStart = ref MemoryMarshal.GetReference(second);
        ref Value twiddleStart = ref MemoryMarshal.GetArrayDataReference(plan.Twiddles);

        for (int packet = 0; packet < secondLength; packet += 2)
        {
            for (int m = 0; m < firstLength; m++)
            {
                Vector256<double> valuesAtM = LoadTwoValues(ref inputStart, packet + (secondLength * m));
                WriteInverseValue(ref firstStart, m, valuesAtM.GetLower());
                WriteInverseValue(ref secondStart, m, valuesAtM.GetUpper());
            }

            if (!plan.FirstPlan.TryRunInverse256BeforeTerminal(first, packetScratch)
                || !plan.FirstPlan.TryRunInverse256BeforeTerminal(second, packetScratch))
            {
                return false;
            }

            WriteInversePacketPairTerminal(ref firstStart, ref secondStart, ref stageStart, ref twiddleStart, packet);
        }

        for (int k = 0; k < firstLength; k++)
        {
            Span<Complex> row = stage.AsSpan(k * secondLength, secondLength);
            plan.SecondPlan.TransformPacket(row, row, forward: false);
        }

        // Same second-pass output permutation as the ordinary inverse.
        const int tileLength = 16;
        for (int rowStart = 0; rowStart < secondLength; rowStart += tileLength)
        {
            int rowEnd = Math.Min(rowStart + tileLength, secondLength);
            for (int columnStart = 0; columnStart < firstLength; columnStart += tileLength)
            {
                int columnEnd = Math.Min(columnStart + tileLength, firstLength);
                for (int row = rowStart; row < rowEnd; row++)
                {
                    int outputOffset = row * firstLength;
                    for (int column = columnStart; column < columnEnd; column++)
                    {
                        values[outputOffset + column] = stage[column * secondLength + row];
                    }
                }
            }
        }

        return true;
    }

    private static void WriteInversePacketPairTerminal(
        ref Value first, ref Value second, ref Value stage, ref Value twiddles, int packet)
    {
        const int radix4Groups = 64;
        Vector256<double> inverse256 = Vector256.Create(1.0 / 256);
        for (int k = 0; k < radix4Groups; k++)
        {
            int start = 4 * k;
            Pair(out Vector256<double> t2, out Vector256<double> t1,
                ReadInversePair(ref first, ref second, start), ReadInversePair(ref first, ref second, start + 2));
            Pair(out Vector256<double> t3, out Vector256<double> t4,
                ReadInversePair(ref first, ref second, start + 1), ReadInversePair(ref first, ref second, start + 3));
            t4 = BackwardPass8Direction.RotateX90(t4);
            Pair(out Vector256<double> output0, out Vector256<double> output2, t2, t3);
            Pair(out Vector256<double> output1, out Vector256<double> output3, t1, t4);
            StoreInversePacketPair(ref stage, ref twiddles, packet, k, Avx.Multiply(output0, inverse256));
            StoreInversePacketPair(ref stage, ref twiddles, packet, k + radix4Groups, Avx.Multiply(output1, inverse256));
            StoreInversePacketPair(ref stage, ref twiddles, packet, k + 2 * radix4Groups, Avx.Multiply(output2, inverse256));
            StoreInversePacketPair(ref stage, ref twiddles, packet, k + 3 * radix4Groups, Avx.Multiply(output3, inverse256));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreInversePacketPair(
        ref Value stage, ref Value twiddles, int packet, int m, Vector256<double> value)
    {
        if (m != 0)
        {
            int root = (packet * 256) + m;
            if (packet != 0)
            {
                value = BackwardPass8Direction.SpecialMultiply(
                    value, Vector256.Create(ReadInverseValue(ref twiddles, root), ReadInverseValue(ref twiddles, root + 256)));
            }
            else
            {
                Vector128<double> upper = value.GetUpper();
                Value rotated = SpecialMultiply(
                    new Value(upper.GetElement(0), upper.GetElement(1)),
                    Unsafe.Add(ref twiddles, root + 256),
                    forward: false);
                value = Vector256.Create(value.GetLower(), Vector128.Create(rotated.Real, rotated.Imaginary));
            }
        }

        StoreTwoValues(ref stage, packet + (m * 128), value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> ReadInversePair(ref Value first, ref Value second, int index)
        => Vector256.Create(ReadInverseValue(ref first, index), ReadInverseValue(ref second, index));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> ReadInverseValue(ref Value start, int index)
        => Unsafe.ReadUnaligned<Vector128<double>>(ref Unsafe.As<Value, byte>(ref Unsafe.Add(ref start, index)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteInverseValue(ref Value start, int index, Vector128<double> value)
        => Unsafe.WriteUnaligned(ref Unsafe.As<Value, byte>(ref Unsafe.Add(ref start, index)), value);

    private sealed partial class Plan
    {
        // Only128-point packet plans use the fixed three-stage schedule.
        // Ordinary FFTs and all larger packet plans keep the generic executor.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void TransformPacket(ReadOnlySpan<Complex> input, Span<Complex> output, bool forward)
        {
            if (_length == 128) TransformPacket128(input, output, forward);
            else Transform(input, output, forward);
        }

        private void TransformPacket128(ReadOnlySpan<Complex> input, Span<Complex> output, bool forward)
        {
            if (input.Length != 128)
                throw new ArgumentException("FFT input length does not match the plan length.", nameof(input));
            if (output.Length != 128)
                throw new ArgumentException("FFT output length does not match the plan length.", nameof(output));
            System.Diagnostics.Debug.Assert(_factors.Length == 3
                && _factors[0].Radix == 2 && _factors[1].Radix == 8 && _factors[2].Radix == 8);
            Value[] scratchBuffer = EnsureCapacity(ref _planScratch, 128);
            System.Diagnostics.Debug.Assert(Unsafe.SizeOf<Complex>() == Unsafe.SizeOf<Value>());
            Span<Value> outputValues = MemoryMarshal.Cast<Complex, Value>(output);
            Span<Value> source = scratchBuffer.AsSpan(0, 128);
            // Plan128 has three passes, so old Transform selects TLS source and
            // caller output as destination. Retain its exact initial CopyTo.
            MemoryMarshal.Cast<Complex, Value>(input).CopyTo(source);
            Span<Value> transformed = ExecutePacket128(
                source, outputValues, forward, forward ? 1.0 : 1.0 / _length);
            System.Diagnostics.Debug.Assert(transformed.Overlaps(outputValues, out int offset)
                && offset == 0 && transformed.Length == outputValues.Length);
        }

        private Span<Value> ExecutePacket128(
            Span<Value> data, Span<Value> scratch, bool forward, double normalization)
        {
            System.Diagnostics.Debug.Assert(_length == 128 && data.Length == 128 && scratch.Length == 128);
            System.Diagnostics.Debug.Assert(!data.Overlaps(scratch));
            bool allowPass8Avx = CanUsePass8Avx(data);
            // Original Factorize128 order, input/destination swap and twiddles.
            if (allowPass8Avx)
            {
                if (forward)
                {
                    Pass2Packet128<ForwardPass8Direction>(data, scratch, _factors[0].Twiddles);
                }
                else
                {
                    Pass2Packet128<BackwardPass8Direction>(data, scratch, _factors[0].Twiddles);
                }
            }
            else
            {
                Pass2(64, 1, data, scratch, _factors[0].Twiddles, forward);
            }

            Pass8(8, 2, scratch, data, _factors[1].Twiddles, forward, allowPass8Avx);
            if (allowPass8Avx)
            {
                if (forward) Pass8Terminal128<ForwardPass8Direction>(data, scratch);
                else Pass8Terminal128<BackwardPass8Direction>(data, scratch);
            }
            else
            {
                Pass8(1, 16, data, scratch, _factors[2].Twiddles, forward, allowAvx: false);
            }
            if (normalization != 1.0)
                ScaleInPlace(scratch, normalization, permitAvx: true);
            return scratch;
        }

        private static void Pass2Packet128<TDirection>(
            ReadOnlySpan<Value> input,
            Span<Value> output,
            Value[] twiddles)
            where TDirection : struct, IPass8Direction
        {
            const int halfLength = 64;
            Pair(out Value firstSum, out Value firstDifference, input[0], input[halfLength]);
            output[0] = firstSum;
            output[halfLength] = firstDifference;

            ref Value source = ref MemoryMarshal.GetReference(input);
            ref Value destination = ref MemoryMarshal.GetReference(output);
            ref Value roots = ref MemoryMarshal.GetArrayDataReference(twiddles);
            for (int i = 1; i < halfLength - 1; i += 2)
            {
                Vector256<double> left = LoadTwoValues(ref source, i);
                Vector256<double> right = LoadTwoValues(ref source, i + halfLength);
                StoreTwoValues(ref destination, i, Avx.Add(left, right));
                StoreTwoValues(ref destination, i + halfLength,
                    TDirection.SpecialMultiply(Avx.Subtract(left, right), LoadTwoValues(ref roots, i - 1)));
            }

            Value lastLeft = input[halfLength - 1];
            Value lastRight = input[^1];
            output[halfLength - 1] = Add(lastLeft, lastRight);
            output[^1] = TDirection.SpecialMultiply(Subtract(lastLeft, lastRight), twiddles[^1]);
        }

        internal bool TryRunInverse256BeforeTerminal(Span<Value> packet, Span<Value> scratch)
        {
            System.Diagnostics.Debug.Assert(_length == 256 && packet.Length == 256 && scratch.Length == 256);
            System.Diagnostics.Debug.Assert(!packet.Overlaps(scratch) && _factors.Length == 3
                && _factors[0].Radix == 8 && _factors[1].Radix == 8 && _factors[2].Radix == 4);
            if (!CanUsePass8Avx(packet))
            {
                return false;
            }

            Pass8(32, 1, packet, scratch, _factors[0].Twiddles, forward: false, allowAvx: true);
            Pass8(4, 8, scratch, packet, _factors[1].Twiddles, forward: false, allowAvx: true);
            return true;
        }
    }
}
