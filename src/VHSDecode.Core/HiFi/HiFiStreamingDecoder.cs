namespace VHSDecode.Core.HiFi;

internal interface IHiFiBlockDecoder : IDisposable
{
    HiFiDecodePlan Plan { get; }

    HiFiDecodedBlock Decode(ReadOnlySpan<float> rfData);
}

internal interface IHiFiStereoPairDecoder
{
    bool CanDecodeStereoPairs { get; }

    (HiFiDecodedBlock First, HiFiDecodedBlock Second)? TryDecodeStereoPair(
        ReadOnlySpan<float> first, ReadOnlySpan<float> second);
}

internal sealed record HiFiStreamingDecodeResult(
    long InputSamples,
    long AudioFrames,
    int BlockCount,
    float LeftPeak,
    float RightPeak);

internal sealed class HiFiStreamingDecoder
{
    private readonly Vhs8mmHiFiStreamingDecoder _vhs8mm;

    public HiFiStreamingDecoder()
        : this((options, gnuRadioSink) => new HiFiBlockDecoder(options, gnuRadioSink))
    {
    }

    internal HiFiStreamingDecoder(Func<HiFiDecodeOptions, IHiFiBlockDecoder> decoderFactory)
        : this((options, _) => decoderFactory(options))
    {
    }

    internal HiFiStreamingDecoder(
        Func<HiFiDecodeOptions, Action<float[]>?, IHiFiBlockDecoder> decoderFactory)
    {
        ArgumentNullException.ThrowIfNull(decoderFactory);
        _vhs8mm = new Vhs8mmHiFiStreamingDecoder(new HiFiBlockDecodeScheduler(decoderFactory));
    }

    public HiFiStreamingDecodeResult Decode(
        HiFiDecodeOptions options,
        IHiFiSampleReader input,
        HiFiOutputWriter output,
        TextWriter diagnostics,
        CancellationToken cancellationToken = default,
        IHiFiPreviewSink? previewSink = null,
        Func<TimeSpan>? elapsedProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(diagnostics);
        if (options.TapeFormat == "betamax")
        {
            return new BetaHiFiStreamingDecoder().Decode(
                options, input, output, diagnostics, cancellationToken, elapsedProvider);
        }

        return _vhs8mm.DecodeAsync(
                options, input, output, diagnostics, cancellationToken, previewSink, elapsedProvider)
            .GetAwaiter()
            .GetResult();
    }
}
