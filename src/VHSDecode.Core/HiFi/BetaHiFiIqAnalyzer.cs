using VHSDecode.Core.Dsp;
using static VHSDecode.Core.HiFi.BetaHiFiRfGeometry;

namespace VHSDecode.Core.HiFi;

internal sealed record BetaHiFiIqBlock(float[][] FmHz, double[][] Power, float[][] InstantPower, int RfSamples)
{
    internal int Length => FmHz[0].Length;
}

/// <summary>Channelizes one contextual RF window into four carrier power and FM traces.</summary>
internal sealed class BetaHiFiIqAnalyzer
{
    private static readonly double[] Carriers = [87.75, 97.25, 106.75, 116.25];
    private readonly BetaHiFiRfGeometry _geometry;
    private readonly float[] _rfTaps;
    private readonly float[] _iqTaps;
    private readonly int _decimation;
    private readonly int _threads;
    private readonly SosSection[] _powerFilter = IirFilterDesign.ButterworthLowPassScipySos(2, 1500.0 / (IqRate / 2));

    internal BetaHiFiIqAnalyzer(BetaHiFiRfGeometry geometry, int threads)
    {
        _geometry = geometry;
        _decimation = (int)geometry.InputRateHz / 5_000_000;
        _threads = Math.Min(threads, 4);
        _rfTaps = BetaHiFiSignalDsp.FirWin(20 * _decimation + 1, 1.0 / _decimation, 5).Select(x => (float)x).ToArray();
        _iqTaps = BetaHiFiSignalDsp.FirWin(639, 110_000.0 / 2_500_000, 8.6).Select(x => (float)x).ToArray();

    }

    internal static double[] CarrierFrequenciesHz => Carriers.Select(x => x * (15_750_000.0 / 1001)).ToArray();

    internal BetaHiFiIqBlock Analyze(ReadOnlySpan<float> rf)
    {
        if (rf.Length <= 2 * _geometry.ContextRfSamples || rf.Length > _geometry.EmitRfSamples + 2 * _geometry.ContextRfSamples)
        {
            throw new ArgumentException("Beta RF blocks require a nonempty central region with 250 ms context on each side.", nameof(rf));
        }

        foreach (float value in rf)
        {
            if (!float.IsFinite(value))
            {
                throw new ArgumentException("Beta RF contains nonfinite samples.", nameof(rf));
            }
        }

        float[] reduced = BetaHiFiSignalDsp.Decimate(rf, _decimation, _rfTaps);
        var fm = new float[4][];
        var powers = new double[4][];
        var instantaneous = new float[4][];
        Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = _threads }, branch =>
        {
            double increment = -2 * Math.PI * Carriers[branch] * (15_750_000.0 / 1001) / 5_000_000;
            (double stepImaginary, double stepReal) = Math.SinCos(increment);
            double real = 1;
            double imaginary = 0;
            var mixedReal = new float[reduced.Length];
            var mixedImaginary = new float[reduced.Length];
            for (int i = 0; i < reduced.Length; i++)
            {
                if ((i & 4095) == 0)
                {
                    (imaginary, real) = Math.SinCos(i * increment);
                }

                mixedReal[i] = reduced[i] * (float)real;
                mixedImaginary[i] = reduced[i] * (float)imaginary;
                (real, imaginary) = (real * stepReal - imaginary * stepImaginary,
                    imaginary * stepReal + real * stepImaginary);
            }

            float[] iqReal = BetaHiFiSignalDsp.Decimate(mixedReal, 10, _iqTaps);
            float[] iqImaginary = BetaHiFiSignalDsp.Decimate(mixedImaginary, 10, _iqTaps);
            int count = iqReal.Length - 1;
            var frequency = new float[count];
            var power = new float[count];
            var powerDouble = new double[count];
            float scale = (float)(IqRate / (2 * Math.PI));
            for (int i = 0; i < count; i++)
            {
                float productReal = iqReal[i + 1] * iqReal[i] + iqImaginary[i + 1] * iqImaginary[i];
                float productImaginary = iqImaginary[i + 1] * iqReal[i] - iqReal[i + 1] * iqImaginary[i];
                frequency[i] = MathF.Atan2(productImaginary, productReal) * scale;
                power[i] = iqReal[i + 1] * iqReal[i + 1] + iqImaginary[i + 1] * iqImaginary[i + 1];
                powerDouble[i] = power[i];
            }

            double[] smoothed = SosFilter.ApplyForwardBackward(_powerFilter, powerDouble);
            for (int i = 0; i < smoothed.Length; i++)
            {
                smoothed[i] = Math.Max(FloatTiny, smoothed[i]);
            }

            fm[branch] = frequency;
            powers[branch] = smoothed;
            instantaneous[branch] = power;
        });

        return new BetaHiFiIqBlock(fm, powers, instantaneous, rf.Length);
    }
}
