using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal readonly struct LaserDiscRfBlockStage(
    RfDemodulator demodulator,
    LaserDiscAnalogAudioFilterSet? analogAudioFilters)
{
    internal short[] DecodeEfmBlock(ReadOnlySpan<Complex> spectrum, ReadOnlySpan<Complex> efmFilter)
    {
        Complex[] filtered = FilterLaserDiscSignal(spectrum, efmFilter);
        return ConvertEfmSamplesToInt16(filtered);
    }

    internal short[] DecodeEfmBlockWithOwnedScratch(
        ReadOnlySpan<Complex> spectrum,
        ReadOnlySpan<Complex> efmFilter,
        Complex[]? scratch)
    {
        // Decline before any write; the old path retains its length exception.
        // Even same-start aliases would corrupt S0 before analog phase1 reads it.
        if (scratch is not { Length: LaserDiscEfmScratchHandoff.BlockLength }
            || scratch.Length != spectrum.Length
            || efmFilter.Length != spectrum.Length
            || MemoryMarshal.AsBytes(spectrum).Overlaps(MemoryMarshal.AsBytes(scratch.AsSpan()))
            || MemoryMarshal.AsBytes(efmFilter).Overlaps(MemoryMarshal.AsBytes(scratch.AsSpan())))
        {
            return DecodeEfmBlock(spectrum, efmFilter);
        }

        ComplexMultiply.Apply(spectrum, efmFilter, scratch);
        demodulator.InverseLaserDiscFullSpectrumInPlace(
            scratch,
            useDuccExact: false);
        return ConvertEfmSamplesToInt16(scratch);
    }

    internal static short[] ConvertEfmSamplesToInt16(ReadOnlySpan<Complex> filtered)
    {
        var output = new short[filtered.Length];
        int index = 0;
        if (Avx2.IsSupported)
        {
            Vector256<double> minimum = Vector256.Create((double)short.MinValue);
            Vector256<double> maximum = Vector256.Create((double)short.MaxValue);
            ReadOnlySpan<double> components = MemoryMarshal.Cast<Complex, double>(filtered);
            ref double source = ref MemoryMarshal.GetReference(components);
            ref short destination = ref MemoryMarshal.GetArrayDataReference(output);
            int vectorizedEnd = output.Length - (output.Length % 4);
            for (; index < vectorizedEnd; index += 4)
            {
                nuint offset = (nuint)(index * 2);
                Vector256<double> lower = Vector256.LoadUnsafe(ref source, offset);
                Vector256<double> upper = Vector256.LoadUnsafe(ref source, offset + 4);
                Vector256<double> real = Avx2.Permute4x64(Avx.UnpackLow(lower, upper), 0xD8);
                if (Avx.MoveMask(Avx.Compare(real, real, FloatComparisonMode.UnorderedNonSignaling)) != 0)
                {
                    // Preserve Math.Clamp and unchecked cast behavior for every
                    // real NaN lane; imaginary components never affect EFM.
                    for (int lane = 0; lane < 4; lane++)
                    {
                        double clipped = Math.Clamp(filtered[index + lane].Real, short.MinValue, short.MaxValue);
                        output[index + lane] = (short)clipped;
                    }
                    continue;
                }

                real = Avx.Min(Avx.Max(real, minimum), maximum);
                Vector128<int> converted = Avx.ConvertToVector128Int32WithTruncation(real);
                Sse2.PackSignedSaturate(converted, Vector128<int>.Zero)
                    .GetLower().StoreUnsafe(ref destination, (nuint)index);
            }
        }

        for (; index < output.Length; index++)
        {
            double clipped = Math.Clamp(filtered[index].Real, short.MinValue, short.MaxValue);
            output[index] = (short)clipped;
        }

        return output;
    }

    internal LaserDiscAnalogAudioBlock DecodeAnalogAudioBlock(
        ReadOnlySpan<Complex> spectrum,
        LaserDiscAnalogAudioFilterSet filters)
    {
        double[] left = DecodeAnalogAudioChannel(spectrum, filters.Left);
        double[] right = DecodeAnalogAudioChannel(spectrum, filters.Right);
        return new LaserDiscAnalogAudioBlock(left, right, filters.DecimationFactor);
    }

    internal LaserDiscAnalogAudioBlock ApplyAnalogAudioPhase2(LaserDiscAnalogAudioBlock fieldAudio)
    {
        return analogAudioFilters is null
            ? fieldAudio
            : LaserDiscAnalogAudioPhase2.Apply(fieldAudio, analogAudioFilters);
    }

    internal LaserDiscAnalogAudioBlock ApplyAnalogAudioPhase2(
        LaserDiscAnalogAudioBlock fieldAudio,
        int workerBudget)
    {
        return analogAudioFilters is null
            ? fieldAudio
            : LaserDiscAnalogAudioPhase2.ApplyForDecode(fieldAudio, analogAudioFilters, workerBudget);
    }

    private double[] DecodeAnalogAudioChannel(
        ReadOnlySpan<Complex> spectrum,
        LaserDiscAnalogAudioChannelFilter filter)
    {
        Complex[] sliced = RfSpectrumSlice.Slice(spectrum, filter.LowBin, filter.BinCount, spectrum.Length);
        if (filter.Stage1Filter is { } stage1 && stage1.Length == sliced.Length)
        {
            ComplexMultiply.ApplyInPlace(sliced, stage1);
        }
        else
        {
            // Preserve the original prefix/exception behavior for malformed lengths.
            for (int i = 0; i < sliced.Length; i++)
            {
                sliced[i] *= filter.Stage1Filter[i];
            }
        }

        demodulator.InverseLaserDiscFullSpectrumInPlace(
            sliced,
            useDuccExact: false);
        double[] demodulated = PortedMath.UnwrapHilbert(sliced, filter.SliceSampleRateHz);
        for (int i = 0; i < demodulated.Length; i++)
        {
            demodulated[i] = (float)(demodulated[i] + filter.LowFrequencyHz);
        }

        return demodulated;
    }

    private Complex[] FilterLaserDiscSignal(
        ReadOnlySpan<Complex> spectrum,
        ReadOnlySpan<Complex> filter)
    {
        if (filter.Length != spectrum.Length)
        {
            throw new ArgumentException(
                "Frequency filter length must match input block length.",
                nameof(filter));
        }

        var filtered = new Complex[spectrum.Length];
        ComplexMultiply.Apply(spectrum, filter, filtered);

        demodulator.InverseLaserDiscFullSpectrumInPlace(
            filtered,
            useDuccExact: false);
        return filtered;
    }

    internal static void QuantizeVideoChannels(RfDemodulatedBlock block)
    {
        RfSamplePrecision.QuantizeToFloat32InPlace(block.Video);
        RfSamplePrecision.QuantizeToFloat32InPlace(block.DemodRaw);
        RfSamplePrecision.QuantizeToFloat32InPlace(block.VideoLowPass);
        if (block.LdRfHighPassFloat32 is null)
        {
            RfSamplePrecision.QuantizeToFloat32InPlace(block.RfHighPass);
        }
        if (block.VideoBurst is not null)
        {
            RfSamplePrecision.QuantizeToFloat32InPlace(block.VideoBurst);
        }

        if (block.VideoPilot is not null)
        {
            RfSamplePrecision.QuantizeToFloat32InPlace(block.VideoPilot);
        }
    }
}
