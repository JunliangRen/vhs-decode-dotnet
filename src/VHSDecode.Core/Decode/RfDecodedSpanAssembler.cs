using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

/// <summary>Collects a requested RF span after each block becomes available to the stream scheduler.</summary>
internal sealed class RfDecodedSpanAssembler
{
    private readonly RfBlockOutputWindow _outputWindow;
    private readonly RfReadWindow _window;
    private readonly RfSpanBuffers? _buffers;
    private readonly bool _retainRfDiagnosticChannels;
    private readonly bool _useFloat32Sync;
    private readonly bool _compactRfHighPass;
    private readonly bool _includeEnvelope;
    private readonly int _rfHighPassOffset;
    private readonly int _decodedSampleCount;
    private readonly int _offset;
    private readonly double[] _input;
    private readonly double[] _demodRaw;
    private readonly byte[]? _rawDemodMask;
    private readonly double[] _videoLowPass;
    private readonly float[]? _videoLowPassFloat32;
    private readonly double[] _rfHighPass;
    private readonly float[]? _rfHighPassFloat32;
    private short[]? _efm;
    private double[]? _audioLeft;
    private double[]? _audioRight;
    private double[]? _videoBurst;
    private double[]? _videoPilot;
    private int _audioDecimationFactor;
    private int _audioDestination;
    private int _destination;

    internal RfDecodedSpanAssembler(
        RfBlockOutputWindow outputWindow,
        RfReadWindow window,
        RfSpanBuffers? buffers,
        bool retainRfDiagnosticChannels,
        bool useFloat32Sync,
        bool useFloat32Video,
        bool projectRawDemod,
        bool compactRfHighPass,
        bool includeEnvelope,
        int rfHighPassOffset)
    {
        _outputWindow = outputWindow;
        _window = window;
        _buffers = buffers;
        _retainRfDiagnosticChannels = retainRfDiagnosticChannels;
        _useFloat32Sync = useFloat32Sync;
        _compactRfHighPass = compactRfHighPass;
        _includeEnvelope = includeEnvelope;
        _rfHighPassOffset = rfHighPassOffset;
        _decodedSampleCount = window.DecodedSampleCount;
        _offset = window.Offset;

        int length = window.Length;
        _input = retainRfDiagnosticChannels ? buffers?.Input ?? new double[length] : [];
        Video = useFloat32Video ? [] : buffers?.Video ?? new double[length];
        VideoFloat32 = useFloat32Video ? buffers?.VideoFloat32 ?? new float[length] : null;
        _demodRaw = retainRfDiagnosticChannels && !projectRawDemod
            ? buffers?.DemodRaw ?? new double[length]
            : [];
        _rawDemodMask = !projectRawDemod
            ? null
            : buffers?.LdRawDemodNyquistMask
                ?? throw new InvalidOperationException("A raw demod mask requires the private field lease.");
        Envelope = buffers?.Envelope ?? new double[length];
        _videoLowPass = useFloat32Sync ? [] : buffers?.VideoLowPass ?? new double[length];
        _videoLowPassFloat32 = useFloat32Sync ? buffers?.VideoLowPassFloat32 ?? new float[length] : null;
        _rfHighPass = retainRfDiagnosticChannels && !compactRfHighPass
            ? buffers?.RfHighPass ?? new double[length]
            : [];
        _rfHighPassFloat32 = !compactRfHighPass
            ? null
            : buffers?.LdRfHighPassFloat32
                ?? throw new InvalidOperationException("Compact RF high-pass requires a private field lease.");
    }

    internal double[] Video { get; }
    internal float[]? VideoFloat32 { get; }
    internal double[] Envelope { get; }
    internal double[]? Chroma { get; private set; }

    private void AppendAnalogAudio(LaserDiscAnalogAudioBlock audio)
    {
        if (_audioDecimationFactor == 0)
        {
            _audioDecimationFactor = audio.DecimationFactor;
            int totalAudioDecoded = checked(_decodedSampleCount / _audioDecimationFactor);
            if (_buffers is null)
            {
                _audioLeft = new double[totalAudioDecoded];
                _audioRight = new double[totalAudioDecoded];
            }
            else
            {
                (_audioLeft, _audioRight) = _buffers.GetAudio(totalAudioDecoded);
            }
        }

        _outputWindow.CopyTrimmed(audio, _audioLeft!, _audioRight!, _audioDestination);
        _audioDestination += _outputWindow.AudioBlockStride(_audioDecimationFactor);
    }

    private void AppendRawDemod(RfDemodulatedBlock demodulated, int blockDestination)
    {
        if (_rawDemodMask is null)
        {
            _outputWindow.CopyTrimmedWindow(demodulated.DemodRaw, _demodRaw, blockDestination, _offset);
            return;
        }

        byte[] blockMask = demodulated.LdRawDemodNyquistMask
            ?? throw new InvalidOperationException("The private Exact block lost its raw demod mask.");
        _outputWindow.CopyTrimmedMaskWindow(blockMask, _rawDemodMask, blockDestination, _offset);
    }

    private void AppendHighPass(RfDemodulatedBlock demodulated, int blockDestination)
    {
        int sourceOffset = _outputWindow.BlockCut - _rfHighPassOffset;
        if (_rfHighPassFloat32 is null)
        {
            _outputWindow.CopyTrimmedWindow(demodulated.RfHighPass, _rfHighPass, blockDestination, _offset, sourceOffset);
            return;
        }

        float[] packed = demodulated.LdRfHighPassFloat32
            ?? throw new InvalidOperationException("Compact RF high-pass cache block is missing.");
        _outputWindow.CopyTrimmedWindow(packed, _rfHighPassFloat32, blockDestination, _offset, sourceOffset);
    }

    internal void AppendBlock(RfPipelineBlock pipelineBlock)
    {
        if (_retainRfDiagnosticChannels)
        {
            _outputWindow.CopyTrimmedWindow(pipelineBlock.Input, _input, _destination, _offset);
            AppendRawDemod(pipelineBlock.Demodulated, _destination);
            AppendHighPass(pipelineBlock.Demodulated, _destination);
        }

        if (VideoFloat32 is null)
        {
            _outputWindow.CopyVideoWindow(pipelineBlock.Demodulated, Video, _destination, _offset);
        }
        else
        {
            _outputWindow.CopyVideoWindow(pipelineBlock.Demodulated, VideoFloat32, _destination, _offset);
        }
        _outputWindow.CopyEnvelopeWindow(
            pipelineBlock.Demodulated,
            Envelope,
            _destination,
            _offset,
            _includeEnvelope);
        if (_videoLowPass.Length > 0)
        {
            _outputWindow.CopyVideoLowPassWindow(
                pipelineBlock.Demodulated,
                _videoLowPass,
                _destination,
                _offset);
        }
        if (_videoLowPassFloat32 is not null)
        {
            _outputWindow.CopyVideoLowPassWindow(
                pipelineBlock.Demodulated,
                _videoLowPassFloat32,
                _destination,
                _offset);
        }
        if (pipelineBlock.Demodulated.Chroma is not null)
        {
            Chroma ??= _buffers?.GetChroma() ?? new double[_window.Length];
            _outputWindow.CopyTrimmedWindow(pipelineBlock.Demodulated.Chroma, Chroma, _destination, _offset);
        }
        else if (pipelineBlock.Demodulated.ChromaFloat32 is not null)
        {
            Chroma ??= _buffers?.GetChroma() ?? new double[_window.Length];
            _outputWindow.CopyTrimmedWindow(pipelineBlock.Demodulated.ChromaFloat32, Chroma, _destination, _offset);
        }

        if (RfBlockOutputWindow.HasVideoBurst(pipelineBlock.Demodulated))
        {
            _videoBurst ??= _buffers?.GetVideoBurst() ?? new double[_window.Length];
            _outputWindow.CopyVideoBurstWindow(pipelineBlock.Demodulated, _videoBurst, _destination, _offset);
        }

        if (pipelineBlock.Demodulated.VideoPilot is not null)
        {
            _videoPilot ??= _buffers?.GetVideoPilot() ?? new double[_window.Length];
            _outputWindow.CopyTrimmedWindow(pipelineBlock.Demodulated.VideoPilot, _videoPilot, _destination, _offset);
        }

        if (pipelineBlock.Demodulated.Efm is not null)
        {
            _efm ??= _buffers?.GetEfm() ?? new short[_window.Length];
            _outputWindow.CopyTrimmedWindow(pipelineBlock.Demodulated.Efm, _efm, _destination, _offset);
        }

        if (pipelineBlock.Demodulated.AnalogAudio is not null)
        {
            AppendAnalogAudio(pipelineBlock.Demodulated.AnalogAudio);
        }

        _destination += _outputWindow.BlockStride;
    }

    internal void AppendBlocksParallel(
        RfPipelineBlock[] pipelineBlocks,
        ParallelOptions parallelOptions,
        bool syncOnly)
    {
        bool hasChroma = false;
        bool hasEfm = false;
        bool hasVideoBurst = false;
        bool hasVideoPilot = false;
        for (int i = 0; i < pipelineBlocks.Length; i++)
        {
            RfDemodulatedBlock demodulated = pipelineBlocks[i].Demodulated;
            hasChroma |= demodulated.Chroma is not null || demodulated.ChromaFloat32 is not null;
            hasEfm |= demodulated.Efm is not null;
            hasVideoBurst |= RfBlockOutputWindow.HasVideoBurst(demodulated);
            hasVideoPilot |= demodulated.VideoPilot is not null;
        }

        Chroma = hasChroma
            ? _buffers?.GetChroma() ?? new double[_window.Length]
            : null;
        _efm = hasEfm
            ? _buffers?.GetEfm() ?? new short[_window.Length]
            : null;
        _videoBurst = hasVideoBurst
            ? _buffers?.GetVideoBurst() ?? new double[_window.Length]
            : null;
        _videoPilot = hasVideoPilot
            ? _buffers?.GetVideoPilot() ?? new double[_window.Length]
            : null;

        ParallelWithDrain.For(0, pipelineBlocks.Length, parallelOptions, blockIndex =>
        {
            int blockDestination = checked(blockIndex * _outputWindow.BlockStride);
            RfPipelineBlock pipelineBlock = pipelineBlocks[blockIndex];
            RfDemodulatedBlock demodulated = pipelineBlock.Demodulated;
            if (_videoLowPass.Length > 0)
            {
                _outputWindow.CopyVideoLowPassWindow(
                    demodulated,
                    _videoLowPass,
                    blockDestination,
                    _offset);
            }
            if (_videoLowPassFloat32 is not null)
            {
                _outputWindow.CopyVideoLowPassWindow(
                    demodulated,
                    _videoLowPassFloat32,
                    blockDestination,
                    _offset);
            }
            if (syncOnly)
            {
                return;
            }

            if (_retainRfDiagnosticChannels)
            {
                _outputWindow.CopyTrimmedWindow(pipelineBlock.Input, _input, blockDestination, _offset);
                AppendRawDemod(demodulated, blockDestination);
                AppendHighPass(demodulated, blockDestination);
            }

            if (VideoFloat32 is null)
            {
                _outputWindow.CopyVideoWindow(demodulated, Video, blockDestination, _offset);
            }
            else
            {
                _outputWindow.CopyVideoWindow(demodulated, VideoFloat32, blockDestination, _offset);
            }
            _outputWindow.CopyEnvelopeWindow(
                demodulated,
                Envelope,
                blockDestination,
                _offset,
                _includeEnvelope);
            if (Chroma is not null && demodulated.Chroma is { } blockChroma)
            {
                _outputWindow.CopyTrimmedWindow(blockChroma, Chroma, blockDestination, _offset);
            }
            else if (Chroma is not null && demodulated.ChromaFloat32 is { } blockChromaFloat32)
            {
                _outputWindow.CopyTrimmedWindow(blockChromaFloat32, Chroma, blockDestination, _offset);
            }

            if (_efm is not null && demodulated.Efm is { } blockEfm)
            {
                _outputWindow.CopyTrimmedWindow(blockEfm, _efm, blockDestination, _offset);
            }

            if (_videoBurst is not null)
            {
                _outputWindow.CopyVideoBurstWindow(demodulated, _videoBurst, blockDestination, _offset);
            }

            if (_videoPilot is not null && demodulated.VideoPilot is { } blockVideoPilot)
            {
                _outputWindow.CopyTrimmedWindow(blockVideoPilot, _videoPilot, blockDestination, _offset);
            }
        });

        if (syncOnly)
        {
            return;
        }

        foreach (RfPipelineBlock pipelineBlock in pipelineBlocks)
        {
            if (pipelineBlock.Demodulated.AnalogAudio is { } audio)
            {
                AppendAnalogAudio(audio);
            }
        }
    }

    internal RfDecodedSpan Build(
        LaserDiscRfBlockStage laserDisc,
        int workerThreads,
        RfBlockStreamDecoder.VhsPayloadMaterializer? stagedMaterializer)
    {
        LaserDiscAnalogAudioBlock? audioSpan = null;
        if (_audioLeft is not null && _audioRight is not null)
        {
            LaserDiscAnalogAudioBlock assembledAudio = laserDisc.ApplyAnalogAudioPhase2(
                new LaserDiscAnalogAudioBlock(_audioLeft, _audioRight, _audioDecimationFactor),
                workerThreads);
            int audioOffset = _offset / _audioDecimationFactor;
            int audioLength = Math.Min(
                assembledAudio.Left.Length - audioOffset,
                (int)Math.Ceiling((double)_window.Length / _audioDecimationFactor));
            audioSpan = new LaserDiscAnalogAudioBlock(
                Slice(assembledAudio.Left, audioOffset, audioLength),
                Slice(assembledAudio.Right, audioOffset, audioLength),
                _audioDecimationFactor,
                assembledAudio.UsesFloat32Storage);
        }

        return new RfDecodedSpan(
            _window.Start,
            _input,
            Video,
            _demodRaw,
            _includeEnvelope ? Envelope : null,
            _useFloat32Sync ? null : _videoLowPass,
            _compactRfHighPass ? null : _rfHighPass,
            _efm,
            audioSpan,
            Chroma,
            _videoBurst,
            _videoPilot)
        {
            AvailableSampleCountOverride = _window.Length,
            DeferredVhsPayload = stagedMaterializer,
            LdRfHighPassFloat32 = _rfHighPassFloat32,
            LdRawDemodNyquistMask = _rawDemodMask,
            VideoFloat32 = VideoFloat32,
            VideoLowPassFloat32 = _videoLowPassFloat32
        };
    }

    private static double[] Slice(double[] source, int offset, int length)
    {
        if (offset == 0 && length == source.Length)
        {
            return source;
        }

        var output = new double[length];
        Array.Copy(source, offset, output, 0, length);
        return output;
    }
}
