using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VsConan.Core;

namespace VsConan.Core.Tests;

/// <summary>Requires Conan 2 on PATH. Uses a throwaway Conan home (through a .conanrc) and no remote.</summary>
[Trait("Category", "Integration")]
public sealed class CacheMaintenanceIntegrationTests
{
    private const string Recipe = """
        from conan import ConanFile
        from conan.tools.files import save, copy
        import os

        class Pkg(ConanFile):
            version = "0.1"
            settings = "build_type"

            def source(self):
                save(self, os.path.join(self.source_folder, "src.txt"), "x" * 1000)

            def build(self):
                save(self, os.path.join(self.build_folder, "obj.txt"), "y" * 2000)

            def package(self):
                copy(self, "obj.txt", self.build_folder, self.package_folder)
        """;

    private static async Task RunAsync(TempDirectory dir, params string[] arguments)
    {
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var result = await ProcessRunner.RunAsync("conan", arguments, dir.Path, log.Enqueue, CancellationToken.None);
        Assert.True(result.ExitCode == 0, string.Join(Environment.NewLine, log) + result.StandardOutput);
    }

    private static async Task<ConanCli> CreateCacheAsync(TempDirectory dir)
    {
        dir.Write(".conanrc", "conan_home=" + Path.Combine(dir.Path, "home") + "\n");
        dir.Write(Path.Combine("home", "profiles", "default"), "[settings]\nos=Windows\narch=x86_64\nbuild_type=Release\n");
        dir.Write(Path.Combine("recipe", "conanfile.py"), Recipe);
        foreach (var name in new[] { "vsconan-lrua", "vsconan-lrub" })
        {
            await RunAsync(dir, "create", Path.Combine(dir.Path, "recipe"), "--name", name);
        }

        return new ConanCli("conan", dir.Path);
    }

    [Fact]
    public async Task StorageFolder_IsInTheHomeOrInTheConfiguration()
    {
        using var dir = new TempDirectory();
        dir.Write(".conanrc", "conan_home=" + Path.Combine(dir.Path, "home") + "\n");
        var cli = new ConanCli("conan", dir.Path);

        Assert.Equal(Path.Combine(dir.Path, "home", "p"), await cli.CacheStorageFolderAsync(null, CancellationToken.None));

        var storage = Path.Combine(dir.Path, "storage");
        dir.Write(Path.Combine("home", "global.conf"), "core.cache:storage_path=" + storage + "\n");
        Assert.Equal(storage, await cli.CacheStorageFolderAsync(null, CancellationToken.None));
    }

    [Fact]
    public async Task CleanCache_RemovesOnlyTheSelectedParts()
    {
        using var dir = new TempDirectory();
        var cli = await CreateCacheAsync(dir);
        var storage = await cli.CacheStorageFolderAsync(null, CancellationToken.None);
        var before = ConanCacheSizes.Measure(storage, DateTimeOffset.Now, CancellationToken.None);
        Assert.Equal(2000, before[ConanCacheCategory.Source]);
        // The build folders also have the files that Conan writes, for example conaninfo.txt.
        Assert.True(before[ConanCacheCategory.Build] >= 4000);

        await cli.CleanCacheAsync(ConanCacheCleanParts.Source | ConanCacheCleanParts.Temporary, null, CancellationToken.None);

        var after = ConanCacheSizes.Measure(storage, DateTimeOffset.Now, CancellationToken.None);
        Assert.Equal(0, after[ConanCacheCategory.Source]);
        Assert.Equal(0, after[ConanCacheCategory.Temporary]);
        Assert.Equal(before[ConanCacheCategory.Build], after[ConanCacheCategory.Build]);
        Assert.Equal(before[ConanCacheCategory.Packages], after[ConanCacheCategory.Packages]);
    }

    [Fact]
    public async Task FindUnused_AndRemoveList_RemoveOnlyTheUnusedPackages()
    {
        using var dir = new TempDirectory();
        var cli = await CreateCacheAsync(dir);

        // Conan records the time of use in whole seconds, and each Conan command takes approximately
        // a second. Use lrub after the time limit of lrua, and again before each search.
        await Task.Delay(TimeSpan.FromSeconds(10));
        await RunAsync(dir, "install", "--requires=vsconan-lrub/0.1");
        var age = new ConanLruAge("6 seconds", "6s");

        var unused = await cli.FindUnusedAsync(age, Array.Empty<InstallGraph>(), CancellationToken.None);

        var recipe = Assert.Single(unused);
        Assert.True(recipe.IsRecipe);
        Assert.Equal("vsconan-lrua/0.1", recipe.Item.Reference);
        Assert.Single(recipe.Packages);
        Assert.False(recipe.Kept);

        // An install graph of the open folder keeps lrua.
        var graph = new InstallGraph();
        graph.Nodes.Add(new InstallGraphNode { Id = "0", Reference = "conanfile.txt", Recipe = "Consumer" });
        var package = recipe.Packages[0];
        graph.Nodes.Add(new InstallGraphNode
        {
            Id = "1", Reference = package.Reference, RecipeRevision = package.RecipeRevision,
            PackageId = package.PackageId, PackageRevision = package.PackageRevision, Recipe = "Cache", Binary = "Cache",
        });
        await RunAsync(dir, "install", "--requires=vsconan-lrub/0.1");
        var kept = await cli.FindUnusedAsync(age, new[] { graph }, CancellationToken.None);
        Assert.Equal(new[] { recipe.Item, package }, kept.Select(item => item.Item));
        Assert.All(kept, item => Assert.True(item.Kept));

        var list = dir.Write("remove.json", ConanUnusedPackages.ToPackageList(unused));
        await cli.RemoveListAsync(list, null, CancellationToken.None);

        var references = await cli.ListReferencesAsync(CancellationToken.None);
        Assert.Equal(new[] { "vsconan-lrub/0.1" }, references.ToArray());
    }
}
