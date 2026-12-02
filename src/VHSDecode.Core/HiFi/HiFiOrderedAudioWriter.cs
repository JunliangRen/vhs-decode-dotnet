namespace VHSDecode.Core.HiFi;

internal sealed class HiFiOrderedAudioWriter(
    HiFiDecodeOptions options,
    HiFiDecodePlan plan,
    HiFiOutputWriter output,
    HiFiProgressReporter progressReporter,
    HiFiBlockFramer framer,
    IHiFiPreviewSink? previewSink)
{
    private readonly HiFiAudioPostProcessor _postProcessor = new(options);
    private readonly SortedDictionary<int, HiFiDecodeBlockResult> _pending = new();
    private int _firstOutputWritten;
    private int _nextBlock;
    private long _audioFrames;

    internal bool HasWrittenFirstBlock() => Volatile.Read(ref _firstOutputWritten) != 0;

    internal void Publish(HiFiDecodeBlockResult result, CancellationToken cancellationToken)
    {
        if (!_pending.TryAdd(result.BlockNumber, result))
        {
            throw new InvalidDataException(
                $"HiFi block {result.BlockNumber} was decoded more than once.");
        }

        while (_pending.Remove(_nextBlock, out HiFiDecodeBlockResult? ordered))
        {
            if (_nextBlock == 0)
            {
                output.WriteInitialPadding(plan.BlockOverlap.FinalAudioSamples);
            }

            progressReporter.ReportBias(ordered.Decoded, options.AudioMode, plan.Afe);
            HiFiPostProcessedBlock processed = _postProcessor.Process(ordered.Decoded, ordered.BlockNumber);
            output.Write(processed);
            if (_nextBlock == 0)
            {
                Volatile.Write(ref _firstOutputWritten, 1);
            }

            previewSink?.Write(processed.Stereo, cancellationToken);
            _audioFrames = checked(_audioFrames + processed.Left.Length);
            progressReporter.ReportOutput(framer.InputSamplesRead, _audioFrames, framer.BlockCount);
            _nextBlock++;
        }
    }

    internal HiFiStreamingDecodeResult Complete()
    {
        if (_pending.Count != 0 || _nextBlock != framer.BlockCount)
        {
            throw new InvalidDataException(
                $"HiFi decode ended with a missing block. Expected {_nextBlock}, produced {framer.BlockCount}.");
        }

        return new HiFiStreamingDecodeResult(
            framer.InputSamplesRead,
            _audioFrames,
            _nextBlock,
            _postProcessor.PeakLeft,
            _postProcessor.PeakRight);
    }
}
