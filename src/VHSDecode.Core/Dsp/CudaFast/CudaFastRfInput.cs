using VHSDecode.Core.Rf;

namespace VHSDecode.Core.Dsp.CudaFast;

internal static class CudaFastRfInput
{
    internal const string DisableMappedIndexedFlacEnvironmentVariable =
        "VHSDECODE_CUDA_FAST_DISABLE_MAPPED_INDEXED_FLAC";


    internal static IRfSampleLoader CreateInputLoader(
        string path,
        bool fastContainerSeeking = false,
        int fastContainerRewindSize = FfmpegPcm16SampleLoader.DefaultRewindSize)
        => CreateInputLoaderCore(
            path,
            fastContainerSeeking,
            fastContainerRewindSize,
            Environment.GetEnvironmentVariable(
                DisableMappedIndexedFlacEnvironmentVariable));

    internal static IRfSampleLoader CreateInputLoaderCore(
        string path,
        bool fastContainerSeeking,
        int fastContainerRewindSize,
        string? disableMappedIndexedFlac)
    {
        IRfSampleLoader loader = RfLoaderFactory.CreateCudaSource(
            path,
            fastContainerSeeking,
            fastContainerRewindSize,
            allowMappedIndexedFlac: !string.Equals(disableMappedIndexedFlac, "1", StringComparison.Ordinal));

        return loader is FfmpegPcm16SampleLoader ffmpeg
            ? new Pcm16InputAdapter(ffmpeg)
            : loader;
    }

    internal static int ReadInt16WithFallback(
        IRfSampleLoader loader,
        Stream stream,
        long sample,
        Span<short> destination)
    {
        ArgumentNullException.ThrowIfNull(loader);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegative(sample);
        if (loader is not IInt16RfSampleLoader int16Loader)
        {
            throw new IOException(
                "The selected CUDA-fast PCM16 input loader does not expose native-width samples.");
        }

        if (int16Loader.TryReadInt16(
                stream,
                sample,
                destination,
                out int directRead))
        {
            if ((uint)directRead > (uint)destination.Length)
            {
                throw new IOException(
                    $"The PCM16 RF loader returned {directRead} samples for a {destination.Length}-sample request.");
            }

            return directRead;
        }

        double[]? fallback = loader.Read(stream, sample, destination.Length);
        if (fallback is null)
        {
            return 0;
        }
        if (fallback.Length > destination.Length)
        {
            throw new IOException(
                $"The fallback PCM16 RF loader returned {fallback.Length} samples for a {destination.Length}-sample request.");
        }

        for (int i = 0; i < fallback.Length; i++)
        {
            double value = fallback[i];
            if (!double.IsFinite(value)
                || value < short.MinValue
                || value > short.MaxValue
                || value != Math.Truncate(value))
            {
                throw new IOException(
                    $"The fallback PCM16 RF loader returned invalid sample {value:R} at index {i}.");
            }

            destination[i] = (short)value;
        }

        return fallback.Length;
    }

    internal sealed class Pcm16InputAdapter(
        FfmpegPcm16SampleLoader loader) : IInt16RfSampleLoader, IDisposable
    {
        private readonly FfmpegPcm16SampleLoader _loader = loader;

        public double[]? Read(Stream stream, long sample, int readLength)
            => _loader.Read(stream, sample, readLength);

        public bool TryReadInt16(
            Stream stream,
            long sample,
            Span<short> destination,
            out int samplesRead)
            => _loader.TryReadInt16(stream, sample, destination, out samplesRead);

        internal bool FastInputSeek => _loader.FastInputSeek;

        internal FfmpegPcm16SeekMode SeekMode => _loader.SeekMode;

        internal bool UsesRestartSampleMapping => _loader.UsesRestartSampleMapping;

        internal bool TryResolveInputSample(long logicalSample, out long inputSample)
            => _loader.TryResolveInputSample(logicalSample, out inputSample);

        internal int RewindSize => _loader.RewindSize;

        public void Dispose() => _loader.Dispose();
    }
}
