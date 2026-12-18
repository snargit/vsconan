using System;
using System.IO;
using System.Linq;
using VsConan.Core;

namespace VsConan.Core.Tests;

public class InstallGraphTests
{
    // A reduced copy of the output of 'conan install --format=json' for samples/hello-app.
    private const string Json = """
        {
          "graph": {
            "nodes": {
              "0": {
                "ref": "conanfile", "id": "0", "recipe": "Consumer", "package_id": null, "prev": null, "rrev": null,
                "binary": null, "name": null, "version": null, "user": null, "channel": null,
                "label": "conanfile.txt", "context": "host", "package_type": "unknown",
                "settings": { "os": "Windows", "build_type": "Release" }, "options": {},
                "generators_folder": "C:\\src\\hello-app\\build\\generators",
                "dependencies": {
                  "1": { "ref": "greeting/0.1", "direct": true, "build": false, "test": false },
                  "3": { "ref": "b2/5.3.3", "direct": true, "build": true, "test": false },
                  "10": { "ref": "zlib/1.3.1", "direct": false, "build": false, "test": false }
                }
              },
              "10": {
                "ref": "zlib/1.3.1#b8bc2603263cf7eccbd6e17e66b0ed76", "id": "10", "recipe": "Downloaded",
                "package_id": "ae9eaf478e918e6470fe64a4d8d4d9552b0b3606", "prev": "4b4e8b8f",
                "rrev": "b8bc2603263cf7eccbd6e17e66b0ed76", "binary": "Download", "remote": "conancenter",
                "binary_remote": "conancenter", "name": "zlib", "version": "1.3.1", "user": null, "channel": null,
                "license": "Zlib", "url": "https://github.com/conan-io/conan-center-index", "context": "host",
                "package_type": "static-library", "settings": {}, "options": { "shared": "False", "fPIC": null },
                "dependencies": {}
              },
              "1": {
                "ref": "greeting/0.1@me/dev#f304002bdec9c206d779c487c2a70523", "id": "1", "recipe": "Cache",
                "package_id": "985d3495d5c13134b936cbd38ed8c0f3f799284f", "prev": "426167746440279808770faf6b1dc786",
                "rrev": "f304002bdec9c206d779c487c2a70523", "binary": "Build", "remote": null, "name": "greeting",
                "version": "0.1", "user": "me", "channel": "dev", "license": ["MIT", "Apache-2.0"],
                "description": "Tiny library.", "context": "host", "package_type": "static-library",
                "settings": { "os": "Windows", "compiler.version": 195 }, "options": { "shared": "False" },
                "dependencies": {
                  "10": { "ref": "zlib/1.3.1", "direct": true, "build": false, "test": false },
                  "2": { "ref": "b2/5.3.3", "direct": true, "build": true, "test": false }
                }
              },
              "2": {
                "ref": "b2/5.3.3#107c15377719889654eb9a162a673975", "id": "2", "recipe": "Cache",
                "package_id": "522dcea5982a3f8a5b624c16477e47195da2f84f", "prev": "d08e95c3", "rrev": "107c15377719889654eb9a162a673975",
                "binary": "Skip", "name": "b2", "version": "5.3.3", "context": "build", "package_type": "application",
                "settings": {}, "options": {}, "dependencies": {}
              },
              "3": {
                "ref": "b2/5.3.3#107c15377719889654eb9a162a673975", "id": "3", "recipe": "Cache",
                "package_id": "522dcea5982a3f8a5b624c16477e47195da2f84f", "prev": "d08e95c3", "rrev": "107c15377719889654eb9a162a673975",
                "binary": "Cache", "name": "b2", "version": "5.3.3", "context": "build", "package_type": "application",
                "settings": {}, "options": {}, "dependencies": {}
              }
            },
            "root": { "0": "None" }
          }
        }
        """;

    [Fact]
    public void Parse_ReadsTheNodesInConansOrder()
    {
        var graph = InstallGraph.Parse(Json)!;

        Assert.Equal(new[] { "0", "1", "2", "3", "10" }, graph.Nodes.Select(node => node.Id));
        Assert.Equal("conanfile.txt", graph.Root!.Reference);
        Assert.Equal(4, graph.Packages.Count());
    }

    [Fact]
    public void Parse_KeepsOnlyTheDirectRequirements()
    {
        var graph = InstallGraph.Parse(Json)!;

        var root = graph.Root!;
        Assert.Equal(new[] { "1", "3" }, root.Requires.Select(require => require.Node));
        Assert.False(root.Requires[0].Build);
        Assert.True(root.Requires[1].Build);
        Assert.Equal(new[] { "2", "10" }, graph.Find("1")!.Requires.Select(require => require.Node));
    }

    [Fact]
    public void Parse_ReadsThePackageValues()
    {
        var graph = InstallGraph.Parse(Json)!;

        var greeting = graph.Find("1")!;
        Assert.Equal("greeting/0.1@me/dev", greeting.Reference);
        Assert.Equal("f304002bdec9c206d779c487c2a70523", greeting.RecipeRevision);
        Assert.Equal("985d3495d5c13134b936cbd38ed8c0f3f799284f", greeting.PackageId);
        Assert.Equal("426167746440279808770faf6b1dc786", greeting.PackageRevision);
        Assert.Equal("Build", greeting.Binary);
        Assert.Equal("built", greeting.State);
        Assert.Equal("MIT, Apache-2.0", greeting.License);
        Assert.Equal("Tiny library.", greeting.Description);
        Assert.Equal("195", greeting.Settings["compiler.version"]);
        Assert.Equal("False", greeting.Options["shared"]);

        var zlib = graph.Find("10")!;
        Assert.Equal("conancenter", zlib.Remote);
        Assert.Equal("downloaded", zlib.State);
        Assert.False(zlib.Options.ContainsKey("fPIC"));
        Assert.Null(graph.Root!.PackageType);
    }

    [Fact]
    public void CacheItem_IsThePackageRevisionOrTheRecipeRevision()
    {
        var graph = InstallGraph.Parse(Json)!;

        Assert.Null(graph.Root!.CacheItem);
        Assert.Equal(
            "greeting/0.1@me/dev#f304002bdec9c206d779c487c2a70523:985d3495d5c13134b936cbd38ed8c0f3f799284f#426167746440279808770faf6b1dc786",
            graph.Find("1")!.CacheItem!.ToString());

        // Conan did not get the binary of a package that the install did not need.
        Assert.Equal("b2/5.3.3#107c15377719889654eb9a162a673975", graph.Find("2")!.CacheItem!.ToString());
        Assert.Null(new InstallGraphNode { Reference = "pkg/1.0", RecipeRevision = "abc", Binary = "EditableBuild" }.CacheItem);
    }

    [Fact]
    public void Parse_KeepsNoUrlsOrFolders()
    {
        var store = new InstallGraphStore();
        store.Profiles["default"] = new InstalledGraph { Graph = InstallGraph.Parse(Json)! };

        var text = Newtonsoft.Json.JsonConvert.SerializeObject(store);

        Assert.DoesNotContain("https://", text);
        Assert.DoesNotContain("generators", text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"graph\": {}}")]
    [InlineData("{\"graph\": {\"nodes\": {}}}")]
    public void Parse_GivesNullWithoutAGraph(string? json)
    {
        Assert.Null(InstallGraph.Parse(json));
    }

    [Fact]
    public void Remember_KeepsTheLastGoodGraphOfAProfileThatFailed()
    {
        var old = new InstalledGraph { Installed = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), Graph = Graph("old") };
        var previous = new InstallGraphStore();
        previous.Profiles["failed"] = old;
        previous.Profiles["installed"] = old;
        previous.Profiles["dropped"] = old;
        var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        var results = new[]
        {
            new ProfileInstallResult("installed", 0, null, graph: Graph("new")),
            new ProfileInstallResult("failed", 1, null, "error"),
            new ProfileInstallResult("noGraph", 0, null),
        };

        var store = InstallGraphStore.Remember(previous, new[] { "installed", "failed", "noGraph", "notYet" }, "default", results, now);

        Assert.Equal(new[] { "installed", "failed" }, store.Profiles.Keys);
        Assert.Equal("new", store.Profiles["installed"].Graph.Root!.Reference);
        Assert.Equal(now, store.Profiles["installed"].Installed);
        Assert.Equal("default", store.Profiles["installed"].BuildProfile);
        Assert.Same(old, store.Profiles["failed"]);
    }

    [Fact]
    public void Store_SavesAndLoads()
    {
        using var dir = new TempDirectory();
        var store = new InstallGraphStore();
        store.Profiles["debug"] = new InstalledGraph { BuildProfile = "default", Graph = InstallGraph.Parse(Json)! };

        store.Save(dir.Path);
        var loaded = InstallGraphStore.Load(dir.Path);

        Assert.Equal(InstallGraphStore.GetPath(dir.Path), Path.Combine(dir.Path, ".vs", "VsConan", "graphs.json"));
        var graph = loaded.Profiles["debug"].Graph;
        Assert.Equal(5, graph.Nodes.Count);
        Assert.Equal(new[] { "2", "10" }, graph.Find("1")!.Requires.Select(require => require.Node));
        Assert.True(graph.Find("1")!.Requires[0].Build);
    }

    [Fact]
    public void Store_IsEmptyWhenTheFileIsMissingOrDamaged()
    {
        using var dir = new TempDirectory();
        Assert.Empty(InstallGraphStore.Load(dir.Path).Profiles);

        Directory.CreateDirectory(Path.GetDirectoryName(InstallGraphStore.GetPath(dir.Path))!);
        File.WriteAllText(InstallGraphStore.GetPath(dir.Path), "{ damaged");
        Assert.Empty(InstallGraphStore.Load(dir.Path).Profiles);
    }

    private static InstallGraph Graph(string root) => new() { Nodes = { new InstallGraphNode { Id = "0", Reference = root } } };
}

public class ConanProfileInfoTests
{
    private const string Json = """
        {
          "host": {
            "settings": { "arch": "x86_64", "build_type": "Debug", "compiler.version": "195" },
            "package_settings": { "zlib/*": { "build_type": "Release" } },
            "options": { "*:shared": "True" },
            "tool_requires": { "*": ["b2/5.3.3", "ninja/1.12.1"] },
            "conf": {
              "tools.cmake.cmaketoolchain:generator": "Ninja",
              "tools.example:api_token": "abc123",
              "core.sources:download_urls": ["https://user:pa55@mirror.example.com/", "origin"]
            },
            "build_env": "MY_SECRET=abc123\nPATH+=(path)C:/tools\n"
          },
          "build": { "settings": { "arch": "x86_64" } }
        }
        """;

    [Fact]
    public void Parse_ReadsTheSectionsOfTheHostProfile()
    {
        var profile = ConanProfileInfo.Parse(Json)!;

        Assert.Equal(new[] { "arch", "build_type", "compiler.version" }, profile.Settings.Select(pair => pair.Key));
        Assert.Equal("zlib/*", profile.PackageSettings.Single().Key);
        Assert.Equal("build_type=Release", profile.PackageSettings.Single().Value);
        Assert.Equal("True", profile.Options.Single(pair => pair.Key == "*:shared").Value);
        Assert.Equal(new[] { "b2/5.3.3", "ninja/1.12.1" }, profile.ToolRequires.Select(pair => pair.Value));
        Assert.Equal("Ninja", profile.Conf.Single(pair => pair.Key == "tools.cmake.cmaketoolchain:generator").Value);
    }

    [Fact]
    public void Parse_HidesSecretsAndEnvironmentValues()
    {
        var profile = ConanProfileInfo.Parse(Json)!;

        Assert.Equal(ConanProfileInfo.Hidden, profile.Conf.Single(pair => pair.Key == "tools.example:api_token").Value);
        Assert.Equal(ConanProfileInfo.Hidden, profile.Conf.Single(pair => pair.Key == "core.sources:download_urls").Value);
        Assert.Equal(new[] { "MY_SECRET = (not shown)", "PATH = (not shown)" }, profile.Environment.Select(pair => pair.Value));
        var all = string.Join("\n", profile.Conf.Concat(profile.Environment).Select(pair => pair.Value));
        Assert.DoesNotContain("abc123", all);
        Assert.DoesNotContain("pa55", all);
    }

    [Fact]
    public void Parse_ReadsTheBuildContextOrGivesNull()
    {
        Assert.Equal("x86_64", ConanProfileInfo.Parse(Json, "build")!.Settings.Single().Value);
        Assert.Null(ConanProfileInfo.Parse("{}"));
        Assert.Null(ConanProfileInfo.Parse("not json"));
    }

    [Theory]
    [InlineData("tools.example:password", true)]
    [InlineData("user.my:auth_header", true)]
    [InlineData("tools.cmake.cmaketoolchain:generator", false)]
    [InlineData("tools.build:jobs", false)]
    public void IsSecret_MatchesNamesOfSecrets(string name, bool secret)
    {
        Assert.Equal(secret, ConanProfileInfo.IsSecret(name));
    }
}
