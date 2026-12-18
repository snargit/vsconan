using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VsConan.Core;

namespace VsConan.Core.Tests;

public class ConanCacheItemTests
{
    private const string Rrev = "a8aaa8826ad8d3704f43508f19c4894e";
    private const string Pid = "985d3495d5c13134b936cbd38ed8c0f3f799284f";
    private const string Prev = "5fc5fb6f5c2f9bd7e13eed6e74223418";

    [Fact]
    public void ToString_GivesConansReferenceForm()
    {
        Assert.Equal("greeting/0.1", new ConanCacheItem("greeting/0.1").ToString());
        Assert.Equal($"greeting/0.1#{Rrev}", new ConanCacheItem("greeting/0.1", Rrev).ToString());
        Assert.Equal($"greeting/0.1@me/dev#{Rrev}:{Pid}#{Prev}", new ConanCacheItem("greeting/0.1@me/dev", Rrev, Pid, Prev).ToString());
    }

    [Fact]
    public void Name_IsThePartBeforeTheSlash()
    {
        Assert.Equal("greeting", new ConanCacheItem("greeting/0.1@me/dev").Name);
    }

    [Fact]
    public void Constructor_RejectsAPackageWithoutARecipeRevision()
    {
        Assert.Throws<ArgumentException>(() => new ConanCacheItem("greeting/0.1", null, Pid));
        Assert.Throws<ArgumentException>(() => new ConanCacheItem("greeting/0.1", Rrev, null, Prev));
    }

    [Fact]
    public void Contains_IsTrueForTheItemAndItsDescendants()
    {
        var recipe = new ConanCacheItem("greeting/0.1");
        var revision = recipe.WithRecipeRevision(Rrev);
        var package = revision.WithPackageId(Pid);

        Assert.True(recipe.Contains(recipe));
        Assert.True(recipe.Contains(package.WithPackageRevision(Prev)));
        Assert.True(revision.Contains(package));
        Assert.False(package.Contains(revision));
        Assert.False(revision.Contains(recipe.WithRecipeRevision("other")));
        Assert.False(recipe.Contains(new ConanCacheItem("greeting/0.2")));
        Assert.False(recipe.Contains(new ConanCacheItem("greeting/0.1@me/dev")));
    }

    [Fact]
    public void WithoutContained_DropsDuplicatesAndItemsInsideOthers()
    {
        var recipe = new ConanCacheItem("greeting/0.1");
        var package = recipe.WithRecipeRevision(Rrev).WithPackageId(Pid);
        var other = new ConanCacheItem("fmt/11.0.2");

        var items = ConanCacheItem.WithoutContained(new[] { package, other, recipe, other });

        Assert.Equal(new[] { other, recipe }, items);
    }
}

public class ConanPackageListTests
{
    private const string Rrev = "a8aaa8826ad8d3704f43508f19c4894e";
    private const string Pid = "985d3495d5c13134b936cbd38ed8c0f3f799284f";

    // As written by Conan 2.35: conan list "greeting/0.1#*:*#*" --format=json
    private const string FullList = """
        {
            "Local Cache": {
                "greeting/0.1": {
                    "revisions": {
                        "a8aaa8826ad8d3704f43508f19c4894e": {
                            "timestamp": 1791962724.1728308,
                            "packages": {
                                "985d3495d5c13134b936cbd38ed8c0f3f799284f": {
                                    "revisions": {
                                        "5fc5fb6f5c2f9bd7e13eed6e74223418": { "timestamp": 1791962747.6123235 },
                                        "0ba8627bd47edc3a501e8f0eb9a79e5e": { "timestamp": 1797586762.5962782 }
                                    },
                                    "info": {
                                        "settings": {
                                            "arch": "x86_64",
                                            "build_type": "Release",
                                            "compiler": "msvc",
                                            "compiler.cppstd": "20",
                                            "compiler.version": "195",
                                            "os": "Windows"
                                        },
                                        "options": { "shared": "True" },
                                        "requires": [ "zlib/1.3.1#b8bc2603263cf7eccbd6e17e66b0ed76:0d6dd492a7d31822b2f2686ec67bbaef586416a3" ]
                                    }
                                },
                                "da39a3ee5e6b4b0d3255bfef95601890afd80709": { "info": {} }
                            }
                        },
                        "f304002bdec9c206d779c487c2a70523": { "timestamp": 1796670028.6200395 }
                    }
                }
            }
        }
        """;

    [Fact]
    public void ParseReferences_KeepsConansOrder()
    {
        const string json = """
            { "Local Cache": { "b2/5.3.3": {}, "boost/1.86.0": {}, "boost/1.89.0": {}, "pkg/0.1@me/dev": {} } }
            """;

        Assert.Equal(new[] { "b2/5.3.3", "boost/1.86.0", "boost/1.89.0", "pkg/0.1@me/dev" }, ConanPackageList.ParseReferences(json));
    }

    [Fact]
    public void ParseReferences_OfAnEmptyCacheIsEmpty()
    {
        Assert.Empty(ConanPackageList.ParseReferences("""{ "Local Cache": {} }"""));
    }

    [Fact]
    public void Parse_ThrowsTheErrorThatConanPutsInTheList()
    {
        // For a pattern that is not valid, Conan exits with 0 and puts the error in the list.
        const string json = """{ "Local Cache": { "error": "Recipe 'bad pattern' not found" } }""";

        var ex = Assert.Throws<ConanListException>(() => ConanPackageList.ParseRecipeRevisions(json, "bad pattern"));
        Assert.Equal("Recipe 'bad pattern' not found", ex.Message);
    }

    [Fact]
    public void Parse_ThrowsForOutputThatIsNotJson()
    {
        Assert.Throws<ConanListException>(() => ConanPackageList.ParseReferences("ERROR: something"));
    }

    [Fact]
    public void ParseRecipeRevisions_GivesTheLatestFirst()
    {
        var revisions = ConanPackageList.ParseRecipeRevisions(FullList, "greeting/0.1");

        Assert.Equal(new[] { "f304002bdec9c206d779c487c2a70523", Rrev }, revisions.Select(revision => revision.Id));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1791962724173), revisions[1].Timestamp);
    }

    [Fact]
    public void ParsePackages_ReadsSettingsOptionsAndRequires()
    {
        var packages = ConanPackageList.ParsePackages(FullList, new ConanCacheItem("greeting/0.1", Rrev));

        Assert.Equal(2, packages.Count);
        var package = packages[0];
        Assert.Equal(Pid, package.PackageId);
        Assert.Contains(package.Settings, setting => setting.Key == "compiler.cppstd" && setting.Value == "20");
        Assert.Equal("True", Assert.Single(package.Options).Value);
        Assert.StartsWith("zlib/1.3.1#", Assert.Single(package.Requires));
        Assert.Equal("Windows x86_64 msvc 195 Release shared", package.Summary);

        // A package whose ID ignores everything (package_id() clears the information).
        Assert.Empty(packages[1].Settings);
        Assert.Equal("no settings", packages[1].Summary);
    }

    [Fact]
    public void ParsePackages_OfARevisionWithNoBinariesIsEmpty()
    {
        Assert.Empty(ConanPackageList.ParsePackages(FullList, new ConanCacheItem("greeting/0.1", "f304002bdec9c206d779c487c2a70523")));
    }

    [Fact]
    public void ParsePackageRevisions_GivesTheLatestFirst()
    {
        var package = new ConanCacheItem("greeting/0.1", Rrev, Pid);

        var revisions = ConanPackageList.ParsePackageRevisions(FullList, package);

        Assert.Equal(new[] { "0ba8627bd47edc3a501e8f0eb9a79e5e", "5fc5fb6f5c2f9bd7e13eed6e74223418" }, revisions.Select(revision => revision.Id));
    }

    [Fact]
    public void GroupByName_KeepsTheOrderOfNamesAndReferences()
    {
        var groups = ConanPackageList.GroupByName(new[] { "boost/1.86.0", "boost/1.89.0", "fmt/11.0.2", "pkg/0.1@me/dev" });

        Assert.Equal(new[] { "boost", "fmt", "pkg" }, groups.Select(group => group.Key));
        Assert.Equal(new[] { "boost/1.86.0", "boost/1.89.0" }, groups[0].Value);
    }

    [Theory]
    [InlineData("boost/1.89.0", null, true)]
    [InlineData("boost/1.89.0", "", true)]
    [InlineData("boost/1.89.0", "OST", true)]
    [InlineData("boost/1.89.0", "1.89", true)]
    [InlineData("boost/1.89.0", "fmt", false)]
    [InlineData("boost/1.89.0", "boost/*", true)]
    [InlineData("boost/1.89.0", "b*", true)]
    [InlineData("boost/1.89.0", "*/1.8?.0", true)]
    [InlineData("boost/1.89.0", "oost*", false)]
    [InlineData("pkg/0.1@me/dev", "*@me/*", true)]
    public void Matches_TextAnywhereOrAWildcardPattern(string reference, string? search, bool expected)
    {
        Assert.Equal(expected, ConanPackageList.Matches(reference, search));
    }
}

/// <summary>Runs the real Conan against the default cache, with a package that only these tests use.</summary>
[Trait("Category", "Integration")]
public class ConanCacheIntegrationTests
{
    [Fact]
    public async Task ListsFindsTheFoldersOfAndRemovesAPackage()
    {
        using var dir = new TempDirectory();
        dir.Write("conanfile.py", """
            from conan import ConanFile

            class Pkg(ConanFile):
                name = "vsconan-cachetest"
                version = "0.1"
                settings = "build_type"
                package_type = "header-library"
            """);
        var cli = new ConanCli("conan", dir.Path);
        var create = await ProcessRunner.RunAsync(
            "conan", new[] { "create", dir.Path, "--user", "me", "--channel", "dev", "-s", "build_type=Debug" }, dir.Path, null, CancellationToken.None);
        Assert.Equal(0, create.ExitCode);
        try
        {
            const string reference = "vsconan-cachetest/0.1@me/dev";
            Assert.Contains(reference, await cli.ListReferencesAsync(CancellationToken.None));

            var revision = Assert.Single(await cli.ListRecipeRevisionsAsync(reference, CancellationToken.None));
            Assert.NotNull(revision.Timestamp);
            var recipeRevision = new ConanCacheItem(reference, revision.Id);

            var package = Assert.Single(await cli.ListPackagesAsync(recipeRevision, CancellationToken.None));
            Assert.Equal("Debug", Assert.Single(package.Settings).Value);
            var packageItem = recipeRevision.WithPackageId(package.PackageId);
            var packageRevision = Assert.Single(await cli.ListPackageRevisionsAsync(packageItem, CancellationToken.None));

            Assert.True(File.Exists(Path.Combine(await cli.CachePathAsync(recipeRevision, null, CancellationToken.None), "conanfile.py")));
            Assert.True(Directory.Exists(await cli.CachePathAsync(packageItem.WithPackageRevision(packageRevision.Id), null, CancellationToken.None)));

            await cli.RemoveAsync(packageItem, null, CancellationToken.None);
            Assert.Empty(await cli.ListPackagesAsync(recipeRevision, CancellationToken.None));

            await cli.RemoveAsync(new ConanCacheItem(reference), null, CancellationToken.None);
            Assert.DoesNotContain(reference, await cli.ListReferencesAsync(CancellationToken.None));
            // Conan lists a reference that is not in the cache as empty, not as an error.
            Assert.Empty(await cli.ListRecipeRevisionsAsync(reference, CancellationToken.None));
        }
        finally
        {
            await ProcessRunner.RunAsync("conan", new[] { "remove", "vsconan-cachetest/*", "-c" }, dir.Path, null, CancellationToken.None);
        }
    }

    [Fact]
    public async Task CachePath_ThrowsWithConansErrorForAnInvalidFolder()
    {
        using var dir = new TempDirectory();
        var cli = new ConanCli("conan", dir.Path);

        // 'build' needs a package reference.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => cli.CachePathAsync(new ConanCacheItem("vsconan-nosuch/0.1"), "build", CancellationToken.None));
        Assert.Contains("ERROR", ex.Message);
    }
}
