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

/// <summary>
/// Thin wrapper over the Conan 2 command line. Commands run in <see cref="WorkingDirectory"/> (the
/// project folder): Conan picks its home, and so its profiles, from a .conanrc in the working
/// directory or any parent before CONAN_HOME and the default ~/.conan2, so the project's own setup applies.
/// </summary>
public sealed class ConanCli
{
    public ConanCli(string executable = "conan", string? workingDirectory = null)
    {
        Executable = executable;
        WorkingDirectory = workingDirectory;
    }

    public string Executable { get; }

    public string? WorkingDirectory { get; }

    public async Task<IReadOnlyList<string>> ListProfilesAsync(CancellationToken cancellationToken)
    {
        var result = await RunAsync(new[] { "profile", "list", "--format=json" }, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"'conan profile list' failed with exit code {result.ExitCode}.");
        }

        return ParseProfileList(result.StandardOutput);
    }

    /// <summary>
    /// The profiles as Conan resolves them for an install (includes, templates and defaults applied),
    /// as JSON text. Throws if a profile doesn't exist or can't be parsed.
    /// </summary>
    public async Task<string> ShowProfilesAsync(string hostProfile, string buildProfile, CancellationToken cancellationToken)
    {
        var result = await RunAsync(
            new[] { "profile", "show", "-pr:h", hostProfile, "-pr:b", buildProfile, "--format=json" }, cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"'conan profile show' failed for profile '{hostProfile}' (exit code {result.ExitCode}).");
        }

        return result.StandardOutput.Trim();
    }

    /// <summary>Conan's home folder (<c>conan config home</c>), which holds the profiles, as seen from <see cref="WorkingDirectory"/>.</summary>
    public async Task<string> ConfigHomeAsync(CancellationToken cancellationToken)
    {
        var result = await RunAsync(new[] { "config", "home" }, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"'conan config home' failed with exit code {result.ExitCode}.");
        }

        return result.StandardOutput.Trim();
    }

    /// <summary>Conan's version (<c>conan --version</c>), or null if its output isn't understood.</summary>
    public async Task<Version?> VersionAsync(CancellationToken cancellationToken)
    {
        var result = await RunAsync(new[] { "--version" }, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"'conan --version' failed with exit code {result.ExitCode}.");
        }

        return ParseVersion(result.StandardOutput);
    }

    /// <summary>
    /// The folders of the workspace's packages (<c>conan workspace info</c>, run in
    /// <see cref="WorkingDirectory"/>), as full paths. Conan reports them even when conanws.py
    /// computes them.
    /// </summary>
    public async Task<IReadOnlyList<string>> WorkspacePackageFoldersAsync(CancellationToken cancellationToken)
    {
        var result = await RunAsync(new[] { "workspace", "info", "--format=json" }, cancellationToken).ConfigureAwait(false);
        var folders = result.ExitCode == 0 ? ParseWorkspacePackageFolders(result.StandardOutput) : null;
        if (folders is null)
        {
            throw new InvalidOperationException($"'conan workspace info' failed with exit code {result.ExitCode}.");
        }

        return folders;
    }

    /// <summary>The references in the local cache (<c>conan list "*"</c>), in Conan's order.</summary>
    public async Task<IReadOnlyList<string>> ListReferencesAsync(CancellationToken cancellationToken) =>
        ConanPackageList.ParseReferences(await ListAsync("*", cancellationToken).ConfigureAwait(false));

    /// <summary>The revisions of a recipe in the local cache, the latest first.</summary>
    public async Task<IReadOnlyList<ConanRevision>> ListRecipeRevisionsAsync(string reference, CancellationToken cancellationToken) =>
        ConanPackageList.ParseRecipeRevisions(await ListAsync(reference + "#*", cancellationToken).ConfigureAwait(false), reference);

    /// <summary>The packages (binaries) of a recipe revision in the local cache, with their settings and options.</summary>
    public async Task<IReadOnlyList<ConanPackageInfo>> ListPackagesAsync(ConanCacheItem recipeRevision, CancellationToken cancellationToken) =>
        ConanPackageList.ParsePackages(await ListAsync(recipeRevision + ":*", cancellationToken).ConfigureAwait(false), recipeRevision);

    /// <summary>The revisions of a package in the local cache, the latest first.</summary>
    public async Task<IReadOnlyList<ConanRevision>> ListPackageRevisionsAsync(ConanCacheItem package, CancellationToken cancellationToken) =>
        ConanPackageList.ParsePackageRevisions(await ListAsync(package + "#*", cancellationToken).ConfigureAwait(false), package);

    /// <summary>
    /// The cache folder of an item (<c>conan cache path</c>): the export folder of a recipe, or the
    /// package folder of a package. <paramref name="folder"/> selects another folder:
    /// <c>export_source</c>, <c>source</c> or <c>metadata</c>, or <c>build</c> for a package.
    /// </summary>
    public async Task<string> CachePathAsync(ConanCacheItem item, string? folder, CancellationToken cancellationToken)
    {
        var arguments = new List<string> { "cache", "path", item.ToString() };
        if (folder is not null)
        {
            arguments.Add("--folder");
            arguments.Add(folder);
        }

        var result = await RunCapturingErrorsAsync(arguments, null, cancellationToken).ConfigureAwait(false);
        return result.StandardOutput.Trim();
    }

    /// <summary>The file of a profile (<c>conan profile path</c>). Throws if the profile does not exist.</summary>
    public async Task<string> ProfilePathAsync(string profile, CancellationToken cancellationToken)
    {
        var result = await RunCapturingErrorsAsync(new[] { "profile", "path", profile }, null, cancellationToken).ConfigureAwait(false);
        return result.StandardOutput.Trim();
    }

    /// <summary>
    /// The remotes in the Conan home, in Conan's order, with the user that Conan has for each one.
    /// Both commands read the Conan home only, and do not connect to the remotes. If Conan cannot list
    /// the users, the remotes have no user.
    /// </summary>
    public async Task<IReadOnlyList<ConanRemote>> ListRemotesAsync(CancellationToken cancellationToken)
    {
        var remotes = await RunCapturingErrorsAsync(new[] { "remote", "list", "--format=json" }, null, cancellationToken).ConfigureAwait(false);
        var users = await RunAsync(new[] { "remote", "list-users", "--format=json" }, cancellationToken).ConfigureAwait(false);
        return ConanRemote.Parse(remotes.StandardOutput, users.ExitCode == 0 ? users.StandardOutput : null);
    }

    /// <summary>
    /// Logs in to <paramref name="remote"/> as <paramref name="user"/> (<c>conan remote login</c>).
    /// The password goes to Conan only in the environment of this one process, never on the command
    /// line. If the password occurs in Conan's log, <paramref name="onOutput"/> and the result get
    /// <see cref="ConanLogin.Mask"/> in its place. Conan keeps a token in the Conan home, not the password.
    /// </summary>
    /// <exception cref="InvalidOperationException">The remote does not exist, or its name also matches another remote.</exception>
    public async Task<ConanLoginResult> LoginAsync(
        string remote, string user, string password, Action<string>? onOutput, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(user)) throw new ArgumentException("A user name is necessary.", nameof(user));
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("A password is necessary.", nameof(password));

        await CheckRemoteAsync(remote, cancellationToken).ConfigureAwait(false);
        var environment = new Dictionary<string, string> { [ConanLogin.PasswordVariable(remote)] = password };
        return await RunLoginAsync(ConanLogin.LoginArguments(remote, user), remote, environment, password, onOutput, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Logs out of <paramref name="remote"/> (<c>conan remote logout</c>): Conan deletes its token.</summary>
    /// <exception cref="InvalidOperationException">The remote does not exist, or its name also matches another remote.</exception>
    public async Task<ConanLoginResult> LogoutAsync(string remote, Action<string>? onOutput, CancellationToken cancellationToken)
    {
        await CheckRemoteAsync(remote, cancellationToken).ConfigureAwait(false);
        return await RunLoginAsync(ConanLogin.LogoutArguments(remote), remote, null, null, onOutput, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Makes sure that the pattern for <paramref name="remote"/> matches only that remote.</summary>
    private async Task CheckRemoteAsync(string remote, CancellationToken cancellationToken)
    {
        var names = (await ListRemotesAsync(cancellationToken).ConfigureAwait(false)).Select(r => r.Name).ToList();
        if (!names.Contains(remote, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"The Conan home has no remote '{remote}'.");
        }

        if (ConanLogin.OtherMatches(names, remote) is { Count: > 0 } others)
        {
            throw new InvalidOperationException(
                $"Conan cannot select only the remote '{remote}', because its name also matches '{string.Join("', '", others)}'. Rename one of the remotes.");
        }
    }

    private async Task<ConanLoginResult> RunLoginAsync(
        IReadOnlyList<string> arguments, string remote, IReadOnlyDictionary<string, string>? environment, string? password,
        Action<string>? onOutput, CancellationToken cancellationToken)
    {
        var tail = new OutputTail();
        var auth = new ConanAuthFailure.Detector();
        var result = await ProcessRunner.RunAsync(
            Executable, arguments, WorkingDirectory,
            line =>
            {
                line = ConanLogin.Redact(line, password);
                tail.Add(line);
                auth.Add(line);
                onOutput?.Invoke(line);
            },
            cancellationToken,
            streamStandardOutput: false,
            environment: environment)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            var log = tail.ToString();
            return new ConanLoginResult(false, null, false,
                log ?? $"'conan {arguments[0]} {arguments[1]}' failed with exit code {result.ExitCode}.", auth.Result);
        }

        var (user, authenticated) = ConanLogin.ParseResult(ConanLogin.Redact(result.StandardOutput, password), remote);
        return new ConanLoginResult(true, user, authenticated);
    }

    /// <summary>
    /// Removes an item, and everything it contains, from the local cache (<c>conan remove -c</c>).
    /// A reference without a revision removes all its revisions. Conan's log goes to <paramref name="onOutput"/>.
    /// </summary>
    public Task RemoveAsync(ConanCacheItem item, Action<string>? onOutput, CancellationToken cancellationToken) =>
        RunCapturingErrorsAsync(new[] { "remove", item.ToString(), "-c" }, onOutput, cancellationToken);

    /// <summary>
    /// The folder that holds the recipes, the packages and the database of the cache: the
    /// configuration <c>core.cache:storage_path</c>, or the folder <c>p</c> in the Conan home.
    /// </summary>
    /// <param name="home">The Conan home, if it is known. If it is null and the configuration has no storage path, VsConan asks Conan for the home.</param>
    public async Task<string> CacheStorageFolderAsync(string? home, CancellationToken cancellationToken)
    {
        var result = await RunCapturingErrorsAsync(
            new[] { "config", "show", StoragePathConf, "--format=json" }, null, cancellationToken).ConfigureAwait(false);
        if (ParseStoragePath(result.StandardOutput) is { } storage)
        {
            return Path.GetFullPath(Path.Combine(WorkingDirectory ?? Environment.CurrentDirectory, storage));
        }

        home ??= await ConfigHomeAsync(cancellationToken).ConfigureAwait(false);
        return Path.Combine(home, "p");
    }

    internal const string StoragePathConf = "core.cache:storage_path";

    /// <summary>Reads <c>conan config show core.cache:storage_path --format=json</c>. Null if the configuration has no storage path.</summary>
    internal static string? ParseStoragePath(string json)
    {
        try
        {
            return JObject.Parse(json)[StoragePathConf] is JValue { Value: string path } && path.Trim().Length > 0 ? path.Trim() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes parts of all the recipes and packages in the cache (<c>conan cache clean</c>). Conan's log
    /// goes to <paramref name="onOutput"/>.
    /// </summary>
    /// <exception cref="ArgumentException">No part is selected.</exception>
    public Task CleanCacheAsync(ConanCacheCleanParts parts, Action<string>? onOutput, CancellationToken cancellationToken) =>
        RunCapturingErrorsAsync(ConanCacheClean.Arguments(parts), onOutput, cancellationToken);

    /// <summary>
    /// The recipes and binaries that no install used in the time limit, from two dry runs of
    /// <c>conan remove --lru</c>. The dry runs do not remove anything. The binaries of each recipe
    /// revision come from <c>conan list "*#*:*#*"</c>.
    /// </summary>
    /// <param name="graphs">The install graphs of the open folder. Their packages are kept.</param>
    public async Task<IReadOnlyList<ConanUnusedItem>> FindUnusedAsync(
        ConanLruAge age, IEnumerable<InstallGraph> graphs, CancellationToken cancellationToken)
    {
        // Conan asks for a confirmation for each item, also in a dry run, and the prompt fails in
        // non-interactive mode. -c answers yes, but --dry-run removes nothing.
        var lru = "--lru=" + age.Argument;
        var recipes = await RunCapturingErrorsAsync(
            new[] { "remove", "*", lru, "--dry-run", "-c", "--format=json" }, null, cancellationToken).ConfigureAwait(false);
        var binaries = await RunCapturingErrorsAsync(
            new[] { "remove", "*:*", lru, "--dry-run", "-c", "--format=json" }, null, cancellationToken).ConfigureAwait(false);
        var all = await ListAsync("*#*:*#*", cancellationToken).ConfigureAwait(false);
        return ConanUnusedPackages.Find(recipes.StandardOutput, binaries.StandardOutput, all, graphs);
    }

    /// <summary>Removes the items in a package list file from the local cache (<c>conan remove --list -c</c>).</summary>
    public Task RemoveListAsync(string packageListFile, Action<string>? onOutput, CancellationToken cancellationToken) =>
        RunCapturingErrorsAsync(new[] { "remove", "--list", packageListFile, "-c" }, onOutput, cancellationToken);

    private async Task<string> ListAsync(string pattern, CancellationToken cancellationToken)
    {
        var result = await RunCapturingErrorsAsync(new[] { "list", pattern, "--format=json" }, null, cancellationToken).ConfigureAwait(false);
        return result.StandardOutput;
    }

    /// <summary>
    /// Runs Conan, and throws an <see cref="InvalidOperationException"/> that has the end of Conan's
    /// log if Conan fails. stdout is returned and is not passed to <paramref name="onOutput"/>.
    /// </summary>
    private async Task<ProcessResult> RunCapturingErrorsAsync(
        IReadOnlyList<string> arguments, Action<string>? onOutput, CancellationToken cancellationToken)
    {
        var tail = new OutputTail();
        var result = await ProcessRunner.RunAsync(
            Executable, NonInteractive(arguments), WorkingDirectory,
            line =>
            {
                tail.Add(line);
                onOutput?.Invoke(line);
            },
            cancellationToken,
            streamStandardOutput: false)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var command = "conan " + string.Join(" ", arguments.Take(2));
            var log = tail.ToString();
            throw new InvalidOperationException(log is null
                ? $"'{command}' failed with exit code {result.ExitCode}."
                : $"'{command}' failed with exit code {result.ExitCode}:\n{log}");
        }

        return result;
    }

    private Task<ProcessResult> RunAsync(IEnumerable<string> arguments, CancellationToken cancellationToken) =>
        ProcessRunner.RunAsync(Executable, NonInteractive(arguments), WorkingDirectory, null, cancellationToken);

    /// <summary>
    /// The core configuration that stops Conan from asking for input. VsConan runs Conan with no
    /// console, so a prompt (for example, for a remote's user name and password) would wait for ever.
    /// With this configuration, Conan fails with "Conan interactive mode disabled" instead.
    /// </summary>
    internal const string NonInteractiveConf = "core:non_interactive=True";

    /// <summary>
    /// The arguments with <c>-cc core:non_interactive=True</c> added. Every Conan command accepts
    /// <c>-cc</c>, except <c>conan --version</c>, which gets its arguments unchanged.
    /// </summary>
    internal static IReadOnlyList<string> NonInteractive(IEnumerable<string> arguments)
    {
        var list = arguments.ToList();
        if (list.Count == 0 || list[0].StartsWith("-", StringComparison.Ordinal))
        {
            return list;
        }

        list.Add("-cc");
        list.Add(NonInteractiveConf);
        return list;
    }

    /// <summary>
    /// Runs the install. Conan's log goes to <paramref name="onOutput"/>; the JSON graph is parsed.
    /// A failed install's result carries the end of the log, where Conan reports the error; a
    /// successful one the find_package() names and targets CMakeDeps listed. For a workspace whose
    /// packages build separately, the presets come from the file that Conan writes in each package
    /// folder (<see cref="PackagePresetsList"/>), and there is no CMake usage because each package
    /// has its own.
    /// </summary>
    public async Task<ProfileInstallResult> InstallAsync(
        ConanInstallRequest request, Action<string> onOutput, CancellationToken cancellationToken)
    {
        var packages = request.PackageFolders;
        if (request.Kind == ConanProjectKind.WorkspacePackages)
        {
            if (packages.Count == 0)
            {
                try
                {
                    packages = await WorkspacePackageFoldersAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // The install reports the problem with the workspace.
                }
            }

            PackagePresetsList.Prepare(packages, request.HostProfile);
        }

        var tail = new OutputTail();
        var auth = new ConanAuthFailure.Detector();
        var usage = new CMakeUsageCollector();
        var generated = new List<string>();
        var result = await ProcessRunner.RunAsync(
            Executable, NonInteractive(request.BuildArguments()), request.ProjectDirectory,
            line =>
            {
                tail.Add(line);
                auth.Add(line);
                usage.Add(line);
                if (request.Kind == ConanProjectKind.WorkspacePackages && ParseGeneratedFileLine(line) is { } file)
                {
                    lock (generated)
                    {
                        generated.Add(file);
                    }
                }

                onOutput(line);
            },
            cancellationToken,
            streamStandardOutput: false)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return new ProfileInstallResult(request.HostProfile, result.ExitCode, null, tail.ToString(), authFailure: auth.Result);
        }

        if (request.Kind == ConanProjectKind.WorkspacePackages)
        {
            var packagePresets = InstallOrder(packages, request.HostProfile, generated)
                .SelectMany(package => PackagePresetsList.Read(package, request.HostProfile)
                    .Select(file => new PackagePresetsFile(package, file)))
                .ToList();
            return new ProfileInstallResult(request.HostProfile, result.ExitCode, null, packagePresets: packagePresets);
        }

        string? presetsFile = null;
        var generatorsFolder = ParseGeneratorsFolder(result.StandardOutput);
        if (generatorsFolder is not null)
        {
            presetsFile = Path.Combine(generatorsFolder, "CMakePresets.json");
        }

        return new ProfileInstallResult(request.HostProfile, result.ExitCode, presetsFile, cmakeUsage: usage.Result,
            graph: InstallGraph.Parse(result.StandardOutput));
    }

    internal static IReadOnlyList<string> ParseProfileList(string json)
    {
        return JsonConvert.DeserializeObject<List<string>>(json) ?? new List<string>();
    }

    /// <summary>Reads "Conan version 2.35.0" (<c>conan --version</c>).</summary>
    internal static Version? ParseVersion(string output)
    {
        var match = Regex.Match(output, @"(\d+)\.(\d+)(?:\.(\d+))?");
        return match.Success
            ? new Version(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value),
                match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0)
            : null;
    }

    /// <summary>
    /// Reads the package folders from <c>conan workspace info --format=json</c>:
    /// <c>{ "folder": "&lt;root&gt;", "packages": [ { "path": "liba", "ref": "liba/0.1" } ] }</c>,
    /// where a path is relative to the root unless it's absolute. Null if the output isn't understood.
    /// </summary>
    internal static IReadOnlyList<string>? ParseWorkspacePackageFolders(string json)
    {
        try
        {
            var info = JObject.Parse(json);
            var root = (string?)info["folder"];
            if (root is null)
            {
                return null;
            }

            return (info["packages"] as JArray ?? new JArray())
                .Select(package => (string?)package["path"])
                .Where(path => !string.IsNullOrEmpty(path))
                .Select(path => Path.GetFullPath(Path.Combine(root, path!)))
                .ToList();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidCastException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The packages in the order that the install generated their presets, which is the dependency
    /// order. Conan logs "CMakeToolchain generated: &lt;file&gt;" when it writes the file of
    /// <see cref="PackagePresetsList"/> for a package. The packages that have no such line come last,
    /// in the order of <paramref name="packages"/>.
    /// </summary>
    internal static IReadOnlyList<string> InstallOrder(IReadOnlyList<string> packages, string hostProfile, IReadOnlyList<string> generatedFiles)
    {
        static string Normal(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return path;
            }
        }

        var generated = generatedFiles.Select(Normal).ToList();
        return packages
            .Select((package, index) =>
            {
                var file = Normal(PackagePresetsList.GetPath(package, hostProfile));
                var position = generated.FindIndex(path => string.Equals(path, file, StringComparison.OrdinalIgnoreCase));
                return (package, index, position: position < 0 ? int.MaxValue : position);
            })
            .OrderBy(entry => entry.position)
            .ThenBy(entry => entry.index)
            .Select(entry => entry.package)
            .ToList();
    }

    /// <summary>
    /// Reads "CMakeToolchain generated: &lt;path&gt;", which Conan logs for each file that CMakeToolchain
    /// writes. Conan 2.35 logs it unscoped in the log of <c>conan workspace install</c>. A
    /// "conanfile.py (pkg/1.0): " scope before it is accepted too.
    /// </summary>
    internal static string? ParseGeneratedFileLine(string line)
    {
        const string prefix = "CMakeToolchain generated:";
        var text = CMakeUsageCollector.StripEscapes(line).Trim();
        var scoped = text.IndexOf(": " + prefix, StringComparison.Ordinal);
        var start = text.StartsWith(prefix, StringComparison.Ordinal) ? 0 : scoped >= 0 ? scoped + 2 : -1;
        if (start < 0)
        {
            return null;
        }

        var file = text.Substring(start + prefix.Length).Trim();
        return file.Length > 0 ? file : null;
    }

    /// <summary>Reads the consumer's (node "0") generators folder from <c>conan install --format=json</c>.</summary>
    internal static string? ParseGeneratorsFolder(string json)
    {
        try
        {
            return (string?)JObject.Parse(json)["graph"]?["nodes"]?["0"]?["generators_folder"];
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
