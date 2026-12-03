using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal static class TbcMetadataJson
{
    internal static JsonObject BuildHeader(DecodeSession session, TbcCaptureMetadata metadata)
    {
        TbcPcmAudioMetadata pcm = metadata.PcmAudio;
        JsonNode? sampleRate = pcm.IntegerSampleRate is { } integer
            ? JsonNode.Parse(integer.ToString(CultureInfo.InvariantCulture))
            : JsonValue.Create(pcm.FractionalSampleRate);
        var pcmAudioParameters = new JsonObject
        {
            ["bits"] = TbcPcmAudioMetadata.Bits,
            ["isLittleEndian"] = true,
            ["isSigned"] = true,
            ["sampleRate"] = sampleRate
        };

        var videoParameters = new JsonObject
        {
            ["numberOfSequentialFields"] = metadata.FieldCount,
            ["osInfo"] = DecodeVersionInfo.OsInfo(),
            ["version"] = DecodeVersionInfo.Version
        };
        if (!string.IsNullOrEmpty(metadata.GitBranch))
        {
            videoParameters["gitBranch"] = metadata.GitBranch;
        }

        if (!string.IsNullOrEmpty(metadata.GitCommit))
        {
            videoParameters["gitCommit"] = metadata.GitCommit;
        }

        videoParameters["system"] = metadata.System;
        videoParameters["fieldWidth"] = metadata.Width;
        videoParameters["sampleRate"] = metadata.SampleRate;
        videoParameters["black16bIre"] = metadata.BlackIre;
        videoParameters["white16bIre"] = metadata.WhiteIre;
        videoParameters["blanking16bIre"] = metadata.BlankingIre;
        videoParameters["fieldHeight"] = metadata.Height;
        AddIfPresent(videoParameters, "colourBurstStart", metadata.ColourBurstStart);
        AddIfPresent(videoParameters, "colourBurstEnd", metadata.ColourBurstEnd);
        AddIfPresent(videoParameters, "activeVideoStart", metadata.ActiveVideoStart);
        AddIfPresent(videoParameters, "activeVideoEnd", metadata.ActiveVideoEnd);
        if (session.Spec.Name == "vhs")
        {
            videoParameters["tapeFormat"] = session.Parameters.TapeFormat;
        }

        if (session.UsesVhsCudaCurrentFft)
        {
            videoParameters["dspBackend"] = DspBackendParser.CudaFastValue;
        }

        if (metadata.Approximation is { } approximation)
        {
            videoParameters["dspBackend"] = DspBackendParser.ApproxFastValue;
            videoParameters["approximationContract"] = approximation.Contract;
            videoParameters["approxProvider"] = approximation.Provider;
            videoParameters["approxResampler"] = approximation.Resampler;
            if (approximation.Precision is { } precision)
            {
                videoParameters["approxPrecision"] = precision;
            }

            videoParameters["approxProviderSelection"] = approximation.ProviderIsExplicit ? "explicit" : "automatic";
            videoParameters["approxProviderFallback"] = approximation.ProviderFellBackFromIpp;
            if (approximation.ProviderFallbackReason is { } reason)
            {
                videoParameters["approxProviderFallbackReason"] = reason;
            }

            if (approximation.ProviderArchitecture is { } architecture)
            {
                videoParameters["approxProviderArchitecture"] = architecture;
            }
        }

        return new JsonObject
        {
            ["pcmAudioParameters"] = pcmAudioParameters,
            ["videoParameters"] = videoParameters
        };
    }

    internal static string SerializeDocument(
        JsonObject header,
        IReadOnlyList<TbcProjectedField> fields,
        bool verbose)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        WritePrefix(output, header, verbose);
        for (int i = 0; i < fields.Count; i++)
        {
            WriteField(output, fields[i].Metadata, verbose, first: i == 0);
        }

        WriteSuffix(output, verbose);
        return output.ToString();
    }

    private static JsonObject BuildField(TbcFieldMetadata metadata)
    {
        var field = new JsonObject { ["isFirstField"] = metadata.IsFirstField };
        if (metadata.Format == TbcMetadataFormat.Vhs)
        {
            field["detectedFirstField"] = metadata.DetectedFirstField;
            field["isDuplicateField"] = metadata.IsDuplicateField;
            field["burstStartLine"] = metadata.BurstStartLine;
        }

        field["syncConf"] = metadata.SyncConfidence;
        field["seqNo"] = metadata.SequenceNumber;
        field["diskLoc"] = metadata.DiskLocation;
        field["fileLoc"] = metadata.FileLocation;
        if (metadata.Format == TbcMetadataFormat.Vhs)
        {
            field["fieldPhaseID"] = metadata.FieldPhaseId;
            AddDropouts(field, metadata.Dropouts);
            AddVitsMetrics(field, metadata.VitsMetrics!);
            AddIfPresent(field, "decodeFaults", metadata.DecodeFaults);
        }
        else
        {
            field["medianBurstIRE"] = metadata.MedianBurstIre;
            AddDropouts(field, metadata.Dropouts);
            field["fieldPhaseID"] = metadata.FieldPhaseId;
            AddIfPresent(field, "decodeFaults", metadata.DecodeFaults);
            if (metadata.VitsMetrics is { } metrics)
            {
                AddVitsMetrics(field, metrics);
            }

            if (metadata.VbiData is { } vbi)
            {
                field["vbi"] = new JsonObject { ["vbiData"] = new JsonArray([.. vbi]) };
            }

            if (metadata.VerboseVbi is { } interpretation)
            {
                AddVerboseVbi(field, interpretation);
            }

            if (metadata.Format == TbcMetadataFormat.LaserDisc)
            {
                field["audioSamples"] = metadata.AudioSampleCount;
                field["efmTValues"] = metadata.EfmTValueCount;
            }
        }

        return field;
    }

    private static void AddIfPresent(JsonObject target, string name, int? value)
    {
        if (value.HasValue)
        {
            target[name] = value.Value;
        }
    }

    private static void AddDropouts(JsonObject field, TbcDropoutMap? dropouts)
    {
        if (dropouts is not null)
        {
            field["dropOuts"] = new JsonObject
            {
                ["fieldLine"] = new JsonArray([.. dropouts.FieldLine]),
                ["startx"] = new JsonArray([.. dropouts.StartX]),
                ["endx"] = new JsonArray([.. dropouts.EndX])
            };
        }
    }

    private static void AddVitsMetrics(JsonObject field, IReadOnlyDictionary<string, double> metrics)
    {
        var serialized = new JsonObject();
        foreach ((string name, double value) in metrics)
        {
            serialized[name] = value;
        }

        field["vitsMetrics"] = serialized;
    }

    private static void AddVerboseVbi(JsonObject field, LaserDiscVbiInterpretation interpretation)
    {
        AddIfPresent(field, "cavFrameNr", interpretation.FrameNumber);
        if (interpretation.IsClv && interpretation.ClvMinutes.HasValue)
        {
            field["clvMinutes"] = interpretation.ClvMinutes.Value;
        }

        if (interpretation.IsClv
            && !interpretation.IsEarlyClv
            && interpretation.ClvSeconds.HasValue
            && interpretation.ClvFrameNumber.HasValue)
        {
            field["clvSeconds"] = interpretation.ClvSeconds.Value;
            field["clvFrameNr"] = interpretation.ClvFrameNumber.Value;
        }
    }

    internal static void WritePrefix(TextWriter output, JsonObject header, bool verbose)
    {
        output.Write('{');
        if (verbose)
        {
            output.Write(Environment.NewLine);
        }

        foreach ((string name, JsonNode? value) in header)
        {
            if (name == "fields")
            {
                continue;
            }

            output.Write(JsonSerializer.Serialize(name));
            output.Write(':');
            output.Write(SerializeNode(value, writeIndented: verbose));
            output.Write(',');
            if (verbose)
            {
                output.Write(Environment.NewLine);
            }
        }

        output.Write("\"fields\":[");
        if (verbose)
        {
            output.Write(Environment.NewLine);
        }
    }

    internal static void WriteField(TextWriter output, TbcFieldMetadata field, bool verbose, bool first)
    {
        // A field that cannot be serialized must leave the earlier journal prefix valid.
        string serialized = SerializeNode(BuildField(field), writeIndented: verbose);
        if (!first)
        {
            output.Write(',');
            if (verbose)
            {
                output.Write(Environment.NewLine);
            }
        }

        output.Write(serialized);
    }

    internal static void WriteSuffix(TextWriter output, bool verbose)
    {
        if (verbose)
        {
            output.Write(Environment.NewLine);
            output.Write(']');
            output.Write(Environment.NewLine);
            output.Write('}');
        }
        else
        {
            output.Write("]}");
        }

        output.Write(Environment.NewLine);
    }

    private static string NormalizeLineEndings(string value)
        => value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\n", Environment.NewLine, StringComparison.Ordinal);

    private static string SerializeNode(JsonNode? node, bool writeIndented)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = writeIndented,
            IndentSize = 4
        }))
        {
            WriteNode(writer, node);
        }

        return NormalizeLineEndings(Encoding.UTF8.GetString(buffer.ToArray()));
    }

    private static void WriteNode(Utf8JsonWriter writer, JsonNode? node)
    {
        if (node is null)
        {
            writer.WriteNullValue();
            return;
        }

        if (node is JsonObject obj)
        {
            writer.WriteStartObject();
            foreach ((string name, JsonNode? value) in obj)
            {
                writer.WritePropertyName(name);
                WriteNode(writer, value);
            }

            writer.WriteEndObject();
            return;
        }

        if (node is JsonArray array)
        {
            writer.WriteStartArray();
            foreach (JsonNode? value in array)
            {
                WriteNode(writer, value);
            }

            writer.WriteEndArray();
            return;
        }

        JsonValue scalar = node.AsValue();
        if (scalar.TryGetValue<bool>(out bool boolValue))
        {
            writer.WriteBooleanValue(boolValue);
        }
        else if (scalar.TryGetValue<int>(out int intValue))
        {
            writer.WriteNumberValue(intValue);
        }
        else if (scalar.TryGetValue<long>(out long longValue))
        {
            writer.WriteNumberValue(longValue);
        }
        else if (scalar.TryGetValue<JsonElement>(out JsonElement jsonElement)
            && jsonElement.ValueKind == JsonValueKind.Number)
        {
            writer.WriteRawValue(jsonElement.GetRawText(), skipInputValidation: false);
        }
        else if (scalar.TryGetValue<double>(out double doubleValue))
        {
            if (!double.IsFinite(doubleValue))
            {
                throw new JsonException("Out of range float values are not JSON compliant.");
            }

            writer.WriteRawValue(FormatPythonDouble(doubleValue), skipInputValidation: false);
        }
        else if (scalar.TryGetValue<string>(out string? stringValue))
        {
            writer.WriteStringValue(stringValue);
        }
        else
        {
            scalar.WriteTo(writer);
        }
    }

    private static string FormatPythonDouble(double value)
    {
        string formatted = value.ToString("R", CultureInfo.InvariantCulture);
        int exponentIndex = formatted.IndexOf('E');
        if (exponentIndex < 0)
        {
            return formatted.Contains('.', StringComparison.Ordinal)
                ? formatted
                : formatted + ".0";
        }

        int exponent = int.Parse(formatted.AsSpan(exponentIndex + 1), CultureInfo.InvariantCulture);
        string sign = exponent >= 0 ? "+" : "-";
        return formatted[..exponentIndex]
            + "e"
            + sign
            + Math.Abs(exponent).ToString("D2", CultureInfo.InvariantCulture);
    }

}
