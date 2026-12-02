using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using VHSDecode.Preview;

internal sealed class RealtimeTraceRunner
{
    private readonly Dictionary<string, string> _inputHashes = new(StringComparer.Ordinal);

    internal TraceCaseResult Run(TraceCase item, string input)
    {
        if (item.MinimumFields < 0 || item.MinimumAudioFrames < 0 || item.MinimumFinishAudioFrames < 0
            || item.MinimumOrderedAudioVideoBlocks < 0)
            throw new InvalidDataException($"{item.Name}: case minimum output counts must be nonnegative.");

        RealtimePreviewOptions options = item.GetOptions();
        using FileStream file = File.OpenRead(input);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(item.FileSampleStride);
        if (file.Length == 0 || file.Length % (sizeof(short) * (long)item.FileSampleStride) != 0)
            throw new InvalidDataException($"{item.Name}: input must have a whole number of 16-bit samples at the chosen stride.");
        if (!_inputHashes.TryGetValue(input, out string? inputHash))
        {
            inputHash = Hex(SHA256.HashData(file));
            _inputHashes.Add(input, inputHash);
        }

        long inputLength = file.Length / (sizeof(short) * (long)item.FileSampleStride);
        var trace = new TraceSession(options);
        using (trace)
        {
            foreach (TraceOperation operation in item.Operations)
            {
                if (operation.MinimumFields < 0 || operation.MinimumFields != 0 && operation.Kind != TraceOperationKind.Process)
                    throw new InvalidDataException($"{item.Name}: operation minimumFields must be nonnegative and is available only for Process.");

                switch (operation.Kind)
                {
                    case TraceOperationKind.Process:
                        int fieldsBefore = trace.FieldCount;
                        Feed(file, inputLength, item.FileSampleStride, operation, trace);
                        int fieldsEmitted = trace.FieldCount - fieldsBefore;
                        if (fieldsEmitted < operation.MinimumFields)
                            throw new InvalidDataException($"{item.Name}: Process starting at {operation.FirstSourceSample} emitted {fieldsEmitted} fields, expected at least {operation.MinimumFields}.");
                        break;
                    case TraceOperationKind.Reset:
                        trace.Reset();
                        break;
                    case TraceOperationKind.Finish:
                        trace.Finish();
                        break;
                    default:
                        throw new InvalidDataException($"Unknown trace operation {operation.Kind}.");
                }
            }
        }

        trace.VerifyRetainedOutput();
        trace.VerifyMinimums(item);
        return new TraceCaseResult(item.Name, options, inputHash, inputLength, item.FileSampleStride, trace.Calls);
    }

    private static void Feed(FileStream file, long inputLength, int stride, TraceOperation operation, TraceSession trace)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(operation.InputStart);
        ArgumentOutOfRangeException.ThrowIfNegative(operation.FirstSourceSample);
        ArgumentOutOfRangeException.ThrowIfNegative(operation.Samples);
        if (operation.Chunks is null || operation.Chunks.Length == 0 || operation.Chunks.Any(static size => size <= 0))
            throw new InvalidDataException("Process chunk sizes must be positive.");
        if (!operation.WrapInput && (operation.InputStart > inputLength || operation.Samples > inputLength - operation.InputStart))
            throw new InvalidDataException("Process range exceeds the input. Set WrapInput explicitly to loop the file.");

        if (operation.Samples == 0)
        {
            trace.Process([], operation.InputStart, operation.FirstSourceSample);
            return;
        }

        int maximumChunk = Math.Min(operation.Samples, operation.Chunks.Max());
        var samples = new short[maximumChunk];
        short[]? strided = stride == 1 ? null : new short[checked(maximumChunk * stride)];
        int consumed = 0;
        int chunkIndex = 0;
        while (consumed < operation.Samples)
        {
            int count = Math.Min(operation.Chunks[chunkIndex], operation.Samples - consumed);
            long inputOffset = checked(operation.InputStart + consumed);
            Fill(file, inputLength, stride, inputOffset % inputLength, samples.AsSpan(0, count), strided);
            trace.Process(samples.AsSpan(0, count), inputOffset, checked(operation.FirstSourceSample + consumed));
            consumed += count;
            chunkIndex = (chunkIndex + 1) % operation.Chunks.Length;
        }
    }

    private static void Fill(
        FileStream file, long inputLength, int stride, long offset, Span<short> samples, short[]? strided)
    {
        while (!samples.IsEmpty)
        {
            int count = (int)Math.Min(samples.Length, inputLength - offset);
            file.Position = checked(offset * stride * sizeof(short));
            Span<short> destination = samples[..count];
            Span<short> input = strided is null ? destination : strided.AsSpan(0, checked(count * stride));
            file.ReadExactly(MemoryMarshal.AsBytes(input));
            if (!BitConverter.IsLittleEndian)
            {
                for (int index = 0; index < input.Length; index++)
                    input[index] = BinaryPrimitives.ReverseEndianness(input[index]);
            }
            if (strided is not null)
            {
                for (int index = 0; index < destination.Length; index++)
                    destination[index] = input[index * stride];
            }
            samples = samples[count..];
            offset = 0;
        }
    }

    private static string Hash<T>(ReadOnlySpan<T> samples) where T : unmanaged
        => Hex(SHA256.HashData(MemoryMarshal.AsBytes(samples)));

    private static string Hex(byte[] digest) => Convert.ToHexStringLower(digest);

    private sealed class TraceSession : IDisposable
    {
        private readonly RealtimePreviewSession _session;
        private readonly RealtimePreviewOptions _options;
        private readonly int _callerThread = Environment.CurrentManagedThreadId;
        private readonly List<TraceCall> _calls = [];
        private List<TraceCallback> _callbacks = [];
        private PreviewField? _firstField;
        private FieldTrace? _firstFieldTrace;
        private PreviewAudioBlock? _firstAudio;
        private AudioTrace? _firstAudioTrace;

        internal TraceSession(RealtimePreviewOptions options)
        {
            _options = options;
            _session = new RealtimePreviewSession(
                options,
                options.AudioTrack == PreviewAudioTrack.VhsHiFi ? null : ReceiveField,
                options.AudioTrack == PreviewAudioTrack.None ? null : ReceiveAudio);
        }

        internal IReadOnlyList<TraceCall> Calls => _calls;

        internal int FieldCount { get; private set; }

        internal void Process(ReadOnlySpan<short> samples, long inputOffset, long sourceOffset)
        {
            PreviewLockStatus priorLock = _session.LockStatus;
            _session.Process(samples, sourceOffset);
            RecordCall(TraceOperationKind.Process, priorLock, inputOffset, sourceOffset, samples.Length);
        }

        internal void Reset()
        {
            PreviewLockStatus priorLock = _session.LockStatus;
            _session.Reset();
            RecordCall(TraceOperationKind.Reset, priorLock);
        }

        internal void Finish()
        {
            PreviewLockStatus priorLock = _session.LockStatus;
            _session.Finish();
            RecordCall(TraceOperationKind.Finish, priorLock);
        }

        internal void VerifyMinimums(TraceCase item)
        {
            int audio = 0;
            int finishAudio = 0;
            foreach (TraceCall call in _calls)
            {
                int frames = call.Callbacks.OfType<AudioTrace>().Sum(static audio => audio.Frames);
                audio += frames;
                if (call.Operation == TraceOperationKind.Finish)
                    finishAudio += frames;
            }

            if (item.MinimumOrderedAudioVideoBlocks > 0)
                VerifyOrderedAudioVideo(item);

            if (item.RequireColorLock && !_calls.Any(static call => call.Operation == TraceOperationKind.Process
                && call.LockAfter.ColorLocked == true
                && call.Callbacks.Any(static callback => callback is FieldTrace { CallbackLock.ColorLocked: true })))
            {
                throw new InvalidDataException(
                    $"{item.Name}: no field callback observed color lock also reported after its Process call.");
            }

            if (FieldCount < item.MinimumFields || audio < item.MinimumAudioFrames || finishAudio < item.MinimumFinishAudioFrames
                || item.RequireVideoLock && !_calls.Any(static call => call.LockAfter is { HorizontalLocked: true, VerticalLocked: true })
                || item.RequireAudioLock && !_calls.Any(static call => call.LockAfter.AudioLocked == true))
            {
                throw new InvalidDataException(
                    $"{item.Name}: scenario did not reach required output/lock ({FieldCount} fields, {audio} audio frames, {finishAudio} EOF audio frames).");
            }
        }

        private void VerifyOrderedAudioVideo(TraceCase item)
        {
            const int nativeBlockSamples = 65_536;
            int combinedBlocks = 0;
            foreach (TraceCall call in _calls)
            {
                // Larger Process calls can legitimately interleave fields and audio
                // from different native blocks. Check the single-block contract only.
                if (call.Operation != TraceOperationKind.Process || call.Samples is not (> 0 and <= nativeBlockSamples))
                    continue;

                bool sawAudio = false;
                bool sawVideo = false;
                foreach (TraceCallback callback in call.Callbacks)
                {
                    if (callback is FieldTrace)
                        sawVideo = true;
                    if (callback is AudioTrace)
                    {
                        if (sawVideo)
                            throw new InvalidDataException($"{item.Name}: PCM followed video within the block at {call.FirstSourceSample}.");
                        sawAudio = true;
                    }
                }
                if (sawAudio && sawVideo)
                    combinedBlocks++;
            }
            if (combinedBlocks < item.MinimumOrderedAudioVideoBlocks)
                throw new InvalidDataException(
                    $"{item.Name}: only {combinedBlocks} native-sized blocks delivered both PCM and video, expected at least {item.MinimumOrderedAudioVideoBlocks}.");
        }

        internal void VerifyRetainedOutput()
        {
            if (_firstField is { } field && _firstFieldTrace is { } fieldTrace
                && (Hash(field.Bgra.Span) != fieldTrace.BgraSha256
                    || OptionalHash(field.SignalYuv.Span) != fieldTrace.SignalYuvSha256
                    || OptionalHash(field.TbcSamples.Span) != fieldTrace.TbcSha256
                    || OptionalHash(field.TbcChromaSamples.Span) != fieldTrace.TbcChromaSha256))
                throw new InvalidDataException("Retained field data changed after subsequent calls and disposal.");

            if (_firstAudio is { } audio && _firstAudioTrace is { } audioTrace
                && Hash(audio.InterleavedSamples.Span) != audioTrace.PcmSha256)
                throw new InvalidDataException("Retained audio data changed after subsequent calls and disposal.");
        }

        public void Dispose() => _session.Dispose();

        private void RecordCall(
            TraceOperationKind operation, PreviewLockStatus priorLock,
            long? inputOffset = null, long? sourceOffset = null, int? samples = null)
        {
            _calls.Add(new TraceCall(operation, inputOffset, sourceOffset, samples, priorLock, _session.LockStatus, _callbacks));
            _callbacks = [];
        }

        private void ReceiveField(PreviewField field)
        {
            VerifyCallbackThread();
            int pixelCount = checked(field.Width * field.Height);
            if (field.Bgra.Length != pixelCount * 4
                || field.SignalYuv.Length != (_options.IncludeSignalScopes ? pixelCount * 3 : 0))
                throw new InvalidDataException("Unexpected BGRA or scope dimensions.");

            var result = new FieldTrace(
                field.Timestamp.Ticks,
                checked((long)Math.Round((decimal)field.Timestamp.Ticks * _options.InputSampleRateHz / TimeSpan.TicksPerSecond)),
                field.IsTopField, field.FieldsPerSecond, field.PixelAspectRatio, field.RasterRect,
                field.ActiveVideoRect, field.TbcRasterRect, field.Stride, field.TbcSampleRateHz,
                field.TbcZeroIre, field.TbcUnitsPerIre, field.Bgra.Length, Hash(field.Bgra.Span),
                field.SignalYuv.Length, OptionalHash(field.SignalYuv.Span),
                field.TbcSamples.Length, OptionalHash(field.TbcSamples.Span),
                field.TbcChromaSamples.Length, OptionalHash(field.TbcChromaSamples.Span),
                _session.LockStatus);
            _callbacks.Add(result);
            FieldCount++;
            if (_firstField is null)
            {
                _firstField = field;
                _firstFieldTrace = result;
            }
        }

        private void ReceiveAudio(PreviewAudioBlock audio)
        {
            VerifyCallbackThread();
            var result = new AudioTrace(
                audio.EndSourceSample, audio.EndTimestamp.Ticks, audio.PresentationEndTimestamp.Ticks,
                audio.SampleRateHz, audio.Channels, audio.Frames, audio.IsLocked,
                Hash(audio.InterleavedSamples.Span), _session.LockStatus);
            _callbacks.Add(result);
            if (_firstAudio is null)
            {
                _firstAudio = audio;
                _firstAudioTrace = result;
            }
        }

        private void VerifyCallbackThread()
        {
            if (Environment.CurrentManagedThreadId != _callerThread)
                throw new InvalidDataException("A callback ran off the calling thread.");
        }

        private static string? OptionalHash<T>(ReadOnlySpan<T> samples) where T : unmanaged
            => samples.IsEmpty ? null : Hash(samples);
    }
}

internal sealed record TraceCaseResult(
    string Name, RealtimePreviewOptions Options, string InputSha256, long InputSamples, int FileSampleStride, IReadOnlyList<TraceCall> Calls);

internal sealed record TraceCall(
    TraceOperationKind Operation, long? InputOffset, long? FirstSourceSample, int? Samples,
    PreviewLockStatus LockBefore, PreviewLockStatus LockAfter, IReadOnlyList<TraceCallback> Callbacks);

[JsonDerivedType(typeof(FieldTrace), "field")]
[JsonDerivedType(typeof(AudioTrace), "audio")]
internal abstract record TraceCallback;

internal sealed record FieldTrace(
    long TimestampTicks, long TimestampSourceSample, bool IsTopField, double FieldsPerSecond,
    double PixelAspectRatio, PreviewRectangle Raster, PreviewRectangle ActiveVideo, PreviewRectangle TbcRaster,
    int Stride, double TbcSampleRateHz, double TbcZeroIre, double TbcUnitsPerIre,
    int BgraBytes, string BgraSha256, int SignalYuvSamples, string? SignalYuvSha256,
    int TbcSamples, string? TbcSha256, int TbcChromaSamples, string? TbcChromaSha256, PreviewLockStatus CallbackLock) : TraceCallback;

internal sealed record AudioTrace(
    long EndSourceSample, long EndTimestampTicks, long PresentationEndTimestampTicks,
    int SampleRateHz, int Channels, int Frames, bool IsLocked, string PcmSha256, PreviewLockStatus CallbackLock) : TraceCallback;
