using System.Globalization;

namespace VHSDecode.Preview;

internal sealed class FfmpegH264HlsWindowMuxer
{
    private readonly string _ffmpegPath;
    private readonly PreviewTimeline _timeline;

    internal FfmpegH264HlsWindowMuxer(
        string ffmpegPath,
        PreviewTimeline timeline)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        _ffmpegPath = PreviewServerOptions.NormalizeExecutablePath(ffmpegPath);
        _timeline = timeline ?? throw new ArgumentNullException(nameof(timeline));
    }

    internal PreviewSegmentWindow Mux(
        int windowIndex,
        Action<Stream> writeH264,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writeH264);
        const FfmpegHlsWindowMode mode = FfmpegHlsWindowMode.CopyMux;
        using var files = new FfmpegHlsWindowFiles(mode);
        string[] arguments = BuildArguments(files.PlaylistPath, files.InitPath, files.SegmentPattern, windowIndex);
        FfmpegHlsWindowProcess.Write(
            _ffmpegPath, files.DirectoryPath, arguments, writeH264, cancellationToken, mode);
        return files.Read(_timeline, windowIndex);
    }

    internal string[] BuildArguments(
        string playlistPath,
        string initPath,
        string segmentPattern,
        int windowIndex)
    {
        double outputFramesPerSecond = _timeline.FramesPerSecond * 2.0;
        string frameRate = outputFramesPerSecond.ToString(
            "R",
            CultureInfo.InvariantCulture);
        string segmentDuration = (_timeline.FramesPerSegment / _timeline.FramesPerSecond)
            .ToString("R", CultureInfo.InvariantCulture);
        int outputFrames = checked(_timeline.FrameCountInWindow(windowIndex) * 2);
        return
        [
            "-hide_banner",
            "-loglevel", "warning",
            "-fflags", "+genpts",
            "-r", frameRate,
            "-f", "h264",
            "-i", "pipe:0",
            "-an",
            "-c:v", "copy",
            "-frames:v", outputFrames.ToString(CultureInfo.InvariantCulture),
            .. FfmpegHlsWindowFiles.BuildOutputArguments(playlistPath, initPath, segmentPattern, segmentDuration)
        ];
    }
}
