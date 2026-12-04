using System.Numerics;

namespace VHSDecode.Core.Dsp;

// A workspace owns its plan for one length N. Forward writes N/2+1 complex bins
// (DC through Nyquist). Inverse writes N real samples, scaled by 1/N. Array
// destinations may be larger; any tail belongs to the caller.
internal interface IVhsRealFftPlan : IDisposable
{
    void Forward(ReadOnlySpan<double> input, Complex[] output);

    // The caller relinquishes the input contents for this transform.
    void ForwardOwned(double[] input, Complex[] output);

    void Inverse(ReadOnlySpan<Complex> input, double[] output);
}

internal static class VhsRealFftPlans
{
    internal static IVhsRealFftPlan CreateManaged(int length) => new ManagedPlan(length);

    internal static IVhsRealFftPlan CreateIpp(int length) => new IppPlan(length);

    internal static Func<int, IVhsRealFftPlan>? GetNativePlanFactory(DspBackend backend)
        => backend switch
        {
            DspBackend.IppFast => CreateIpp,
            DspBackend.VdspFast => static length => new VdspVhsRealFftPlan(length),
            DspBackend.ArmPlFast => static length => new ArmPlVhsRealFftPlan(length),
            _ => null
        };

    private sealed class ManagedPlan(int length) : IVhsRealFftPlan
    {
        public void Forward(ReadOnlySpan<double> input, Complex[] output)
        {
            ArgumentOutOfRangeException.ThrowIfNotEqual(input.Length, length, nameof(input));
            PocketFftReal.Forward(input, output);
        }

        public void ForwardOwned(double[] input, Complex[] output)
        {
            ArgumentOutOfRangeException.ThrowIfNotEqual(input.Length, length, nameof(input));
            PocketFftReal.ForwardOwned(input, output);
        }

        public void Inverse(ReadOnlySpan<Complex> input, double[] output)
            => PocketFftReal.Inverse(input, length, output);

        // PocketFFT owns its process-wide cache and rents scratch per transform.
        public void Dispose() { }
    }

    private sealed class IppPlan(int length) : IVhsRealFftPlan
    {
        private readonly IppRealFft _fft = new(length);

        public void Forward(ReadOnlySpan<double> input, Complex[] output) => _fft.Forward(input, output);

        public void ForwardOwned(double[] input, Complex[] output) => _fft.Forward(input, output);

        public void Inverse(ReadOnlySpan<Complex> input, double[] output) => _fft.Inverse(input, output);

        public void Dispose() => _fft.Dispose();
    }
}
