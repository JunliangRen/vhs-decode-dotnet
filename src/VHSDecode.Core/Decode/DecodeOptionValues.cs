using System.Numerics;
using System.Text.Json;
using VHSDecode.Core.CommandLine;

namespace VHSDecode.Core.Decode;

internal static class DecodeOptionValues
{
    internal static bool IsExportRawTbc(ParsedCommand command)
    {
        return command.Spec.Name == "vhs"
            && command.Values.TryGetValue("export_raw_tbc", out object? value)
            && value is bool enabled
            && enabled;
    }

    internal static double? NullableDouble(ParsedCommand command, string name)
    {
        return command.Values.TryGetValue(name, out object? value) && value is double doubleValue
            ? doubleValue
            : null;
    }

    internal static BigInteger? NullableInteger(ParsedCommand command, string name)
    {
        if (!command.Values.TryGetValue(name, out object? value))
        {
            return null;
        }

        return value switch
        {
            int intValue => new BigInteger(intValue),
            BigInteger integerValue => integerValue,
            _ => null
        };
    }

    internal static int IntValueOrDefault(ParsedCommand command, string name, int defaultValue)
    {
        return command.Values.TryGetValue(name, out object? value) && value is int intValue
            ? intValue
            : defaultValue;
    }

    internal static bool BoolValueOrDefault(ParsedCommand command, string name, bool defaultValue = false)
    {
        return command.Values.TryGetValue(name, out object? value) && value is bool boolValue
            ? boolValue
            : defaultValue;
    }

    internal static bool IsSecam(string system)
    {
        return string.Equals(system, "SECAM", StringComparison.OrdinalIgnoreCase)
            || string.Equals(system, "MESECAM", StringComparison.OrdinalIgnoreCase);
    }

    internal static double? JsonNullableDouble(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind != JsonValueKind.Null
            ? property.GetDouble()
            : null;
    }

    internal static int? JsonNullableInt(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind != JsonValueKind.Null
            ? property.GetInt32()
            : null;
    }

    internal static bool JsonBool(JsonElement element, string propertyName, bool defaultValue)
    {
        return element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? property.GetBoolean()
            : defaultValue;
    }

    internal static double JsonRequiredDouble(JsonElement element, string propertyName)
    {
        return element.GetProperty(propertyName).GetDouble();
    }

    internal static int JsonRequiredInt(JsonElement element, string propertyName)
    {
        return element.GetProperty(propertyName).GetInt32();
    }

    internal static string? NullableString(ParsedCommand command, string name)
    {
        return command.Values.TryGetValue(name, out object? value) && value is string text && text.Length > 0
            ? text
            : null;
    }
}
