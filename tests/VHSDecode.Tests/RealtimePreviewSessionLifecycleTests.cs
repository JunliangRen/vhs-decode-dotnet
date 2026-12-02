using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RealtimePreviewSessionLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedPreviewKeepsSeparateFieldSinksClocksAndSignalScopes(bool pal)
    {
        PreviewFrameTests.RequireNativeRealtime();
        const int rate = 20_000_000;
        const int nestedStartSeconds = 2;
        const int resetStartSeconds = 4;
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        short[] samples = CvbsTestSignal.Create(pal);
        var options = new RealtimePreviewOptions(
            PreviewSourceFormat.Cvbs, pal ? PreviewVideoStandard.Pal : PreviewVideoStandard.Ntsc, rate);

        List<PreviewField> nestedFields = [];
        bool processingNested = false;
        using var nested = new RealtimePreviewSession(options with { DecodeThreads = 2 }, field =>
        {
            Assert.True(processingNested);
            Assert.True(field.SignalYuv.IsEmpty);
            nestedFields.Add(field);
        });

        List<PreviewField> outerFields = [];
        bool startNestedOnFirstField = true;
        using var outer = new RealtimePreviewSession(options with { IncludeSignalScopes = true }, field =>
        {
            Assert.False(processingNested);
            Assert.Equal(field.Width * field.Height * 3, field.SignalYuv.Length);
            outerFields.Add(field);
            if (startNestedOnFirstField)
            {
                startNestedOnFirstField = false;
                processingNested = true;
                try
                {
                    nested.Process(samples, nestedStartSeconds * rate, cancellation);
                }
                finally
                {
                    processingNested = false;
                }
            }
        });

        outer.Process(samples, 0, cancellation);

        Assert.True(outer.LockStatus.VerticalLocked);
        Assert.True(nested.LockStatus.VerticalLocked);
        Assert.True(outerFields.Count >= 4);
        Assert.Equal(outerFields.Count, nestedFields.Count);
        for (int i = 0; i < outerFields.Count; i++)
        {
            AssertClockOffset(outerFields[i], nestedFields[i], nestedStartSeconds);
            Assert.Equal(outerFields[i].IsTopField, nestedFields[i].IsTopField);
        }

        PreviewField first = outerFields[0];
        short[] saved = first.SignalYuv.ToArray();
        Assert.Contains(saved, static value => value != 0);

        outer.Reset();

        Assert.False(outer.LockStatus.VerticalLocked);
        Assert.True(nested.LockStatus.VerticalLocked);
        outerFields.Clear();
        outer.Process(samples, resetStartSeconds * rate, cancellation);

        Assert.Equal(nestedFields.Count, outerFields.Count);
        AssertClockOffset(first, outerFields[0], resetStartSeconds);
        Assert.Equal(first.IsTopField, outerFields[0].IsTopField);
        Assert.Equal(saved, first.SignalYuv.ToArray());
        Assert.Equal(saved, outerFields[0].SignalYuv.ToArray());
    }

    private static void AssertClockOffset(PreviewField original, PreviewField shifted, int seconds)
    {
        // Source positions are converted to TimeSpan independently at each origin.
        long tickError = (shifted.Timestamp - original.Timestamp).Ticks - TimeSpan.FromSeconds(seconds).Ticks;
        Assert.InRange(tickError, -1L, 1L);
    }
}
