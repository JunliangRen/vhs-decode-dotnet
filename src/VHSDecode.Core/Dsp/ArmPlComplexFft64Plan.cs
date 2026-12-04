using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static VHSDecode.Core.Dsp.ArmPlFftRuntime;

namespace VHSDecode.Core.Dsp;

internal sealed unsafe class ArmPlComplexFft64Plan : IComplexFft64Plan
{
    private static readonly Lazy<string?> UnavailableReason = new(Probe);
    private readonly Workspace _workspace;

    public int Length { get; }

    internal static bool IsAvailable() => UnavailableReason.Value is null;

    internal static void RequireAvailable()
    {
        if (UnavailableReason.Value is { } reason)
        {
            throw new PlatformNotSupportedException($"The explicit 'armpl-fast' complex FFT is unavailable: {reason}");
        }
    }

    internal ArmPlComplexFft64Plan(int length)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 2);
        Length = length;
        _workspace = new Workspace(GetLibrary(), length);
    }

    public void Forward(ReadOnlySpan<Complex> input, Span<Complex> output)
        => Transform(input, output, inverse: false);

    public void Inverse(ReadOnlySpan<Complex> input, Span<Complex> output)
        => Transform(input, output, inverse: true);

    public void Dispose() => _workspace.Dispose();

    private void Transform(ReadOnlySpan<Complex> input, Span<Complex> output, bool inverse)
    {
        ObjectDisposedException.ThrowIf(_workspace.IsClosed, this);
        ArgumentOutOfRangeException.ThrowIfNotEqual(input.Length, Length, nameof(input));
        ArgumentOutOfRangeException.ThrowIfLessThan(output.Length, Length, nameof(output));
        Span<Complex> destination = output[..Length];
        if (input.Overlaps(destination, out int offset) && offset != 0)
        {
            throw new ArgumentException("Complex FFT input and output may be identical but must not partially overlap.", nameof(output));
        }

        bool acquired = false;
        try
        {
            _workspace.DangerousAddRef(ref acquired);
            var scratch = new Span<Complex>(_workspace.Buffer, Length);
            input.CopyTo(scratch);
            _workspace.Execute(inverse);
            if (inverse)
            {
                ScaleInverse(MemoryMarshal.Cast<Complex, double>(scratch),
                    MemoryMarshal.Cast<Complex, double>(destination));
            }
            else
            {
                scratch.CopyTo(destination);
            }
        }
        finally
        {
            if (acquired)
            {
                _workspace.DangerousRelease();
            }
        }
    }

    private void ScaleInverse(ReadOnlySpan<double> samples, Span<double> output)
    {
        double scale = 1.0 / Length;
        var scaleVector = new Vector<double>(scale);
        int index = 0;
        for (; index <= samples.Length - Vector<double>.Count; index += Vector<double>.Count)
        {
            (new Vector<double>(samples[index..]) * scaleVector).CopyTo(output[index..]);
        }

        for (; index < samples.Length; index++)
        {
            output[index] = samples[index] * scale;
        }
    }

    private static string? Probe()
    {
        if (!ArmPlFftRuntime.IsSupported)
        {
            return "ArmPL requires native Linux or Windows ARM64.";
        }

        try
        {
            const int length = 32 * 1024;
            using var plan = new ArmPlComplexFft64Plan(length);
            var impulse = new Complex[length];
            var sample = new Complex(1, -2);
            impulse[0] = sample;
            plan.Forward(impulse, impulse);
            bool forwardMatches = Complex.Abs(impulse[^1] - sample) <= 1e-12;
            plan.Inverse(impulse, impulse);
            return forwardMatches && Complex.Abs(impulse[0] - sample) <= 1e-12
                && Complex.Abs(impulse[^1]) <= 1e-12
                ? null
                : "ArmPL failed the complex FFT self-test.";
        }
        catch (Exception error) when (error is EntryPointNotFoundException or InvalidOperationException
            or PlatformNotSupportedException)
        {
            return error.Message;
        }
    }

    private sealed class Workspace : SafeHandleZeroOrMinusOneIsInvalid
    {
        private const int ForwardDirection = -1;
        private const int InverseDirection = 1;
        private readonly Library _api;
        private readonly nint _forward;
        private readonly nint _inverse;

        internal Workspace(Library api, int length) : base(ownsHandle: true)
        {
            _api = api;
            var createPlan = api.RequireComplexPlanner();
            SetHandle((nint)api.Allocate((nuint)length * (nuint)sizeof(Complex)));
            if (IsInvalid)
            {
                throw new InvalidOperationException("ArmPL could not allocate a complex FFT workspace.");
            }

            lock (PlannerLock)
            {
                _forward = createPlan(length, Buffer, Buffer, ForwardDirection, Estimate);
                _inverse = createPlan(length, Buffer, Buffer, InverseDirection, Estimate);
            }

            if (_forward == 0 || _inverse == 0)
            {
                Dispose();
                throw new InvalidOperationException($"ArmPL could not create complex FFT plans for {length} samples.");
            }
        }

        internal Complex* Buffer => (Complex*)handle;

        internal void Execute(bool inverse) => _api.Execute(inverse ? _inverse : _forward);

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
