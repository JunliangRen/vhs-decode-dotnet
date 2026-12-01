using System.Runtime.InteropServices;
using System.Security.Cryptography;
using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RealtimePreviewRenderTests
{
    [Theory]
    [InlineData(true, 20_000_000, PreviewRegion.ActiveVideo)]
    [InlineData(false, 20_000_000, PreviewRegion.FullRaster)]
    [InlineData(true, 40_000_000, PreviewRegion.FullRaster)]
    [InlineData(false, 40_000_000, PreviewRegion.ActiveVideo)]
    public void CvbsFieldPixelsAndScopesSurviveDifferentFeedAndWorkerBoundaries(
        bool pal, int rate, PreviewRegion region)
    {
        PreviewFrameTests.RequireNativeRealtime();
        short[] signal = CvbsTestSignal.Create(pal);
        if (rate == 40_000_000)
        {
            var doubleRate = new short[signal.Length * 2];
            for (int i = 0; i < signal.Length; i++)
            {
                doubleRate[2 * i] = signal[i];
                doubleRate[2 * i + 1] = signal[i];
            }
            signal = doubleRate;
        }

        var options = new RealtimePreviewOptions(PreviewSourceFormat.Cvbs,
            pal ? PreviewVideoStandard.Pal : PreviewVideoStandard.Ntsc, rate)
        {
            Region = region,
            IncludeSignalScopes = true
        };
        const long firstSample = 8_000_001;
        FieldOutput[] singleFeed = Capture(options with { DecodeThreads = 1 }, signal, firstSample, signal.Length);
        FieldOutput[] fragmented = Capture(options with { DecodeThreads = 4 }, signal, firstSample, 71_189);

        Assert.True(singleFeed.Length >= 3);
        Assert.Equal(singleFeed, fragmented);
        for (int i = 1; i < singleFeed.Length; i++)
        {
            Assert.True(singleFeed[i - 1].Timestamp < singleFeed[i].Timestamp);
            Assert.NotEqual(singleFeed[i - 1].IsTopField, singleFeed[i].IsTopField);
        }
    }

    private static FieldOutput[] Capture(RealtimePreviewOptions options, short[] samples, long origin, int chunk)
    {
        var result = new List<FieldOutput>();
        using var session = new RealtimePreviewSession(options, field =>
        {
            Assert.Equal(field.Width * field.Height * 4, field.Bgra.Length);
            Assert.Equal(field.Width * field.Height * 3, field.SignalYuv.Length);
            result.Add(new FieldOutput(field.Timestamp, field.IsTopField, field.RasterRect, field.ActiveVideoRect,
                Convert.ToHexString(SHA256.HashData(field.Bgra.Span)),
                Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(field.SignalYuv.Span)))));
        });

        CancellationToken token = TestContext.Current.CancellationToken;
        for (int start = 0; start < samples.Length; start += chunk)
            session.Process(samples.AsSpan(start, Math.Min(chunk, samples.Length - start)), origin + start, token);

        return result.ToArray();
    }

    private sealed record FieldOutput(TimeSpan Timestamp, bool IsTopField, PreviewRectangle Raster,
        PreviewRectangle Active, string Bgra, string Signal);
}
