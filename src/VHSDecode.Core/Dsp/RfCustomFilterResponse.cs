using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json;

namespace VHSDecode.Core.Dsp;

internal static class RfCustomFilterResponse
{
    internal static void ApplyCustomVideoFilters(
        Complex[] target, JsonElement rfParams, double sampleRateHz, int blockLength, bool useCurrentVhsFilters)
    {
        if (!rfParams.TryGetProperty("video_custom_luma_filters", out JsonElement filtersElement)
            || filtersElement.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement filterElement in filtersElement.EnumerateArray())
        {
            string? type = filterElement.GetProperty("type").GetString();
            Complex[]? response = type switch
            {
                "file" => TryLoadCustomFilter(
                    filterElement.GetProperty("filename").GetString() ?? string.Empty,
                    sampleRateHz,
                    blockLength),
                "analog" when useCurrentVhsFilters => BuildAnalogCustomVideoFilter(
                    filterElement, sampleRateHz, blockLength),
                "highshelf" => IirFilterDesign.FrequencyResponse(
                    IirFilterDesign.Shelf(
                        filterElement.GetProperty("midfreq").GetDouble(),
                        filterElement.GetProperty("gain").GetDouble(),
                        ShelfKind.High,
                        sampleRateHz / 2.0,
                        filterElement.GetProperty("q").GetDouble()),
                    blockLength),
                "lowshelf" => IirFilterDesign.FrequencyResponse(
                    IirFilterDesign.Shelf(
                        filterElement.GetProperty("midfreq").GetDouble(),
                        filterElement.GetProperty("gain").GetDouble(),
                        ShelfKind.Low,
                        sampleRateHz / 2.0,
                        filterElement.GetProperty("q").GetDouble()),
                    blockLength),
                _ => null
            };

            if (response is null || response.Length != target.Length)
            {
                continue;
            }

            for (int i = 0; i < target.Length; i++)
            {
                target[i] *= response[i];
            }
        }
    }

    private static Complex[] BuildAnalogCustomVideoFilter(JsonElement filter, double sampleRateHz, int blockLength)
    {
        double[] zeros = filter.GetProperty("zeros_tau").EnumerateArray().Select(value => value.GetDouble()).ToArray();
        double[] poles = filter.GetProperty("poles_tau").EnumerateArray().Select(value => value.GetDouble()).ToArray();
        var response = new Complex[blockLength];
        for (int i = 0; i <= blockLength / 2; i++)
        {
            double angularFrequency = 2.0 * Math.PI * (i * (sampleRateHz / blockLength));
            Complex gain = Complex.One;
            foreach (double zero in zeros)
            {
                gain *= new Complex(1.0, angularFrequency * zero);
            }

            foreach (double pole in poles)
            {
                gain /= new Complex(1.0, angularFrequency * pole);
            }

            response[i] = gain;
            if (i > 0 && i < blockLength / 2)
            {
                response[blockLength - i] = Complex.Conjugate(gain);
            }
        }

        return response;
    }

    private static Complex[]? TryLoadCustomFilter(string filename, double sampleRateHz, int blockLength)
    {
        if (filename.Length == 0)
        {
            return null;
        }

        string resourceFile = $"{filename}-{(int)sampleRateHz}.txt";
        Assembly assembly = typeof(RfCustomFilterResponse).Assembly;
        string? resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith($".Formats.custom.{resourceFile}", StringComparison.Ordinal));
        if (resourceName is null)
        {
            return null;
        }

        using Stream? stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        var half = new List<Complex>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }

            half.Add(ParsePythonComplex(line));
        }

        if (half.Count == blockLength)
        {
            return half.ToArray();
        }

        if (half.Count != (blockLength / 2) + 1)
        {
            return null;
        }

        var output = new Complex[blockLength];
        for (int i = 0; i < half.Count; i++)
        {
            output[i] = half[i];
        }

        for (int i = 1; i < half.Count - 1; i++)
        {
            output[blockLength - i] = Complex.Conjugate(half[i]);
        }

        return output;
    }

    private static Complex ParsePythonComplex(string value)
    {
        string trimmed = value.Trim();
        if (!trimmed.EndsWith('j'))
        {
            throw new FormatException($"Invalid complex value '{value}'.");
        }

        string withoutSuffix = trimmed[..^1];
        int separator = FindImaginarySeparator(withoutSuffix);
        if (separator <= 0)
        {
            throw new FormatException($"Invalid complex value '{value}'.");
        }

        double real = double.Parse(withoutSuffix[..separator], CultureInfo.InvariantCulture);
        double imaginary = double.Parse(withoutSuffix[separator..], CultureInfo.InvariantCulture);
        return new Complex(real, imaginary);
    }

    private static int FindImaginarySeparator(string value)
    {
        for (int i = value.Length - 1; i > 0; i--)
        {
            char c = value[i];
            if ((c == '+' || c == '-') && value[i - 1] != 'e' && value[i - 1] != 'E')
            {
                return i;
            }
        }

        return -1;
    }
}
