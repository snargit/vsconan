using System.Collections.Generic;

namespace VsConan.Core;

/// <summary>
/// Arguments for a single install of one host profile: <c>conan install</c>, or for a workspace
/// <c>conan workspace super-install</c> or <c>conan workspace install</c>, which take the same options.
/// </summary>
public sealed class ConanInstallRequest
{
    public ConanInstallRequest(string projectDirectory, string hostProfile, string buildProfile)
    {
        ProjectDirectory = projectDirectory;
        HostProfile = hostProfile;
        BuildProfile = buildProfile;
    }

    public string ProjectDirectory { get; }

    public string HostProfile { get; }

    public string BuildProfile { get; }

    /// <summary>CMake generator written into the presets. Ninja is what VS's CMake integration expects.</summary>
    public string Generator { get; set; } = "Ninja";

    public bool BuildMissing { get; set; } = true;

    /// <summary>
    /// What to install. A <see cref="ConanProjectKind.Workspace"/> installs as one project: its
    /// packages' external dependencies, with the generators of conanws.py's root conanfile.
    /// <see cref="ConanProjectKind.WorkspacePackages"/> installs each package, in dependency order,
    /// as an editable with its own generators. Conan finds a workspace from the working directory,
    /// so neither command takes a folder.
    /// </summary>
    public ConanProjectKind Kind { get; set; } = ConanProjectKind.Conanfile;

    /// <summary>
    /// For <see cref="ConanProjectKind.WorkspacePackages"/>: the package folders, where VsConan reads
    /// the presets of each package after the install (<see cref="PackagePresetsList"/>). If it is
    /// empty, <see cref="ConanCli.InstallAsync"/> asks Conan for the folders.
    /// </summary>
    public IReadOnlyList<string> PackageFolders { get; set; } = System.Array.Empty<string>();

    public IReadOnlyList<string> BuildArguments()
    {
        var command = Kind switch
        {
            ConanProjectKind.Workspace => new[] { "workspace", "super-install" },
            ConanProjectKind.WorkspacePackages => new[] { "workspace", "install" },
            _ => new[] { "install", ProjectDirectory },
        };
        var args = new List<string>(command)
        {
            "-pr:h", HostProfile,
            "-pr:b", BuildProfile,
            // Put the profile name into cmake_layout's build folder and preset names
            // (e.g. build/<profile>/Release, conan-<profile>-release) so profiles don't collide.
            "-c", $"tools.cmake.cmake_layout:build_folder_vars=['const.{HostProfile}']",
            "-c", $"tools.cmake.cmaketoolchain:generator={Generator}",
            // VsConan writes CMakeUserPresets.json once after all profiles, so VS reloads once. For
            // packages that build separately, Conan lists each package's presets in a file that VS
            // does not read, one file for each profile.
            "-c", "tools.cmake.cmaketoolchain:user_presets="
                + (Kind == ConanProjectKind.WorkspacePackages ? PackagePresetsList.ConfValue(HostProfile) : string.Empty),
        };

        // The JSON graph on stdout reports where the presets were generated. 'conan workspace
        // install' has no --format; the files of PackagePresetsList give the presets instead.
        if (Kind != ConanProjectKind.WorkspacePackages)
        {
            args.Add("--format=json");
        }

        if (BuildMissing)
        {
            args.Add("--build=missing");
        }

        return args;
    }
}
