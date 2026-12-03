using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;

namespace VHSDecode.Core.Decode;

public static class DecodeSessionFactory
{
    public const int DefaultBlockLength = 32 * 1024;

    public static DecodeSession Create(ParsedCommand command, int blockLength = DefaultBlockLength)
        => Create(new FileDecodeRequest(command), blockLength, enforceVhsFieldClass: true);

    // File and preview requests keep the built filters inside the owning decoder.
    internal static DecodeSession Create(FileDecodeRequest request, int blockLength = DefaultBlockLength)
        => Create(
            request,
            blockLength,
            enforceVhsFieldClass: true,
            useOwnedVhsSosPlans: true);

    internal static DecodeSession CreateForPrivateExactLaserDiscRfSix(ParsedCommand command)
        => Create(new FileDecodeRequest(command), DefaultBlockLength, enforceVhsFieldClass: true,
            verifyExactLaserDiscRfSixInput: true);

    internal static DecodeSession CreateForVhsCudaCurrent(ParsedCommand exactComplementCommand, IVhsCudaRealFft fft)
    {
        ArgumentNullException.ThrowIfNull(fft);
        if (exactComplementCommand.Spec.Name != "vhs"
            || DecodeExecutionOptionPolicy.SelectedUpstreamBehaviorProfile(exactComplementCommand) != UpstreamBehaviorProfile.Current
            || DspBackendParser.Parse(exactComplementCommand.Get<string>("dsp_backend")) != DspBackend.Exact)
        {
            throw new ArgumentException("The CUDA FFT requires the managed VHS Current pipeline.", nameof(exactComplementCommand));
        }

        return Create(new FileDecodeRequest(exactComplementCommand), fft.RealLength, enforceVhsFieldClass: true,
            vhsCudaFft: fft, useOwnedVhsSosPlans: true);
    }

    internal static DecodeSession OpenPreviewSource(
        FileDecodeRequest request,
        out DecodeSessionSourceSettings source)
    {
        DecodeSessionPlan plan = DecodeSessionPlanResolver.Resolve(
            request, DefaultBlockLength, enforceVhsFieldClass: true,
            verifyExactLaserDiscRfSixInput: false, usesVhsCudaFft: false);
        DecodeSession session = DecodeSessionComposer.Compose(
            plan, vhsCudaFft: null, useOwnedVhsSosPlans: true);
        source = plan.Source;
        return session;
    }

    internal static DecodeSession CreateForPreviewWindow(DecodeSessionSourceSettings source, FileDecodeWindow window)
        => DecodeSessionComposer.Compose(
            source.BindWindow(window), vhsCudaFft: null, useOwnedVhsSosPlans: true);

    internal static DecodeSession CreateForRfParameterProbe(
        ParsedCommand command,
        int blockLength = DefaultBlockLength)
        => Create(
            new FileDecodeRequest(command),
            blockLength,
            enforceVhsFieldClass: false);

    private static DecodeSession Create(
        FileDecodeRequest request,
        int blockLength,
        bool enforceVhsFieldClass,
        bool verifyExactLaserDiscRfSixInput = false,
        IVhsCudaRealFft? vhsCudaFft = null,
        bool useOwnedVhsSosPlans = false)
    {
        DecodeSessionPlan plan = DecodeSessionPlanResolver.Resolve(
            request, blockLength, enforceVhsFieldClass,
            verifyExactLaserDiscRfSixInput, vhsCudaFft is not null);
        return DecodeSessionComposer.Compose(plan, vhsCudaFft, useOwnedVhsSosPlans);
    }

    internal static void ValidateTwentyMspsVhsMode(
        ParsedCommand command, double selectedSampleRateMHz, DspBackend dspBackend)
        => DecodeSessionPlanResolver.ValidateTwentyMspsVhsMode(command, selectedSampleRateMHz, dspBackend);

    internal static double SelectCommonSampleFrequencyMHz(ParsedCommand command)
        => DecodeSessionOptions.SelectCommonSampleFrequencyMHz(command);
}
