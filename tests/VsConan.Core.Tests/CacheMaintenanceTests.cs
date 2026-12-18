using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VsConan.Core;

namespace VsConan.Core.Tests;

public class ConanCacheSizesTests
{
    /// <summary>A storage folder with the layout of Conan 2: recipe, package and build folders, and the other files.</summary>
    private static TempDirectory CreateStorage()
    {
        var dir = new TempDirectory();
        void File(string name, int bytes) => dir.Write(name, new string('x', bytes));

        File("zlib123abc/e/conanfile.py", 10);
        File("zlib123abc/es/patch.diff", 5);
        File("zlib123abc/s/src.c", 100);
        File("zlib123abc/d/metadata/sign", 7);
        File("zlibpkgabc/p/lib.lib", 50);
        File("zlibpkgabc/d/conan_package.tgz", 20);
        File("b/greet123/b/obj.obj", 200);
        File("b/greet123/p/conanmanifest.txt", 3);
        File("b/greet123/p/conaninfo.txt", 4);
        File("b/greet123/f/lib.lib", 6);
        File("b/failed12/b/obj.obj", 300);
        File("t/tmp", 9);
        File("git_clones/repo/HEAD", 11);
        File("cache.sqlite3", 1000);
        return dir;
    }

    [Fact]
    public void Measure_GivesTheBytesOfEachType()
    {
        using var dir = CreateStorage();
        var measuredAt = new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.Zero);

        var sizes = ConanCacheSizes.Measure(dir.Path, measuredAt, CancellationToken.None);

        Assert.Equal(dir.Path, sizes.StorageFolder);
        Assert.Equal(measuredAt, sizes.MeasuredAt);
        Assert.Equal(63, sizes[ConanCacheCategory.Packages]);
        Assert.Equal(15, sizes[ConanCacheCategory.Recipes]);
        Assert.Equal(100, sizes[ConanCacheCategory.Source]);
        Assert.Equal(200, sizes[ConanCacheCategory.Build]);
        Assert.Equal(27, sizes[ConanCacheCategory.Download]);
        Assert.Equal(320, sizes[ConanCacheCategory.Temporary]);
        Assert.Equal(1000, sizes[ConanCacheCategory.Other]);
        Assert.Equal(1725, sizes.Total);
    }

    [Fact]
    public void Measure_RecordsEachItemFolderButNotUnfinishedBuilds()
    {
        using var dir = CreateStorage();

        var sizes = ConanCacheSizes.Measure(dir.Path, DateTimeOffset.Now, CancellationToken.None);

        Assert.Equal(3, sizes.ItemFolders.Count);
        Assert.Equal(122, sizes.ItemFolders[Path.Combine(dir.Path, "zlib123abc")]);
        Assert.Equal(70, sizes.ItemFolders[Path.Combine(dir.Path, "zlibpkgabc").ToUpperInvariant()]);
        Assert.Equal(213, sizes.ItemFolders[Path.Combine(dir.Path, "b", "greet123")]);
        Assert.False(sizes.ItemFolders.ContainsKey(Path.Combine(dir.Path, "b", "failed12")));
    }

    [Fact]
    public void Measure_GivesNoBytesForAMissingFolder()
    {
        using var dir = new TempDirectory();

        var sizes = ConanCacheSizes.Measure(Path.Combine(dir.Path, "missing"), DateTimeOffset.Now, CancellationToken.None);

        Assert.Equal(0, sizes.Total);
        Assert.Empty(sizes.ItemFolders);
    }

    [Fact]
    public void Measure_StopsWhenCancelled()
    {
        using var dir = CreateStorage();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => ConanCacheSizes.Measure(dir.Path, DateTimeOffset.Now, cancellation.Token));
    }

    [Fact]
    public void CleanableBytes_AddsTheSelectedParts()
    {
        using var dir = CreateStorage();
        var sizes = ConanCacheSizes.Measure(dir.Path, DateTimeOffset.Now, CancellationToken.None);

        Assert.Equal(420, sizes.CleanableBytes(ConanCacheCleanParts.Source | ConanCacheCleanParts.Temporary));
        Assert.Equal(647, sizes.CleanableBytes(
            ConanCacheCleanParts.Source | ConanCacheCleanParts.Temporary | ConanCacheCleanParts.Download | ConanCacheCleanParts.Build));
        Assert.Equal(0, sizes.CleanableBytes(ConanCacheCleanParts.None));
    }

    [Theory]
    [InlineData("p", ConanCacheCategory.Packages)]
    [InlineData("F", ConanCacheCategory.Packages)]
    [InlineData("e", ConanCacheCategory.Recipes)]
    [InlineData("es", ConanCacheCategory.Recipes)]
    [InlineData("s", ConanCacheCategory.Source)]
    [InlineData("b", ConanCacheCategory.Build)]
    [InlineData("d", ConanCacheCategory.Download)]
    [InlineData("conanfile.py", ConanCacheCategory.Other)]
    public void CategoryOf_UsesTheFolderName(string name, ConanCacheCategory expected) =>
        Assert.Equal(expected, ConanCacheSizes.CategoryOf(name));

    [Theory]
    [InlineData(0, "0 bytes")]
    [InlineData(512, "512 bytes")]
    [InlineData(1024, "1.0 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(20 * 1024 * 1024, "20 MB")]
    [InlineData(1395864371L, "1.3 GB")]
    public void Format_GivesASizeForPeople(long bytes, string expected) =>
        Assert.Equal(expected, ConanCacheSizes.Format(bytes, CultureInfo.InvariantCulture));

    [Fact]
    public void ItemFolderOf_GivesTheParentFolder()
    {
        var item = Path.Combine("L:", "conan", "cache", "b", "greet123");

        Assert.Equal(item, ConanCacheSizes.ItemFolderOf(Path.Combine(item, "p")));
        Assert.Equal(item, ConanCacheSizes.ItemFolderOf(Path.Combine(item, "p") + Path.DirectorySeparatorChar));
    }
}

public class ConanCacheMeterTests
{
    private static ConanCacheSizes Sizes(string folder, long source, DateTimeOffset measuredAt) =>
        new(folder, measuredAt, new Dictionary<ConanCacheCategory, long> { [ConanCacheCategory.Source] = source }, new Dictionary<string, long>());

    [Fact]
    public async Task MeasureAsync_GivesTheRunningMeasurement()
    {
        var calls = 0;
        var gate = new TaskCompletionSource<bool>();
        var meter = new ConanCacheMeter(CancellationToken.None, (folder, _) =>
        {
            Interlocked.Increment(ref calls);
            gate.Task.Wait();
            return Sizes(folder, 5, DateTimeOffset.Now);
        });

        var first = meter.MeasureAsync(@"C:\cache");
        var second = meter.MeasureAsync(@"c:\CACHE\");
        Assert.Same(first, second);
        Assert.True(meter.IsMeasuring(@"C:\cache"));

        gate.SetResult(true);
        var sizes = await first;

        Assert.Equal(1, calls);
        Assert.Equal(5, sizes[ConanCacheCategory.Source]);
        await WaitUntilAsync(() => !meter.IsMeasuring(@"C:\cache"));
        Assert.Same(sizes, meter.Latest(@"C:\cache"));
        Assert.True(meter.IsCurrent(@"C:\cache"));
    }

    [Fact]
    public async Task MeasureAsync_WithRestartStartsANewMeasurement()
    {
        var calls = 0;
        var meter = new ConanCacheMeter(CancellationToken.None, (folder, cancellationToken) =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                // The first measurement runs until the restart stops it.
                cancellationToken.WaitHandle.WaitOne();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return Sizes(folder, call, DateTimeOffset.Now);
        });

        var first = meter.MeasureAsync(@"C:\cache");
        await WaitUntilAsync(() => Volatile.Read(ref calls) == 1);
        var second = meter.MeasureAsync(@"C:\cache", restart: true);

        Assert.NotSame(first, second);
        Assert.Equal(2, (await second)[ConanCacheCategory.Source]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await WaitUntilAsync(() => !meter.IsMeasuring(@"C:\cache"));
        Assert.Equal(2, meter.Latest(@"C:\cache")![ConanCacheCategory.Source]);
    }

    [Fact]
    public async Task Invalidate_KeepsTheMeasurementButItIsNotCurrent()
    {
        var meter = new ConanCacheMeter(CancellationToken.None, (folder, _) => Sizes(folder, 1, DateTimeOffset.Now));
        Assert.False(meter.IsCurrent(@"C:\cache"));
        Assert.Null(meter.Latest(@"C:\cache"));

        await meter.MeasureAsync(@"C:\cache");
        await WaitUntilAsync(() => meter.IsCurrent(@"C:\cache"));
        meter.Invalidate(@"C:\cache");

        Assert.False(meter.IsCurrent(@"C:\cache"));
        Assert.NotNull(meter.Latest(@"C:\cache"));
    }

    [Fact]
    public async Task InvalidateAll_MakesEachMeasurementNotCurrent()
    {
        var meter = new ConanCacheMeter(CancellationToken.None, (folder, _) => Sizes(folder, 1, DateTimeOffset.Now));
        await meter.MeasureAsync(@"C:\cache");
        await meter.MeasureAsync(@"D:\cache");
        await WaitUntilAsync(() => meter.IsCurrent(@"C:\cache") && meter.IsCurrent(@"D:\cache"));

        meter.InvalidateAll();

        Assert.False(meter.IsCurrent(@"C:\cache"));
        Assert.False(meter.IsCurrent(@"D:\cache"));
        Assert.NotNull(meter.Latest(@"D:\cache"));
    }

    [Fact]
    public async Task MeasureIfOld_MeasuresOnlyWhenNecessary()
    {
        var now = new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.Zero);
        var calls = 0;
        var meter = new ConanCacheMeter(CancellationToken.None, (folder, _) =>
        {
            Interlocked.Increment(ref calls);
            return Sizes(folder, 1, now);
        });

        // No measurement.
        Assert.True(meter.MeasureIfOld(@"C:\cache", TimeSpan.FromHours(1), now));
        await WaitUntilAsync(() => meter.IsCurrent(@"C:\cache") && !meter.IsMeasuring(@"C:\cache"));
        Assert.Equal(1, calls);

        // A current measurement that is not old.
        Assert.False(meter.MeasureIfOld(@"C:\cache", TimeSpan.FromHours(1), now.AddMinutes(30)));
        Assert.Equal(1, calls);

        // An old measurement.
        Assert.True(meter.MeasureIfOld(@"C:\cache", TimeSpan.FromHours(1), now.AddHours(2)));
        await WaitUntilAsync(() => Volatile.Read(ref calls) == 2 && !meter.IsMeasuring(@"C:\cache"));

        // A measurement that is not current.
        meter.Invalidate(@"C:\cache");
        Assert.True(meter.MeasureIfOld(@"C:\cache", TimeSpan.FromHours(1), now));
        await WaitUntilAsync(() => Volatile.Read(ref calls) == 3 && !meter.IsMeasuring(@"C:\cache"));
    }

    [Fact]
    public async Task Changed_OccursWhenAMeasurementStartsAndFinishes()
    {
        var meter = new ConanCacheMeter(CancellationToken.None, (folder, _) => Sizes(folder, 1, DateTimeOffset.Now));
        var events = new List<string>();
        meter.Changed += folder => { lock (events) events.Add(folder); };

        await meter.MeasureAsync(@"C:\cache");
        await WaitUntilAsync(() => { lock (events) return events.Count == 2; });

        Assert.All(events, folder => Assert.Equal(@"C:\cache", folder));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }
}

public class ConanCacheCleanTests
{
    [Fact]
    public void Arguments_HaveAFlagForEachPart()
    {
        Assert.Equal(new[] { "cache", "clean", "--source", "--temp" },
            ConanCacheClean.Arguments(ConanCacheCleanParts.Source | ConanCacheCleanParts.Temporary));
        Assert.Equal(new[] { "cache", "clean", "--source", "--temp", "--download", "--build" },
            ConanCacheClean.Arguments(ConanCacheCleanParts.Build | ConanCacheCleanParts.Download | ConanCacheCleanParts.Temporary | ConanCacheCleanParts.Source));
        Assert.Equal(new[] { "cache", "clean", "--build" }, ConanCacheClean.Arguments(ConanCacheCleanParts.Build));
    }

    [Fact]
    public void Arguments_NeedAPart() =>
        Assert.Throws<ArgumentException>(() => ConanCacheClean.Arguments(ConanCacheCleanParts.None));

    [Fact]
    public void LruAge_UsesWeeksForMonths()
    {
        Assert.Equal(new[] { "2w", "4w", "13w", "26w" }, ConanLruAge.Choices.Select(age => age.Argument));
        Assert.Equal("4 weeks", ConanLruAge.Default.ToString());
        Assert.DoesNotContain(ConanLruAge.Choices, age => age.Argument.EndsWith("m", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{\"core.cache:storage_path\": \"L:\\\\conan\\\\cache\"}", @"L:\conan\cache")]
    [InlineData("{}", null)]
    [InlineData("{\"core.cache:storage_path\": \"\"}", null)]
    [InlineData("not json", null)]
    public void ParseStoragePath_ReadsTheConfValue(string json, string? expected) =>
        Assert.Equal(expected, ConanCli.ParseStoragePath(json));
}

public class ConanUnusedPackagesTests
{
    private const string Rrev = "4dfd6383e61e9893afd4426205ce3506";
    private const string Pid = "da39a3ee5e6b4b0d3255bfef95601890afd80709";
    private const string Prev = "408487f9ae39103d075a57c3a48327a2";
    private const string RrevB = "7352c0b273f7202959effa7442d60b18";
    private const string PrevB = "c7d0b8a1d6e44f1e9b3a5e8f2d1c0b9a";

    // The output of 'conan remove "*" --lru=1m --dry-run --format=json': the recipe revision of lrua is not used.
    private const string Recipes = $$"""
        { "Local Cache": { "lrua/1.0": { "revisions": { "{{Rrev}}": { "timestamp": 1797605546.046038 } } } } }
        """;

    // The output of 'conan remove "*:*" --lru=1m --dry-run --format=json': the binaries of lrua and lrub are not used.
    private const string Binaries = $$"""
        {
          "Local Cache": {
            "lrua/1.0": { "revisions": { "{{Rrev}}": { "timestamp": 1797605546.046038, "packages": {
              "{{Pid}}": { "revisions": { "{{Prev}}": { "timestamp": 1797605546.099137 } }, "info": { "timestamp": 1797605546.099137 } } } } } },
            "lrub/1.0": { "revisions": { "{{RrevB}}": { "timestamp": 1797605551.244076, "packages": {
              "{{Pid}}": { "revisions": { "{{PrevB}}": { "timestamp": 1797605551.3 } }, "info": {} } } } } }
          }
        }
        """;

    // The output of 'conan list "*#*:*#*" --format=json'.
    private const string All = $$"""
        {
          "Local Cache": {
            "lrua/1.0": { "revisions": { "{{Rrev}}": { "timestamp": 1797605546.046038, "packages": {
              "{{Pid}}": { "revisions": { "{{Prev}}": { "timestamp": 1797605546.099137 } }, "info": {} } } } } },
            "lrub/1.0": { "revisions": { "{{RrevB}}": { "timestamp": 1797605551.244076, "packages": {
              "{{Pid}}": { "revisions": { "{{PrevB}}": { "timestamp": 1797605551.3 } }, "info": {} } } } } }
          }
        }
        """;

    private static InstallGraph Graph(params InstallGraphNode[] packages)
    {
        var graph = new InstallGraph();
        graph.Nodes.Add(new InstallGraphNode { Id = "0", Reference = "conanfile.txt", Recipe = "Consumer" });
        graph.Nodes.AddRange(packages);
        return graph;
    }

    private static InstallGraphNode Node(string reference, string rrev, string pid, string prev) => new()
    {
        Id = "1", Reference = reference, RecipeRevision = rrev, PackageId = pid, PackageRevision = prev, Recipe = "Cache", Binary = "Cache",
    };

    [Fact]
    public void Find_GivesRecipesAndTheBinariesOfOtherRecipes()
    {
        var items = ConanUnusedPackages.Find(Recipes, Binaries, All, Array.Empty<InstallGraph>());

        Assert.Equal(new[] { $"lrua/1.0#{Rrev}", $"lrub/1.0#{RrevB}:{Pid}#{PrevB}" }, items.Select(item => item.Item.ToString()));
        Assert.True(items[0].IsRecipe);
        Assert.Equal(new[] { $"lrua/1.0#{Rrev}:{Pid}#{Prev}" }, items[0].Packages.Select(package => package.ToString()));
        Assert.False(items[1].IsRecipe);
        Assert.Empty(items[1].Packages);
        Assert.All(items, item => Assert.False(item.Kept));
    }

    [Fact]
    public void Find_KeepsThePackagesOfTheOpenFolder()
    {
        var graph = Graph(Node("lrua/1.0", Rrev, Pid, Prev), Node("lrub/1.0", RrevB, Pid, PrevB));

        var items = ConanUnusedPackages.Find(Recipes, Binaries, All, new[] { graph });

        // The recipe of lrua is kept, so its unused binaries are items, and the folder uses them too.
        Assert.Equal(
            new[] { $"lrua/1.0#{Rrev}", $"lrua/1.0#{Rrev}:{Pid}#{Prev}", $"lrub/1.0#{RrevB}:{Pid}#{PrevB}" },
            items.Select(item => item.Item.ToString()));
        Assert.All(items, item => Assert.True(item.Kept));
    }

    [Fact]
    public void Find_DoesNotKeepOtherPackageRevisions()
    {
        var graph = Graph(Node("lrub/1.0", RrevB, Pid, "0000000000000000000000000000000a"));

        var items = ConanUnusedPackages.Find(Recipes, Binaries, null, new[] { graph });

        Assert.All(items, item => Assert.False(item.Kept));
        Assert.Empty(items[0].Packages);
    }

    [Fact]
    public void Find_ReportsConansError() =>
        Assert.Throws<ConanListException>(() =>
            ConanUnusedPackages.Find("{\"Local Cache\": {\"error\": \"Bad pattern\"}}", "{}", null, Array.Empty<InstallGraph>()));

    [Fact]
    public void ToPackageList_RemovesRecipesWholeAndBinariesAlone()
    {
        var items = ConanUnusedPackages.Find(Recipes, Binaries, All, Array.Empty<InstallGraph>());

        var list = JObject.Parse(ConanUnusedPackages.ToPackageList(items));

        var cache = (JObject)list["Local Cache"]!;
        Assert.Equal(new[] { "lrua/1.0", "lrub/1.0" }, cache.Properties().Select(property => property.Name));
        var recipe = (JObject)cache["lrua/1.0"]!["revisions"]![Rrev]!;
        Assert.Null(recipe["packages"]);
        Assert.Equal(1797605546.046038, (double)recipe["timestamp"]!);
        var binary = cache["lrub/1.0"]!["revisions"]![RrevB]!["packages"]![Pid]!["revisions"]![PrevB];
        Assert.NotNull(binary);
    }

    [Fact]
    public void ToPackageList_LeavesOutKeptItemsAndBinariesOfRemovedRecipes()
    {
        var graph = Graph(Node("lrub/1.0", RrevB, Pid, PrevB));
        var items = ConanUnusedPackages.Find(Recipes, Binaries, All, new[] { graph }).ToList();
        // A binary of lrua, as if the user selected it with its recipe.
        items.Add(ConanUnusedPackages.Find("{}", Binaries, null, Array.Empty<InstallGraph>())[0]);

        var list = JObject.Parse(ConanUnusedPackages.ToPackageList(items));

        var cache = (JObject)list["Local Cache"]!;
        Assert.Equal(new[] { "lrua/1.0" }, cache.Properties().Select(property => property.Name));
        Assert.Null(cache["lrua/1.0"]!["revisions"]![Rrev]!["packages"]);
    }

    [Fact]
    public void ToPackageList_NeedsAnItemToRemove()
    {
        var graph = Graph(Node("lrua/1.0", Rrev, Pid, Prev), Node("lrub/1.0", RrevB, Pid, PrevB));
        var items = ConanUnusedPackages.Find(Recipes, Binaries, All, new[] { graph });

        Assert.Throws<ArgumentException>(() => ConanUnusedPackages.ToPackageList(items));
        Assert.Throws<ArgumentException>(() => ConanUnusedPackages.ToPackageList(Array.Empty<ConanUnusedItem>()));
    }
}

public class CacheStatusTests
{
    [Fact]
    public async Task From_StartsAMeasurementAndGivesTheLastSizes()
    {
        var now = DateTimeOffset.Now;
        var meter = new ConanCacheMeter(CancellationToken.None, (folder, _) => new ConanCacheSizes(folder, now,
            new Dictionary<ConanCacheCategory, long>
            {
                [ConanCacheCategory.Source] = 1, [ConanCacheCategory.Build] = 2, [ConanCacheCategory.Temporary] = 4,
                [ConanCacheCategory.Download] = 8, [ConanCacheCategory.Packages] = 16,
            },
            new Dictionary<string, long>()));

        var first = CacheStatus.From(meter, @"C:\cache", now);
        Assert.True(first.Measuring);
        await meter.MeasureAsync(@"C:\cache");
        for (var i = 0; i < 500 && meter.IsMeasuring(@"C:\cache"); i++) await Task.Delay(10);

        var second = CacheStatus.From(meter, @"C:\cache", now);

        Assert.False(second.Measuring);
        Assert.Equal(now, second.MeasuredAt);
        Assert.Equal(31, second.Bytes!.Total);
        Assert.Equal(7, second.Bytes.Cleanable);
        Assert.Equal(8, second.Bytes.Download);
    }

    [Fact]
    public void LargeCacheHint_TellsTheCallerNotToClean()
    {
        var hint = CallerHints.LargeCache(3L * 1024 * 1024 * 1024);

        Assert.Contains("3.0 GB", hint);
        Assert.Contains("Do not clean the cache or remove packages yourself.", hint);
    }
}
