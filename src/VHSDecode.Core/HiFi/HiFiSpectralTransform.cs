using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.HiFi;

internal static class HiFiSpectralTransform
{
    internal const int FftSize = 1024;
    internal const int WindowLength = 1024;
    internal const int HopLength = WindowLength / 4;
    internal const int FrequencyBinCount = (FftSize / 2) + 1;

    internal static float[] CreatePeriodicHannWindow()
    {
        var window = new float[WindowLength];
        for (int i = 0; i < window.Length; i++)
        {
            double phase = -Math.PI + ((2.0 * Math.PI * i) / WindowLength);
            window[i] = (float)(0.5 + (0.5 * Math.Cos(phase)));
        }

        return window;
    }

    internal static HiFiSpectralMatrix<Complex32> CreateStft(
        ReadOnlySpan<float> chunk,
        ReadOnlySpan<float> window)
    {
        if (window.Length != WindowLength)
        {
            throw new ArgumentException(
                $"HiFi spectral windows must contain {WindowLength} samples.",
                nameof(window));
        }

        int extendedLength = checked(chunk.Length + WindowLength);
        int frameCount = ((extendedLength - WindowLength) / HopLength) + 1;
        var result = new HiFiSpectralMatrix<Complex32>(
            FrequencyBinCount,
            frameCount);
        for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
        {
            float[] frame = CreateWindowedFrame(chunk, window, frameIndex);
            Complex32[] frameSpectrum = PocketFftReal32.Forward(frame);
            for (int frequency = 0; frequency < FrequencyBinCount; frequency++)
            {
                Complex32 value = frameSpectrum[frequency];
                float real = value.Real / 512.0f;
                float imaginary = value.Imaginary / 512.0f;
                result[frequency, frameIndex] = new Complex32(
                    real == 0.0f ? 0.0f : real,
                    imaginary == 0.0f ? 0.0f : imaginary);
            }
        }

        return result;
    }

    internal static float[] CreateWindowedFrame(
        ReadOnlySpan<float> chunk,
        ReadOnlySpan<float> window,
        int frameIndex)
    {
        if (window.Length != WindowLength)
        {
            throw new ArgumentException(
                $"HiFi spectral windows must contain {WindowLength} samples.",
                nameof(window));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        var frame = new float[FftSize];
        int chunkOffset = (frameIndex * HopLength) - (WindowLength / 2);
        for (int i = 0; i < WindowLength; i++)
        {
            int sourceIndex = chunkOffset + i;
            float source = (uint)sourceIndex < (uint)chunk.Length
                ? chunk[sourceIndex]
                : 0.0f;
            frame[i] = source * window[i];
        }

        return frame;
    }

    internal static float[] InverseStft(
        HiFiSpectralMatrix<Complex32> spectrum,
        ReadOnlySpan<float> window)
    {
        if (spectrum.Rows != FrequencyBinCount)
        {
            throw new ArgumentException(
                $"HiFi spectral matrices must contain {FrequencyBinCount} frequency bins.",
                nameof(spectrum));
        }

        if (window.Length != WindowLength)
        {
            throw new ArgumentException(
                $"HiFi spectral windows must contain {WindowLength} samples.",
                nameof(window));
        }

        int outputLength = checked(
            WindowLength + ((spectrum.Columns - 1) * HopLength));
        var output = new float[outputLength];
        var normalization = new float[outputLength];
        var halfSpectrum = new Complex32[FrequencyBinCount];
        for (int frameIndex = 0; frameIndex < spectrum.Columns; frameIndex++)
        {
            for (int frequency = 0; frequency < FrequencyBinCount; frequency++)
            {
                Complex32 value = spectrum[frequency, frameIndex];
                halfSpectrum[frequency] = value;
            }

            float[] inverse = PocketFftReal32.Inverse(
                halfSpectrum,
                FftSize);
            int outputOffset = frameIndex * HopLength;
            for (int i = 0; i < WindowLength; i++)
            {
                float sample = inverse[i] * 512.0f;
                float weighted = sample * window[i];
                output[outputOffset + i] += weighted;
                float squaredWindow = window[i] * window[i];
                normalization[outputOffset + i] += squaredWindow;
            }
        }

        int boundary = WindowLength / 2;
        int trimmedLength = outputLength - WindowLength;
        var trimmed = new float[trimmedLength];
        for (int i = 0; i < trimmed.Length; i++)
        {
            float norm = normalization[boundary + i];
            trimmed[i] = output[boundary + i]
                / (norm > 1e-10f ? norm : 1.0f);
        }

        return trimmed;
    }
}
