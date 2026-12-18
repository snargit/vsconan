using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsConan.Core;

/// <summary>A type of folder in the Conan cache. <see cref="ConanCacheSizes"/> gives the disk use of each type.</summary>
public enum ConanCacheCategory
{
    /// <summary>The package folders (<c>p</c>) and the finalize folders (<c>f</c>): the binaries that builds use.</summary>
    Packages,

    /// <summary>The export folders (<c>e</c>) and the export sources folders (<c>es</c>) of the recipes.</summary>
    Recipes,

    /// <summary>The source folders (<c>s</c>) of the recipes. <c>conan cache clean --source</c> removes them.</summary>
    Source,

    /// <summary>The build folders (<c>b</c>) of the packages built from source. <c>conan cache clean --build</c> removes them.</summary>
    Build,

    /// <summary>The download folders (<c>d</c>), which also hold the metadata. <c>conan cache clean --download</c> removes them.</summary>
    Download,

    /// <summary>The temporary folders, the git clones and the folders of builds that did not finish. <c>conan cache clean --temp</c> removes them.</summary>
    Temporary,

    /// <summary>The database and the other files.</summary>
    Other,
}

/// <summary>
/// The disk use of a Conan cache, by <see cref="ConanCacheCategory"/>. The storage folder has a
/// folder for each recipe revision and each downloaded package, and a folder <c>b</c> with a folder
/// for each package built from source. In each of these folders, the name of a subfolder gives its
/// type (for example, <c>s</c> for the source). This layout is the same in Conan 2.0 to 2.35.
/// </summary>
public sealed class ConanCacheSizes
{
    private static readonly ConanCacheCategory[] AllCategories = (ConanCacheCategory[])Enum.GetValues(typeof(ConanCacheCategory));

    private readonly IReadOnlyDictionary<ConanCacheCategory, long> _bytes;

    public ConanCacheSizes(
        string storageFolder, DateTimeOffset measuredAt, IReadOnlyDictionary<ConanCacheCategory, long> bytes, IReadOnlyDictionary<string, long> itemFolders)
    {
        StorageFolder = storageFolder;
        MeasuredAt = measuredAt;
        _bytes = bytes;
        ItemFolders = itemFolders;
    }

    public string StorageFolder { get; }

    public DateTimeOffset MeasuredAt { get; }

    /// <summary>The bytes in the folders of one type.</summary>
    public long this[ConanCacheCategory category] => _bytes.TryGetValue(category, out var bytes) ? bytes : 0;

    public long Total => AllCategories.Sum(category => this[category]);

    /// <summary>
    /// The bytes in each folder of a recipe revision or a package (the full path, with no case), for
    /// the sizes in Remove Unused Packages. A folder of a build that did not finish is not an item.
    /// </summary>
    public IReadOnlyDictionary<string, long> ItemFolders { get; }

    /// <summary>The bytes that <c>conan cache clean</c> removes with <paramref name="parts"/>.</summary>
    public long CleanableBytes(ConanCacheCleanParts parts) =>
        ConanCacheClean.Categories(parts).Sum(category => this[category]);

    /// <summary>
    /// Measures the storage folder. This reads all the files in the cache, which can take a minute for
    /// a large cache. A storage folder that does not exist has no bytes.
    /// </summary>
    public static ConanCacheSizes Measure(string storageFolder, DateTimeOffset measuredAt, CancellationToken cancellationToken)
    {
        var bytes = AllCategories.ToDictionary(category => category, _ => 0L);
        var items = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var root = new DirectoryInfo(storageFolder);
        foreach (var entry in Entries(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is FileInfo file)
            {
                bytes[ConanCacheCategory.Other] += file.Length;
            }
            else if (entry is DirectoryInfo folder && !IsLink(folder))
            {
                switch (folder.Name.ToLowerInvariant())
                {
                    case "t":
                    case "git_clones":
                        bytes[ConanCacheCategory.Temporary] += SizeOf(folder, cancellationToken);
                        break;
                    case "b":
                        MeasureBuilds(folder, bytes, items, cancellationToken);
                        break;
                    default:
                        MeasureItem(folder, bytes, items, cancellationToken);
                        break;
                }
            }
        }

        return new ConanCacheSizes(storageFolder, measuredAt, bytes, items);
    }

    /// <summary>The type of a subfolder of a recipe or package folder, from its name.</summary>
    internal static ConanCacheCategory CategoryOf(string subfolder) => subfolder.ToLowerInvariant() switch
    {
        "p" or "f" => ConanCacheCategory.Packages,
        "e" or "es" => ConanCacheCategory.Recipes,
        "s" => ConanCacheCategory.Source,
        "b" => ConanCacheCategory.Build,
        "d" => ConanCacheCategory.Download,
        _ => ConanCacheCategory.Other,
    };

    /// <summary>
    /// True if a folder in <c>b</c> has a finished package. <c>conan cache clean --temp</c> removes the
    /// folders that have no <c>p/conanmanifest.txt</c> or no <c>p/conaninfo.txt</c>.
    /// </summary>
    internal static bool IsFinishedBuild(DirectoryInfo folder) =>
        File.Exists(Path.Combine(folder.FullName, "p", "conanmanifest.txt"))
        && File.Exists(Path.Combine(folder.FullName, "p", "conaninfo.txt"));

    /// <summary>A size for people, for example "1.3 GB" or "512 bytes", with 1 KB = 1,024 bytes.</summary>
    public static string Format(long bytes, IFormatProvider? culture = null)
    {
        culture ??= System.Globalization.CultureInfo.CurrentCulture;
        string[] units = { "bytes", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? bytes.ToString(culture) + " bytes"
            : value.ToString(value < 10 ? "0.0" : "0", culture) + " " + units[unit];
    }

    /// <summary>The folder of the item that <c>conan cache path</c> gave a folder of, for example the package folder <c>.../p</c>.</summary>
    public static string ItemFolderOf(string cachePath) =>
        Path.GetDirectoryName(cachePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? cachePath;

    /// <summary>The bytes in all the files of a folder and its subfolders. Links to other folders are not followed.</summary>
    public static long SizeOf(DirectoryInfo folder, CancellationToken cancellationToken)
    {
        long total = 0;
        var folders = new Stack<DirectoryInfo>();
        folders.Push(folder);
        while (folders.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in Entries(folders.Pop()))
            {
                if (entry is FileInfo file)
                {
                    total += file.Length;
                }
                else if (entry is DirectoryInfo subfolder && !IsLink(subfolder))
                {
                    folders.Push(subfolder);
                }
            }
        }

        return total;
    }

    private static void MeasureBuilds(
        DirectoryInfo builds, Dictionary<ConanCacheCategory, long> bytes, Dictionary<string, long> items, CancellationToken cancellationToken)
    {
        foreach (var entry in Entries(builds))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is FileInfo file)
            {
                bytes[ConanCacheCategory.Other] += file.Length;
            }
            else if (entry is DirectoryInfo folder && !IsLink(folder))
            {
                if (IsFinishedBuild(folder))
                {
                    MeasureItem(folder, bytes, items, cancellationToken);
                }
                else
                {
                    bytes[ConanCacheCategory.Temporary] += SizeOf(folder, cancellationToken);
                }
            }
        }
    }

    private static void MeasureItem(
        DirectoryInfo item, Dictionary<ConanCacheCategory, long> bytes, Dictionary<string, long> items, CancellationToken cancellationToken)
    {
        long total = 0;
        foreach (var entry in Entries(item))
        {
            long size;
            ConanCacheCategory category;
            if (entry is FileInfo file)
            {
                size = file.Length;
                category = ConanCacheCategory.Other;
            }
            else if (entry is DirectoryInfo folder && !IsLink(folder))
            {
                size = SizeOf(folder, cancellationToken);
                category = CategoryOf(folder.Name);
            }
            else
            {
                continue;
            }

            bytes[category] += size;
            total += size;
        }

        items[item.FullName] = total;
    }

    private static bool IsLink(DirectoryInfo folder) => (folder.Attributes & FileAttributes.ReparsePoint) != 0;

    /// <summary>
    /// The files and folders in a folder. A folder that VsConan cannot read, or that another process
    /// removes during the measurement, has no entries.
    /// </summary>
    private static IReadOnlyList<FileSystemInfo> Entries(DirectoryInfo folder)
    {
        try
        {
            return folder.EnumerateFileSystemInfos().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Array.Empty<FileSystemInfo>();
        }
    }
}

/// <summary>
/// Measures Conan caches in the background, one measurement at a time for each storage folder, and
/// keeps the last measurement of each one in memory. Conan Explorer and Conan.ShowStatus use the same
/// meter, so they show the same sizes. Members are thread-safe.
/// </summary>
public sealed class ConanCacheMeter
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationToken _lifetime;
    private readonly Func<string, CancellationToken, ConanCacheSizes> _measure;

    /// <param name="lifetime">Stops all measurements, for example when Visual Studio closes.</param>
    /// <param name="measure">Measures a storage folder. The default is <see cref="ConanCacheSizes.Measure"/>.</param>
    public ConanCacheMeter(CancellationToken lifetime, Func<string, CancellationToken, ConanCacheSizes>? measure = null)
    {
        _lifetime = lifetime;
        _measure = measure ?? ((folder, cancellationToken) => ConanCacheSizes.Measure(folder, DateTimeOffset.Now, cancellationToken));
    }

    /// <summary>A measurement of the storage folder started or finished. The event can come on any thread.</summary>
    public event Action<string>? Changed;

    /// <summary>The last measurement of the storage folder, or null if there is none.</summary>
    public ConanCacheSizes? Latest(string storageFolder)
    {
        lock (_lock)
        {
            return Find(storageFolder)?.Latest;
        }
    }

    public bool IsMeasuring(string storageFolder)
    {
        lock (_lock)
        {
            return Find(storageFolder)?.Running is not null;
        }
    }

    /// <summary>True if there is a measurement, and nothing changed the cache after the measurement started.</summary>
    public bool IsCurrent(string storageFolder)
    {
        lock (_lock)
        {
            return Find(storageFolder) is { Latest: not null } entry && entry.LatestGeneration == entry.Generation;
        }
    }

    /// <summary>Records that the cache changed, for example after an install. The last measurement stays available, but it is not current.</summary>
    public void Invalidate(string storageFolder)
    {
        lock (_lock)
        {
            Get(storageFolder).Generation++;
        }
    }

    /// <summary>Records that all the caches changed, for example after an install in a Conan home that is not known.</summary>
    public void InvalidateAll()
    {
        lock (_lock)
        {
            foreach (var entry in _entries.Values) entry.Generation++;
        }
    }

    /// <summary>
    /// Measures the storage folder. If a measurement is running, this gives that measurement, unless
    /// <paramref name="restart"/> is true: then it stops that measurement and starts a new one, for
    /// example after a clean.
    /// </summary>
    public Task<ConanCacheSizes> MeasureAsync(string storageFolder, bool restart = false)
    {
        Task<ConanCacheSizes> task;
        lock (_lock)
        {
            var entry = Get(storageFolder);
            if (entry.Running is { } running && !restart) return running;

            entry.RunningCancellation?.Cancel();
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            var generation = entry.Generation;
            task = Task.Run(() => _measure(storageFolder, cancellation.Token), cancellation.Token);
            entry.Running = task;
            entry.RunningCancellation = cancellation;
            task.ContinueWith(_ => Finish(storageFolder, task, cancellation, generation), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        Changed?.Invoke(storageFolder);
        return task;
    }

    /// <summary>
    /// Starts a measurement if there is no current measurement, or if the last one is older than
    /// <paramref name="maximumAge"/>, and no measurement is running. True if a measurement runs after the call.
    /// </summary>
    public bool MeasureIfOld(string storageFolder, TimeSpan maximumAge, DateTimeOffset now)
    {
        lock (_lock)
        {
            var entry = Find(storageFolder);
            if (entry?.Running is not null) return true;
            if (entry?.Latest is { } latest && entry.LatestGeneration == entry.Generation && now - latest.MeasuredAt <= maximumAge) return false;
        }

        MeasureAsync(storageFolder).ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return true;
    }

    private void Finish(string storageFolder, Task<ConanCacheSizes> task, CancellationTokenSource cancellation, int generation)
    {
        lock (_lock)
        {
            var entry = Get(storageFolder);
            if (task.Status == TaskStatus.RanToCompletion)
            {
                // A measurement that a restart stopped can still finish. Keep the newer result.
                if (entry.Latest is null || generation >= entry.LatestGeneration)
                {
                    entry.Latest = task.Result;
                    entry.LatestGeneration = generation;
                }
            }

            if (entry.Running == task)
            {
                entry.Running = null;
                entry.RunningCancellation = null;
            }
        }

        cancellation.Dispose();
        Changed?.Invoke(storageFolder);
    }

    private Entry? Find(string storageFolder) => _entries.TryGetValue(Key(storageFolder), out var entry) ? entry : null;

    private Entry Get(string storageFolder)
    {
        var key = Key(storageFolder);
        if (!_entries.TryGetValue(key, out var entry))
        {
            entry = new Entry();
            _entries[key] = entry;
        }

        return entry;
    }

    private static string Key(string storageFolder) =>
        storageFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private sealed class Entry
    {
        public ConanCacheSizes? Latest;

        /// <summary>The number of changes to the cache. A measurement is current if it started after the last change.</summary>
        public int Generation;

        public int LatestGeneration = -1;

        public Task<ConanCacheSizes>? Running;

        public CancellationTokenSource? RunningCancellation;
    }
}

/// <summary>The parts of the cache that <c>conan cache clean</c> removes.</summary>
[Flags]
public enum ConanCacheCleanParts
{
    None = 0,
    Source = 1,
    Temporary = 2,
    Download = 4,
    Build = 8,
}

/// <summary>The arguments of <c>conan cache clean</c>.</summary>
public static class ConanCacheClean
{
    private const ConanCacheCleanParts All =
        ConanCacheCleanParts.Source | ConanCacheCleanParts.Temporary | ConanCacheCleanParts.Download | ConanCacheCleanParts.Build;

    /// <summary>
    /// The arguments for the whole cache. There is always a flag: without a flag, Conan removes all the
    /// parts, and the build and download folders are not selected by default.
    /// </summary>
    /// <exception cref="ArgumentException">No part is selected.</exception>
    public static IReadOnlyList<string> Arguments(ConanCacheCleanParts parts)
    {
        if ((parts & All) == ConanCacheCleanParts.None)
        {
            throw new ArgumentException("Select at least one part of the cache to clean.", nameof(parts));
        }

        var arguments = new List<string> { "cache", "clean" };
        if (parts.HasFlag(ConanCacheCleanParts.Source)) arguments.Add("--source");
        if (parts.HasFlag(ConanCacheCleanParts.Temporary)) arguments.Add("--temp");
        if (parts.HasFlag(ConanCacheCleanParts.Download)) arguments.Add("--download");
        if (parts.HasFlag(ConanCacheCleanParts.Build)) arguments.Add("--build");
        return arguments;
    }

    /// <summary>The types of folder that a clean with <paramref name="parts"/> removes.</summary>
    public static IReadOnlyList<ConanCacheCategory> Categories(ConanCacheCleanParts parts)
    {
        var categories = new List<ConanCacheCategory>();
        if (parts.HasFlag(ConanCacheCleanParts.Source)) categories.Add(ConanCacheCategory.Source);
        if (parts.HasFlag(ConanCacheCleanParts.Temporary)) categories.Add(ConanCacheCategory.Temporary);
        if (parts.HasFlag(ConanCacheCleanParts.Download)) categories.Add(ConanCacheCategory.Download);
        if (parts.HasFlag(ConanCacheCleanParts.Build)) categories.Add(ConanCacheCategory.Build);
        return categories;
    }
}

/// <summary>A time limit for <c>conan remove --lru</c>: items that no install used in this time are unused.</summary>
public sealed class ConanLruAge
{
    internal ConanLruAge(string label, string argument)
    {
        Label = label;
        Argument = argument;
    }

    /// <summary>The text for the user, for example "4 weeks".</summary>
    public string Label { get; }

    /// <summary>The value of <c>--lru</c>, for example "4w". Conan has no unit for months ("m" is minutes), so months are weeks.</summary>
    public string Argument { get; }

    public static IReadOnlyList<ConanLruAge> Choices { get; } = new[]
    {
        new ConanLruAge("2 weeks", "2w"),
        new ConanLruAge("4 weeks", "4w"),
        new ConanLruAge("3 months", "13w"),
        new ConanLruAge("6 months", "26w"),
    };

    public static ConanLruAge Default => Choices[1];

    public override string ToString() => Label;
}

/// <summary>A recipe revision or a binary that no install used in the time limit.</summary>
public sealed class ConanUnusedItem
{
    internal ConanUnusedItem(ConanCacheItem item, JObject revisionEntry, JObject? packageEntry)
    {
        Item = item;
        RevisionEntry = revisionEntry;
        PackageEntry = packageEntry;
    }

    /// <summary><c>ref#rrev</c> for a recipe revision, or <c>ref#rrev:package_id#prev</c> for a binary.</summary>
    public ConanCacheItem Item { get; }

    /// <summary>True for a recipe revision. Conan removes it with all its binaries.</summary>
    public bool IsRecipe => !Item.IsPackage;

    /// <summary>For a recipe revision, its binaries in the cache, for the size. Empty for a binary.</summary>
    public IReadOnlyList<ConanCacheItem> Packages { get; internal set; } = Array.Empty<ConanCacheItem>();

    /// <summary>True if an install of the open folder uses the item, so VsConan does not remove it.</summary>
    public bool Kept { get; internal set; }

    /// <summary>The entry of the recipe revision in Conan's package list, without its packages.</summary>
    internal JObject RevisionEntry { get; }

    /// <summary>For a binary, the entry of its package revision in Conan's package list.</summary>
    internal JObject? PackageEntry { get; }
}

/// <summary>
/// Finds the unused recipes and binaries from two dry runs of <c>conan remove --lru</c>, and makes
/// the package list that <c>conan remove --list</c> removes. The pattern <c>"*"</c> gives the recipe
/// revisions that are not used, and Conan removes them with all their binaries. The pattern
/// <c>"*:*"</c> gives the binaries that are not used, and Conan removes only the binaries.
/// </summary>
public static class ConanUnusedPackages
{
    private const string LocalCache = "Local Cache";

    /// <summary>
    /// The unused items. A binary of an unused recipe revision is not in the list, because the recipe
    /// revision contains it, unless an install of the open folder uses the recipe revision.
    /// </summary>
    /// <param name="recipesJson">The output of <c>conan remove "*" --lru=X --dry-run --format=json</c>.</param>
    /// <param name="binariesJson">The output of <c>conan remove "*:*" --lru=X --dry-run --format=json</c>.</param>
    /// <param name="allPackagesJson">The output of <c>conan list "*#*:*#*" --format=json</c>, for the binaries of each recipe revision, or null.</param>
    /// <param name="graphs">The install graphs of the open folder. Their packages are kept.</param>
    public static IReadOnlyList<ConanUnusedItem> Find(
        string recipesJson, string binariesJson, string? allPackagesJson, IEnumerable<InstallGraph> graphs)
    {
        var used = graphs
            .SelectMany(graph => graph.Packages)
            .Select(node => node.CacheItem)
            .Where(item => item is not null)
            .Select(item => item!)
            .ToList();
        bool RecipeUsed(ConanCacheItem recipe) =>
            used.Any(item => item.Reference == recipe.Reference && item.RecipeRevision == recipe.RecipeRevision);
        bool PackageUsed(ConanCacheItem package) =>
            used.Any(item => item.Reference == package.Reference && item.RecipeRevision == package.RecipeRevision
                && item.PackageId == package.PackageId && (item.PackageRevision is null || item.PackageRevision == package.PackageRevision));

        var all = allPackagesJson is null ? null : Origin(allPackagesJson);
        var result = new List<ConanUnusedItem>();
        foreach (var (reference, revision, entry) in RecipeRevisions(Origin(recipesJson)))
        {
            var item = new ConanUnusedItem(new ConanCacheItem(reference, revision), WithoutPackages(entry), null);
            item.Kept = RecipeUsed(item.Item);
            if (all is not null)
            {
                item.Packages = PackagesInList(all, reference, revision).Select(package => package.Item).ToList();
            }

            result.Add(item);
        }

        var removedRecipes = new HashSet<ConanCacheItem>(result.Where(item => !item.Kept).Select(item => item.Item));
        foreach (var (reference, revision, entry) in RecipeRevisions(Origin(binariesJson)))
        {
            if (removedRecipes.Contains(new ConanCacheItem(reference, revision))) continue;

            foreach (var (package, packageEntry) in PackageRevisions(entry, reference, revision))
            {
                result.Add(new ConanUnusedItem(package, WithoutPackages(entry), packageEntry) { Kept = PackageUsed(package) });
            }
        }

        return result;
    }

    /// <summary>
    /// The package list for <c>conan remove --list</c>. A recipe revision has no "packages" key, so
    /// Conan removes the recipe revision and all its binaries. A binary is under its recipe revision
    /// in "packages", so Conan removes only the binary. Kept items are not in the list.
    /// </summary>
    /// <exception cref="ArgumentException">There are no items to remove.</exception>
    public static string ToPackageList(IEnumerable<ConanUnusedItem> items)
    {
        var selected = items.Where(item => !item.Kept).ToList();
        var wholeRecipes = new HashSet<ConanCacheItem>(selected.Where(item => item.IsRecipe).Select(item => item.Item));
        var references = new JObject();
        foreach (var item in selected)
        {
            var revisionId = item.Item.RecipeRevision!;
            if (!item.IsRecipe && wholeRecipes.Contains(new ConanCacheItem(item.Item.Reference, revisionId)))
            {
                // Conan removes the binary with its recipe revision.
                continue;
            }

            if (references[item.Item.Reference] is not JObject recipe)
            {
                recipe = new JObject { ["revisions"] = new JObject() };
                references[item.Item.Reference] = recipe;
            }

            var revisions = (JObject)recipe["revisions"]!;
            if (item.IsRecipe)
            {
                revisions[revisionId] = (JObject)item.RevisionEntry.DeepClone();
                continue;
            }

            if (revisions[revisionId] is not JObject revision)
            {
                revision = (JObject)item.RevisionEntry.DeepClone();
                revisions[revisionId] = revision;
            }

            if (revision["packages"] is not JObject packages)
            {
                packages = new JObject();
                revision["packages"] = packages;
            }

            if (packages[item.Item.PackageId!] is not JObject package)
            {
                package = new JObject { ["revisions"] = new JObject() };
                packages[item.Item.PackageId!] = package;
            }

            ((JObject)package["revisions"]!)[item.Item.PackageRevision!] = (JObject)item.PackageEntry!.DeepClone();
        }

        if (references.Count == 0)
        {
            throw new ArgumentException("There are no items to remove.", nameof(items));
        }

        return new JObject { [LocalCache] = references }.ToString(Formatting.Indented);
    }

    private static IEnumerable<(string Reference, string Revision, JObject Entry)> RecipeRevisions(JObject origin)
    {
        foreach (var recipe in origin.Properties())
        {
            if (recipe.Value["revisions"] is not JObject revisions) continue;
            foreach (var revision in revisions.Properties())
            {
                if (revision.Value is JObject entry) yield return (recipe.Name, revision.Name, entry);
            }
        }
    }

    private static IEnumerable<(ConanCacheItem Item, JObject Entry)> PackagesInList(JObject origin, string reference, string revision) =>
        origin[reference]?["revisions"]?[revision] is JObject entry ? PackageRevisions(entry, reference, revision) : Enumerable.Empty<(ConanCacheItem, JObject)>();

    private static IEnumerable<(ConanCacheItem Item, JObject Entry)> PackageRevisions(JObject revisionEntry, string reference, string revision)
    {
        if (revisionEntry["packages"] is not JObject packages) yield break;
        foreach (var package in packages.Properties())
        {
            if (package.Value["revisions"] is not JObject revisions) continue;
            foreach (var packageRevision in revisions.Properties())
            {
                if (packageRevision.Value is JObject entry)
                {
                    yield return (new ConanCacheItem(reference, revision, package.Name, packageRevision.Name), entry);
                }
            }
        }
    }

    private static JObject WithoutPackages(JObject revisionEntry)
    {
        var copy = (JObject)revisionEntry.DeepClone();
        copy.Remove("packages");
        return copy;
    }

    private static JObject Origin(string json)
    {
        JObject root;
        try
        {
            root = JObject.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ConanListException($"Conan's package list is not valid JSON: {ex.Message}");
        }

        var origin = root[LocalCache] as JObject ?? root.Properties().FirstOrDefault()?.Value as JObject ?? new JObject();
        if (origin["error"] is JValue error)
        {
            throw new ConanListException((string?)error ?? "Conan reported an error.");
        }

        return origin;
    }
}
