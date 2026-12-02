using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;

namespace VHSDecode.Core.HiFi;

internal static class HiFiOutputNormalization
{
    private const string NormalizeFileSuffix = "tmp_normalize.raw";

    internal static string GetFilename(string path, int sampleRate)
        => $"{path}_{sampleRate}_f32_{NormalizeFileSuffix}";

    internal static IHiFiFloatWriter Open(HiFiOutputTrack track, int sampleRate)
        => new RawFloatWriter(GetFilename(track.Path, sampleRate));

    internal static void Complete(HiFiOutputTrack track, int sampleRate, float peak, TextWriter output)
    {
        string inputPath = GetFilename(track.Path, sampleRate);
        try
        {
            float gain = peak == 0
                ? 1.0f
                : (float)((1.0 / peak) - (1.0 / 1024.0));
            output.Write(string.Create(
                CultureInfo.InvariantCulture,
                $" Adjusting to {(gain * 100.0f):F2}%, please wait..."));

            using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using IHiFiFloatWriter writer = HiFiPcm24Writer.Open(track, sampleRate);
            byte[] bytes = ArrayPool<byte>.Shared.Rent(1024 * 1024);
            try
            {
                int carry = 0;
                int frameSize = track.Channels * sizeof(float);
                while (true)
                {
                    int read = input.Read(bytes, carry, bytes.Length - carry);
                    if (read == 0)
                    {
                        if (carry != 0)
                        {
                            throw new InvalidDataException("HiFi normalization input ends inside an audio frame.");
                        }

                        break;
                    }

                    int available = carry + read;
                    int completeBytes = available - (available % frameSize);
                    Span<float> samples = MemoryMarshal.Cast<byte, float>(
                        bytes.AsSpan(0, completeBytes));
                    for (int i = 0; i < samples.Length; i++)
                    {
                        samples[i] *= gain;
                    }

                    writer.Write(samples);
                    carry = available - completeBytes;
                    if (carry > 0)
                    {
                        bytes.AsSpan(completeBytes, carry).CopyTo(bytes);
                    }
                }

                writer.Complete();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bytes);
            }

            output.WriteLine();
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    private sealed class RawFloatWriter : IHiFiFloatWriter
    {
        private readonly FileStream _stream;
        private bool _completed;

        public RawFloatWriter(string path)
        {
            _stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        }

        public void Write(ReadOnlySpan<float> samples)
            => _stream.Write(MemoryMarshal.AsBytes(samples));

        public void Complete()
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            _stream.Flush(flushToDisk: false);
        }

        public void Dispose() => _stream.Dispose();
    }
}
