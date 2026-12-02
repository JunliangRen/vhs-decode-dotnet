using System.Buffers;
using System.Buffers.Binary;

namespace VHSDecode.Core.HiFi;

internal interface IHiFiFloatWriter : IDisposable
{
    void Write(ReadOnlySpan<float> samples);

    void Complete();
}

internal static class HiFiPcm24Writer
{
    private const int Pcm24Scale = 1 << 23;
    private const int Pcm24BytesPerSample = 3;

    internal static IHiFiFloatWriter Open(HiFiOutputTrack track, int sampleRate)
        => string.Equals(Path.GetExtension(track.Path), ".wav", StringComparison.OrdinalIgnoreCase)
            ? new WavePcm24Writer(track.Path, track.Channels, sampleRate)
            : new HiFiFlacPcm24Writer(track.Path, track.Channels, sampleRate);

    internal static int QuantizePcm24(float sample)
    {
        if (float.IsNaN(sample) || sample <= -1.0f)
        {
            return -Pcm24Scale;
        }

        // Match libsndfile's clipped FLAC conversion at half-sample ties.
        float rounded = MathF.Round(MathF.Min(sample, 1.0f) * Pcm24Scale, MidpointRounding.ToEven);
        return Math.Min((int)rounded, Pcm24Scale - 1);
    }

    private sealed class WavePcm24Writer : IHiFiFloatWriter
    {
        private const int HeaderLength = 44;

        private readonly FileStream _stream;
        private readonly int _channels;
        private readonly int _sampleRate;
        private long _sampleCount;
        private bool _completed;

        public WavePcm24Writer(string path, int channels, int sampleRate)
        {
            _channels = channels;
            _sampleRate = sampleRate;
            _stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            _stream.Write(new byte[HeaderLength]);
        }

        public void Write(ReadOnlySpan<float> samples)
        {
            if (_completed)
            {
                throw new InvalidOperationException("Audio writer is already complete.");
            }

            if (samples.Length % _channels != 0)
            {
                throw new ArgumentException("Interleaved HiFi audio must contain complete frames.", nameof(samples));
            }

            if (samples.IsEmpty)
            {
                return;
            }

            const int bufferSize = 1024 * 1024;
            int bufferSamples = Math.Min(samples.Length, bufferSize / Pcm24BytesPerSample);
            byte[] bytes = ArrayPool<byte>.Shared.Rent(bufferSamples * Pcm24BytesPerSample);
            try
            {
                int position = 0;
                while (position < samples.Length)
                {
                    int count = Math.Min(samples.Length - position, bytes.Length / Pcm24BytesPerSample);
                    Span<byte> destination = bytes.AsSpan(0, count * Pcm24BytesPerSample);
                    for (int i = 0; i < count; i++)
                    {
                        int sample = QuantizePcm24(samples[position + i]);
                        int offset = i * Pcm24BytesPerSample;
                        destination[offset] = unchecked((byte)sample);
                        destination[offset + 1] = unchecked((byte)(sample >> 8));
                        destination[offset + 2] = unchecked((byte)(sample >> 16));
                    }

                    _stream.Write(destination);
                    position += count;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bytes);
            }

            _sampleCount = checked(_sampleCount + samples.Length);
        }

        public void Complete()
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            long dataLength = checked(_sampleCount * Pcm24BytesPerSample);
            int padding = (int)(dataLength & 1);
            long riffLength = 36 + dataLength + padding;
            if (riffLength > uint.MaxValue)
            {
                throw new IOException("HiFi PCM WAVE output exceeds the RIFF size limit.");
            }

            if (padding != 0)
            {
                _stream.WriteByte(0);
            }

            Span<byte> header = stackalloc byte[HeaderLength];
            WriteAscii(header[0..4], "RIFF");
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], checked((uint)riffLength));
            WriteAscii(header[8..12], "WAVE");
            WriteAscii(header[12..16], "fmt ");
            BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], 16);
            BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], checked((ushort)_channels));
            BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], checked((uint)_sampleRate));
            uint byteRate = checked((uint)(_sampleRate * _channels * Pcm24BytesPerSample));
            BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], byteRate);
            BinaryPrimitives.WriteUInt16LittleEndian(
                header[32..34],
                checked((ushort)(_channels * Pcm24BytesPerSample)));
            BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], Pcm24BytesPerSample * 8);
            WriteAscii(header[36..40], "data");
            BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], checked((uint)dataLength));
            _stream.Position = 0;
            _stream.Write(header);
            _stream.Flush(flushToDisk: false);
        }

        public void Dispose()
        {
            try
            {
                if (!_completed)
                {
                    Complete();
                }
            }
            finally
            {
                _stream.Dispose();
            }
        }

        private static void WriteAscii(Span<byte> destination, string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                destination[i] = (byte)value[i];
            }
        }
    }
}
