using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace VsConan.Core;

public enum SyncOutcome
{
    /// <summary>The last install is still current; nothing ran.</summary>
    UpToDate,

    /// <summary>Every profile installed and CMakeUserPresets.json is current.</summary>
    Installed,

    /// <summary>At least one profile failed; presets were published for the ones that succeeded.</summary>
    PartiallyFailed,

    /// <summary>A hand-written CMakeUserPresets.json is in the way; nothing ran.</summary>
    UserPresetsNotOwned,

    /// <summary>The project is a workspace and Conan is older than <see cref="DependencySync.MinimumWorkspaceConanVersion"/>; nothing ran.</summary>
    ConanTooOld,
}

public sealed class SyncResult
{
    public SyncResult(SyncOutcome outcome, IReadOnlyList<ProfileInstallResult> profiles)
    {
        Outcome = outcome;
        Profiles = profiles;
    }

    public SyncOutcome Outcome { get; }

    public IReadOnlyList<ProfileInstallResult> Profiles { get; }
}

/// <summary>
/// Brings a project's Conan dependencies up to date before VS's CMake integration uses them.
/// The CMake integration is paused (<see cref="CMakeGate"/>) while Conan runs, and
/// CMakeUserPresets.json is written once at the end, so VS configures once with the final state.
/// </summary>
public sealed class DependencySync
{
    /// <summary>
    /// The first Conan with workspaces on by default (experimental, no longer behind
    /// CONAN_WORKSPACE_ENABLE), whose <c>workspace super-install</c> VsConan uses.
    /// </summary>
    public static readonly Version MinimumWorkspaceConanVersion = new(2, 35, 0);

    /// <summary>Whether this Conan version (null if unknown) can install a workspace.</summary>
    public static bool SupportsWorkspaces(Version? conanVersion) => conanVersion is not null && conanVersion >= MinimumWorkspaceConanVersion;

    private readonly ConanCli _cli;

    public DependencySync(ConanCli cli)
    {
        _cli = cli;
    }

    /// <summary>
    /// The folders whose CMakeUserPresets.json VsConan manages: the project's own, or for a workspace
    /// whose packages build separately, the packages it published presets for in the last install,
    /// dependencies first.
    /// </summary>
    public static IReadOnlyList<string> PresetFolders(ConanProject project)
    {
        if (!project.BuildsPackagesSeparately)
        {
            return new[] { project.RootDirectory };
        }

        return (VsConanState.Load(project.RootDirectory).PackagePresets ?? new List<string>())
            .Select(folder => Path.GetFullPath(Path.Combine(project.RootDirectory, folder)))
            .ToList();
    }

    /// <summary>The configure presets VS has from <see cref="PresetFolders"/>, each name once.</summary>
    public static IReadOnlyList<string> CurrentConfigurePresetNames(ConanProject project) =>
        PresetFolders(project).SelectMany(UserPresetsFile.CurrentConfigurePresetNames).Distinct().ToList();

    /// <summary>
    /// The fingerprint of the project's current Conan inputs, or null if a selected profile can't be
    /// resolved (e.g. it was deleted), which callers treat as out of date. <paramref name="cli"/>
    /// should run in the project folder, so the project's Conan home applies.
    /// </summary>
    public static async Task<string?> CurrentFingerprintAsync(
        ConanProject project, VsConanSettings settings, ConanCli cli, CancellationToken cancellationToken)
    {
        var resolved = await ResolveInputsAsync(project, settings, cli, cancellationToken).ConfigureAwait(false);
        return resolved is null ? null : InstallFingerprint.Compute(project, settings, resolved);
    }

    /// <summary>What Conan reports for the project's fingerprint; null if a selected profile can't be resolved.</summary>
    private static async Task<ResolvedConanInputs?> ResolveInputsAsync(
        ConanProject project, VsConanSettings settings, ConanCli cli, CancellationToken cancellationToken)
    {
        try
        {
            var home = await cli.ConfigHomeAsync(cancellationToken).ConfigureAwait(false);
            var profiles = new List<string>();
            foreach (var host in settings.HostProfiles)
            {
                profiles.Add(await cli.ShowProfilesAsync(host, settings.BuildProfile, cancellationToken).ConfigureAwait(false));
            }

            var packages = project.IsWorkspace
                ? await cli.WorkspacePackageFoldersAsync(cancellationToken).ConfigureAwait(false)
                : null;
            return new ResolvedConanInputs(home, profiles, packages);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// True if the last successful install still matches the conanfile, conan.lock, conandata.yml and
    /// the Conan home and selected profiles as Conan resolves them now. Runs 'conan config home' and
    /// 'conan profile show' (once per host profile), and for a workspace 'conan workspace info'.
    /// </summary>
    public static async Task<bool> IsUpToDateAsync(
        ConanProject project, VsConanSettings settings, ConanCli cli, CancellationToken cancellationToken)
    {
        var state = VsConanState.Load(project.RootDirectory);
        var folders = PresetFolders(project);
        if (state.InstallFingerprint is null || folders.Count == 0 || !folders.All(HasPresets))
        {
            return false;
        }

        return state.InstallFingerprint == await CurrentFingerprintAsync(project, settings, cli, cancellationToken).ConfigureAwait(false);

        static bool HasPresets(string folder)
        {
            var includes = UserPresetsFile.ReadIncludes(folder);
            return includes.Count > 0 && includes.All(File.Exists);
        }
    }

    /// <summary>
    /// The CMake usage to remember after an install, for the selected profiles: a profile that installed
    /// gets this install's (none if CMakeDeps listed nothing, e.g. it has no dependencies left), and one
    /// that failed keeps its last good install's, as it keeps that install's presets.
    /// </summary>
    internal static Dictionary<string, CMakeUsage>? RememberCMakeUsage(
        IReadOnlyDictionary<string, CMakeUsage>? remembered,
        IEnumerable<string> hostProfiles,
        IReadOnlyList<ProfileInstallResult> results)
    {
        var usage = new Dictionary<string, CMakeUsage>();
        foreach (var profile in hostProfiles)
        {
            var result = results.FirstOrDefault(r => r.Profile == profile);
            var kept = result is { Succeeded: true }
                ? result.CMakeUsage
                : remembered is not null && remembered.TryGetValue(profile, out var last) ? last : null;
            if (kept is not null)
            {
                usage[profile] = kept;
            }
        }

        return usage.Count > 0 ? usage : null;
    }

    /// <param name="force">Install even if <see cref="IsUpToDateAsync"/>.</param>
    public async Task<SyncResult> RunAsync(
        ConanProject project,
        VsConanSettings settings,
        bool force,
        Action<string> onOutput,
        CancellationToken cancellationToken)
    {
        var directory = project.RootDirectory;
        var gate = new CMakeGate(directory);

        if (!force && await IsUpToDateAsync(project, settings, _cli, cancellationToken).ConfigureAwait(false))
        {
            gate.Open();
            return new SyncResult(SyncOutcome.UpToDate, Array.Empty<ProfileInstallResult>());
        }

        if (project.IsWorkspace)
        {
            var version = await _cli.VersionAsync(cancellationToken).ConfigureAwait(false);
            if (!SupportsWorkspaces(version))
            {
                onOutput($"This folder is a Conan workspace, which needs Conan {MinimumWorkspaceConanVersion} or later; "
                    + $"this is Conan {version?.ToString() ?? "of an unknown version"}. Upgrade it (e.g. pip install -U conan), "
                    + "then install again.");
                gate.Open();
                return new SyncResult(SyncOutcome.ConanTooOld, Array.Empty<ProfileInstallResult>());
            }
        }

        // Fingerprint the inputs before installing: if they change during the install, the saved
        // fingerprint no longer matches them and the next check reports the install as out of date.
        var resolved = await ResolveInputsAsync(project, settings, _cli, cancellationToken).ConfigureAwait(false);
        var fingerprint = resolved is null ? null : InstallFingerprint.Compute(project, settings, resolved);
        var packages = resolved?.WorkspacePackageFolders ?? Array.Empty<string>();

        var notOwned = (project.BuildsPackagesSeparately ? packages : new[] { directory })
            .FirstOrDefault(folder => !UserPresetsFile.CanWrite(folder));
        if (notOwned is not null)
        {
            onOutput($"{UserPresetsFile.GetPath(notOwned)} wasn't generated by Conan, so VsConan won't overwrite it. "
                + "Delete or rename it to let VsConan manage it.");
            gate.Open();
            return new SyncResult(SyncOutcome.UserPresetsNotOwned, Array.Empty<ProfileInstallResult>());
        }

        gate.Close();
        try
        {
            var results = await new ConanInstaller(_cli)
                .InstallAsync(project, settings, onOutput, cancellationToken)
                .ConfigureAwait(false);

            foreach (var result in results.Where(r => r.Succeeded && !r.PresetsFiles.Any(File.Exists)))
            {
                onOutput(project.BuildsPackagesSeparately
                    ? $"Warning: profile '{result.Profile}' produced no CMakePresets.json for any package. "
                        + "Do the packages' conanfiles use the CMakeToolchain generator?"
                    : $"Warning: profile '{result.Profile}' produced no CMakePresets.json. "
                        + "Does the conanfile use the CMakeToolchain generator?");
            }

            var allSucceeded = results.All(r => r.Succeeded);
            if (project.BuildsPackagesSeparately)
            {
                PublishPackagePresets(project, packages, results, allSucceeded, onOutput);
            }
            else
            {
                var presets = results
                    .Where(r => r.Succeeded)
                    .SelectMany(r => r.PresetsFiles)
                    .Where(File.Exists)
                    .ToList();

                foreach (var file in presets)
                {
                    ConanPresetsFile.AnchorToolchainFiles(file, directory);
                }

                if (!allSucceeded)
                {
                    // Keep the presets of failed profiles from their last good install rather than dropping them.
                    presets = UserPresetsFile.ReadIncludes(directory).Where(File.Exists)
                        .Concat(presets)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }

                UserPresetsFile.Write(directory, presets);

                // The folder may have been a workspace without a root CMakeLists.txt before.
                CMakeSourceDirectories.Clear(directory);
                var previous = VsConanState.Load(directory);
                if (previous.PackagePresets is not null)
                {
                    previous.PackagePresets = null;
                    previous.Save(directory);
                }
            }

            var state = VsConanState.Load(directory);
            state.InstallFingerprint = allSucceeded ? fingerprint : null;
            state.CMakeUsage = RememberCMakeUsage(state.CMakeUsage, settings.HostProfiles, results);
            state.Save(directory);

            InstallGraphStore
                .Remember(InstallGraphStore.Load(directory), settings.HostProfiles, settings.BuildProfile, results, DateTimeOffset.UtcNow)
                .Save(directory);

            return new SyncResult(allSucceeded ? SyncOutcome.Installed : SyncOutcome.PartiallyFailed, results);
        }
        finally
        {
            // Resume even on failure: a paused CMake integration with no explanation is worse than VS
            // configuring against the last good presets. Cancellation means the folder is closing or
            // VS is exiting, so stay paused and let the next open finish the install first.
            if (!cancellationToken.IsCancellationRequested)
            {
                gate.Open();
            }
        }
    }

    /// <summary>
    /// For a workspace whose packages build separately: writes each package's CMakeUserPresets.json,
    /// remembers the packages in install order (dependencies first), and has VS load those with a
    /// CMakeLists.txt as its CMake projects. Conan logs each package's presets in that order.
    /// </summary>
    private static void PublishPackagePresets(
        ConanProject project,
        IReadOnlyList<string> packages,
        IReadOnlyList<ProfileInstallResult> results,
        bool allSucceeded,
        Action<string> onOutput)
    {
        var directory = project.RootDirectory;
        var presets = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        void Add(string folder, string file)
        {
            if (!presets.TryGetValue(folder, out var files))
            {
                presets[folder] = files = new List<string>();
                order.Add(folder);
            }

            if (!files.Contains(file, StringComparer.OrdinalIgnoreCase))
            {
                files.Add(file);
            }
        }

        if (!allSucceeded)
        {
            // Keep the presets of failed profiles from their last good install rather than dropping them.
            foreach (var folder in PresetFolders(project))
            {
                foreach (var file in UserPresetsFile.ReadIncludes(folder).Where(File.Exists))
                {
                    Add(folder, file);
                }
            }
        }

        foreach (var file in results.Where(r => r.Succeeded).SelectMany(r => r.PresetsFiles).Where(File.Exists))
        {
            var package = OwningPackage(file, packages);
            if (package is null)
            {
                onOutput($"Warning: {file} isn't in any of the workspace's package folders, so Visual Studio won't use it.");
                continue;
            }

            ConanPresetsFile.AnchorToolchainFiles(file, package);
            Add(package, file);
        }

        foreach (var folder in order)
        {
            UserPresetsFile.Write(folder, presets[folder]);
        }

        var state = VsConanState.Load(directory);
        state.PackagePresets = order.Select(folder => UserPresetsFile.RelativePath(directory, folder)).ToList();
        state.Save(directory);

        var cmakeProjects = order.Where(folder => File.Exists(Path.Combine(folder, "CMakeLists.txt"))).ToList();
        if (!CMakeSourceDirectories.Write(directory, cmakeProjects))
        {
            onOutput($"Warning: \"sourceDirectory\" in {CMakeGate.GetPath(directory)} wasn't set by VsConan, so VsConan leaves it. "
                + "Visual Studio loads the CMake projects it lists rather than the workspace's packages: "
                + string.Join(", ", cmakeProjects.Select(folder => UserPresetsFile.RelativePath(directory, folder))) + ".");
        }
    }

    /// <summary>The package folder <paramref name="file"/> is in (the innermost, if they nest), or null.</summary>
    internal static string? OwningPackage(string file, IReadOnlyList<string> packages)
    {
        var full = Path.GetFullPath(file);
        return packages
            .Select(folder => Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar))
            .Where(folder => full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(folder => folder.Length)
            .FirstOrDefault();
    }
}
