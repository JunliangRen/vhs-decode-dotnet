using System.ComponentModel;
using System.Diagnostics;
using VHSDecode.Core.Processes;

namespace VHSDecode.Preview;

internal static class FfmpegHlsWindowProcess
{
    internal static void Write(
        string ffmpegPath,
        string workingDirectory,
        IReadOnlyList<string> arguments,
        Action<Stream> writeInput,
        CancellationToken cancellationToken,
        FfmpegHlsWindowMode mode)
    {
        using Process process = Start(ffmpegPath, workingDirectory, arguments, mode);
        Task<string> stderr;
        ProcessExitStatus exitStatus;
        try
        {
            stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            writeInput(process.StandardInput.BaseStream);
            process.StandardInput.Close();
            exitStatus = process.WaitForExitStatusAsync(cancellationToken).GetAwaiter().GetResult();
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            ExternalToolProcess.Stop(process);
            throw;
        }

        string diagnostic = stderr.GetAwaiter().GetResult();
        if (exitStatus.ExitCode != 0)
        {
            string operation = mode == FfmpegHlsWindowMode.CopyMux ? "H.264 copy-mux" : "HLS encoder";
            throw new InvalidOperationException(
                $"FFmpeg {operation} failed with {ExternalToolProcess.DescribeFailure(exitStatus)}: {diagnostic.Trim()}");
        }
    }

    private static Process Start(
        string ffmpegPath, string workingDirectory, IReadOnlyList<string> arguments, FfmpegHlsWindowMode mode)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true
        };
        ExternalToolProcess.Configure(startInfo);
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException(mode == FfmpegHlsWindowMode.CopyMux
                    ? "Could not start FFmpeg copy-mux."
                    : "Could not start FFmpeg.");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            process.Dispose();
            throw new InvalidOperationException($"Could not start FFmpeg at '{ffmpegPath}'.", ex);
        }

        return process;
    }
}
