// Float32 mixed-radix complex FFT adapted from pocketfft/DUCC's BSD-3-Clause implementation.
using System.Buffers;

namespace VHSDecode.Core.Dsp;

internal static partial class PocketFftComplex32
{
    private static Complex32[] TransformLargeMultipass(
        ReadOnlySpan<Complex32> input,
        int rootLength,
        int workerThreads)
        => TransformLargeMultipassOwned(
            input.ToArray(),
            rootLength,
            workerThreads);

    private static Complex32[] TransformLargeMultipassOwned(
        Complex32[] source,
        int rootLength,
        int workerThreads,
        Complex32[]? scratch = null)
    {
        int length = source.Length;
        int[] packets = BuildBalancedPackets(length);
        SinCos2PiByN roots = Roots.GetOrAdd(
            rootLength,
            static length => new SinCos2PiByN(length));
        int rootFactor = rootLength / length;
        Complex32[] destination;
        if (scratch is null)
        {
            destination = new Complex32[length];
        }
        else
        {
            ValidateTransformScratch(source, scratch);
            scratch.AsSpan().Clear();
            destination = scratch;
        }

        int l1 = 1;

        foreach (int packetLength in packets)
        {
            int ido = length / (packetLength * l1);
            Plan packetPlan = RootedPlans.GetOrAdd(
                (packetLength, rootLength),
                static key => new Plan(key.Length, key.RootLength));
            if (l1 == 1)
            {
                int parallelWorkers = Math.Min(workerThreads, ido);
                if (parallelWorkers > 1)
                {
                    Parallel.For(
                        fromInclusive: 0,
                        toExclusive: ido,
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = parallelWorkers
                        },
                        () => ArrayPool<Complex32>.Shared.Rent(packetLength),
                        (i, _, packet) =>
                        {
                            TransformFirstPassPacket(
                                source,
                                i,
                                ido,
                                packetLength,
                                rootFactor,
                                packetPlan,
                                roots,
                                packet.AsSpan(0, packetLength));
                            return packet;
                        },
                        packet => ArrayPool<Complex32>.Shared.Return(packet));
                }
                else
                {
                    var packet = new Complex32[packetLength];
                    for (int i = 0; i < ido; i++)
                    {
                        TransformFirstPassPacket(
                            source,
                            i,
                            ido,
                            packetLength,
                            rootFactor,
                            packetPlan,
                            roots,
                            packet);
                    }
                }
            }
            else if (ido == 1)
            {
                int parallelWorkers = Math.Min(workerThreads, l1);
                if (parallelWorkers > 1)
                {
                    Parallel.For(
                        fromInclusive: 0,
                        toExclusive: l1,
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = parallelWorkers
                        },
                        n => TransformSecondPassPacket(
                            source,
                            destination,
                            n,
                            l1,
                            packetLength,
                            packetPlan));
                }
                else
                {
                    for (int n = 0; n < l1; n++)
                    {
                        TransformSecondPassPacket(
                            source,
                            destination,
                            n,
                            l1,
                            packetLength,
                            packetPlan);
                    }
                }

                (source, destination) = (destination, source);
            }
            else
            {
                throw new InvalidOperationException(
                    "Unexpected DUCC large-transform packet layout.");
            }

            l1 *= packetLength;
        }

        return source;
    }

    private static void ValidateTransformScratch(
        Complex32[] input,
        Complex32[] scratch)
    {
        if (ReferenceEquals(input, scratch))
        {
            throw new ArgumentException(
                "Transform input and scratch buffers must be distinct.",
                nameof(scratch));
        }

        if (scratch.Length != input.Length)
        {
            throw new ArgumentException(
                "Transform scratch length must match the input length.",
                nameof(scratch));
        }
    }

    private static void TransformFirstPassPacket(
        Complex32[] source,
        int packetIndex,
        int packetStride,
        int packetLength,
        int rootFactor,
        Plan packetPlan,
        SinCos2PiByN roots,
        Span<Complex32> packet)
    {
        for (int m = 0; m < packetLength; m++)
        {
            packet[m] = source[packetIndex + (packetStride * m)];
        }

        packetPlan.TransformInPlace(packet);
        for (int m = 0; m < packetLength; m++)
        {
            Complex32 value = packet[m];
            if (packetIndex != 0 && m != 0)
            {
                Value rotated = SpecialMultiply(
                    new Value(value.Real, value.Imaginary),
                    roots.Get(rootFactor * m * packetIndex));
                value = new Complex32(
                    rotated.Real,
                    rotated.Imaginary);
            }

            source[packetIndex + (packetStride * m)] = value;
        }
    }

    private static void TransformSecondPassPacket(
        Complex32[] source,
        Complex32[] destination,
        int packetIndex,
        int packetStride,
        int packetLength,
        Plan packetPlan)
    {
        int inputOffset = packetIndex * packetLength;
        Span<Complex32> packet = source.AsSpan(inputOffset, packetLength);
        packetPlan.TransformInPlace(packet);
        for (int m = 0; m < packetLength; m++)
        {
            destination[packetIndex + (m * packetStride)] =
                packet[m];
        }
    }

    private static int[] BuildBalancedPackets(int length)
    {
        var primeFactors = new List<int>();
        int remaining = length;
        while ((remaining & 1) == 0)
        {
            primeFactors.Add(2);
            remaining >>= 1;
        }

        for (int divisor = 3;
            divisor <= remaining / divisor;
            divisor += 2)
        {
            while (remaining % divisor == 0)
            {
                primeFactors.Add(divisor);
                remaining /= divisor;
            }
        }

        if (remaining > 1)
        {
            primeFactors.Add(remaining);
        }

        primeFactors.Sort(static (left, right) => right.CompareTo(left));
        int first = 1;
        int second = 1;
        foreach (int factor in primeFactors)
        {
            if (first > second)
            {
                second *= factor;
            }
            else
            {
                first *= factor;
            }
        }

        return [first, second];
    }
}
