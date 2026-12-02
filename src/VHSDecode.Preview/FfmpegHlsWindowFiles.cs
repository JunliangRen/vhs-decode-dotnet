namespace VHSDecode.Preview;

internal enum FfmpegHlsWindowMode
{
    Encode,
    CopyMux
}

internal sealed class FfmpegHlsWindowFiles : IDisposable
{
    private const string DirectoryPrefix = "vhsdecode-preview-";
    private readonly FfmpegHlsWindowMode _mode;

    internal FfmpegHlsWindowFiles(FfmpegHlsWindowMode mode)
    {
        _mode = mode;
        DirectoryPath = Path.Combine(Path.GetTempPath(), DirectoryPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
        PlaylistPath = Path.Combine(DirectoryPath, "index.m3u8");
        InitPath = Path.Combine(DirectoryPath, "init.mp4");
        SegmentPattern = Path.Combine(DirectoryPath, "segment-%03d.m4s");
    }

    internal string DirectoryPath { get; }

    internal string PlaylistPath { get; }

    internal string InitPath { get; }

    internal string SegmentPattern { get; }

    internal static string[] BuildOutputArguments(
        string playlistPath, string initPath, string segmentPattern, string segmentDuration) =>
        [
            "-f", "hls",
            "-hls_time", segmentDuration,
            "-hls_list_size", "0",
            "-hls_playlist_type", "vod",
            "-hls_segment_type", "fmp4",
            "-hls_flags", "independent_segments",
            // FFmpeg versions disagree on whether this is relative to the
            // playlist or process directory. Both paths point to this window.
            "-hls_fmp4_init_filename", Path.GetFileName(initPath),
            "-hls_segment_filename", segmentPattern,
            playlistPath
        ];

    internal PreviewSegmentWindow Read(PreviewTimeline timeline, int windowIndex)
    {
        bool copyMux = _mode == FfmpegHlsWindowMode.CopyMux;
        if (!File.Exists(InitPath) || !File.Exists(PlaylistPath))
        {
            throw new InvalidOperationException(copyMux
                ? "FFmpeg copy-mux completed without the expected fMP4 HLS window."
                : "FFmpeg completed without producing the expected fMP4 HLS window.");
        }

        string[] segmentNames = File.ReadLines(PlaylistPath)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToArray();
        int expectedSegments = timeline.SegmentCountInWindow(windowIndex);
        if (segmentNames.Length != expectedSegments)
        {
            string tool = copyMux ? "FFmpeg copy-mux" : "FFmpeg";
            throw new InvalidOperationException(
                $"{tool} produced {segmentNames.Length} HLS segment(s); expected {expectedSegments}.");
        }

        int firstGlobal = timeline.FirstSegmentInWindow(windowIndex);
        double windowStart = timeline.WindowStartSeconds(windowIndex);
        var segments = new List<PreviewMediaSegment>(expectedSegments);
        for (int local = 0; local < expectedSegments; local++)
        {
            string segmentName = segmentNames[local];
            string segmentPath = Path.Combine(DirectoryPath, Path.GetFileName(segmentName));
            if (!File.Exists(segmentPath))
            {
                throw new InvalidOperationException(copyMux
                    ? $"FFmpeg copy-mux referenced missing segment '{segmentName}'."
                    : $"FFmpeg playlist referenced a missing segment '{segmentName}'.");
            }

            int global = firstGlobal + local;
            byte[] data = File.ReadAllBytes(segmentPath);
            Fmp4TimelineRebaser.RebaseInPlace(data, windowStart);
            segments.Add(new PreviewMediaSegment(global, local, timeline.SegmentDurationSeconds(global), data));
        }

        return new PreviewSegmentWindow(windowIndex, File.ReadAllBytes(InitPath), segments);
    }

    public void Dispose()
    {
        string fullPath = Path.GetFullPath(DirectoryPath);
        string tempRoot = Path.GetFullPath(Path.GetTempPath())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(fullPath).StartsWith(DirectoryPrefix, StringComparison.Ordinal))
        {
            string description = _mode == FfmpegHlsWindowMode.CopyMux ? "preview" : "preview temporary";
            throw new InvalidOperationException(
                $"Refusing to remove an unexpected {description} directory: {fullPath}");
        }

        if (Directory.Exists(fullPath))
        {
            Directory.Delete(fullPath, recursive: true);
        }
    }
}
