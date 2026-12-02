using System.Globalization;
using VHSDecode.Core.Formats;

namespace VHSDecode.Preview;

internal sealed class FfmpegHlsWindowEncoder
{
    private readonly string _ffmpegPath;
    private readonly int _width;
    private readonly int _height;
    private readonly int _crf;
    private readonly bool _isPalColorSystem;
    private readonly PreviewTimeline _timeline;
    private readonly PreviewEncoderBackend _encoderBackend;
    private readonly string? _sampleAspectRatio;

    internal FfmpegHlsWindowEncoder(
        string ffmpegPath,
        int width,
        int height,
        int crf,
        string system,
        PreviewTimeline timeline,
        PreviewEncoderBackend encoderBackend,
        string? sampleAspectRatio = null)
    {
        _ffmpegPath = PreviewServerOptions.NormalizeExecutablePath(ffmpegPath);
        _width = width;
        _height = height;
        _crf = crf;
        _isPalColorSystem = FormatCatalog.NormalizeSystem(system).StartsWith(
            "PAL",
            StringComparison.Ordinal);
        _timeline = timeline;
        _encoderBackend = encoderBackend;
        _sampleAspectRatio = sampleAspectRatio;
    }

    internal PreviewSegmentWindow Encode(
        int windowIndex,
        Action<Stream> writeFrames,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writeFrames);
        const FfmpegHlsWindowMode mode = FfmpegHlsWindowMode.Encode;
        using var files = new FfmpegHlsWindowFiles(mode);
        int frameCount = _timeline.FrameCountInWindow(windowIndex);
        int keyFrameInterval = _timeline.FramesPerSegment;
        string frameRate = _timeline.FramesPerSecond.ToString("R", CultureInfo.InvariantCulture);
        string segmentDuration = (keyFrameInterval / _timeline.FramesPerSecond)
            .ToString("R", CultureInfo.InvariantCulture);
        string[] arguments = BuildArguments(
            files.PlaylistPath, files.InitPath, files.SegmentPattern,
            frameCount, keyFrameInterval, frameRate, segmentDuration);
        FfmpegHlsWindowProcess.Write(
            _ffmpegPath, files.DirectoryPath, arguments, writeFrames, cancellationToken, mode);
        return files.Read(_timeline, windowIndex);
    }

    internal string[] BuildArguments(
        string playlistPath,
        string initPath,
        string segmentPattern,
        int frameCount,
        int keyFrameInterval,
        string frameRate,
        string segmentDuration)
    {
        string colorStandard = _isPalColorSystem ? "bt470bg" : "smpte170m";
        int colorCode = _isPalColorSystem ? 5 : 6;
        string x264Parameters = $"colorprim={colorStandard}"
            + ":transfer=bt709"
            + $":colormatrix={colorStandard}"
            + ":fullrange=off";
        int outputFrameCount = checked(frameCount * 2);
        int outputKeyFrameInterval = checked(keyFrameInterval * 2);
        var arguments = new List<string>();
        if (_encoderBackend == PreviewEncoderBackend.Qsv)
        {
            arguments.AddRange(
            [
                "-init_hw_device", "qsv=preview_qsv",
                "-filter_hw_device", "preview_qsv"
            ]);
        }

        arguments.AddRange(
        [
            "-hide_banner",
            "-loglevel", "warning",
            "-f", "rawvideo",
            "-pixel_format", "yuv420p",
            "-video_size", $"{_width}x{_height}",
            "-framerate", frameRate,
            "-i", "pipe:0",
            "-an"
        ]);
        arguments.AddRange(BuildBackendArguments(x264Parameters));
        arguments.AddRange(
        [
            "-profile:v", "main",
            "-level:v", _sampleAspectRatio is null ? "3.1" : "4.0",
            "-g", outputKeyFrameInterval.ToString(CultureInfo.InvariantCulture),
            "-keyint_min", outputKeyFrameInterval.ToString(CultureInfo.InvariantCulture),
            "-color_primaries", colorStandard,
            "-color_trc", "bt709",
            "-colorspace", colorStandard,
            "-color_range", "tv",
            "-bsf:v", $"h264_metadata=video_full_range_flag=0:colour_primaries={colorCode}:transfer_characteristics=1:matrix_coefficients={colorCode}",
            "-frames:v", outputFrameCount.ToString(CultureInfo.InvariantCulture),
            .. FfmpegHlsWindowFiles.BuildOutputArguments(playlistPath, initPath, segmentPattern, segmentDuration)
        ]);
        return [.. arguments];
    }

    private string WithSampleAspectRatio(string filters)
        => _sampleAspectRatio is null ? filters : $"setsar=sar={_sampleAspectRatio}:max=4096,{filters}";

    private string[] BuildBackendArguments(string x264Parameters)
        => _encoderBackend switch
        {
            PreviewEncoderBackend.Nvenc =>
            [
                "-vf", WithSampleAspectRatio("setfield=tff,format=nv12,hwupload_cuda,yadif_cuda=mode=send_field:parity=tff:deint=all"),
                "-c:v", "h264_nvenc",
                "-preset", "p1",
                "-tune", "ull",
                "-rc", "constqp",
                "-qp", _crf.ToString(CultureInfo.InvariantCulture),
                "-bf", "0",
                "-pix_fmt", "cuda"
            ],
            PreviewEncoderBackend.Qsv =>
            [
                "-vf", WithSampleAspectRatio("setfield=tff,tpad=stop_mode=clone:stop=1,format=nv12,hwupload=extra_hw_frames=64,vpp_qsv=deinterlace=advanced:rate=field"),
                "-c:v", "h264_qsv",
                "-preset", "veryfast",
                "-global_quality", Math.Max(1, _crf).ToString(CultureInfo.InvariantCulture),
                "-look_ahead", "0",
                "-async_depth", "1",
                "-forced_idr", "1",
                "-bf", "0",
                "-pix_fmt", "qsv"
            ],
            PreviewEncoderBackend.Amf =>
            [
                "-vf", WithSampleAspectRatio("setfield=tff,yadif=mode=send_field:parity=tff:deint=all"),
                "-c:v", "h264_amf",
                "-usage", "ultralowlatency",
                "-quality", "speed",
                "-rc", "cqp",
                "-qp_i", _crf.ToString(CultureInfo.InvariantCulture),
                "-qp_p", _crf.ToString(CultureInfo.InvariantCulture),
                "-qp_b", _crf.ToString(CultureInfo.InvariantCulture),
                "-bf", "0",
                "-pix_fmt", "yuv420p"
            ],
            PreviewEncoderBackend.Libx264 =>
            [
                "-vf", WithSampleAspectRatio("setfield=tff,yadif=mode=send_field:parity=tff:deint=all"),
                "-c:v", "libx264",
                "-preset", "ultrafast",
                "-tune", "zerolatency",
                "-crf", _crf.ToString(CultureInfo.InvariantCulture),
                "-threads", "2",
                "-x264-params", x264Parameters,
                "-sc_threshold", "0",
                "-pix_fmt", "yuv420p"
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(_encoderBackend))
        };
}
