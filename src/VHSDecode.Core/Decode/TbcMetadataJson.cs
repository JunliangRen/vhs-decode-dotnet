using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VHSDecode.Core.Decode;

internal static class TbcMetadataJson
{
    internal static string SerializeDocument(JsonObject document, bool verbose)
    {
        if (!verbose)
        {
            return SerializeNode(document, writeIndented: false) + Environment.NewLine;
        }

        using var output = new StringWriter(CultureInfo.InvariantCulture);
        WritePrefix(output, document, verbose);
        JsonArray fields = document["fields"]?.AsArray()
            ?? throw new InvalidOperationException("Metadata did not contain a fields array.");
        for (int i = 0; i < fields.Count; i++)
        {
            WriteField(output, fields[i], verbose, first: i == 0);
        }

        WriteSuffix(output, verbose);
        return output.ToString();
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

    internal static void WriteField(TextWriter output, JsonNode? field, bool verbose, bool first)
    {
        if (!first)
        {
            output.Write(',');
            if (verbose)
            {
                output.Write(Environment.NewLine);
            }
        }

        output.Write(SerializeNode(field, writeIndented: verbose));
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
