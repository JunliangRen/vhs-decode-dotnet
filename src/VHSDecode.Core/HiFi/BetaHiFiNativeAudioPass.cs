using System.Globalization;
using System.Runtime.InteropServices;

namespace VHSDecode.Core.HiFi;

internal readonly record struct BetaHiFiNativeAudioSummary(long InputSamples, long AudioFrames, int BlockCount, float Peak);

internal static class BetaHiFiNativeAudioPass
{
    internal static BetaHiFiNativeAudioSummary Decode(
        BetaHiFiRfDecoder decoder,
        BetaHiFiBlockFramer framer,
        Stream native,
        HiFiProgressReporter reporter,
        CancellationToken cancellationToken)
    {
        var calibrationBlocks = new List<BetaHiFiIqBlock>(3);
        var calibrationLengths = new List<int>(3);
        var calibrationStarts = new List<long>(3);
        int blockCount = 0;
        for (int i = 0; i < 3 && framer.ReadNext(cancellationToken) is { } window; i++)
        {
            calibrationBlocks.Add(decoder.Analyze(window.Samples.Span));
            calibrationLengths.Add(window.EmitSamples);
            calibrationStarts.Add(window.StartSample);
            reporter.ReportInput(framer.InputSamplesRead, ++blockCount);
        }

        if (calibrationBlocks.Count == 0)
            throw new InvalidDataException("Betamax HiFi input contains no RF samples.");

        BetaHiFiRfCalibration calibration = decoder.Calibrate(calibrationBlocks, calibrationLengths);
        reporter.ReportMessage(string.Create(CultureInfo.InvariantCulture,
            $"Beta HiFi: calibration complete; {calibration.TimingAnchorGroup} timing anchor, "
            + $"A/B gaps {calibration.AToBGap.Right - calibration.AToBGap.Left}/"
            + $"{calibration.BToAGap.Right - calibration.BToAGap.Left} samples at 500 kHz."));
        float rawPeak = 0;
        long frames = 0;
        void SaveNative(BetaHiFiIqBlock iq, int emit, long start)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HiFiDecodedBlock decoded = decoder.Decode(iq, calibration, emit, start);
            var stereo = new float[checked(decoded.Left.Length * 2)];
            for (int n = 0; n < decoded.Left.Length; n++)
            {
                float left = decoded.Left[n], right = decoded.Right[n];
                if (!float.IsFinite(left) || !float.IsFinite(right)
                    || MathF.Abs(left) >= 1 || MathF.Abs(right) >= 1)
                    throw new InvalidDataException("Beta native audio exceeds its calibrated PCM24 range before compensation.");
                rawPeak = Math.Max(rawPeak, Math.Max(MathF.Abs(left), MathF.Abs(right)));
                stereo[n * 2] = left;
                stereo[n * 2 + 1] = right;
            }
            native.Write(MemoryMarshal.AsBytes(stereo.AsSpan()));
            frames = checked(frames + decoded.Left.Length);
        }

        for (int i = 0; i < calibrationBlocks.Count; i++)
            SaveNative(calibrationBlocks[i], calibrationLengths[i], calibrationStarts[i]);
        calibrationBlocks.Clear();

        while (framer.ReadNext(cancellationToken) is { } window)
        {
            SaveNative(decoder.Analyze(window.Samples.Span), window.EmitSamples, window.StartSample);
            reporter.ReportInput(framer.InputSamplesRead, ++blockCount);
        }

        long expectedFrames = BetaHiFiRfGeometry.CalculateAudioFrames(framer.InputSamplesRead, decoder.InputRateHz);
        if (frames != expectedFrames)
            throw new InvalidDataException("Beta HiFi RF/audio frame accounting does not match.");

        return new(framer.InputSamplesRead, frames, blockCount, rawPeak);
    }
}
