using System.Numerics;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed class CvbsRfBlockStage : IDisposable
{
    private readonly CvbsDecodeOptions _options;
    private readonly DecodeFilterSet _filters;
    private readonly DecodeFilterOptions _filterOptions;
    private readonly double _sampleRateHz;
    private readonly ThreadLocal<IVhsRealFftPlan>? _nativeFft;

    internal CvbsRfBlockStage(
        CvbsDecodeOptions options,
        DecodeFilterSet filters,
        DecodeFilterOptions filterOptions,
        double sampleRateHz,
        DspBackend dspBackend)
    {
        _options = options;
        _filters = filters;
        _filterOptions = filterOptions;
        _sampleRateHz = sampleRateHz;
        if (VhsRealFftPlans.GetNativePlanFactory(dspBackend) is { } createPlan)
        {
            _nativeFft = new ThreadLocal<IVhsRealFftPlan>(
                () => createPlan(filters.VideoLowPass05.Length), trackAllValues: true);
        }
    }

    internal RfDemodulatedBlock Decode(ReadOnlySpan<double> input)
    {
        IVhsRealFftPlan? nativeFft = _nativeFft?.Value;
        Complex[] inputHalfSpectrum = Forward(input);
        double[] reconstructedInput = InverseCvbs(inputHalfSpectrum, input.Length, nativeFft);
        Complex[] Forward(ReadOnlySpan<double> data)
        {
            if (nativeFft is null)
            {
                return PocketFftComplex.ForwardDuccReal(data);
            }

            var output = new Complex[(data.Length / 2) + 1];
            nativeFft.Forward(data, output);
            return output;
        }
        double[] luma = _options.AutoSync
            ? reconstructedInput
            : ConvertCvbsRawToHz(reconstructedInput, _options.VideoOutput);
        if (_filterOptions.ChromaTrap is not null)
        {
            luma = RfDemodulator.ApplyChromaTrap(luma, _sampleRateHz, _filterOptions.ChromaTrap.FscHz);
        }

        if (_filterOptions.VideoNotchHz is { } notchHz)
        {
            luma = IirFilter.ApplyForwardBackward(
                IirFilterDesign.Notch(
                    notchHz / (_sampleRateHz / 2.0),
                    _filterOptions.VideoNotchQ),
                luma);
        }

        Complex[] lumaSpectrum = Forward(luma);
        double[] video = luma.ToArray();
        double[] videoLowPass = FilterCvbsRealSignal(
            lumaSpectrum,
            _filters.VideoLowPass05,
            luma.Length,
            nativeFft);
        if (_filters.VideoLowPass05Offset != 0)
        {
            videoLowPass = FrequencyDomainFilter.Roll(videoLowPass, -_filters.VideoLowPass05Offset);
        }

        double[]? videoBurst = _filters.CvbsVideoBurst is null
            ? null
            : FilterCvbsRealSignal(lumaSpectrum, _filters.CvbsVideoBurst, luma.Length, nativeFft);
        if (videoBurst is not null)
        {
            for (int i = 0; i < videoBurst.Length; i++)
            {
                videoBurst[i] = (float)videoBurst[i];
            }
        }

        double[] envelope = new double[luma.Length];
        for (int i = 0; i < envelope.Length; i++)
        {
            envelope[i] = Math.Abs(luma[i]);
        }

        return new RfDemodulatedBlock(
            video,
            luma.ToArray(),
            [],
            envelope,
            videoLowPass,
            luma.ToArray(),
            VideoBurst: videoBurst);
    }

    internal static double[] ConvertCvbsRawToHz(ReadOnlySpan<double> input, VideoOutputConverter converter)
    {
        var output = new double[input.Length];
        double whiteHz = converter.IreToHz(100.0);
        double syncHz = converter.IreToHz(converter.VSyncIre);
        for (int i = 0; i < output.Length; i++)
        {
            double luma = input[i] + (ushort.MaxValue / 2.0);
            luma /= 4.0 * ushort.MaxValue;
            luma *= whiteHz;
            luma += syncHz;
            output[i] = luma;
        }

        return output;
    }

    public void Dispose()
    {
        if (_nativeFft is not null)
        {
            foreach (IVhsRealFftPlan plan in _nativeFft.Values)
            {
                plan.Dispose();
            }
            _nativeFft.Dispose();
        }
    }

    private static double[] FilterCvbsRealSignal(
        ReadOnlySpan<Complex> halfSpectrum,
        ReadOnlySpan<Complex> fullFilter,
        int realLength, IVhsRealFftPlan? nativeFft)
    {
        int expectedHalfLength = (realLength / 2) + 1;
        if (halfSpectrum.Length != expectedHalfLength)
        {
            throw new ArgumentException("Half-spectrum length must match the real input length.", nameof(halfSpectrum));
        }

        if (fullFilter.Length < expectedHalfLength)
        {
            throw new ArgumentException("Frequency filter is shorter than the real half-spectrum.", nameof(fullFilter));
        }

        var filtered = new Complex[expectedHalfLength];
        NumpyComplexMultiply.Apply(halfSpectrum, fullFilter[..expectedHalfLength], filtered);

        return InverseCvbs(filtered, realLength, nativeFft);
    }

    private static double[] InverseCvbs(ReadOnlySpan<Complex> input, int length, IVhsRealFftPlan? nativeFft)
    {
        if (nativeFft is null)
        {
            return PocketFftComplex.InverseDuccReal(input, length);
        }

        var output = new double[length];
        nativeFft.Inverse(input, output);
        return output;
    }
}
