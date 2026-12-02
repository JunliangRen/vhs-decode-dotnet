using VHSDecode.Core.Dsp;
using static VHSDecode.Core.HiFi.BetaHiFiRfGeometry;

namespace VHSDecode.Core.HiFi;

/// <summary>Decodes contextual NTSC Beta RF windows against one capture's calibration.</summary>
internal sealed class BetaHiFiRfDecoder
{
    private readonly BetaHiFiRfGeometry _geometry;
    private readonly BetaHiFiIqAnalyzer _analyzer;
    private readonly bool _headInterpolation;
    private readonly BetaHiFiHeadRepair _repair;
    private readonly SosSection[] _audioLowPass = IirFilterDesign.ButterworthLowPassScipySos(5, 20_000.0 / (IqRate / 2));
    private readonly SosSection[] _audioHighPass = IirFilterDesign.ButterworthHighPassScipySos(2, 15.0 / (IqRate / 2));

    internal BetaHiFiRfDecoder(double inputRateHz, int threads = 1,
        bool headSwitchingInterpolation = true, bool dropoutCompensation = true, bool muteDropouts = false)
    {
        if (!SupportsInputRate(inputRateHz))
        {
            throw new ArgumentOutOfRangeException(nameof(inputRateHz), "Experimental NTSC Beta HiFi requires 20 or 40 MSPS RF.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        _geometry = new BetaHiFiRfGeometry(inputRateHz, checked((int)inputRateHz / 4), checked((int)inputRateHz * 2));
        _analyzer = new BetaHiFiIqAnalyzer(_geometry, threads);
        _headInterpolation = headSwitchingInterpolation;
        _repair = new BetaHiFiHeadRepair(dropoutCompensation, muteDropouts);
    }

    internal double InputRateHz => _geometry.InputRateHz;
    internal int ContextRfSamples => _geometry.ContextRfSamples;
    internal int EmitRfSamples => _geometry.EmitRfSamples;

    internal BetaHiFiIqBlock Analyze(ReadOnlySpan<float> rf) => _analyzer.Analyze(rf);

    internal BetaHiFiRfCalibration Calibrate(IReadOnlyList<BetaHiFiIqBlock> blocks, IReadOnlyList<int> emitRfSamples)
        => BetaHiFiRfCalibrator.Calibrate(blocks, emitRfSamples, _geometry, _repair);

    internal HiFiDecodedBlock Decode(BetaHiFiIqBlock block, BetaHiFiRfCalibration calibration, int emitRfSamples, long emittedRfSamples = 0)
    {
        ArgumentNullException.ThrowIfNull(calibration);
        ValidateBlock(block);
        _geometry.ValidateEmission(block, emitRfSamples);
        ArgumentOutOfRangeException.ThrowIfNegative(emittedRfSamples);
        int frames = checked((int)(CalculateAudioFrames(checked(emittedRfSamples + emitRfSamples), InputRateHz)
            - CalculateAudioFrames(emittedRfSamples, InputRateHz)));
        // A real EOF may contain fewer RF samples than one 500 kHz IQ period.
        // The phase-difference discriminator then retains context only, and the
        // exact audio clock emits no frames. Validate its geometry, but do not
        // require an invented central IQ/audio sample or run audio filters.
        if (frames == 0)
        {
            return new HiFiDecodedBlock([], [], 0, 0);
        }

        bool[] heads = BetaHiFiHeadTiming.HeadsFromPower(block, calibration);
        (double[] left, double[] right) = _repair.SelectAndRepair(block, heads, calibration);
        if (_headInterpolation)
        {
            BetaHiFiHeadRepair.ApplyGaps(left, right, heads, calibration, block);
        }

        float[] Process(double[] values)
        {
            double[] low = SosFilter.ApplyForwardBackward(_audioLowPass, values);
            double[] high = SosFilter.ApplyForwardBackward(_audioHighPass, low);
            for (int i = 0; i < high.Length; i++)
            {
                high[i] *= .5 / 75_000;
            }

            double[] sampled = BetaHiFiSignalDsp.Resample(high, 12, 125);
            if (sampled.Length < 12_000 + frames)
            {
                throw new InvalidDataException("Beta audio resampler did not retain the requested central emission.");
            }

            var output = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                double value = sampled[12_000 + i];
                if (!double.IsFinite(value))
                {
                    throw new InvalidDataException("Beta HiFi demodulation produced nonfinite audio.");
                }

                output[i] = (float)value;
            }

            return output;
        }

        return new HiFiDecodedBlock(Process(left), Process(right), 0, 0);
    }
}
