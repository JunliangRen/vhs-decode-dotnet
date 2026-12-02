using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal sealed class TbcFieldDropoutDetector(
    TbcFieldSyncHistory fieldHistory,
    TbcFrameSpec frameSpec,
    TbcDropoutDetectionOptions options,
    bool isPal,
    double sampleRateHz,
    double sampleRateMHz,
    int rfHighPassOffset)
{
    internal TbcDropoutMap? Detect(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        SyncTiming timing,
        bool? isFirstField,
        VideoOutputConverter videoOutput)
    {
        if (!options.Enabled)
        {
            return null;
        }

        if (options.Mode == TbcDropoutDetectionMode.Disabled)
        {
            return null;
        }

        return options.Mode == TbcDropoutDetectionMode.LaserDiscDemod
            ? DetectLaserDiscDropouts(span, lineLocations, timing, isFirstField, videoOutput)
            : DetectTapeDropouts(span, lineLocations, isFirstField);
    }

    private TbcDropoutMap DetectTapeDropouts(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        bool? isFirstField)
    {
        double[]? envelope = span.Envelope;
        if (envelope is null || envelope.Length == 0)
        {
            return TbcDropoutMap.Empty;
        }

        int envelopeLength = envelope.Length;

        int lineOffset = LaserDiscLineTiming.FieldLineOffset(isPal, isFirstField);
        // Skipping the VBI moves only the start of the scan.
        int endLine = Math.Min(
            lineLocations.Locations.Length - 1,
            fieldHistory.FieldLineCount(isFirstField) + lineOffset + 2);
        int startLine = lineOffset + options.FirstDetectionLine;
        if (startLine < 0 || endLine <= startLine || startLine >= lineLocations.Locations.Length)
        {
            return TbcDropoutMap.Empty;
        }

        int startSample = Math.Clamp((int)Math.Floor(lineLocations.Locations[startLine]), 0, envelopeLength);
        int endSample = Math.Clamp((int)Math.Ceiling(lineLocations.Locations[endLine]), startSample, envelopeLength);
        if (endSample <= startSample)
        {
            return TbcDropoutMap.Empty;
        }

        RfBlockStreamDecoder.VhsPayloadMaterializer? deferredEnvelope =
            span.DeferredVhsPayload is { UsesSegmentedEnvelope: true } materializer
                ? materializer
                : null;
        float envelopeMean = deferredEnvelope?.MeanEnvelopeFloat32()
            ?? NumpyReduction.MeanFloat32(envelope);
        double threshold = options.AbsoluteThreshold
            ?? envelopeMean * (float)options.ThresholdFraction;
        IReadOnlyList<RfDropoutRange> ranges = deferredEnvelope is not null
            ? deferredEnvelope.FindEnvelopeDropouts(
                startSample,
                endSample,
                threshold,
                options.Hysteresis)
            : RfDropoutDetector.FindDropouts(
                envelope,
                startSample,
                endSample,
                threshold,
                options.Hysteresis);
        return TbcDropoutMapper.MapTapeRfToTbc(
            ranges,
            lineLocations.Locations,
            frameSpec.OutputLineLength,
            startLine,
            endLine,
            lineOffset);
    }

    private TbcDropoutMap DetectLaserDiscDropouts(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        SyncTiming timing,
        bool? isFirstField,
        VideoOutputConverter videoOutput)
    {
        int lineOffset = LaserDiscLineTiming.FieldLineOffset(isPal, isFirstField);
        int startLine = lineOffset + 1;
        int endLine = Math.Min(
            lineLocations.Locations.Length - 1,
            lineOffset + fieldHistory.FieldLineCount(isFirstField) + 1);
        if (startLine < 0 || endLine <= startLine || startLine >= lineLocations.Locations.Length)
        {
            return TbcDropoutMap.Empty;
        }

        (int startSample, int endSample) = GetLaserDiscDropoutSampleRange(
            lineLocations.Locations,
            startLine,
            endLine,
            span.Video.Length);
        if (endSample <= startSample)
        {
            return TbcDropoutMap.Empty;
        }

        IReadOnlyList<RfDropoutRange> ranges = DetectDemodDropoutRanges(
            span,
            lineLocations,
            timing,
            isFirstField,
            startSample,
            endSample,
            videoOutput);
        return TbcDropoutMapper.MapLaserDiscRfToTbc(
            ranges,
            lineLocations.Locations,
            frameSpec.OutputLineLength,
            lineOffset,
            fieldHistory.FieldLineCount(isFirstField));
    }

    internal static (int Start, int End) GetLaserDiscDropoutSampleRange(
        IReadOnlyList<double> lineLocations,
        int startLine,
        int endLine,
        int sampleCount)
    {
        int start = Math.Clamp((int)lineLocations[startLine], 0, sampleCount);
        int end = Math.Clamp((int)lineLocations[endLine], start, sampleCount);
        return (start, end);
    }

    private IReadOnlyList<RfDropoutRange> DetectDemodDropoutRanges(
        RfDecodedSpan span,
        LineLocationResult lineLocations,
        SyncTiming timing,
        bool? isFirstField,
        int startSample,
        int endSample,
        VideoOutputConverter videoOutput)
    {
        float validMin = (float)videoOutput.IreToHz(isPal ? -70.0 : -50.0);
        float validMax = (float)videoOutput.IreToHz(isPal ? 150.0 : 160.0);
        float syncMin = (float)videoOutput.IreToHz(videoOutput.VSyncIre - (isPal ? 60.0 : 35.0));
        float validMin05 = (float)videoOutput.IreToHz(-30.0);
        float validMax05 = (float)videoOutput.IreToHz(115.0);
        float syncMin05 = (float)videoOutput.IreToHz(videoOutput.VSyncIre - 10.0);
        bool[] syncArea = BuildSyncAreaMask(span.Video.Length, lineLocations, timing, isFirstField);
        // FillErrorMap writes every active entry, including false;
        // BuildErrorRanges reads only that completely overwritten interval.
        bool[] errorMap = GC.AllocateUninitializedArray<bool>(span.Video.Length);
        bool hasRawDemod = (span.LdRawDemodNyquistMask?.Length ?? span.DemodRaw.Length) == span.Video.Length;
        bool hasVideoLowPass = span.VideoLowPass?.Length == span.Video.Length;
        float[]? compactHighPass = span.LdRfHighPassFloat32;
        bool hasRfHighPass = (compactHighPass?.Length ?? span.RfHighPass?.Length) == span.Video.Length;
        double rawDemodMaximum = sampleRateHz / 2.0;
        float rfHighPassMaximum = hasRfHighPass
            ? (float)((compactHighPass is null
                ? NumbaReduction.StandardDeviationFloat32InputToFloat64(span.RfHighPass!)
                : NumbaReduction.StandardDeviationOwnedRfHighPassFloat32(compactHighPass)) * 3.0)
            : float.PositiveInfinity;

        LaserDiscDemodDropoutComparison.FillErrorMap(
            span,
            syncArea,
            errorMap,
            startSample,
            endSample,
            new LaserDiscDemodDropoutComparison.Thresholds(
                validMin, validMax, syncMin, validMin05, validMax05, syncMin05,
                rawDemodMaximum, rfHighPassMaximum),
            hasRawDemod,
            hasVideoLowPass,
            hasRfHighPass,
            rfHighPassOffset);

        return LaserDiscDropoutDetector.BuildErrorRanges(
            errorMap,
            startSample,
            endSample,
            sampleRateMHz);
    }

    private bool[] BuildSyncAreaMask(
        int length,
        LineLocationResult lineLocations,
        SyncTiming timing,
        bool? isFirstField)
    {
        bool[] syncArea = new bool[length];
        int endLine = lineLocations.Locations.Length - 1;
        int hsyncLength = (int)timing.HSync.Maximum;

        for (int line = 1; line < endLine; line++)
        {
            int lineStart = (int)lineLocations.Locations[line];
            int lineEnd = (int)lineLocations.Locations[line + 1];
            MarkRange(syncArea, lineStart, Math.Min(lineEnd, lineStart + hsyncLength));
        }

        if (isFirstField.HasValue)
        {
            MarkExpectedVSyncLines(syncArea, lineLocations.Locations, endLine, isFirstField.Value);
        }

        return syncArea;
    }

    private void MarkExpectedVSyncLines(bool[] syncArea, IReadOnlyList<double> lineLocations, int endLine, bool isFirstField)
    {
        int earlyEnd = isFirstField ? 10 : 9;
        for (int line = 1; line < earlyEnd && line < endLine; line++)
        {
            MarkLine(syncArea, lineLocations, line);
        }

        if (isPal)
        {
            int lateStart = isFirstField ? 311 : 310;
            for (int line = lateStart; line < 318 && line < endLine; line++)
            {
                MarkLine(syncArea, lineLocations, line);
            }
        }
    }

    private static void MarkLine(bool[] target, IReadOnlyList<double> lineLocations, int line)
    {
        MarkRange(
            target,
            (int)lineLocations[line],
            (int)lineLocations[line + 1]);
    }

    private static void MarkRange(bool[] target, int start, int end)
    {
        int actualStart = Math.Clamp(start, 0, target.Length);
        int actualEnd = Math.Clamp(end, actualStart, target.Length);
        for (int i = actualStart; i < actualEnd; i++)
        {
            target[i] = true;
        }
    }
}
