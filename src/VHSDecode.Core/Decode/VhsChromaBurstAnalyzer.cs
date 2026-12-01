using System.Runtime.InteropServices;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal static class VhsChromaBurstAnalyzer
{
    internal static ChromaBurstDemodulationResult DemodBurst(
        ReadOnlySpan<double> burst,
        double lineScale,
        int lineStart,
        int burstStart,
        ReadOnlySpan<double> burstSin,
        ReadOnlySpan<double> burstCos,
        bool useFloat32Samples = false)
        => DemodBurstValue(
            burst,
            lineScale,
            lineStart,
            burstStart,
            burstSin,
            burstCos,
            useFloat32Samples).ToPublicResult();

    private static ChromaBurstDemodulationValue DemodBurstValue(
        ReadOnlySpan<double> burst,
        double lineScale,
        int lineStart,
        int burstStart,
        ReadOnlySpan<double> burstSin,
        ReadOnlySpan<double> burstCos,
        bool useFloat32Samples)
    {
        if (burstStart < 0 || burstStart + burst.Length > burstSin.Length || burstStart + burst.Length > burstCos.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(burstStart), "Burst carrier tables must cover the requested burst range.");
        }

        if (useFloat32Samples)
        {
            return DemodBurstFloat32(
                burst,
                lineScale,
                lineStart,
                burstStart,
                burstSin,
                burstCos);
        }

        Span<double> iFirst = stackalloc double[4];
        Span<double> iSecond = stackalloc double[4];
        Span<double> qFirst = stackalloc double[4];
        Span<double> qSecond = stackalloc double[4];
        int vectorLength = burst.Length & ~7;
        for (int index = 0; index < vectorLength; index += 8)
        {
            for (int lane = 0; lane < 4; lane++)
            {
                int first = index + lane;
                int second = first + 4;
                double firstSample = burst[first];
                double secondSample = burst[second];
                iFirst[lane] = Math.FusedMultiplyAdd(
                    firstSample,
                    (float)burstCos[burstStart + first],
                    iFirst[lane]);
                iSecond[lane] = Math.FusedMultiplyAdd(
                    secondSample,
                    (float)burstCos[burstStart + second],
                    iSecond[lane]);
                qFirst[lane] = Math.FusedMultiplyAdd(
                    firstSample,
                    (float)burstSin[burstStart + first],
                    qFirst[lane]);
                qSecond[lane] = Math.FusedMultiplyAdd(
                    secondSample,
                    (float)burstSin[burstStart + second],
                    qSecond[lane]);
            }
        }

        double i0 = iSecond[0] + iFirst[0];
        double i1 = iSecond[1] + iFirst[1];
        double i2 = iSecond[2] + iFirst[2];
        double i3 = iSecond[3] + iFirst[3];
        double q0 = qSecond[0] + qFirst[0];
        double q1 = qSecond[1] + qFirst[1];
        double q2 = qSecond[2] + qFirst[2];
        double q3 = qSecond[3] + qFirst[3];
        double iComponent = (i0 + i2) + (i1 + i3);
        double qComponent = (q0 + q2) + (q1 + q3);
        for (int index = vectorLength; index < burst.Length; index++)
        {
            double sample = burst[index];
            iComponent = Math.FusedMultiplyAdd(sample, (float)burstCos[burstStart + index], iComponent);
            qComponent = Math.FusedMultiplyAdd(sample, (float)burstSin[burstStart + index], qComponent);
        }

        double phaseDegrees = VhsChromaGeometry.PositiveDegrees(Math.Atan2(qComponent, iComponent) * (180.0 / Math.PI));
        double phaseOffsetDegrees = VhsChromaGeometry.PositiveDegrees(
            (burstStart - lineStart) * Math.FusedMultiplyAdd(-lineScale, 90.0, 90.0));
        return new ChromaBurstDemodulationValue(
            phaseDegrees,
            phaseOffsetDegrees,
            NumpyHypot(iComponent, qComponent),
            iComponent,
            qComponent);
    }

    private static ChromaBurstDemodulationValue DemodBurstFloat32(
        ReadOnlySpan<double> burst,
        double lineScale,
        int lineStart,
        int burstStart,
        ReadOnlySpan<double> burstSin,
        ReadOnlySpan<double> burstCos)
    {
        Span<double> i0 = stackalloc double[4];
        Span<double> i1 = stackalloc double[4];
        Span<double> i2 = stackalloc double[4];
        Span<double> i3 = stackalloc double[4];
        Span<double> q0 = stackalloc double[4];
        Span<double> q1 = stackalloc double[4];
        Span<double> q2 = stackalloc double[4];
        Span<double> q3 = stackalloc double[4];
        int mainEnd = burst.Length & ~15;
        for (int index = 0; index < mainEnd; index += 16)
        {
            for (int lane = 0; lane < 4; lane++)
            {
                AccumulateFloat32Burst(burst, burstSin, burstCos, burstStart, index + lane, ref i0[lane], ref q0[lane]);
                AccumulateFloat32Burst(burst, burstSin, burstCos, burstStart, index + lane + 4, ref i1[lane], ref q1[lane]);
                AccumulateFloat32Burst(burst, burstSin, burstCos, burstStart, index + lane + 8, ref i2[lane], ref q2[lane]);
                AccumulateFloat32Burst(burst, burstSin, burstCos, burstStart, index + lane + 12, ref i3[lane], ref q3[lane]);
            }
        }

        double iComponent = HorizontalSum(i0, i1, i2, i3);
        double qComponent = HorizontalSum(q0, q1, q2, q3);
        int epilogueEnd = burst.Length & ~3;
        if (epilogueEnd > mainEnd)
        {
            Span<double> epilogueI = stackalloc double[4];
            Span<double> epilogueQ = stackalloc double[4];
            epilogueI[0] = iComponent;
            epilogueQ[0] = qComponent;
            for (int index = mainEnd; index < epilogueEnd; index += 4)
            {
                for (int lane = 0; lane < 4; lane++)
                {
                    AccumulateFloat32Burst(
                        burst,
                        burstSin,
                        burstCos,
                        burstStart,
                        index + lane,
                        ref epilogueI[lane],
                        ref epilogueQ[lane]);
                }
            }

            iComponent = (epilogueI[0] + epilogueI[2]) + (epilogueI[1] + epilogueI[3]);
            qComponent = (epilogueQ[0] + epilogueQ[2]) + (epilogueQ[1] + epilogueQ[3]);
        }

        for (int index = epilogueEnd; index < burst.Length; index++)
        {
            AccumulateFloat32Burst(
                burst,
                burstSin,
                burstCos,
                burstStart,
                index,
                ref iComponent,
                ref qComponent);
        }

        double phaseDegrees = VhsChromaGeometry.PositiveDegrees(Math.Atan2(qComponent, iComponent) * (180.0 / Math.PI));
        double phaseOffsetDegrees = VhsChromaGeometry.PositiveDegrees(
            (burstStart - lineStart) * Math.FusedMultiplyAdd(-lineScale, 90.0, 90.0));
        return new ChromaBurstDemodulationValue(
            phaseDegrees,
            phaseOffsetDegrees,
            NumpyHypot(iComponent, qComponent),
            iComponent,
            qComponent);

        static double HorizontalSum(
            ReadOnlySpan<double> group0,
            ReadOnlySpan<double> group1,
            ReadOnlySpan<double> group2,
            ReadOnlySpan<double> group3)
        {
            double lane0 = ((group1[0] + group0[0]) + group2[0]) + group3[0];
            double lane1 = ((group1[1] + group0[1]) + group2[1]) + group3[1];
            double lane2 = ((group1[2] + group0[2]) + group2[2]) + group3[2];
            double lane3 = ((group1[3] + group0[3]) + group2[3]) + group3[3];
            return (lane0 + lane2) + (lane1 + lane3);
        }
    }

    private static void AccumulateFloat32Burst(
        ReadOnlySpan<double> burst,
        ReadOnlySpan<double> burstSin,
        ReadOnlySpan<double> burstCos,
        int burstStart,
        int index,
        ref double iAccumulator,
        ref double qAccumulator)
    {
        float sample = (float)burst[index];
        float iProduct = sample * (float)burstCos[burstStart + index];
        float qProduct = sample * (float)burstSin[burstStart + index];
        iAccumulator += iProduct;
        qAccumulator += qProduct;
    }

    internal static ChromaBurstDemodulationResult ProbeUpconvertedBurst(
        ReadOnlySpan<double> chroma,
        IReadOnlyList<double[]> chromaHeterodyne,
        int phaseRotation,
        int burstStart,
        int burstEnd,
        ReadOnlySpan<double> burstSin,
        ReadOnlySpan<double> burstCos,
        double lineScale,
        int lineNumber,
        int lineOffset,
        int lineLength,
        Func<double[], double[]>? burstFilter = null,
        bool useFloat32Samples = false)
        => ProbeUpconvertedBurstValue(
            chroma,
            chromaHeterodyne,
            phaseRotation,
            burstStart,
            burstEnd,
            burstSin,
            burstCos,
            lineScale,
            lineNumber,
            lineOffset,
            lineLength,
            burstFilter,
            useFloat32Samples).ToPublicResult();

    internal static ChromaBurstDemodulationValue ProbeUpconvertedBurstValue(
        ReadOnlySpan<double> chroma,
        IReadOnlyList<double[]> chromaHeterodyne,
        int phaseRotation,
        int burstStart,
        int burstEnd,
        ReadOnlySpan<double> burstSin,
        ReadOnlySpan<double> burstCos,
        double lineScale,
        int lineNumber,
        int lineOffset,
        int lineLength,
        Func<double[], double[]>? burstFilter,
        bool useFloat32Samples)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lineOffset);
        VhsChromaGeometry.ValidateBurstRange(burstStart, burstEnd, lineLength);
        (int lineStart, _) = VhsChromaGeometry.GetLineRange(chroma.Length, lineOffset, lineLength, lineNumber);
        if (phaseRotation < 0 || phaseRotation >= chromaHeterodyne.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(phaseRotation));
        }

        double[] heterodyne = chromaHeterodyne[phaseRotation];
        if (heterodyne.Length < chroma.Length)
        {
            throw new ArgumentException("Chroma heterodyne table is shorter than the chroma field.", nameof(chromaHeterodyne));
        }

        int burstPadding = burstEnd - burstStart;
        int paddedStart = Math.Max(0, lineStart + burstStart - burstPadding);
        int paddedEnd = Math.Min(chroma.Length, paddedStart + burstEnd + burstPadding);
        var paddedBurst = new double[paddedEnd - paddedStart];
        for (int i = 0; i < paddedBurst.Length; i++)
        {
            int sourceIndex = paddedStart + i;
            float heterodyneSample = (float)heterodyne[sourceIndex];
            paddedBurst[i] = useFloat32Samples
                ? (float)(heterodyneSample * (float)chroma[sourceIndex])
                : heterodyneSample * chroma[sourceIndex];
        }

        double[] filteredPadded = burstFilter?.Invoke(paddedBurst) ?? paddedBurst;
        int filteredStart = Math.Min(burstPadding, filteredPadded.Length);
        int filteredEnd = Math.Max(filteredStart, filteredPadded.Length - burstPadding);
        return DemodBurstValue(
            filteredPadded.AsSpan(filteredStart, filteredEnd - filteredStart),
            lineScale,
            lineStart,
            paddedStart + burstPadding,
            burstSin,
            burstCos,
            useFloat32Samples);
    }

    internal static ChromaBurstDemodulationResult ProbeUpconvertedBurstCurrent(
        ReadOnlySpan<double> chroma,
        IReadOnlyList<double[]> chromaHeterodyne,
        int phaseRotation,
        int burstStart,
        int burstEnd,
        ReadOnlySpan<double> burstSin,
        ReadOnlySpan<double> burstCos,
        int lineNumber,
        int lineOffset,
        int lineLength,
        double fscHz,
        Func<double[], double[]>? burstFilter = null,
        bool useFloat32Samples = false)
        => ProbeUpconvertedBurstCurrentCore(
            chroma,
            chromaHeterodyne,
            phaseRotation,
            burstStart,
            burstEnd,
            burstSin,
            burstCos,
            lineNumber,
            lineOffset,
            lineLength,
            fscHz,
            burstFilter,
            useFloat32Samples,
            CurrentChromaBurstFitter.DefaultMaximumIterations,
            carrierTableCache: null).ToPublicResult();

    internal static ChromaBurstDemodulationValue ProbeUpconvertedBurstCurrentCore(
        ReadOnlySpan<double> chroma,
        IReadOnlyList<double[]> chromaHeterodyne,
        int phaseRotation,
        int burstStart,
        int burstEnd,
        ReadOnlySpan<double> burstSin,
        ReadOnlySpan<double> burstCos,
        int lineNumber,
        int lineOffset,
        int lineLength,
        double fscHz,
        Func<double[], double[]>? burstFilter,
        bool useFloat32Samples,
        int maximumFitIterations,
        VhsChromaCarrierTableCache? carrierTableCache)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lineOffset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fscHz);
        VhsChromaGeometry.ValidateBurstRange(burstStart, burstEnd, lineLength);
        (int lineStart, _) = VhsChromaGeometry.GetLineRange(
            chroma.Length,
            lineOffset,
            lineLength,
            lineNumber);
        if (phaseRotation < 0 || phaseRotation >= chromaHeterodyne.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(phaseRotation));
        }

        double[] heterodyne = chromaHeterodyne[phaseRotation];
        if (heterodyne.Length < chroma.Length)
        {
            throw new ArgumentException(
                "Chroma heterodyne table is shorter than the chroma field.",
                nameof(chromaHeterodyne));
        }

        int burstPadding = burstStart;
        int paddedStart = Math.Max(0, lineStart + burstStart - burstPadding);
        int paddedEnd = Math.Min(
            chroma.Length,
            lineStart + burstEnd + burstPadding);
        int paddedLength = Math.Max(0, paddedEnd - paddedStart);
        double[] paddedBurst = carrierTableCache?.RentBurstProbeBuffer(paddedLength)
            ?? new double[paddedLength];
        try
        {
            for (int index = 0; index < paddedBurst.Length; index++)
            {
                int sourceIndex = paddedStart + index;
                float heterodyneSample = (float)heterodyne[sourceIndex];
                paddedBurst[index] = useFloat32Samples
                    ? (float)(heterodyneSample * (float)chroma[sourceIndex])
                    : heterodyneSample * chroma[sourceIndex];
            }

            double[] filteredPadded = burstFilter?.Invoke(paddedBurst) ?? paddedBurst;
            int filteredStart = Math.Min(burstPadding, filteredPadded.Length);
            int filteredEnd = Math.Max(
                filteredStart,
                filteredPadded.Length - burstPadding);
            int globalBurstStart = checked(paddedStart + burstPadding);
            CurrentChromaBurstFit fit = CurrentChromaBurstFitter.Fit(
                filteredPadded.AsSpan(
                    filteredStart,
                    filteredEnd - filteredStart),
                globalBurstStart,
                burstSin,
                burstCos,
                fscHz,
                maximumFitIterations);
            return new ChromaBurstDemodulationValue(
                fit.PhaseDegrees,
                PhaseOffsetDegrees: 0.0,
                fit.Magnitude,
                fit.I,
                fit.Q)
            {
                Start = paddedStart,
                End = paddedEnd,
                Center = fit.Center,
                Amplitude = fit.Amplitude,
                Dc = fit.Dc,
                FrequencyHz = fit.FrequencyHz
            };
        }
        finally
        {
            carrierTableCache?.ReturnBurstProbeBuffer(paddedBurst);
        }
    }

    private static double NumpyHypot(double x, double y)
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsHypot(x, y);
        }

        if (OperatingSystem.IsLinux())
        {
            return LinuxHypot(x, y);
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacOsHypot(x, y);
        }

        return double.Hypot(x, y);
    }

    [DllImport("ucrtbase.dll", EntryPoint = "_hypot", ExactSpelling = true)]
    private static extern double WindowsHypot(double x, double y);

    [DllImport("libm.so.6", EntryPoint = "hypot", ExactSpelling = true)]
    private static extern double LinuxHypot(double x, double y);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "hypot", ExactSpelling = true)]
    private static extern double MacOsHypot(double x, double y);
}
