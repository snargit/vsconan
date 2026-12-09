using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace VsConan.Core;

/// <summary>
/// Bookkeeping the extension keeps for a project, in .vs/VsConan/state.json. Unlike
/// <see cref="VsConanSettings"/> this is never edited by the user.
/// </summary>
public sealed class VsConanState
{
    /// <summary>True while VsConan (rather than the user) has VS's CMake integration turned off.</summary>
    [JsonProperty("cmakeGateClosed")]
    public bool CMakeGateClosed { get; set; }

    /// <summary>
    /// True once the first-run profile window has been shown for this folder, whatever the user
    /// chose. After that, profile changes go through the Tools > Conan menu.
    /// </summary>
    [JsonProperty("firstRunPromptShown")]
    public bool FirstRunPromptShown { get; set; }

    /// <summary>True once the "switch to CMake Targets View" info bar has been offered for this folder.</summary>
    [JsonProperty("targetsViewHintShown")]
    public bool TargetsViewHintShown { get; set; }

    /// <summary><see cref="InstallFingerprint"/> of the last fully successful install.</summary>
    [JsonProperty("installFingerprint")]
    public string? InstallFingerprint { get; set; }

    /// <summary>
    /// For a workspace whose packages build separately, the packages VsConan wrote a
    /// CMakeUserPresets.json for, relative to the root, in the order they install (dependencies first).
    /// </summary>
    [JsonProperty("packagePresets", NullValueHandling = NullValueHandling.Ignore)]
    public List<string>? PackagePresets { get; set; }

    /// <summary>
    /// The "sourceDirectory" list VsConan last wrote to .vs/CMakeWorkspaceSettings.json, so it only
    /// ever replaces its own; null if VsConan hasn't set one.
    /// </summary>
    [JsonProperty("sourceDirectories", NullValueHandling = NullValueHandling.Ignore)]
    public List<string>? SourceDirectories { get; set; }

    /// <summary>
    /// Per host profile, the find_package() names and targets from its last successful install, so
    /// they can be reported when nothing needs installing.
    /// </summary>
    [JsonProperty("cmakeUsage", NullValueHandling = NullValueHandling.Ignore)]
    public Dictionary<string, CMakeUsage>? CMakeUsage { get; set; }

    /// <summary>The remembered <see cref="CMakeUsage"/> of these profiles, in their order; null if there is none.</summary>
    public Dictionary<string, CMakeUsage>? CMakeUsageOf(IEnumerable<string> profiles)
    {
        var selected = new Dictionary<string, CMakeUsage>();
        foreach (var profile in profiles)
        {
            if (CMakeUsage is not null && CMakeUsage.TryGetValue(profile, out var usage) && !selected.ContainsKey(profile))
            {
                selected.Add(profile, usage);
            }
        }

        return selected.Count > 0 ? selected : null;
    }

    public static string GetPath(string projectDirectory) =>
        Path.Combine(projectDirectory, ".vs", "VsConan", "state.json");

    public static VsConanState Load(string projectDirectory)
    {
        var path = GetPath(projectDirectory);
        if (!File.Exists(path))
        {
            return new VsConanState();
        }

        return JsonConvert.DeserializeObject<VsConanState>(File.ReadAllText(path)) ?? new VsConanState();
    }

    public void Save(string projectDirectory)
    {
        AtomicFile.WriteAllTextIfChanged(GetPath(projectDirectory), JsonConvert.SerializeObject(this, Formatting.Indented));
    }
}
