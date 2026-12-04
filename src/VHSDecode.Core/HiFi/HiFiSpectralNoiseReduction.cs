using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.HiFi;

internal sealed class HiFiSpectralNoiseReduction
{
    private const int ChunkCount = 2;
    private float[] _older;
    private float[] _newer;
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
        _older = new float[ChunkSize];
        _newer = new float[ChunkSize];
    }

    internal int SampleRateHz { get; }
    internal int ChunkSize { get; }
    internal int EndPadding { get; }
    internal double SmoothingB => _smoothingB;
    internal ReadOnlySpan<float> Window => _window;
    internal HiFiSpectralMatrix<double> SmoothingFilter => _smoothingFilter;

    internal void Process(ReadOnlySpan<float> input, Span<float> output)
    {
        if (input.Length != ChunkSize)
        {
            throw new ArgumentException(
                $"HiFi spectral noise-reduction blocks must contain {ChunkSize} samples.",
                nameof(input));
        }

        if (input.Length != output.Length)
        {
            throw new ArgumentException(
                "HiFi spectral noise-reduction input and output lengths must match.");
        }

        var chunk = new float[checked(
            (ChunkSize * ChunkCount) + input.Length + EndPadding)];
        _older.CopyTo(chunk, 0);
        _newer.CopyTo(chunk, ChunkSize);
        input.CopyTo(chunk.AsSpan(ChunkSize * ChunkCount));

        // Save the input before filtering, including when the output aliases it.
        input.CopyTo(_older);
        (_older, _newer) = (_newer, _older);

        float[] denoised = Filter(chunk);
        int sourceOffset = denoised.Length - output.Length - EndPadding;
        denoised.AsSpan(sourceOffset, output.Length).CopyTo(output);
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
}
