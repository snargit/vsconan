using System;
using System.Text.RegularExpressions;

namespace VsConan.Core;

/// <summary>Why Conan could not use a remote.</summary>
public enum ConanAuthProblem
{
    /// <summary>The remote needs a log-in, and Conan could not ask for one because it runs non-interactively.</summary>
    LogInNeeded,

    /// <summary>Conan got credentials without a prompt (from the environment, credentials.json or a plug-in), and the remote rejected them.</summary>
    WrongCredentials,

    /// <summary>The remote accepted the user, but the user does not have permission for the action.</summary>
    PermissionDenied,
}

/// <summary>
/// A failure of a Conan command because a remote needs a log-in, or rejected the credentials.
/// <see cref="Detector"/> finds it in Conan's log. The log never has a password in it, because
/// Conan masks a password that it gets from the environment.
/// </summary>
public sealed class ConanAuthFailure
{
    // Conan adds "[Remote: <name>]" to an error that a remote caused (conan/errors.py).
    private static readonly Regex InteractiveDisabled = new(
        @"Conan interactive mode disabled\. \[Remote: (?<remote>[^\]]+)\]", RegexOptions.CultureInvariant);

    private static readonly Regex AuthenticationError = new(
        @"Authentication error in remote '(?<remote>[^']+)'", RegexOptions.CultureInvariant);

    // conan remote login with a wrong password (Conan 2.35).
    private static readonly Regex WrongUserOrPassword = new(
        @"Wrong user or password\. \[Remote: (?<remote>[^\]]+)\]", RegexOptions.CultureInvariant);

    private static readonly Regex PermissionDenied = new(
        @"Permission denied for user: '(?<user>[^']*)'.*\[Remote: (?<remote>[^\]]+)\]", RegexOptions.CultureInvariant);

    // An information line before the failure: Conan is about to get credentials for this remote.
    private static readonly Regex NeedsAuthentication = new(
        @"Remote '(?<remote>[^']+)' (?:needs|requires) authentication, obtaining credentials", RegexOptions.CultureInvariant);

    public ConanAuthFailure(string remote, ConanAuthProblem problem, string? user = null)
    {
        Remote = remote;
        Problem = problem;
        User = user;
    }

    /// <summary>The name of the remote.</summary>
    public string Remote { get; }

    public ConanAuthProblem Problem { get; }

    /// <summary>For <see cref="ConanAuthProblem.PermissionDenied"/>, the user that the remote rejected, if Conan reported it.</summary>
    public string? User { get; }

    /// <summary>A short description for the Output window and the status bar.</summary>
    public string Describe() => Problem switch
    {
        ConanAuthProblem.WrongCredentials => $"remote '{Remote}' rejected the credentials",
        ConanAuthProblem.PermissionDenied when !string.IsNullOrEmpty(User) => $"user '{User}' has no permission on remote '{Remote}'",
        ConanAuthProblem.PermissionDenied => $"permission denied on remote '{Remote}'",
        _ => $"log-in needed for remote '{Remote}'",
    };

    /// <summary>
    /// Finds an authentication failure in Conan's log, one line at a time. Safe to call from the
    /// output threads. An error line wins over an information line, and the last error line wins.
    /// </summary>
    public sealed class Detector
    {
        private readonly object _lock = new();
        private ConanAuthFailure? _failure;
        private string? _remoteNeedingAuthentication;
        private bool _interactiveDisabled;

        public void Add(string line)
        {
            var text = CMakeUsageCollector.StripEscapes(line);
            if (text.IndexOf("Remote", StringComparison.OrdinalIgnoreCase) < 0
                && text.IndexOf("interactive mode disabled", StringComparison.Ordinal) < 0)
            {
                return;
            }

            ConanAuthFailure? found = null;
            Match match;
            if ((match = InteractiveDisabled.Match(text)).Success)
            {
                found = new ConanAuthFailure(match.Groups["remote"].Value.Trim(), ConanAuthProblem.LogInNeeded);
            }
            else if ((match = AuthenticationError.Match(text)).Success || (match = WrongUserOrPassword.Match(text)).Success)
            {
                found = new ConanAuthFailure(match.Groups["remote"].Value.Trim(), ConanAuthProblem.WrongCredentials);
            }
            else if ((match = PermissionDenied.Match(text)).Success)
            {
                found = new ConanAuthFailure(
                    match.Groups["remote"].Value.Trim(), ConanAuthProblem.PermissionDenied, NullIfEmpty(match.Groups["user"].Value));
            }

            lock (_lock)
            {
                if (found is not null)
                {
                    _failure = found;
                }
                else if ((match = NeedsAuthentication.Match(text)).Success)
                {
                    _remoteNeedingAuthentication = match.Groups["remote"].Value.Trim();
                }
                else if (text.IndexOf("Conan interactive mode disabled", StringComparison.Ordinal) >= 0)
                {
                    // The error without the remote name, for example from a plug-in.
                    _interactiveDisabled = true;
                }
            }
        }

        /// <summary>The failure, or null if the log does not show one.</summary>
        public ConanAuthFailure? Result
        {
            get
            {
                lock (_lock)
                {
                    if (_failure is not null) return _failure;
                    return _interactiveDisabled && _remoteNeedingAuthentication is { } remote
                        ? new ConanAuthFailure(remote, ConanAuthProblem.LogInNeeded)
                        : null;
                }
            }
        }

        private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
    }
}
