using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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

    /// <summary>
    /// Visual Studio configured the package with a different compiler from the one Conan's build
    /// environment provides, so it wasn't built: CMake would discard the package's cache.
    /// </summary>
    CompilerMismatch,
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

    public static PackageBuildResult CompilerMismatch(string folder, string binaryDirectory, string configuredCompiler, string buildCompiler) =>
        new(folder, PackageBuildOutcome.CompilerMismatch)
        {
            BinaryDirectory = binaryDirectory,
            ConfiguredCompiler = configuredCompiler,
            BuildCompiler = buildCompiler,
        };

    /// <summary>The package folder, as a full path.</summary>
    public string Folder { get; }

    public PackageBuildOutcome Outcome { get; }

    /// <summary>True if the package had no build files, so the build ran CMake's configure step first.</summary>
    public bool Configured { get; }

    public int ExitCode { get; }

    /// <summary>For a failed package, the end of the output, where CMake or the compiler reports the error.</summary>
    public string? ErrorOutput { get; }

    /// <summary>For a compiler mismatch, the package's build folder, which holds its CMake cache.</summary>
    public string? BinaryDirectory { get; private set; }

    /// <summary>For a compiler mismatch, the compiler in the package's CMake cache.</summary>
    public string? ConfiguredCompiler { get; private set; }

    /// <summary>For a compiler mismatch, the compiler Conan's build environment provides.</summary>
    public string? BuildCompiler { get; private set; }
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
        FindCompilerAsync = WhereAsync;
    }

    /// <summary>
    /// The full path that a compiler file name (such as cl.exe) resolves to in a package's build
    /// environment, as CMake finds it on PATH; null if it isn't found. Tests replace it.
    /// </summary>
    internal Func<PackageConfiguration, string, CancellationToken, Task<string?>> FindCompilerAsync { get; set; }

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
        var compilers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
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

            if (await FindCompilerMismatchAsync(configuration, compilers, cancellationToken).ConfigureAwait(false) is { } mismatch)
            {
                onOutput(CompilerMismatchMessage(name, configurePreset, mismatch.Configured, mismatch.Build));
                results.Add(PackageBuildResult.CompilerMismatch(folder, configuration.BinaryDirectory, mismatch.Configured, mismatch.Build));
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

    /// <summary>
    /// The compiler the package was configured with and the one Conan's build environment would replace
    /// it with, or null if it isn't configured or they match. When several MSVC versions are installed, Visual
    /// Studio resolves the presets' toolset (such as v143) to one of them, and Conan's environment
    /// (vcvars_ver=14.4) may pick another. The build would then find the other one as "cl", and CMake
    /// would delete the cache and reconfigure without Conan's toolchain, failing at the first find_package.
    /// </summary>
    /// <param name="compilers">What each compiler resolves to in each build environment, so each is looked up once.</param>
    private async Task<(string Configured, string Build)?> FindCompilerMismatchAsync(
        PackageConfiguration configuration, Dictionary<string, string?> compilers, CancellationToken cancellationToken)
    {
        foreach (var configured in ConfiguredCompilers(configuration.BinaryDirectory))
        {
            var name = Path.GetFileName(configured);
            var key = EnvironmentKey(configuration) + "|" + name;
            if (!compilers.TryGetValue(key, out var build))
            {
                build = await FindCompilerAsync(configuration, name, cancellationToken).ConfigureAwait(false);
                compilers[key] = build;
            }

            if (build is not null && !SamePath(configured, build))
            {
                return (configured, build);
            }
        }

        return null;
    }

    /// <summary>
    /// The full paths of the C and C++ compilers the package in <paramref name="binaryDirectory"/> was
    /// configured with; none if it has no CMake cache, or it's for a Visual Studio generator, which takes
    /// its compiler from the toolset rather than PATH. Each is the compiler CMake detected (in
    /// CMakeFiles/&lt;version&gt;/CMake&lt;language&gt;Compiler.cmake), which is what CMake compares the
    /// compiler found on PATH with, or else the cache's entry if that's a full path. The cache's entry is
    /// often just "cl", from the presets.
    /// </summary>
    internal static IReadOnlyList<string> ConfiguredCompilers(string binaryDirectory)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(Path.Combine(binaryDirectory, "CMakeCache.txt"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }

        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var match = CacheEntry.Match(line);
            if (match.Success && !entries.ContainsKey(match.Groups["name"].Value))
            {
                entries[match.Groups["name"].Value] = match.Groups["value"].Value.Trim();
            }
        }

        if (entries.TryGetValue("CMAKE_GENERATOR", out var generator) && generator.StartsWith("Visual Studio", StringComparison.Ordinal))
        {
            return Array.Empty<string>();
        }

        var detected = DetectedCompilersDirectory(binaryDirectory, entries);
        return new[] { "C", "CXX" }
            .Select(language =>
                (detected is null ? null : DetectedCompiler(Path.Combine(detected, $"CMake{language}Compiler.cmake"), language))
                ?? (entries.TryGetValue($"CMAKE_{language}_COMPILER", out var value) ? value : string.Empty))
            .Where(IsRooted)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The CMakeFiles/&lt;version&gt; folder for the version of CMake that wrote the cache (such as
    /// 3.31.6-msvc6 for 3.31.6), or null if there's none; the newest if there are several.
    /// </summary>
    private static string? DetectedCompilersDirectory(string binaryDirectory, Dictionary<string, string> entries)
    {
        if (!entries.TryGetValue("CMAKE_CACHE_MAJOR_VERSION", out var major)
            || !entries.TryGetValue("CMAKE_CACHE_MINOR_VERSION", out var minor)
            || !entries.TryGetValue("CMAKE_CACHE_PATCH_VERSION", out var patch))
        {
            return null;
        }

        var version = $"{major}.{minor}.{patch}";
        try
        {
            return new DirectoryInfo(Path.Combine(binaryDirectory, "CMakeFiles"))
                .EnumerateDirectories(version + "*")
                .Where(d => d.Name == version || d.Name.StartsWith(version + "-", StringComparison.Ordinal))
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .FirstOrDefault()?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The compiler set in a CMake&lt;language&gt;Compiler.cmake file, or null.</summary>
    private static string? DetectedCompiler(string file, string language)
    {
        try
        {
            var prefix = $"set(CMAKE_{language}_COMPILER \"";
            var line = File.ReadLines(file).FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal));
            return line?.Substring(prefix.Length).TrimEnd().TrimEnd(')').TrimEnd('"');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The Conan profile settings that make Visual Studio and Conan both use the MSVC whose compiler is
    /// <paramref name="compilerPath"/> (Conan then names the exact version in the presets' toolset), or
    /// null if it isn't an MSVC compiler. For example, MSVC 14.44 is compiler.version=194 with compiler.update=4.
    /// </summary>
    internal static string? ProfileSettingsFor(string compilerPath)
    {
        var match = MsvcVersion.Match(compilerPath);
        return match.Success
            ? $"compiler.version=19{match.Groups[1].Value} and compiler.update={match.Groups[2].Value}"
            : null;
    }

    /// <summary>What the Conan pane says about a compiler mismatch.</summary>
    internal static string CompilerMismatchMessage(string package, string configurePreset, string configured, string build)
    {
        var settings = ProfileSettingsFor(build);
        return $"{package} was configured with {configured}, but Conan's build environment for {configurePreset} uses {build}, "
            + "so VsConan didn't build it: CMake would discard the package's cache and reconfigure without Conan's toolchain. "
            + "This happens when several compiler versions are installed and Visual Studio picks a different one from Conan. "
            + (settings is null
                ? "Make the Conan profile name the exact compiler version, "
                : $"Set {settings} in the Conan profile so that both use the same one, ")
            + "install the dependencies again, delete the package's CMake cache (Project > Delete Cache and Reconfigure), then build the workspace again.";
    }

    private static readonly Regex CacheEntry = new(@"^(?<name>[A-Za-z_][A-Za-z0-9_]*)(:[A-Z]+)?=(?<value>.*)$", RegexOptions.Compiled);

    private static readonly Regex MsvcVersion = new(@"[\\/]MSVC[\\/]14\.(\d)(\d)\.\d+[\\/]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static bool IsRooted(string path)
    {
        try
        {
            return path.Length > 0 && Path.IsPathRooted(path);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Identifies a package's build environment. Conan writes its compiler part, conanvcvars.bat, the same
    /// way for every package installed with one profile, so those packages share one lookup.
    /// </summary>
    private static string EnvironmentKey(PackageConfiguration configuration)
    {
        if (configuration.EnvironmentScript is null)
        {
            return string.Empty;
        }

        var vcvars = Path.Combine(Path.GetDirectoryName(configuration.EnvironmentScript)!, "conanvcvars.bat");
        try
        {
            return File.Exists(vcvars) ? File.ReadAllText(vcvars) : configuration.EnvironmentScript;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return configuration.EnvironmentScript;
        }
    }

    /// <summary>Runs "where" in the package's build environment: the first match is the one CMake finds.</summary>
    private async Task<string?> WhereAsync(PackageConfiguration configuration, string compiler, CancellationToken cancellationToken)
    {
        var steps = EnvironmentSteps(configuration);
        steps.Add($"where \"{compiler}\"");
        var result = await ProcessRunner.RunCommandLineAsync(
                "cmd.exe", $"/d /s /c \"{string.Join(" && ", steps)}\"", configuration.Folder, onOutput: null, cancellationToken, streamStandardOutput: false)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            return null;
        }

        return result.StandardOutput
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .FirstOrDefault(IsRooted);
    }

    /// <summary>The cmd.exe command line that sets up Conan's build environment, then configures (if asked) and builds.</summary>
    internal string CommandLine(PackageConfiguration configuration, bool configure)
    {
        var steps = EnvironmentSteps(configuration);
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

    /// <summary>The cmd.exe steps that put Visual Studio's tools on PATH, then set up Conan's build environment.</summary>
    private List<string> EnvironmentSteps(PackageConfiguration configuration)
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

        return steps;
    }
}
