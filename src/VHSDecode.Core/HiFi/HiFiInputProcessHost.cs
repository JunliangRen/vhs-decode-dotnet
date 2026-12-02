using System.ComponentModel;
using System.Diagnostics;
using VHSDecode.Core.Processes;

namespace VHSDecode.Core.HiFi;

internal readonly record struct HiFiToolProbeResult(
    bool Found,
    string? FirstOutputLine);

internal interface IHiFiInputProcessHost
{
    HiFiToolProbeResult Probe(
        string fileName,
        IReadOnlyList<string> arguments);

    IHiFiSampleReader Open(
        string fileName,
        IReadOnlyList<string> arguments,
        HiFiRawSampleFormat format,
        long? totalSamples);
}

internal sealed class SystemHiFiInputProcessHost : IHiFiInputProcessHost
{
    public static SystemHiFiInputProcessHost Instance { get; } = new();

    private SystemHiFiInputProcessHost()
    {
    }

    public HiFiToolProbeResult Probe(
        string fileName,
        IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ExternalToolProcess.Configure(startInfo);
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return default;
            }

            process.StandardInput.Close();
            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            Task.WhenAll(standardOutput, standardError).GetAwaiter().GetResult();
            string firstOutputLine = standardOutput.Result
                .Split('\n', 2)[0]
                .TrimEnd('\r');
            return new HiFiToolProbeResult(true, firstOutputLine);
        }
        catch (Win32Exception)
        {
            return default;
        }
    }

    public IHiFiSampleReader Open(
        string fileName,
        IReadOnlyList<string> arguments,
        HiFiRawSampleFormat format,
        long? totalSamples)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ExternalToolProcess.Configure(startInfo);
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"Failed to start {fileName}.");
        }

        return new ProcessSampleReader(process, format, totalSamples);
    }

    private sealed class ProcessSampleReader : IHiFiSampleReader
    {
        private readonly Process _process;
        private readonly HiFiNormalizedInputReader _reader;
        private readonly Task<string> _stderrTask;
        private bool _disposed;

        public ProcessSampleReader(
            Process process,
            HiFiRawSampleFormat format,
            long? totalSamples)
        {
            _process = process;
            _reader = new HiFiNormalizedInputReader(
                process.StandardOutput.BaseStream,
                format,
                ownsStream: false);
            _stderrTask = process.StandardError.ReadToEndAsync();
            TotalSamples = totalSamples;
        }

        public long? TotalSamples { get; }

        public int Read(Span<float> destination, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int read = _reader.Read(destination, cancellationToken);
            if (read == 0)
            {
                _process.WaitForExit();
                if (_process.ExitCode != 0)
                {
                    string detail = _stderrTask.GetAwaiter().GetResult().Trim();
                    throw new InvalidDataException(
                        $"Error decoding input rf: {(detail.Length == 0 ? $"{_process.StartInfo.FileName} exited with code {_process.ExitCode}" : detail)}");
                }
            }

            return read;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _reader.Dispose();
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }

                _process.WaitForExit();
            }
            catch (InvalidOperationException)
            {
            }
            finally
            {
                _process.Dispose();
            }
        }
    }
}
