using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed record RealtimeTraceReport(
    int FormatVersion, TraceHost Host, TraceBinaries Binaries, IReadOnlyList<TraceCaseResult> Cases)
{
    internal const int CurrentVersion = 1;

    internal static (JsonObject Json, int CaseCount) ReadForComparison(string path, JsonSerializerOptions options)
    {
        if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject node)
            throw new InvalidDataException($"{path}: expected a Realtime trace report object.");

        RealtimeTraceReport? report;
        try
        {
            report = node.Deserialize<RealtimeTraceReport>(options);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"{path}: invalid Realtime trace report schema.", exception);
        }

        if (report is not { FormatVersion: CurrentVersion, Cases.Count: > 0 }
            || report.Host is not { } host
            || string.IsNullOrWhiteSpace(host.Runtime) || string.IsNullOrWhiteSpace(host.Architecture)
            || string.IsNullOrWhiteSpace(host.Framework)
            || report.Binaries is not { } binaries
            || !IsSha256(binaries.ManagedSha256) || !IsSha256(binaries.NativeSha256))
            throw new InvalidDataException($"{path}: expected a version {CurrentVersion} Realtime trace report with provenance and cases.");

        bool hasPayload = false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (TraceCaseResult item in report.Cases)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Name) || !names.Add(item.Name)
                || item.Options is null || !IsSha256(item.InputSha256)
                || item.InputSamples <= 0 || item.FileSampleStride <= 0 || item.Calls is not { Count: > 0 })
                throw new InvalidDataException($"{path}: invalid or duplicate Realtime trace case.");

            foreach (TraceCall call in item.Calls)
            {
                if (call is null || !HasValidCallArguments(call) || call.Callbacks is null)
                    throw new InvalidDataException($"{path}: invalid operation in case '{item.Name}'.");

                foreach (TraceCallback callback in call.Callbacks)
                {
                    bool valid = callback switch
                    {
                        FieldTrace field => call is { Operation: TraceOperationKind.Process, Samples: > 0 }
                            && field.BgraBytes > 0 && IsSha256(field.BgraSha256)
                            && IsOptionalPayload(field.SignalYuvSamples, field.SignalYuvSha256)
                            && IsOptionalPayload(field.TbcSamples, field.TbcSha256)
                            && IsOptionalPayload(field.TbcChromaSamples, field.TbcChromaSha256),
                        AudioTrace audio => (call is { Operation: TraceOperationKind.Process, Samples: > 0 }
                            || call.Operation == TraceOperationKind.Finish)
                            && audio.Frames > 0 && audio.SampleRateHz > 0 && audio.Channels == 2 && IsSha256(audio.PcmSha256),
                        _ => false,
                    };
                    if (!valid)
                        throw new InvalidDataException($"{path}: invalid callback payload in case '{item.Name}'.");
                    hasPayload = true;
                }
            }
        }

        if (!hasPayload)
            throw new InvalidDataException($"{path}: the Realtime trace has no field or audio payload to compare.");
        return (node, report.Cases.Count);
    }

    private static bool HasValidCallArguments(TraceCall call)
        => call.Operation switch
        {
            TraceOperationKind.Process => call is { InputOffset: >= 0, FirstSourceSample: >= 0, Samples: >= 0 },
            TraceOperationKind.Reset or TraceOperationKind.Finish
                => call is { InputOffset: null, FirstSourceSample: null, Samples: null },
            _ => false,
        };

    private static bool IsOptionalPayload(int count, string? digest)
        => count == 0 ? digest is null : count > 0 && IsSha256(digest);

    private static bool IsSha256(string? digest)
        => digest is { Length: 64 } && digest.All(static character => char.IsAsciiHexDigit(character));
}

internal sealed record TraceHost(string Runtime, string Architecture, string Framework);

internal sealed record TraceBinaries(string ManagedSha256, string NativeSha256);
