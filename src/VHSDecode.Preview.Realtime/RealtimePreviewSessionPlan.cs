namespace VHSDecode.Preview;

// These values are the existing realtime_open_v9 wire format.
internal enum RealtimeNativeSource
{
    Vhs = 0,
    Betamax = 1,
    BetamaxHiFi = 2,
    NtscLaserDisc = 3,
    SVhs = 4,
    SuperBeta = 5,
    SuperBetaHiFi = 6,
    SecamVhs = 7,
    MesecamVhs = 8,
    EdBeta = 9,
    PalLaserDisc = 10
}

internal readonly record struct RealtimePreviewSessionPlan
{
    private const int HalfBandDelay = 15;

    private RealtimePreviewSessionPlan(RealtimePreviewOptions options, RealtimeNativeSource nativeSource)
    {
        Options = options;
        NativeSource = nativeSource;
    }

    internal RealtimePreviewOptions Options { get; }
    internal RealtimeNativeSource NativeSource { get; }
    internal bool IsCvbs => Options.SourceFormat == PreviewSourceFormat.Cvbs;
    internal bool HasAudio => Options.AudioTrack != PreviewAudioTrack.None;
    internal bool HasVideo => Options.AudioTrack != PreviewAudioTrack.VhsHiFi;
    internal double FieldsPerSecond => Options.Standard != PreviewVideoStandard.Ntsc ? 50 : 60_000.0 / 1001;
    internal int AudioSampleRateHz =>
        Options.AudioTrack is PreviewAudioTrack.LaserDiscDigitalPcm or PreviewAudioTrack.LaserDiscDts ? 44_100 : 48_000;
    internal TimeSpan AudioPresentationDelay => Options.AudioTrack == PreviewAudioTrack.LaserDiscAc3Rf
        ? Options.LaserDiscAc3PresentationDelay : TimeSpan.Zero;

    internal long FieldSourceSample(ulong start) => Options.InputSampleRateHz == 40_000_000
        ? Math.Max(0, checked((long)start * 2) - HalfBandDelay)
        : checked((long)start);

    // Map the last 20 MHz observation to the source clock, then restore its exclusive end.
    internal long AudioEndSourceSample(ulong end) => Options.InputSampleRateHz == 40_000_000
        ? Math.Max(0, checked(((long)end - 1) * 2 + 1) - HalfBandDelay)
        : checked((long)end);

    internal static RealtimePreviewSessionPlan Resolve(RealtimePreviewOptions options)
    {
        Validate(options);
        RealtimeNativeSource source = options.SourceFormat switch
        {
            PreviewSourceFormat.LaserDisc when options.Standard == PreviewVideoStandard.Pal => RealtimeNativeSource.PalLaserDisc,
            PreviewSourceFormat.LaserDisc => RealtimeNativeSource.NtscLaserDisc,
            PreviewSourceFormat.SVhs => RealtimeNativeSource.SVhs,
            PreviewSourceFormat.SecamVhs => RealtimeNativeSource.SecamVhs,
            PreviewSourceFormat.MesecamVhs => RealtimeNativeSource.MesecamVhs,
            PreviewSourceFormat.Betamax when options.BetamaxProfile == BetamaxVideoProfile.EdBeta => RealtimeNativeSource.EdBeta,
            PreviewSourceFormat.Betamax when options.BetamaxProfile == BetamaxVideoProfile.SuperBeta => RealtimeNativeSource.SuperBeta,
            PreviewSourceFormat.Betamax when options.BetamaxProfile == BetamaxVideoProfile.SuperBetaHiFi => RealtimeNativeSource.SuperBetaHiFi,
            PreviewSourceFormat.Betamax when options.BetamaxProfile == BetamaxVideoProfile.HiFi
                || options.AudioTrack == PreviewAudioTrack.BetamaxHiFi => RealtimeNativeSource.BetamaxHiFi,
            PreviewSourceFormat.Betamax => RealtimeNativeSource.Betamax,
            _ => RealtimeNativeSource.Vhs
        };
        return new(options, source);
    }

    internal static void Validate(RealtimePreviewOptions options)
    {
        if (!Enum.IsDefined(options.Standard) || !Enum.IsDefined(options.SourceFormat)
            || !Enum.IsDefined(options.Region) || !Enum.IsDefined(options.AudioTrack)
            || !Enum.IsDefined(options.BetamaxProfile))
            throw new ArgumentOutOfRangeException(nameof(options));
        if (options.DecodeThreads is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(options.DecodeThreads),
                "Realtime preview supports 1 to 64 decode threads.");
        if (options.Cvbs50Ohms && options.SourceFormat != PreviewSourceFormat.Cvbs)
            throw new NotSupportedException("The 50 ohm preset requires CVBS input.");
        if (!RealtimePreviewCapabilities.IsSupported(options))
            throw new NotSupportedException("Unsupported Realtime source, standard, sample rate, Betamax profile or audio track.");
    }
}
