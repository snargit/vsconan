using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace VsConan.Core;

/// <summary>A CMakePresets.json that an install generated for a package of a workspace whose packages build separately.</summary>
public sealed class PackagePresetsFile
{
    public PackagePresetsFile(string package, string file)
    {
        Package = package;
        File = file;
    }

    /// <summary>The package folder, which is the CMake source folder of the presets.</summary>
    public string Package { get; }

    /// <summary>The full path of the CMakePresets.json. It can be outside <see cref="Package"/>.</summary>
    public string File { get; }
}

public sealed class ProfileInstallResult
{
    public ProfileInstallResult(
        string profile, int exitCode, string? presetsFile, string? errorOutput = null, CMakeUsage? cmakeUsage = null,
        IReadOnlyList<PackagePresetsFile>? packagePresets = null, InstallGraph? graph = null, ConanAuthFailure? authFailure = null)
    {
        Profile = profile;
        AuthFailure = authFailure;
        Graph = graph;
        ExitCode = exitCode;
        PresetsFile = presetsFile;
        PackagePresets = packagePresets ?? Array.Empty<PackagePresetsFile>();
        PresetsFiles = packagePresets is not null
            ? packagePresets.Select(presets => presets.File).ToList()
            : presetsFile is null ? Array.Empty<string>() : new[] { presetsFile };
        ErrorOutput = errorOutput;
        CMakeUsage = cmakeUsage;
    }

    public string Profile { get; }

    public int ExitCode { get; }

    /// <summary>The CMakePresets.json Conan generated for this profile, if the install succeeded.</summary>
    public string? PresetsFile { get; }

    /// <summary>
    /// Every CMakePresets.json Conan generated for this profile: <see cref="PresetsFile"/>, or for a
    /// workspace whose packages build separately, the files of <see cref="PackagePresets"/>.
    /// </summary>
    public IReadOnlyList<string> PresetsFiles { get; }

    /// <summary>For a workspace whose packages build separately: each package and the presets that the install generated for it.</summary>
    public IReadOnlyList<PackagePresetsFile> PackagePresets { get; }

    /// <summary>The end of Conan's output, where it reports the error, if the install failed.</summary>
    public string? ErrorOutput { get; }

    /// <summary>The find_package() names and targets of the direct dependencies, if the install succeeded and CMakeDeps listed them.</summary>
    public CMakeUsage? CMakeUsage { get; }

    /// <summary>The dependency graph of the install, if it succeeded and Conan reported the graph.</summary>
    public InstallGraph? Graph { get; }

    /// <summary>If the install failed because a remote needs a log-in or rejected the credentials, the remote and the problem.</summary>
    public ConanAuthFailure? AuthFailure { get; }

    public bool Succeeded => ExitCode == 0;
}

/// <summary>
/// Runs <c>conan install</c> (for a workspace, <c>conan workspace super-install</c> or
/// <c>conan workspace install</c>) for each selected host profile. Each install writes the profile's
/// own CMakePresets.json (one per package if they build separately); <see cref="DependencySync"/>
/// then lists them in CMakeUserPresets.json.
/// </summary>
public sealed class ConanInstaller
{
    private readonly ConanCli _cli;

    public ConanInstaller(ConanCli cli)
    {
        _cli = cli;
    }

    public async Task<IReadOnlyList<ProfileInstallResult>> InstallAsync(
        ConanProject project,
        VsConanSettings settings,
        Action<string> onOutput,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? packageFolders = null)
    {
        var results = new List<ProfileInstallResult>();

        // Sequential on purpose: concurrent installs into the same Conan cache aren't safe.
        foreach (var profile in settings.HostProfiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var command = project.Kind switch
            {
                ConanProjectKind.Workspace => "conan workspace super-install",
                ConanProjectKind.WorkspacePackages => "conan workspace install",
                _ => "conan install",
            };
            onOutput($"========== {command}: profile '{profile}' ==========");

            var request = new ConanInstallRequest(project.RootDirectory, profile, settings.BuildProfile)
            {
                Kind = project.Kind,
                PackageFolders = packageFolders ?? Array.Empty<string>(),
            };
            results.Add(await _cli.InstallAsync(request, onOutput, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }
}
