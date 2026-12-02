using System.Runtime.InteropServices;

namespace VHSDecode.Core.Rf;

internal sealed class RealtimeRfFileReader : IDisposable
{
    private readonly FileStream _input;
    private readonly FfmpegPcm16SampleLoader? _container;

    internal RealtimeRfFileReader(string path, long startSample, bool useContainer)
    {
        _input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            if (useContainer)
            {
                _container = new FfmpegPcm16SampleLoader(path, fastInputSeek: true);
            }
            else
            {
                _input.Position = checked(startSample * sizeof(short));
            }
        }
        catch
        {
            _input.Dispose();
            throw;
        }
    }

    internal static bool UsesContainer(string path)
        => RfInputFile.Classify(path, ignoreExtensionCase: true) switch
        {
            // Realtime's file adapter treats R16 payloads as signed.
            RfInputFormat.S16 or RfInputFormat.S16Le or RfInputFormat.R16 or RfInputFormat.Raw => false,
            RfInputFormat.Flac => true,
            _ => throw new NotSupportedException("Realtime preview requires signed 16-bit little-endian RF or FLAC.")
        };

    internal int Read(long position, Span<short> samples)
    {
        if (_container is not null)
        {
            if (!_container.TryReadInt16(_input, position, samples, out int readSamples))
            {
                throw new NotSupportedException("Could not read signed 16-bit RF samples from the container.");
            }
            return readSamples;
        }

        Span<byte> bytes = MemoryMarshal.AsBytes(samples);
        int read = _input.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        if ((read & 1) != 0)
        {
            throw new InvalidDataException("The RF file ends with an incomplete 16-bit sample.");
        }
        return read / sizeof(short);
    }

    public void Dispose()
    {
        try
        {
            _container?.Dispose();
        }
        finally
        {
            _input.Dispose();
        }
    }
}
