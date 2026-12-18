using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsConan.Core;

/// <summary>The result of <c>conan remote login</c> or <c>conan remote logout</c>.</summary>
public sealed class ConanLoginResult
{
    public ConanLoginResult(bool succeeded, string? user, bool authenticated, string? error = null, ConanAuthFailure? authFailure = null)
    {
        Succeeded = succeeded;
        User = user;
        Authenticated = authenticated;
        Error = error;
        AuthFailure = authFailure;
    }

    public bool Succeeded { get; }

    /// <summary>The user that Conan has for the remote after the command, if Conan reported it.</summary>
    public string? User { get; }

    /// <summary>Conan has a token for <see cref="User"/> after the command.</summary>
    public bool Authenticated { get; }

    /// <summary>For a failure, the end of Conan's log. It never contains the password.</summary>
    public string? Error { get; }

    /// <summary>For a failure, the authentication problem, if Conan's log shows one.</summary>
    public ConanAuthFailure? AuthFailure { get; }
}

/// <summary>
/// The parts of a log-in that do not run Conan. The password goes to Conan only in the
/// environment of the one <c>conan remote login</c> process (see <see cref="PasswordVariable"/>).
/// It is never on a command line, in a file or in the log.
/// </summary>
public static class ConanLogin
{
    /// <summary>The text that replaces the password if it occurs in Conan's log.</summary>
    public const string Mask = "******";

    /// <summary>
    /// The pattern that matches only <paramref name="remote"/>. <c>conan remote login</c> and
    /// <c>logout</c> take an fnmatch pattern, so the characters *, ? and [ go in brackets.
    /// </summary>
    public static string RemotePattern(string remote)
    {
        var pattern = new StringBuilder(remote.Length);
        foreach (var c in remote)
        {
            if (c is '*' or '?' or '[')
            {
                pattern.Append('[').Append(c).Append(']');
            }
            else
            {
                pattern.Append(c);
            }
        }

        return pattern.ToString();
    }

    /// <summary>
    /// The environment variable that Conan reads the password of <paramref name="remote"/> from
    /// (conan/internal/rest/remote_credentials.py). Python on Windows reads the environment without
    /// case, so the case of the name is not important.
    /// </summary>
    /// <exception cref="ArgumentException">The remote name cannot be part of a variable name.</exception>
    public static string PasswordVariable(string remote)
    {
        if (remote.Length == 0 || remote.IndexOf('=') >= 0 || remote.IndexOf('\0') >= 0)
        {
            throw new ArgumentException($"VsConan cannot give Conan a password for the remote '{remote}', because of the characters in its name.", nameof(remote));
        }

        return "CONAN_PASSWORD_" + remote.Replace("-", "_").ToUpperInvariant();
    }

    /// <summary>
    /// The arguments of <c>conan remote login</c>. The options come before "--", so that a remote
    /// or a user name that starts with "-" is not read as an option. There is no password argument.
    /// </summary>
    public static IReadOnlyList<string> LoginArguments(string remote, string user) =>
        new[] { "remote", "login", "-cc", ConanCli.NonInteractiveConf, "--format=json", "--", RemotePattern(remote), user };

    /// <summary>The arguments of <c>conan remote logout</c>.</summary>
    public static IReadOnlyList<string> LogoutArguments(string remote) =>
        new[] { "remote", "logout", "-cc", ConanCli.NonInteractiveConf, "--format=json", "--", RemotePattern(remote) };

    /// <summary>Replaces each occurrence of <paramref name="secret"/> in <paramref name="line"/> with <see cref="Mask"/>.</summary>
    public static string Redact(string line, string? secret) =>
        string.IsNullOrEmpty(secret) ? line : line.Replace(secret, Mask);

    /// <summary>
    /// The remote names that the pattern of <paramref name="remote"/> also matches. On Windows,
    /// fnmatch ignores case and treats / and \ as the same character.
    /// </summary>
    public static IReadOnlyList<string> OtherMatches(IEnumerable<string> remotes, string remote)
    {
        static string Key(string name) => name.ToLowerInvariant().Replace('/', '\\');
        var key = Key(remote);
        return remotes.Where(name => !string.Equals(name, remote, StringComparison.Ordinal) && Key(name) == key).ToList();
    }

    /// <summary>
    /// The files in the Conan home that give Conan credentials before the environment does: the
    /// auth_remote.py plug-in and credentials.json. If one of them has credentials for a remote,
    /// Conan does not use the password that VsConan gives it.
    /// </summary>
    public static IReadOnlyList<string> CredentialFiles(string conanHome) =>
        new[]
        {
            Path.Combine(conanHome, "extensions", "plugins", "auth_remote.py"),
            Path.Combine(conanHome, "credentials.json"),
        }.Where(File.Exists).ToList();

    /// <summary>
    /// The user and log-in state of <paramref name="remote"/> after the command, from the
    /// <c>--format=json</c> output of <c>conan remote login</c> or <c>logout</c>.
    /// </summary>
    public static (string? User, bool Authenticated) ParseResult(string json, string remote)
    {
        try
        {
            var token = JToken.Parse(json);
            var items = token is JArray array
                ? array.OfType<JObject>()
                : token is JObject map ? map.Properties().Select(p => p.Value).OfType<JObject>() : Enumerable.Empty<JObject>();
            foreach (var item in items)
            {
                if (item["info"] is JObject info && (string?)info["name"] == remote)
                {
                    return ((string?)info["user_name"], (bool?)info["authenticated"] ?? false);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidCastException or FormatException)
        {
        }

        return (null, false);
    }
}
