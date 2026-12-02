using System.Numerics;
using VHSDecode.Core.Formats;

namespace VHSDecode.Core.Dsp;

public static class DecodeFilterSetBuilder
{
    public static DecodeFilterSet BuildBasic(
        FormatParameterSet parameters,
        double sampleRateHz,
        int blockLength,
        DecodeFilterOptions? options = null)
    {
        if (sampleRateHz <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        if (blockLength <= 0 || blockLength % 2 != 0)
        {
            throw new ArgumentException("Block length must be a positive even value.", nameof(blockLength));
        }

        double nyquistHz = sampleRateHz / 2.0;
        options ??= new DecodeFilterOptions();
        bool isLaserDisc = parameters.TapeFormat == "LD";
        bool isVhsRfDecode = parameters.TapeFormat is not ("LD" or "CVBS");
        Complex[] rfVideo = RfInputFilterBuilder.BuildRfVideo(
            parameters.SysParams,
            parameters.RfParams,
            isLaserDisc,
            isVhsRfDecode,
            options,
            nyquistHz,
            blockLength);
        Complex[] rfHighPass = RfInputFilterBuilder.BuildRfHighPass(nyquistHz, blockLength);
        Complex[] rfMtf = LaserDiscRfFilterBuilder.BuildLdMtf(parameters.RfParams, isLaserDisc, options, nyquistHz, blockLength);
        Complex[]? ldEfm = LaserDiscRfFilterBuilder.BuildLdEfm(isLaserDisc && options.LdDecodeDigitalAudio, sampleRateHz, nyquistHz, blockLength);
        Complex[]? ldAc3 = LaserDiscRfFilterBuilder.BuildLdAc3(parameters, nyquistHz, blockLength);
        LaserDiscAnalogAudioFilterSet? ldAnalogAudio = LaserDiscRfFilterBuilder.BuildLdAnalogAudio(parameters, options, sampleRateHz, nyquistHz, blockLength);
        SosSection[]? chromaBurstSos = VhsChromaFilterBuilder.BuildChromaBurstSos(parameters, nyquistHz);
        Complex[]? chromaBurst = VhsChromaFilterBuilder.BuildChromaBurst(chromaBurstSos, options, nyquistHz, blockLength);
        TransferFunction? chromaBurstAudioNotch = chromaBurstSos is null
            ? null
            : VhsChromaFilterBuilder.BuildChromaAudioNotchFilter(parameters, sampleRateHz);
        TransferFunction? chromaBurstVideoNotch = chromaBurstSos is null
            ? null
            : VhsChromaFilterBuilder.BuildChromaVideoNotchFilter(options, sampleRateHz);
        Complex[]? currentChromaBlockGain = options.UseCurrentVhsFilters && !options.UseChromaAfc && chromaBurst is not null
            ? VhsChromaFilterBuilder.CombineChromaBlockGain(chromaBurst, chromaBurstAudioNotch, chromaBurstVideoNotch)
            : null;
        SosSection[]? vhsEnvelopeSos = RfInputFilterBuilder.BuildVhsEnvelopeSos(parameters, nyquistHz);
        SosSection[]? vhsRfTopSos = RfInputFilterBuilder.BuildVhsRfTopSos(parameters, nyquistHz);
        Complex[] videoLowPass = VideoFilterBuilder.BuildVideoLowPass(
            parameters.RfParams,
            options,
            nyquistHz,
            blockLength,
            zeroPhaseMagnitude: !isLaserDisc);
        Complex[] video = VideoFilterBuilder.BuildVideo(
            parameters.System,
            parameters.RfParams,
            isLaserDisc,
            videoLowPass,
            sampleRateHz,
            blockLength,
            options);
        Complex[] videoLowPass05Source = parameters.TapeFormat switch
        {
            "LD" => VideoFilterBuilder.BuildVideoReference(parameters.RfParams, videoLowPass, sampleRateHz, blockLength),
            "CVBS" => Enumerable.Repeat(Complex.One, blockLength).ToArray(),
            _ => VideoFilterBuilder.BuildVideoReference(parameters.RfParams, videoLowPass, sampleRateHz, blockLength)
        };
        Complex[] videoLowPass05 = VideoFilterBuilder.BuildVideoLowPass05(videoLowPass05Source, nyquistHz, blockLength);
        Complex[]? ldVideoBurst = VideoFilterBuilder.BuildLdVideoBurst(parameters, videoLowPass05Source, nyquistHz, blockLength);
        Complex[]? ldVideoPilot = VideoFilterBuilder.BuildLdVideoPilot(parameters, videoLowPass05Source, nyquistHz, blockLength);
        Complex[]? cvbsVideoBurst = VideoFilterBuilder.BuildCvbsVideoBurst(parameters, nyquistHz, blockLength);
        var filters = new DecodeFilterSet(
            rfVideo,
            rfHighPass,
            rfMtf,
            video,
            videoLowPass,
            videoLowPass05,
            ldEfm,
            rfVideo.Select(value => value.Magnitude).ToArray(),
            rfHighPass.Select(value => value.Magnitude).ToArray(),
            rfMtf.Select(value => value.Magnitude).ToArray(),
            video.Select(value => value.Magnitude).ToArray(),
            videoLowPass.Select(value => value.Magnitude).ToArray(),
            videoLowPass05.Select(value => value.Magnitude).ToArray(),
            ldEfm?.Select(value => value.Magnitude).ToArray(),
            ldAnalogAudio,
            LdAc3: ldAc3,
            LdAc3Magnitude: ldAc3?.Select(value => value.Magnitude).ToArray(),
            ChromaBurst: chromaBurst,
            ChromaBurstMagnitude: chromaBurst?.Select(value => value.Magnitude).ToArray(),
            ChromaOffsetSamples: chromaBurst is null
                ? 0
                : (int)(RfFilterParameters.JsonDoubleOrDefault(parameters.RfParams, "chroma_offset", 5.0) * (sampleRateHz / 40_000_000.0)),
            LdVideoBurst: ldVideoBurst,
            LdVideoBurstMagnitude: ldVideoBurst?.Select(value => value.Magnitude).ToArray(),
            LdVideoPilot: ldVideoPilot,
            LdVideoPilotMagnitude: ldVideoPilot?.Select(value => value.Magnitude).ToArray(),
            CvbsVideoBurst: cvbsVideoBurst,
            CvbsVideoBurstMagnitude: cvbsVideoBurst?.Select(value => value.Magnitude).ToArray(),
            ChromaBurstSos: chromaBurstSos,
            ChromaBurstAudioNotch: chromaBurstAudioNotch,
            ChromaBurstVideoNotch: chromaBurstVideoNotch,
            VhsEnvelopeSos: vhsEnvelopeSos,
            VhsRfTopSos: vhsRfTopSos)
        {
            VideoLowPass05Offset = DecodeFilterSet.DefaultVideoLowPass05Offset,
            LdVideoBurstOffset = ldVideoBurst is null ? 0 : DecodeFilterSet.DefaultLdVideoBurstOffset,
            CurrentChromaBlockGain = currentChromaBlockGain,
            ChromaBurstUsesDemodulatedVideo = isVhsRfDecode
                && !FormatCatalog.IsColorUnder(parameters.TapeFormat)
        };
        DecodeDelayEstimates delays = parameters.TapeFormat == "LD"
            ? DecodeDelayEstimator.EstimateLaserDiscDelays(parameters, filters, sampleRateHz, blockLength)
            : default;
        return filters with
        {
            RfHighPassOffset = delays.RfHighPassOffset,
            LdVideoWhiteOffset = delays.VideoWhiteOffset,
            LdVideoSyncOffset = delays.VideoSyncOffset
        };
    }

    public static Complex[] BuildLaserDiscMtf(
        FormatParameterSet parameters,
        DecodeFilterOptions options,
        double targetMtf,
        double sampleRateHz,
        int blockLength)
        => LaserDiscRfFilterBuilder.BuildLaserDiscMtf(parameters, options, targetMtf, sampleRateHz, blockLength);

    public static TransferFunction? BuildChromaFinalFilter(
        FormatParameterSet parameters,
        double outputSampleRateHz,
        bool colorUnderFormat = true)
        => VhsChromaFilterBuilder.BuildChromaFinalFilter(parameters, outputSampleRateHz, colorUnderFormat);

    public static SosSection[]? BuildChromaFinalSosFilter(
        FormatParameterSet parameters,
        double outputSampleRateHz,
        bool colorUnderFormat = true)
        => VhsChromaFilterBuilder.BuildChromaFinalSosFilter(parameters, outputSampleRateHz, colorUnderFormat);

    public static TransferFunction BuildChromaDeemphasisFilter(FormatParameterSet parameters, double outputSampleRateHz)
        => VhsChromaFilterBuilder.BuildChromaDeemphasisFilter(parameters, outputSampleRateHz);

    public static TransferFunction BuildChromaAfcBandPassFilter(FormatParameterSet parameters, double decodeSampleRateHz)
        => VhsChromaFilterBuilder.BuildChromaAfcBandPassFilter(parameters, decodeSampleRateHz);

    public static TransferFunction BuildChromaAfcBandPassFilter(
        double lowCutHz,
        double highCutHz,
        int order,
        double decodeSampleRateHz)
        => VhsChromaFilterBuilder.BuildChromaAfcBandPassFilter(lowCutHz, highCutHz, order, decodeSampleRateHz);

    public static SosSection[] BuildChromaAfcBandPassSosFilter(
        FormatParameterSet parameters,
        double decodeSampleRateHz)
        => VhsChromaFilterBuilder.BuildChromaAfcBandPassSosFilter(parameters, decodeSampleRateHz);

    public static SosSection[] BuildChromaAfcBandPassSosFilter(
        double lowCutHz,
        double highCutHz,
        int order,
        double decodeSampleRateHz)
        => VhsChromaFilterBuilder.BuildChromaAfcBandPassSosFilter(lowCutHz, highCutHz, order, decodeSampleRateHz);

    public static ChromaAfcMeasurementFilterSet BuildChromaAfcMeasurementFilters(
        FormatParameterSet parameters,
        double outputSampleRateHz)
        => VhsChromaFilterBuilder.BuildChromaAfcMeasurementFilters(parameters, outputSampleRateHz);

    public static TransferFunction? BuildChromaAudioNotchFilter(FormatParameterSet parameters, double outputSampleRateHz)
        => VhsChromaFilterBuilder.BuildChromaAudioNotchFilter(parameters, outputSampleRateHz);

    public static TransferFunction? BuildChromaVideoNotchFilter(DecodeFilterOptions filterOptions, double outputSampleRateHz)
        => VhsChromaFilterBuilder.BuildChromaVideoNotchFilter(filterOptions, outputSampleRateHz);

    public static Complex[] SliceSpectrum(ReadOnlySpan<Complex> spectrum, int lowBin, int binCount, int blockLength)
        => RfSpectrumSlice.Slice(spectrum, lowBin, binCount, blockLength);

    internal static double[] FirWinBandPass(int numTaps, double normalizedLowCutoff, double normalizedHighCutoff)
        => HammingFirDesign.FirWinBandPass(numTaps, normalizedLowCutoff, normalizedHighCutoff);

    internal static double[] BuildFmAudioNotchMagnitude(
        double leftFrequencyHz,
        double rightFrequencyHz,
        double q,
        double nyquistHz,
        int blockLength)
        => RfInputFilterBuilder.BuildFmAudioNotchMagnitude(leftFrequencyHz, rightFrequencyHz, q, nyquistHz, blockLength);
}
