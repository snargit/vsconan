using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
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
    /// <param name="environment">
    /// Variables to add to the environment of the process only. If they cannot be set, the method
    /// throws an <see cref="InvalidOperationException"/> and does not start the process.
    /// </param>
    public static Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory,
        Action<string>? onOutput,
        CancellationToken cancellationToken,
        bool streamStandardOutput = true,
        IReadOnlyDictionary<string, string>? environment = null) =>
        RunCommandLineAsync(
            fileName, string.Join(" ", arguments.Select(QuoteArgument)), workingDirectory, onOutput, cancellationToken, streamStandardOutput,
            environment);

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
        bool streamStandardOutput = true,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = CreateStartInfo(fileName, commandLine, workingDirectory);
        if (Environment(startInfo) is { } variables)
        {
            variables["NO_COLOR"] = "1";
            variables["PYTHONIOENCODING"] = "utf-8";
            if (environment is not null)
            {
                foreach (var pair in environment) variables[pair.Key] = pair.Value;
            }
        }
        else if (environment is not null)
        {
            throw new InvalidOperationException("VsConan cannot set the environment of the process.");
        }
        else
        {
            // Conan inherits the environment unchanged. Its output is not a TTY, so it has no colours anyway.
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

    /// <summary>
    /// The environment table of <paramref name="startInfo"/>, or null if it cannot be made.
    /// </summary>
    /// <remarks>
    /// The environment can have names that differ only in case (for example HTTPS_PROXY and
    /// https_proxy, when Visual Studio starts from a Unix-style shell). The table is case-insensitive,
    /// so its getter throws at the second name, and keeps the table that it made before the throw.
    /// This method then adds the remaining variables, and keeps the first of each pair. On Windows a
    /// process sees only one of the pair anyway.
    /// </remarks>
    internal static StringDictionary? Environment(ProcessStartInfo startInfo)
    {
        try
        {
            return startInfo.EnvironmentVariables;
        }
        catch (ArgumentException)
        {
        }

        try
        {
            var table = startInfo.EnvironmentVariables;
            foreach (DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
            {
                var name = (string)entry.Key;
                if (!table.ContainsKey(name)) table[name] = (string?)entry.Value;
            }

            return table;
        }
        catch (ArgumentException)
        {
            return null;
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
