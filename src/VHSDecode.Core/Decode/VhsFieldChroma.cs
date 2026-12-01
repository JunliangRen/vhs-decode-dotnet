using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal readonly record struct VhsFieldChromaState(
    int? ChromaRotationIndex,
    int PreviousBurstDetectedLine,
    double? ChromaAfcCarrierHz,
    double ChromaAfcPhaseRadians,
    double? ChromaAfcPhaseCarrierHz,
    double ChromaAfcPhaseCarrierRadians);

internal sealed class VhsFieldChroma
{
    private readonly TbcFieldRenderer _renderer;
    private readonly VhsChromaFieldOptions? _options;
    private readonly UpstreamBehaviorProfile _upstreamBehaviorProfile;
    private readonly TbcSampleResamplingKernel _burstResamplingKernel;
    private readonly VhsChromaCarrierTableCache? _carrierTableCache;
    private readonly ExactLengthDoubleWorkspaceCache _chromaPhaseAnalysisWorkspaces = new(1);
    private int? _chromaRotationIndex;
    private int _previousBurstDetectedLine;
    private double? _chromaAfcCarrierHz;
    private double _chromaAfcPhaseRadians;
    private double? _chromaAfcPhaseCarrierHz;
    private double _chromaAfcPhaseCarrierRadians;

    internal VhsFieldChroma(
        TbcFieldRenderer renderer,
        VhsChromaFieldOptions? options,
        UpstreamBehaviorProfile upstreamBehaviorProfile,
        TbcSampleResamplingKernel burstResamplingKernel)
    {
        _renderer = renderer;
        _options = options;
        _upstreamBehaviorProfile = upstreamBehaviorProfile;
        _burstResamplingKernel = burstResamplingKernel;
        _carrierTableCache = options is null ? null : new VhsChromaCarrierTableCache();
        _chromaRotationIndex = options?.InitialChromaRotationIndex;
    }

    internal int? RotationIndex => _chromaRotationIndex;

    internal void ResetBurstDetection() => _previousBurstDetectedLine = 0;

    internal VhsFieldChromaState Capture()
        => new(
            _chromaRotationIndex,
            _previousBurstDetectedLine,
            _chromaAfcCarrierHz,
            _chromaAfcPhaseRadians,
            _chromaAfcPhaseCarrierHz,
            _chromaAfcPhaseCarrierRadians);

    internal void Restore(VhsFieldChromaState state)
    {
        _chromaRotationIndex = state.ChromaRotationIndex;
        _previousBurstDetectedLine = state.PreviousBurstDetectedLine;
        _chromaAfcCarrierHz = state.ChromaAfcCarrierHz;
        _chromaAfcPhaseRadians = state.ChromaAfcPhaseRadians;
        _chromaAfcPhaseCarrierHz = state.ChromaAfcPhaseCarrierHz;
        _chromaAfcPhaseCarrierRadians = state.ChromaAfcPhaseCarrierRadians;
    }

    internal VhsChromaDecoder.PreparedOwnedField PrepareOwned(
        double[] samples,
        VhsChromaPhaseAnalysis analysis,
        bool? isFirstField,
        int fieldNumber,
        int firstLine,
        ushort[]? destination)
        => VhsChromaDecoder.PrepareOwnedFieldWithPhase(
            samples, _options!, analysis, isFirstField, fieldNumber, lineOffset: firstLine,
            previousChromaAfcCarrierHz: _chromaAfcCarrierHz,
            previousChromaAfcPhaseRadians: _chromaAfcPhaseRadians,
            outputDestination: destination);

    internal bool CanRefineLines(ChromaPhaseSequenceResult? phase)
    {
        return phase is not null
            && _options is { DisableBurstHsync: false }
            && phase.BurstDetectedLine != -1;
    }

    internal double[]? ResampleBurst(
        double[]? chroma,
        IReadOnlyList<double> lineLocations,
        int outputFirstLine)
    {
        if (chroma is null || chroma.Length == 0)
        {
            return null;
        }

        double[] output = _chromaPhaseAnalysisWorkspaces.Get(_renderer.FrameSpec.FieldSampleCount);
        int phasePrefixSamples = _options?.UseCurrentChromaProcessing == true
            ? checked(_options.BurstStart + _options.BurstEnd)
            : 0;
        if (phasePrefixSamples > 0
            && phasePrefixSamples <= _renderer.FrameSpec.OutputLineLength)
        {
            _renderer.ResampleFieldLinePrefixesInto(
                chroma,
                lineLocations,
                outputFirstLine,
                phasePrefixSamples,
                output,
                _burstResamplingKernel);
        }
        else
        {
            _renderer.ResampleFieldInto(chroma, lineLocations, outputFirstLine, output);
        }

        return output;
    }

    internal VhsChromaPhaseAnalysis? Analyze(
        double[]? chromaBurstSamples,
        IReadOnlyList<double> lineLocations,
        double meanLineLength,
        int outputFirstLine)
    {
        if (_options is null || chromaBurstSamples is null)
        {
            return null;
        }

        return VhsChromaDecoder.AnalyzeFieldPhaseWithWorkspace(
            chromaBurstSamples,
            _options,
            lineLocations,
            Math.Max(1, (int)Math.Round(meanLineLength)),
            _chromaRotationIndex,
            _previousBurstDetectedLine,
            lineOffset: outputFirstLine,
            previousChromaAfcCarrierHz: _chromaAfcPhaseCarrierHz,
            previousChromaAfcPhaseRadians: _chromaAfcPhaseCarrierRadians,
            carrierTableCache: _carrierTableCache,
            useFloat32Samples: true);
    }

    internal VhsChromaFieldResult? Decode(
        double[]? chromaBurstSamples,
        VhsChromaPhaseAnalysis? analysis,
        bool? isFirstField,
        int fieldNumber,
        int outputFirstLine,
        bool ownsChromaBuffer,
        ushort[]? outputDestination = null)
    {
        if (_options is null || chromaBurstSamples is null || analysis is null)
        {
            return null;
        }

        return ownsChromaBuffer
            ? VhsChromaDecoder.DecodeOwnedFieldWithPhase(
                chromaBurstSamples,
                _options,
                analysis,
                isFirstField,
                fieldNumber,
                lineOffset: outputFirstLine,
                previousChromaAfcCarrierHz: _chromaAfcCarrierHz,
                previousChromaAfcPhaseRadians: _chromaAfcPhaseRadians,
                outputDestination: outputDestination)
            : VhsChromaDecoder.DecodeFieldWithPhase(
                chromaBurstSamples,
                _options,
                analysis,
                isFirstField,
                fieldNumber,
                lineOffset: outputFirstLine,
                previousChromaAfcCarrierHz: _chromaAfcCarrierHz,
                previousChromaAfcPhaseRadians: _chromaAfcPhaseRadians,
                outputDestination: outputDestination);
    }

    internal void Commit(VhsChromaFieldResult chroma)
        => Commit(
            chroma.NextChromaRotationIndex,
            chroma.BurstDetectedLine,
            chroma.CarrierEstimate);

    internal void Commit(VhsChromaDecoder.PreparedOwnedField chroma)
        => Commit(
            chroma.NextChromaRotationIndex,
            chroma.BurstDetectedLine,
            chroma.CarrierEstimate);

    internal void Commit(
        int nextChromaRotationIndex,
        int burstDetectedLine,
        ChromaCarrierEstimate? carrierEstimate)
    {
        _chromaRotationIndex = nextChromaRotationIndex;
        _previousBurstDetectedLine = burstDetectedLine;
        if (carrierEstimate is not null || _upstreamBehaviorProfile == UpstreamBehaviorProfile.Current)
        {
            // Burst lock for the next field uses the AFC state before this field retunes.
            LatchAfcPhase();
        }

        if (carrierEstimate is { } carrier)
        {
            _chromaAfcCarrierHz = carrier.CarrierHz;
            _chromaAfcPhaseRadians = carrier.PhaseRadians;
        }
    }

    internal void LatchAfcPhase()
    {
        _chromaAfcPhaseCarrierHz = _chromaAfcCarrierHz;
        _chromaAfcPhaseCarrierRadians = _chromaAfcPhaseRadians;
    }
}
