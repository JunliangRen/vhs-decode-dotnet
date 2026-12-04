using System.Buffers;
using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.HiFi;

/// <summary>Owns a worker's RF and carrier state before audio conditioning and mixing.</summary>
internal sealed class HiFiRfBlockDecoder
{
    private readonly HiFiDecodePlan _plan;
    private readonly HiFiBlockResamplers _resamplers;
    private readonly int _maximumOscillatorLength;
    private readonly bool _decodeLeft;
    private readonly bool _decodeRight;
    private readonly Action<float[]>? _gnuRadioSink;
    private readonly bool _useQuadrature;
    private readonly bool _useIpp;
    private readonly HiFiPhaseKernel? _nativePhase;
    private HiFiAfeFilter _leftAfe = null!;
    private HiFiAfeFilter _rightAfe = null!;
    private HiFiQuadratureDiscriminator? _leftQuadrature;
    private HiFiQuadratureDiscriminator? _rightQuadrature;
    private HiFiHilbertDiscriminator? _leftHilbert;
    private HiFiHilbertDiscriminator? _rightHilbert;

    internal HiFiRfBlockDecoder(
        HiFiDecodeOptions options,
        HiFiDecodePlan plan,
        HiFiBlockResamplers resamplers,
        Action<float[]>? gnuRadioSink)
    {
        _plan = plan;
        _resamplers = resamplers;
        _gnuRadioSink = gnuRadioSink;
        _useQuadrature = options.DemodType == HiFiConstants.DemodQuadrature;
        _useIpp = options.DspBackend == DspBackend.IppFast;
        if (HiFiNativePhase.IsNative(options.DspBackend))
        {
            if (!_useQuadrature)
            {
                throw new NotSupportedException("A native HiFi phase kernel requires quadrature demodulation.");
            }

            _nativePhase = HiFiNativePhase.Require(options.DspBackend, HiFiNativePhase.Probe(options.DspBackend));
        }
        _decodeLeft = options.AudioMode != HiFiConstants.AudioModeMonoRight;
        _decodeRight = options.AudioMode != HiFiConstants.AudioModeMonoLeft;
        _maximumOscillatorLength = plan.InitialBlockSizes.IfSamples;
        CanDecodeStereoPairs = Sse2.IsSupported && _decodeLeft && _decodeRight
            && !options.AutoFineTune && !options.Preview && gnuRadioSink is null
            && plan.IfRateHz == plan.InputRateHz
            && _maximumOscillatorLength <= SosFilter.MaximumStereoPairSamples;
        LeftCarrierHz = _plan.Afe.LeftCarrierHz;
        RightCarrierHz = _plan.Afe.RightCarrierHz;
        ConfigureSignalPath();
    }

    internal double LeftCarrierHz { get; private set; }
    internal double RightCarrierHz { get; private set; }

    internal bool CanDecodeStereoPairs { get; }

    internal ((float[] Left, float[] Right) First, (float[] Left, float[] Right) Second)? TryFilterStereoPair(
        ReadOnlySpan<float> first, ReadOnlySpan<float> second)
        => _leftAfe.TryApplyStereoPair(_rightAfe, first, second);

    internal HiFiDemodulatedBlock DecodeDemodulated(ReadOnlySpan<float> rfData)
    {
        if (rfData.IsEmpty)
        {
            throw new ArgumentException("HiFi RF block must not be empty.", nameof(rfData));
        }

        ReadOnlySpan<float> ifData = _plan.InputRateHz == _plan.IfRateHz
            ? rfData
            : _resamplers.ResampleInputToIf(rfData);
        float[]? filteredLeft = null;
        float[]? filteredRight = null;

        if (_decodeLeft && _decodeRight && _leftAfe.TryApplyStereo(_rightAfe, ifData) is { } stereo)
        {
            (filteredLeft, filteredRight) = stereo;
        }
        else
        {
            if (_decodeLeft)
            {
                filteredLeft = _leftAfe.Apply(ifData);
            }

            if (_decodeRight)
            {
                filteredRight = _rightAfe.Apply(ifData);
            }
        }

        if (_gnuRadioSink is not null)
        {
            _gnuRadioSink(SumFilteredChannels(filteredLeft, filteredRight));
        }

        return DemodulateFiltered(filteredLeft, filteredRight);
    }

    internal HiFiDemodulatedBlock DemodulateFiltered(float[]? filteredLeft, float[]? filteredRight)
    {
        float[]? left = null;
        float[]? right = null;
        float leftDc = 0.0f;
        float rightDc = 0.0f;

        if (filteredLeft is not null)
        {
            left = DemodulateToAudio(filteredLeft, rightChannel: false);
            leftDc = HiFiAudioProcessing.CancelDcAndTrim(left, _plan.PreTrimSamples);
        }

        if (filteredRight is not null)
        {
            right = DemodulateToAudio(filteredRight, rightChannel: true);
            rightDc = HiFiAudioProcessing.CancelDcAndTrim(right, _plan.PreTrimSamples);
        }

        return new HiFiDemodulatedBlock(left, right, leftDc, rightDc);
    }

    private static float[] SumFilteredChannels(float[]? left, float[]? right)
    {
        ReadOnlySpan<float> sourceLeft = left ?? [];
        ReadOnlySpan<float> sourceRight = right ?? [];
        int length = Math.Max(sourceLeft.Length, sourceRight.Length);
        var output = new float[length];
        for (int i = 0; i < length; i++)
        {
            float leftSample = i < sourceLeft.Length ? sourceLeft[i] : 0.0f;
            float rightSample = i < sourceRight.Length ? sourceRight[i] : 0.0f;
            output[i] = leftSample + rightSample;
        }

        return output;
    }

    private float[] DemodulateToAudio(Span<float> filtered, bool rightChannel)
    {
        HiFiQuadratureDiscriminator? quadrature = rightChannel ? _rightQuadrature : _leftQuadrature;
        float[] buffer = quadrature is null
            ? new float[filtered.Length]
            : ArrayPool<float>.Shared.Rent(filtered.Length);
        try
        {
            Span<float> demodulated = buffer.AsSpan(0, filtered.Length);
            if (quadrature is not null)
            {
                // Quadrature demodulation writes one result per adjacent input pair.
                demodulated[^1] = 0.0f;
                quadrature.Demodulate(filtered, demodulated, _useIpp);
            }
            else
            {
                (rightChannel ? _rightHilbert! : _leftHilbert!).Demodulate(filtered, demodulated);
            }

            return rightChannel
                ? _resamplers.ResampleRightIfToAudio(demodulated)
                : _resamplers.ResampleLeftIfToAudio(demodulated);
        }
        finally
        {
            if (quadrature is not null)
            {
                ArrayPool<float>.Shared.Return(buffer);
            }
        }
    }

    internal void AutoFineTune(float leftDc, float rightDc)
    {
        if (_decodeLeft)
        {
            double updated = Math.Round(
                _plan.Afe.LeftCarrierHz + (leftDc * _plan.Afe.LeftCarrierDeviationHz),
                MidpointRounding.ToEven);
            LeftCarrierHz = Math.Clamp(
                updated,
                _plan.Afe.LeftCarrierHz - 10_000.0,
                _plan.Afe.LeftCarrierHz + 10_000.0);
        }

        if (_decodeRight)
        {
            double updated = Math.Round(
                _plan.Afe.RightCarrierHz + (rightDc * _plan.Afe.RightCarrierDeviationHz),
                MidpointRounding.ToEven);
            RightCarrierHz = Math.Clamp(
                updated,
                _plan.Afe.RightCarrierHz - 10_000.0,
                _plan.Afe.RightCarrierHz + 10_000.0);
        }

        ConfigureSignalPath();
    }

    private void ConfigureSignalPath()
    {
        _leftAfe = new HiFiAfeFilter(
            _plan.IfRateHz,
            LeftCarrierHz,
            _plan.Afe.LeftNotchWidthHz);
        _rightAfe = new HiFiAfeFilter(
            _plan.IfRateHz,
            RightCarrierHz,
            _plan.Afe.RightNotchWidthHz);

        if (_useQuadrature)
        {
            _leftQuadrature = new HiFiQuadratureDiscriminator(
                _plan.IfRateHz,
                LeftCarrierHz,
                _plan.Afe.LeftCarrierDeviationHz,
                _maximumOscillatorLength,
                _nativePhase);
            _rightQuadrature = new HiFiQuadratureDiscriminator(
                _plan.IfRateHz,
                RightCarrierHz,
                _plan.Afe.RightCarrierDeviationHz,
                _maximumOscillatorLength,
                _nativePhase);
            _leftHilbert = null;
            _rightHilbert = null;
        }
        else
        {
            _leftHilbert = new HiFiHilbertDiscriminator(
                _plan.IfRateHz,
                LeftCarrierHz,
                _plan.Afe.LeftCarrierDeviationHz);
            _rightHilbert = new HiFiHilbertDiscriminator(
                _plan.IfRateHz,
                RightCarrierHz,
                _plan.Afe.RightCarrierDeviationHz);
            _leftQuadrature = null;
            _rightQuadrature = null;
        }
    }
}
