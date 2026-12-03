using System.Numerics;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

// The pipeline owns the destination leases and the optional IPP filter pool.
internal readonly struct VhsRfChromaDecoder(
    DecodeFilterSet filters,
    bool useChromaAfc,
    bool useApproxFrequencyDomainChroma,
    bool useCurrentChromaShiftDc,
    IppSos32FilterPool? chromaBurstIppSos,
    SosFilter.Float32Plan? chromaSosPlan = null)
{
    internal bool UsesManagedSosPlan => chromaSosPlan is not null;

    internal readonly record struct BlockPlan(
        bool UseApproxFrequencyDomainChroma,
        bool KeepCompactChroma,
        float[]? ApproxDestination,
        float[]? CurrentIppDestination);

    internal BlockPlan PrepareBlock(
        int inputLength,
        bool retainRfDiagnosticChannels,
        RfDemodulator demodulator,
        float[]? reusableDestination)
    {
        bool useApprox = useApproxFrequencyDomainChroma && !retainRfDiagnosticChannels;
        float[]? approxDestination = useApprox
            ? reusableDestination ?? new float[inputLength]
            : null;
        bool keepCompactChroma = !retainRfDiagnosticChannels
            && !useChromaAfc
            && filters.ChromaBurstSos is not null
            && !filters.ChromaBurstUsesDemodulatedVideo
            && filters.ChromaBurstAudioNotch is null
            && filters.ChromaBurstVideoNotch is null;
        float[]? currentIppDestination = keepCompactChroma
            && useCurrentChromaShiftDc
            && demodulator.DspBackend == DspBackend.IppFast
            && filters.CurrentChromaBlockGain is not null
            ? reusableDestination ?? new float[inputLength]
            : null;
        return new BlockPlan(useApprox, keepCompactChroma, approxDestination, currentIppDestination);
    }

    internal RfDemodulatedBlock Decode(
        double[] input,
        RfDemodulatedBlock demodulated,
        in BlockPlan plan,
        float[]? reusableDestination)
    {
        if (filters.ChromaBurst is null && filters.ChromaBurstSos is null)
        {
            return demodulated;
        }

        float[]? frequencyDomainChroma = demodulated.ChromaFloat32 ?? plan.ApproxDestination;
        float[]? currentChroma = frequencyDomainChroma is null
            && filters.CurrentChromaBlockGain is { } blockGain
            ? DecodeCurrentChromaBlock(
                filters.ChromaBurstUsesDemodulatedVideo ? demodulated.Video : input,
                blockGain,
                filters.ChromaOffsetSamples,
                reusableDestination)
            : null;

        return plan.KeepCompactChroma
            ? demodulated with
            {
                ChromaFloat32 = currentChroma ?? (frequencyDomainChroma is not null
                    ? ShiftFrequencyDomainChroma(
                        frequencyDomainChroma,
                        filters,
                        useCurrentChromaShiftDc)
                    : DecodeChromaBurstFloat32(
                        input,
                        filters,
                        useCurrentChromaShiftDc,
                        reusableDestination,
                        chromaBurstIppSos,
                        chromaSosPlan))
            }
            : demodulated with
            {
                Chroma = currentChroma is not null
                    ? Array.ConvertAll(currentChroma, static value => (double)value)
                    : useChromaAfc
                    ? input.ToArray()
                    : DecodeChromaBurst(
                        filters.ChromaBurstUsesDemodulatedVideo
                            ? demodulated.Video
                            : input,
                        filters,
                        useCurrentChromaShiftDc,
                        chromaBurstIppSos,
                        chromaSosPlan)
            };
    }

    private static double[] DecodeChromaBurst(
        ReadOnlySpan<double> input,
        DecodeFilterSet filters,
        bool useCurrentChromaShiftDc,
        IppSos32FilterPool? ippFilter,
        SosFilter.Float32Plan? sosPlan)
    {
        bool retainFloat32 = filters.ChromaBurstSos is not null
            && !filters.ChromaBurstUsesDemodulatedVideo;
        double[] chroma = filters.ChromaBurstSos is not null
            ? retainFloat32
                ? ApplyFloat32SosToDouble(filters.ChromaBurstSos, input, ippFilter, sosPlan)
                : SosFilter.ApplyForwardBackward(filters.ChromaBurstSos, input)
            : FilterRealSignal(
                PocketFftComplex.ForwardReal(input),
                filters.ChromaBurst ?? throw new InvalidOperationException("A chroma burst filter is required."));
        if (filters.ChromaBurstAudioNotch is not null)
        {
            chroma = IirFilter.ApplyForwardBackward(filters.ChromaBurstAudioNotch, chroma);
            retainFloat32 = false;
        }

        if (filters.ChromaBurstVideoNotch is not null)
        {
            chroma = IirFilter.ApplyForwardBackward(filters.ChromaBurstVideoNotch, chroma);
            retainFloat32 = false;
        }

        if (retainFloat32)
        {
            return useCurrentChromaShiftDc
                ? VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32CurrentInPlace(
                    chroma,
                    filters.ChromaOffsetSamples)
                : VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32InPlace(
                    chroma,
                    filters.ChromaOffsetSamples);
        }

        return VhsChromaDecoder.ShiftChromaAndRemoveDcInPlace(
            chroma,
            filters.ChromaOffsetSamples);
    }

    internal static float[] DecodeCurrentChromaBlock(
        ReadOnlySpan<double> input, ReadOnlySpan<Complex> gain, int offset, float[]? destination = null)
    {
        float[] chroma = destination ?? new float[input.Length];
        PocketFftComplex.FilterDuccRealToSingle(input, gain, chroma.AsSpan(0, input.Length));
        return VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32CurrentInPlace(chroma, offset);
    }

    private static float[] ShiftFrequencyDomainChroma(
        float[] chroma,
        DecodeFilterSet filters,
        bool useCurrentChromaShiftDc)
        => useCurrentChromaShiftDc
            ? VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32CurrentInPlace(
                chroma,
                filters.ChromaOffsetSamples)
            : VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32InPlace(
                chroma,
                filters.ChromaOffsetSamples);

    private static float[] DecodeChromaBurstFloat32(
        ReadOnlySpan<double> input,
        DecodeFilterSet filters,
        bool useCurrentChromaShiftDc,
        float[]? destination,
        IppSos32FilterPool? ippFilter,
        SosFilter.Float32Plan? sosPlan)
    {
        IReadOnlyList<SosSection> chromaBurstSos = filters.ChromaBurstSos
            ?? throw new InvalidOperationException("A float32 chroma burst SOS filter is required.");
        float[] chroma = destination ?? (input.IsEmpty ? [] : new float[input.Length]);
        if (sosPlan is null)
        {
            SosFilter.ApplyForwardBackwardFloat32ToSingle(chromaBurstSos, input, chroma, ippFilter: ippFilter);
        }
        else
        {
            sosPlan.ApplyToSingle(input, chroma);
        }

        return useCurrentChromaShiftDc
            ? VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32CurrentInPlace(
                chroma,
                filters.ChromaOffsetSamples)
            : VhsChromaDecoder.ShiftChromaAndRemoveDcFloat32InPlace(
                chroma,
                filters.ChromaOffsetSamples);
    }

    private static double[] ApplyFloat32SosToDouble(
        IReadOnlyList<SosSection> sections,
        ReadOnlySpan<double> input,
        IppSos32FilterPool? ippFilter,
        SosFilter.Float32Plan? sosPlan)
    {
        var output = new double[input.Length];
        if (sosPlan is null)
        {
            SosFilter.ApplyForwardBackwardFloat32(sections, input, output, ippFilter: ippFilter);
        }
        else
        {
            sosPlan.ApplyToDouble(input, output);
        }

        return output;
    }

    private static double[] FilterRealSignal(ReadOnlySpan<Complex> spectrum, ReadOnlySpan<Complex> filter)
    {
        if (filter.Length != spectrum.Length)
        {
            throw new ArgumentException("Frequency filter length must match input block length.", nameof(filter));
        }

        var filtered = new Complex[spectrum.Length];
        for (int i = 0; i < filtered.Length; i++)
        {
            filtered[i] = spectrum[i] * filter[i];
        }

        Complex[] complex = PocketFftComplex.Inverse(filtered);
        var real = new double[complex.Length];
        for (int i = 0; i < real.Length; i++)
        {
            real[i] = complex[i].Real;
        }

        return real;
    }
}
