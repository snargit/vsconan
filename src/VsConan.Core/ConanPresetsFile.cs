using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsConan.Core;

/// <summary>A CMakePresets.json that Conan's CMakeToolchain generated for one profile.</summary>
public static class ConanPresetsFile
{
    /// <summary>
    /// Rewrites each configure preset's <c>toolchainFile</c> as <c>${sourceDir}/...</c>, relative to
    /// <paramref name="sourceDirectory"/>. Since 2.3 Conan writes it relative to the build
    /// folder, and CMake caches that relative value, so VS reports "The toolchain file has changed"
    /// and offers to delete the cache on every reconfigure (and CMake before 4.5 warns that
    /// CMAKE_TOOLCHAIN_FILE was unused). The macro expands to the same absolute path each time and
    /// keeps the file free of absolute paths. A path outside the source folder gets ".." parts (for
    /// example, <c>${sourceDir}/../out/app/...</c> for a workspace package whose build folder is next
    /// to it). Paths on another drive, or that already use a macro, are left alone.
    /// </summary>
    /// <returns>True if the file changed.</returns>
    public static bool AnchorToolchainFiles(string presetsFile, string sourceDirectory)
    {
        JObject document;
        try
        {
            document = JObject.Parse(File.ReadAllText(presetsFile));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }

        if (document["configurePresets"] is not JArray presets)
        {
            return false;
        }

        var changed = false;
        foreach (var preset in presets)
        {
            var anchored = AnchorToolchainFile(
                (string?)preset["toolchainFile"], (string?)preset["binaryDir"], sourceDirectory);
            if (anchored is not null)
            {
                preset["toolchainFile"] = anchored;
                changed = true;
            }
        }

        if (!changed)
        {
            return false;
        }

        // Match Conan's four-space indentation so the file still reads like Conan's own output.
        using var text = new StringWriter();
        using (var writer = new JsonTextWriter(text) { Formatting = Formatting.Indented, Indentation = 4 })
        {
            document.WriteTo(writer);
        }

        return AtomicFile.WriteAllTextIfChanged(presetsFile, text.ToString());
    }

    /// <summary>The <c>${sourceDir}</c> form of a preset's toolchain file, or null to leave it as it is.</summary>
    internal static string? AnchorToolchainFile(string? toolchainFile, string? binaryDir, string sourceDirectory)
    {
        if (string.IsNullOrEmpty(toolchainFile) || toolchainFile!.Contains("$"))
        {
            return null;
        }

        var root = Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string full;
        if (Path.IsPathRooted(toolchainFile))
        {
            full = Path.GetFullPath(toolchainFile);
        }
        else
        {
            // CMake resolves a relative toolchainFile against the build folder (binaryDir), which is
            // itself relative to the source folder if it isn't absolute.
            if (string.IsNullOrEmpty(binaryDir) || binaryDir!.Contains("$"))
            {
                return null;
            }

            full = Path.GetFullPath(Path.Combine(root, binaryDir, toolchainFile));
        }

        var relative = RelativeTo(root, full);
        return relative is null ? null : "${sourceDir}/" + relative;
    }

    /// <summary>
    /// The path of <paramref name="full"/> relative to <paramref name="root"/>, with '/', and with ".."
    /// for each folder up from <paramref name="root"/> (for example, for a build folder next to a
    /// workspace package). Null if the two paths are on different drives.
    /// </summary>
    internal static string? RelativeTo(string root, string full)
    {
        if (!string.Equals(Path.GetPathRoot(root), Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
        var from = root.Split(separators, StringSplitOptions.RemoveEmptyEntries);
        var to = full.Split(separators, StringSplitOptions.RemoveEmptyEntries);
        var common = 0;
        while (common < from.Length && common < to.Length && string.Equals(from[common], to[common], StringComparison.OrdinalIgnoreCase))
        {
            common++;
        }

        var parts = Enumerable.Repeat("..", from.Length - common).Concat(to.Skip(common)).ToList();
        return parts.Count == 0 ? null : string.Join("/", parts);
    }
}
