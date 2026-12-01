using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

public static class VhsChromaDecoder
{
    internal sealed class PreparedOwnedField
    {
        private readonly double[] _chroma;
        private readonly VhsChromaFieldOptions _options;
        private readonly ChromaPhaseSequenceResult _phase;
        private readonly bool? _isFirstField;
        private readonly int _fieldNumber;
        private readonly Func<double[], double[]>? _finalFilter;
        private readonly int _lineOffset;
        private readonly VhsChromaPhaseAnalysis? _preparedAnalysis;
        private readonly ushort[]? _outputDestination;
        private readonly VhsChromaFieldProcessor.Preparation _preparation;
        private int _completionState;

        internal PreparedOwnedField(
            double[] chroma,
            VhsChromaFieldOptions options,
            ChromaPhaseSequenceResult phase,
            bool? isFirstField,
            int fieldNumber,
            Func<double[], double[]>? finalFilter,
            int lineOffset,
            VhsChromaPhaseAnalysis? preparedAnalysis,
            ushort[]? outputDestination,
            VhsChromaFieldProcessor.Preparation preparation)
        {
            _chroma = chroma;
            _options = options;
            _phase = phase;
            _isFirstField = isFirstField;
            _fieldNumber = fieldNumber;
            _finalFilter = finalFilter;
            _lineOffset = lineOffset;
            _preparedAnalysis = preparedAnalysis;
            _outputDestination = outputDestination;
            _preparation = preparation;
        }

        internal int BurstDetectedLine => _phase.BurstDetectedLine;

        internal int NextChromaRotationIndex => _phase.NextChromaRotationIndex;

        internal ChromaCarrierEstimate? CarrierEstimate => _preparation.CarrierEstimate;

        internal VhsChromaFieldResult Complete()
        {
            if (Interlocked.Exchange(ref _completionState, 1) != 0)
            {
                throw new InvalidOperationException("Prepared chroma field has already been completed.");
            }

            return VhsChromaFieldProcessor.Complete(
                _chroma,
                _options,
                _phase,
                _isFirstField,
                _fieldNumber,
                _finalFilter,
                _lineOffset,
                _preparedAnalysis,
                _preparation,
                ownedChromaInput: _chroma,
                outputDestination: _outputDestination);
        }
    }

    public static ushort[] ChromaToU16(ReadOnlySpan<double> chroma)
        => VhsChromaOutput.ChromaToU16(chroma);

    internal static void ChromaToU16(ReadOnlySpan<double> chroma, Span<ushort> output)
        => VhsChromaOutput.ChromaToU16(chroma, output);

    public static VhsChromaFieldResult DecodeField(
        ReadOnlySpan<double> chroma,
        VhsChromaFieldOptions options,
        IReadOnlyList<double> lineLocations,
        int inputLineLength,
        int? chromaRotationIndex = null,
        int previousBurstDetectedLine = 0,
        bool? isFirstField = null,
        int fieldNumber = 0,
        Func<double[], double[]>? burstFilter = null,
        Func<double[], double[]>? finalFilter = null,
        int lineOffset = 0,
        double? previousChromaAfcCarrierHz = null,
        double previousChromaAfcPhaseRadians = 0.0)
    {
        double[] chromaField = chroma.ToArray();
        VhsChromaPhaseAnalysis analysis = VhsChromaPhaseAnalyzer.AnalyzeFieldPhaseWithWorkspace(
            chromaField,
            options,
            lineLocations,
            inputLineLength,
            chromaRotationIndex,
            previousBurstDetectedLine,
            burstFilter,
            lineOffset,
            previousChromaAfcCarrierHz,
            previousChromaAfcPhaseRadians);
        return VhsChromaFieldProcessor.DecodeWithPhase(
            chromaField,
            options,
            analysis.Phase,
            isFirstField,
            fieldNumber,
            finalFilter,
            lineOffset,
            previousChromaAfcCarrierHz,
            previousChromaAfcPhaseRadians,
            analysis);
    }

    public static ChromaPhaseSequenceResult AnalyzeFieldPhase(
        ReadOnlySpan<double> chroma,
        VhsChromaFieldOptions options,
        IReadOnlyList<double> lineLocations,
        int inputLineLength,
        int? chromaRotationIndex = null,
        int previousBurstDetectedLine = 0,
        Func<double[], double[]>? burstFilter = null,
        int lineOffset = 0,
        double? previousChromaAfcCarrierHz = null,
        double previousChromaAfcPhaseRadians = 0.0)
        => VhsChromaPhaseAnalyzer.AnalyzeFieldPhase(
            chroma,
            options,
            lineLocations,
            inputLineLength,
            chromaRotationIndex,
            previousBurstDetectedLine,
            burstFilter,
            lineOffset,
            previousChromaAfcCarrierHz,
            previousChromaAfcPhaseRadians);

    internal static VhsChromaPhaseAnalysis AnalyzeFieldPhaseWithWorkspace(
        double[] chromaField,
        VhsChromaFieldOptions options,
        IReadOnlyList<double> lineLocations,
        int inputLineLength,
        int? chromaRotationIndex = null,
        int previousBurstDetectedLine = 0,
        Func<double[], double[]>? burstFilter = null,
        int lineOffset = 0,
        double? previousChromaAfcCarrierHz = null,
        double previousChromaAfcPhaseRadians = 0.0,
        VhsChromaCarrierTableCache? carrierTableCache = null,
        bool useFloat32Samples = false)
        => VhsChromaPhaseAnalyzer.AnalyzeFieldPhaseWithWorkspace(
            chromaField,
            options,
            lineLocations,
            inputLineLength,
            chromaRotationIndex,
            previousBurstDetectedLine,
            burstFilter,
            lineOffset,
            previousChromaAfcCarrierHz,
            previousChromaAfcPhaseRadians,
            carrierTableCache,
            useFloat32Samples);

    public static VhsChromaFieldResult DecodeFieldWithPhase(
        ReadOnlySpan<double> chroma,
        VhsChromaFieldOptions options,
        ChromaPhaseSequenceResult phase,
        bool? isFirstField = null,
        int fieldNumber = 0,
        Func<double[], double[]>? finalFilter = null,
        int lineOffset = 0,
        double? previousChromaAfcCarrierHz = null,
        double previousChromaAfcPhaseRadians = 0.0)
        => VhsChromaFieldProcessor.DecodeWithPhase(
            chroma,
            options,
            phase,
            isFirstField,
            fieldNumber,
            finalFilter,
            lineOffset,
            previousChromaAfcCarrierHz,
            previousChromaAfcPhaseRadians,
            preparedAnalysis: null);

    internal static VhsChromaFieldResult DecodeFieldWithPhase(
        ReadOnlySpan<double> chroma,
        VhsChromaFieldOptions options,
        VhsChromaPhaseAnalysis analysis,
        bool? isFirstField = null,
        int fieldNumber = 0,
        Func<double[], double[]>? finalFilter = null,
        int lineOffset = 0,
        double? previousChromaAfcCarrierHz = null,
        double previousChromaAfcPhaseRadians = 0.0,
        ushort[]? outputDestination = null)
        => VhsChromaFieldProcessor.DecodeWithPhase(
            chroma,
            options,
            analysis.Phase,
            isFirstField,
            fieldNumber,
            finalFilter,
            lineOffset,
            previousChromaAfcCarrierHz,
            previousChromaAfcPhaseRadians,
            analysis,
            outputDestination: outputDestination);

    internal static VhsChromaFieldResult DecodeOwnedFieldWithPhase(
        double[] chroma,
        VhsChromaFieldOptions options,
        ChromaPhaseSequenceResult phase,
        bool? isFirstField = null,
        int fieldNumber = 0,
        Func<double[], double[]>? finalFilter = null,
        int lineOffset = 0,
        double? previousChromaAfcCarrierHz = null,
        double previousChromaAfcPhaseRadians = 0.0)
    {
        ArgumentNullException.ThrowIfNull(chroma);
        return VhsChromaFieldProcessor.DecodeWithPhase(
            chroma,
            options,
            phase,
            isFirstField,
            fieldNumber,
            finalFilter,
            lineOffset,
            previousChromaAfcCarrierHz,
            previousChromaAfcPhaseRadians,
            preparedAnalysis: null,
            ownedChromaInput: chroma);
    }

    internal static VhsChromaFieldResult DecodeOwnedFieldWithPhase(
        double[] chroma,
        VhsChromaFieldOptions options,
        VhsChromaPhaseAnalysis analysis,
        bool? isFirstField = null,
        int fieldNumber = 0,
        Func<double[], double[]>? finalFilter = null,
        int lineOffset = 0,
        double? previousChromaAfcCarrierHz = null,
        double previousChromaAfcPhaseRadians = 0.0,
        ushort[]? outputDestination = null)
    {
        ArgumentNullException.ThrowIfNull(chroma);
        ArgumentNullException.ThrowIfNull(analysis);
        return VhsChromaFieldProcessor.DecodeWithPhase(
            chroma,
            options,
            analysis.Phase,
            isFirstField,
            fieldNumber,
            finalFilter,
            lineOffset,
            previousChromaAfcCarrierHz,
            previousChromaAfcPhaseRadians,
            analysis,
            ownedChromaInput: chroma,
            outputDestination: outputDestination);
    }

    internal static PreparedOwnedField PrepareOwnedFieldWithPhase(
        double[] chroma,
        VhsChromaFieldOptions options,
        VhsChromaPhaseAnalysis analysis,
        bool? isFirstField = null,
        int fieldNumber = 0,
        Func<double[], double[]>? finalFilter = null,
        int lineOffset = 0,
        double? previousChromaAfcCarrierHz = null,
        double previousChromaAfcPhaseRadians = 0.0,
        ushort[]? outputDestination = null)
    {
        ArgumentNullException.ThrowIfNull(chroma);
        ArgumentNullException.ThrowIfNull(analysis);
        VhsChromaFieldProcessor.Preparation preparation = VhsChromaFieldProcessor.Prepare(
            chroma,
            options,
            analysis.Phase,
            previousChromaAfcCarrierHz,
            previousChromaAfcPhaseRadians,
            ownedChromaInput: chroma,
            outputDestination: outputDestination);
        return new PreparedOwnedField(
            chroma,
            options,
            analysis.Phase,
            isFirstField,
            fieldNumber,
            finalFilter,
            lineOffset,
            analysis,
            outputDestination,
            preparation);
    }

    public static double[] ApplyChromaPreFilter(
        ReadOnlySpan<double> chroma,
        VhsChromaFieldOptions options,
        double? previousChromaAfcCarrierHz = null)
        => VhsChromaFilters.ApplyChromaPreFilter(
            chroma,
            options,
            previousChromaAfcCarrierHz);

    internal static double[]? ApplyConfiguredChromaPreFilter(
        ReadOnlySpan<double> chroma,
        VhsChromaFieldOptions options,
        double? previousChromaAfcCarrierHz = null)
        => VhsChromaFilters.ApplyConfiguredChromaPreFilter(
            chroma,
            options,
            previousChromaAfcCarrierHz);

    public static ChromaCarrierEstimate? EstimateChromaCarrier(
        ReadOnlySpan<double> chroma,
        double sampleRateHz,
        double nominalCarrierHz,
        double lineFrequencyHz,
        double fineTuneStepHz)
        => VhsChromaCarrier.EstimateChromaCarrier(
            chroma,
            sampleRateHz,
            nominalCarrierHz,
            lineFrequencyHz,
            fineTuneStepHz);

    public static ChromaBurstDemodulationResult DemodBurst(
        ReadOnlySpan<double> burst,
        double lineScale,
        int lineStart,
        int burstStart,
        ReadOnlySpan<double> burstSin,
        ReadOnlySpan<double> burstCos,
        bool useFloat32Samples = false)
        => VhsChromaBurstAnalyzer.DemodBurst(
            burst,
            lineScale,
            lineStart,
            burstStart,
            burstSin,
            burstCos,
            useFloat32Samples);

    public static ChromaBurstDemodulationResult ProbeUpconvertedBurst(
        ReadOnlySpan<double> chroma,
        IReadOnlyList<double[]> chromaHeterodyne,
        int phaseRotation,
        int burstStart,
        int burstEnd,
        ReadOnlySpan<double> burstSin,
        ReadOnlySpan<double> burstCos,
        double lineScale,
        int lineNumber,
        int lineOffset,
        int lineLength,
        Func<double[], double[]>? burstFilter = null,
        bool useFloat32Samples = false)
        => VhsChromaBurstAnalyzer.ProbeUpconvertedBurst(
            chroma,
            chromaHeterodyne,
            phaseRotation,
            burstStart,
            burstEnd,
            burstSin,
            burstCos,
            lineScale,
            lineNumber,
            lineOffset,
            lineLength,
            burstFilter,
            useFloat32Samples);

    internal static ChromaBurstDemodulationResult ProbeUpconvertedBurstCurrent(
        ReadOnlySpan<double> chroma,
        IReadOnlyList<double[]> chromaHeterodyne,
        int phaseRotation,
        int burstStart,
        int burstEnd,
        ReadOnlySpan<double> burstSin,
        ReadOnlySpan<double> burstCos,
        int lineNumber,
        int lineOffset,
        int lineLength,
        double fscHz,
        Func<double[], double[]>? burstFilter = null,
        bool useFloat32Samples = false)
        => VhsChromaBurstAnalyzer.ProbeUpconvertedBurstCurrent(
            chroma,
            chromaHeterodyne,
            phaseRotation,
            burstStart,
            burstEnd,
            burstSin,
            burstCos,
            lineNumber,
            lineOffset,
            lineLength,
            fscHz,
            burstFilter,
            useFloat32Samples);

    public static ChromaPhaseSequenceResult GetPhaseRotationSequence(
        IReadOnlyList<int>? chromaRotation,
        int? chromaRotationIndex,
        IReadOnlyList<double> lineLocations,
        int lineOffset,
        int linesOut,
        int inputLineLength,
        ChromaBurstProbe burstProbe,
        bool detectChromaTrackPhase,
        int rotationCheckStartLine,
        bool enableColorKiller,
        int prevBurstDetectedLine,
        string colorSystem)
        => VhsChromaPhaseSequenceBuilder.GetPhaseRotationSequence(
            chromaRotation,
            chromaRotationIndex,
            lineLocations,
            lineOffset,
            linesOut,
            inputLineLength,
            burstProbe,
            detectChromaTrackPhase,
            rotationCheckStartLine,
            enableColorKiller,
            prevBurstDetectedLine,
            colorSystem);

    internal static ChromaPhaseSequenceResult GetPhaseRotationSequence(
        IReadOnlyList<int>? chromaRotation,
        int? chromaRotationIndex,
        IReadOnlyList<double> lineLocations,
        int lineOffset,
        int linesOut,
        int inputLineLength,
        ChromaBurstProbe burstProbe,
        bool detectChromaTrackPhase,
        int rotationCheckStartLine,
        bool enableColorKiller,
        int prevBurstDetectedLine,
        string colorSystem,
        int workerThreads,
        bool fitPalHeadSwitch = false)
        => VhsChromaPhaseSequenceBuilder.GetPhaseRotationSequence(
            chromaRotation,
            chromaRotationIndex,
            lineLocations,
            lineOffset,
            linesOut,
            inputLineLength,
            burstProbe,
            detectChromaTrackPhase,
            rotationCheckStartLine,
            enableColorKiller,
            prevBurstDetectedLine,
            colorSystem,
            workerThreads,
            fitPalHeadSwitch);

    public static double[][] BuildHeterodyneTable(
        int sampleCount,
        double fscMHz,
        double colorUnderCarrierMHz,
        double outputSampleRateMHz,
        double phaseDriftRadians = 0.0,
        int workerThreads = 1)
        => VhsChromaCarrier.BuildHeterodyneTable(
            sampleCount,
            fscMHz,
            colorUnderCarrierMHz,
            outputSampleRateMHz,
            phaseDriftRadians,
            workerThreads);

    public static double[] UpconvertChroma(
        ReadOnlySpan<double> chroma,
        int lineOffset,
        int lineLength,
        IReadOnlyList<ChromaPhaseLine> phaseRotationSequence,
        IReadOnlyList<double[]> chromaHeterodyne)
        => VhsChromaUpconversion.UpconvertChroma(
            chroma,
            lineOffset,
            lineLength,
            phaseRotationSequence,
            chromaHeterodyne);

    internal static double[] UpconvertChromaCore(
        ReadOnlySpan<double> chroma,
        int lineOffset,
        int lineLength,
        IReadOnlyList<ChromaPhaseLine> phaseRotationSequence,
        IReadOnlyList<double[]> chromaHeterodyne,
        bool useCurrentChromaProcessing)
        => VhsChromaUpconversion.UpconvertChromaCore(
            chroma,
            lineOffset,
            lineLength,
            phaseRotationSequence,
            chromaHeterodyne,
            useCurrentChromaProcessing);

    internal static bool TryUpconvertChromaInPlace(
        double[] chroma,
        int lineOffset,
        int lineLength,
        IReadOnlyList<ChromaPhaseLine> phaseRotationSequence,
        IReadOnlyList<double[]> chromaHeterodyne,
        bool useCurrentChromaProcessing = false)
        => VhsChromaUpconversion.TryUpconvertChromaInPlace(
            chroma,
            lineOffset,
            lineLength,
            phaseRotationSequence,
            chromaHeterodyne,
            useCurrentChromaProcessing);

    public static double[] UpconvertChromaPhaseCompensated(
        ReadOnlySpan<double> chroma,
        int lineOffset,
        int lineLength,
        IReadOnlyList<ChromaPhaseLine> phaseRotationSequence,
        double colorUnderCarrierHz,
        double fscMHz,
        double targetPhaseEvenDegrees,
        double targetPhaseOddDegrees)
        => VhsChromaUpconversion.UpconvertChromaPhaseCompensated(
            chroma,
            lineOffset,
            lineLength,
            phaseRotationSequence,
            colorUnderCarrierHz,
            fscMHz,
            targetPhaseEvenDegrees,
            targetPhaseOddDegrees);

    public static void UpconvertChromaPhaseCompensatedCurrentInPlace(
        Span<double> chroma,
        int lineOffset,
        int lineLength,
        IReadOnlyList<ChromaPhaseLine> phaseRotationSequence,
        double colorUnderCarrierHz,
        double fscHz,
        double targetPhaseEvenDegrees,
        double targetPhaseOddDegrees)
        => VhsChromaUpconversion.UpconvertChromaPhaseCompensatedCurrentInPlace(
            chroma,
            lineOffset,
            lineLength,
            phaseRotationSequence,
            colorUnderCarrierHz,
            fscHz,
            targetPhaseEvenDegrees,
            targetPhaseOddDegrees);

    public static double[] RefineLineLocationsFromBurst(
        IReadOnlyList<double> lineLocations,
        int outputLineLength,
        double fscRatio,
        ChromaPhaseSequenceResult phase,
        string colorSystem,
        bool useCurrentFrequencyDrift = false,
        double fscHz = 0.0)
        => VhsChromaPhaseAnalyzer.RefineLineLocationsFromBurst(
            lineLocations,
            outputLineLength,
            fscRatio,
            phase,
            colorSystem,
            useCurrentFrequencyDrift,
            fscHz);

    public static double[] ShiftChromaAndRemoveDc(ReadOnlySpan<double> chroma, int move)
        => VhsChromaFilters.ShiftChromaAndRemoveDc(chroma, move);

    internal static double[] ShiftChromaAndRemoveDcInPlace(double[] chroma, int move)
        => VhsChromaFilters.ShiftChromaAndRemoveDcInPlace(chroma, move);

    public static double[] ShiftChromaAndRemoveDcFloat32(ReadOnlySpan<double> chroma, int move)
        => VhsChromaFilters.ShiftChromaAndRemoveDcFloat32(chroma, move);

    internal static double[] ShiftChromaAndRemoveDcFloat32InPlace(double[] chroma, int move)
        => VhsChromaFilters.ShiftChromaAndRemoveDcFloat32InPlace(chroma, move);

    internal static float[] ShiftChromaAndRemoveDcFloat32InPlace(float[] chroma, int move)
        => VhsChromaFilters.ShiftChromaAndRemoveDcFloat32InPlace(chroma, move);

    internal static unsafe double[] ShiftChromaAndRemoveDcFloat32CurrentInPlace(
        double[] chroma,
        int move)
        => VhsChromaFilters.ShiftChromaAndRemoveDcFloat32CurrentInPlace(
            chroma,
            move);

    internal static float[] ShiftChromaAndRemoveDcFloat32CurrentInPlace(
        float[] chroma,
        int move)
        => VhsChromaFilters.ShiftChromaAndRemoveDcFloat32CurrentInPlace(
            chroma,
            move);

    public static double[] ApplyNtscComb(
        ReadOnlySpan<double> chroma,
        int lineLength,
        bool retainFloat32 = true)
        => VhsChromaOutput.ApplyNtscComb(
            chroma,
            lineLength,
            retainFloat32);

    public static double[] ApplyPalComb(
        ReadOnlySpan<double> chroma,
        int lineLength,
        bool retainFloat32 = true)
        => VhsChromaOutput.ApplyPalComb(
            chroma,
            lineLength,
            retainFloat32);

    internal static void ApplyNtscCombInPlace(
        Span<double> chroma,
        int lineLength,
        bool retainFloat32 = true)
        => VhsChromaOutput.ApplyNtscCombInPlace(
            chroma,
            lineLength,
            retainFloat32);

    internal static void ApplyPalCombInPlace(
        Span<double> chroma,
        int lineLength,
        bool retainFloat32 = true)
        => VhsChromaOutput.ApplyPalCombInPlace(
            chroma,
            lineLength,
            retainFloat32);

    public static double[] ApplyBurstDeemphasis(
        ReadOnlySpan<double> chroma,
        int lineOffset,
        int linesOut,
        int lineLength,
        int burstStart,
        int burstEnd,
        int samplesAfterBurst = 5)
        => VhsChromaFilters.ApplyBurstDeemphasis(
            chroma,
            lineOffset,
            linesOut,
            lineLength,
            burstStart,
            burstEnd,
            samplesAfterBurst);

    internal static void ApplyBurstDeemphasisInPlace(
        Span<double> chroma,
        int lineOffset,
        int linesOut,
        int lineLength,
        int burstStart,
        int burstEnd,
        int samplesAfterBurst = 5)
        => VhsChromaFilters.ApplyBurstDeemphasisInPlace(
            chroma,
            lineOffset,
            linesOut,
            lineLength,
            burstStart,
            burstEnd,
            samplesAfterBurst);

    public static AutomaticChromaGainResult ApplyAutomaticChromaGain(
        ReadOnlySpan<double> chroma,
        double burstAbsRef,
        int burstStart,
        int burstEnd,
        int lineLength,
        int lines,
        int burstDetectedLine,
        bool useFloat32Rms = true)
        => VhsChromaGain.ApplyAutomaticChromaGain(
            chroma,
            burstAbsRef,
            burstStart,
            burstEnd,
            lineLength,
            lines,
            burstDetectedLine,
            useFloat32Rms);

    public static CurrentAutomaticChromaGainResult ApplyCurrentAutomaticChromaGainInPlace(
        Span<double> chroma,
        double burstAbsRef,
        IReadOnlyList<ChromaPhaseLine> phaseSequence,
        int burstDetectedLine,
        int syncTipLength,
        int smoothingWindow = 8,
        double madScale = 2.0)
        => VhsChromaGain.ApplyCurrentAutomaticChromaGainInPlace(
            chroma,
            burstAbsRef,
            phaseSequence,
            burstDetectedLine,
            syncTipLength,
            smoothingWindow,
            madScale);

    internal static CurrentAutomaticChromaGainResult ApplyCurrentAutomaticChromaGainInPlace(
        Span<double> chroma,
        double burstAbsRef,
        ChromaPhaseLine[] phaseSequence,
        int burstDetectedLine,
        int syncTipLength,
        int workerThreads,
        int smoothingWindow = 8,
        double madScale = 2.0,
        int lineOffset = 0,
        int lineLength = 0)
        => VhsChromaGain.ApplyCurrentAutomaticChromaGainInPlace(
            chroma,
            burstAbsRef,
            phaseSequence,
            burstDetectedLine,
            syncTipLength,
            workerThreads,
            smoothingWindow,
            madScale,
            lineOffset,
            lineLength);

    internal static void ApplyCurrentAutomaticChromaGainSegmentInPlace(
        Span<double> chroma,
        double gainStart,
        double gainIncrement)
        => VhsChromaGain.ApplyCurrentAutomaticChromaGainSegmentInPlace(
            chroma,
            gainStart,
            gainIncrement);

    internal static ushort[] ApplyAutomaticChromaGainToU16(
        ReadOnlySpan<double> chroma,
        double burstAbsRef,
        int burstStart,
        int burstEnd,
        int lineLength,
        int lines,
        int burstDetectedLine,
        bool useFloat32Rms)
        => VhsChromaGain.ApplyAutomaticChromaGainToU16(
            chroma,
            burstAbsRef,
            burstStart,
            burstEnd,
            lineLength,
            lines,
            burstDetectedLine,
            useFloat32Rms);

    internal static ushort[] ApplyAutomaticChromaGainToU16(
        ReadOnlySpan<double> chroma,
        double burstAbsRef,
        int burstStart,
        int burstEnd,
        int lineLength,
        int lines,
        int burstDetectedLine,
        bool useFloat32Rms,
        ushort[] output)
        => VhsChromaGain.ApplyAutomaticChromaGainToU16(
            chroma,
            burstAbsRef,
            burstStart,
            burstEnd,
            lineLength,
            lines,
            burstDetectedLine,
            useFloat32Rms,
            output);

    internal static AutomaticChromaGainResult ApplyAutomaticChromaGainWithComb(
        ReadOnlySpan<double> chroma,
        double burstAbsRef,
        int burstStart,
        int burstEnd,
        int lineLength,
        int lines,
        int burstDetectedLine,
        int lineDistance,
        bool retainFloat32,
        bool useFloat32Rms)
        => VhsChromaGain.ApplyAutomaticChromaGainWithComb(
            chroma,
            burstAbsRef,
            burstStart,
            burstEnd,
            lineLength,
            lines,
            burstDetectedLine,
            lineDistance,
            retainFloat32,
            useFloat32Rms);

    internal static ushort[] ApplyAutomaticChromaGainWithCombToU16(
        ReadOnlySpan<double> chroma,
        double burstAbsRef,
        int burstStart,
        int burstEnd,
        int lineLength,
        int lines,
        int burstDetectedLine,
        int lineDistance,
        bool retainFloat32,
        bool useFloat32Rms)
        => VhsChromaGain.ApplyAutomaticChromaGainWithCombToU16(
            chroma,
            burstAbsRef,
            burstStart,
            burstEnd,
            lineLength,
            lines,
            burstDetectedLine,
            lineDistance,
            retainFloat32,
            useFloat32Rms);

    internal static ushort[] ApplyAutomaticChromaGainWithCombToU16(
        ReadOnlySpan<double> chroma,
        double burstAbsRef,
        int burstStart,
        int burstEnd,
        int lineLength,
        int lines,
        int burstDetectedLine,
        int lineDistance,
        bool retainFloat32,
        bool useFloat32Rms,
        ushort[] output)
        => VhsChromaGain.ApplyAutomaticChromaGainWithCombToU16(
            chroma,
            burstAbsRef,
            burstStart,
            burstEnd,
            lineLength,
            lines,
            burstDetectedLine,
            lineDistance,
            retainFloat32,
            useFloat32Rms,
            output);

    internal static (double[] Sin, double[] Cos) BuildCarrierTables(
        int sampleCount,
        double carrierMHz,
        double outputSampleRateMHz,
        int workerThreads = 1,
        bool useDoubleAngles = false)
        => VhsChromaCarrier.BuildCarrierTables(
            sampleCount,
            carrierMHz,
            outputSampleRateMHz,
            workerThreads,
            useDoubleAngles);

    internal static double CurrentNtscChromaGroupDelayShiftSamples(
        VhsChromaFieldOptions options,
        double inputSampleRateHz,
        bool isFirstField,
        int fieldNumber)
        => VhsChromaPhaseAnalyzer.CurrentNtscChromaGroupDelayShiftSamples(
            options,
            inputSampleRateHz,
            isFirstField,
            fieldNumber);
}
