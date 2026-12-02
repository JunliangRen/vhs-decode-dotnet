using System.Numerics;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Rf;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RfBlockInputOutputOwnershipTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StreamBlockFftFailureReturnsBothBuffersAndRetryReusesThem(bool failDuringForward)
    {
        const int length = 1024;
        const double sampleRateHz = 40_000_000.0;
        var samples = new double[length];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = 1100.0 * Math.Sin(Math.Tau * i * 0.09) + 380.0 * Math.Cos(Math.Tau * i * 0.18);
        }

        var loader = new ReusingLoader(samples);
        var options = new DecodeFilterOptions(FmDemodulatorMode: RfFmDemodulatorMode.VhsRustApproximation);
        DecodeFilterSet filters = DecodeFilterSetBuilder.BuildBasic(
            FormatCatalog.Default.GetTapeParameters("NTSC", "VHS", "sp"), sampleRateHz, length, options);

        var failure = new InvalidOperationException("Injected RF FFT failure.");
        int planAttempts = 0;
        using var pipeline = new RfBlockDecodePipeline(
            loader, filters, sampleRateHz, options,
            cvbsOptions: null, inputProcessor: null, diagnosticLogger: null,
            retainRfDiagnosticChannels: false, dspBackend: DspBackend.Exact, approxProvider: null,
            upstreamBehaviorProfile: UpstreamBehaviorProfile.V040, parallelizeVhsInverseStaging: false,
            vhsRealFftPlanFactory: size =>
            {
                Assert.Equal(length, size);
                if (++planAttempts == 1 && !failDuringForward)
                {
                    throw failure;
                }

                IVhsRealFftPlan plan = VhsRealFftPlans.CreateManaged(size);
                return failDuringForward && planAttempts == 1
                    ? new FailFirstForward(plan, failure)
                    : plan;
            });
        using var reference = new RfBlockDecodePipeline(
            loader, filters, sampleRateHz, options, retainRfDiagnosticChannels: false);

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() =>
            pipeline.DecodeStreamBlockWithInput(Stream.Null, 0, length)));
        Assert.Equal(1, loader.ReturnCount);
        double[] firstInput = Assert.IsType<double[]>(loader.LastRented);
        Assert.Equal(1, pipeline.CreatedStreamOutputBufferSetCount);
        Assert.Equal(1, pipeline.RetainedStreamOutputBufferSetCount);

        RfPipelineBlock retried = Assert.IsType<RfPipelineBlock>(
            pipeline.DecodeStreamBlockWithInput(Stream.Null, 0, length));
        RfPipelineBlock expected = reference.DecodePreparedStreamBlock(samples.ToArray(), reportDiagnostics: false);
        try
        {
            Assert.Same(firstInput, loader.LastRented);
            Assert.Equal(2, loader.ReturnCount);
            Assert.Equal(1, pipeline.CreatedStreamOutputBufferSetCount);
            Assert.Equal(0, pipeline.RetainedStreamOutputBufferSetCount);
            Assert.Empty(retried.Input);
            Assert.Equal(expected.Demodulated.Video, retried.Demodulated.Video);
            Assert.Equal(expected.Demodulated.VideoLowPass, retried.Demodulated.VideoLowPass);
            Assert.Equal(expected.Demodulated.Envelope, retried.Demodulated.Envelope);
            Assert.Equal(expected.Demodulated.ChromaFloat32, retried.Demodulated.ChromaFloat32);
        }
        finally
        {
            pipeline.ReleaseStreamBlock(retried);
            reference.ReleaseStreamBlock(expected);
        }

        Assert.Equal(1, pipeline.RetainedStreamOutputBufferSetCount);
    }

    private sealed class ReusingLoader(double[] samples) : IReusableRfSampleLoader
    {
        private double[]? _idle;
        internal double[]? LastRented { get; private set; }
        internal int ReturnCount { get; private set; }

        public bool ReuseForSequentialDecode => true;

        public double[] Read(Stream stream, long sample, int readLength) =>
            throw new InvalidOperationException("The streamed path should rent reusable input.");

        public double[] ReadReusable(Stream stream, long sample, int readLength)
        {
            Assert.Equal(0, sample);
            Assert.Equal(samples.Length, readLength);
            double[] buffer = _idle ?? new double[readLength];
            _idle = null;
            samples.CopyTo(buffer, 0);
            LastRented = buffer;
            return buffer;
        }

        public void ReturnReusable(double[] buffer)
        {
            Assert.Same(LastRented, buffer);
            Assert.Null(_idle);
            _idle = buffer;
            ReturnCount++;
        }
    }

    private sealed class FailFirstForward(IVhsRealFftPlan inner, Exception failure) : IVhsRealFftPlan
    {
        private bool _armed = true;

        public void Forward(ReadOnlySpan<double> input, Complex[] output)
        {
            inner.Forward(input, output);
            ThrowOnce();
        }

        public void ForwardOwned(double[] input, Complex[] output)
        {
            inner.ForwardOwned(input, output);
            ThrowOnce();
        }

        public void Inverse(ReadOnlySpan<Complex> input, double[] output) => inner.Inverse(input, output);

        public void Dispose() => inner.Dispose();

        private void ThrowOnce()
        {
            if (_armed)
            {
                _armed = false;
                throw failure;
            }
        }
    }
}
