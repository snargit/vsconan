using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsConan.Core;

public enum PackageBuildOutcome
{
    /// <summary>Configured if it needed it, then built.</summary>
    Built,

    /// <summary>The configure or build step failed.</summary>
    Failed,

    /// <summary>An earlier package failed, and this one may need it, so it wasn't built.</summary>
    NotBuilt,

    /// <summary>The package's presets have no configure preset of that name, so it couldn't be built.</summary>
    NoConfiguration,
}

/// <summary>One package's part in a <see cref="WorkspaceBuild"/>.</summary>
public sealed class PackageBuildResult
{
    public PackageBuildResult(string folder, PackageBuildOutcome outcome, bool configured = false, int exitCode = 0, string? errorOutput = null)
    {
        Folder = folder;
        Outcome = outcome;
        Configured = configured;
        ExitCode = exitCode;
        ErrorOutput = errorOutput;
    }

    /// <summary>The package folder, as a full path.</summary>
    public string Folder { get; }

    public PackageBuildOutcome Outcome { get; }

    /// <summary>True if the package had no build files, so the build ran CMake's configure step first.</summary>
    public bool Configured { get; }

    public int ExitCode { get; }

    /// <summary>For a failed package, the end of the output, where CMake or the compiler reports the error.</summary>
    public string? ErrorOutput { get; }
}

public sealed class WorkspaceBuildResult
{
    public WorkspaceBuildResult(string configurePreset, IReadOnlyList<PackageBuildResult> packages)
    {
        ConfigurePreset = configurePreset;
        Packages = packages;
    }

    public string ConfigurePreset { get; }

    /// <summary>The packages in the order they build: dependencies first.</summary>
    public IReadOnlyList<PackageBuildResult> Packages { get; }

    public bool Succeeded => Packages.All(p => p.Outcome == PackageBuildOutcome.Built);
}

/// <summary>What configuring and building one package with one configure preset takes.</summary>
internal sealed class PackageConfiguration
{
    public PackageConfiguration(string folder, string configurePreset, string? buildPreset, string binaryDirectory, string? environmentScript)
    {
        Folder = folder;
        ConfigurePreset = configurePreset;
        BuildPreset = buildPreset;
        BinaryDirectory = binaryDirectory;
        EnvironmentScript = environmentScript;
    }

    public string Folder { get; }

    public string ConfigurePreset { get; }

    /// <summary>A build preset for <see cref="ConfigurePreset"/>, or null to build the binary directory.</summary>
    public string? BuildPreset { get; }

    public string BinaryDirectory { get; }

    /// <summary>Conan's conanbuild.bat, which sets up the compiler and build tools, if it generated one.</summary>
    public string? EnvironmentScript { get; }
}

/// <summary>
/// Builds a workspace whose packages are separate CMake projects, from the command line, in the order
/// VsConan installed them: dependencies first. Visual Studio builds only one of them (the one holding
/// the startup item), and as editables a package finds its workspace dependencies' libraries in their
/// build folders, so it can't even configure until they're built. Each package configures and builds
/// in Conan's build environment from the same presets and build folders as Visual Studio uses.
/// </summary>
public sealed class WorkspaceBuild
{
    private readonly string? _cmakeDirectory;
    private readonly IReadOnlyList<string> _toolDirectories;

    /// <param name="cmakeDirectory">The folder with cmake.exe (Visual Studio's own, so the build folders keep one CMake); null for the one on PATH.</param>
    /// <param name="toolDirectories">
    /// Folders to put first on PATH, such as Visual Studio's Ninja, and its installer's, whose vswhere.exe
    /// vcvarsall.bat runs to find Visual Studio.
    /// </param>
    public WorkspaceBuild(string? cmakeDirectory, params string?[]? toolDirectories)
    {
        _cmakeDirectory = cmakeDirectory;
        _toolDirectories = (toolDirectories ?? Array.Empty<string?>()).Where(d => !string.IsNullOrEmpty(d)).Select(d => d!).ToList();
    }

    /// <summary>The packages with a CMakeLists.txt, in the order they build: dependencies first.</summary>
    public static IReadOnlyList<string> Packages(ConanProject project) =>
        DependencySync.PresetFolders(project)
            .Where(folder => File.Exists(Path.Combine(folder, "CMakeLists.txt")))
            .ToList();

    /// <summary>
    /// The configure preset selected in Visual Studio's toolbar, from .vs/ProjectSettings.json, or null
    /// if Visual Studio hasn't recorded one. Visual Studio writes it as "&lt;configure preset&gt;" or
    /// "&lt;configure preset&gt; (&lt;configure preset&gt;-&lt;build preset&gt;)".
    /// </summary>
    public static string? ActiveConfigurePreset(string projectDirectory)
    {
        var path = Path.Combine(projectDirectory, ".vs", "ProjectSettings.json");
        try
        {
            var setting = (string?)JObject.Parse(File.ReadAllText(path))["CurrentProjectSetting"];
            if (string.IsNullOrWhiteSpace(setting))
            {
                return null;
            }

            var bracket = setting!.IndexOf(" (", StringComparison.Ordinal);
            return (bracket < 0 ? setting : setting.Substring(0, bracket)).Trim();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidCastException)
        {
            return null;
        }
    }

    /// <summary>
    /// The packages that have no build files for <paramref name="configurePreset"/>: Visual Studio hasn't
    /// configured them, or failed to because their workspace dependencies aren't built.
    /// </summary>
    public static IReadOnlyList<string> UnconfiguredPackages(ConanProject project, string configurePreset) =>
        Packages(project)
            .Where(folder => FindConfiguration(folder, configurePreset) is { } configuration && !IsConfigured(configuration.BinaryDirectory))
            .ToList();

    /// <summary>True if a configure step has generated the build system in <paramref name="binaryDirectory"/>.</summary>
    internal static bool IsConfigured(string binaryDirectory) =>
        File.Exists(Path.Combine(binaryDirectory, "build.ninja"))
        || File.Exists(Path.Combine(binaryDirectory, "Makefile"))
        || (Directory.Exists(binaryDirectory) && Directory.EnumerateFiles(binaryDirectory, "*.sln").Any());

    /// <summary>The package's configuration for <paramref name="configurePreset"/>, from the presets its CMakeUserPresets.json includes; null if it has none.</summary>
    internal static PackageConfiguration? FindConfiguration(string folder, string configurePreset)
    {
        foreach (var file in UserPresetsFile.ReadIncludes(folder))
        {
            JObject document;
            try
            {
                document = JObject.Parse(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                continue;
            }

            var preset = (document["configurePresets"] as JArray)?
                .FirstOrDefault(p => (string?)p["name"] == configurePreset);
            if (preset is null)
            {
                continue;
            }

            var binaryDir = (string?)preset["binaryDir"];
            if (string.IsNullOrEmpty(binaryDir))
            {
                continue;
            }

            binaryDir = binaryDir!.Replace("${sourceDir}", folder);
            var buildPreset = (document["buildPresets"] as JArray)?
                .Where(p => (string?)p["configurePreset"] == configurePreset)
                .Select(p => (string?)p["name"])
                .FirstOrDefault(name => !string.IsNullOrEmpty(name));
            var script = Path.Combine(Path.GetDirectoryName(file)!, "conanbuild.bat");
            return new PackageConfiguration(
                folder,
                configurePreset,
                buildPreset,
                Path.GetFullPath(Path.Combine(folder, binaryDir)),
                File.Exists(script) ? script : null);
        }

        return null;
    }

    /// <summary>
    /// Builds each package with <paramref name="configurePreset"/>, dependencies first, running CMake's
    /// configure step first for a package with no build files. Stops at the first failure: the
    /// packages after it may need it.
    /// </summary>
    public async Task<WorkspaceBuildResult> RunAsync(
        ConanProject project, string configurePreset, Action<string> onOutput, CancellationToken cancellationToken)
    {
        var results = new List<PackageBuildResult>();
        var failed = false;
        foreach (var folder in Packages(project))
        {
            var name = UserPresetsFile.RelativePath(project.RootDirectory, folder);
            if (failed)
            {
                results.Add(new PackageBuildResult(folder, PackageBuildOutcome.NotBuilt));
                continue;
            }

            var configuration = FindConfiguration(folder, configurePreset);
            if (configuration is null)
            {
                onOutput($"{name} has no '{configurePreset}' configure preset, so it can't be built.");
                results.Add(new PackageBuildResult(folder, PackageBuildOutcome.NoConfiguration));
                failed = true;
                continue;
            }

            var configure = !IsConfigured(configuration.BinaryDirectory);
            onOutput($"========== Building {name} ({configurePreset}{(configure ? ", configuring first" : string.Empty)}) ==========");
            var tail = new OutputTail();
            var result = await ProcessRunner.RunCommandLineAsync(
                "cmd.exe",
                CommandLine(configuration, configure),
                folder,
                line =>
                {
                    tail.Add(line);
                    onOutput(line);
                },
                cancellationToken).ConfigureAwait(false);

            if (result.ExitCode == 0)
            {
                results.Add(new PackageBuildResult(folder, PackageBuildOutcome.Built, configure));
                continue;
            }

            onOutput($"{name}: FAILED (exit code {result.ExitCode})");
            results.Add(new PackageBuildResult(folder, PackageBuildOutcome.Failed, configure, result.ExitCode, tail.ToString()));
            failed = true;
        }

        return new WorkspaceBuildResult(configurePreset, results);
    }

    /// <summary>The cmd.exe command line that sets up Conan's build environment, then configures (if asked) and builds.</summary>
    internal string CommandLine(PackageConfiguration configuration, bool configure)
    {
        var steps = new List<string>();
        var path = new[] { _cmakeDirectory }.Concat(_toolDirectories).Where(d => !string.IsNullOrEmpty(d)).ToList();
        if (path.Count > 0)
        {
            steps.Add($"set \"PATH={string.Join(";", path)};%PATH%\"");
        }

        if (configuration.EnvironmentScript is not null)
        {
            // Quiet: vcvarsall's banner isn't the build's output (its errors still show).
            steps.Add($"call \"{configuration.EnvironmentScript}\" >nul");
        }

        var cmake = string.IsNullOrEmpty(_cmakeDirectory) ? "cmake" : $"\"{Path.Combine(_cmakeDirectory, "cmake.exe")}\"";
        if (configure)
        {
            steps.Add($"{cmake} --preset \"{configuration.ConfigurePreset}\"");
        }

        steps.Add(configuration.BuildPreset is null
            ? $"{cmake} --build \"{configuration.BinaryDirectory}\""
            : $"{cmake} --build --preset \"{configuration.BuildPreset}\"");

        // /s: cmd strips just the outer quotes, leaving the quoted paths inside alone.
        return $"/d /s /c \"{string.Join(" && ", steps)}\"";
    }
}
