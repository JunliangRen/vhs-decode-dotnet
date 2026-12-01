using System.Numerics;

namespace VHSDecode.Core.Dsp;

internal sealed class RfDemodulatedBlockOutputBuffers
{
    internal RfDemodulatedBlockOutputBuffers(
        int length,
        bool useCompactApproxFloat32Outputs = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        Length = length;
        Video = useCompactApproxFloat32Outputs ? [] : new double[length];
        Envelope = new double[length];
        VideoLowPass = useCompactApproxFloat32Outputs ? [] : new double[length];
        VideoFloat32 = useCompactApproxFloat32Outputs ? new float[length] : null;
        VideoLowPassFloat32 = useCompactApproxFloat32Outputs ? new float[length] : null;
    }

    internal int Length { get; }

    internal double[] Video { get; }

    internal double[] Envelope { get; }

    internal double[] VideoLowPass { get; }

    internal float[]? VideoFloat32 { get; }

    internal float[]? VideoLowPassFloat32 { get; }
}

public sealed record RfDemodulatedBlock(
    double[] Video,
    double[] DemodRaw,
    Complex[] Analytic,
    double[] Envelope,
    double[] VideoLowPass,
    double[] RfHighPass,
    short[]? Efm = null,
    LaserDiscAnalogAudioBlock? AnalogAudio = null,
    double[]? Chroma = null,
    double[]? VideoBurst = null,
    double[]? VideoPilot = null,
    bool VhsWeakRfSignal = false)
{
    internal float[]? VideoFloat32 { get; init; }

    internal float[]? ChromaFloat32 { get; init; }

    internal float[]? VideoLowPassFloat32 { get; init; }

    // Private owned LD cache channel. Public field consumers still get doubles.
    internal float[]? LdVideoBurstFloat32 { get; init; }
    internal float[]? LdRfHighPassFloat32 { get; init; }

    internal byte[]? LdRawDemodNyquistMask { get; init; }
}

public sealed record LaserDiscAnalogAudioBlock(
    double[] Left,
    double[] Right,
    int DecimationFactor,
    bool UsesFloat32Storage = true);

public sealed record RfVideoReferenceFilterSet(
    Complex[]? VideoBurst,
    int VideoBurstOffset,
    Complex[]? VideoPilot,
    bool ClipDemodForVideo = false);
