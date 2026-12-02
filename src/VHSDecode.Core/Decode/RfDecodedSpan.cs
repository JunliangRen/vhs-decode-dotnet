using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

public sealed record RfDecodedSpan(
    long StartSample,
    double[] Input,
    double[] Video,
    double[] DemodRaw,
    double[]? Envelope = null,
    double[]? VideoLowPass = null,
    double[]? RfHighPass = null,
    short[]? Efm = null,
    LaserDiscAnalogAudioBlock? AnalogAudio = null,
    double[]? Chroma = null,
    double[]? VideoBurst = null,
    double[]? VideoPilot = null)
{
    internal float[]? LdRfHighPassFloat32 { get; init; }

    internal byte[]? LdRawDemodNyquistMask { get; init; }

    internal int? AvailableSampleCountOverride { get; init; }

    internal int SampleCount => AvailableSampleCountOverride
        ?? (VideoFloat32?.Length ?? Video.Length);

    internal RfBlockStreamDecoder.VhsPayloadMaterializer? DeferredVhsPayload { get; init; }

    internal float[]? VideoFloat32 { get; init; }

    internal float[]? VideoLowPassFloat32 { get; init; }

    internal float[] RequireFloat32Video()
    {
        float[] video = VideoFloat32
            ?? throw new InvalidOperationException(
                "The aggressive Approx field payload contract did not provide a float32 video field buffer.");
        if (video.Length != SampleCount)
        {
            throw new InvalidOperationException(
                "The aggressive Approx float32 video buffer length did not match the decoded field span.");
        }

        return video;
    }
}
