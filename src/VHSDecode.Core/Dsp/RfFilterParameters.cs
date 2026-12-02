using System.Text.Json;

namespace VHSDecode.Core.Dsp;

internal static class RfFilterParameters
{
    internal static double JsonDouble(JsonElement element, string propertyName)
    {
        return element.GetProperty(propertyName).GetDouble();
    }

    internal static double JsonDoubleOrDefault(JsonElement element, string propertyName, double defaultValue)
    {
        return element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind != JsonValueKind.Null
            ? property.GetDouble()
            : defaultValue;
    }

    internal static bool TryJsonDouble(JsonElement element, string propertyName, out double value)
    {
        if (element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind != JsonValueKind.Null)
        {
            value = property.GetDouble();
            return true;
        }

        value = 0.0;
        return false;
    }

    internal static int? JsonInt(JsonElement element, string propertyName, int? defaultValue = null)
    {
        return element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind != JsonValueKind.Null
            ? property.GetInt32()
            : defaultValue;
    }

    internal static bool JsonBool(JsonElement element, string propertyName, bool defaultValue)
    {
        return element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind != JsonValueKind.Null
            ? property.GetBoolean()
            : defaultValue;
    }
}
