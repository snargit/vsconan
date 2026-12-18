using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsConan.Core;

/// <summary>
/// A profile as Conan resolves it (<c>conan profile show --format=json</c>), for the details pane of
/// the Conan Explorer. Environment values and configuration values whose names suggest a secret are
/// not kept, because the details pane is visible to UI automation and so to agents.
/// </summary>
public sealed class ConanProfileInfo
{
    /// <summary>The text that replaces a value that is not shown.</summary>
    public const string Hidden = "(not shown)";

    private static readonly Regex SecretName = new(
        "password|passwd|secret|token|credential|api[_-]?key|private[_-]?key|auth",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Credentials = new(@"://[^/\s:@]+:[^/\s@]*@", RegexOptions.CultureInvariant);

    private ConanProfileInfo()
    {
    }

    public IReadOnlyList<KeyValuePair<string, string>> Settings { get; private set; } = Array.Empty<KeyValuePair<string, string>>();

    /// <summary>Settings for some packages only, as "pattern: setting".</summary>
    public IReadOnlyList<KeyValuePair<string, string>> PackageSettings { get; private set; } = Array.Empty<KeyValuePair<string, string>>();

    public IReadOnlyList<KeyValuePair<string, string>> Options { get; private set; } = Array.Empty<KeyValuePair<string, string>>();

    /// <summary>The tool requirements, as the pattern of the packages and the reference.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> ToolRequires { get; private set; } = Array.Empty<KeyValuePair<string, string>>();

    public IReadOnlyList<KeyValuePair<string, string>> Conf { get; private set; } = Array.Empty<KeyValuePair<string, string>>();

    /// <summary>The names of the environment variables of the build and run environments. Their values are not kept.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Environment { get; private set; } = Array.Empty<KeyValuePair<string, string>>();

    /// <summary>
    /// Reads one context (<c>host</c> or <c>build</c>) from the output of <c>conan profile show --format=json</c>.
    /// Null if the output does not have that context.
    /// </summary>
    public static ConanProfileInfo? Parse(string json, string context = "host")
    {
        JObject document;
        try
        {
            document = JObject.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (document[context] is not JObject profile) return null;

        return new ConanProfileInfo
        {
            Settings = Pairs(profile["settings"]),
            PackageSettings = Nested(profile["package_settings"]),
            Options = Pairs(profile["options"]),
            ToolRequires = Nested(profile["tool_requires"]),
            Conf = Pairs(profile["conf"]).Select(pair => IsSecret(pair.Key) || HasCredentials(pair.Value) ? Pair(pair.Key, Hidden) : pair).ToList(),
            Environment = EnvironmentNames(profile, "build_env", "Build").Concat(EnvironmentNames(profile, "run_env", "Run")).ToList(),
        };
    }

    /// <summary>True if the name of a value suggests a password, a token or another secret.</summary>
    public static bool IsSecret(string name) => SecretName.IsMatch(name);

    /// <summary>True if the text has a URL with a user name and a password, such as https://user:password@host.</summary>
    public static bool HasCredentials(string text) => Credentials.IsMatch(text);

    private static List<KeyValuePair<string, string>> Pairs(JToken? token) =>
        token is JObject entries
            ? entries.Properties().Select(entry => Pair(entry.Name, Text(entry.Value))).ToList()
            : new List<KeyValuePair<string, string>>();

    /// <summary>A dictionary of a pattern to a dictionary or a list, as "pattern" and each value.</summary>
    private static List<KeyValuePair<string, string>> Nested(JToken? token)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        if (token is not JObject patterns) return pairs;
        foreach (var pattern in patterns.Properties())
        {
            switch (pattern.Value)
            {
                case JObject values:
                    pairs.AddRange(values.Properties().Select(value => Pair(pattern.Name, value.Name + "=" + Text(value.Value))));
                    break;
                case JArray items:
                    pairs.AddRange(items.Select(item => Pair(pattern.Name, Text(item))));
                    break;
                default:
                    pairs.Add(Pair(pattern.Name, Text(pattern.Value)));
                    break;
            }
        }

        return pairs;
    }

    /// <summary>
    /// The variable names of an environment, which Conan gives as text with a line for each
    /// variable, for example "PATH+=(path)C:/tools". The values can have secrets, so they are hidden.
    /// </summary>
    private static IEnumerable<KeyValuePair<string, string>> EnvironmentNames(JObject profile, string key, string label)
    {
        var token = profile[key];
        IEnumerable<string> names = token switch
        {
            JObject variables => variables.Properties().Select(variable => variable.Name),
            JValue { Type: JTokenType.String } text => ((string)text!)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => Regex.Match(line, @"^\s*([^=+!\s]+)").Groups[1].Value)
                .Where(name => name.Length > 0),
            _ => Enumerable.Empty<string>(),
        };

        return names.Distinct(StringComparer.Ordinal).Select(name => Pair(label + " environment", name + " = " + Hidden));
    }

    private static string Text(JToken? token) => token switch
    {
        JValue { Value: null } => string.Empty,
        JValue value => Convert.ToString(value.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
        null => string.Empty,
        _ => token.ToString(Formatting.None),
    };

    private static KeyValuePair<string, string> Pair(string key, string value) => new(key, value);
}
