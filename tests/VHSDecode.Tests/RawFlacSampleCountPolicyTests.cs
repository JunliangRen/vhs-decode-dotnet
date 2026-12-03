using VHSDecode.Core.Rf;
using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RawFlacSampleCountPolicyTests
{
    private const string StreamInfo =
        "664c6143800000221000100000000000000009c400f00000000000000000000000000000000000000000";

    [Theory]
    [InlineData("fff9c008c28266", 4_226L, null)]
    [InlineData("fff8c00800affff8c00801a8fff8c00802a1fff86008031fd9", 12_320L, 12_288L)]
    public async Task PreviewUsesTheStrictIndexBeforeTheBroaderTailProbe(
        string frameHeaders, long tailTotal, long? indexTotal)
    {
        string path = Path.Combine(Path.GetTempPath(), $"vhsdecode-preview-flac-policy-{Guid.NewGuid():N}.ldf");
        try
        {
            // The index and tail probes validate header coordinates, so payload bytes are unnecessary here.
            File.WriteAllBytes(path, Convert.FromHexString(StreamInfo + frameHeaders));
            Assert.Equal(indexTotal.HasValue, RawFlacFrameIndex.TryOpen(path, out RawFlacFrameIndex? index));
            Assert.Equal(indexTotal, index?.TotalSamples);
            Assert.True(RawFlacSampleCountProbe.TryGetTotalSamples(path, out long probedSamples));
            Assert.Equal(tailTotal, probedSamples);

            double duration = await PreviewSourceProbe.GetDurationSecondsAsync(
                path, 40_000_000, "ffprobe-must-not-run", TestContext.Current.CancellationToken);
            Assert.Equal(indexTotal ?? tailTotal, checked((long)Math.Round(duration * 40_000_000)));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
