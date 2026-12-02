using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using VHSDecode.Preview;

internal static class RealtimeSustainedPalSmoke
{
    private const int WarmupSeconds = 2;
    private const int MeasuredSeconds = 12;
    private const int WindowSeconds = 4;
    private const int FixtureRate = 40_000_000;
    private const int FixtureSampleCount = 4 * FixtureRate / 25;

    internal static void Verify(string fixture, string report, bool requireRealtime)
    {
        byte[] bytes = File.ReadAllBytes(fixture);
        if (bytes.Length != FixtureSampleCount * sizeof(short))
            throw new InvalidDataException("Expected four frames of signed 16-bit 40 MSPS PAL VHS RF.");
        ReadOnlySpan<short> fullRate = MemoryMarshal.Cast<byte, short>(bytes);
        var halfRate = new short[fullRate.Length / 2];
        for (int i = 0; i < halfRate.Length; i++)
            halfRate[i] = fullRate[2 * i];

        var results = new
        {
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            RequiresRealtime = requireRealtime,
            InputSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            Rates = new[] { Measure(halfRate, 20_000_000), Measure(fullRate, FixtureRate) }
        };
        string formatted = JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(report, formatted.ReplaceLineEndings("\r\n") + "\r\n");
        Console.WriteLine(formatted);
        foreach (RateResult result in results.Rates)
        {
            if (result.Fields < MeasuredSeconds * 50 - 2
                || result.MaximumFieldIntervalMs > 20.5 || result.MinimumFieldIntervalMs < 19.5
                || !result.Locked)
                throw new InvalidDataException($"{result.SampleRate} S/s lost PAL field cadence or video lock.");
            if (requireRealtime && (result.RealtimeFactor < 1.0 || result.SlowestWindowFactor < 1.0))
                throw new InvalidDataException($"{result.SampleRate} S/s could not sustain realtime preview.");
        }
    }

    private static RateResult Measure(ReadOnlySpan<short> signal, int sampleRate)
    {
        var options = new RealtimePreviewOptions(PreviewSourceFormat.Vhs, PreviewVideoStandard.Pal, sampleRate)
        {
            DecodeThreads = 4
        };
        int measuredFields = 0;
        bool measuring = false;
        TimeSpan? previous = null;
        bool? previousTop = null;
        double minIntervalMs = double.PositiveInfinity, maxIntervalMs = 0;
        using var warmupHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var session = new RealtimePreviewSession(options, field =>
        {
            if (field.Width <= 0 || field.Height != 288 || field.Bgra.Length != field.Stride * field.Height
                || field.FieldsPerSecond != 50 || previousTop == field.IsTopField
                || previous is TimeSpan last && field.Timestamp <= last)
                throw new InvalidDataException($"Invalid PAL field at {field.Timestamp} for {sampleRate} S/s.");

            if (measuring)
            {
                measuredFields++;
                if (previous is TimeSpan prior)
                {
                    double interval = (field.Timestamp - prior).TotalMilliseconds;
                    minIntervalMs = Math.Min(minIntervalMs, interval);
                    maxIntervalMs = Math.Max(maxIntervalMs, interval);
                }
            }
            else
                warmupHash.AppendData(field.Bgra.Span);
            previous = field.Timestamp;
            previousTop = field.IsTopField;
        });
        long source = 0;
        Feed(session, signal, source, WarmupSeconds * sampleRate);
        source += WarmupSeconds * sampleRate;
        string warmupBgraSha256 = Convert.ToHexString(warmupHash.GetHashAndReset()).ToLowerInvariant();
        measuring = true;
        var windows = new double[MeasuredSeconds / WindowSeconds];
        for (int i = 0; i < windows.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            Feed(session, signal, source, WindowSeconds * sampleRate);
            windows[i] = Stopwatch.GetElapsedTime(start).TotalSeconds;
            source += WindowSeconds * sampleRate;
        }
        bool locked = session.LockStatus is { HorizontalLocked: true, VerticalLocked: true };
        session.Finish();
        double elapsed = windows.Sum();
        return new(sampleRate, MeasuredSeconds, elapsed, MeasuredSeconds / elapsed,
            WindowSeconds / windows.Max(), measuredFields,
            double.IsFinite(minIntervalMs) ? minIntervalMs : 0, maxIntervalMs, locked, warmupBgraSha256);
    }

    private static void Feed(RealtimePreviewSession session, ReadOnlySpan<short> signal, long firstSample, int count)
    {
        const int blockSamples = 65_536;
        for (long end = firstSample + count; firstSample < end;)
        {
            int offset = (int)(firstSample % signal.Length);
            int size = (int)Math.Min(end - firstSample, Math.Min(blockSamples, signal.Length - offset));
            session.Process(signal.Slice(offset, size), firstSample);
            firstSample += size;
        }
    }

    private sealed record RateResult(int SampleRate, int InputSeconds, double ElapsedSeconds, double RealtimeFactor,
        double SlowestWindowFactor, int Fields, double MinimumFieldIntervalMs, double MaximumFieldIntervalMs,
        bool Locked, string WarmupBgraSha256);
}
