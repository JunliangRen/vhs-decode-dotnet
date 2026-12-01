using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RfSharpnessEqualizerTests
{
    [Fact]
    public void InvalidOptionsDoNotReplaceAnEstablishedFilterOrItsContinuation()
    {
        const double sampleRateHz = 100.0;
        var valid = new SharpnessEqOptions(Level: 0.5, CornerHz: 16.0, TransitionHz: 4.0, OrderLimit: 2);
        SharpnessEqOptions invalid = valid with { CornerHz = sampleRateHz / 2.0 };
        double[] firstBlock = Enumerable.Range(0, 32).Select(i => Math.Sin(i * 0.9)).ToArray();
        double[] secondBlock = Enumerable.Range(32, 32).Select(i => Math.Sin(i * 0.9)).ToArray();

        using var reference = new RfDemodulator(sampleRateHz);
        using var demodulator = new RfDemodulator(sampleRateHz);
        Assert.Equal(reference.ApplySharpnessEqStateful(firstBlock, valid),
            demodulator.ApplySharpnessEqStateful(firstBlock, valid));

        Assert.Throws<ArgumentOutOfRangeException>(() => demodulator.ApplySharpnessEqStateful(secondBlock, invalid));
        Assert.Throws<ArgumentOutOfRangeException>(() => demodulator.ApplySharpnessEqStateful(secondBlock, invalid));

        Assert.Equal(reference.ApplySharpnessEqStateful(secondBlock, valid),
            demodulator.ApplySharpnessEqStateful(secondBlock, valid));
    }
}
