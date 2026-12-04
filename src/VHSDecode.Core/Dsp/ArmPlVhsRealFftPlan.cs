using System.Numerics;
using Microsoft.Win32.SafeHandles;
using static VHSDecode.Core.Dsp.ArmPlFftRuntime;

namespace VHSDecode.Core.Dsp;

// The serial LP64 ArmPL library provides the double-precision FFTW interface.
internal sealed unsafe class ArmPlVhsRealFftPlan : IVhsRealFftPlan
{
    private readonly Workspace _workspace;
    private readonly int _length;
    private readonly int _bins;

    internal static bool IsSupported => ArmPlFftRuntime.IsSupported;

    internal static bool IsAvailable() => ArmPlFftRuntime.IsAvailable();

    internal static void RequireAvailable() => _ = GetLibrary();

    internal ArmPlVhsRealFftPlan(int length) : this(length, GetLibrary()) { }

    internal ArmPlVhsRealFftPlan(int length, Library api)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 2);
        _length = length;
        _bins = length / 2 + 1;
        _workspace = new Workspace(api, length, _bins);
    }

    public void Forward(ReadOnlySpan<double> input, Complex[] output)
    {
        ObjectDisposedException.ThrowIf(_workspace.IsClosed, this);
        ArgumentOutOfRangeException.ThrowIfNotEqual(input.Length, _length, nameof(input));
        ArgumentOutOfRangeException.ThrowIfLessThan(output.Length, _bins, nameof(output));
        double* buffer = _workspace.Buffer;
        input.CopyTo(new Span<double>(buffer, _length));
        _workspace.Forward();
        new ReadOnlySpan<Complex>(buffer, _bins).CopyTo(output);
        output[0] = new Complex(output[0].Real, 0);
        if ((_length & 1) == 0)
        {
            output[_bins - 1] = new Complex(output[_bins - 1].Real, 0);
        }

        GC.KeepAlive(_workspace);
    }

    public void ForwardOwned(double[] input, Complex[] output) => Forward(input, output);

    public void Inverse(ReadOnlySpan<Complex> input, double[] output)
    {
        ObjectDisposedException.ThrowIf(_workspace.IsClosed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(input.Length, _bins, nameof(input));
        ArgumentOutOfRangeException.ThrowIfLessThan(output.Length, _length, nameof(output));
        double* buffer = _workspace.Buffer;
        input[.._bins].CopyTo(new Span<Complex>(buffer, _bins));
        buffer[1] = 0;
        if ((_length & 1) == 0)
        {
            buffer[2 * _bins - 1] = 0;
        }

        _workspace.Inverse();
        var samples = new ReadOnlySpan<double>(buffer, _length);
        double scale = 1.0 / _length;
        var scaleVector = new Vector<double>(scale);
        int index = 0;
        for (; index <= _length - Vector<double>.Count; index += Vector<double>.Count)
        {
            (new Vector<double>(samples[index..]) * scaleVector).CopyTo(output.AsSpan(index));
        }

        for (; index < _length; index++)
        {
            output[index] = samples[index] * scale;
        }

        GC.KeepAlive(_workspace);
    }

    public void Dispose() => _workspace.Dispose();

    private sealed class Workspace : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly Library _api;
        private readonly nint _forward;
        private readonly nint _inverse;

        internal Workspace(Library api, int length, int bins) : base(ownsHandle: true)
        {
            _api = api;
            SetHandle((nint)api.Allocate((nuint)bins * 2 * sizeof(double)));
            if (IsInvalid)
            {
                throw new InvalidOperationException("ArmPL could not allocate an FFT workspace.");
            }

            // FFTW planning and destruction are serialized. Each RF worker executes its own plans.
            lock (PlannerLock)
            {
                _forward = api.PlanForward(length, Buffer, Buffer, Estimate);
                _inverse = api.PlanInverse(length, Buffer, Buffer, Estimate);
            }

            if (_forward == 0 || _inverse == 0)
            {
                Dispose();
                throw new InvalidOperationException($"ArmPL could not create real FFT plans for {length} samples.");
            }
        }

        internal double* Buffer => (double*)handle;

        internal void Forward() => _api.Execute(_forward);

        internal void Inverse() => _api.Execute(_inverse);

        protected override bool ReleaseHandle()
        {
            lock (PlannerLock)
            {
                if (_forward != 0)
                {
                    _api.Destroy(_forward);
                }

                if (_inverse != 0)
                {
                    _api.Destroy(_inverse);
                }

                _api.Free(Buffer);
            }

            return true;
        }
    }
}
