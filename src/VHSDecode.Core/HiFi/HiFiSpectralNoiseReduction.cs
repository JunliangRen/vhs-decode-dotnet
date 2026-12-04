using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.HiFi;

internal sealed class HiFiSpectralNoiseReduction
{
    private const int ChunkCount = 2;
    private HistoryBlock _older;
    private HistoryBlock _newer;
    private readonly float[] _window;
    private readonly HiFiSpectralMatrix<double> _smoothingFilter;
    private readonly double _reductionAmount;
    private readonly double _smoothingB;

    internal HiFiSpectralNoiseReduction(int sampleRateHz, double reductionAmount)
    {
        if (sampleRateHz <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        if (!(reductionAmount > 0.0))
        {
            throw new ArgumentOutOfRangeException(nameof(reductionAmount));
        }

        SampleRateHz = sampleRateHz;
        ChunkSize = sampleRateHz / HiFiConstants.BlocksPerSecond;
        EndPadding = ChunkSize / 8;
        _reductionAmount = reductionAmount;
        double timeConstantSeconds = ((ChunkSize * ChunkCount) / 2.0) / sampleRateHz;
        double timeFrames = timeConstantSeconds * sampleRateHz / HiFiSpectralTransform.HopLength;
        _smoothingB = 2.0 / (Math.Sqrt(1.0 + (4.0 * timeFrames * timeFrames)) + 1.0);
        _window = HiFiSpectralTransform.CreatePeriodicHannWindow();
        _smoothingFilter = HiFiSpectralMask.CreateSmoothingFilter(sampleRateHz);
        _older = new HistoryBlock(new float[ChunkSize], ChunkSize);
        _newer = new HistoryBlock(new float[ChunkSize], ChunkSize);
    }

    internal int SampleRateHz { get; }
    internal int ChunkSize { get; }
    internal int EndPadding { get; }
    internal double SmoothingB => _smoothingB;
    internal ReadOnlySpan<float> Window => _window;
    internal HiFiSpectralMatrix<double> SmoothingFilter => _smoothingFilter;

    internal void Process(ReadOnlySpan<float> input, Span<float> output)
    {
        if (input.Length != output.Length)
        {
            throw new ArgumentException(
                "HiFi spectral noise-reduction input and output lengths must match.");
        }

        // The worker already removed RF overlap. Its actual audio lengths define
        // the history window while the nominal block size only sets startup padding.
        int historyLength = checked(_older.Length + _newer.Length);
        var chunk = new float[checked(historyLength + input.Length + EndPadding)];
        _older.Samples.CopyTo(chunk);
        _newer.Samples.CopyTo(chunk.AsSpan(_older.Length));
        input.CopyTo(chunk.AsSpan(historyLength));

        // Save the unfiltered input before writing output, which may overlap it.
        float[] buffer = _older.Buffer;
        if (buffer.Length < input.Length)
        {
            buffer = new float[input.Length];
        }

        input.CopyTo(buffer);
        _older = _newer;
        _newer = new HistoryBlock(buffer, input.Length);

        float[] denoised = Filter(chunk);
        // The inverse transform truncates to a hop boundary. Preserve the
        // upstream extraction from its end even when the source offset is negative.
        int sourceOffset = denoised.Length - output.Length - EndPadding;
        CopyDenoisedBlock(denoised, sourceOffset, output);
    }

    private static void CopyDenoisedBlock(
        ReadOnlySpan<float> denoised,
        int sourceOffset,
        Span<float> output)
    {
        if (sourceOffset >= 0)
        {
            denoised.Slice(sourceOffset, output.Length).CopyTo(output);
            return;
        }

        int wrappedLength = Math.Min(-sourceOffset, output.Length);
        denoised.Slice(denoised.Length + sourceOffset, wrappedLength).CopyTo(output);
        denoised[..(output.Length - wrappedLength)].CopyTo(output[wrappedLength..]);
    }

    internal float[] Filter(ReadOnlySpan<float> chunk)
    {
        HiFiSpectralMatrix<Complex32> spectrum = HiFiSpectralTransform.CreateStft(chunk, _window);
        HiFiSpectralMatrix<float> absolute = HiFiSpectralMask.Absolute(spectrum);
        HiFiSpectralMatrix<double> smooth = HiFiSpectralMask.SmoothTime(absolute, _smoothingB);
        HiFiSpectralMatrix<double> rawMask = HiFiSpectralMask.CreateMask(absolute, smooth);
        HiFiSpectralMatrix<double> smoothedMask = HiFiSpectralMask.ConvolveSame(
            rawMask,
            _smoothingFilter);
        HiFiSpectralMask.ApplyMask(spectrum, smoothedMask, _reductionAmount);
        return HiFiSpectralTransform.InverseStft(spectrum, _window);
    }

    private readonly record struct HistoryBlock(float[] Buffer, int Length)
    {
        internal ReadOnlySpan<float> Samples => Buffer.AsSpan(0, Length);
    }
}
