using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.HiFi;
using Xunit;
using Xunit.Sdk;

namespace VHSDecode.Tests;

public sealed class LaserDiscCudaStartupOwnershipTests
{
    private const string VideoStartupDiagnostic = "CUDA-fast LD video: post-FM filtering in eligible RF batches.";

    public enum StartupFault
    {
        EfmDiagnostic,
        VideoFactory,
        VideoDiagnostic
    }

    [Theory]
    [InlineData(StartupFault.EfmDiagnostic, false)]
    [InlineData(StartupFault.VideoFactory, false)]
    [InlineData(StartupFault.VideoDiagnostic, false)]
    [InlineData(StartupFault.EfmDiagnostic, true)]
    [InlineData(StartupFault.VideoFactory, true)]
    [InlineData(StartupFault.VideoDiagnostic, true)]
    public void StartupFailureReleasesAcquiredProvidersAndReportsTheOriginalError(StartupFault fault, bool failDisposal)
    {
        if (fault != StartupFault.EfmDiagnostic)
        {
            Assert.SkipUnless(Avx2.IsSupported && Fma.IsSupported, "LD CUDA video requires AVX2 and FMA.");
        }

        DirectoryInfo directory = Directory.CreateTempSubdirectory("ld-cuda-startup-ownership-");
        try
        {
            string input = Path.Combine(directory.FullName, "capture.s16");
            File.WriteAllBytes(input, [0, 0]);
            ParsedCommand command = new CommandLineParser().Parse(CliSpecs.LaserDisc,
                ["--NTSC", "--threads", "4", "--dsp-backend", "cuda-fast", input, Path.Combine(directory.FullName, "output")]);
            var failure = new NotSupportedException($"Injected {fault} failure during LD CUDA startup.");
            string? failingLine = fault switch
            {
                StartupFault.EfmDiagnostic => TrackingEfm.StartupDiagnostic,
                StartupFault.VideoDiagnostic => VideoStartupDiagnostic,
                _ => null
            };
            using var output = new FaultingDiagnosticWriter(failingLine, failure);
            using var error = new StringWriter();
            var operations = new List<string>();
            var runner = new DecodeRunner(
                _ => throw new XunitException("The ordinary CPU engine must not be created."),
                new HiFiDecodeRunner(),
                new CudaFastDecodeRunner(() => throw new XunitException("The independent VHS CUDA runtime must not open.")),
                (_, _, _) =>
                {
                    operations.Add("create EFM");
                    return new TrackingEfm(operations, failDisposal);
                },
                (_, _, _) =>
                {
                    operations.Add("create video");
                    if (fault == StartupFault.VideoFactory)
                    {
                        throw failure;
                    }

                    return new TrackingVideo(operations, failDisposal);
                });

            Assert.Equal(1, runner.Run(command, output, error, TestContext.Current.CancellationToken));

            string[] expected = fault switch
            {
                StartupFault.EfmDiagnostic => ["create EFM", "dispose EFM"],
                StartupFault.VideoFactory => ["create EFM", "create video", "dispose EFM"],
                _ => ["create EFM", "create video", "dispose video", "dispose EFM"]
            };
            Assert.Equal(expected, operations);
            Assert.Equal(failure.Message + error.NewLine, error.ToString());
            Assert.Equal(
                fault == StartupFault.EfmDiagnostic ? string.Empty : TrackingEfm.StartupDiagnostic + output.NewLine,
                output.ToString());
            Assert.Equal(input, Assert.Single(Directory.GetFiles(directory.FullName)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class FaultingDiagnosticWriter(string? failingLine, Exception failure) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            if (failingLine is not null && value == failingLine)
            {
                throw failure;
            }

            base.WriteLine(value);
        }
    }

    private sealed class TrackingEfm(List<string> operations, bool failDisposal) : ILaserDiscCudaEfm
    {
        internal const string StartupDiagnostic = "Test LD CUDA EFM is ready.";

        public string Diagnostic => StartupDiagnostic;

        public long ProcessedBlocks => 0;

        public short[][] Process(double[][] preparedInputs, int[] ordinals, int count)
            => throw new XunitException("EFM decoding must not start after a startup fault.");

        public void Dispose()
        {
            operations.Add("dispose EFM");
            if (failDisposal)
            {
                throw new InvalidOperationException("Injected EFM disposal failure.");
            }
        }
    }

    private sealed class TrackingVideo(List<string> operations, bool failDisposal) : ILaserDiscCudaVideo
    {
        public long ProcessedBlocks => 0;

        public LaserDiscCudaVideoChannels[] Process(double[][] rawByBlock, int[] ordinals)
            => throw new XunitException("Video decoding must not start after a startup fault.");

        public void Dispose()
        {
            operations.Add("dispose video");
            if (failDisposal)
            {
                throw new InvalidOperationException("Injected video disposal failure.");
            }
        }
    }
}
