namespace VHSDecode.Core.HiFi;

internal static class HiFiDecodedBlockTrimmer
{
    internal static HiFiDecodedBlock Trim(
        HiFiDecodedBlock decoded,
        HiFiDecodePlan plan,
        HiFiDecodeJob job)
    {
        ArgumentNullException.ThrowIfNull(decoded);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(job);
        if (decoded.Left.Length != decoded.Right.Length)
        {
            throw new InvalidDataException("HiFi decoded channel lengths do not match.");
        }

        int desiredLength = plan.CalculateFinalAudioLength(
            job.FramesRead,
            job.IsLastBlock,
            job.PlanInputSamples);
        int trimStart = job.IsLastBlock
            ? decoded.Left.Length
                - (desiredLength + plan.BlockOverlap.FinalAudioSamples)
            : Math.Max(
                0,
                checked((int)Math.Round(
                    (decoded.Left.Length - desiredLength) / 2.0,
                    MidpointRounding.ToEven)));
        if (desiredLength > decoded.Left.Length
            || trimStart < -decoded.Left.Length
            || (trimStart >= 0 && trimStart > decoded.Left.Length - desiredLength))
        {
            throw new InvalidDataException(
                $"HiFi block {job.BlockNumber} produced {decoded.Left.Length} samples, "
                + $"which cannot satisfy the Release 4.0 trim of {desiredLength} samples at {trimStart}.");
        }

        return decoded with
        {
            Left = CopyRelease40WorkerSlice(decoded.Left, trimStart, desiredLength),
            Right = CopyRelease40WorkerSlice(decoded.Right, trimStart, desiredLength)
        };
    }

    private static float[] CopyRelease40WorkerSlice(
        float[] source,
        int sourceOffset,
        int length)
    {
        if (sourceOffset >= 0)
        {
            return source.AsSpan(sourceOffset, length).ToArray();
        }

        // The Release 4.0 Numba worker indexes each sample separately. A negative
        // source offset therefore wraps through the array's tail before index zero.
        var destination = new float[length];
        int wrappedLength = Math.Min(-sourceOffset, length);
        source.AsSpan(source.Length + sourceOffset, wrappedLength).CopyTo(destination);
        source.AsSpan(0, length - wrappedLength).CopyTo(destination.AsSpan(wrappedLength));
        return destination;
    }
}
