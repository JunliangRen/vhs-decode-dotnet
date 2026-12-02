using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using VHSDecode.Core.Dsp;
using static VHSDecode.Core.Tbc.TbcLineResamplingSchedule;

namespace VHSDecode.Core.Tbc;

internal static class TbcKaiserSincResampler
{
    internal const int SincTapCount = 16;
    private const int SincPhaseCount = 65536;
    private const double KaiserBeta = 5.0;
    private const string SincLookupResourceName = "VHSDecode.Core.Tbc.Resources.sinc_lut.npz";
    private static readonly Lazy<float[]> SincLookup = new(LoadSincLookup);

    internal static unsafe void Resample(
        ReadOnlySpan<double> source,
        TbcLineResampler.ResamplingPlan preparation,
        Span<double> destination)
    {
        double[] sourcePositions = preparation.SourcePositions;
        double[] levelAdjusts = preparation.LevelAdjusts;
        int prefixSamples = preparation.PrefixSamples;
        float[] sincLookup = SincLookup.Value;
        fixed (double* sourcePointer = source)
        fixed (float* sincLookupPointer = sincLookup)
        {
            for (int i = 0; i < destination.Length; i++)
            {
                destination[i] = (float)(SampleSinc(
                        sourcePointer,
                        source.Length,
                        sourcePositions[i],
                        sincLookupPointer)
                    * levelAdjusts[prefixSamples + i]);
            }
        }
    }

    internal static unsafe void Resample(
        ReadOnlySpan<double> source,
        TbcLineResampler.ResamplingPlan preparation,
        double[] destination,
        int workerThreads)
    {
        double[] sourcePositions = preparation.SourcePositions;
        double[] levelAdjusts = preparation.LevelAdjusts;
        int prefixSamples = preparation.PrefixSamples;
        float[] sincLookup = SincLookup.Value;
        fixed (double* sourcePointer = source)
        fixed (float* sincLookupPointer = sincLookup)
        {
            if (workerThreads <= 1 || destination.Length < ParallelSampleThreshold)
            {
                for (int i = 0; i < destination.Length; i++)
                {
                    destination[i] = (float)(SampleSinc(
                            sourcePointer,
                            source.Length,
                            sourcePositions[i],
                            sincLookupPointer)
                        * levelAdjusts[prefixSamples + i]);
                }

                return;
            }

            nint sourceAddress = (nint)sourcePointer;
            nint sincLookupAddress = (nint)sincLookupPointer;
            int sourceLength = source.Length;
            ParallelWithDrain.ForEach(
                Partitioner.Create(0, destination.Length),
                new ParallelOptions { MaxDegreeOfParallelism = workerThreads },
                range =>
                {
                    var parallelSource = (double*)sourceAddress;
                    var parallelSincLookup = (float*)sincLookupAddress;
                    for (int i = range.Item1; i < range.Item2; i++)
                    {
                        destination[i] = (float)(SampleSinc(
                                parallelSource,
                                sourceLength,
                                sourcePositions[i],
                                parallelSincLookup)
                            * levelAdjusts[prefixSamples + i]);
                    }
                });
        }
    }

    internal static unsafe void ResampleShifted(
        ReadOnlySpan<double> source,
        TbcLineResampler.ResamplingPlan preparation,
        double sourcePositionShift,
        double[] destination,
        int workerThreads)
    {
        double[] sourcePositions = preparation.SourcePositions;
        double[] levelAdjusts = preparation.LevelAdjusts;
        int prefixSamples = preparation.PrefixSamples;
        float[] sincLookup = SincLookup.Value;
        fixed (double* sourcePointer = source)
        fixed (float* sincLookupPointer = sincLookup)
        {
            if (workerThreads <= 1 || destination.Length < ParallelSampleThreshold)
            {
                for (int i = 0; i < destination.Length; i++)
                {
                    destination[i] = (float)(SampleSinc(
                            sourcePointer,
                            source.Length,
                            sourcePositions[i] + sourcePositionShift,
                            sincLookupPointer)
                        * levelAdjusts[prefixSamples + i]);
                }

                return;
            }

            nint sourceAddress = (nint)sourcePointer;
            nint sincLookupAddress = (nint)sincLookupPointer;
            int sourceLength = source.Length;
            ParallelWithDrain.ForEach(
                Partitioner.Create(0, destination.Length),
                new ParallelOptions { MaxDegreeOfParallelism = workerThreads },
                range =>
                {
                    var parallelSource = (double*)sourceAddress;
                    var parallelSincLookup = (float*)sincLookupAddress;
                    for (int i = range.Item1; i < range.Item2; i++)
                    {
                        destination[i] = (float)(SampleSinc(
                                parallelSource,
                                sourceLength,
                                sourcePositions[i] + sourcePositionShift,
                                parallelSincLookup)
                            * levelAdjusts[prefixSamples + i]);
                    }
                });
        }
    }

    internal static unsafe void ResampleToUInt16(
        ReadOnlySpan<double> source,
        TbcLineResampler.ResamplingPlan preparation,
        VideoOutputConverter converter,
        ushort[] destination,
        int workerThreads)
    {
        if (destination.Length != preparation.DestinationLength)
        {
            throw new ArgumentException(
                "Destination length must match the prepared resampling plan.",
                nameof(destination));
        }

        double[] sourcePositions = preparation.SourcePositions;
        double[] levelAdjusts = preparation.LevelAdjusts;
        int prefixSamples = preparation.PrefixSamples;
        float[] sincLookup = SincLookup.Value;
        VideoOutputConverter.FastMathConversion conversion = converter.CreateFastMathConversion();
        fixed (double* sourcePointer = source)
        fixed (float* sincLookupPointer = sincLookup)
        {
            if (workerThreads <= 1 || destination.Length < ParallelSampleThreshold)
            {
                for (int i = 0; i < destination.Length; i++)
                {
                    double resampled = (float)(SampleSinc(
                            sourcePointer,
                            source.Length,
                            sourcePositions[i],
                            sincLookupPointer)
                        * levelAdjusts[prefixSamples + i]);
                    destination[i] = conversion.Convert(resampled);
                }

                return;
            }

            nint sourceAddress = (nint)sourcePointer;
            nint sincLookupAddress = (nint)sincLookupPointer;
            int sourceLength = source.Length;
            ParallelWithDrain.ForEach(
                Partitioner.Create(0, destination.Length),
                new ParallelOptions { MaxDegreeOfParallelism = workerThreads },
                range =>
                {
                    var parallelSource = (double*)sourceAddress;
                    var parallelSincLookup = (float*)sincLookupAddress;
                    for (int i = range.Item1; i < range.Item2; i++)
                    {
                        double resampled = (float)(SampleSinc(
                                parallelSource,
                                sourceLength,
                                sourcePositions[i],
                                parallelSincLookup)
                            * levelAdjusts[prefixSamples + i]);
                        destination[i] = conversion.Convert(resampled);
                    }
                });
        }
    }

    internal static unsafe void ResamplePrefixes(
        ReadOnlySpan<double> source,
        TbcLineResampler.ResamplingPlan preparation,
        int samplesPerLine,
        double[] destination,
        int outputLineLength,
        int workerThreads)
    {
        double[] sourcePositions = preparation.SourcePositions;
        double[] levelAdjusts = preparation.LevelAdjusts;
        int prefixSamples = preparation.PrefixSamples;
        int lineCount = destination.Length / outputLineLength;
        int resampledSampleCount = checked(lineCount * samplesPerLine);
        float[] sincLookup = SincLookup.Value;
        fixed (double* sourcePointer = source)
        fixed (float* sincLookupPointer = sincLookup)
        {
            if (workerThreads <= 1 || resampledSampleCount < ParallelSampleThreshold)
            {
                for (int line = 0; line < lineCount; line++)
                {
                    int lineStart = line * outputLineLength;
                    int lineEnd = lineStart + samplesPerLine;
                    for (int i = lineStart; i < lineEnd; i++)
                    {
                        destination[i] = (float)(SampleSinc(
                                sourcePointer,
                                source.Length,
                                sourcePositions[i],
                                sincLookupPointer)
                            * levelAdjusts[prefixSamples + i]);
                    }
                }

                return;
            }

            nint sourceAddress = (nint)sourcePointer;
            nint sincLookupAddress = (nint)sincLookupPointer;
            int sourceLength = source.Length;
            int workerCount = Math.Min(workerThreads, lineCount);
            ParallelWithDrain.For(
                0,
                workerCount,
                new ParallelOptions { MaxDegreeOfParallelism = workerCount },
                workerIndex =>
                {
                    var parallelSource = (double*)sourceAddress;
                    var parallelSincLookup = (float*)sincLookupAddress;
                    int firstLine = (lineCount * workerIndex) / workerCount;
                    int lastLine = (lineCount * (workerIndex + 1)) / workerCount;
                    for (int line = firstLine; line < lastLine; line++)
                    {
                        int lineStart = line * outputLineLength;
                        int lineEnd = lineStart + samplesPerLine;
                        for (int i = lineStart; i < lineEnd; i++)
                        {
                            destination[i] = (float)(SampleSinc(
                                    parallelSource,
                                    sourceLength,
                                    sourcePositions[i],
                                    parallelSincLookup)
                                * levelAdjusts[prefixSamples + i]);
                        }
                    }
                });
        }
    }

    internal static unsafe void ResampleCompactPrefixes(
        ReadOnlySpan<double> source,
        double[] sourcePositions,
        double[] levelAdjusts,
        int lineCount,
        int samplesPerLine,
        double[] destination,
        int outputLineLength,
        int workerThreads)
    {
        int compactLength = checked(lineCount * samplesPerLine);
        float[] sincLookup = SincLookup.Value;
        fixed (double* sourcePointer = source)
        fixed (float* sincLookupPointer = sincLookup)
        {
            int workerCount = GetCompactPrefixWorkerCount(workerThreads, lineCount, compactLength);
            if (workerCount <= 1 || compactLength < ParallelSampleThreshold)
            {
                for (int line = 0; line < lineCount; line++)
                {
                    int compactStart = line * samplesPerLine;
                    int destinationStart = line * outputLineLength;
                    for (int sample = 0; sample < samplesPerLine; sample++)
                    {
                        int compactIndex = compactStart + sample;
                        destination[destinationStart + sample] = (float)(SampleSinc(
                                sourcePointer,
                                source.Length,
                                sourcePositions[compactIndex],
                                sincLookupPointer)
                            * levelAdjusts[compactIndex]);
                    }
                }

                return;
            }

            nint sourceAddress = (nint)sourcePointer;
            nint sincLookupAddress = (nint)sincLookupPointer;
            int sourceLength = source.Length;
            ParallelWithDrain.For(
                0,
                workerCount,
                new ParallelOptions { MaxDegreeOfParallelism = workerCount },
                workerIndex =>
                {
                    var parallelSource = (double*)sourceAddress;
                    var parallelSincLookup = (float*)sincLookupAddress;
                    int firstWorkerLine = (lineCount * workerIndex) / workerCount;
                    int lastWorkerLine = (lineCount * (workerIndex + 1)) / workerCount;
                    for (int line = firstWorkerLine; line < lastWorkerLine; line++)
                    {
                        int compactStart = line * samplesPerLine;
                        int destinationStart = line * outputLineLength;
                        for (int sample = 0; sample < samplesPerLine; sample++)
                        {
                            int compactIndex = compactStart + sample;
                            destination[destinationStart + sample] = (float)(SampleSinc(
                                    parallelSource,
                                    sourceLength,
                                    sourcePositions[compactIndex],
                                    parallelSincLookup)
                                * levelAdjusts[compactIndex]);
                        }
                    }
                });
        }
    }

    private static unsafe double SampleSinc(
        double* source,
        int sourceLength,
        double position,
        float* weights)
    {
        if (!double.IsFinite(position))
        {
            return 0.0;
        }

        float coord = (float)position;
        int coordInt = (int)coord;
        float fraction = coord - coordInt;
        float phasePosition = fraction * SincPhaseCount;
        int phaseStartIndex = (int)phasePosition;
        int phaseEndIndex = phaseStartIndex + 1;
        float alpha = phasePosition - phaseStartIndex;
        int phaseStart = WrapNegativeIndex(phaseStartIndex, SincPhaseCount + 1);
        int phaseEnd = WrapNegativeIndex(phaseEndIndex, SincPhaseCount + 1);
        int weightStart = phaseStart * SincTapCount;
        int weightEnd = phaseEnd * SincTapCount;
        int sampleStart = coordInt - ((SincTapCount / 2) - 1);
        double result = 0.0;
        if (sourceLength >= SincTapCount
            && (uint)sampleStart <= (uint)(sourceLength - SincTapCount))
        {
            if (Avx.IsSupported && Fma.IsSupported)
            {
                return SampleSincInteriorAvxFma(
                    source + sampleStart,
                    weights + weightStart,
                    weights + weightEnd,
                    alpha);
            }

            for (int tap = 0; tap < SincTapCount; tap++)
            {
                float startWeight = weights[weightStart + tap];
                float weight = MathF.FusedMultiplyAdd(
                    alpha,
                    weights[weightEnd + tap] - startWeight,
                    startWeight);
                result += (float)source[sampleStart + tap] * weight;
            }

            return result;
        }

        for (int tap = 0; tap < SincTapCount; tap++)
        {
            float startWeight = weights[weightStart + tap];
            float weight = MathF.FusedMultiplyAdd(
                alpha,
                weights[weightEnd + tap] - startWeight,
                startWeight);
            int sampleIndex = sampleStart + tap;
            if (sampleIndex < 0)
            {
                sampleIndex += sourceLength;
            }

            sampleIndex = Math.Clamp(sampleIndex, 0, sourceLength - 1);
            result += (float)source[sampleIndex] * weight;
        }

        return result;
    }

    private static int WrapNegativeIndex(int index, int length)
    {
        if (index < 0)
        {
            index += length;
        }

        return Math.Clamp(index, 0, length - 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private static unsafe double SampleSincInteriorAvxFma(
        double* source,
        float* startWeights,
        float* endWeights,
        float alpha)
    {
        Vector256<float> alphaVector = Vector256.Create(alpha);
        Vector256<float> start0 = Avx.LoadVector256(startWeights);
        Vector256<float> start1 = Avx.LoadVector256(startWeights + 8);
        Vector256<float> weight0 = Fma.MultiplyAdd(
            alphaVector,
            Avx.Subtract(Avx.LoadVector256(endWeights), start0),
            start0);
        Vector256<float> weight1 = Fma.MultiplyAdd(
            alphaVector,
            Avx.Subtract(Avx.LoadVector256(endWeights + 8), start1),
            start1);
        Vector256<float> source0 = Vector256.Create(
            Avx.ConvertToVector128Single(Avx.LoadVector256(source)),
            Avx.ConvertToVector128Single(Avx.LoadVector256(source + 4)));
        Vector256<float> source1 = Vector256.Create(
            Avx.ConvertToVector128Single(Avx.LoadVector256(source + 8)),
            Avx.ConvertToVector128Single(Avx.LoadVector256(source + 12)));
        float* products = stackalloc float[SincTapCount];
        Avx.Store(products, Avx.Multiply(source0, weight0));
        Avx.Store(products + 8, Avx.Multiply(source1, weight1));

        // Keep each new tap as the left scalar operand, matching the baseline NaN payload order.
        Vector128<double> result = Vector128<double>.Zero;
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[0]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[1]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[2]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[3]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[4]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[5]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[6]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[7]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[8]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[9]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[10]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[11]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[12]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[13]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[14]), result);
        result = Sse2.AddScalar(Vector128.CreateScalarUnsafe((double)products[15]), result);

        return result.ToScalar();
    }

    private static float[] BuildKaiserSincLookup()
    {
        var lookup = new float[(SincPhaseCount + 1) * SincTapCount];
        int halfTaps = SincTapCount / 2;
        double i0Beta = BesselI0(KaiserBeta);
        var weights = new double[SincTapCount];
        for (int phaseIndex = 0; phaseIndex < SincPhaseCount; phaseIndex++)
        {
            double phase = (double)phaseIndex / SincPhaseCount;
            double sum = 0.0;
            for (int tap = 0; tap < SincTapCount; tap++)
            {
                int offset = (halfTaps - 1) - tap;
                double x = offset + phase;
                double weight = Sinc(x) * KaiserWindow(x, halfTaps, i0Beta);
                weights[tap] = weight;
                sum += weight;
            }

            int row = phaseIndex * SincTapCount;
            for (int tap = 0; tap < SincTapCount; tap++)
            {
                lookup[row + tap] = (float)(weights[tap] / sum);
            }
        }

        Array.Copy(
            lookup,
            (SincPhaseCount - 1) * SincTapCount,
            lookup,
            SincPhaseCount * SincTapCount,
            SincTapCount);
        return lookup;
    }

    private static float[] LoadSincLookup()
    {
        try
        {
            using Stream? resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(SincLookupResourceName);
            if (resource is null)
            {
                return BuildKaiserSincLookup();
            }

            using var archive = new ZipArchive(resource, ZipArchiveMode.Read, leaveOpen: false);
            ZipArchiveEntry? entry = archive.GetEntry("downscale_sinc_lut.npy");
            if (entry is null)
            {
                return BuildKaiserSincLookup();
            }

            using Stream input = entry.Open();
            Span<byte> prefix = stackalloc byte[8];
            input.ReadExactly(prefix);
            ReadOnlySpan<byte> expectedMagic = [0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y'];
            if (!prefix[..6].SequenceEqual(expectedMagic))
            {
                return BuildKaiserSincLookup();
            }

            int headerLength;
            if (prefix[6] == 1)
            {
                Span<byte> length = stackalloc byte[2];
                input.ReadExactly(length);
                headerLength = BinaryPrimitives.ReadUInt16LittleEndian(length);
            }
            else if (prefix[6] is 2 or 3)
            {
                Span<byte> length = stackalloc byte[4];
                input.ReadExactly(length);
                headerLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(length));
            }
            else
            {
                return BuildKaiserSincLookup();
            }

            byte[] headerBytes = new byte[headerLength];
            input.ReadExactly(headerBytes);
            string header = Encoding.ASCII.GetString(headerBytes);
            if (!header.Contains("'descr': '<f4'", StringComparison.Ordinal)
                || !header.Contains("'fortran_order': False", StringComparison.Ordinal)
                || !header.Contains($"'shape': ({SincPhaseCount + 1}, {SincTapCount})", StringComparison.Ordinal))
            {
                return BuildKaiserSincLookup();
            }

            int valueCount = checked((SincPhaseCount + 1) * SincTapCount);
            byte[] data = new byte[checked(valueCount * sizeof(float))];
            input.ReadExactly(data);
            var lookup = new float[valueCount];
            if (BitConverter.IsLittleEndian)
            {
                Buffer.BlockCopy(data, 0, lookup, 0, data.Length);
            }
            else
            {
                for (int i = 0; i < lookup.Length; i++)
                {
                    int bits = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i * sizeof(float), sizeof(float)));
                    lookup[i] = BitConverter.Int32BitsToSingle(bits);
                }
            }

            return lookup;
        }
        catch (InvalidDataException)
        {
            return BuildKaiserSincLookup();
        }
        catch (EndOfStreamException)
        {
            return BuildKaiserSincLookup();
        }
    }

    private static double Sinc(double x)
    {
        if (x == 0.0)
        {
            return 1.0;
        }

        double xPi = Math.PI * x;
        return Math.Sin(xPi) / xPi;
    }

    private static double KaiserWindow(double x, int halfTaps, double i0Beta)
    {
        double ratio = x / halfTaps;
        if (ratio is < -1.0 or > 1.0)
        {
            return 0.0;
        }

        return BesselI0(KaiserBeta * Math.Sqrt(1.0 - (ratio * ratio))) / i0Beta;
    }

    private static double BesselI0(double x)
    {
        double sum = 1.0;
        double y = (x * x) / 4.0;
        double term = 1.0;
        for (int k = 1; k < 100; k++)
        {
            term *= y / (k * k);
            double next = sum + term;
            if (next == sum)
            {
                break;
            }

            sum = next;
        }

        return sum;
    }
}
