using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsConan.Core;

/// <summary>
/// A remote in the Conan home, from <c>conan remote list --format=json</c>, and its log-in state,
/// from <c>conan remote list-users --format=json</c>. It never has a password or a token: Conan
/// does not report them. A user name and a password in the URL are hidden (see <see cref="Url"/>).
/// </summary>
public sealed class ConanRemote
{
    private static readonly Regex UrlCredentials = new(@"://[^/\s@]+@", RegexOptions.CultureInvariant);

    public ConanRemote(string name, string url)
    {
        Name = name;
        Url = HideCredentials(url);
    }

    public string Name { get; }

    /// <summary>The URL, with any "user:password@" part replaced by "(not shown)@".</summary>
    public string Url { get; }

    public bool Enabled { get; set; } = true;

    public bool VerifySsl { get; set; } = true;

    /// <summary>Conan asks for a log-in before the first request, and does not try anonymous access.</summary>
    public bool ForceAuth { get; set; }

    public bool RecipesOnly { get; set; }

    /// <summary>The reference patterns that Conan looks for in this remote, or null for all.</summary>
    public IReadOnlyList<string>? AllowedPackages { get; set; }

    /// <summary>Another type of remote than a Conan server (for example, local-recipes-index), if Conan reported one.</summary>
    public string? RemoteType { get; set; }

    /// <summary>The user that Conan has for the remote, or null for anonymous.</summary>
    public string? User { get; set; }

    /// <summary>Conan has a token for <see cref="User"/>.</summary>
    public bool Authenticated { get; set; }

    /// <summary>The URL uses http, so a password goes to the server without encryption.</summary>
    public bool IsUnencrypted => Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    /// <summary>Replaces a "user:password@" or "token@" part of a URL with "(not shown)@".</summary>
    public static string HideCredentials(string url) =>
        UrlCredentials.Replace(url, "://" + ConanProfileInfo.Hidden + "@");

    /// <summary>
    /// Joins the outputs of <c>conan remote list --format=json</c> and <c>conan remote list-users
    /// --format=json</c>, in Conan's order of the remotes. Throws a <see cref="FormatException"/> if
    /// the remote list is not understood. A user list that is not understood gives no users.
    /// </summary>
    public static IReadOnlyList<ConanRemote> Parse(string remotesJson, string? usersJson)
    {
        JArray remotes;
        try
        {
            remotes = JArray.Parse(remotesJson);
        }
        catch (JsonException ex)
        {
            throw new FormatException("Conan's list of remotes is not in the expected format.", ex);
        }

        var users = ParseUsers(usersJson);
        var result = new List<ConanRemote>();
        foreach (var item in remotes.OfType<JObject>())
        {
            var name = (string?)item["name"];
            if (string.IsNullOrEmpty(name)) continue;

            var remote = new ConanRemote(name!, (string?)item["url"] ?? string.Empty)
            {
                Enabled = (bool?)item["enabled"] ?? true,
                VerifySsl = (bool?)item["verify_ssl"] ?? true,
                ForceAuth = (bool?)item["force_auth"] ?? false,
                RecipesOnly = (bool?)item["recipes_only"] ?? false,
                AllowedPackages = item["allowed_packages"] is JArray allowed
                    ? allowed.Select(pattern => (string?)pattern).Where(pattern => !string.IsNullOrEmpty(pattern)).Select(pattern => pattern!).ToList()
                    : null,
                RemoteType = (string?)item["remote_type"],
            };
            if (users.TryGetValue(remote.Name, out var user))
            {
                remote.User = user.User;
                remote.Authenticated = user.Authenticated;
            }

            result.Add(remote);
        }

        return result;
    }

    private static Dictionary<string, (string? User, bool Authenticated)> ParseUsers(string? json)
    {
        var users = new Dictionary<string, (string?, bool)>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return users;

        try
        {
            foreach (var item in JArray.Parse(json!).OfType<JObject>())
            {
                if ((string?)item["name"] is { Length: > 0 } name)
                {
                    users[name] = ((string?)item["user_name"], (bool?)item["authenticated"] ?? false);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidCastException or FormatException)
        {
            users.Clear();
        }

        return users;
    }
}
