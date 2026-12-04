using System.Text.Json;
using System.Text.Json.Nodes;
using VHSDecode.Core.Decode;

namespace VHSDecode.Core.Dsp.CudaFast;

internal static class CudaFastFileOutput
{
    internal static Summary Complete(
        string outputBase,
        long sourceStart,
        int? requestedFields,
        CudaFastNativeResult nativeResult,
        int sourceSamplesPerDecodeSample = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputBase);
        if (sourceSamplesPerDecodeSample <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceSamplesPerDecodeSample));
        }
        string lumaPath = outputBase + ".tbc";
        string chromaPath = outputBase + "_chroma.tbc";
        string jsonPath = outputBase + ".tbc.json";
        JsonObject root = JsonNode.Parse(File.ReadAllText(jsonPath))?.AsObject()
            ?? throw new JsonException("CUDA-fast metadata root was not an object.");
        JsonObject videoParameters = root["videoParameters"]?.AsObject()
            ?? throw new JsonException("CUDA-fast metadata omitted videoParameters.");
        JsonArray fields = root["fields"]?.AsArray()
            ?? throw new JsonException("CUDA-fast metadata omitted fields.");

        if (videoParameters["fieldWidth"] is not JsonValue fieldWidthNode
            || !fieldWidthNode.TryGetValue(out int metadataFieldWidth)
            || videoParameters["fieldHeight"] is not JsonValue fieldHeightNode
            || !fieldHeightNode.TryGetValue(out int metadataFieldHeight))
        {
            throw new JsonException(
                "CUDA-fast metadata omitted integer fieldWidth or fieldHeight values.");
        }
        if (metadataFieldWidth <= 0
            || metadataFieldHeight <= 0
            || nativeResult.OutputLineLength != checked((uint)metadataFieldWidth)
            || nativeResult.OutputFieldLines != checked((uint)metadataFieldHeight))
        {
            throw new InvalidOperationException(
                $"CUDA-fast native geometry {nativeResult.OutputLineLength}x{nativeResult.OutputFieldLines} did not match metadata geometry {metadataFieldWidth}x{metadataFieldHeight}.");
        }
        if (videoParameters["numberOfSequentialFields"] is not JsonValue fieldCountNode
            || !fieldCountNode.TryGetValue(out int metadataFieldCount)
            || metadataFieldCount != fields.Count)
        {
            throw new InvalidOperationException(
                "CUDA-fast metadata field count did not match its fields array.");
        }
        if (nativeResult.FieldsWritten > int.MaxValue
            || checked((int)nativeResult.FieldsWritten) != fields.Count)
        {
            throw new InvalidOperationException(
                $"CUDA-fast native field count {nativeResult.FieldsWritten} did not match metadata field count {fields.Count}.");
        }

        int writtenFields = fields.Count;
        if (requestedFields.HasValue)
        {
            writtenFields = Math.Min(writtenFields, requestedFields.Value);
        }

        if (writtenFields <= 0)
        {
            throw new InvalidOperationException(
                "CUDA-fast did not find a complete field in the selected RF range.");
        }

        while (fields.Count > writtenFields)
        {
            fields.RemoveAt(fields.Count - 1);
        }

        for (int index = 0; index < fields.Count; index++)
        {
            JsonObject field = fields[index]?.AsObject()
                ?? throw new JsonException($"CUDA-fast metadata field {index} was not an object.");
            field["seqNo"] = index + 1;
            if (field["fileLoc"] is not JsonValue fileLocation
                || !fileLocation.TryGetValue(out long relativeFileLocation))
            {
                throw new JsonException(
                    $"CUDA-fast metadata field {index} omitted an integer fileLoc.");
            }

            field["fileLoc"] = checked(
                sourceStart
                + checked(relativeFileLocation * sourceSamplesPerDecodeSample));
        }

        videoParameters["numberOfSequentialFields"] = writtenFields;
        videoParameters["dspBackend"] = DspBackendParser.CudaFastValue;

        long bytesPerField = checked(
            (long)nativeResult.OutputLineLength
            * nativeResult.OutputFieldLines
            * sizeof(ushort));
        long retainedBytes = checked(bytesPerField * writtenFields);
        TruncateOutput(lumaPath, retainedBytes);
        TruncateOutput(chromaPath, retainedBytes);
        WriteJsonAtomically(jsonPath, root);

        return new Summary(
            writtenFields,
            new TbcOutputPaths(lumaPath, jsonPath, chromaPath));
    }

    private static void TruncateOutput(string path, long length)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Write,
            FileShare.ReadWrite);
        if (stream.Length < length)
        {
            throw new InvalidOperationException(
                $"CUDA-fast output '{path}' was shorter than its metadata contract ({stream.Length} < {length} bytes).");
        }

        stream.SetLength(length);
    }

    private static void WriteJsonAtomically(string path, JsonObject root)
    {
        string temporaryPath = path + ".cuda-fast.tmp";
        try
        {
            File.WriteAllText(
                temporaryPath,
                root.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
                    + Environment.NewLine);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    internal readonly record struct Summary(
        int WrittenFields,
        TbcOutputPaths Paths);
}
