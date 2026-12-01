namespace VHSDecode.Core.Decode;

internal readonly record struct LaserDiscLineTiming(double SampleRateMHz, double NominalLineLength)
{
    internal double UsecToSamples(double microseconds) => microseconds * SampleRateMHz;

    internal static int FieldLineOffset(bool isPal, bool? isFirstField)
        => isPal ? (isFirstField == false ? 3 : 2) : 0;

    internal double SamplesPerMicrosecond(
        IReadOnlyList<double> lineLocations,
        int line,
        int? fieldLineBoundary = null)
    {
        double lineLength;
        int previousLineBoundary = Math.Min(
            fieldLineBoundary ?? lineLocations.Count - 1,
            lineLocations.Count - 1);
        if (line >= previousLineBoundary)
        {
            lineLength = lineLocations[line] - lineLocations[line - 1];
        }
        else if (line > 0)
        {
            lineLength = (lineLocations[line + 1] - lineLocations[line - 1]) / 2.0;
        }
        else
        {
            lineLength = lineLocations[line + 1] - lineLocations[line];
        }

        double nominalLineLength = Math.Round(NominalLineLength, MidpointRounding.ToEven);
        if (!double.IsFinite(lineLength) || lineLength <= 0.0 || nominalLineLength <= 0.0)
        {
            return SampleRateMHz;
        }

        return SampleRateMHz * lineLength / nominalLineLength;
    }
}
