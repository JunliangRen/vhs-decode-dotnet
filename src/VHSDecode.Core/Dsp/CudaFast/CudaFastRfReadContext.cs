using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using VHSDecode.Core.Rf;

namespace VHSDecode.Core.Dsp.CudaFast;

internal sealed class CudaFastRfReadContext : IDisposable
{
    private const int MaximumManagedReadSamples = 1024 * 1024;

    private readonly IRfSampleLoader _loader;
    private readonly FileStream _input;
    private readonly long _sourceStart;
    private readonly long _sampleCount;
    private readonly CancellationToken _cancellationToken;
    private readonly CudaFastInputSampleFormat _inputSampleFormat;
    private readonly bool _useDirectFloat32Input;
    private readonly object _gate = new();
    private float[] _floatSamples = Array.Empty<float>();
    private ExceptionDispatchInfo? _failure;

    internal CudaFastRfReadContext(
        IRfSampleLoader loader,
        string inputPath,
        long sourceStart,
        long sampleCount,
        CancellationToken cancellationToken)
    {
        _loader = loader ?? throw new ArgumentNullException(nameof(loader));
        _sourceStart = sourceStart;
        _sampleCount = sampleCount;
        _cancellationToken = cancellationToken;
        bool forceLegacyInput = string.Equals(
            Environment.GetEnvironmentVariable(
                "VHSDECODE_CUDA_FAST_FORCE_LEGACY_INPUT"),
            "1",
            StringComparison.Ordinal);
        bool forceFloat32Input = string.Equals(
            Environment.GetEnvironmentVariable(
                "VHSDECODE_CUDA_FAST_FORCE_FP32_INPUT"),
            "1",
            StringComparison.Ordinal);
        _inputSampleFormat = !forceLegacyInput
            && !forceFloat32Input
            && loader is IInt16RfSampleLoader
                ? CudaFastInputSampleFormat.Int16
                : CudaFastInputSampleFormat.Float32;
        _useDirectFloat32Input = !forceLegacyInput;
        _input = new FileStream(
            inputPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1,
            FileOptions.SequentialScan);
    }

    internal bool IsCancellationRequested => _cancellationToken.IsCancellationRequested;

    internal CudaFastInputSampleFormat InputSampleFormat => _inputSampleFormat;

    internal unsafe nuint Read(nint destination, ulong sampleOffset, nuint sampleCount)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (sampleOffset >= checked((ulong)_sampleCount) || sampleCount == 0)
        {
            return 0;
        }

        ulong allowed = Math.Min(
            checked((ulong)sampleCount),
            checked((ulong)_sampleCount) - sampleOffset);
        ulong written = 0;
        lock (_gate)
        {
            while (written < allowed)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                int count = checked((int)Math.Min(
                    (ulong)MaximumManagedReadSamples,
                    allowed - written));
                long absoluteSample = checked(
                    _sourceStart + (long)sampleOffset + (long)written);
                if (_inputSampleFormat == CudaFastInputSampleFormat.Int16)
                {
                    var directDestination = new Span<short>(
                        (void*)(destination + checked((nint)(written * sizeof(short)))),
                        count);
                    int directRead = CudaFastRfInput.ReadInt16WithFallback(
                        _loader,
                        _input,
                        absoluteSample,
                        directDestination);

                    written += checked((uint)directRead);
                    if (directRead < count)
                    {
                        break;
                    }

                    continue;
                }

                if (_useDirectFloat32Input
                    && _loader is IFloat32RfSampleLoader float32Loader)
                {
                    var directDestination = new Span<float>(
                        (void*)(destination + checked((nint)(written * sizeof(float)))),
                        count);
                    if (float32Loader.TryReadFloat32(
                            _input,
                            absoluteSample,
                            directDestination,
                            out int directRead))
                    {
                        if ((uint)directRead > (uint)count)
                        {
                            throw new IOException(
                                $"The FP32 RF loader returned {directRead} samples for a {count}-sample request.");
                        }

                        written += checked((uint)directRead);
                        if (directRead < count)
                        {
                            break;
                        }

                        continue;
                    }
                }

                double[]? samples = _loader is IReusableRfSampleLoader reusable
                    ? reusable.ReadReusable(_input, absoluteSample, count)
                    : _loader.Read(_input, absoluteSample, count);
                if (samples is null || samples.Length < count)
                {
                    if (samples is not null && _loader is IReusableRfSampleLoader partialReusable)
                    {
                        partialReusable.ReturnReusable(samples);
                    }

                    break;
                }

                try
                {
                    if (_floatSamples.Length < count)
                    {
                        _floatSamples = GC.AllocateUninitializedArray<float>(count);
                    }
                    for (int index = 0; index < count; index++)
                    {
                        _floatSamples[index] = checked((float)samples[index]);
                    }
                    Marshal.Copy(
                        _floatSamples,
                        0,
                        destination + checked((nint)(written * sizeof(float))),
                        count);
                }
                finally
                {
                    if (_loader is IReusableRfSampleLoader reusableOwner)
                    {
                        reusableOwner.ReturnReusable(samples);
                    }
                }

                written += checked((uint)count);
            }
        }

        return checked((nuint)written);
    }

    internal void CaptureFailure(Exception exception)
    {
        lock (_gate)
        {
            _failure ??= ExceptionDispatchInfo.Capture(exception);
        }
    }

    internal void ThrowIfFailed() => _failure?.Throw();

    public void Dispose() => _input.Dispose();
}
