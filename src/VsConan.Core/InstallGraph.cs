using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsConan.Core;

/// <summary>A dependency of a package in an <see cref="InstallGraph"/>.</summary>
public sealed class InstallGraphRequirement
{
    /// <summary>The <see cref="InstallGraphNode.Id"/> of the package that is required.</summary>
    [JsonProperty("node")]
    public string Node { get; set; } = string.Empty;

    /// <summary>True for a tool requirement: a package that runs during the build, in the build context.</summary>
    [JsonProperty("build", DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool Build { get; set; }

    /// <summary>True for a test requirement.</summary>
    [JsonProperty("test", DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool Test { get; set; }
}

/// <summary>
/// A package in an <see cref="InstallGraph"/>. It has only the values that the Conan Explorer
/// shows. It has no URLs, folders, environment or configuration from the graph.
/// </summary>
public sealed class InstallGraphNode
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary><c>name/version</c>, with <c>@user/channel</c> when the recipe has them. For the consumer, its label, for example <c>conanfile.txt</c>.</summary>
    [JsonProperty("ref")]
    public string Reference { get; set; } = string.Empty;

    [JsonProperty("rrev", NullValueHandling = NullValueHandling.Ignore)]
    public string? RecipeRevision { get; set; }

    [JsonProperty("packageId", NullValueHandling = NullValueHandling.Ignore)]
    public string? PackageId { get; set; }

    [JsonProperty("prev", NullValueHandling = NullValueHandling.Ignore)]
    public string? PackageRevision { get; set; }

    /// <summary>Where the recipe came from, as Conan reports it: Cache, Downloaded, Updated, Editable, Consumer and others.</summary>
    [JsonProperty("recipe", NullValueHandling = NullValueHandling.Ignore)]
    public string? Recipe { get; set; }

    /// <summary>What the install did for the binary, as Conan reports it: Cache, Download, Build, Skip, Editable, Missing and others.</summary>
    [JsonProperty("binary", NullValueHandling = NullValueHandling.Ignore)]
    public string? Binary { get; set; }

    /// <summary>"host" or "build".</summary>
    [JsonProperty("context", NullValueHandling = NullValueHandling.Ignore)]
    public string? Context { get; set; }

    /// <summary>The name of the remote that the recipe came from, if any.</summary>
    [JsonProperty("remote", NullValueHandling = NullValueHandling.Ignore)]
    public string? Remote { get; set; }

    /// <summary>The name of the remote that the binary came from, if any.</summary>
    [JsonProperty("binaryRemote", NullValueHandling = NullValueHandling.Ignore)]
    public string? BinaryRemote { get; set; }

    [JsonProperty("packageType", NullValueHandling = NullValueHandling.Ignore)]
    public string? PackageType { get; set; }

    [JsonProperty("license", NullValueHandling = NullValueHandling.Ignore)]
    public string? License { get; set; }

    [JsonProperty("description", NullValueHandling = NullValueHandling.Ignore)]
    public string? Description { get; set; }

    [JsonProperty("settings")]
    public Dictionary<string, string> Settings { get; set; } = new();

    [JsonProperty("options")]
    public Dictionary<string, string> Options { get; set; } = new();

    /// <summary>The direct requirements of the package, in the order that Conan gives them.</summary>
    [JsonProperty("requires")]
    public List<InstallGraphRequirement> Requires { get; set; } = new();

    /// <summary>True for a package that the install did not need, so Conan did not get its binary.</summary>
    [JsonIgnore]
    public bool IsSkipped => Binary == "Skip";

    /// <summary>True for an editable package, which is in a folder of the user and not in the cache.</summary>
    [JsonIgnore]
    public bool IsEditable => Binary is "Editable" or "EditableBuild" || Recipe == "Editable";

    /// <summary>
    /// The package in the cache, with its revisions, if Conan knows them. Null for the consumer, for
    /// an editable package and for a package that has no binary.
    /// </summary>
    [JsonIgnore]
    public ConanCacheItem? CacheItem
    {
        get
        {
            if (IsEditable || RecipeRevision is null || Recipe == "Consumer") return null;
            if (PackageId is null || IsSkipped || Binary is "Missing" or "Invalid") return new ConanCacheItem(Reference, RecipeRevision);
            return new ConanCacheItem(Reference, RecipeRevision, PackageId, PackageRevision);
        }
    }

    /// <summary>A short description of <see cref="Binary"/> for the tree, for example "built" or "downloaded".</summary>
    [JsonIgnore]
    public string State => Binary switch
    {
        "Cache" => "in the cache",
        "Download" => "downloaded",
        "Update" => "updated",
        "Build" => "built",
        "Skip" => "not needed",
        "Editable" or "EditableBuild" => "editable",
        "Missing" => "missing",
        "Invalid" => "invalid",
        "Platform" => "from the platform",
        null => string.Empty,
        _ => Binary,
    };
}

/// <summary>
/// The dependency graph of one install, from the JSON that <c>conan install --format=json</c> writes.
/// </summary>
public sealed class InstallGraph
{
    /// <summary>The packages, with the consumer (the conanfile of the folder) first.</summary>
    [JsonProperty("nodes")]
    public List<InstallGraphNode> Nodes { get; set; } = new();

    [JsonIgnore]
    public InstallGraphNode? Root => Nodes.FirstOrDefault();

    /// <summary>The packages other than the consumer.</summary>
    [JsonIgnore]
    public IEnumerable<InstallGraphNode> Packages => Nodes.Skip(1);

    public InstallGraphNode? Find(string id) => Nodes.FirstOrDefault(node => node.Id == id);

    /// <summary>Reads the graph from the output of <c>conan install --format=json</c>. Null if the output has no graph.</summary>
    public static InstallGraph? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        JObject document;
        try
        {
            document = JObject.Parse(json!);
        }
        catch (JsonException)
        {
            return null;
        }

        if (document["graph"]?["nodes"] is not JObject nodes) return null;

        var graph = new InstallGraph();
        foreach (var property in nodes.Properties().OrderBy(property => NodeOrder(property.Name)).ThenBy(property => property.Name, StringComparer.Ordinal))
        {
            if (property.Value is not JObject node) continue;
            graph.Nodes.Add(ReadNode(property.Name, node));
        }

        return graph.Nodes.Count > 0 ? graph : null;
    }

    private static InstallGraphNode ReadNode(string id, JObject node)
    {
        var name = Text(node["name"]);
        var version = Text(node["version"]);
        var user = Text(node["user"]);
        var channel = Text(node["channel"]);
        string reference;
        if (name is not null && version is not null)
        {
            reference = name + "/" + version + (user is null ? string.Empty : "@" + user + "/" + (channel ?? "_"));
        }
        else
        {
            // The consumer, or a node that Conan gives no name for: use the reference without the revision.
            reference = Text(node["label"]) ?? (Text(node["ref"]) ?? id).Split('#')[0];
        }

        var result = new InstallGraphNode
        {
            Id = id,
            Reference = reference,
            RecipeRevision = Text(node["rrev"]),
            PackageId = Text(node["package_id"]),
            PackageRevision = Text(node["prev"]),
            Recipe = Text(node["recipe"]),
            Binary = Text(node["binary"]),
            Context = Text(node["context"]),
            Remote = Text(node["remote"]),
            BinaryRemote = Text(node["binary_remote"]),
            PackageType = Text(node["package_type"]),
            License = node["license"] is JArray licenses ? string.Join(", ", licenses.Select(Text).Where(text => text is not null)) : Text(node["license"]),
            Description = Text(node["description"]),
            Settings = Values(node["settings"]),
            Options = Values(node["options"]),
        };

        if (result.PackageType == "unknown") result.PackageType = null;

        if (node["dependencies"] is JObject dependencies)
        {
            foreach (var dependency in dependencies.Properties().OrderBy(property => NodeOrder(property.Name)))
            {
                // Conan lists the transitive dependencies too. The tree shows the direct ones under each package.
                if (dependency.Value is not JObject edge || edge["direct"]?.Type != JTokenType.Boolean || !(bool)edge["direct"]!) continue;
                result.Requires.Add(new InstallGraphRequirement
                {
                    Node = dependency.Name,
                    Build = edge["build"]?.Type == JTokenType.Boolean && (bool)edge["build"]!,
                    Test = edge["test"]?.Type == JTokenType.Boolean && (bool)edge["test"]!,
                });
            }
        }

        return result;
    }

    private static long NodeOrder(string id) =>
        long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : long.MaxValue;

    /// <summary>The text of a string, number or Boolean value. Null for no value, an empty string, an object or an array.</summary>
    private static string? Text(JToken? token) =>
        token is JValue { Value: not null } value
            && Convert.ToString(value.Value, CultureInfo.InvariantCulture) is { Length: > 0 } text
            ? text
            : null;

    private static Dictionary<string, string> Values(JToken? token)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (token is not JObject entries) return values;
        foreach (var entry in entries.Properties())
        {
            if (Text(entry.Value) is { } value) values[entry.Name] = value;
        }

        return values;
    }
}

/// <summary>The graph of the last successful install of one host profile.</summary>
public sealed class InstalledGraph
{
    [JsonProperty("installed")]
    public DateTimeOffset Installed { get; set; }

    [JsonProperty("buildProfile")]
    public string BuildProfile { get; set; } = string.Empty;

    [JsonProperty("graph")]
    public InstallGraph Graph { get; set; } = new();
}

/// <summary>
/// The install graphs of a folder, one for each host profile, in .vs/VsConan/graphs.json. The Conan
/// Explorer shows them under This Folder. VsConan writes the file after each install.
/// </summary>
public sealed class InstallGraphStore
{
    [JsonProperty("profiles")]
    public Dictionary<string, InstalledGraph> Profiles { get; set; } = new(StringComparer.Ordinal);

    public static string GetPath(string projectDirectory) =>
        Path.Combine(projectDirectory, ".vs", "VsConan", "graphs.json");

    /// <summary>Reads the file. An empty store if the file does not exist or VsConan cannot read it.</summary>
    public static InstallGraphStore Load(string projectDirectory)
    {
        var path = GetPath(projectDirectory);
        try
        {
            if (File.Exists(path) && JsonConvert.DeserializeObject<InstallGraphStore>(File.ReadAllText(path)) is { } store)
            {
                store.Profiles = new Dictionary<string, InstalledGraph>(store.Profiles ?? new(), StringComparer.Ordinal);
                return store;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return new InstallGraphStore();
    }

    public void Save(string projectDirectory) =>
        AtomicFile.WriteAllTextIfChanged(GetPath(projectDirectory), JsonConvert.SerializeObject(this, Formatting.Indented));

    /// <summary>
    /// The graphs to keep after an install, for the selected host profiles: a profile that installed
    /// gets the graph of this install, and a profile that failed keeps the graph of its last good
    /// install, because it also keeps the presets of that install.
    /// </summary>
    public static InstallGraphStore Remember(
        InstallGraphStore previous, IEnumerable<string> hostProfiles, string buildProfile,
        IReadOnlyList<ProfileInstallResult> results, DateTimeOffset now)
    {
        var store = new InstallGraphStore();
        foreach (var profile in hostProfiles)
        {
            if (store.Profiles.ContainsKey(profile)) continue;

            var result = results.FirstOrDefault(r => r.Profile == profile);
            if (result is { Succeeded: true })
            {
                if (result.Graph is not null)
                {
                    store.Profiles[profile] = new InstalledGraph { Installed = now, BuildProfile = buildProfile, Graph = result.Graph };
                }
            }
            else if (previous.Profiles.TryGetValue(profile, out var last))
            {
                store.Profiles[profile] = last;
            }
        }

        return store;
    }
}
