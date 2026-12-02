using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Rf;
using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RfInputRoutingTests
{
    [Theory]
    [InlineData("capture.r16", true)]
    [InlineData("capture.R16", false)]
    public void RealtimeR16AndNativeR16KeepTheirSignedness(string filename, bool caseSensitiveRoute)
    {
        byte[] input = [0x17, 0x00, 0x00, 0x80, 0xff, 0xff];
        using var file = new TestInput(filename, input);
        Assert.False(RealtimeRfFileReader.UsesContainer(file.Path));

        using var realtime = new RealtimeRfFileReader(file.Path, startSample: 1, useContainer: false);
        short[] direct = new short[3];
        Assert.Equal(2, realtime.Read(1, direct));
        Assert.Equal(new short[] { short.MinValue, -1, 0 }, direct);
        Assert.Equal(0, realtime.Read(3, direct));

        using var stream = File.OpenRead(file.Path);
        var native = Assert.IsType<UInt16SampleLoader>(
            RfLoaderFactory.CreateNative(file.Path, preferPyAvMappedRawFlacSeeking: false, ignoreExtensionCase: true));
        Assert.Equal(new double[] { 32768, 65535 }, native.Read(stream, 1, 2));
        Assert.Null(native.Read(stream, 1, 3));

        IRfSampleLoader caseSensitive = RfLoaderFactory.CreateNative(file.Path);
        if (caseSensitiveRoute)
        {
            Assert.IsType<UInt16SampleLoader>(caseSensitive);
        }
        else
        {
            using var fallback = Assert.IsType<FfmpegStreamSampleLoader>(caseSensitive);
        }
    }

    [Fact]
    public async Task PartialSampleKeepsDistinctDurationAndReadContracts()
    {
        using var file = new TestInput("capture.s16", [0x02, 0x00, 0x05, 0x00, 0x08]);
        Assert.True(CudaFastDecodeRunner.TryGetInputSampleCount(file.Path, out long cudaLength));
        Assert.Equal(2, cudaLength);
        Assert.Equal(
            0.25,
            await PreviewSourceProbe.GetDurationSecondsAsync(file.Path, inputSampleRateHz: 10,
                ffprobePath: "unused", TestContext.Current.CancellationToken));

        using var realtime = new RealtimeRfFileReader(file.Path, startSample: 0, useContainer: false);
        short[] oneSample = new short[1];
        Assert.Equal(1, realtime.Read(0, oneSample));
        Assert.Equal((short)2, oneSample[0]);
        Assert.Equal(1, realtime.Read(1, oneSample));
        Assert.Equal((short)5, oneSample[0]);
        Assert.Throws<InvalidDataException>(() => realtime.Read(2, oneSample));
    }

    private sealed class TestInput : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("vhs-rf");

        internal TestInput(string filename, byte[] bytes)
        {
            Path = System.IO.Path.Combine(_directory.FullName, filename);
            File.WriteAllBytes(Path, bytes);
        }

        internal string Path { get; }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
