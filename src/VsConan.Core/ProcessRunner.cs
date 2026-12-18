using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VsConan.Core;

public sealed class ProcessResult
{
    public ProcessResult(int exitCode, string standardOutput)
    {
        ExitCode = exitCode;
        StandardOutput = standardOutput;
    }

    public int ExitCode { get; }

    public string StandardOutput { get; }
}

internal static class ProcessRunner
{
    /// <summary>
    /// Runs a process to completion. stderr lines, and stdout lines unless
    /// <paramref name="streamStandardOutput"/> is false, are passed to <paramref name="onOutput"/>
    /// (on a background thread). stdout is also returned so callers can parse it.
    /// </summary>
    public static Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory,
        Action<string>? onOutput,
        CancellationToken cancellationToken,
        bool streamStandardOutput = true) =>
        RunCommandLineAsync(
            fileName, string.Join(" ", arguments.Select(QuoteArgument)), workingDirectory, onOutput, cancellationToken, streamStandardOutput);

    /// <summary>
    /// <see cref="RunAsync"/> with the command line as it is, for programs that don't parse it by the
    /// CommandLineToArgvW rules (cmd.exe).
    /// </summary>
    public static async Task<ProcessResult> RunCommandLineAsync(
        string fileName,
        string commandLine,
        string? workingDirectory,
        Action<string>? onOutput,
        CancellationToken cancellationToken,
        bool streamStandardOutput = true)
    {
        var startInfo = CreateStartInfo(fileName, commandLine, workingDirectory);
        try
        {
            startInfo.EnvironmentVariables["NO_COLOR"] = "1";
            startInfo.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        }
        catch (ArgumentException)
        {
            // The environment has names differing only in case (e.g. HTTPS_PROXY and https_proxy, when
            // VS was started from a Unix-style shell), which .NET Framework's case-insensitive table
            // rejects. The getter keeps the half-built table, so start over without touching the
            // environment: conan then inherits it unchanged, and its output isn't a TTY anyway.
            startInfo = CreateStartInfo(fileName, commandLine, workingDirectory);
        }

        var stdout = new StringBuilder();
        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (stdout) stdout.AppendLine(e.Data);
            if (streamStandardOutput) onOutput?.Invoke(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            onOutput?.Invoke(e.Data);
        };
        process.Exited += (_, _) =>
        {
            // .NET Framework can raise Exited twice: once from HasExited (in TryKill, as a cancellation
            // arrives when the process exits) and again from the wait callback, after this method has
            // disposed the process. An exception here is on a thread-pool thread and ends Visual Studio,
            // so it must not escape. The second call changes nothing, because the task is already complete.
            try
            {
                // The parameterless overload waits for the redirected streams to drain.
                process.WaitForExit();
                exited.TrySetResult(process.ExitCode);
            }
            catch (Exception ex)
            {
                exited.TrySetException(ex);
            }
        };

        process.Start();
        // No process that VsConan runs reads its input. If one tries to (for example, a prompt that
        // Conan's core:non_interactive does not stop), it gets the end of the input and does not wait for ever.
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using (cancellationToken.Register(() => TryKill(process)))
        {
            var exitCode = await exited.Task.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (stdout) return new ProcessResult(exitCode, stdout.ToString());
        }
    }

    private static ProcessStartInfo CreateStartInfo(string fileName, string commandLine, string? workingDirectory) =>
        new(fileName, commandLine)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory ?? string.Empty,
        };

    /// <summary>Quotes one argument following the CommandLineToArgvW rules.</summary>
    internal static string QuoteArgument(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
        {
            return argument;
        }

        var sb = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
            }
            else
            {
                sb.Append('\\', backslashes);
            }

            sb.Append(c);
            backslashes = 0;
        }

        sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch (InvalidOperationException)
        {
            // Already exited, or already disposed.
        }
        catch (Win32Exception)
        {
            // The process is terminating, or access is denied.
        }
    }
}
