using System.Runtime.InteropServices;

namespace VHSDecode.Core.Dsp.CudaFast;

// The caller roots a context until the synchronous native call has completed.
internal class CudaFastRfCallbacks(CudaFastRfReadContext reader)
{
    internal static readonly CudaFastReadCallback Read = ReadSamples;
    internal static readonly CudaFastCancelCallback Cancel = IsCancelled;

    internal CudaFastRfReadContext Reader { get; } = reader;

    protected virtual void CaptureReadFailure(Exception exception)
        => Reader.CaptureFailure(exception);

    protected static CudaFastRfCallbacks GetContext(nint userData)
        => (CudaFastRfCallbacks)(GCHandle.FromIntPtr(userData).Target
            ?? throw new InvalidOperationException("CUDA-fast RF callback context was released."));

    private static nuint ReadSamples(
        nint userData,
        nint destination,
        ulong sampleOffset,
        nuint sampleCount)
    {
        CudaFastRfCallbacks context = GetContext(userData);
        try
        {
            return context.Reader.Read(destination, sampleOffset, sampleCount);
        }
        catch (Exception ex)
        {
            context.CaptureReadFailure(ex);
            return 0;
        }
    }

    private static int IsCancelled(nint userData)
        => GetContext(userData).Reader.IsCancellationRequested ? 1 : 0;
}

internal ref struct CudaFastRfCallbackLease(CudaFastRfCallbacks callbacks)
{
    private GCHandle _handle = GCHandle.Alloc(callbacks);

    internal readonly nint UserData => GCHandle.ToIntPtr(_handle);

    public void Dispose() => _handle.Free();
}
