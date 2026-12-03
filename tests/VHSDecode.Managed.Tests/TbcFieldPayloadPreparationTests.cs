using VHSDecode.Core.Decode;
using VHSDecode.Core.Tbc;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcFieldPayloadPreparationTests
{
    private static readonly double[] LineLocations = [2, 10, 18];

    [Fact]
    public void RetainedChromaDoesNotAliasConsecutiveBorrowedResampling()
    {
        var renderer = NewRenderer();
        var preparation = new TbcFieldPayloadPreparation(renderer, useApproxFloat32FieldPayloads: false);
        using TbcLineResampler.ResamplingPlan plan = renderer.PrepareFieldResampling(LineLocations, firstLine: 0);
        double[] firstInput = Enumerable.Range(0, 24).Select(i => (double)i).ToArray();
        double[] secondInput = firstInput.Select(i => -i).ToArray();
        const double shift = 1.25;

        double[] retained = Assert.IsType<double[]>(preparation.ResampleChroma(
            firstInput, plan, shift, true, false, out bool retainedCanChange, out var retainedLease));
        double[] cached = Assert.IsType<double[]>(preparation.ResampleChroma(
            firstInput, plan, shift, false, false, out bool cachedCanChange, out var cachedLease));
        Assert.NotSame(retained, cached);
        Assert.Equal(retained, cached);
        Assert.False(retainedCanChange);
        Assert.True(cachedCanChange);
        Assert.Null(retainedLease);
        Assert.Null(cachedLease);

        double[] snapshot = retained.ToArray();
        double[] next = Assert.IsType<double[]>(preparation.ResampleChroma(
            secondInput, plan, shift, false, false, out _, out _));

        Assert.Same(cached, next);
        Assert.Equal(renderer.ResamplePreparedField(secondInput, plan, shift), next);
        Assert.Equal(snapshot, retained);
        Assert.False(retained.AsSpan().SequenceEqual(next));
    }

    [Fact]
    public void FailedWavefrontResamplingPublishesTheLeaseForCallerCleanup()
    {
        var renderer = NewRenderer();
        var preparation = new TbcFieldPayloadPreparation(renderer, useApproxFloat32FieldPayloads: false);
        using TbcLineResampler.ResamplingPlan wrongPlan = NewRenderer().PrepareFieldResampling(LineLocations, firstLine: 0);
        double[] input = Enumerable.Range(0, 24).Select(i => (double)i).ToArray();
        ExactLengthDoubleWorkspacePool.Lease? failed = null;
        double[] returned;
        try
        {
            Assert.Throws<ArgumentException>("owner", () => preparation.ResampleChroma(
                input, wrongPlan, 0.0, false, true, out _, out failed));
            returned = Assert.IsType<ExactLengthDoubleWorkspacePool.Lease>(failed).Buffer;
            Assert.Equal(0, preparation.RetainedWavefrontChromaWorkspaceCount);
        }
        finally
        {
            failed?.Dispose();
        }

        using TbcLineResampler.ResamplingPlan correctPlan = renderer.PrepareFieldResampling(LineLocations, firstLine: 0);
        double[] actual = Assert.IsType<double[]>(preparation.ResampleChroma(
            input, correctPlan, 0.0, false, true, out bool owns, out var rented));
        using var activeLease = Assert.IsType<ExactLengthDoubleWorkspacePool.Lease>(rented);
        Assert.True(owns);
        Assert.Same(returned, actual);
        Assert.Equal(renderer.ResamplePreparedField(input, correctPlan), actual);
        Assert.Equal(1, preparation.CreatedWavefrontChromaWorkspaceCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectPreparedOutputUsesDestinationWithoutTouchingResamplingWorkspace(bool useFloat32)
    {
        var renderer = NewRenderer();
        using TbcLineResampler.ResamplingPlan plan = renderer.PrepareFieldResampling(LineLocations, firstLine: 0);
        var converter = new VideoOutputConverter(ire0: 0, hzIre: 1, outputZero: 512, vsyncIre: -4, outputScale: 128);
        double[] source = Enumerable.Range(0, 24).Select(i => (i % 6) / 2.0).ToArray();
        var workspace = Enumerable.Repeat(-777.0, plan.DestinationLength).ToArray();
        var destination = new ushort[plan.DestinationLength];
        void UnexpectedDiagnostic(string level, string message) =>
            throw new InvalidOperationException($"Direct conversion logged {level}: {message}");

        TbcRenderedField expected = renderer.RenderPreparedFieldPayload(source, plan, converterOverride: converter);
        TbcRenderedField result = useFloat32
            ? renderer.RenderPreparedFieldPayloadWithDiagnosticLogger(
                Array.ConvertAll(source, value => (float)value), plan, 0, converter, null, workspace, destination, UnexpectedDiagnostic)
            : renderer.RenderPreparedFieldPayloadWithDiagnosticLogger(
                source, plan, 0, converter, null, workspace, destination, UnexpectedDiagnostic);

        Assert.Same(destination, result.Samples);
        Assert.Same(converter, result.OutputConverter);
        Assert.Equal(expected.Samples, result.Samples);
        Assert.All(workspace, value => Assert.Equal(-777.0, value));
    }

    private static TbcFieldRenderer NewRenderer()
        => new(
            new TbcFrameSpec("PAL", 8, 2, 4_000_000.0, null, null, null, null),
            new VideoOutputConverter(ire0: 0, hzIre: 1, outputZero: 256, vsyncIre: -4, outputScale: 128),
            sampleResamplingKernel: TbcSampleResamplingKernel.CatmullRom4Float32);
}
