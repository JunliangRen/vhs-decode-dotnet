using System.Runtime.InteropServices;

namespace VHSDecode.Core.HiFi;

internal static class BetaHiFiAudioOutputPass
{
    internal static HiFiStreamingDecodeResult Write(
        HiFiDecodeOptions options,
        Stream native,
        Stream compensated,
        BetaHiFiNativeAudioSummary nativeAudio,
        HiFiOutputWriter output,
        HiFiProgressReporter reporter,
        CancellationToken cancellationToken)
    {
        reporter.ReportMessage("Beta HiFi: applying continuous default compensation (offline audio pass).");
        native.Position = 0;
        long frames = nativeAudio.AudioFrames;
        float processedPeak = 0;
        long processedFrames = 0;
        BetaHiFiAudioProcessor.ProcessFile(native, frames, block =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            processedPeak = Math.Max(processedPeak, Math.Max(block.LeftPeak, block.RightPeak));
            compensated.Write(MemoryMarshal.AsBytes(block.Stereo.AsSpan()));
            processedFrames = checked(processedFrames + block.Left.Length);
        }, options.EnableDeemphasis, options.EnableExpander, options.BetaReferenceOffsetDb, cancellationToken);
        if (processedFrames != frames)
            throw new InvalidDataException("Beta compensation changed the number of audio frames.");

        double commonHeadroom = Math.Min(1.0, .90 / Math.Max(nativeAudio.Peak, processedPeak));
        compensated.Position = 0;
        var samples = new float[4_800 * 2];
        long writtenFrames = 0;
        float leftPeak = 0, rightPeak = 0;
        while (writtenFrames < frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = checked((int)Math.Min(4_800, frames - writtenFrames));
            compensated.ReadExactly(MemoryMarshal.AsBytes(samples.AsSpan(0, count * 2)));
            var left = new float[count];
            var right = new float[count];
            for (int i = 0; i < count; i++)
            {
                left[i] = samples[i * 2];
                right[i] = samples[i * 2 + 1];
            }
            HiFiPostProcessedBlock final = PrepareOutput(
                new HiFiPostProcessedBlock(left, right, [], 0, 0), options.AudioMode,
                commonHeadroom * options.Gain);
            output.Write(final);
            leftPeak = Math.Max(leftPeak, final.LeftPeak);
            rightPeak = Math.Max(rightPeak, final.RightPeak);
            writtenFrames += count;
            if (writtenFrames == frames || writtenFrames % BetaHiFiRfGeometry.AudioRate == 0)
                reporter.ReportOutput(nativeAudio.InputSamples, writtenFrames, nativeAudio.BlockCount);
        }

        return new HiFiStreamingDecodeResult(nativeAudio.InputSamples, writtenFrames,
            nativeAudio.BlockCount, leftPeak, rightPeak);
    }

    // Gain and channel selection follow the shared stereo detector, never feed it.
    internal static HiFiPostProcessedBlock PrepareOutput(HiFiPostProcessedBlock block, string mode, double gain)
    {
        if (block.Left.Length != block.Right.Length || !double.IsFinite(gain) || gain < 0)
            throw new ArgumentException("Invalid Beta output channels or gain.");
        var left = new float[block.Left.Length];
        var right = new float[block.Left.Length];
        var stereo = new float[checked(block.Left.Length * 2)];
        float lp = 0, rp = 0;
        for (int i = 0; i < left.Length; i++)
        {
            double l = block.Left[i], r = block.Right[i];
            (l, r) = mode switch
            {
                "s" or "d" => (l, r),
                "ms" or "dms" => ((l + r) * .5, (l - r) * .5),
                "l" => (l, l),
                "r" => (r, r),
                "sum" => ((l + r) * .5, (l + r) * .5),
                _ => throw new ArgumentException("Unsupported Beta audio mode.", nameof(mode))
            };
            left[i] = (float)(l * gain);
            right[i] = (float)(r * gain);
            if (!float.IsFinite(left[i]) || !float.IsFinite(right[i]))
                throw new InvalidDataException("Beta output gain produced nonfinite samples.");
            stereo[i * 2] = left[i];
            stereo[i * 2 + 1] = right[i];
            lp = Math.Max(lp, MathF.Abs(left[i]));
            rp = Math.Max(rp, MathF.Abs(right[i]));
        }
        return new HiFiPostProcessedBlock(left, right, stereo, lp, rp);
    }
}
