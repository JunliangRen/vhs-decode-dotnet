namespace VHSDecode.Core.HiFi;

internal readonly record struct BetaHiFiRfGeometry(double InputRateHz, int ContextRfSamples, int EmitRfSamples)
{
    internal const int IqRate = 500_000;
    internal const int ContextIqSamples = IqRate / 4;
    internal const int AudioRate = 48_000;
    internal const double FloatTiny = 1.1754943508222875e-38;

    internal static bool SupportsInputRate(double rate) => rate is 20_000_000 or 40_000_000;

    internal static long CalculateAudioFrames(long rfSamples, double inputRateHz)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rfSamples);
        if (!SupportsInputRate(inputRateHz))
        {
            throw new ArgumentOutOfRangeException(nameof(inputRateHz));
        }

        // 48000/rate reduces to 3/1250 or 3/2500. Round exact half frames
        // to even without double-operation-order errors or multiplying a long
        // RF count by 48000 (which would overflow on long recordings).
        long denominator = inputRateHz == 20_000_000 ? 1250 : 2500;
        long numeratorRemainder = (rfSamples % denominator) * 3;
        long frames = checked((rfSamples / denominator) * 3 + numeratorRemainder / denominator);
        long remainder = numeratorRemainder % denominator;
        if (remainder * 2 > denominator || (remainder * 2 == denominator && (frames & 1) != 0))
        {
            frames = checked(frames + 1);
        }

        return frames;
    }

    internal static void ValidateBlock(BetaHiFiIqBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        if (block.FmHz.Length != 4 || block.Power.Length != 4 || block.InstantPower.Length != 4 ||
            block.FmHz.Any(x => x is null) || block.Power.Any(x => x is null) || block.InstantPower.Any(x => x is null))
        {
            throw new ArgumentException("Beta IQ requires four carrier branches.", nameof(block));
        }

        int count = block.Length;
        if (count < 2 * ContextIqSamples || block.FmHz.Any(x => x.Length != count) ||
            block.Power.Any(x => x.Length != count) || block.InstantPower.Any(x => x.Length != count))
        {
            throw new ArgumentException("Beta IQ branch lengths or context are invalid.", nameof(block));
        }
    }

    internal void ValidateEmission(BetaHiFiIqBlock block, int count)
    {
        int rfSamplesPerIq = checked((int)InputRateHz / IqRate);
        int expectedIqLength = checked((block.RfSamples + rfSamplesPerIq - 1) / rfSamplesPerIq - 1);
        if (count <= 0 || count > EmitRfSamples || block.RfSamples != checked(count + 2 * ContextRfSamples)
            || block.Length != expectedIqLength)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Central RF count and discriminator length must match this contextual block.");
        }
    }
}
