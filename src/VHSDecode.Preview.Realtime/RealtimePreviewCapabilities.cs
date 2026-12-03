namespace VHSDecode.Preview;

/// <summary>A supported input and output combination in the packaged Realtime decoder.</summary>
public readonly record struct RealtimePreviewCombination(PreviewSourceFormat SourceFormat,
    PreviewVideoStandard Standard, int InputSampleRateHz, BetamaxVideoProfile BetamaxProfile,
    PreviewAudioTrack AudioTrack)
{
    public bool SupportsCvbs50Ohms => SourceFormat == PreviewSourceFormat.Cvbs;
    public bool HasVideo => AudioTrack != PreviewAudioTrack.VhsHiFi;
}

internal readonly record struct RealtimePreviewRoute(RealtimePreviewCombination Combination, RealtimeNativeSource NativeSource);

/// <summary>Format capabilities of the shipping decoder. Queries do not load the native library.</summary>
public static class RealtimePreviewCapabilities
{
    private static readonly Dictionary<RealtimePreviewCombination, RealtimePreviewRoute> Routes;

    static RealtimePreviewCapabilities()
    {
        RealtimePreviewRoute[] routes = BuildRoutes().ToArray();
        Routes = routes.ToDictionary(route => route.Combination);
        SupportedCombinations = Array.AsReadOnly(routes.Select(route => route.Combination).ToArray());
    }

    public static IReadOnlyList<RealtimePreviewCombination> SupportedCombinations { get; }

    public static bool IsSupported(RealtimePreviewOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return TryResolveRoute(options, out _);
    }

    internal static bool TryResolveRoute(RealtimePreviewOptions options, out RealtimePreviewRoute route)
    {
        route = default;
        var combination = new RealtimePreviewCombination(options.SourceFormat, options.Standard,
            options.InputSampleRateHz, options.BetamaxProfile, options.AudioTrack);
        return options.DecodeThreads is >= 1 and <= 64 && Enum.IsDefined(options.Region)
            && (!options.Cvbs50Ohms || combination.SupportsCvbs50Ohms)
            && (!options.IncludeSignalScopes || combination.HasVideo)
            && Routes.TryGetValue(combination, out route);
    }

    private static IEnumerable<RealtimePreviewRoute> BuildRoutes()
    {
        const BetamaxVideoProfile normal = BetamaxVideoProfile.Standard;
        const PreviewAudioTrack silent = PreviewAudioTrack.None;
        foreach (int rate in new[] { 20_000_000, 40_000_000 })
            foreach (var (source, native) in new[] { (PreviewSourceFormat.SecamVhs, RealtimeNativeSource.SecamVhs),
                (PreviewSourceFormat.MesecamVhs, RealtimeNativeSource.MesecamVhs) })
            {
                yield return new(new(source, PreviewVideoStandard.Secam, rate, normal, silent), native);
                // Existing hosts used PAL to select the 625/50 timing of these explicit sources.
                yield return new(new(source, PreviewVideoStandard.Pal, rate, normal, silent), native);
            }

        foreach (var standard in new[] { PreviewVideoStandard.Ntsc, PreviewVideoStandard.Pal })
        {
            foreach (int rate in new[] { 8_000_000, 8_192_000, 10_000_000, 20_000_000, 40_000_000 })
                yield return new(new(PreviewSourceFormat.Vhs, standard, rate, normal, PreviewAudioTrack.VhsHiFi),
                    RealtimeNativeSource.Vhs);
            foreach (int rate in new[] { 20_000_000, 40_000_000 })
            {
                foreach (var (source, native) in new[] { (PreviewSourceFormat.Vhs, RealtimeNativeSource.Vhs),
                    (PreviewSourceFormat.SVhs, RealtimeNativeSource.SVhs), (PreviewSourceFormat.Cvbs, RealtimeNativeSource.Vhs),
                    (PreviewSourceFormat.Betamax, RealtimeNativeSource.Betamax) })
                    yield return new(new(source, standard, rate, normal, silent), native);
                if (standard == PreviewVideoStandard.Pal)
                {
                    foreach (var track in new[] { silent, PreviewAudioTrack.LaserDiscAnalog, PreviewAudioTrack.LaserDiscDigitalPcm })
                        yield return new(new(PreviewSourceFormat.LaserDisc, standard, rate, normal, track), RealtimeNativeSource.PalLaserDisc);
                    continue;
                }
                foreach (var (profile, native) in new[] { (normal, RealtimeNativeSource.BetamaxHiFi),
                    (BetamaxVideoProfile.HiFi, RealtimeNativeSource.BetamaxHiFi),
                    (BetamaxVideoProfile.SuperBeta, RealtimeNativeSource.SuperBeta),
                    (BetamaxVideoProfile.SuperBetaHiFi, RealtimeNativeSource.SuperBetaHiFi),
                    (BetamaxVideoProfile.EdBeta, RealtimeNativeSource.EdBeta) })
                {
                    if (profile != normal)
                        yield return new(new(PreviewSourceFormat.Betamax, standard, rate, profile, silent), native);
                    // Standard + audio retains the existing implicit HiFi profile selection.
                    if (profile != BetamaxVideoProfile.SuperBeta)
                        yield return new(new(PreviewSourceFormat.Betamax, standard, rate, profile, PreviewAudioTrack.BetamaxHiFi), native);
                }
                foreach (var track in new[] { silent, PreviewAudioTrack.LaserDiscAnalog, PreviewAudioTrack.LaserDiscDigitalPcm,
                    PreviewAudioTrack.LaserDiscDts, PreviewAudioTrack.LaserDiscAc3Rf })
                    yield return new(new(PreviewSourceFormat.LaserDisc, standard, rate, normal, track), RealtimeNativeSource.NtscLaserDisc);
            }
        }
    }
}
