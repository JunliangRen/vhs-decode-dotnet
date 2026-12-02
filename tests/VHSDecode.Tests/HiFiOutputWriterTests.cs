using System.Buffers.Binary;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.HiFi;
using Xunit;

namespace VHSDecode.Tests;

public sealed class HiFiOutputWriterTests
{
    [Fact]
    public void DualMonoSecondOpenFailureFinalizesAndReleasesTheFirstWave()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("hifi-output-");
        try
        {
            string outputPath = Path.Combine(directory.FullName, "capture.part.WAV");
            string firstPath = Path.Combine(directory.FullName, "capture.part_channel_1.WAV");
            string secondPath = Path.Combine(directory.FullName, "capture.part_channel_2.WAV");
            Directory.CreateDirectory(secondPath);

            Exception? error = Record.Exception(() =>
            {
                using var writer = new HiFiOutputWriter(Options(outputPath) with
                {
                    AudioMode = HiFiConstants.AudioModeDualMono
                });
            });

            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
            using var first = new FileStream(firstPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Equal(44L, first.Length);
            byte[] header = new byte[44];
            first.ReadExactly(header);
            Assert.Equal("RIFF"u8.ToArray(), header[0..4]);
            Assert.Equal(36u, BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)));
            Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(22)));
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(40)));
            Assert.False(File.Exists(outputPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void IncompleteNormalizationFrameRemovesStagingAndKeepsTheValidWavePrefix()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("hifi-output-");
        try
        {
            string outputPath = Path.Combine(directory.FullName, "capture.wav");
            HiFiDecodeOptions options = Options(outputPath) with { Normalize = true };
            string stagingPath = outputPath + "_48000_f32_tmp_normalize.raw";
            using var writer = new HiFiOutputWriter(options);
            writer.Write(new HiFiPostProcessedBlock([0.25f], [-0.25f], [0.25f, -0.25f], 0.25f, 0.25f));
            Assert.True(File.Exists(stagingPath));
            Assert.False(File.Exists(outputPath));
            using var diagnostics = new TruncatedFrameInjector(stagingPath);

            InvalidDataException error = Assert.Throws<InvalidDataException>(
                () => writer.Complete(1, 1, diagnostics));

            Assert.True(diagnostics.Appended);
            Assert.Equal("HiFi normalization input ends inside an audio frame.", error.Message);
            Assert.False(File.Exists(stagingPath));
            byte[] wave = File.ReadAllBytes(outputPath);
            Assert.Equal(50, wave.Length);
            Assert.Equal(42u, BinaryPrimitives.ReadUInt32LittleEndian(wave.AsSpan(4)));
            Assert.Equal(6u, BinaryPrimitives.ReadUInt32LittleEndian(wave.AsSpan(40)));
            Assert.Equal(new byte[] { 0x00, 0xf8, 0x1f, 0x00, 0x08, 0xe0 }, wave[44..]);

            string previousDiagnostics = diagnostics.ToString();
            writer.Complete(1, 1, diagnostics);
            Assert.Equal(previousDiagnostics, diagnostics.ToString());
            Assert.Equal(wave, File.ReadAllBytes(outputPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static HiFiDecodeOptions Options(string outputPath)
        => HiFiDecodeOptions.FromCommand(new CommandLineParser().Parse(CliSpecs.HiFi, ["-", outputPath]));

    private sealed class TruncatedFrameInjector(string path) : StringWriter
    {
        internal bool Appended { get; private set; }

        public override void Write(string? value)
        {
            if (!Appended && value?.Contains("Peak gain is", StringComparison.Ordinal) == true)
            {
                using var staging = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                staging.WriteByte(0xa5);
                Appended = true;
            }

            base.Write(value);
        }
    }
}
