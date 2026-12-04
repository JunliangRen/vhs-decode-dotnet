using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Rf;
using Xunit;

namespace VHSDecode.Tests;

public sealed class CudaFastHostLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BridgeCandidatesKeepOverrideFirstAndDeduplicateDefaults(bool useDirectory)
    {
        string appDirectory = Path.GetTempPath();
        string specified = useDirectory
            ? appDirectory
            : Path.Combine(appDirectory, "cuda-host-custom.dll");
        string appDefault = Path.Combine(appDirectory, CudaFastNativeRuntime.NativeLibraryName);
        string assemblyDirectory = Path.Combine(appDirectory, "cuda-host-managed");
        string assemblyDefault = Path.Combine(assemblyDirectory, CudaFastNativeRuntime.NativeLibraryName);

        IReadOnlyList<string> paths = CudaFastRuntimePaths.BuildBridgeCandidates(
            specified,
            appDirectory,
            assemblyDirectory);

        if (useDirectory)
        {
            Assert.Equal([appDefault, assemblyDefault], paths);
        }
        else
        {
            Assert.Equal([specified, appDefault, assemblyDefault], paths);
        }
    }

    [Fact]
    public unsafe void RfCallbackReadsOnlyWithinTheRebasedInputWindow()
    {
        string input = Path.GetTempFileName();
        try
        {
            var loader = new FakeRfLoader((sample, count)
                => Enumerable.Range(checked((int)sample), count).Select(value => (double)value).ToArray());
            using var reader = new CudaFastRfReadContext(loader, input, 120, 5, CancellationToken.None);
            using var lease = new CudaFastRfCallbackLease(new CudaFastRfCallbacks(reader));
            Span<float> destination = stackalloc float[5];
            destination.Fill(-1);

            fixed (float* pointer = destination)
            {
                Assert.Equal((nuint)2, CudaFastRfCallbacks.Read(lease.UserData, (nint)pointer, 3, 5));
                Assert.Equal((nuint)0, CudaFastRfCallbacks.Read(lease.UserData, (nint)pointer, 5, 1));
            }

            Assert.Equal([123f, 124f, -1f, -1f, -1f], destination.ToArray());
            reader.ThrowIfFailed();
        }
        finally
        {
            File.Delete(input);
        }
    }

    [Fact]
    public unsafe void FileRfCallbackReturnsZeroAndPreservesOriginalReadFailure()
    {
        string input = Path.GetTempFileName();
        try
        {
            var failure = new IOException("RF source failed");
            var loader = new FakeRfLoader((_, _) => throw failure);
            using var reader = new CudaFastRfReadContext(loader, input, 0, 3, CancellationToken.None);
            using var lease = new CudaFastRfCallbackLease(new CudaFastRfCallbacks(reader));
            float destination = 0;

            Assert.Equal((nuint)0, CudaFastRfCallbacks.Read(lease.UserData, (nint)(&destination), 0, 1));
            Assert.Same(failure, Assert.Throws<IOException>(reader.ThrowIfFailed));
        }
        finally
        {
            File.Delete(input);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviewRethrowsTheFirstCallbackFailureAndCanReuseItsNativeSession(bool readFirst)
    {
        string input = Path.GetTempFileName();
        try
        {
            var readFailure = new IOException("RF source failed");
            var writeFailure = new IOException("H.264 destination failed");
            bool recovering = false;
            var loader = new FakeRfLoader((_, _) => recovering ? [23] : throw readFailure);
            var native = new FakePreviewNative(configuration =>
            {
                if (recovering)
                {
                    Assert.Equal(1u, ReadOne(configuration));
                    Assert.Equal(0, WriteOne(configuration));
                }
                else if (readFirst)
                {
                    Assert.Equal(0u, ReadOne(configuration));
                    Assert.Equal(-1, WriteOne(configuration));
                }
                else
                {
                    Assert.Equal(-1, WriteOne(configuration));
                    Assert.Equal(0u, ReadOne(configuration));
                }

                return new CudaFastPreviewNativeResult(1, 1, 1, 0);
            });
            using var session = CreatePreview(input, loader, native);
            using var failedDestination = new FailingDestination(writeFailure);

            IOException failure = Assert.Throws<IOException>(() => session.DecodeWindow(
                0, 1, failedDestination, CancellationToken.None));
            Assert.Same(readFirst ? readFailure : writeFailure, failure);

            recovering = true;
            using var destination = new MemoryStream();
            Assert.Equal(1u, session.DecodeWindow(0, 1, destination, CancellationToken.None).FramesEncoded);
            Assert.Equal(new byte[] { 0x65 }, destination.ToArray());
        }
        finally
        {
            File.Delete(input);
        }
    }

    [Fact]
    public void NativePreviewFailureKeepsPrecedenceWhenTheNativeCallDoesNotReturnNormally()
    {
        string input = Path.GetTempFileName();
        try
        {
            var nativeFailure = new InvalidOperationException("Native backend failed");
            var loader = new FakeRfLoader((_, _) => throw new IOException("RF source failed"));
            var native = new FakePreviewNative(configuration =>
            {
                Assert.Equal(0u, ReadOne(configuration));
                throw nativeFailure;
            });
            using var session = CreatePreview(input, loader, native);
            using var destination = new MemoryStream();
            Assert.Same(nativeFailure, Assert.Throws<InvalidOperationException>(
                () => session.DecodeWindow(0, 1, destination, CancellationToken.None)));
        }
        finally
        {
            File.Delete(input);
        }
    }

    [Fact]
    public void PreviewCancellationAndDisposalPreserveNativeAndManagedOwnership()
    {
        string input = Path.GetTempFileName();
        try
        {
            var disposeOrder = new List<string>();
            using var cancelled = new CancellationTokenSource();
            var loader = new FakeRfLoader((_, _) => [19], () => disposeOrder.Add("source"));
            var native = new FakePreviewNative(configuration =>
            {
                Assert.Equal(0, configuration.CancelCallback(configuration.UserData));
                cancelled.Cancel();
                Assert.Equal(1, configuration.CancelCallback(configuration.UserData));
                return new CudaFastPreviewNativeResult(0, 0, 0, 0);
            }, () => disposeOrder.Add("native"));
            using var session = CreatePreview(input, loader, native);
            using var destination = new MemoryStream();

            OperationCanceledException failure = Assert.Throws<OperationCanceledException>(
                () => session.DecodeWindow(0, 1, destination, cancelled.Token));
            Assert.Equal(cancelled.Token, failure.CancellationToken);
            Assert.Empty(disposeOrder);

            session.Dispose();
            session.Dispose();
            Assert.Equal(["native", "source"], disposeOrder);
            Assert.Throws<ObjectDisposedException>(
                () => session.DecodeWindow(0, 1, destination, CancellationToken.None));
        }
        finally
        {
            File.Delete(input);
        }
    }

    private static CudaFastPreviewDecodeSession CreatePreview(
        string input, IRfSampleLoader loader, ICudaFastPreviewNativeSession native)
        => new(input, 8, loader, native,
            new CudaFastRuntimeInfo(CudaFastNativeRuntime.AbiVersion, 0, 8, 9, 1, 0, 0, "test"));

    private static unsafe uint ReadOne(CudaFastPreviewWindowConfiguration configuration)
    {
        float value = 0;
        return checked((uint)configuration.ReadCallback(configuration.UserData, (nint)(&value), 0, 1));
    }

    private static unsafe int WriteOne(CudaFastPreviewWindowConfiguration configuration)
    {
        byte value = 0x65;
        return configuration.BitstreamCallback(configuration.UserData, (nint)(&value), 1);
    }

    private sealed class FakeRfLoader(Func<long, int, double[]?> read, Action? dispose = null)
        : IRfSampleLoader, IDisposable
    {
        public double[]? Read(Stream stream, long sample, int readLength) => read(sample, readLength);

        public void Dispose() => dispose?.Invoke();
    }

    private sealed class FakePreviewNative(
        Func<CudaFastPreviewWindowConfiguration, CudaFastPreviewNativeResult> run,
        Action? dispose = null) : ICudaFastPreviewNativeSession
    {
        public CudaFastPreviewNativeResult DecodeWindow(CudaFastPreviewWindowConfiguration configuration)
            => run(configuration);

        public void Dispose() => dispose?.Invoke();
    }

    private sealed class FailingDestination(IOException failure) : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer) => throw failure;
    }
}
