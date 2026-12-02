using System.Numerics;
using static VHSDecode.Core.Dsp.RfSpectrumFilter;

namespace VHSDecode.Core.Dsp;

public sealed partial class RfDemodulator
{
    private readonly record struct PostFmVideoInput(
        int Length,
        double[] Raw,
        float[]? RawFloat32,
        Complex[]? RfSpectrum,
        VhsRealFftWorkspace? VhsWorkspace,
        VhsApproxFftWorkspace? ResidentApprox,
        ApproxRfFilterBank? ApproxFilters,
        RfDemodulatedBlockOutputBuffers? OutputBuffers,
        int RealSpectrumLength,
        bool UseVhsRealFft,
        bool IncludeDemodRawOutput,
        bool ProjectRawDemod,
        bool CompactPostFmVideo);

    private readonly record struct PostFmVideoChannels(
        double[] Video,
        float[]? VideoFloat32,
        double[] VideoLowPass,
        float[]? VideoLowPassFloat32,
        double[]? VideoBurst,
        float[]? LdVideoBurstFloat32,
        double[]? VideoPilot,
        byte[]? RawDemodMask,
        Complex[]? DemodSpectrum);

    private PostFmVideoChannels FilterPostFmVideo(
        in PostFmVideoInput input,
        ReadOnlySpan<Complex> videoFilter,
        ReadOnlySpan<Complex> videoLowPassFilter,
        int videoLowPassOffset,
        NonlinearDeemphasisOptions? nonlinearDeemphasis,
        SubDeemphasisOptions? subDeemphasis,
        double? betamaxFscNotchHz,
        RfVideoReferenceFilterSet? referenceFilters)
    {
        int inputLength = input.Length;
        double[] demodRaw = input.Raw;
        float[]? demodRawFloat32 = input.RawFloat32;
        Complex[]? rfFilteredSpectrum = input.RfSpectrum;
        VhsRealFftWorkspace? vhsRealFftWorkspace = input.VhsWorkspace;
        VhsApproxFftWorkspace? residentApprox = input.ResidentApprox;
        ApproxRfFilterBank? approxFilterBank = input.ApproxFilters;
        RfDemodulatedBlockOutputBuffers? outputBuffers = input.OutputBuffers;
        int vhsRealSpectrumLength = input.RealSpectrumLength;
        bool useVhsRealFft = input.UseVhsRealFft;
        bool includeDemodRawOutput = input.IncludeDemodRawOutput;
        bool projectRawDemod = input.ProjectRawDemod;
        bool compactPostFmVideo = input.CompactPostFmVideo;
        bool pairOwnedPostDemodInverse = _pairOwnedExactPostDemodInverse
            && projectRawDemod && DspBackend == DspBackend.Exact && !UsesIppComplexFft
            && inputLength == LaserDiscEfmScratchHandoff.BlockLength && !useVhsRealFft && !compactPostFmVideo
            && nonlinearDeemphasis is null && subDeemphasis is null && videoLowPassOffset == 32
            && referenceFilters is { VideoBurst: { Length: LaserDiscEfmScratchHandoff.BlockLength },
                VideoBurstOffset: 40, VideoPilot: null };

        ReadOnlySpan<double> demodVideoSource = demodRaw;
        int demodVideoLength = demodRawFloat32?.Length
            ?? demodVideoSource.Length;
        double[]? clippedDemod = null;
        byte[]? rawDemodMask = null;
        if (projectRawDemod)
        {
            rawDemodMask = DemodVideoClipper.ProjectNyquistAndClipOwned(demodRaw, SampleRateHz);
        }
        else if (referenceFilters?.ClipDemodForVideo == true)
        {
            clippedDemod = ClipDemodForVideo(demodRaw, SampleRateHz);
            demodVideoSource = clippedDemod;
        }

        Complex[]? demodSpectrum = null;
        Complex[]? videoSpectrum = null;
        int activeSpectrumLength;
        bool useCompactApproxFloat32Outputs = residentApprox is not null
            && outputBuffers?.VideoFloat32 is not null
            && outputBuffers.VideoLowPassFloat32 is not null
            && nonlinearDeemphasis is null
            && subDeemphasis is null
            && betamaxFscNotchHz is null;
        float[]? videoFloat32 = null;
        double[] video;
        if (useVhsRealFft)
        {
            VhsRealFftWorkspace workspace = vhsRealFftWorkspace!;
            activeSpectrumLength = vhsRealSpectrumLength;
            if (residentApprox is not null)
            {
                if (demodRawFloat32 is not null)
                {
                    residentApprox.Forward(
                        demodRawFloat32,
                        ApproxSpectrumSlot.First);
                }
                else
                {
                    residentApprox.Forward(
                        demodVideoSource,
                        ApproxSpectrumSlot.First);
                }
                if (approxFilterBank is null)
                {
                    residentApprox.Multiply(
                        ApproxSpectrumSlot.First,
                        videoFilter,
                        ApproxSpectrumSlot.Second);
                }
                else
                {
                    residentApprox.Multiply(
                        ApproxSpectrumSlot.First,
                        approxFilterBank.Video,
                        ApproxSpectrumSlot.Second);
                }
                if (useCompactApproxFloat32Outputs)
                {
                    videoFloat32 = outputBuffers!.VideoFloat32!;
                    video = [];
                    residentApprox.Inverse(
                        ApproxSpectrumSlot.Second,
                        videoFloat32);
                }
                else
                {
                    video = outputBuffers?.Video is { Length: > 0 } reusableVideo
                        ? reusableVideo
                        : new double[demodVideoLength];
                    residentApprox.Inverse(
                        ApproxSpectrumSlot.Second,
                        video);
                }
            }
            else
            {
                demodSpectrum = workspace.First;
                videoSpectrum = workspace.Second;
                if (includeDemodRawOutput)
                {
                    workspace.Forward(demodVideoSource, demodSpectrum);
                }
                else
                {
                    workspace.ForwardOwned(clippedDemod ?? demodRaw, demodSpectrum);
                }

                ApplyNumpyRealFrequencyFilter(
                    demodSpectrum.AsSpan(0, activeSpectrumLength),
                    videoFilter,
                    demodVideoLength,
                    videoSpectrum.AsSpan(0, activeSpectrumLength),
                    workspace);
                video = outputBuffers?.Video is { Length: > 0 } reusableVideo
                    ? reusableVideo
                    : new double[demodVideoLength];
                workspace.Inverse(
                    videoSpectrum.AsSpan(0, activeSpectrumLength),
                    video);
            }
        }
        else
        {
            demodSpectrum = ForwardLaserDiscFullSpectrum(demodVideoSource);
            // The RF spectrum is dead after analytic demodulation. Keep this
            // block-local storage for the video and reference inverse transforms.
            videoSpectrum = rfFilteredSpectrum!;
            ApplyFrequencyFilter(demodSpectrum, videoFilter, videoSpectrum);
            activeSpectrumLength = demodSpectrum.Length;
            Complex[] videoComplex;
            if (nonlinearDeemphasis is null && subDeemphasis is null)
            {
                InversePostDemodInPlace(videoSpectrum, pairOwnedPostDemodInverse);
                videoComplex = videoSpectrum;
            }
            else
            {
                videoComplex = InverseLaserDiscFullSpectrum(videoSpectrum);
            }

            if (compactPostFmVideo)
            {
                videoFloat32 = LdCompactVideoExtractor.Create(videoComplex);
                video = [];
            }
            else
            {
                video = ExtractReal(videoComplex);
            }
        }

        ReadOnlySpan<Complex> activeVideoSpectrum;
        if (residentApprox is not null
            && (nonlinearDeemphasis is not null || subDeemphasis is not null))
        {
            videoSpectrum = vhsRealFftWorkspace!.Second;
            residentApprox.MaterializeSpectrum(
                ApproxSpectrumSlot.Second,
                videoSpectrum);
            activeVideoSpectrum = videoSpectrum.AsSpan(0, activeSpectrumLength);
        }
        else
        {
            activeVideoSpectrum = videoSpectrum is null
                ? ReadOnlySpan<Complex>.Empty
                : videoSpectrum.AsSpan(0, activeSpectrumLength);
        }

        _deemphasis.ApplyNonlinearDeemphasisIfPresent(video, activeVideoSpectrum, nonlinearDeemphasis, useVhsRealFft);
        _deemphasis.ApplySubDeemphasisIfPresent(
            video,
            activeVideoSpectrum,
            subDeemphasis,
            useVhsRealFft,
            vhsRealFftWorkspace);
        if (betamaxFscNotchHz is { } fscNotchHz)
        {
            ApplyBetamaxFscNotchInPlace(video, SampleRateHz, fscNotchHz);
        }

        float[]? videoLowPassFloat32 = null;
        double[] videoLowPass;
        if (useVhsRealFft)
        {
            if (residentApprox is not null)
            {
                if (approxFilterBank is null)
                {
                    residentApprox.Multiply(
                        ApproxSpectrumSlot.First,
                        videoLowPassFilter,
                        ApproxSpectrumSlot.Second);
                }
                else
                {
                    residentApprox.Multiply(
                        ApproxSpectrumSlot.First,
                        approxFilterBank.VideoLowPass05,
                        ApproxSpectrumSlot.Second);
                }
                if (useCompactApproxFloat32Outputs)
                {
                    videoLowPassFloat32 = outputBuffers!.VideoLowPassFloat32!;
                    videoLowPass = [];
                    residentApprox.Inverse(
                        ApproxSpectrumSlot.Second,
                        videoLowPassFloat32);
                }
                else
                {
                    videoLowPass = outputBuffers?.VideoLowPass is { Length: > 0 } reusableLowPass
                        ? reusableLowPass
                        : new double[demodVideoLength];
                    residentApprox.Inverse(
                        ApproxSpectrumSlot.Second,
                        videoLowPass);
                }
            }
            else
            {
                videoLowPass = outputBuffers?.VideoLowPass is { Length: > 0 } reusableLowPass
                    ? reusableLowPass
                    : new double[demodVideoLength];
                Span<Complex> videoLowPassSpectrum =
                    videoSpectrum!.AsSpan(0, activeSpectrumLength);
                ApplyNumpyRealFrequencyFilter(
                    demodSpectrum!.AsSpan(0, activeSpectrumLength),
                    videoLowPassFilter,
                    demodVideoLength,
                    videoLowPassSpectrum,
                    vhsRealFftWorkspace!);
                vhsRealFftWorkspace!.Inverse(videoLowPassSpectrum, videoLowPass);
            }
        }
        else
        {
            Complex[] videoLowPassSpectrum = videoSpectrum!;
            ApplyFrequencyFilter(demodSpectrum!, videoLowPassFilter, videoLowPassSpectrum);
            InversePostDemodInPlace(videoLowPassSpectrum, pairOwnedPostDemodInverse);
            if (compactPostFmVideo)
            {
                videoLowPassFloat32 = LdCompactVideoExtractor.Create(videoLowPassSpectrum);
                videoLowPass = [];
            }
            else
            {
                videoLowPass = ExtractReal(videoLowPassSpectrum);
            }
        }

        if (videoLowPassOffset != 0)
        {
            if (videoLowPassFloat32 is not null)
            {
                FrequencyDomainFilter.RollInPlace(
                    videoLowPassFloat32,
                    -videoLowPassOffset);
            }
            else
            {
                FrequencyDomainFilter.RollInPlace(videoLowPass, -videoLowPassOffset);
            }
        }

        ReadOnlySpan<Complex> referenceSpectrum = ReadOnlySpan<Complex>.Empty;
        if (useVhsRealFft
            && (referenceFilters?.VideoBurst is not null
                || referenceFilters?.VideoPilot is not null))
        {
            if (residentApprox is not null)
            {
                demodSpectrum = vhsRealFftWorkspace!.First;
                residentApprox.MaterializeSpectrum(
                    ApproxSpectrumSlot.First,
                    demodSpectrum);
            }

            referenceSpectrum = demodSpectrum!.AsSpan(0, activeSpectrumLength);
        }

        float[]? ldVideoBurstFloat32 = null;
        double[]? videoBurst;
        if (compactPostFmVideo)
        {
            RfVideoReferenceFilterSet ldReference = referenceFilters!;
            Complex[] filteredBurst = videoSpectrum!;
            ApplyFrequencyFilter(demodSpectrum!, ldReference.VideoBurst!, filteredBurst);
            InverseLaserDiscFullSpectrumInPlace(filteredBurst);
            ldVideoBurstFloat32 = LdCompactVideoExtractor.Create(filteredBurst);
            FrequencyDomainFilter.RollInPlace(ldVideoBurstFloat32, -ldReference.VideoBurstOffset);
            videoBurst = null;
        }
        else
        {
            videoBurst = useVhsRealFft
                ? DecodeRealReferenceIfPresent(
                    referenceSpectrum,
                    referenceFilters?.VideoBurst,
                    referenceFilters?.VideoBurstOffset ?? 0,
                    demodVideoLength)
                : DecodeReferenceIfPresent(
                    demodSpectrum!,
                    referenceFilters?.VideoBurst,
                    referenceFilters?.VideoBurstOffset ?? 0,
                    videoSpectrum!,
                    pairOwnedPostDemodInverse);
        }

        double[]? videoPilot = useVhsRealFft
            ? DecodeRealReferenceIfPresent(
                referenceSpectrum,
                referenceFilters?.VideoPilot,
                offset: 0,
                demodVideoLength)
            : DecodeReferenceIfPresent(
                demodSpectrum!,
                referenceFilters?.VideoPilot,
                offset: 0,
                videoSpectrum!);

        return new PostFmVideoChannels(
            video, videoFloat32, videoLowPass, videoLowPassFloat32, videoBurst,
            ldVideoBurstFloat32, videoPilot, rawDemodMask, demodSpectrum);
    }
}
