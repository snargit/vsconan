using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsConan.Core;

/// <summary>
/// For a workspace whose packages build separately: the file in which Conan lists the presets that
/// one install generated for one package. VsConan sets <c>tools.cmake.cmaketoolchain:user_presets</c>
/// to <c>.vsconan/presets-&lt;profile&gt;.json</c>. Conan then writes that file in each package folder,
/// with an include of the package's CMakePresets.json for the profile. Visual Studio does not read the
/// file, so it does not reload when Conan writes it. VsConan deletes the files before each install, so
/// a file that is there after the install comes from that install.
/// </summary>
public static class PackagePresetsList
{
    /// <summary>The folder, in each package folder, of the files that Conan writes.</summary>
    public const string FolderName = ".vsconan";

    /// <summary>The value of <c>tools.cmake.cmaketoolchain:user_presets</c> for a host profile. Conan resolves it against each package folder.</summary>
    public static string ConfValue(string hostProfile) => FolderName + "/presets-" + SafeName(hostProfile) + ".json";

    public static string GetPath(string packageFolder, string hostProfile) =>
        Path.Combine(packageFolder, FolderName, "presets-" + SafeName(hostProfile) + ".json");

    /// <summary>
    /// Deletes the file of each package for the profile, so that an old file cannot give an incorrect
    /// result. Also writes a .gitignore in each .vsconan folder, so that Git ignores the files.
    /// </summary>
    public static void Prepare(IEnumerable<string> packageFolders, string hostProfile)
    {
        foreach (var package in packageFolders)
        {
            try
            {
                var path = GetPath(package, hostProfile);
                if (File.Exists(path)) File.Delete(path);

                var folder = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(folder);
                var gitignore = Path.Combine(folder, ".gitignore");
                if (!File.Exists(gitignore))
                {
                    File.WriteAllText(gitignore, "# Written by VsConan. Conan writes the files in this folder at each install.\n*\n");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// The presets files that the package's file includes, as full paths. Empty if the install
    /// generated no presets for the package (for example, its conanfile does not use CMakeToolchain).
    /// </summary>
    public static IReadOnlyList<string> Read(string packageFolder, string hostProfile)
    {
        var path = GetPath(packageFolder, hostProfile);
        try
        {
            return ParseIncludes(File.ReadAllText(path), Path.GetDirectoryName(path)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>Reads the "include" list of Conan's file. Each relative path is relative to <paramref name="folder"/>.</summary>
    internal static IReadOnlyList<string> ParseIncludes(string json, string folder)
    {
        try
        {
            return ((JObject.Parse(json)["include"] as JArray) ?? new JArray())
                .Select(include => include.Type == JTokenType.String ? (string?)include : null)
                .Where(include => !string.IsNullOrEmpty(include))
                .Select(include => Path.GetFullPath(Path.Combine(folder, include!)))
                .ToList();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>The profile name with each character that is not safe in a file name changed to '_'.</summary>
    internal static string SafeName(string profile)
    {
        var name = new StringBuilder(profile.Length);
        foreach (var c in profile)
        {
            name.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        }

        return name.ToString();
    }
}
