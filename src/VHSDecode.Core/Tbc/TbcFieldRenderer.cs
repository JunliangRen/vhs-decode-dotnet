using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Tbc;

public sealed class TbcFieldRenderer
{
    private readonly TbcLineResampler _resampler;
    private readonly VideoOutputConverter _converter;
    private TbcCvbsFieldOutput _cvbsOutput;
    private readonly TbcFieldLevelConverter _fieldLevels;

    public TbcFieldRenderer(
        TbcFrameSpec frameSpec,
        VideoOutputConverter converter,
        double yCombLimitHz = 0.0,
        Ire0AdjustOptions? ire0Adjust = null,
        CvbsClampAgcOptions? cvbsClampAgc = null,
        bool exportRawTbc = false,
        TrackPhaseIre0OffsetOptions? trackPhaseIre0Offset = null,
        TbcLineInterpolationMethod interpolationMethod = TbcLineInterpolationMethod.Linear,
        double wowLevelAdjustSmoothing = 0.0,
        double? nominalInputLineLength = null,
        int workerThreads = 1,
        TbcSampleResamplingKernel sampleResamplingKernel =
            TbcSampleResamplingKernel.KaiserSinc16)
    {
        if (!Enum.IsDefined(sampleResamplingKernel))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleResamplingKernel));
        }

        FrameSpec = frameSpec;
        _converter = converter;
        _resampler = new TbcLineResampler(
            frameSpec.OutputLineLength,
            interpolationMethod,
            wowLevelAdjustSmoothing,
            nominalInputLineLength,
            workerThreads);
        YCombLimitHz = yCombLimitHz;
        Ire0Adjust = ire0Adjust;
        CvbsClampAgc = cvbsClampAgc;
        ExportRawTbc = exportRawTbc;
        TrackPhaseIre0Offset = trackPhaseIre0Offset;
        InterpolationMethod = interpolationMethod;
        WowLevelAdjustSmoothing = Math.Max(0.0, wowLevelAdjustSmoothing);
        SampleResamplingKernel = sampleResamplingKernel;
        _cvbsOutput = new TbcCvbsFieldOutput(frameSpec, converter);
        _fieldLevels = new TbcFieldLevelConverter(frameSpec, converter, ire0Adjust, trackPhaseIre0Offset, exportRawTbc);
    }

    public TbcFrameSpec FrameSpec { get; }

    public double YCombLimitHz { get; }

    public Ire0AdjustOptions? Ire0Adjust { get; }

    public CvbsClampAgcOptions? CvbsClampAgc { get; }

    public bool ExportRawTbc { get; }

    public TrackPhaseIre0OffsetOptions? TrackPhaseIre0Offset { get; }

    public TbcLineInterpolationMethod InterpolationMethod { get; }

    public double WowLevelAdjustSmoothing { get; }

    public TbcSampleResamplingKernel SampleResamplingKernel { get; }

    public (double SyncLevel, double BlankLevel)? LastCvbsSyncLevels => _cvbsOutput.LastCvbsSyncLevels;

    public CvbsAgcStatistics? CvbsAgcStatistics => _cvbsOutput.CvbsAgcStatistics;

    internal Action<string, string>? DiagnosticLogger { get; set; }
    internal bool UseCvbsReceiver { get; init; }
    internal bool CaptureCvbsBlanking { get; init; }

    public ushort[] RenderField(
        ReadOnlySpan<double> videoHz,
        IReadOnlyList<double> lineLocations,
        int firstLine = 0,
        int? lineCount = null,
        int fieldNumber = 0,
        VideoOutputConverter? converterOverride = null,
        int? trackPhaseOverride = null)
    {
        return RenderFieldPayload(
            videoHz,
            lineLocations,
            firstLine,
            lineCount,
            fieldNumber,
            converterOverride,
            trackPhaseOverride).Samples;
    }

    public double[] ResampleField(
        ReadOnlySpan<double> videoHz,
        IReadOnlyList<double> lineLocations,
        int firstLine = 0,
        int? lineCount = null)
    {
        int lines = lineCount ?? FrameSpec.OutputLineCount;
        if (lines != FrameSpec.OutputLineCount)
        {
            throw new ArgumentException("Rendered line count must match the configured TBC field height.", nameof(lineCount));
        }

        using TbcLineResampler.ResamplingPlan plan =
            _resampler.PrepareLineResampling(lineLocations, firstLine, lines);
        return _resampler.ResamplePrepared(videoHz, plan, SampleResamplingKernel);
    }

    internal TbcLineResampler.ResamplingPlan PrepareFieldResampling(
        IReadOnlyList<double> lineLocations,
        int firstLine = 0,
        int? lineCount = null)
    {
        int lines = lineCount ?? FrameSpec.OutputLineCount;
        if (lines != FrameSpec.OutputLineCount)
        {
            throw new ArgumentException("Rendered line count must match the configured TBC field height.", nameof(lineCount));
        }

        return _resampler.PrepareLineResampling(lineLocations, firstLine, lines);
    }

    internal double[] ResamplePreparedField(
        ReadOnlySpan<double> videoHz,
        TbcLineResampler.ResamplingPlan plan,
        double sourcePositionShift = 0.0)
        => sourcePositionShift == 0.0
            ? _resampler.ResamplePrepared(videoHz, plan, SampleResamplingKernel)
            : _resampler.ResamplePreparedShifted(
                videoHz,
                plan,
                sourcePositionShift,
                SampleResamplingKernel);

    internal void ResamplePreparedField(
        ReadOnlySpan<double> videoHz,
        TbcLineResampler.ResamplingPlan plan,
        double[] destination,
        double sourcePositionShift = 0.0)
    {
        if (sourcePositionShift == 0.0)
        {
            _resampler.ResamplePrepared(
                videoHz,
                plan,
                destination,
                SampleResamplingKernel);
        }
        else
        {
            _resampler.ResamplePreparedShifted(
                videoHz,
                plan,
                sourcePositionShift,
                destination,
                SampleResamplingKernel);
        }
    }

    internal double[] ResamplePreparedField(
        ReadOnlySpan<float> videoHz,
        TbcLineResampler.ResamplingPlan plan)
        => _resampler.ResamplePrepared(videoHz, plan, SampleResamplingKernel);

    internal void ResamplePreparedField(
        ReadOnlySpan<float> videoHz,
        TbcLineResampler.ResamplingPlan plan,
        double[] destination)
        => _resampler.ResamplePrepared(
            videoHz,
            plan,
            destination,
            SampleResamplingKernel);

    internal void ResampleFieldInto(
        ReadOnlySpan<double> videoHz,
        IReadOnlyList<double> lineLocations,
        int firstLine,
        double[] destination,
        double sourcePositionShift = 0.0)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (destination.Length != FrameSpec.FieldSampleCount)
        {
            throw new ArgumentException(
                "Destination length must match the configured TBC field size.",
                nameof(destination));
        }

        using TbcLineResampler.ResamplingPlan plan = PrepareFieldResampling(
            lineLocations,
            firstLine);
        if (sourcePositionShift == 0.0)
        {
            _resampler.ResamplePrepared(
                videoHz,
                plan,
                destination,
                SampleResamplingKernel);
        }
        else
        {
            _resampler.ResamplePreparedShifted(
                videoHz,
                plan,
                sourcePositionShift,
                destination,
                SampleResamplingKernel);
        }
    }

    internal void ResampleFieldLinePrefixesInto(
        ReadOnlySpan<double> videoHz,
        IReadOnlyList<double> lineLocations,
        int firstLine,
        int samplesPerLine,
        double[] destination,
        TbcSampleResamplingKernel sampleResamplingKernel =
            TbcSampleResamplingKernel.KaiserSinc16)
    {
        if (!Enum.IsDefined(sampleResamplingKernel))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleResamplingKernel));
        }

        ArgumentNullException.ThrowIfNull(destination);
        if (destination.Length != FrameSpec.FieldSampleCount)
        {
            throw new ArgumentException(
                "Destination length must match the configured TBC field size.",
                nameof(destination));
        }

        _resampler.ResampleLinePrefixes(
            videoHz,
            lineLocations,
            firstLine,
            FrameSpec.OutputLineCount,
            samplesPerLine,
            destination,
            sampleResamplingKernel);
    }

    public TbcRenderedField RenderFieldPayload(
        ReadOnlySpan<double> videoHz,
        IReadOnlyList<double> lineLocations,
        int firstLine = 0,
        int? lineCount = null,
        int fieldNumber = 0,
        VideoOutputConverter? converterOverride = null,
        int? trackPhaseOverride = null)
        => RenderFieldPayloadCore(
            videoHz,
            lineLocations,
            firstLine,
            lineCount,
            fieldNumber,
            converterOverride,
            converterProvider: null,
            trackPhaseOverride);

    internal TbcRenderedField RenderFieldPayloadWithConverterProvider(
        ReadOnlySpan<double> videoHz,
        IReadOnlyList<double> lineLocations,
        int firstLine,
        int? lineCount,
        int fieldNumber,
        VideoOutputConverter? converterFallback,
        Func<VideoOutputConverter?> converterProvider,
        int? trackPhaseOverride = null)
    {
        ArgumentNullException.ThrowIfNull(converterProvider);
        return RenderFieldPayloadCore(
            videoHz,
            lineLocations,
            firstLine,
            lineCount,
            fieldNumber,
            converterFallback,
            converterProvider,
            trackPhaseOverride);
    }

    private TbcRenderedField RenderFieldPayloadCore(
        ReadOnlySpan<double> videoHz,
        IReadOnlyList<double> lineLocations,
        int firstLine,
        int? lineCount,
        int fieldNumber,
        VideoOutputConverter? converterOverride,
        Func<VideoOutputConverter?>? converterProvider,
        int? trackPhaseOverride)
    {
        if (converterProvider is null && CanConvertPreparedFieldDirectly())
        {
            using TbcLineResampler.ResamplingPlan plan =
                PrepareFieldResampling(lineLocations, firstLine, lineCount);
            return RenderPreparedFieldPayload(
                videoHz,
                plan,
                fieldNumber,
                converterOverride,
                trackPhaseOverride);
        }

        double[] resampled = ResampleField(videoHz, lineLocations, firstLine, lineCount);
        return RenderResampledFieldPayload(
            resampled,
            fieldNumber,
            converterOverride,
            converterProvider,
            trackPhaseOverride);
    }

    internal TbcRenderedField RenderDirectLaserDiscFieldWithWorkerLimit(
        ReadOnlySpan<double> videoHz,
        IReadOnlyList<double> lineLocations,
        int firstLine,
        VideoOutputConverter? converterOverride,
        int maxWorkerThreads)
    {
        using TbcLineResampler.ResamplingPlan plan = PrepareFieldResampling(lineLocations, firstLine);
        VideoOutputConverter converter = converterOverride ?? _converter;
        return new TbcRenderedField(
            _resampler.ResamplePreparedToUInt16(
                videoHz, plan, converter, TbcSampleResamplingKernel.KaiserSinc16, maxWorkerThreads),
            OutputConverter: converter);
    }

    internal TbcRenderedField RenderPreparedFieldPayload(
        ReadOnlySpan<double> videoHz,
        TbcLineResampler.ResamplingPlan plan,
        int fieldNumber = 0,
        VideoOutputConverter? converterOverride = null,
        int? trackPhaseOverride = null,
        double[]? resamplingWorkspace = null,
        ushort[]? outputDestination = null)
        => RenderPreparedDoubleFieldPayloadCore(
            videoHz,
            plan,
            fieldNumber,
            converterOverride,
            trackPhaseOverride,
            resamplingWorkspace,
            outputDestination,
            diagnosticLogger: null);

    internal TbcRenderedField RenderPreparedFieldPayloadWithDiagnosticLogger(
        ReadOnlySpan<double> videoHz,
        TbcLineResampler.ResamplingPlan plan,
        int fieldNumber,
        VideoOutputConverter? converterOverride,
        int? trackPhaseOverride,
        double[]? resamplingWorkspace,
        ushort[]? outputDestination,
        Action<string, string> diagnosticLogger)
    {
        ArgumentNullException.ThrowIfNull(diagnosticLogger);
        return RenderPreparedDoubleFieldPayloadCore(
            videoHz,
            plan,
            fieldNumber,
            converterOverride,
            trackPhaseOverride,
            resamplingWorkspace,
            outputDestination,
            diagnosticLogger);
    }

    private TbcRenderedField RenderPreparedDoubleFieldPayloadCore(
        ReadOnlySpan<double> videoHz,
        TbcLineResampler.ResamplingPlan plan,
        int fieldNumber,
        VideoOutputConverter? converterOverride,
        int? trackPhaseOverride,
        double[]? resamplingWorkspace,
        ushort[]? outputDestination,
        Action<string, string>? diagnosticLogger)
    {
        if (CanConvertPreparedFieldDirectly())
        {
            VideoOutputConverter activeConverter = converterOverride ?? _converter;
            if (outputDestination is not null)
            {
                _resampler.ResamplePreparedToUInt16(
                    videoHz,
                    plan,
                    activeConverter,
                    outputDestination,
                    SampleResamplingKernel);
                return new TbcRenderedField(
                    outputDestination,
                    OutputConverter: activeConverter);
            }

            return new TbcRenderedField(
                _resampler.ResamplePreparedToUInt16(
                    videoHz,
                    plan,
                    activeConverter,
                    SampleResamplingKernel),
                OutputConverter: activeConverter);
        }

        double[] resampled;
        if (resamplingWorkspace is null)
        {
            resampled = ResamplePreparedField(videoHz, plan);
        }
        else
        {
            ResamplePreparedField(
                videoHz,
                plan,
                resamplingWorkspace);
            resampled = resamplingWorkspace;
        }

        return RenderResampledFieldPayload(
            resampled,
            fieldNumber,
            converterOverride,
            converterProvider: null,
            trackPhaseOverride,
            outputDestination,
            diagnosticLogger);
    }

    internal TbcRenderedField RenderPreparedFieldPayload(
        ReadOnlySpan<float> videoHz,
        TbcLineResampler.ResamplingPlan plan,
        int fieldNumber = 0,
        VideoOutputConverter? converterOverride = null,
        int? trackPhaseOverride = null,
        double[]? resamplingWorkspace = null,
        ushort[]? outputDestination = null)
        => RenderPreparedFloat32FieldPayloadCore(
            videoHz,
            plan,
            fieldNumber,
            converterOverride,
            trackPhaseOverride,
            resamplingWorkspace,
            outputDestination,
            diagnosticLogger: null);

    internal TbcRenderedField RenderPreparedFieldPayloadWithDiagnosticLogger(
        ReadOnlySpan<float> videoHz,
        TbcLineResampler.ResamplingPlan plan,
        int fieldNumber,
        VideoOutputConverter? converterOverride,
        int? trackPhaseOverride,
        double[]? resamplingWorkspace,
        ushort[]? outputDestination,
        Action<string, string> diagnosticLogger)
    {
        ArgumentNullException.ThrowIfNull(diagnosticLogger);
        return RenderPreparedFloat32FieldPayloadCore(
            videoHz,
            plan,
            fieldNumber,
            converterOverride,
            trackPhaseOverride,
            resamplingWorkspace,
            outputDestination,
            diagnosticLogger);
    }

    private TbcRenderedField RenderPreparedFloat32FieldPayloadCore(
        ReadOnlySpan<float> videoHz,
        TbcLineResampler.ResamplingPlan plan,
        int fieldNumber,
        VideoOutputConverter? converterOverride,
        int? trackPhaseOverride,
        double[]? resamplingWorkspace,
        ushort[]? outputDestination,
        Action<string, string>? diagnosticLogger)
    {
        if (CanConvertPreparedFieldDirectly())
        {
            VideoOutputConverter activeConverter = converterOverride ?? _converter;
            if (outputDestination is not null)
            {
                _resampler.ResamplePreparedToUInt16(
                    videoHz,
                    plan,
                    activeConverter,
                    outputDestination,
                    SampleResamplingKernel);
                return new TbcRenderedField(
                    outputDestination,
                    OutputConverter: activeConverter);
            }

            return new TbcRenderedField(
                _resampler.ResamplePreparedToUInt16(
                    videoHz,
                    plan,
                    activeConverter,
                    SampleResamplingKernel),
                OutputConverter: activeConverter);
        }

        double[] resampled;
        if (resamplingWorkspace is null)
        {
            resampled = ResamplePreparedField(videoHz, plan);
        }
        else
        {
            ResamplePreparedField(videoHz, plan, resamplingWorkspace);
            resampled = resamplingWorkspace;
        }

        return RenderResampledFieldPayload(
            resampled,
            fieldNumber,
            converterOverride,
            converterProvider: null,
            trackPhaseOverride,
            outputDestination,
            diagnosticLogger);
    }

    internal bool CanConvertPreparedFieldDirectly()
        => YCombLimitHz == 0.0
            && !UseCvbsReceiver
            && !ExportRawTbc
            && CvbsClampAgc is null
            && Ire0Adjust is null
            && TrackPhaseIre0Offset is null;

    private TbcRenderedField RenderResampledFieldPayload(
        double[] resampled,
        int fieldNumber,
        VideoOutputConverter? converterOverride,
        Func<VideoOutputConverter?>? converterProvider,
        int? trackPhaseOverride,
        ushort[]? outputDestination = null,
        Action<string, string>? diagnosticLogger = null)
    {
        if (YCombLimitHz != 0.0)
        {
            ApplyYCombInPlace(resampled, FrameSpec.OutputLineLength, YCombLimitHz);
        }

        TbcOutputPayload? rawPayload = ExportRawTbc
            ? new TbcOutputPayload(
                TbcOutputWriter.ToLittleEndianFloat32Bytes(resampled),
                TbcOutputSampleFormat.Float32)
            : null;

        if (CvbsClampAgc is not null)
        {
            return new TbcRenderedField(_cvbsOutput.ConvertClampAgc(resampled, CvbsClampAgc), rawPayload);
        }

        VideoOutputConverter activeConverter = converterProvider?.Invoke()
            ?? converterOverride
            ?? _converter;
        if (UseCvbsReceiver && _cvbsOutput.TryConvertReceiver(
                resampled, activeConverter, fieldNumber, CaptureCvbsBlanking, rawPayload, outputDestination)
            is { } received)
        {
            return received;
        }

        VideoOutputConverter fieldConverter = diagnosticLogger is null
            ? BuildFieldConverter(
                resampled,
                fieldNumber,
                activeConverter,
                trackPhaseOverride)
            : BuildFieldConverterWithDiagnosticLogger(
                resampled,
                fieldNumber,
                activeConverter,
                trackPhaseOverride,
                diagnosticLogger);
        if (outputDestination is not null)
        {
            fieldConverter.ConvertHz(resampled, outputDestination);
            return new TbcRenderedField(outputDestination, rawPayload, activeConverter);
        }

        return new TbcRenderedField(
            fieldConverter.ConvertHz(resampled),
            rawPayload,
            activeConverter);
    }

    public static void ApplyYCombInPlace(double[] data, int lineLength, double limit)
    {
        if (lineLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lineLength));
        }

        if (data.Length % lineLength != 0)
        {
            throw new ArgumentException("Data length must be an exact multiple of line length.", nameof(data));
        }

        if (limit < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }

        if (data.Length == 0 || limit == 0.0)
        {
            return;
        }

        double[] original = data.ToArray();
        float floatLimit = (float)limit;
        for (int i = 0; i < data.Length; i++)
        {
            float current = (float)original[i];
            float diffBackward = current - (float)original[(i + lineLength) % data.Length];
            int previous = (i - lineLength) % data.Length;
            if (previous < 0)
            {
                previous += data.Length;
            }

            float diffForward = current - (float)original[previous];
            float combined = diffBackward + diffForward;
            float adjustment = Math.Clamp(combined, -floatLimit, floatLimit) / 2.0f;
            data[i] = current - adjustment;
        }
    }

    public byte[] RenderFieldBytes(
        ReadOnlySpan<double> videoHz,
        IReadOnlyList<double> lineLocations,
        int firstLine = 0,
        int? lineCount = null,
        int fieldNumber = 0,
        VideoOutputConverter? converterOverride = null,
        int? trackPhaseOverride = null)
    {
        TbcRenderedField field = RenderFieldPayload(
            videoHz,
            lineLocations,
            firstLine,
            lineCount,
            fieldNumber,
            converterOverride,
            trackPhaseOverride);
        return field.OutputPayload?.Bytes ?? TbcOutputWriter.ToLittleEndianBytes(field.Samples);
    }

    private VideoOutputConverter BuildFieldConverter(
        double[] resampled,
        int fieldNumber,
        VideoOutputConverter? converterOverride,
        int? trackPhaseOverride = null)
        => _fieldLevels.CreateConverter(
            resampled,
            fieldNumber,
            converterOverride,
            trackPhaseOverride,
            DiagnosticLogger);

    private VideoOutputConverter BuildFieldConverterWithDiagnosticLogger(
        double[] resampled,
        int fieldNumber,
        VideoOutputConverter? converterOverride,
        int? trackPhaseOverride,
        Action<string, string> diagnosticLogger)
        => _fieldLevels.CreateConverter(
            resampled,
            fieldNumber,
            converterOverride,
            trackPhaseOverride,
            diagnosticLogger);

}
