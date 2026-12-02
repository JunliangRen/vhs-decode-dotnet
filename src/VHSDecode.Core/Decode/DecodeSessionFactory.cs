using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;

namespace VHSDecode.Core.Decode;

public static class DecodeSessionFactory
{
    public const int DefaultBlockLength = 32 * 1024;

    public static DecodeSession Create(ParsedCommand command, int blockLength = DefaultBlockLength)
        => Create(new FileDecodeRequest(command), blockLength);

    internal static DecodeSession Create(FileDecodeRequest request, int blockLength = DefaultBlockLength)
        => Create(
            request,
            blockLength,
            enforceVhsFieldClass: true,
            pinnedApproxProviderSelection: null);

    internal static DecodeSession CreateForPrivateExactLaserDiscRfSix(ParsedCommand command)
        => Create(new FileDecodeRequest(command), DefaultBlockLength, enforceVhsFieldClass: true,
            pinnedApproxProviderSelection: null, verifyExactLaserDiscRfSixInput: true);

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
            pinnedApproxProviderSelection: null, vhsCudaFft: fft);
    }

    internal static DecodeSession CreateForPreview(
        FileDecodeRequest request,
        ApproxProviderSelection? pinnedApproxProviderSelection,
        int blockLength = DefaultBlockLength)
        => Create(
            request,
            blockLength,
            enforceVhsFieldClass: true,
            pinnedApproxProviderSelection);

    internal static DecodeSession CreateForRfParameterProbe(
        ParsedCommand command,
        int blockLength = DefaultBlockLength)
        => Create(
            new FileDecodeRequest(command),
            blockLength,
            enforceVhsFieldClass: false,
            pinnedApproxProviderSelection: null);

    private static DecodeSession Create(
        FileDecodeRequest request,
        int blockLength,
        bool enforceVhsFieldClass,
        ApproxProviderSelection? pinnedApproxProviderSelection,
        bool verifyExactLaserDiscRfSixInput = false,
        IVhsCudaRealFft? vhsCudaFft = null)
    {
        DecodeSessionPlan plan = DecodeSessionPlanResolver.Resolve(
            request, blockLength, enforceVhsFieldClass, pinnedApproxProviderSelection,
            verifyExactLaserDiscRfSixInput, vhsCudaFft is not null);
        return DecodeSessionComposer.Compose(plan, vhsCudaFft);
    }

    internal static void ValidateTwentyMspsVhsMode(
        ParsedCommand command, double selectedSampleRateMHz, DspBackend dspBackend)
        => DecodeSessionPlanResolver.ValidateTwentyMspsVhsMode(command, selectedSampleRateMHz, dspBackend);

    internal static double SelectCommonSampleFrequencyMHz(ParsedCommand command)
        => DecodeSessionOptions.SelectCommonSampleFrequencyMHz(command);
}
