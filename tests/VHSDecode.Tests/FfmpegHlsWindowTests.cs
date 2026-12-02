using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using VHSDecode.Core.Processes;
using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class FfmpegHlsWindowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadWindowRebasesBothFragmentClocksAndKeepsPlaylistOrder(bool copyMux)
    {
        var mode = copyMux ? FfmpegHlsWindowMode.CopyMux : FfmpegHlsWindowMode.Encode;
        var files = new FfmpegHlsWindowFiles(mode);
        using (files)
        {
            var timeline = new PreviewTimeline(7.25, 10.0, 2.0, segmentsPerWindow: 2);
            byte[] init = [1, 2, 3];
            File.WriteAllBytes(files.InitPath, init);
            File.WriteAllLines(files.PlaylistPath,
                ["#EXTM3U", "#EXTINF:2.0,", "   ffmpeg/second.m4s ", "", "#EXTINF:1.2,", "first.m4s"]);
            File.WriteAllBytes(Path.Combine(files.DirectoryPath, "second.m4s"), CreateFragment(42, 1UL << 32, tag: 2));
            File.WriteAllBytes(Path.Combine(files.DirectoryPath, "first.m4s"), CreateFragment(84, (1UL << 32) + 5, tag: 1));

            PreviewSegmentWindow window = files.Read(timeline, windowIndex: 1);

            Assert.Equal(1, window.WindowIndex);
            Assert.Equal(init, window.InitializationSegment);
            Assert.Collection(window.Segments,
                first => AssertFragment(first, 2, 0, 2.0, 360_042, (1UL << 32) + 360_000, tag: 2),
                tail => AssertFragment(tail, 3, 1, 1.2, 360_084, (1UL << 32) + 360_005, tag: 1));
        }

        Assert.False(Directory.Exists(files.DirectoryPath));
    }

    [Theory]
    [InlineData(false, "FFmpeg produced", "FFmpeg playlist referenced a missing segment")]
    [InlineData(true, "FFmpeg copy-mux produced", "FFmpeg copy-mux referenced missing segment")]
    public void ReadWindowChecksSegmentCountBeforeMissingSegment(bool copyMux, string wrongCount, string missing)
    {
        using var files = new FfmpegHlsWindowFiles(
            copyMux ? FfmpegHlsWindowMode.CopyMux : FfmpegHlsWindowMode.Encode);
        var timeline = new PreviewTimeline(2.0, 25.0, 2.0, segmentsPerWindow: 1);
        File.WriteAllBytes(files.InitPath, []);
        File.WriteAllLines(files.PlaylistPath, ["#EXTM3U", "missing.m4s", "other.m4s"]);

        Assert.Equal($"{wrongCount} 2 HLS segment(s); expected 1.",
            Assert.Throws<InvalidOperationException>(() => files.Read(timeline, 0)).Message);
        File.WriteAllLines(files.PlaylistPath, ["#EXTM3U", "missing.m4s"]);
        Assert.Equal($"{missing} 'missing.m4s'.",
            Assert.Throws<InvalidOperationException>(() => files.Read(timeline, 0)).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InputFailureOrCancellationStopsTheProcessBeforeReturning(bool cancel)
    {
        using var files = new FfmpegHlsWindowFiles(FfmpegHlsWindowMode.Encode);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        string pidFile = Path.Combine(files.DirectoryPath, "started.pid");
        string host = Path.Combine(AppContext.BaseDirectory, "process-test-host",
            OperatingSystem.IsWindows() ? "VHSDecode.ProcessTestHost.exe" : "VHSDecode.ProcessTestHost");
        var writeFailure = new InvalidDataException("Synthetic FFmpeg producer error.");
        Process? child = null;
        void WriteInput(Stream input)
        {
            child = Process.GetProcessById(WaitForProcessId(pidFile, cancellation.Token));
            if (cancel)
            {
                cancellation.Cancel();
                return;
            }

            throw writeFailure;
        }

        void Write() => FfmpegHlsWindowProcess.Write(
            host, files.DirectoryPath, ["sleep", pidFile], WriteInput, cancellation.Token, FfmpegHlsWindowMode.Encode);

        try
        {
            if (cancel)
            {
                Assert.ThrowsAny<OperationCanceledException>(Write);
            }
            else
            {
                Assert.Same(writeFailure, Assert.Throws<InvalidDataException>(Write));
            }

            Assert.True(Assert.IsType<Process>(child).HasExited);
        }
        finally
        {
            if (child is not null)
            {
                ExternalToolProcess.Stop(child);
                child.Dispose();
            }
        }
    }

    private static int WaitForProcessId(string path, CancellationToken cancellationToken)
    {
        int pid = 0;
        bool ReadPid()
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return int.TryParse(File.ReadAllText(path), CultureInfo.InvariantCulture, out pid);
            }
            catch (IOException)
            {
                return false;
            }
        }

        Assert.True(SpinWait.SpinUntil(ReadPid, TimeSpan.FromSeconds(10)), "The test process did not write its PID.");
        return pid;
    }

    private static byte[] CreateFragment(uint indexTime, ulong decodeTime, byte tag)
    {
        var fragment = new byte[75];
        WriteBoxHeader(fragment, 0, 28, "sidx"u8);
        BinaryPrimitives.WriteUInt32BigEndian(fragment.AsSpan(16), 90_000);
        BinaryPrimitives.WriteUInt32BigEndian(fragment.AsSpan(20), indexTime);
        WriteBoxHeader(fragment, 28, 36, "moof"u8);
        WriteBoxHeader(fragment, 36, 28, "traf"u8);
        WriteBoxHeader(fragment, 44, 20, "tfdt"u8);
        fragment[52] = 1;
        BinaryPrimitives.WriteUInt64BigEndian(fragment.AsSpan(56), decodeTime);
        WriteBoxHeader(fragment, 64, 11, "mdat"u8);
        fragment[72] = tag;
        fragment[73] = 4;
        fragment[74] = 7;
        return fragment;
    }

    private static void WriteBoxHeader(Span<byte> fragment, int offset, uint size, ReadOnlySpan<byte> name)
    {
        BinaryPrimitives.WriteUInt32BigEndian(fragment[offset..], size);
        name.CopyTo(fragment[(offset + 4)..]);
    }

    private static void AssertFragment(
        PreviewMediaSegment segment, int global, int local, double duration, uint indexTime, ulong decodeTime, byte tag)
    {
        Assert.Equal(global, segment.GlobalIndex);
        Assert.Equal(local, segment.LocalIndex);
        Assert.Equal(duration, segment.DurationSeconds);
        Assert.Equal(indexTime, BinaryPrimitives.ReadUInt32BigEndian(segment.Data.AsSpan(20)));
        Assert.Equal(decodeTime, BinaryPrimitives.ReadUInt64BigEndian(segment.Data.AsSpan(56)));
        Assert.Equal(new byte[] { tag, 4, 7 }, segment.Data[72..]);
    }
}
