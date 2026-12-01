using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using VHSDecode.Preview;

var json = new JsonSerializerOptions
{
    WriteIndented = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    Converters = { new JsonStringEnumConverter() },
};

try
{
    switch (args)
    {
        case ["record", string manifest, string native, string report]:
            Record(manifest, native, report);
            return 0;
        case ["compare", string before, string after]:
            return Compare(before, after) ? 0 : 1;
        default:
            Console.Error.WriteLine("RealtimeTrace record <manifest.json> <native library> <report.json>");
            Console.Error.WriteLine("RealtimeTrace compare <before.json> <after.json>");
            return 2;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}

void Record(string manifestPath, string libraryPath, string reportPath)
{
    var manifest = JsonSerializer.Deserialize<RealtimeTraceManifest>(File.ReadAllBytes(manifestPath), json);
    if (manifest?.Cases is not { Length: > 0 } cases
        || cases.Any(static item => item is null || string.IsNullOrWhiteSpace(item.Name)
            || item.Operations is not { Length: > 0 } || item.Operations.Any(static operation => operation is null))
        || cases.Select(static item => item.Name).Distinct(StringComparer.Ordinal).Count() != cases.Length)
        throw new InvalidDataException("The manifest needs named, unique cases with at least one operation.");

    Assembly managed = typeof(RealtimePreviewSession).Assembly;
    string native = Path.GetFullPath(libraryPath);
    string nativeHash = FileHash(native);
    var nativeHandle = new Lazy<nint>(() => NativeLibrary.Load(native));
    NativeLibrary.SetDllImportResolver(managed, (name, _, _) =>
        name == "vhsdecode_realtime_preview" ? nativeHandle.Value : 0);
    string baseDirectory = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
    var runner = new RealtimeTraceRunner();
    var results = new List<TraceCaseResult>(cases.Length);
    foreach (TraceCase item in cases)
    {
        TraceCaseResult result = runner.Run(item, Path.GetFullPath(item.Input, baseDirectory));
        results.Add(result);
        Console.WriteLine($"{result.Name}: {result.Calls.Count} calls, "
            + $"{result.Calls.Sum(static call => call.Callbacks.Count(static item => item is FieldTrace))} fields, "
            + $"{result.Calls.Sum(static call => call.Callbacks.Count(static item => item is AudioTrace))} audio callbacks.");
    }

    var report = new RealtimeTraceReport(
        RealtimeTraceReport.CurrentVersion,
        new TraceHost(RuntimeInformation.RuntimeIdentifier, RuntimeInformation.ProcessArchitecture.ToString(),
            RuntimeInformation.FrameworkDescription),
        new TraceBinaries(FileHash(managed.Location), nativeHash),
        results);
    File.WriteAllText(reportPath, JsonSerializer.Serialize(report, json).ReplaceLineEndings("\r\n") + "\r\n");
}

bool Compare(string before, string after)
{
    (JsonObject left, int caseCount) = RealtimeTraceReport.ReadForComparison(before, json);
    (JsonObject right, _) = RealtimeTraceReport.ReadForComparison(after, json);

    // The assemblies under comparison can differ. Require equal host, input,
    // options, operations and observable behavior for the rest of the report.
    left.Remove("binaries");
    right.Remove("binaries");
    string? difference = FirstDifference(left, right, "$");
    if (difference is not null)
    {
        Console.Error.WriteLine($"Trace mismatch at {difference}.");
        return false;
    }

    Console.WriteLine($"{caseCount} Realtime trace cases matched.");
    return true;
}

static string? FirstDifference(JsonNode? left, JsonNode? right, string path)
{
    if (left is JsonObject leftObject && right is JsonObject rightObject)
    {
        foreach ((string key, JsonNode? value) in leftObject)
        {
            string child = $"{path}.{key}";
            if (!rightObject.TryGetPropertyValue(key, out JsonNode? other))
                return child;
            string? difference = FirstDifference(value, other, child);
            if (difference is not null)
                return difference;
        }

        return leftObject.Count == rightObject.Count ? null : path;
    }

    if (left is JsonArray leftArray && right is JsonArray rightArray)
    {
        if (leftArray.Count != rightArray.Count)
            return $"{path}.length ({leftArray.Count} vs {rightArray.Count})";
        for (int index = 0; index < leftArray.Count; index++)
        {
            string? difference = FirstDifference(leftArray[index], rightArray[index], $"{path}[{index}]");
            if (difference is not null)
                return difference;
        }

        return null;
    }

    return JsonNode.DeepEquals(left, right) ? null : path;
}

static string FileHash(string path)
{
    using FileStream file = File.OpenRead(path);
    return Convert.ToHexStringLower(SHA256.HashData(file));
}
