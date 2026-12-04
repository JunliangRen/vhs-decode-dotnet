using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VHSDecode.Core.Dsp;

internal static unsafe class VdspFftNative
{
    private const string Accelerate = "/System/Library/Frameworks/Accelerate.framework/Accelerate";
    private const int Radix2 = 0;

    internal const int ForwardDirection = 1;
    internal const int InverseDirection = -1;

    internal static FftSetup CreateSetup(nuint log2Length, int length)
    {
        FftSetup setup = CreateFftSetup(log2Length, Radix2);
        if (setup.IsInvalid)
        {
            setup.Dispose();
            throw new InvalidOperationException($"Accelerate could not create a vDSP FFT setup for {length} samples.");
        }

        return setup;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct SplitComplex(double* real, double* imaginary)
    {
        private readonly double* _real = real;
        private readonly double* _imaginary = imaginary;
    }

    internal sealed class FftSetup : SafeHandleZeroOrMinusOneIsInvalid
    {
        private FftSetup() : base(ownsHandle: true) { }

        protected override bool ReleaseHandle()
        {
            DestroyFftSetup(handle);
            return true;
        }
    }

    [DllImport(Accelerate, EntryPoint = "vDSP_create_fftsetupD")]
    private static extern FftSetup CreateFftSetup(nuint log2Length, int radix);

    [DllImport(Accelerate, EntryPoint = "vDSP_destroy_fftsetupD")]
    private static extern void DestroyFftSetup(nint setup);

    [DllImport(Accelerate, EntryPoint = "vDSP_fft_zripD")]
    internal static extern void TransformReal(
        FftSetup setup, SplitComplex* data, nint stride, nuint log2Length, int direction);

    [DllImport(Accelerate, EntryPoint = "vDSP_fft_zipD")]
    internal static extern void TransformComplex(
        FftSetup setup, SplitComplex* data, nint stride, nuint log2Length, int direction);

    [DllImport(Accelerate, EntryPoint = "vDSP_ctozD")]
    internal static extern void SplitInterleaved(
        double* input, nint inputStride, SplitComplex* output, nint outputStride, nuint count);

    [DllImport(Accelerate, EntryPoint = "vDSP_ztocD")]
    internal static extern void JoinInterleaved(
        SplitComplex* input, nint inputStride, double* output, nint outputStride, nuint count);

    [DllImport(Accelerate, EntryPoint = "vDSP_vsmulD")]
    internal static extern void MultiplyScalar(
        double* input, nint inputStride, double* scalar, double* output, nint outputStride, nuint count);
}
