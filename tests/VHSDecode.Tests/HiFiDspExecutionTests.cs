using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.HiFi;
using Xunit;

namespace VHSDecode.Tests;

public sealed class HiFiDspExecutionTests
{
    [Theory]
    [InlineData("n", false)]
    [InlineData("p", false)]
    [InlineData("n", true)]
    public void StereoPairPreservesBothBlocksThroughFmAndAudioMixing(string standard, bool useIpp)
    {
        HiFiDecodeOptions options = Options() with
        {
            Standard = standard,
            AudioMode = HiFiConstants.AudioModeStereoMidSide,
            Gain = 1.25,
            DspBackend = useIpp ? DspBackend.IppFast : DspBackend.Exact,
            // This carrier deliberately exceeds the lookup limit and needs the IPP phase call.
            AfeLeftCarrierHz = useIpp ? 1_300_125 : 0.0
        };
        if (useIpp)
        {
            var info = IppTestRuntime.Require();
            TestCapability.Require(info.SupportsAtan2, IppTestRuntime.IsRequired,
                "Intel IPP phase functions are unavailable.");
        }

        using var batched = new HiFiBlockDecoder(options);
        using var serial = new HiFiBlockDecoder(options);
        IHiFiStereoPairDecoder pairDecoder = batched;
        float[] first = CreateRf(131_077, 0x12345678u);
        float[] second = CreateRf(131_077, 0x90abcdefu);
        first[8191] = -0.0f;
        second[8192] = float.Epsilon;

        Assert.Equal(Sse2.IsSupported, pairDecoder.CanDecodeStereoPairs);
        var result = pairDecoder.TryDecodeStereoPair(first, second);
        if (!Sse2.IsSupported)
        {
            Assert.Null(result);
            return;
        }

        Assert.True(result.HasValue);
        var (firstActual, secondActual) = result.GetValueOrDefault();
        Assert.NotEmpty(firstActual.Left);
        Assert.NotSame(firstActual.Left, secondActual.Left);
        AssertBlockBits(serial.Decode(first), firstActual);
        AssertBlockBits(serial.Decode(second), secondActual);
    }

    [Theory]
    [InlineData("mono-left")]
    [InlineData("mono-right")]
    [InlineData("fine-tune")]
    [InlineData("preview")]
    [InlineData("gnu-radio")]
    [InlineData("hilbert")]
    [InlineData("large")]
    public void WorkerOffersPairExecutionOnlyForItsCompatiblePlan(string exclusion)
    {
        HiFiDecodeOptions options = exclusion switch
        {
            "mono-left" => Options() with { AudioMode = HiFiConstants.AudioModeMonoLeft },
            "mono-right" => Options() with { AudioMode = HiFiConstants.AudioModeMonoRight },
            "fine-tune" => Options() with { AutoFineTune = true },
            "preview" => Options() with { Preview = true },
            "hilbert" => Options() with { DemodType = HiFiConstants.DemodHilbert },
            "large" => Options() with { InputRateHz = 10_000_000 },
            _ => Options()
        };
        Action<float[]>? gnuRadioSink = exclusion == "gnu-radio" ? _ => { } : null;
        using var decoder = new HiFiBlockDecoder(options, gnuRadioSink);

        Assert.False(((IHiFiStereoPairDecoder)decoder).CanDecodeStereoPairs);
    }

    [Fact]
    public void RejectedPairLeavesBothSourceBlocksAvailableForIndividualDecode()
    {
        HiFiDecodeOptions options = Options();
        using var batched = new HiFiBlockDecoder(options);
        using var reference = new HiFiBlockDecoder(options);
        IHiFiStereoPairDecoder pairDecoder = batched;
        float[] first = CreateRf(131_077, 1234);
        float[] second = CreateRf(131_077, 5678);
        float saved = second[8192];

        Assert.Null(pairDecoder.TryDecodeStereoPair(first, second.AsSpan(1)));
        second[8192] = BitConverter.UInt32BitsToSingle(0x7fc00001u);
        Assert.Null(pairDecoder.TryDecodeStereoPair(first, second));
        Assert.Equal(0x7fc00001u, BitConverter.SingleToUInt32Bits(second[8192]));
        second[8192] = saved;

        AssertBlockBits(reference.Decode(first), batched.Decode(first));
        AssertBlockBits(reference.Decode(second), batched.Decode(second));
    }

    [Theory]
    [InlineData("l")]
    [InlineData("r")]
    public void MonoOutputRetainsAliasAndBothGainPasses(string mode)
    {
        HiFiDecodeOptions options = Options() with { AudioMode = mode };
        using var unity = new HiFiBlockDecoder(options);
        using var amplified = new HiFiBlockDecoder(options with { Gain = 1.25 });
        float[] input = CreateRf(131_077, 2323);

        HiFiDecodedBlock original = unity.Decode(input);
        HiFiDecodedBlock actual = amplified.Decode(input);
        float[] expected = original.Left.Select(sample => (sample * 1.25f) * 1.25f).ToArray();

        Assert.Contains(original.Left, value => value != 0.0f);
        Assert.Same(actual.Left, actual.Right);
        AssertFloatBits(expected, actual.Left);
        float disabledDc = mode == "r" ? actual.LeftDc : actual.RightDc;
        Assert.Equal(0u, BitConverter.SingleToUInt32Bits(disabledDc));
    }

    [Theory]
    [InlineData("l", true)]
    [InlineData("r", false)]
    public void AutomaticTuningIsPerWorkerAndDoesNotRetuneTheMutedCarrier(string mode, bool leftActive)
    {
        HiFiDecodeOptions options = Options() with
        {
            AudioMode = mode,
            AutoFineTune = true
        };
        using var tuned = new HiFiBlockDecoder(options);
        using var untouched = new HiFiBlockDecoder(options);
        float[] input = CreateRf(131_077, 0xaf9031u);
        HiFiDemodulatedBlock untouchedBefore = untouched.DecodeDemodulated(input);
        HiFiDecodedBlock first = tuned.Decode(input);
        HiFiDemodulatedBlock tunedNext = tuned.DecodeDemodulated(input);
        HiFiDemodulatedBlock untouchedAfter = untouched.DecodeDemodulated(input);

        var afe = tuned.Plan.Afe;
        double nominal = leftActive ? afe.LeftCarrierHz : afe.RightCarrierHz;
        double deviation = leftActive ? afe.LeftCarrierDeviationHz : afe.RightCarrierDeviationHz;
        double dc = leftActive ? first.LeftDc : first.RightDc;
        double expectedTuning = Math.Clamp(
            Math.Round(nominal + (dc * deviation), MidpointRounding.ToEven),
            nominal - 10_000.0,
            nominal + 10_000.0);
        Assert.NotEqual(nominal, expectedTuning);
        Assert.Equal(expectedTuning, leftActive ? tuned.LeftCarrierHz : tuned.RightCarrierHz);
        Assert.Equal(leftActive ? afe.RightCarrierHz : afe.LeftCarrierHz,
            leftActive ? tuned.RightCarrierHz : tuned.LeftCarrierHz);
        Assert.Equal(afe.LeftCarrierHz, untouched.LeftCarrierHz);
        Assert.Equal(afe.RightCarrierHz, untouched.RightCarrierHz);
        float[] before = leftActive ? untouchedBefore.Left! : untouchedBefore.Right!;
        float[] after = leftActive ? untouchedAfter.Left! : untouchedAfter.Right!;
        float[] retuned = leftActive ? tunedNext.Left! : tunedNext.Right!;
        AssertFloatBits(before, after);
        Assert.False(before.AsSpan().SequenceEqual(retuned));
    }

    [Fact]
    public void GnuRadioCallbackReceivesTheTwoFilteredRfChannelsBeforeAudioDemodulation()
    {
        HiFiDecodeOptions options = Options();
        float[]? captured = null;
        using var decoder = new HiFiBlockDecoder(options, samples => captured = samples);
        float[] input = CreateRf(131_077, 5346);
        var afe = decoder.Plan.Afe;
        float[] left = new HiFiAfeFilter(decoder.Plan.IfRateHz, afe.LeftCarrierHz, afe.LeftNotchWidthHz).Apply(input);
        float[] right = new HiFiAfeFilter(decoder.Plan.IfRateHz, afe.RightCarrierHz, afe.RightNotchWidthHz).Apply(input);
        float[] expected = left.Zip(right, static (l, r) => l + r).ToArray();

        HiFiDemodulatedBlock result = decoder.DecodeDemodulated(input);

        Assert.NotNull(captured);
        AssertFloatBits(expected, captured);
        Assert.NotNull(result.Left);
        Assert.NotNull(result.Right);
        Assert.NotEqual(captured.Length, result.Left.Length);
    }

    private static HiFiDecodeOptions Options() =>
        HiFiDecodeOptions.FromCommand(new CommandLineParser().Parse(CliSpecs.HiFi,
            ["--frequency", "8", "-", "out.flac"])) with
        {
            HeadSwitchingInterpolation = false,
            DropoutCompensation = HiFiConstants.DropoutCompensationDisabled,
            ResamplerQuality = "low"
        };

    private static float[] CreateRf(int length, uint state)
    {
        var input = new float[length];
        for (int i = 0; i < input.Length; i++)
        {
            state = unchecked((state * 1_664_525) + 1_013_904_223);
            input[i] = ((int)(state >> 8) - 0x800000) / (float)0x800000;
        }

        return input;
    }

    private static void AssertBlockBits(HiFiDecodedBlock expected, HiFiDecodedBlock actual)
    {
        AssertFloatBits(expected.Left, actual.Left);
        AssertFloatBits(expected.Right, actual.Right);
        Assert.Equal(BitConverter.SingleToUInt32Bits(expected.LeftDc), BitConverter.SingleToUInt32Bits(actual.LeftDc));
        Assert.Equal(BitConverter.SingleToUInt32Bits(expected.RightDc), BitConverter.SingleToUInt32Bits(actual.RightDc));
    }

    private static void AssertFloatBits(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual) =>
        Assert.True(MemoryMarshal.AsBytes(expected).SequenceEqual(MemoryMarshal.AsBytes(actual)));
}
