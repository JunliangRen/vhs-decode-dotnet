using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

public sealed record HSyncRefineOptions(bool Enabled, bool UseRightHSync)
{
    public static HSyncRefineOptions Default { get; } = new(true, true);

    public static HSyncRefineOptions LeftOnly { get; } = new(true, false);

    public static HSyncRefineOptions Disabled { get; } = new(false, false);
}

internal sealed class TbcHSyncRefiner
{
    private readonly HSyncRefineOptions _options;
    private readonly bool _useLaserDisc;
    private readonly bool _useApproxFloat32Sync;
    private readonly LaserDiscHSyncRefiner _laserDisc;
    private readonly TbcHSyncEdgeRefiner _edges;

    internal TbcHSyncRefiner(
        SyncAnalyzer syncAnalyzer,
        string system,
        HSyncRefineOptions options,
        string? decodeType,
        UpstreamBehaviorProfile upstreamBehaviorProfile,
        bool useApproxFloat32Sync)
    {
        bool isPal = FormatCatalog.ParentSystem(system) == "PAL";
        _options = options;
        _useLaserDisc = string.Equals(decodeType, "ld", StringComparison.Ordinal);
        _useApproxFloat32Sync = useApproxFloat32Sync;
        _laserDisc = new LaserDiscHSyncRefiner(syncAnalyzer.SampleRateMHz, isPal);
        _edges = new TbcHSyncEdgeRefiner(syncAnalyzer, isPal, options, decodeType, upstreamBehaviorProfile);
    }

    internal bool Enabled => _options.Enabled;

    internal LineLocationResult Refine(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        VideoOutputConverter converter,
        double detectedSyncThreshold,
        bool parallelizeLaserDiscLines = false)
    {
        if (parallelizeLaserDiscLines || _useLaserDisc)
        {
            return _laserDisc.Refine(span, lineLocations, converter, parallelizeLaserDiscLines);
        }

        if (!Enabled)
        {
            return lineLocations;
        }

        if (_useApproxFloat32Sync)
        {
            float[] syncReference = span.VideoLowPassFloat32
                ?? throw new InvalidOperationException(
                    "The aggressive Approx sync contract did not provide a float32 low-pass field buffer.");
            if (syncReference.Length != span.SampleCount)
            {
                throw new InvalidOperationException(
                    "The aggressive Approx float32 HSync buffer length did not match the decoded field span.");
            }

            return _edges.Refine(syncReference, lineLocations, converter, detectedSyncThreshold);
        }

        if (span.VideoLowPass is not { Length: > 0 } doubleSyncReference
            || doubleSyncReference.Length != span.Video.Length)
        {
            return lineLocations;
        }

        return _edges.Refine(doubleSyncReference, lineLocations, converter, detectedSyncThreshold);
    }

    internal static bool IsVSyncLine(int line, bool isPal)
        => (line >= 3 && line <= 6) || (isPal && line >= 1 && line <= 2);
}
