using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsConan.Core;

/// <summary>
/// An item in a Conan cache: a recipe reference, optionally narrowed to a recipe revision, a package
/// ID and a package revision. <see cref="ToString"/> gives Conan's form,
/// <c>name/version@user/channel#rrev:package_id#prev</c>, which the list, cache path and remove
/// commands take.
/// </summary>
public sealed class ConanCacheItem : IEquatable<ConanCacheItem>
{
    public ConanCacheItem(string reference, string? recipeRevision = null, string? packageId = null, string? packageRevision = null)
    {
        if (string.IsNullOrEmpty(reference)) throw new ArgumentException("A reference is necessary.", nameof(reference));
        if (packageId is not null && recipeRevision is null) throw new ArgumentException("A package ID needs a recipe revision.", nameof(packageId));
        if (packageRevision is not null && packageId is null) throw new ArgumentException("A package revision needs a package ID.", nameof(packageRevision));

        Reference = reference;
        RecipeRevision = recipeRevision;
        PackageId = packageId;
        PackageRevision = packageRevision;
    }

    /// <summary><c>name/version</c>, with <c>@user/channel</c> when the recipe has them.</summary>
    public string Reference { get; }

    public string? RecipeRevision { get; }

    public string? PackageId { get; }

    public string? PackageRevision { get; }

    /// <summary>The recipe name: the part of <see cref="Reference"/> before the slash.</summary>
    public string Name => NameOf(Reference);

    public bool IsPackage => PackageId is not null;

    public ConanCacheItem WithRecipeRevision(string revision) => new(Reference, revision);

    public ConanCacheItem WithPackageId(string packageId) =>
        new(Reference, RecipeRevision ?? throw new InvalidOperationException("No recipe revision."), packageId);

    public ConanCacheItem WithPackageRevision(string revision) =>
        new(Reference, RecipeRevision, PackageId ?? throw new InvalidOperationException("No package ID."), revision);

    /// <summary>
    /// True if this item contains <paramref name="other"/>: removing this item also removes the other
    /// one. A reference contains all its revisions, a recipe revision all its packages, and so on.
    /// </summary>
    public bool Contains(ConanCacheItem other) =>
        string.Equals(Reference, other.Reference, StringComparison.Ordinal)
        && Narrows(RecipeRevision, other.RecipeRevision)
        && Narrows(PackageId, other.PackageId)
        && Narrows(PackageRevision, other.PackageRevision);

    private static bool Narrows(string? mine, string? theirs) => mine is null || string.Equals(mine, theirs, StringComparison.Ordinal);

    /// <summary>
    /// The items to remove for a selection: each item once, and none that another selected item
    /// contains. The order of the selection is kept.
    /// </summary>
    public static IReadOnlyList<ConanCacheItem> WithoutContained(IEnumerable<ConanCacheItem> items)
    {
        var distinct = items.Distinct().ToList();
        return distinct.Where(item => !distinct.Any(other => !other.Equals(item) && other.Contains(item))).ToList();
    }

    public static string NameOf(string reference)
    {
        var slash = reference.IndexOf('/');
        return slash < 0 ? reference : reference.Substring(0, slash);
    }

    public override string ToString()
    {
        var text = Reference;
        if (RecipeRevision is not null) text += "#" + RecipeRevision;
        if (PackageId is not null) text += ":" + PackageId;
        if (PackageRevision is not null) text += "#" + PackageRevision;
        return text;
    }

    public bool Equals(ConanCacheItem? other) => other is not null && string.Equals(ToString(), other.ToString(), StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as ConanCacheItem);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(ToString());
}

/// <summary>A revision of a recipe or a package, with the time Conan created it.</summary>
public sealed class ConanRevision
{
    public ConanRevision(string id, DateTimeOffset? timestamp)
    {
        Id = id;
        Timestamp = timestamp;
    }

    public string Id { get; }

    public DateTimeOffset? Timestamp { get; }
}

/// <summary>A binary of a recipe revision: its package ID and the information Conan computed it from.</summary>
public sealed class ConanPackageInfo
{
    public ConanPackageInfo(
        string packageId,
        IReadOnlyList<KeyValuePair<string, string>> settings,
        IReadOnlyList<KeyValuePair<string, string>> options,
        IReadOnlyList<string> requires)
    {
        PackageId = packageId;
        Settings = settings;
        Options = options;
        Requires = requires;
    }

    public string PackageId { get; }

    public IReadOnlyList<KeyValuePair<string, string>> Settings { get; }

    public IReadOnlyList<KeyValuePair<string, string>> Options { get; }

    /// <summary>The requirements that are part of the package ID, as Conan gives them.</summary>
    public IReadOnlyList<string> Requires { get; }

    /// <summary>A short label from the main settings, for example "Windows x86_64 msvc 195 Release".</summary>
    public string Summary
    {
        get
        {
            var keys = new[] { "os", "arch", "compiler", "compiler.version", "build_type" };
            var parts = keys
                .Select(key => Settings.FirstOrDefault(setting => setting.Key == key).Value)
                .Where(value => !string.IsNullOrEmpty(value))
                .ToList();
            if (Options.Any(option => option.Key == "shared" && option.Value == "True"))
            {
                parts.Add("shared");
            }

            return parts.Count > 0 ? string.Join(" ", parts) : "no settings";
        }
    }
}

/// <summary>A <c>conan list</c> that Conan answered with an error, such as a reference that is not in the cache.</summary>
public sealed class ConanListException : Exception
{
    public ConanListException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Reads the package lists that <c>conan list --format=json</c> writes. The list has one key for
/// each place it searched ("Local Cache", or a remote name), then the references, their recipe
/// revisions, their packages and the package revisions, as far as the pattern went.
/// </summary>
public static class ConanPackageList
{
    /// <summary>The references in a <c>conan list "*"</c>, in Conan's order (by name, then version).</summary>
    public static IReadOnlyList<string> ParseReferences(string json) =>
        Origin(json).Properties().Select(property => property.Name).ToList();

    /// <summary>The recipe revisions of <paramref name="reference"/>, the latest first.</summary>
    public static IReadOnlyList<ConanRevision> ParseRecipeRevisions(string json, string reference) =>
        Revisions(Recipe(Origin(json), reference)?["revisions"] as JObject);

    /// <summary>The packages of a recipe revision, in Conan's order.</summary>
    public static IReadOnlyList<ConanPackageInfo> ParsePackages(string json, ConanCacheItem recipeRevision)
    {
        var packages = Packages(Origin(json), recipeRevision);
        if (packages is null) return Array.Empty<ConanPackageInfo>();

        return packages.Properties()
            .Select(property =>
            {
                var info = property.Value["info"] as JObject;
                return new ConanPackageInfo(
                    property.Name,
                    Pairs(info?["settings"] as JObject),
                    Pairs(info?["options"] as JObject),
                    info?["requires"] is JArray requires ? requires.Select(value => (string?)value ?? string.Empty).ToList() : Array.Empty<string>());
            })
            .ToList();
    }

    /// <summary>The revisions of a package, the latest first.</summary>
    public static IReadOnlyList<ConanRevision> ParsePackageRevisions(string json, ConanCacheItem package)
    {
        var packages = Packages(Origin(json), package);
        return Revisions(packages?[package.PackageId!]?["revisions"] as JObject);
    }

    /// <summary>
    /// Groups references by recipe name, and keeps the order of the names and of the references in
    /// each name.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> GroupByName(IEnumerable<string> references) =>
        references
            .GroupBy(ConanCacheItem.NameOf, StringComparer.Ordinal)
            .Select(group => new KeyValuePair<string, IReadOnlyList<string>>(group.Key, group.ToList()))
            .ToList();

    /// <summary>
    /// True if <paramref name="reference"/> matches a search: an empty search matches everything, a
    /// search with <c>*</c> or <c>?</c> is a wildcard pattern for the full reference, and other text
    /// matches anywhere in the reference. The comparison ignores case.
    /// </summary>
    public static bool Matches(string reference, string? search)
    {
        if (string.IsNullOrWhiteSpace(search)) return true;

        var text = search!.Trim();
        if (text.IndexOfAny(new[] { '*', '?' }) < 0)
        {
            return reference.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        var pattern = "^" + Regex.Escape(text).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(reference, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static JObject Origin(string json)
    {
        JObject root;
        try
        {
            root = JObject.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ConanListException($"Conan's package list is not valid JSON: {ex.Message}");
        }

        // One search place, the local cache or one remote.
        var origin = root.Properties().FirstOrDefault()?.Value as JObject ?? new JObject();
        if (origin["error"] is JValue error)
        {
            throw new ConanListException((string?)error ?? "Conan reported an error.");
        }

        return origin;
    }

    private static JObject? Recipe(JObject origin, string reference) => origin[reference] as JObject;

    private static JObject? Packages(JObject origin, ConanCacheItem item) =>
        Recipe(origin, item.Reference)?["revisions"]?[item.RecipeRevision!]?["packages"] as JObject;

    private static IReadOnlyList<ConanRevision> Revisions(JObject? revisions)
    {
        if (revisions is null) return Array.Empty<ConanRevision>();

        return revisions.Properties()
            .Select(property => new ConanRevision(property.Name, Timestamp(property.Value["timestamp"])))
            .OrderByDescending(revision => revision.Timestamp ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private static DateTimeOffset? Timestamp(JToken? token) =>
        token is JValue { Type: JTokenType.Float or JTokenType.Integer } value
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(value.Value<double>() * 1000))
            : null;

    private static IReadOnlyList<KeyValuePair<string, string>> Pairs(JObject? values) =>
        values is null
            ? Array.Empty<KeyValuePair<string, string>>()
            : values.Properties().Select(property => new KeyValuePair<string, string>(property.Name, property.Value.ToString())).ToList();
}
