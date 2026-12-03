using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;

namespace VHSDecode.Core.Decode;

internal sealed class TbcFieldGeometry
{
    private const int LineLocationLookahead = 10;

    internal TbcFieldGeometry(string? decodeType, string system, int numPulses, int outputLineCount)
    {
        DecodeType = decodeType;
        System = system;
        NumPulses = numPulses;
        OutputLineCount = outputLineCount;
        string parentSystem = FormatCatalog.ParentSystem(system);
        IsNtsc = parentSystem == "NTSC";
        IsPal = parentSystem == "PAL";
        FieldLines = IsNtsc ? [outputLineCount, outputLineCount - 1] : [outputLineCount - 1, outputLineCount];
    }

    internal string? DecodeType { get; }
    internal string System { get; }
    internal int NumPulses { get; }
    internal int OutputLineCount { get; }
    internal bool IsNtsc { get; }
    internal bool IsPal { get; }
    internal IReadOnlyList<int> FieldLines { get; }

    internal int FieldLineCount(bool? isFirstField)
        => isFirstField.HasValue ? FieldLines[isFirstField.Value ? 0 : 1] : OutputLineCount;

    internal int ProcessedLineCount(bool isFirstField, bool decodeLaserDiscVbi)
    {
        if (!decodeLaserDiscVbi)
        {
            return NonLaserDiscProcessedLineCount(DecodeType, System, OutputLineCount);
        }

        int palLookahead = IsPal ? 3 : 0;
        return checked(
            OutputLineCount
            + LaserDiscLineTiming.FieldLineOffset(IsPal, isFirstField)
            + LineLocationLookahead
            + palLookahead);
    }

    internal static int NonLaserDiscProcessedLineCount(
        string? decodeType,
        string system,
        int outputLineCount)
    {
        int palCvbsLookahead = string.Equals(decodeType, "cvbs", StringComparison.Ordinal)
            && FormatCatalog.ParentSystem(system) == "PAL"
                ? 3
                : 0;
        return checked(outputLineCount + LineLocationLookahead + palCvbsLookahead);
    }
}
