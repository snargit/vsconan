using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VsConan.Core;

public sealed class ProfileInstallResult
{
    public ProfileInstallResult(
        string profile, int exitCode, string? presetsFile, string? errorOutput = null, CMakeUsage? cmakeUsage = null)
    {
        Profile = profile;
        ExitCode = exitCode;
        PresetsFile = presetsFile;
        ErrorOutput = errorOutput;
        CMakeUsage = cmakeUsage;
    }

    public string Profile { get; }

    public int ExitCode { get; }

    /// <summary>The CMakePresets.json Conan generated for this profile, if the install succeeded.</summary>
    public string? PresetsFile { get; }

    /// <summary>The end of Conan's output, where it reports the error, if the install failed.</summary>
    public string? ErrorOutput { get; }

    /// <summary>The find_package() names and targets of the direct dependencies, if the install succeeded and CMakeDeps listed them.</summary>
    public CMakeUsage? CMakeUsage { get; }

    public bool Succeeded => ExitCode == 0;
}

/// <summary>
/// Runs <c>conan install</c> (for a workspace, <c>conan workspace super-install</c>) for each selected host profile. Each install writes the profile's
/// own CMakePresets.json; <see cref="DependencySync"/> then lists them in CMakeUserPresets.json.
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
        CancellationToken cancellationToken)
    {
        var results = new List<ProfileInstallResult>();

        // Sequential on purpose: concurrent installs into the same Conan cache aren't safe.
        foreach (var profile in settings.HostProfiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var command = project.IsWorkspace ? "conan workspace super-install" : "conan install";
            onOutput($"========== {command}: profile '{profile}' ==========");

            var request = new ConanInstallRequest(project.RootDirectory, profile, settings.BuildProfile)
            {
                Workspace = project.IsWorkspace,
            };
            results.Add(await _cli.InstallAsync(request, onOutput, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }
}
