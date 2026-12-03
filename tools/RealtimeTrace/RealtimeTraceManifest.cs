using VHSDecode.Preview;

internal sealed record RealtimeTraceManifest(TraceCase[] Cases);

internal sealed record TraceCase(
    string Name,
    string Input,
    PreviewSourceFormat SourceFormat,
    PreviewVideoStandard Standard,
    int InputSampleRateHz,
    TraceOperation[] Operations)
{
    public PreviewAudioTrack AudioTrack { get; init; }
    public BetamaxVideoProfile BetamaxProfile { get; init; }
    public PreviewRegion Region { get; init; }
    public bool Cvbs50Ohms { get; init; }
    public bool IncludeSignalScopes { get; init; }
    public int DecodeThreads { get; init; } = 1;
    public int FileSampleStride { get; init; } = 1;
    public int MinimumFields { get; init; }
    public int MinimumAudioFrames { get; init; }
    public int MinimumFinishAudioFrames { get; init; }
    public int MinimumOrderedAudioVideoBlocks { get; init; }
    public bool RequireVideoLock { get; init; }
    public bool RequireColorLock { get; init; }
    public bool RequireAudioLock { get; init; }

    internal RealtimePreviewOptions GetOptions() => new(SourceFormat, Standard, InputSampleRateHz)
    {
        AudioTrack = AudioTrack,
        BetamaxProfile = BetamaxProfile,
        Region = Region,
        Cvbs50Ohms = Cvbs50Ohms,
        IncludeSignalScopes = IncludeSignalScopes,
        DecodeThreads = DecodeThreads,
    };
}

internal enum TraceOperationKind { Process, Reset, Finish }

internal sealed record TraceOperation(TraceOperationKind Kind)
{
    public long InputStart { get; init; }
    public long FirstSourceSample { get; init; }
    public int Samples { get; init; }
    public int MinimumFields { get; init; }
    public bool WrapInput { get; init; }
    public int[] Chunks { get; init; } = [65_536];
}
