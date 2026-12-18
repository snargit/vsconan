using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace VsConan.Core;

/// <summary>
/// The outcome of the last VsConan command run by automation, in .vs/VsConan/command-result.json.
/// VS commands can't return values and the work runs asynchronously, so callers read this file:
/// "running" while the command runs, then "succeeded" or "failed".
/// </summary>
public sealed class CommandResult
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";

    /// <summary>The caller's <c>/id:</c> token, if it passed one.</summary>
    [JsonProperty("id", NullValueHandling = NullValueHandling.Ignore)]
    public string? Id { get; set; }

    [JsonProperty("command")]
    public string Command { get; set; } = string.Empty;

    [JsonProperty("state")]
    public string State { get; set; } = Running;

    [JsonProperty("startedAt")]
    public DateTimeOffset StartedAt { get; set; }

    [JsonProperty("completedAt", NullValueHandling = NullValueHandling.Ignore)]
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Why the command failed, worded so the caller can correct the call.</summary>
    [JsonProperty("error", NullValueHandling = NullValueHandling.Ignore)]
    public string? Error { get; set; }

    /// <summary>A <see cref="ProjectStatus"/>, <see cref="InstallReport"/> or <see cref="BuildReport"/>, depending on the command.</summary>
    [JsonProperty("result", NullValueHandling = NullValueHandling.Ignore)]
    public object? Result { get; set; }

    /// <summary>Results older than this are deleted when a new one is written.</summary>
    private static readonly TimeSpan KeepResultsFor = TimeSpan.FromDays(1);

    public static string GetPath(string projectDirectory) =>
        Path.Combine(projectDirectory, ".vs", "VsConan", "command-result.json");

    /// <summary>
    /// Where the result of the request with <c>/id:</c><paramref name="id"/> is kept, so callers running
    /// commands at the same time each find theirs; null for ids that aren't safe as file names
    /// (letters, digits, '-' and '_', up to 64 characters).
    /// </summary>
    public static string? GetPath(string projectDirectory, string? id) =>
        IsFileSafe(id) ? Path.Combine(projectDirectory, ".vs", "VsConan", "command-results", id + ".json") : null;

    private static bool IsFileSafe(string? id) =>
        !string.IsNullOrEmpty(id) && id!.Length <= 64 && id.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_');

    /// <summary>Writes command-result.json (the most recent command) and, for a request with an id, its own file.</summary>
    public void Save(string projectDirectory)
    {
        var json = JsonConvert.SerializeObject(this, Formatting.Indented);
        AtomicFile.WriteAllTextIfChanged(GetPath(projectDirectory), json);
        if (GetPath(projectDirectory, Id) is string own)
        {
            if (State == Running)
            {
                DeleteOldResults(Path.GetDirectoryName(own)!);
            }

            AtomicFile.WriteAllTextIfChanged(own, json);
        }
    }

    private static void DeleteOldResults(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > KeepResultsFor)
                {
                    File.Delete(file);
                }
            }
            catch (IOException)
            {
                // In use or already gone: it goes next time.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}

/// <summary>What a caller needs to decide what to do next with the open folder.</summary>
public sealed class ProjectStatus
{
    [JsonProperty("folder")]
    public string Folder { get; set; } = string.Empty;

    /// <summary>
    /// "conanfile" (installed with conan install), "workspace" (one CMake project, installed with conan
    /// workspace super-install) or "workspacePerPackage" (no root CMakeLists.txt: each package is its
    /// own CMake project with its own presets, installed with conan workspace install).
    /// </summary>
    [JsonProperty("kind")]
    public string Kind { get; set; } = "conanfile";

    /// <summary>The file that defines the install: the conanfile, or a workspace's conanws.py (else its conanws.yml).</summary>
    [JsonProperty("conanfile")]
    public string Conanfile { get; set; } = string.Empty;

    /// <summary>For a workspace, its packages' folders as Conan lists them; omitted if Conan can't (or isn't new enough to) say.</summary>
    [JsonProperty("workspacePackages", NullValueHandling = NullValueHandling.Ignore)]
    public List<string>? WorkspacePackages { get; set; }

    [JsonProperty("usesCmakeLayout")]
    public bool UsesCmakeLayout { get; set; }

    /// <summary>Host profiles selected for install; empty until profiles are chosen.</summary>
    [JsonProperty("hostProfiles")]
    public List<string> HostProfiles { get; set; } = new();

    [JsonProperty("buildProfile")]
    public string BuildProfile { get; set; } = string.Empty;

    /// <summary>True if the last install still matches the conanfile, conan.lock and profiles.</summary>
    [JsonProperty("upToDate")]
    public bool UpToDate { get; set; }

    /// <summary>True while a Conan install is running for this folder (CMake is paused until it finishes).</summary>
    [JsonProperty("installing")]
    public bool Installing { get; set; }

    /// <summary>True while Conan.BuildWorkspace is building the workspace's packages.</summary>
    [JsonProperty("building")]
    public bool Building { get; set; }

    /// <summary>True while VS's CMake integration is turned off for this folder (by VsConan or the user).</summary>
    [JsonProperty("cmakePaused")]
    public bool CMakePaused { get; set; }

    /// <summary>conan-* configure presets currently available to VS.</summary>
    [JsonProperty("configurePresets")]
    public List<string> ConfigurePresets { get; set; } = new();

    /// <summary>The output of 'conan profile list', when it was requested.</summary>
    [JsonProperty("availableProfiles", NullValueHandling = NullValueHandling.Ignore)]
    public List<string>? AvailableProfiles { get; set; }

    /// <summary>Per selected host profile, what CMakeLists.txt needs to use its direct dependencies (from its last successful install).</summary>
    [JsonProperty("cmakeUsage", NullValueHandling = NullValueHandling.Ignore)]
    public Dictionary<string, CMakeUsage>? CMakeUsage { get; set; }

    /// <summary>The disk use of the Conan cache, from the last measurement. Omitted if Conan cannot give the storage folder.</summary>
    [JsonProperty("cache", NullValueHandling = NullValueHandling.Ignore)]
    public CacheStatus? Cache { get; set; }

    /// <summary>What the caller should do next, in words meant for it; omitted when there's nothing to do.</summary>
    [JsonProperty("hints", NullValueHandling = NullValueHandling.Ignore)]
    public List<string>? Hints { get; set; }

    /// <param name="cli">Conan, run in the project folder; used to check whether the install is up to date.</param>
    /// <param name="cacheMeter">Measures the Conan cache, for <see cref="Cache"/>. If it is null, the status has no cache.</param>
    public static async Task<ProjectStatus> CreateAsync(
        ConanProject project, ConanCli cli, IReadOnlyList<string>? availableProfiles, CancellationToken cancellationToken,
        bool installing = false, bool building = false, ConanCacheMeter? cacheMeter = null)
    {
        var directory = project.RootDirectory;
        var settings = VsConanSettings.Load(directory);
        var upToDate = settings.HostProfiles.Count > 0
            && await DependencySync.IsUpToDateAsync(project, settings, cli, cancellationToken).ConfigureAwait(false);
        var status = new ProjectStatus
        {
            Folder = directory,
            Kind = project.Kind switch
            {
                ConanProjectKind.Workspace => "workspace",
                ConanProjectKind.WorkspacePackages => "workspacePerPackage",
                _ => "conanfile",
            },
            Conanfile = Path.GetFileName(project.ConanfilePath),
            UsesCmakeLayout = project.UsesCmakeLayout,
            HostProfiles = settings.HostProfiles.ToList(),
            BuildProfile = settings.BuildProfile,
            UpToDate = upToDate,
            Installing = installing,
            Building = building,
            CMakePaused = !new CMakeGate(directory).IsCMakeEnabled,
            ConfigurePresets = DependencySync.CurrentConfigurePresetNames(project).ToList(),
            AvailableProfiles = availableProfiles?.ToList(),
        };
        // A workspace needs a recent Conan; an older one can't list its packages either.
        Version? tooOld = null;
        if (project.IsWorkspace)
        {
            var version = await WorkspaceConanVersionAsync(cli, cancellationToken).ConfigureAwait(false);
            if (version is not null && !DependencySync.SupportsWorkspaces(version))
            {
                tooOld = version;
            }
            else if (version is not null)
            {
                status.WorkspacePackages = (await WorkspacePackagesAsync(cli, cancellationToken).ConfigureAwait(false))?.ToList();
            }
        }

        if (cacheMeter is not null)
        {
            status.Cache = await CacheStatus.CreateAsync(cli, cacheMeter, DateTimeOffset.Now, cancellationToken).ConfigureAwait(false);
        }

        var state = VsConanState.Load(directory);
        status.CMakeUsage = state.CMakeUsageOf(settings.HostProfiles);
        status.Hints = status.CreateHints(project, pausedByVsConan: state.CMakeGateClosed, conanTooOld: tooOld);
        return status;
    }

    /// <summary>Conan's version, a zero version if Conan's output isn't understood (too old, as for an install), or null if Conan can't run.</summary>
    private static async Task<Version?> WorkspaceConanVersionAsync(ConanCli cli, CancellationToken cancellationToken)
    {
        try
        {
            return await cli.VersionAsync(cancellationToken).ConfigureAwait(false) ?? new Version(0, 0);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static async Task<IReadOnlyList<string>?> WorkspacePackagesAsync(ConanCli cli, CancellationToken cancellationToken)
    {
        try
        {
            return await cli.WorkspacePackageFoldersAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <param name="conanTooOld">The version of Conan, if the project is a workspace and it's too old to install it.</param>
    private List<string>? CreateHints(ConanProject project, bool pausedByVsConan, Version? conanTooOld)
    {
        var hints = new List<string>();
        if (conanTooOld is not null)
        {
            // Installing would do nothing until Conan is upgraded, so this replaces the out-of-date hint.
            hints.Add(CallerHints.WorkspaceNeedsNewerConan(conanTooOld));
        }

        if (HostProfiles.Count == 0)
        {
            hints.Add(CallerHints.NoProfiles(CMakePaused));
        }
        else if (Installing)
        {
            hints.Add(CallerHints.Installing);
        }
        else if (!UpToDate && conanTooOld is null)
        {
            hints.Add(CallerHints.OutOfDate);
        }

        if (CallerHints.Layout(project) is { } layout)
        {
            hints.Add(layout);
        }

        if (CMakePaused && !pausedByVsConan)
        {
            hints.Add(CallerHints.CMakeTurnedOffByUser);
        }

        if (Cache?.Bytes is { } bytes && bytes.Cleanable >= CallerHints.LargeCacheBytes)
        {
            hints.Add(CallerHints.LargeCache(bytes.Cleanable));
        }

        // Visual Studio configures each package separately, and one fails until its workspace dependencies are built.
        if (project.BuildsPackagesSeparately && UpToDate && !Installing && !Building
            && WorkspaceBuild.ActiveConfigurePreset(project.RootDirectory) is { } active
            && ConfigurePresets.Contains(active))
        {
            var unbuilt = WorkspaceBuild.UnconfiguredPackages(project, active);
            if (unbuilt.Count > 0)
            {
                hints.Add(CallerHints.PackagesNotConfigured(
                    unbuilt.Select(folder => UserPresetsFile.RelativePath(project.RootDirectory, folder)).ToList(), active));
            }
        }

        return hints.Count > 0 ? hints : null;
    }
}

/// <summary>
/// The disk use of the Conan cache in Conan.ShowStatus. It has sizes only, and no paths. VsConan
/// measures the cache in the background, because a measurement can take a minute, so a status can
/// have the sizes of an earlier measurement, or no sizes yet.
/// </summary>
public sealed class CacheStatus
{
    /// <summary>The age of a measurement after which a status starts a new one.</summary>
    public static readonly TimeSpan MaximumAge = TimeSpan.FromHours(1);

    /// <summary>True while VsConan measures the cache. Conan.ShowStatus does not wait for the measurement.</summary>
    [JsonProperty("measuring")]
    public bool Measuring { get; set; }

    /// <summary>When the measurement of <see cref="Bytes"/> started. Omitted if there is no measurement yet.</summary>
    [JsonProperty("measuredAt", NullValueHandling = NullValueHandling.Ignore)]
    public DateTimeOffset? MeasuredAt { get; set; }

    [JsonProperty("bytes", NullValueHandling = NullValueHandling.Ignore)]
    public CacheBytes? Bytes { get; set; }

    /// <summary>
    /// The status of the cache that <paramref name="cli"/> uses. It starts a measurement if there is
    /// no current measurement, or if the last one is older than <see cref="MaximumAge"/>. Null if
    /// Conan cannot give the storage folder.
    /// </summary>
    public static async Task<CacheStatus?> CreateAsync(ConanCli cli, ConanCacheMeter meter, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string storage;
        try
        {
            storage = await cli.CacheStorageFolderAsync(null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }

        return From(meter, storage, now);
    }

    /// <summary>The status of the cache in <paramref name="storageFolder"/>. It starts a measurement if necessary.</summary>
    public static CacheStatus From(ConanCacheMeter meter, string storageFolder, DateTimeOffset now)
    {
        var measuring = meter.MeasureIfOld(storageFolder, MaximumAge, now);
        var latest = meter.Latest(storageFolder);
        return new CacheStatus
        {
            Measuring = measuring,
            MeasuredAt = latest?.MeasuredAt,
            Bytes = latest is null ? null : CacheBytes.From(latest),
        };
    }
}

/// <summary>The bytes in each type of folder of the Conan cache (see <see cref="ConanCacheCategory"/>).</summary>
public sealed class CacheBytes
{
    [JsonProperty("total")]
    public long Total { get; set; }

    [JsonProperty("packages")]
    public long Packages { get; set; }

    [JsonProperty("recipes")]
    public long Recipes { get; set; }

    [JsonProperty("source")]
    public long Source { get; set; }

    [JsonProperty("build")]
    public long Build { get; set; }

    [JsonProperty("download")]
    public long Download { get; set; }

    [JsonProperty("temporary")]
    public long Temporary { get; set; }

    [JsonProperty("other")]
    public long Other { get; set; }

    /// <summary>The bytes in the source, build and temporary folders, which Clean Cache can remove without a new download.</summary>
    [JsonIgnore]
    public long Cleanable => Source + Build + Temporary;

    public static CacheBytes From(ConanCacheSizes sizes) => new()
    {
        Total = sizes.Total,
        Packages = sizes[ConanCacheCategory.Packages],
        Recipes = sizes[ConanCacheCategory.Recipes],
        Source = sizes[ConanCacheCategory.Source],
        Build = sizes[ConanCacheCategory.Build],
        Download = sizes[ConanCacheCategory.Download],
        Temporary = sizes[ConanCacheCategory.Temporary],
        Other = sizes[ConanCacheCategory.Other],
    };
}

/// <summary>The outcome of Conan.BuildWorkspace: the install it ran first, then each package's build.</summary>
public sealed class BuildReport
{
    [JsonProperty("configurePreset")]
    public string ConfigurePreset { get; set; } = string.Empty;

    /// <summary>The install that ran first, which usually finds the dependencies up to date.</summary>
    [JsonProperty("install")]
    public InstallReport Install { get; set; } = new();

    /// <summary>The packages in the order they build: dependencies first.</summary>
    [JsonProperty("packages")]
    public List<PackageOutcome> Packages { get; set; } = new();

    /// <summary>What the caller should do next, in words meant for it; omitted when there's nothing to do.</summary>
    [JsonProperty("hints", NullValueHandling = NullValueHandling.Ignore)]
    public List<string>? Hints { get; set; }

    public static BuildReport Create(ConanProject project, InstallReport install, WorkspaceBuildResult result)
    {
        var report = new BuildReport
        {
            ConfigurePreset = result.ConfigurePreset,
            Install = install,
            Packages = result.Packages
                .Select(p => new PackageOutcome
                {
                    Folder = UserPresetsFile.RelativePath(project.RootDirectory, p.Folder),
                    Outcome = p.Outcome switch
                    {
                        PackageBuildOutcome.Built => "built",
                        PackageBuildOutcome.Failed => "failed",
                        PackageBuildOutcome.NotBuilt => "notBuilt",
                        PackageBuildOutcome.CompilerMismatch => "compilerMismatch",
                        _ => "noConfiguration",
                    },
                    Configured = p.Configured,
                    ExitCode = p.Outcome == PackageBuildOutcome.Failed ? p.ExitCode : null,
                    ErrorOutput = p.ErrorOutput,
                    ConfiguredCompiler = p.ConfiguredCompiler,
                    BuildCompiler = p.BuildCompiler,
                })
                .ToList(),
        };

        var hints = new List<string>();
        if (report.Packages.FirstOrDefault(p => p.Outcome == "failed") is { } failed)
        {
            hints.Add(CallerHints.PackageBuildFailed(failed.Folder));
        }

        if (result.Packages.FirstOrDefault(p => p.Outcome == PackageBuildOutcome.CompilerMismatch) is { } mismatch)
        {
            hints.Add(CallerHints.CompilerMismatch(
                UserPresetsFile.RelativePath(project.RootDirectory, mismatch.Folder),
                mismatch.BinaryDirectory!,
                mismatch.ConfiguredCompiler!,
                mismatch.BuildCompiler!));
        }

        if (report.Packages.FirstOrDefault(p => p.Outcome == "noConfiguration") is { } missing)
        {
            hints.Add(CallerHints.PackageHasNoConfiguration(missing.Folder, result.ConfigurePreset));
        }

        report.Hints = hints.Count > 0 ? hints : null;
        return report;
    }

    public sealed class PackageOutcome
    {
        /// <summary>The package folder, relative to the workspace folder.</summary>
        [JsonProperty("folder")]
        public string Folder { get; set; } = string.Empty;

        /// <summary>
        /// built, failed, notBuilt (an earlier package failed), noConfiguration (no such configure preset) or
        /// compilerMismatch (Visual Studio configured it with a different compiler from Conan's).
        /// </summary>
        [JsonProperty("outcome")]
        public string Outcome { get; set; } = string.Empty;

        /// <summary>True if the package had no build files, so CMake's configure step ran first.</summary>
        [JsonProperty("configured")]
        public bool Configured { get; set; }

        [JsonProperty("exitCode", NullValueHandling = NullValueHandling.Ignore)]
        public int? ExitCode { get; set; }

        /// <summary>For a failed package, the end of the output, where CMake or the compiler reports the error.</summary>
        [JsonProperty("errorOutput", NullValueHandling = NullValueHandling.Ignore)]
        public string? ErrorOutput { get; set; }

        /// <summary>For compilerMismatch, the compiler in the package's CMake cache.</summary>
        [JsonProperty("configuredCompiler", NullValueHandling = NullValueHandling.Ignore)]
        public string? ConfiguredCompiler { get; set; }

        /// <summary>For compilerMismatch, the compiler Conan's build environment provides.</summary>
        [JsonProperty("buildCompiler", NullValueHandling = NullValueHandling.Ignore)]
        public string? BuildCompiler { get; set; }
    }
}

/// <summary>The outcome of an install run by automation.</summary>
public sealed class InstallReport
{
    /// <summary>upToDate, installed, partiallyFailed, userPresetsNotOwned or conanTooOld.</summary>
    [JsonProperty("outcome")]
    public string Outcome { get; set; } = string.Empty;

    [JsonProperty("profiles")]
    public List<ProfileOutcome> Profiles { get; set; } = new();

    /// <summary>conan-* configure presets now available to VS.</summary>
    [JsonProperty("configurePresets")]
    public List<string> ConfigurePresets { get; set; } = new();

    /// <summary>Per selected host profile, what CMakeLists.txt needs to use its direct dependencies (from its last successful install).</summary>
    [JsonProperty("cmakeUsage", NullValueHandling = NullValueHandling.Ignore)]
    public Dictionary<string, CMakeUsage>? CMakeUsage { get; set; }

    /// <summary>What the caller should do next, in words meant for it; omitted when there's nothing to do.</summary>
    [JsonProperty("hints", NullValueHandling = NullValueHandling.Ignore)]
    public List<string>? Hints { get; set; }

    public static InstallReport Create(ConanProject project, SyncResult result) => new()
    {
        Outcome = result.Outcome switch
        {
            SyncOutcome.UpToDate => "upToDate",
            SyncOutcome.Installed => "installed",
            SyncOutcome.PartiallyFailed => "partiallyFailed",
            SyncOutcome.ConanTooOld => "conanTooOld",
            _ => "userPresetsNotOwned",
        },
        Profiles = result.Profiles
            .Select(p => new ProfileOutcome
            {
                Profile = p.Profile,
                Succeeded = p.Succeeded,
                ExitCode = p.ExitCode,
                ErrorOutput = p.Succeeded ? null : p.ErrorOutput,
                Authentication = p.Succeeded || p.AuthFailure is null ? null : AuthenticationOutcome.Create(p.AuthFailure),
            })
            .ToList(),
        ConfigurePresets = DependencySync.CurrentConfigurePresetNames(project).ToList(),
        CMakeUsage = VsConanState.Load(project.RootDirectory)
            .CMakeUsageOf(VsConanSettings.Load(project.RootDirectory).HostProfiles),
        Hints = CreateHints(project, result),
    };

    private static List<string>? CreateHints(ConanProject project, SyncResult result)
    {
        var hints = new List<string>();
        if (result.Outcome == SyncOutcome.UserPresetsNotOwned)
        {
            hints.Add(CallerHints.UserPresetsNotOwned);
        }

        if (result.Outcome == SyncOutcome.ConanTooOld)
        {
            hints.Add(CallerHints.ConanTooOld);
        }

        var failed = result.Profiles.Where(p => !p.Succeeded).Select(p => p.Profile).ToList();
        if (failed.Count > 0)
        {
            hints.Add(CallerHints.ProfilesFailed(failed));
        }

        // One hint for each remote and problem, however many profiles it stopped.
        foreach (var failure in result.Profiles
            .Where(p => !p.Succeeded && p.AuthFailure is not null)
            .Select(p => p.AuthFailure!)
            .GroupBy(f => (f.Remote, f.Problem))
            .Select(g => g.First()))
        {
            hints.Add(CallerHints.AuthFailed(failure, canOpenDialog: !Unattended.IsSet()));
        }

        var withoutPresets = result.Profiles
            .Where(p => p.Succeeded && !p.PresetsFiles.Any(File.Exists))
            .Select(p => p.Profile)
            .ToList();
        // A workspace without a root conanfile has its own hint, which says why there are no presets.
        if (withoutPresets.Count > 0 && project.HasRootConanfile)
        {
            hints.Add(project.BuildsPackagesSeparately
                ? CallerHints.NoPackagePresets(withoutPresets)
                : CallerHints.NoPresets(withoutPresets));
        }

        // Only worth saying when Conan ran: an up-to-date install got its presets some other way.
        if (result.Profiles.Count > 0 && CallerHints.Layout(project) is { } layout)
        {
            hints.Add(layout);
        }

        return hints.Count > 0 ? hints : null;
    }

    public sealed class ProfileOutcome
    {
        [JsonProperty("profile")]
        public string Profile { get; set; } = string.Empty;

        [JsonProperty("succeeded")]
        public bool Succeeded { get; set; }

        [JsonProperty("exitCode")]
        public int ExitCode { get; set; }

        /// <summary>For a failed profile, the end of Conan's output, where it reports the error.</summary>
        [JsonProperty("errorOutput", NullValueHandling = NullValueHandling.Ignore)]
        public string? ErrorOutput { get; set; }

        /// <summary>For a profile that failed because a remote needs a log-in or rejected the credentials, the remote and the problem.</summary>
        [JsonProperty("authentication", NullValueHandling = NullValueHandling.Ignore)]
        public AuthenticationOutcome? Authentication { get; set; }
    }

    /// <summary>A remote that stopped an install. It never has a password: VsConan does not know one.</summary>
    public sealed class AuthenticationOutcome
    {
        [JsonProperty("remote")]
        public string Remote { get; set; } = string.Empty;

        /// <summary>logInNeeded, wrongCredentials or permissionDenied.</summary>
        [JsonProperty("problem")]
        public string Problem { get; set; } = string.Empty;

        /// <summary>For permissionDenied, the user that the remote rejected, if Conan reported it.</summary>
        [JsonProperty("user", NullValueHandling = NullValueHandling.Ignore)]
        public string? User { get; set; }

        public static AuthenticationOutcome Create(ConanAuthFailure failure) => new()
        {
            Remote = failure.Remote,
            Problem = failure.Problem switch
            {
                ConanAuthProblem.WrongCredentials => "wrongCredentials",
                ConanAuthProblem.PermissionDenied => "permissionDenied",
                _ => "logInNeeded",
            },
            User = failure.User,
        };
    }
}

/// <summary>
/// The outcome of Conan.LogIn. It never has a password or a token: the user types the password into
/// the log-in dialog, and VsConan gives it only to the <c>conan remote login</c> process.
/// </summary>
public sealed class LogInReport
{
    public const string LoggedInOutcome = "loggedIn";
    public const string CancelledOutcome = "cancelled";

    [JsonProperty("remote")]
    public string Remote { get; set; } = string.Empty;

    /// <summary>loggedIn, or cancelled when the user closed the dialog without a log-in.</summary>
    [JsonProperty("outcome")]
    public string Outcome { get; set; } = string.Empty;

    /// <summary>For loggedIn, the user that Conan has for the remote.</summary>
    [JsonProperty("user", NullValueHandling = NullValueHandling.Ignore)]
    public string? User { get; set; }

    [JsonProperty("hints", NullValueHandling = NullValueHandling.Ignore)]
    public List<string>? Hints { get; set; }

    public static LogInReport LoggedIn(string remote, string? user) => new()
    {
        Remote = remote,
        Outcome = LoggedInOutcome,
        User = user,
        Hints = new List<string> { CallerHints.LoggedIn(remote) },
    };

    public static LogInReport Cancelled(string remote) => new()
    {
        Remote = remote,
        Outcome = CancelledOutcome,
        Hints = new List<string> { CallerHints.LogInCancelled(remote) },
    };
}

/// <summary>
/// The hints in automation results: what to do next, worded for whoever made the call (often an
/// agent), and naming VsConan's own commands, which hold whatever drives them.
/// </summary>
public static class CallerHints
{
    /// <summary>The bytes in the source, build and temporary folders of the cache, from which <see cref="LargeCache"/> is a hint.</summary>
    public const long LargeCacheBytes = 2L * 1024 * 1024 * 1024;

    public static string LargeCache(long cleanableBytes) =>
        $"The Conan cache has {ConanCacheSizes.Format(cleanableBytes, CultureInfo.InvariantCulture)} in source, build and temporary folders. "
        + "If the user wants to free disk space, tell them that Clean Cache and Remove Unused Packages in Conan Explorer can remove files. "
        + "Do not clean the cache or remove packages yourself.";

    public static string NoProfiles(bool cmakePaused) =>
        "No host profiles are selected, so no dependencies are installed"
        + (cmakePaused ? " and Visual Studio's CMake stays paused" : string.Empty)
        + ". Choose from availableProfiles, run Conan.SelectProfiles <host profiles> [/build:<profile>], then Conan.InstallDependencies.";

    public const string Installing =
        "An install is running, and Visual Studio's CMake is paused until it finishes. Conan.InstallDependencies waits for it.";

    public const string OutOfDate =
        "The installed dependencies don't match the conanfile, conan.lock, conandata.yml or the selected profiles, "
        + "or haven't been installed yet. Run Conan.InstallDependencies.";

    /// <summary>What's missing from how the project lays out its build, or null if nothing is.</summary>
    public static string? Layout(ConanProject project) =>
        !project.HasRootConanfile ? NoRootConanfile
        : project.UsesCmakeLayout ? null
        : project.IsWorkspace ? WorkspaceNoCmakeLayout
        : NoCmakeLayout;

    public const string NoRootConanfile =
        "The workspace's conanws.py doesn't appear to define root_conanfile() (or there is only a conanws.yml), "
        + "so its super-install generates no toolchain or presets and Visual Studio has no configuration. "
        + "In conanws.py, have a Workspace subclass return from root_conanfile() a ConanFile with settings, "
        + "the CMakeToolchain and CMakeDeps generators and cmake_layout(self) in layout(), as 'conan new workspace' generates.";

    public const string WorkspaceNoCmakeLayout =
        "The workspace's conanws.py doesn't appear to use cmake_layout. Call cmake_layout(self) in layout() of the "
        + "ConanFile its root_conanfile() returns: VsConan names each profile's build folder and presets through it, "
        + "and without it the presets of different profiles have the same names.";

    public static string WorkspaceNeedsNewerConan(Version found) =>
        $"This folder is a Conan workspace, which needs Conan {DependencySync.MinimumWorkspaceConanVersion} or later, "
        + (found.Major == 0 ? "and the Conan on PATH didn't report a version it understands" : $"and the Conan on PATH is {found}")
        + ", so Conan.InstallDependencies installs nothing. Ask the user to upgrade Conan (e.g. pip install -U conan).";

    public static string ConanTooOld =>
        $"Nothing was installed: this folder is a Conan workspace, which needs Conan {DependencySync.MinimumWorkspaceConanVersion} "
        + "or later, and an older Conan is on PATH. Ask the user to upgrade Conan (e.g. pip install -U conan), then run Conan.InstallDependencies again.";

    public const string NoCmakeLayout =
        "The conanfile doesn't appear to use cmake_layout. Add it (cmake_layout(self) in layout() of a conanfile.py, "
        + "or cmake_layout under [layout] in a conanfile.txt): VsConan names each profile's build folder and presets "
        + "through it, and without it the presets of different profiles have the same names.";

    public const string CMakeTurnedOffByUser =
        "Visual Studio's CMake is turned off for this folder (\"enableCMake\": false in .vs/CMakeWorkspaceSettings.json), "
        + "and not by VsConan, so VsConan leaves it off and Visual Studio won't configure from the presets. "
        + "It may have been turned off on purpose: ask the user before turning it back on.";

    public const string UserPresetsNotOwned =
        "Nothing was installed: the folder's CMakeUserPresets.json wasn't written by Conan or VsConan, so VsConan won't overwrite it. "
        + "It may be someone's own file: ask the user before deleting or renaming it. "
        + "After that, Conan.InstallDependencies installs and VsConan writes its own.";

    public static string ProfilesFailed(IReadOnlyList<string> profiles) =>
        $"Conan failed for {Name(profiles)}: errorOutput has the end of its output, and the Conan pane of the Output window has the full log. "
        + "Profiles that succeeded have current presets, and a failed one keeps those of its last successful install. "
        + "Fix the cause, then run Conan.InstallDependencies again.";

    /// <summary>
    /// What to do when a remote stopped an install. Only the user can log in: an agent must not ask
    /// for a password, and must not put one on a command line, where other processes and logs can see it.
    /// </summary>
    /// <param name="canOpenDialog">
    /// False when Visual Studio runs unattended: then nobody can type the password into it, and
    /// Conan.LogIn fails.
    /// </param>
    public static string AuthFailed(ConanAuthFailure failure, bool canOpenDialog = true)
    {
        var remote = failure.Remote;
        var logInHint = canOpenDialog
            ? $"Run Conan.LogIn {remote} to open the log-in dialog in Visual Studio, and tell the user to type the password there. "
              + "Or the user can select Log In on the info bar, or right-click the remote in Conan Explorer (View > Other Windows > Conan Explorer) and select Log In. "
            : $"Visual Studio runs unattended ({Unattended.VariableName} is set), so it cannot show the log-in dialog. ";
        return failure.Problem switch
        {
            ConanAuthProblem.WrongCredentials =>
                $"Remote '{remote}' rejected the credentials that Conan got without a prompt "
                + "(from a CONAN_LOGIN_USERNAME or CONAN_PASSWORD environment variable, credentials.json in the Conan home, or an authentication plug-in). "
                + NoPassword
                + "Ask the user to correct those credentials, or to remove them and log in again. "
                + logInHint
                + "Then run Conan.InstallDependencies again.",
            ConanAuthProblem.PermissionDenied =>
                $"Remote '{remote}' denied permission to {(failure.User is { Length: > 0 } user ? $"user '{user}'" : "the user")}. "
                + NoPassword
                + "Ask the user to get permission, or to log in as another user. "
                + logInHint
                + "Then run Conan.InstallDependencies again.",
            _ =>
                $"Remote '{remote}' needs a log-in, and VsConan runs Conan non-interactively, so Conan could not ask for one. "
                + NoPassword
                + "Ask the user to log in. "
                + logInHint
                + $"In a terminal, 'conan remote login {remote}' also works. "
                + "Then run Conan.InstallDependencies again.",
        };
    }

    private const string NoPassword =
        "Do not ask the user for a password or token, and do not run 'conan remote login' yourself. "
        + "The user must type the password only into the Visual Studio log-in dialog or into Conan's own prompt. ";

    public static string LoggedIn(string remote) =>
        $"Conan is logged in to remote '{remote}'. Run Conan.InstallDependencies again to install the dependencies that the remote stopped.";

    public static string LogInCancelled(string remote) =>
        $"The user closed the log-in dialog for remote '{remote}' without a log-in. "
        + NoPassword
        + $"Ask the user if they want to log in, and run Conan.LogIn {remote} again only if they agree.";

    public static string LogInUnattended(string remote) =>
        $"Visual Studio runs unattended ({Unattended.VariableName} is set), so nobody can type a password into it. "
        + NoPassword
        + $"Ask the user to log in to remote '{remote}' in a terminal, with 'conan remote login {remote}' in the project folder.";

    public static string NoSuchRemote(string remote, IReadOnlyList<string> remotes) =>
        $"Conan has no remote '{remote}'. "
        + (remotes.Count == 0 ? "The Conan home has no remotes." : $"Remotes: {string.Join(", ", remotes)}.");

    public static string NoPresets(IReadOnlyList<string> profiles) =>
        $"Conan wrote no CMakePresets.json for {Name(profiles)}, so Visual Studio has no configuration for it. "
        + "The conanfile needs the CMakeToolchain generator, and CMakeDeps for find_package: "
        + "under [generators] in a conanfile.txt, or in generators of a conanfile.py.";

    public static string NoPackagePresets(IReadOnlyList<string> profiles) =>
        $"Conan wrote no CMakePresets.json in any of the workspace's packages for {Name(profiles)}, so Visual Studio has no configuration for it. "
        + "Each package's conanfile needs the CMakeToolchain generator, CMakeDeps for find_package, and cmake_layout(self) in layout().";

    public static string PackagesNotConfigured(IReadOnlyList<string> packages, string configurePreset) =>
        $"{Packages(packages)} no build files for '{configurePreset}', the configuration selected in Visual Studio. "
        + "Visual Studio configures each package separately, and a package fails to configure (\"Library ... not found in package\") "
        + "until its workspace dependencies are built. Run Conan.BuildWorkspace to build the packages in dependency order.";

    public static string PackageBuildFailed(string package) =>
        $"{package} failed to build: errorOutput has the end of its output, and the Conan pane of the Output window has the full log. "
        + "The packages after it weren't built, since they may need it. Fix the cause, then run Conan.BuildWorkspace again.";

    public static string CompilerMismatch(string package, string binaryDirectory, string configured, string build)
    {
        var settings = WorkspaceBuild.ProfileSettingsFor(build);
        return $"{package} wasn't built: Visual Studio configured it with {configured} (configuredCompiler), but Conan's build environment uses {build} (buildCompiler), "
            + "and building would make CMake discard the package's cache and reconfigure without Conan's toolchain. "
            + "Several compiler versions are installed, and Visual Studio resolved the presets' toolset to a different one from Conan's. "
            + (settings is null
                ? "The fix is to make the Conan profile name the exact compiler version. "
                : $"The fix is {settings} in the Conan profile, so that Conan names that exact version in the presets. ")
            + "Ask the user before changing their Conan profile; changing it rebuilds the dependencies built from source. "
            + $"Then run Conan.InstallDependencies, delete CMakeCache.txt in {binaryDirectory} so that Visual Studio configures it again, "
            + "and run Conan.BuildWorkspace again.";
    }

    public static string PackageHasNoConfiguration(string package, string configurePreset) =>
        $"{package} has no '{configurePreset}' configure preset, so it and the packages after it weren't built. "
        + "Check configurePresets in Conan.ShowStatus, and run Conan.InstallDependencies if the package's presets are missing.";

    public static string BuildWorkspaceNeedsPackages(string kind) =>
        $"Conan.BuildWorkspace builds a workspace whose packages are separate CMake projects (kind workspacePerPackage); this folder's kind is {kind}, "
        + "one CMake project. Build it with Visual Studio's Build > Build All, or with cmake --build --preset <configure preset> in the folder.";

    public static string ChooseConfigurePreset(IReadOnlyList<string> presets, string? requested = null) =>
        presets.Count == 0
            ? "There are no configure presets to build: run Conan.InstallDependencies first."
            : requested is null
                ? $"Pass the configure preset to build, as /preset:<name>, one of: {string.Join(", ", presets)}."
                : $"The packages have no configure preset '{requested}'. Pass one of: {string.Join(", ", presets)}.";

    private static string Packages(IReadOnlyList<string> packages) =>
        packages.Count == 1 ? $"Package '{packages[0]}' has" : $"Packages {string.Join(", ", packages.Select(p => $"'{p}'"))} have";

    private static string Name(IReadOnlyList<string> profiles) =>
        (profiles.Count == 1 ? "profile " : "profiles ") + string.Join(", ", profiles.Select(p => $"'{p}'"));
}
