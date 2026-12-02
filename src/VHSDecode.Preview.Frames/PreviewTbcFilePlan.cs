using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Preview;

internal readonly record struct PreviewTbcFileTiming(
    double FramesPerSecond,
    double DecodeSampleRateHz,
    long TargetDecodeSample);

internal readonly record struct PreviewTbcFilePlan(
    FileDecodeRequest Window,
    double TargetSeconds,
    int DecodeFrameCount)
{
    internal int MaximumFields => checked(DecodeFrameCount * 2);

    internal static PreviewTbcFilePlan Create(PreviewFileOptions options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Path);
        ArgumentOutOfRangeException.ThrowIfNegative(options.Start.Ticks);
        if (!double.IsFinite(options.InputSampleRateHz) || options.InputSampleRateHz <= 0)
            throw new ArgumentOutOfRangeException(nameof(options.InputSampleRateHz));

        if (options.Backend is not (DspBackend.Automatic or DspBackend.Exact or DspBackend.IppFast or DspBackend.VdspFast or DspBackend.ArmPlFast))
            throw new ArgumentOutOfRangeException(nameof(options.Backend));
        DecodeCommandSpec spec = options.SourceFormat switch
        {
            PreviewSourceFormat.Vhs => CliSpecs.Vhs,
            PreviewSourceFormat.LaserDisc => CliSpecs.LaserDisc,
            _ => throw new ArgumentOutOfRangeException(nameof(options.SourceFormat))
        };
        bool pal = options.Standard switch
        {
            PreviewVideoStandard.Ntsc => false,
            PreviewVideoStandard.Pal => true,
            _ => throw new ArgumentOutOfRangeException(nameof(options.Standard))
        };

        cancellationToken.ThrowIfCancellationRequested();
        FileDecodeRequest request = FileDecodeRequest.ForPreviewFile(spec, Path.GetFullPath(options.Path),
            pal, options.InputSampleRateHz, options.Backend, options.DecodeThreads);
        PreviewDecodeSourcePlan source = PreviewDecodeCommandFactory.PlanSource(request);
        double targetSeconds = options.Start.TotalSeconds;
        double decodeStartSeconds = Math.Max(0, targetSeconds - PreviewFileDecoder.PrerollSeconds);
        int prerollFrames = checked((int)Math.Ceiling((targetSeconds - decodeStartSeconds) * 30));
        int frames = checked(options.FrameCount + prerollFrames + 8);
        FileDecodeRequest window = source.Template.ForWindow(decodeStartSeconds,
            options.InputSampleRateHz, frames);
        return new PreviewTbcFilePlan(window, targetSeconds, frames);
    }

    internal PreviewTbcFileTiming ResolveTiming(DecodeSession session)
    {
        double fps = session.Parameters.SysParams.GetProperty("FPS").GetDouble();
        double rate = session.DecodeSampleRateHz;
        long target = checked((long)Math.Round(TargetSeconds * rate, MidpointRounding.AwayFromZero));
        return new PreviewTbcFileTiming(fps, rate, target);
    }
}
