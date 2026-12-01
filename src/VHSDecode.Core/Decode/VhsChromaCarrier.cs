using System.Collections.Concurrent;
using System.Numerics;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal static class VhsChromaCarrier
{
    private const int ParallelSampleThreshold = 64 * 1024;

    internal static ChromaCarrierEstimate? EstimateChromaCarrier(
        ReadOnlySpan<double> chroma,
        double sampleRateHz,
        double nominalCarrierHz,
        double lineFrequencyHz,
        double fineTuneStepHz)
    {
        if (chroma.IsEmpty)
        {
            return null;
        }

        if (sampleRateHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        if (nominalCarrierHz <= 0.0 || nominalCarrierHz >= sampleRateHz / 2.0)
        {
            throw new ArgumentOutOfRangeException(nameof(nominalCarrierHz));
        }

        if (lineFrequencyHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(lineFrequencyHz));
        }

        if (fineTuneStepHz <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(fineTuneStepHz));
        }

        int fftLength = chroma.Length;
        Complex[] spectrum = FastFourierTransform.ForwardAnyLength(chroma);
        int half = spectrum.Length / 2;
        double timeStep = 1.0 / sampleRateHz;
        double frequencyStep = 1.0 / (fftLength * timeStep);
        double minHz = Math.Max(0.0, nominalCarrierHz - (2.0 * lineFrequencyHz));
        double maxHz = Math.Min(sampleRateHz / 2.0, nominalCarrierHz + (2.0 * lineFrequencyHz));

        var power = new double[half + 1];
        double maximumPower = 0.0;
        for (int bin = 0; bin <= half; bin++)
        {
            power[bin] = (spectrum[bin].Real * spectrum[bin].Real) + (spectrum[bin].Imaginary * spectrum[bin].Imaginary);
            maximumPower = Math.Max(maximumPower, power[bin]);
        }

        double peakThreshold = maximumPower / 3.0;
        int peakBin = -1;
        double closestDistance = double.PositiveInfinity;
        for (int bin = 1; bin < half; bin++)
        {
            if (power[bin] <= peakThreshold
                || power[bin] <= power[bin - 1]
                || power[bin] <= power[bin + 1])
            {
                continue;
            }

            double frequency = bin * frequencyStep;
            double distance = Math.Abs(frequency - nominalCarrierHz);
            if (distance < closestDistance)
            {
                closestDistance = distance;
                peakBin = bin;
            }
        }

        if (peakBin < 0)
        {
            return null;
        }

        double peakHz = peakBin * frequencyStep;
        double carrierHz = FineTuneCarrier(peakHz, nominalCarrierHz, fineTuneStepHz);
        carrierHz = Math.Clamp(carrierHz, minHz, maxHz);
        int phaseBin = Math.Clamp((int)Math.Round(carrierHz / frequencyStep), 1, half);
        double phaseBinFrequency = phaseBin * frequencyStep;
        double phase = phaseBinFrequency == carrierHz
            ? Math.Atan2(spectrum[phaseBin].Imaginary, spectrum[phaseBin].Real)
            : 0.0;
        return new ChromaCarrierEstimate(
            nominalCarrierHz,
            peakHz,
            carrierHz,
            carrierHz - nominalCarrierHz,
            phase);
    }

    private static double FineTuneCarrier(double peakHz, double nominalCarrierHz, double maxStepHz)
    {
        double tuned = peakHz;
        while (Math.Abs(tuned - nominalCarrierHz) >= maxStepHz)
        {
            tuned += tuned > nominalCarrierHz ? -maxStepHz : maxStepHz;
        }

        double more = tuned + maxStepHz;
        double less = tuned - maxStepHz;
        if (Math.Abs(tuned - nominalCarrierHz) < Math.Abs(less - nominalCarrierHz)
            && Math.Abs(tuned - nominalCarrierHz) < Math.Abs(more - nominalCarrierHz))
        {
            return tuned;
        }

        return Math.Abs(more - nominalCarrierHz) < Math.Abs(less - nominalCarrierHz) ? more : less;
    }

    internal static double[][] BuildHeterodyneTable(
        int sampleCount,
        double fscMHz,
        double colorUnderCarrierMHz,
        double outputSampleRateMHz,
        double phaseDriftRadians = 0.0,
        int workerThreads = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sampleCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputSampleRateMHz);

        double hetWaveScale = (fscMHz + colorUnderCarrierMHz) / outputSampleRateMHz;
        var table = new double[4][];
        void BuildPhase(int phase)
        {
            double phaseOffset = (Math.PI / 2.0 * phase) + phaseDriftRadians;
            table[phase] = new double[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                table[phase][i] = (double)(float)-Math.Cos((Math.Tau * hetWaveScale * i) + phaseOffset);
            }
        }

        if (workerThreads > 1 && sampleCount >= ParallelSampleThreshold)
        {
            Parallel.For(
                0,
                table.Length,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Min(workerThreads, table.Length) },
                BuildPhase);
        }
        else
        {
            for (int phase = 0; phase < table.Length; phase++)
            {
                BuildPhase(phase);
            }
        }

        return table;
    }

    internal static (double[] Sin, double[] Cos) BuildCarrierTables(
        int sampleCount,
        double carrierMHz,
        double outputSampleRateMHz,
        int workerThreads = 1,
        bool useDoubleAngles = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sampleCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputSampleRateMHz);

        double waveScale = carrierMHz / outputSampleRateMHz;
        var sine = new double[sampleCount];
        var cosine = new double[sampleCount];
        void BuildRange(int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                double theta = Math.Tau * waveScale * i;
                if (useDoubleAngles)
                {
                    sine[i] = (float)Math.Sin(theta);
                    cosine[i] = (float)Math.Cos(theta);
                }
                else
                {
                    sine[i] = NumpyTrigFloat32((float)theta, cosine: false);
                    cosine[i] = NumpyTrigFloat32((float)theta, cosine: true);
                }
            }
        }

        if (workerThreads > 1 && sampleCount >= ParallelSampleThreshold)
        {
            Parallel.ForEach(
                Partitioner.Create(0, sampleCount),
                new ParallelOptions { MaxDegreeOfParallelism = workerThreads },
                range => BuildRange(range.Item1, range.Item2));
        }
        else
        {
            BuildRange(0, sampleCount);
        }

        return (sine, cosine);
    }

    private static float NumpyTrigFloat32(float input, bool cosine)
    {
        if (float.IsNaN(input))
        {
            return float.NaN;
        }

        float maximumCodyWaite = cosine ? 71_476.0625f : 117_435.992f;
        if (MathF.Abs(input) > maximumCodyWaite)
        {
            // Keep the float32 angle. Evaluate large-angle trigonometry at double
            // precision before rounding the carrier coefficient to float32.
            return (float)(cosine ? Math.Cos(input) : Math.Sin(input));
        }

        float twoOverPi = BitConverter.Int32BitsToSingle(unchecked((int)0x3F22F983));
        float quadrant = input * twoOverPi;
        const float roundMagic = 12_582_912.0f;
        quadrant = (quadrant + roundMagic) - roundMagic;

        float reduced = MathF.FusedMultiplyAdd(
            quadrant,
            BitConverter.Int32BitsToSingle(unchecked((int)0xBFC90FD8)),
            input);
        reduced = MathF.FusedMultiplyAdd(
            quadrant,
            BitConverter.Int32BitsToSingle(unchecked((int)0xB4A8885A)),
            reduced);
        reduced = MathF.FusedMultiplyAdd(
            quadrant,
            BitConverter.Int32BitsToSingle(unchecked((int)0xA7C234C4)),
            reduced);
        float squared = reduced * reduced;

        float cosineValue = MathF.FusedMultiplyAdd(
            BitConverter.Int32BitsToSingle(0x37CC730B),
            squared,
            BitConverter.Int32BitsToSingle(unchecked((int)0xBAB6036E)));
        cosineValue = MathF.FusedMultiplyAdd(
            cosineValue,
            squared,
            BitConverter.Int32BitsToSingle(0x3D2AAA9E));
        cosineValue = MathF.FusedMultiplyAdd(cosineValue, squared, -0.5f);
        cosineValue = MathF.FusedMultiplyAdd(cosineValue, squared, 1.0f);

        float sineValue = MathF.FusedMultiplyAdd(
            BitConverter.Int32BitsToSingle(0x363E9DDE),
            squared,
            BitConverter.Int32BitsToSingle(unchecked((int)0xB95035DD)));
        sineValue = MathF.FusedMultiplyAdd(
            sineValue,
            squared,
            BitConverter.Int32BitsToSingle(0x3C0888CD));
        sineValue = MathF.FusedMultiplyAdd(sineValue, squared, -1.0f / 6.0f);
        sineValue = MathF.FusedMultiplyAdd(sineValue, squared, 0.0f);
        sineValue = MathF.FusedMultiplyAdd(sineValue, reduced, reduced);

        int integerQuadrant = (int)MathF.Round(quadrant, MidpointRounding.ToEven);
        if (cosine)
        {
            integerQuadrant++;
        }

        float result = (integerQuadrant & 1) == 0 ? sineValue : cosineValue;
        return (integerQuadrant & 2) != 0 ? -result : result;
    }
}
