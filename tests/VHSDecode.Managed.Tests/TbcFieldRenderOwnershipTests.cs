using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcFieldRenderOwnershipTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImmediateRendererBorrowsTheResamplingPlanUntilWorkersFinish(bool failChroma)
    {
        (TbcFieldRenderer renderer, TbcReconstructedField reconstructed, TbcFieldRenderGeometry geometry) =
            CreateField();
        using TbcLineResampler.ResamplingPlan plan = renderer.PrepareFieldResampling(geometry.RenderLocations);
        var levels = new LaserDiscFieldLevels(new LaserDiscLineTiming(8, 8), renderer.FrameSpec, "NTSC", null, null);
        var payload = new TbcFieldPayloadRenderer(
            renderer, levels, reconstructed.ActiveVideoOutput, false, static (_, _, _, _, _) => null);
        var failure = new InvalidOperationException("chroma worker failed");

        TbcFieldPayloadResult Render() => payload.Render(
            reconstructed.Span, geometry, plan, outputLuma: null, deferCvbsRender: false,
            overlapLaserDiscDropouts: false, decodeChroma: failChroma ? () => throw failure : null,
            detectTapeDropouts: null);

        if (failChroma)
        {
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => Render()));
        }
        else
        {
            Assert.Equal(renderer.FrameSpec.FieldSampleCount, Render().Video.Samples.Length);
        }

        // The caller can still use and dispose the plan regardless of the render result.
        Assert.Equal(plan.DestinationLength, renderer.ResamplePreparedField(reconstructed.Span.Video, plan).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WavefrontStartReturnsTransferredResourcesAndPreservesPrimaryFailure(bool failLuma)
    {
        (TbcFieldRenderer renderer, TbcReconstructedField reconstructed, TbcFieldRenderGeometry geometry) =
            CreateField();
        TbcLineResampler.ResamplingPlan plan = renderer.PrepareFieldResampling(geometry.RenderLocations);
        var pool = new TbcFieldOutputBufferPool(plan.DestinationLength, plan.DestinationLength);
        var workspaces = new ExactLengthDoubleWorkspacePool(1);
        TbcFieldOutputBufferPool.TbcFieldOutputBufferLease outputs = pool.Rent();
        ExactLengthDoubleWorkspacePool.Lease chromaWorkspace = workspaces.Rent(plan.DestinationLength);
        var chroma = new VhsFieldChroma(
            renderer, null, UpstreamBehaviorProfile.V040, TbcSampleResamplingKernel.KaiserSinc16);
        var wavefront = new VhsFieldWavefront(
            renderer, chroma, new TbcFieldSyncHistory(new TbcFieldGeometry("vhs", "NTSC", 6, 2)),
            TbcDropoutDetectionOptions.DefaultDdd, reconstructed.ActiveVideoOutput, "vhs", "NTSC",
            useApproxFloat32FieldPayloads: failLuma, static (_, _, _, _, _) => null);

        // Missing chroma analysis fails after luma is scheduled. The float32 case
        // also fails luma and must report that earlier failure.
        PendingVhsField Start() => wavefront.Begin(
            reconstructed, geometry, plan, chromaWorkspace.Buffer, chromaAnalysis: null!,
            outputs, chromaWorkspace, syncConfidence: 100, laserDiscAgcAdjusted: false);
        if (failLuma)
        {
            Assert.Contains("float32 video field buffer",
                Assert.Throws<InvalidOperationException>(() => Start()).Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("analysis", Assert.Throws<ArgumentNullException>(() => Start()).ParamName);
        }

        Assert.Equal(1, workspaces.RetainedCount);
        Assert.Equal(1, pool.RetainedLumaBufferCount);
        Assert.Equal(1, pool.RetainedChromaBufferCount);
        Assert.Throws<ObjectDisposedException>(outputs.Retain);
        Assert.Throws<ObjectDisposedException>(() => renderer.ResamplePreparedField(reconstructed.Span.Video, plan));
    }

    private static (TbcFieldRenderer, TbcReconstructedField, TbcFieldRenderGeometry) CreateField()
    {
        var spec = new TbcFrameSpec("NTSC", 8, 2, 8_000_000, null, null, null, null);
        var converter = new VideoOutputConverter(0, 1, 0, -40, 1);
        var renderer = new TbcFieldRenderer(spec, converter);
        var lines = new LineLocationResult([0, 8, 16, 24, 32], new bool[5]);
        var timing = new SyncTiming(8, 8, 0, default, default, default);
        var span = new RfDecodedSpan(0, [], Enumerable.Repeat(1.0, 40).ToArray(), []);
        var reconstructed = new TbcReconstructedField(
            span, converter, new FieldParityDetection(true, 100, "test"),
            new Line0Resolution(0, false, true, 100), lines, lines, timing, 0, 8, 16, 2, 0, 0);
        var geometry = new TbcFieldRenderGeometry(lines, lines.Locations, timing, true, 0, 0, converter, null);
        return (renderer, reconstructed, geometry);
    }
}
