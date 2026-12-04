namespace VHSDecode.Core.HiFi;

public sealed record HiFiDemodulatedBlock(
    float[]? Left,
    float[]? Right,
    float LeftDc,
    float RightDc);

public sealed record HiFiDecodedBlock(
    float[] Left,
    float[] Right,
    float LeftDc,
    float RightDc);

public sealed class HiFiBlockDecoder : IHiFiBlockDecoder, IHiFiStereoPairDecoder
{
    private readonly HiFiDecodePlan _plan;
    private readonly HiFiBlockResamplers _resamplers;
    private readonly HiFiHeadSwitchProcessor? _headSwitchProcessor;
    private readonly HiFiRfBlockDecoder _rf;

    public HiFiBlockDecoder(HiFiDecodeOptions options)
        : this(options, null)
    {
    }

    internal HiFiBlockDecoder(
        HiFiDecodeOptions options,
        Action<float[]>? gnuRadioSink)
    {
        ArgumentNullException.ThrowIfNull(options);

        Options = options;
        _plan = HiFiDecodePlan.FromOptions(options);
        _resamplers = new HiFiBlockResamplers(_plan);
        _rf = new HiFiRfBlockDecoder(options, _plan, _resamplers, gnuRadioSink);
        _headSwitchProcessor = options.HeadSwitchingInterpolation
            ? new HiFiHeadSwitchProcessor(_plan.AudioRateHz, _plan.Afe.FieldRateHz)
            : null;
    }

    public HiFiDecodeOptions Options { get; }
    public HiFiDecodePlan Plan => _plan;
    public double LeftCarrierHz => _rf.LeftCarrierHz;
    public double RightCarrierHz => _rf.RightCarrierHz;

    public HiFiDecodedBlock Decode(ReadOnlySpan<float> rfData)
        => FinishBlock(DecodeDemodulated(rfData));

    bool IHiFiStereoPairDecoder.CanDecodeStereoPairs => _rf.CanDecodeStereoPairs;

    (HiFiDecodedBlock First, HiFiDecodedBlock Second)? IHiFiStereoPairDecoder.TryDecodeStereoPair(
        ReadOnlySpan<float> first, ReadOnlySpan<float> second)
    {
        if (_rf.TryFilterStereoPair(first, second) is not { } rf)
        {
            return null;
        }

        return (FinishBlock(_rf.DemodulateFiltered(rf.First.Left, rf.First.Right)),
            FinishBlock(_rf.DemodulateFiltered(rf.Second.Left, rf.Second.Right)));
    }

    internal HiFiDemodulatedBlock DecodeDemodulated(ReadOnlySpan<float> rfData)
        => _rf.DecodeDemodulated(rfData);

    private HiFiDecodedBlock FinishBlock(HiFiDemodulatedBlock demodulated)
    {
        float[]? left = demodulated.Left;
        float[]? right = demodulated.Right;

        HiFiDropoutCompensator.Compensate(
            left,
            right,
            Options.AudioMode,
            Options.DropoutCompensation);

        if (_headSwitchProcessor is not null)
        {
            if (left is not null)
            {
                left = _headSwitchProcessor.RemoveNoise(left);
            }

            if (right is not null)
            {
                right = _headSwitchProcessor.RemoveNoise(right);
            }
        }

        if (left is not null)
        {
            left = _resamplers.ResampleLeftAudioToFinal(left);
        }

        if (right is not null)
        {
            right = _resamplers.ResampleRightAudioToFinal(right);
        }

        if (Options.AutoFineTune)
        {
            _rf.AutoFineTune(demodulated.LeftDc, demodulated.RightDc);
        }

        (float[] mixedLeft, float[] mixedRight) = MixForMode(left, right, Options.AudioMode);
        if (Options.Gain != 1.0)
        {
            AdjustGain(mixedLeft, Options.Gain);
            AdjustGain(mixedRight, Options.Gain);
        }

        return new HiFiDecodedBlock(
            mixedLeft,
            mixedRight,
            demodulated.LeftDc,
            demodulated.RightDc);
    }

    public void Dispose()
    {
        _resamplers.Dispose();
        GC.SuppressFinalize(this);
    }

    private static (float[] Left, float[] Right) MixForMode(
        float[]? left,
        float[]? right,
        string audioMode)
        => audioMode switch
        {
            HiFiConstants.AudioModeStereoMidSide or HiFiConstants.AudioModeDualMonoMidSide
                => AddSubtractChannels(left, right),
            HiFiConstants.AudioModeMonoLeft => DuplicateChannel(left, nameof(left)),
            HiFiConstants.AudioModeMonoRight => DuplicateChannel(right, nameof(right)),
            HiFiConstants.AudioModeMonoSum => SumChannels(left, right),
            HiFiConstants.AudioModeStereo or HiFiConstants.AudioModeDualMono
                => RequireStereo(left, right),
            _ => throw new ArgumentException($"Unsupported HiFi audio mode: {audioMode}.", nameof(audioMode))
        };

    private static (float[] Left, float[] Right) AddSubtractChannels(
        float[]? left,
        float[]? right)
    {
        (float[] sourceLeft, float[] sourceRight) = RequireStereo(left, right);
        var mixedLeft = new float[sourceLeft.Length];
        var mixedRight = new float[sourceLeft.Length];
        for (int i = 0; i < mixedLeft.Length; i++)
        {
            float sum = sourceLeft[i] + sourceRight[i];
            float difference = sourceLeft[i] - sourceRight[i];
            mixedLeft[i] = sum * 0.5f;
            mixedRight[i] = difference * 0.5f;
        }

        return (mixedLeft, mixedRight);
    }

    private static (float[] Left, float[] Right) SumChannels(
        float[]? left,
        float[]? right)
    {
        (float[] sourceLeft, float[] sourceRight) = RequireStereo(left, right);
        var mixedLeft = new float[sourceLeft.Length];
        for (int i = 0; i < mixedLeft.Length; i++)
        {
            float sum = sourceLeft[i] + sourceRight[i];
            mixedLeft[i] = sum * 0.5f;
        }

        return (mixedLeft, mixedLeft.ToArray());
    }

    private static (float[] Left, float[] Right) DuplicateChannel(
        float[]? channel,
        string parameterName)
    {
        ArgumentNullException.ThrowIfNull(channel, parameterName);
        return (channel, channel);
    }

    private static (float[] Left, float[] Right) RequireStereo(
        float[]? left,
        float[]? right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (left.Length != right.Length)
        {
            throw new ArgumentException("HiFi channel lengths must match before stereo mixing.");
        }

        return (left, right);
    }

    private static void AdjustGain(Span<float> audio, double gain)
    {
        float gainFloat = (float)gain;
        for (int i = 0; i < audio.Length; i++)
        {
            audio[i] *= gainFloat;
        }
    }
}
