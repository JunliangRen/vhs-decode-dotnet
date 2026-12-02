using VHSDecode.Core.Decode;
using VHSDecode.Core.Formats;

namespace VHSDecode.Preview;

internal sealed class PreviewFieldGeometry
{
    internal int Width { get; }
    internal int HalfHeight { get; }
    internal int ChromaWidth { get; }
    internal int ChromaHeight { get; }
    internal int SourceLineLength { get; }
    internal int SourceFirstLine { get; }
    internal int ActiveStart { get; }
    internal int ActiveEnd { get; }
    internal int[] SourceLines { get; }
    internal int[] SourceColumns { get; }
    internal int[] ChromaStarts { get; }
    internal int[] ChromaEnds { get; }
    internal int ChromaPrefixStart { get; }
    internal int ChromaPrefixEnd { get; }
    internal int BurstStart { get; }
    internal int BurstEnd { get; }
    internal bool FullRaster { get; }
    internal bool PalChroma { get; }
    internal bool NtscChroma { get; }

    internal PreviewFieldGeometry(
        DecodeSession session,
        int width,
        int height,
        bool fullRaster = false,
        bool nativeChroma = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (width <= 0 || height <= 0 || (!nativeChroma && ((width & 1) != 0 || (height & 3) != 0)))
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                "Preview dimensions must be positive, even-width, and divisible by four in height.");
        }

        Width = width;
        HalfHeight = height / 2;
        ChromaWidth = nativeChroma ? width : width / 2;
        ChromaHeight = height / 4;
        SourceLineLength = session.TbcFrameSpec.OutputLineLength;
        string normalizedSystem = FormatCatalog.NormalizeSystem(session.System);
        string parentSystem = FormatCatalog.ParentSystem(session.System);
        bool ntscGeometry = normalizedSystem.StartsWith("NTSC", StringComparison.Ordinal)
            || parentSystem == "NTSC";
        SourceFirstLine = fullRaster ? 0 : ntscGeometry ? 20 : 22;
        SourceLines = fullRaster
            ? Enumerable.Range(0, HalfHeight).ToArray()
            : BuildSourceLines(HalfHeight, SourceFirstLine, session.TbcFrameSpec.OutputLineCount);
        int activeStart = Math.Clamp(
            session.TbcFrameSpec.ActiveVideoStart ?? 0,
            0,
            SourceLineLength - 1);
        int activeEnd = Math.Clamp(
            session.TbcFrameSpec.ActiveVideoEnd ?? SourceLineLength,
            activeStart + 1,
            SourceLineLength);
        ActiveStart = activeStart;
        ActiveEnd = activeEnd;
        SourceColumns = fullRaster
            ? Enumerable.Range(0, width).ToArray()
            : BuildSourceColumns(width, activeStart, activeEnd);
        (ChromaStarts, ChromaEnds) = nativeChroma
            ? BuildNativeChromaRanges(width, SourceLineLength)
            : BuildChromaRanges(ChromaWidth, fullRaster ? 2 : activeStart,
                fullRaster ? SourceLineLength : activeEnd);
        ChromaPrefixStart = ChromaStarts[0];
        ChromaPrefixEnd = ChromaEnds[^1];
        BurstStart = Math.Clamp(
            session.TbcFrameSpec.ColourBurstStart ?? 0,
            2,
            SourceLineLength);
        BurstEnd = Math.Clamp(
            session.TbcFrameSpec.ColourBurstEnd ?? 0,
            BurstStart,
            SourceLineLength);
        FullRaster = fullRaster;
        PalChroma = normalizedSystem.StartsWith("PAL", StringComparison.Ordinal);
        NtscChroma = !PalChroma && ntscGeometry;
    }

    private static (int[] Starts, int[] Ends) BuildNativeChromaRanges(int width, int sourceWidth)
    {
        var starts = new int[width];
        var ends = new int[width];
        for (int x = 0; x < width; x++)
        {
            starts[x] = Math.Max(2, x - 4);
            ends[x] = Math.Min(sourceWidth, x + 6);
        }

        return (starts, ends);
    }

    private static int[] BuildSourceLines(int height, int firstLine, int lineCount)
    {
        var output = new int[height];
        for (int y = 0; y < height; y++)
        {
            output[y] = Math.Clamp(firstLine + y, 0, lineCount - 1);
        }

        return output;
    }

    private static int[] BuildSourceColumns(int width, int start, int end)
    {
        int sourceWidth = end - start;
        var output = new int[width];
        for (int x = 0; x < width; x++)
        {
            output[x] = start + Math.Min(
                sourceWidth - 1,
                checked((int)(((long)x * sourceWidth) / width)));
        }

        return output;
    }

    private static (int[] Starts, int[] Ends) BuildChromaRanges(
        int width,
        int activeStart,
        int activeEnd)
    {
        int sourceWidth = activeEnd - activeStart;
        var starts = new int[width];
        var ends = new int[width];
        for (int x = 0; x < width; x++)
        {
            int center = activeStart + checked((int)(((long)((x * 2) + 1) * sourceWidth) / (width * 2L)));
            starts[x] = Math.Max(activeStart, center - 4);
            ends[x] = Math.Min(activeEnd, center + 6);
        }

        return (starts, ends);
    }
}
