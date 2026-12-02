using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using VHSDecode.Core.Processes;

namespace VHSDecode.Core.Rf;

internal static class FfmpegPcm16InputProtocol
{
    internal static string FormatSeekSeconds(
        long sample,
        int containerAudioSampleRateHz = FfmpegPcm16SampleLoader.ContainerAudioSampleRateHz)
    {
        if (sample < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sample), "Sample offset must be non-negative.");
        }

        if (containerAudioSampleRateHz <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(containerAudioSampleRateHz),
                "Container audio sample rate must be positive.");
        }

        return ((double)sample / containerAudioSampleRateHz).ToString("0.#########", CultureInfo.InvariantCulture);
    }

    internal static IReadOnlyList<string> BuildFfmpegArguments(
        string filename,
        long sample,
        int containerAudioSampleRateHz = FfmpegPcm16SampleLoader.ContainerAudioSampleRateHz,
        bool fastInputSeek = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        var arguments = new List<string>
        {
            "-hide_banner",
            "-loglevel",
            "error",
            "-nostdin"
        };
        if (fastInputSeek)
        {
            arguments.Add("-ss");
            arguments.Add(FormatSeekSeconds(sample, containerAudioSampleRateHz));
        }

        arguments.Add("-i");
        arguments.Add(filename);
        if (!fastInputSeek)
        {
            arguments.Add("-ss");
            arguments.Add(FormatSeekSeconds(sample, containerAudioSampleRateHz));
        }

        arguments.AddRange(
        [
            "-map",
            "0:a:0",
            "-f",
            "s16le",
            "-acodec",
            "pcm_s16le",
            "-ac",
            "1",
            "-"
        ]);
        return arguments;
    }

    internal static IReadOnlyList<string> BuildPyAvFramedFfmpegArguments(
        string filename,
        long targetSample,
        int sampleRateHz)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        if (targetSample < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetSample));
        }

        if (sampleRateHz <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        var arguments = new List<string>
        {
            "-hide_banner",
            "-loglevel",
            "level+info",
            "-nostdin",
            "-copyts"
        };
        long seekTimestamp = Math.Max(0, (targetSample / 1000) - sampleRateHz);
        if (seekTimestamp > 0)
        {
            arguments.Add("-ss");
            arguments.Add(FormatSeekSeconds(seekTimestamp, 1_000_000));
            arguments.Add("-noaccurate_seek");
            arguments.Add("-seek_timestamp");
            arguments.Add("1");
            arguments.Add("-seek2any");
            arguments.Add("1");
        }

        arguments.AddRange(
        [
            "-i", filename,
            "-map", "0:a:0",
            "-af", "aformat=sample_fmts=s16:channel_layouts=mono,ashowinfo",
            "-f", "s16le",
            "-acodec", "pcm_s16le",
            "-ac", "1",
            "-"
        ]);
        return arguments;
    }

    internal static bool TryParsePyAvAudioFrameGeometry(
        string line,
        out PyAvAudioFrameGeometry geometry)
    {
        geometry = default;
        if (!line.Contains("Parsed_ashowinfo_", StringComparison.Ordinal)
            || !TryParseInt64Field(line, "nb_samples:", out long logicalSamples)
            || logicalSamples <= 0
            || logicalSamples > int.MaxValue)
        {
            return false;
        }

        long? presentationRfSample = null;
        if (TryParseInt64Field(line, "pts:", out long presentationSample)
            && presentationSample is >= long.MinValue / 1000 and <= long.MaxValue / 1000)
        {
            presentationRfSample = presentationSample * 1000;
        }

        geometry = new PyAvAudioFrameGeometry(
            checked((int)logicalSamples),
            presentationRfSample);
        return true;
    }

    private static bool TryParseInt64Field(string line, string field, out long value)
    {
        int start = line.IndexOf(field, StringComparison.Ordinal);
        if (start < 0)
        {
            value = 0;
            return false;
        }

        start += field.Length;
        int end = line.IndexOf(' ', start);
        ReadOnlySpan<char> token = end < 0
            ? line.AsSpan(start)
            : line.AsSpan(start, end - start);
        return long.TryParse(
            token,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out value);
    }

    internal static ContainerAudioInfo? ProbeContainerAudioInfo(string filename)
    {
        var startInfo = new ProcessStartInfo("ffprobe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ExternalToolProcess.Configure(startInfo);
        foreach (string argument in new[]
        {
            "-v", "error",
            "-select_streams", "a:0",
            "-show_entries", "stream=sample_rate,channels,sample_fmt",
            "-of", "json",
            filename
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            ProcessTextOutput result = ExternalToolProcess.Capture(startInfo);
            return result.ExitStatus.ExitCode == 0
                ? ParseContainerAudioInfo(result.StandardOutput)
                : null;
        }
        catch (Exception ex) when (ex is Win32Exception
            or InvalidOperationException
            or JsonException
            or FormatException
            or OverflowException)
        {
            return null;
        }
    }

    private static ContainerAudioInfo? ParseContainerAudioInfo(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("streams", out JsonElement streams)
            || streams.ValueKind != JsonValueKind.Array
            || streams.GetArrayLength() == 0)
        {
            return null;
        }

        JsonElement stream = streams[0];
        string? sampleRateText = stream.TryGetProperty("sample_rate", out JsonElement sampleRateValue)
            ? sampleRateValue.GetString()
            : null;
        if (!int.TryParse(
                sampleRateText,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int sampleRate)
            || sampleRate <= 0)
        {
            return null;
        }

        int channels = stream.TryGetProperty("channels", out JsonElement channelValue)
            ? channelValue.GetInt32()
            : 1;
        string sampleFormat = stream.TryGetProperty("sample_fmt", out JsonElement sampleFormatValue)
            ? sampleFormatValue.GetString() ?? string.Empty
            : string.Empty;
        bool requiresPadding = channels > 0
            && sampleFormat.Length > 0
            && (channels != 1 || !string.Equals(sampleFormat, "s16", StringComparison.Ordinal));
        return new ContainerAudioInfo(
            sampleRate,
            requiresPadding);
    }
}

internal sealed record ContainerAudioInfo(
    int SampleRateHz,
    bool RequiresPyAvPlanePadding)
{
    public static ContainerAudioInfo Default { get; } = new(
        FfmpegPcm16SampleLoader.ContainerAudioSampleRateHz,
        false);
}
