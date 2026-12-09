using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace VsConan.Core;

/// <summary>
/// The CMake projects VS loads from a folder with no root CMakeLists.txt: the "sourceDirectory"
/// setting in .vs/CMakeWorkspaceSettings.json, which VsConan sets to a workspace's packages. VsConan
/// changes the setting only while it holds what VsConan last wrote, so a list the user wrote stays.
/// </summary>
public static class CMakeSourceDirectories
{
    private const string SourceDirectory = "sourceDirectory";

    /// <summary>The current setting, as full paths; empty if it isn't set.</summary>
    public static IReadOnlyList<string> Read(string projectDirectory)
    {
        var value = CMakeGate.ReadSettings(projectDirectory)[SourceDirectory];
        var paths = value switch
        {
            JArray array => array.Select(token => (string?)token),
            JValue { Type: JTokenType.String } single => new[] { (string?)single },
            _ => Enumerable.Empty<string?>(),
        };
        return paths
            .Where(path => !string.IsNullOrEmpty(path))
            .Select(path => Path.GetFullPath(Path.Combine(projectDirectory, path!)))
            .ToList();
    }

    /// <summary>
    /// Sets the CMake projects to <paramref name="folders"/> (full paths, in the order VS should list
    /// them), or removes VsConan's setting if there are none.
    /// </summary>
    /// <returns>False if the user's own setting is in the way, so nothing changed.</returns>
    public static bool Write(string projectDirectory, IEnumerable<string> folders)
    {
        var relative = folders.Select(folder => UserPresetsFile.RelativePath(projectDirectory, folder)).ToList();
        if (relative.Count == 0)
        {
            Clear(projectDirectory);
            return true;
        }

        var settings = CMakeGate.ReadSettings(projectDirectory);
        var state = VsConanState.Load(projectDirectory);
        if (!IsOurs(settings, state))
        {
            return false;
        }

        // Record ownership first: a stale record is harmless, an unrecorded list would look like the user's.
        state.SourceDirectories = relative;
        state.Save(projectDirectory);

        settings[SourceDirectory] = new JArray(relative);
        CMakeGate.WriteSettings(projectDirectory, settings);
        return true;
    }

    /// <summary>Removes the setting if VsConan wrote it, e.g. once a workspace has a root CMakeLists.txt again.</summary>
    public static void Clear(string projectDirectory)
    {
        var state = VsConanState.Load(projectDirectory);
        if (state.SourceDirectories is null)
        {
            return;
        }

        var settings = CMakeGate.ReadSettings(projectDirectory);
        if (IsOurs(settings, state) && settings.Remove(SourceDirectory))
        {
            CMakeGate.WriteSettings(projectDirectory, settings);
        }

        state.SourceDirectories = null;
        state.Save(projectDirectory);
    }

    private static bool IsOurs(JObject settings, VsConanState state)
    {
        var current = settings[SourceDirectory];
        return current is null
            || (state.SourceDirectories is not null && JToken.DeepEquals(current, new JArray(state.SourceDirectories)));
    }
}
