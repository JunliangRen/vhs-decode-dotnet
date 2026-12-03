using System.Runtime.ExceptionServices;
using VHSDecode.Core.Rf;

namespace VHSDecode.Core.Dsp.CudaFast;

internal sealed class CudaFastPreviewDecodeSession : IDisposable
{
    private const int DeviceId = 0;

    // A two-second 40 MSPS PCM16 preview window carries preroll and batch
    // overscan across the following seek. Keep that bounded overlap in memory.
    internal const int FastContainerRewindSize = 32 * 1024 * 1024;

    private readonly string _inputPath;
    private readonly long _totalSourceSamples;
    private readonly IRfSampleLoader _loader;
    private readonly ICudaFastPreviewNativeSession _nativeSession;
    private readonly object _gate = new();
    private bool _disposed;

    internal CudaFastPreviewDecodeSession(
        string inputPath,
        long totalSourceSamples,
        IRfSampleLoader loader,
        ICudaFastPreviewNativeSession nativeSession,
        CudaFastRuntimeInfo runtimeInfo)
    {
        _inputPath = inputPath;
        _totalSourceSamples = totalSourceSamples;
        _loader = loader;
        _nativeSession = nativeSession;
        RuntimeInfo = runtimeInfo;
    }

    internal CudaFastRuntimeInfo RuntimeInfo { get; }

    internal static CudaFastPreviewDecodeSession Create(
        string inputPath,
        long totalSourceSamples,
        string system,
        string tapeSpeed,
        int width,
        int height,
        double outputFramesPerSecond,
        int constantQp,
        int gopLength,
        TextWriter diagnosticOutput,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalSourceSamples);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegative(constantQp);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(constantQp, 51);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gopLength);
        ArgumentNullException.ThrowIfNull(diagnosticOutput);

        (uint frameRateNumerator, uint frameRateDenominator) =
            Math.Abs(outputFramesPerSecond - 50.0) < 1e-9
                ? (50U, 1U)
                : Math.Abs(outputFramesPerSecond - (60_000.0 / 1_001.0)) < 1e-9
                    ? (60_000U, 1_001U)
                    : throw new NotSupportedException(
                        $"CUDA-fast preview does not support {outputFramesPerSecond:R} output FPS.");

        IRfSampleLoader? loader = null;
        ICudaFastPreviewNativeSession? nativeSession = null;
        try
        {
            ICudaFastPreviewNativeRuntime runtime = CudaFastNativeRuntime.RequirePreviewAvailable(
                diagnosticOutput,
                cancellationToken);
            CudaFastRuntimeInfo runtimeInfo = runtime.GetRuntimeInfo(DeviceId);
            nativeSession = runtime.CreatePreview(
                new CudaFastPreviewNativeConfiguration(
                    CudaFastDecodeRunner.ResolveProfile(system),
                    CudaFastDecodeRunner.ResolveTapeSpeed(tapeSpeed),
                    DeviceId,
                    SourceSampleRateMhz: 40.0,
                    DecodeSampleRateMhz: 20.0,
                    checked((uint)width),
                    checked((uint)height),
                    frameRateNumerator,
                    frameRateDenominator,
                    checked((uint)constantQp),
                    checked((uint)gopLength)));
            loader = CreatePreviewInputLoader(inputPath);
            return new CudaFastPreviewDecodeSession(
                inputPath,
                totalSourceSamples,
                loader,
                nativeSession,
                runtimeInfo);
        }
        catch
        {
            nativeSession?.Dispose();
            (loader as IDisposable)?.Dispose();
            throw;
        }
    }

    internal static IRfSampleLoader CreatePreviewInputLoader(string inputPath)
        => CudaFastRfInput.CreateInputLoader(
            inputPath,
            fastContainerSeeking: true,
            fastContainerRewindSize: FastContainerRewindSize);

    internal CudaFastPreviewNativeResult DecodeWindow(
        long targetSourceSample,
        int requestedOutputFrames,
        Stream h264Destination,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(targetSourceSample);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(
            targetSourceSample,
            _totalSourceSamples);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestedOutputFrames);
        ArgumentNullException.ThrowIfNull(h264Destination);
        if (!h264Destination.CanWrite)
        {
            throw new ArgumentException("The H.264 destination must be writable.", nameof(h264Destination));
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            using var reader = new CudaFastRfReadContext(
                _loader,
                _inputPath,
                sourceStart: 0,
                _totalSourceSamples,
                cancellationToken);
            var window = new WindowContext(reader, h264Destination, cancellationToken);
            using var callbackLease = new CudaFastRfCallbackLease(window);
            CudaFastPreviewNativeResult result = _nativeSession.DecodeWindow(
                new CudaFastPreviewWindowConfiguration(
                    reader.InputSampleFormat,
                    checked((ulong)_totalSourceSamples),
                    checked((ulong)targetSourceSample),
                    checked((uint)requestedOutputFrames),
                    CudaFastRfCallbacks.Read,
                    CudaFastRfCallbacks.Cancel,
                    WindowContext.WriteBitstream,
                    callbackLease.UserData));
            window.ThrowIfFailed();
            reader.ThrowIfFailed();
            cancellationToken.ThrowIfCancellationRequested();
            if (result.FramesEncoded != checked((uint)requestedOutputFrames))
            {
                throw new InvalidOperationException(
                    $"CUDA-fast preview encoded {result.FramesEncoded} frames; expected {requestedOutputFrames}.");
            }

            return result;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _nativeSession.Dispose();
            (_loader as IDisposable)?.Dispose();
        }
    }

    private sealed class WindowContext(
        CudaFastRfReadContext reader,
        Stream destination,
        CancellationToken cancellationToken) : CudaFastRfCallbacks(reader)
    {
        private ExceptionDispatchInfo? _failure;

        internal static readonly CudaFastBitstreamCallback WriteBitstream = BitstreamCallback;

        internal Stream Destination { get; } = destination;

        internal CancellationToken CancellationToken { get; } = cancellationToken;

        protected override void CaptureReadFailure(Exception exception)
        {
            CaptureFailure(exception);
            base.CaptureReadFailure(exception);
        }

        private static unsafe int BitstreamCallback(
            nint userData,
            nint data,
            nuint byteCount)
        {
            var context = (WindowContext)GetContext(userData);
            try
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (byteCount > int.MaxValue)
                {
                    throw new IOException(
                        $"NVENC returned an oversized {byteCount}-byte preview packet.");
                }
                context.Destination.Write(new ReadOnlySpan<byte>(
                    (void*)data,
                    checked((int)byteCount)));
                return 0;
            }
            catch (Exception ex)
            {
                context.CaptureFailure(ex);
                return -1;
            }
        }

        private void CaptureFailure(Exception exception)
            => Interlocked.CompareExchange(
                ref _failure,
                ExceptionDispatchInfo.Capture(exception),
                null);

        internal void ThrowIfFailed() => _failure?.Throw();
    }
}
