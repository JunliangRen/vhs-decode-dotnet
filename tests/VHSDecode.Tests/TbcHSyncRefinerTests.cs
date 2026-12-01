using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcHSyncRefinerTests
{
    [Theory]
    [InlineData(null, "did not provide a float32 low-pass field buffer")]
    [InlineData(9, "float32 HSync buffer length did not match")]
    public void EnabledFloat32HSyncRequiresMatchingLowPassBuffer(int? lowPassLength, string message)
    {
        var span = new RfDecodedSpan(0, [], new double[10], [], VideoLowPass: new double[10])
        {
            VideoLowPassFloat32 = lowPassLength is int length ? new float[length] : null
        };
        var lines = new LineLocationResult([7.0], [false]);
        var converter = new VideoOutputConverter(0.0, 1.0, 256, -40.0, 10.0);

        LineLocationResult disabled = CreateRefiner(HSyncRefineOptions.Disabled).Refine(
            span, lines, converter, -20.0);
        Assert.Same(lines, disabled);

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => CreateRefiner(HSyncRefineOptions.Default).Refine(span, lines, converter, -20.0));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    private static TbcHSyncRefiner CreateRefiner(HSyncRefineOptions options)
        => new(
            new SyncAnalyzer(1_000_000.0, 10.0, 5.0, 2.5, 8.0),
            "NTSC", options, "vhs", UpstreamBehaviorProfile.Current, useApproxFloat32Sync: true);
}
