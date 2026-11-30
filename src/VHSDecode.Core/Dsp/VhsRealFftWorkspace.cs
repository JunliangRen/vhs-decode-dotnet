using System.Numerics;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Dsp.Ipp;

namespace VHSDecode.Core.Dsp;

// Exclusively leased to one in-flight RF block; the injected CUDA context is borrowed.
internal sealed class VhsRealFftWorkspace : IDisposable
{
    private readonly IVhsCudaRealFft? _cudaFft;
    private readonly IVhsRealFftPlan? _fftPlan;
    private readonly IVhsRealFftPlan? _companionFftPlan;
    private readonly bool _useIppComplexMultiply;
    private Complex[]? _first;
    private Complex[]? _second;
    private Complex[]? _third;
    private Complex[]? _hilbertHalf;
    private Complex[]? _diffedAnalytic;
    private Complex[]? _fullAnalytic;
    private Complex[]? _rfFilteredSpectrum;
    private double[]? _real;
    private double[]? _imaginary;
    private double[]? _rawEnvelope;

    public VhsRealFftWorkspace(
        int realLength,
        DspBackend dspBackend,
        Func<int, IVhsRealFftPlan> createFftPlan,
        bool useCompanionPlan,
        ApproxProvider? approxProvider,
        IVhsCudaRealFft? cudaFft)
    {
        if (cudaFft is not null && cudaFft.RealLength != realLength)
        {
            throw new InvalidOperationException("VHS Current CUDA FFT does not support this RF block length.");
        }

        _cudaFft = cudaFft;
        _useIppComplexMultiply = dspBackend == DspBackend.IppFast;
        RealLength = realLength;
        SpectrumLength = (realLength / 2) + 1;
        if (dspBackend != DspBackend.ApproxFast)
        {
            _first = new Complex[SpectrumLength];
            _second = new Complex[SpectrumLength];
            _third = new Complex[SpectrumLength];
            _hilbertHalf = new Complex[SpectrumLength];
            _diffedAnalytic = new Complex[realLength];
            _fullAnalytic = new Complex[realLength];
            _real = new double[realLength];
            _imaginary = new double[realLength];
            _rawEnvelope = new double[realLength];
            if (cudaFft is null)
            {
                _fftPlan = createFftPlan(realLength);
            }

            try
            {
                // Parallel transforms need independently disposable plans from the same factory.
                if (useCompanionPlan)
                {
                    _companionFftPlan = createFftPlan(realLength);
                }
            }
            catch (InvalidOperationException)
            {
                // An unavailable companion leaves the primary inverse executable in serial.
            }
            catch
            {
                _fftPlan?.Dispose();
                throw;
            }
        }
        else
        {
            Approx = new VhsApproxFftWorkspace(realLength, approxProvider ?? ApproxProvider.Managed);
        }
    }

    public int RealLength { get; }

    public int SpectrumLength { get; }

    public Complex[] First =>
        _first ??= new Complex[SpectrumLength];

    public Complex[] Second =>
        _second ??= new Complex[SpectrumLength];

    public Complex[] Third =>
        _third ??= new Complex[SpectrumLength];

    public Complex[] HilbertHalf =>
        _hilbertHalf ??= new Complex[SpectrumLength];

    public Complex[] DiffedAnalytic
    {
        get => _diffedAnalytic ??= new Complex[RealLength];
        private set => _diffedAnalytic = value;
    }

    public Complex[] FullAnalytic
    {
        get => _fullAnalytic ??= new Complex[RealLength];
        private set => _fullAnalytic = value;
    }

    public Complex[] RfFilteredSpectrum =>
        _rfFilteredSpectrum ??= new Complex[RealLength];

    public double[] Real => _real ??= new double[RealLength];

    public double[] Imaginary => _imaginary ??= new double[RealLength];

    public double[] RawEnvelope =>
        _rawEnvelope ??= new double[RealLength];

    public VhsApproxFftWorkspace? Approx { get; }

    public bool CanParallelizeIppInverseStaging => _companionFftPlan is not null;

    public void Forward(ReadOnlySpan<double> input, Complex[] output)
    {
        if (_cudaFft is not null)
        {
            _cudaFft.Forward(input, output.AsSpan(0, SpectrumLength));
            return;
        }

        if (Approx is not null)
        {
            Approx.Forward(input, output);
            return;
        }

        _fftPlan!.Forward(input, output);
    }

    public void ForwardOwned(double[] input, Complex[] output)
    {
        if (_cudaFft is not null)
        {
            _cudaFft.Forward(input, output.AsSpan(0, SpectrumLength));
            return;
        }

        if (Approx is not null)
        {
            Approx.Forward(input, output);
            return;
        }

        _fftPlan!.ForwardOwned(input, output);
    }

    public void Inverse(ReadOnlySpan<Complex> input, double[] output)
    {
        if (_cudaFft is not null)
        {
            _cudaFft.Inverse(input[..SpectrumLength], output.AsSpan(0, RealLength));
            return;
        }

        if (Approx is not null)
        {
            Approx.Inverse(input, output);
            return;
        }

        _fftPlan!.Inverse(input, output);
    }

    public void CompleteNumpyAnalyticInverse(int inputLength)
    {
        if (inputLength != RealLength)
        {
            throw new ArgumentException(
                "Analytic FFT input length does not match the workspace length.",
                nameof(inputLength));
        }

        Complex[] spectrum = DiffedAnalytic;
        Complex[] scratch = FullAnalytic;
        Complex[] transformed = PocketFftComplex.InverseOwned(
            spectrum,
            scratch);
        FullAnalytic = transformed;
        DiffedAnalytic = ReferenceEquals(transformed, spectrum)
            ? scratch
            : spectrum;
    }

    public void InverseCompanion(
        ReadOnlySpan<Complex> input,
        double[] output)
    {
        IVhsRealFftPlan companion = _companionFftPlan
            ?? throw new InvalidOperationException(
                "A companion IPP FFT plan was not configured for this workspace.");
        companion.Inverse(input, output);
    }

    public void Multiply(
        ReadOnlySpan<Complex> left,
        ReadOnlySpan<Complex> right,
        Span<Complex> output)
    {
        if (Approx is not null)
        {
            VhsApproxFftWorkspace.Multiply(left, right, output);
            return;
        }

        if (!_useIppComplexMultiply)
        {
            NumpyComplexMultiply.Apply(left, right, output);
            return;
        }

        IppComplex64Vector.Multiply(left, right, output);
    }

    public void WidenApproxTimeDomain(
        ReadOnlySpan<float> input,
        Span<double> output)
    {
        if (input.Length != RealLength || output.Length < RealLength)
        {
            throw new ArgumentException(
                "Approx time-domain buffers must match the workspace length.");
        }

        RfSamplePrecision.Widen(input, output[..RealLength]);
    }

    public void NarrowTimeDomain(
        ReadOnlySpan<double> input,
        Span<float> output)
    {
        if (input.Length < RealLength || output.Length != RealLength)
        {
            throw new ArgumentException(
                "Time-domain buffers must match the workspace length.");
        }

        RfSamplePrecision.Narrow(input[..RealLength], output);
    }

    public void Dispose()
    {
        try
        {
            _companionFftPlan?.Dispose();
        }
        finally
        {
            try
            {
                _fftPlan?.Dispose();
            }
            finally
            {
                Approx?.Dispose();
            }
        }
    }
}
