using System.Numerics;
using static VHSDecode.Core.Dsp.VhsRfAnalyticSignal;

namespace VHSDecode.Core.Dsp;

public sealed partial class RfDemodulator
{
    private readonly record struct RfAnalyticInput(
        int Length,
        Complex[]? Signal,
        double[]? VhsReal,
        VhsRealFftWorkspace? Workspace,
        VhsApproxFftWorkspace? ResidentApprox,
        bool ApproxTimeDomainComponentsReady,
        bool VhsAnalyticComponentsReady,
        bool VhsWorkspaceComplexAnalyticReady);

    private readonly record struct FmSamples(double[] Raw, float[]? RawFloat32, Complex[] Analytic);

    private FmSamples DemodulateFmSamples(
        in RfAnalyticInput input,
        RfDemodulatedBlockOutputBuffers? outputBuffers,
        DiffDemodRepairOptions? diffDemodRepair,
        RfFmDemodulatorMode fmDemodulatorMode,
        bool useApproxDirectFloat32DiffRepair,
        bool includeAnalyticOutput,
        bool includeDemodRawOutput)
    {
        int inputLength = input.Length;
        Complex[]? analytic = input.Signal;
        double[]? vhsRfFilteredReal = input.VhsReal;
        VhsRealFftWorkspace? vhsRealFftWorkspace = input.Workspace;
        VhsApproxFftWorkspace? residentApprox = input.ResidentApprox;
        bool vhsApproxTimeDomainComponentsReady = input.ApproxTimeDomainComponentsReady;
        bool vhsAnalyticComponentsReady = input.VhsAnalyticComponentsReady;
        bool vhsWorkspaceComplexAnalyticReady = input.VhsWorkspaceComplexAnalyticReady;
        double[] demodRaw;
        float[]? demodRawFloat32 = null;
        Complex[] analyticOutput;
        if (vhsApproxTimeDomainComponentsReady)
        {
            Span<float> real = residentApprox!.RealInput;
            Span<float> imaginary = residentApprox.RealOutput;
            demodRawFloat32 = outputBuffers!.VideoFloat32!;
            PortedMath.UnwrapHilbertVhsRustApproximation(
                real,
                imaginary,
                SampleRateHz,
                demodRawFloat32);
            if (useApproxDirectFloat32DiffRepair)
            {
                _fmDemodulation.ApplyApproxDiffDemodRepairIfPresent(
                    demodRawFloat32,
                    real,
                    imaginary,
                    diffDemodRepair,
                    outputBuffers.VideoLowPassFloat32!);
            }
            else
            {
                _fmDemodulation.ApplyDiffDemodRepairIfPresent(
                    demodRawFloat32,
                    real,
                    imaginary,
                    diffDemodRepair,
                    vhsRealFftWorkspace!);
            }
            demodRaw = [];
            analyticOutput = [];
        }
        else if (vhsAnalyticComponentsReady)
        {
            ReadOnlySpan<double> real = vhsRfFilteredReal!.AsSpan(0, inputLength);
            ReadOnlySpan<double> imaginary = vhsRealFftWorkspace!.Imaginary.AsSpan(0, inputLength);
            if (includeDemodRawOutput)
            {
                demodRaw = _fmDemodulation.DemodulateAnalytic(real, imaginary, fmDemodulatorMode);
            }
            else
            {
                demodRaw = vhsRealFftWorkspace.RawEnvelope;
                _fmDemodulation.DemodulateAnalytic(
                    real,
                    imaginary,
                    fmDemodulatorMode,
                    demodRaw.AsSpan(0, inputLength));
            }

            _fmDemodulation.ApplyDiffDemodRepairIfPresent(
                demodRaw,
                real,
                imaginary,
                diffDemodRepair,
                fmDemodulatorMode,
                vhsRealFftWorkspace,
                preserveAnalyticComponents: includeAnalyticOutput);
            analyticOutput = includeAnalyticOutput
                ? MaterializeVhsAnalyticSignal(real, imaginary)
                : [];
        }
        else
        {
            if (!includeDemodRawOutput && vhsWorkspaceComplexAnalyticReady)
            {
                demodRaw = vhsRealFftWorkspace!.RawEnvelope;
                _fmDemodulation.DemodulateAnalytic(
                    analytic!.AsSpan(0, inputLength),
                    fmDemodulatorMode,
                    demodRaw);
            }
            else
            {
                demodRaw = _fmDemodulation.DemodulateAnalytic(analytic!, fmDemodulatorMode);
            }

            _fmDemodulation.ApplyDiffDemodRepairIfPresent(
                demodRaw,
                analytic!,
                diffDemodRepair,
                fmDemodulatorMode,
                vhsRealFftWorkspace?.DiffedAnalytic,
                vhsWorkspaceComplexAnalyticReady
                    ? vhsRealFftWorkspace!.Real
                    : null);
            analyticOutput = includeAnalyticOutput
                ? vhsWorkspaceComplexAnalyticReady
                    ? analytic!.AsSpan(0, inputLength).ToArray()
                    : analytic!
                : [];
        }

        return new FmSamples(demodRaw, demodRawFloat32, analyticOutput);
    }
}
