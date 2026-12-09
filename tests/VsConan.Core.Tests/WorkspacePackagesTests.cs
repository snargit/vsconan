using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VsConan.Core;

namespace VsConan.Core.Tests;

/// <summary>A Conan workspace with no root CMakeLists.txt: each package is its own CMake project.</summary>
internal static class WorkspacePackagesFixture
{
    /// <summary>Writes the workspace; liba requires <paramref name="externalRequire"/>, if any, and app requires liba.</summary>
    public static ConanProject Create(TempDirectory dir, string? externalRequire = null)
    {
        dir.Write("conanws.yml", WorkspaceFixture.ConanwsYml);
        foreach (var (name, require) in new[] { ("liba", externalRequire), ("app", "liba/0.1") })
        {
            dir.Write(Path.Combine(name, "conanfile.py"), Package(name, require));
            dir.Write(Path.Combine(name, "CMakeLists.txt"), $"cmake_minimum_required(VERSION 3.25)\nproject({name} CXX)\n");
        }

        return ConanProject.Find(dir.Path)!;
    }

    public static string Package(string name, string? require) => $$"""
        from conan import ConanFile
        from conan.tools.cmake import cmake_layout


        class Package(ConanFile):
            name = "{{name}}"
            version = "0.1"
            settings = "os", "compiler", "build_type", "arch"
            generators = "CMakeToolchain", "CMakeDeps"
        {{(require is null ? string.Empty : $"    requires = \"{require}\"\n")}}
            def layout(self):
                cmake_layout(self)
        """;
}

public class WorkspacePackagesTests
{
    [Theory]
    [InlineData("conanws.yml")]
    [InlineData("conanws.py")]
    public void Find_RecognisesAWorkspaceWithoutARootCMakeListsAsBuildingEachPackage(string workspaceFile)
    {
        using var dir = new TempDirectory();
        dir.Write(workspaceFile);
        dir.Write(Path.Combine("liba", "CMakeLists.txt"));

        var project = ConanProject.Find(dir.Path)!;

        Assert.True(ConanProject.IsConanCMakeProject(dir.Path));
        Assert.Equal(ConanProjectKind.WorkspacePackages, project.Kind);
        Assert.True(project.IsWorkspace);
        Assert.True(project.BuildsPackagesSeparately);
        Assert.EndsWith(workspaceFile, project.ConanfilePath);
        // Each package has its own conanfile and layout: nothing to say about a root one.
        Assert.True(project.HasRootConanfile);
        Assert.True(project.UsesCmakeLayout);
        Assert.Null(CallerHints.Layout(project));
    }

    [Fact]
    public void Find_StillNeedsACMakeListsForAConanfile()
    {
        using var dir = new TempDirectory();
        dir.Write("conanfile.txt", "[requires]\n");

        Assert.Null(ConanProject.Find(dir.Path));
    }

    [Fact]
    public void BuildArguments_InstallsEachPackageFromTheWorkspaceFolder()
    {
        var args = new ConanInstallRequest(@"C:\src\ws", "msvc-debug", "default") { Kind = ConanProjectKind.WorkspacePackages }.BuildArguments();

        // 'conan workspace install' has no --format: the presets come from its log.
        Assert.Equal(
            new[]
            {
                "workspace", "install",
                "-pr:h", "msvc-debug",
                "-pr:b", "default",
                "-c", "tools.cmake.cmake_layout:build_folder_vars=['const.msvc-debug']",
                "-c", "tools.cmake.cmaketoolchain:generator=Ninja",
                "-c", "tools.cmake.cmaketoolchain:user_presets=",
                "--build=missing",
            },
            args);
    }

    [Theory]
    [InlineData(@"Generators folder: C:\ws\liba\build\default\Release\generators", @"C:\ws\liba\build\default\Release\generators")]
    [InlineData("  \u001b[32mGenerators folder: C:\\ws\\app\\gen\u001b[0m  ", @"C:\ws\app\gen")]
    [InlineData(@"conanfile.py (liba/0.1): Generators folder: C:\ws\liba\gen", @"C:\ws\liba\gen")]
    [InlineData("Generators folder:", null)]
    [InlineData(@"conanfile.py (liba/0.1): Writing generators to C:\ws\liba\gen", null)]
    [InlineData(@"conanfile.py: Generator 'CMakeToolchain' calling 'generate()'", null)]
    public void ParseGeneratorsFolderLine_ReadsTheFolderConanLogs(string line, string? expected)
    {
        Assert.Equal(expected, ConanCli.ParseGeneratorsFolderLine(line));
    }

    [Fact]
    public void OwningPackage_IsTheInnermostPackageFolderTheFileIsIn()
    {
        var root = Path.Combine(Path.GetTempPath(), "ws");
        var liba = Path.Combine(root, "liba");
        var nested = Path.Combine(root, "liba", "tools");
        var packages = new[] { liba, nested, Path.Combine(root, "lib") };

        Assert.Equal(liba, DependencySync.OwningPackage(Path.Combine(liba, "build", "generators", "CMakePresets.json"), packages));
        Assert.Equal(nested, DependencySync.OwningPackage(Path.Combine(nested, "build", "CMakePresets.json"), packages));
        // 'libab' isn't in 'lib' (or 'liba').
        Assert.Null(DependencySync.OwningPackage(Path.Combine(root, "libab", "CMakePresets.json"), packages));
        Assert.Null(DependencySync.OwningPackage(Path.Combine(root, "CMakePresets.json"), packages));
    }

    [Fact]
    public void Fingerprint_ChangesWhenTheRootCMakeListsComesOrGoes()
    {
        using var dir = new TempDirectory();
        var perPackage = WorkspacePackagesFixture.Create(dir);
        var settings = new VsConanSettings { HostProfiles = { "default" } };
        var resolved = new ResolvedConanInputs("/conan-home", new[] { "{}" }, new[] { Path.Combine(dir.Path, "liba") });
        var before = InstallFingerprint.Compute(perPackage, settings, resolved);

        dir.Write("CMakeLists.txt");
        var oneProject = ConanProject.Find(dir.Path)!;

        Assert.Equal(ConanProjectKind.Workspace, oneProject.Kind);
        Assert.NotEqual(before, InstallFingerprint.Compute(oneProject, settings, resolved));
    }

    [Fact]
    public void PresetFolders_AreThePackagesFromTheLastInstall()
    {
        using var dir = new TempDirectory();
        var project = WorkspacePackagesFixture.Create(dir);
        Assert.Empty(DependencySync.PresetFolders(project));

        new VsConanState { PackagePresets = new List<string> { "liba", "app" } }.Save(dir.Path);
        var liba = Path.Combine(dir.Path, "liba");
        var app = Path.Combine(dir.Path, "app");
        Assert.Equal(new[] { liba, app }, DependencySync.PresetFolders(project));

        // Each package's presets, every name once: the profiles name them the same in each package.
        foreach (var folder in new[] { liba, app })
        {
            var presets = Path.Combine(folder, "build", "generators", "CMakePresets.json");
            Directory.CreateDirectory(Path.GetDirectoryName(presets)!);
            File.WriteAllText(presets, """{ "version": 3, "configurePresets": [ { "name": "conan-default-release" } ] }""");
            UserPresetsFile.Write(folder, new[] { presets });
        }

        Assert.Equal(new[] { "conan-default-release" }, DependencySync.CurrentConfigurePresetNames(project));

        // Built as one CMake project, the presets are the root's, whatever the packages had before.
        dir.Write("CMakeLists.txt");
        Assert.Equal(new[] { dir.Path }, DependencySync.PresetFolders(ConanProject.Find(dir.Path)!));
    }
}

public class CMakeSourceDirectoriesTests
{
    [Fact]
    public void Write_ListsThePackagesRelativeToTheRoot_AndKeepsTheOtherSettings()
    {
        using var dir = new TempDirectory();
        var gate = new CMakeGate(dir.Path);
        gate.Close();

        Assert.True(CMakeSourceDirectories.Write(dir.Path, new[] { Path.Combine(dir.Path, "liba"), Path.Combine(dir.Path, "nested", "app") }));

        var settings = CMakeGate.ReadSettings(dir.Path);
        Assert.Equal(new[] { "liba", "nested/app" }, settings["sourceDirectory"]!.ToObject<string[]>());
        Assert.False(gate.IsCMakeEnabled);
        Assert.Equal(new[] { Path.Combine(dir.Path, "liba"), Path.Combine(dir.Path, "nested", "app") }, CMakeSourceDirectories.Read(dir.Path));

        // The gate keeps the list too.
        gate.Open();
        Assert.Equal(2, CMakeGate.ReadSettings(dir.Path)["sourceDirectory"]!.Count());
    }

    [Fact]
    public void Write_ReplacesItsOwnList_AndClearRemovesIt()
    {
        using var dir = new TempDirectory();
        CMakeSourceDirectories.Write(dir.Path, new[] { Path.Combine(dir.Path, "liba") });

        Assert.True(CMakeSourceDirectories.Write(dir.Path, new[] { Path.Combine(dir.Path, "liba"), Path.Combine(dir.Path, "app") }));
        Assert.Equal(new[] { "liba", "app" }, VsConanState.Load(dir.Path).SourceDirectories);

        CMakeSourceDirectories.Clear(dir.Path);
        Assert.Null(CMakeGate.ReadSettings(dir.Path)["sourceDirectory"]);
        Assert.Null(VsConanState.Load(dir.Path).SourceDirectories);

        // No packages with a CMakeLists.txt: nothing for VS to load, so no list.
        CMakeSourceDirectories.Write(dir.Path, new[] { Path.Combine(dir.Path, "liba") });
        Assert.True(CMakeSourceDirectories.Write(dir.Path, Array.Empty<string>()));
        Assert.Null(CMakeGate.ReadSettings(dir.Path)["sourceDirectory"]);
    }

    [Fact]
    public void Write_LeavesTheUsersOwnList()
    {
        using var dir = new TempDirectory();
        CMakeGate.WriteSettings(dir.Path, new JObject { ["sourceDirectory"] = new JArray("mine") });

        Assert.False(CMakeSourceDirectories.Write(dir.Path, new[] { Path.Combine(dir.Path, "liba") }));
        CMakeSourceDirectories.Clear(dir.Path);

        Assert.Equal(new[] { "mine" }, CMakeGate.ReadSettings(dir.Path)["sourceDirectory"]!.ToObject<string[]>());
        Assert.Null(VsConanState.Load(dir.Path).SourceDirectories);
    }

    [Fact]
    public void Clear_LeavesAListTheUserChangedSinceVsConanWroteIt()
    {
        using var dir = new TempDirectory();
        CMakeSourceDirectories.Write(dir.Path, new[] { Path.Combine(dir.Path, "liba") });
        var settings = CMakeGate.ReadSettings(dir.Path);
        settings["sourceDirectory"] = new JArray("liba", "tools");
        CMakeGate.WriteSettings(dir.Path, settings);

        Assert.False(CMakeSourceDirectories.Write(dir.Path, new[] { Path.Combine(dir.Path, "app") }));
        CMakeSourceDirectories.Clear(dir.Path);

        Assert.Equal(new[] { "liba", "tools" }, CMakeGate.ReadSettings(dir.Path)["sourceDirectory"]!.ToObject<string[]>());
    }
}

/// <summary>Requires Conan 2.35 or later on PATH with a 'default' profile. Uses no remote packages.</summary>
[Trait("Category", "Integration")]
public class WorkspacePackagesIntegrationTests
{
    [Fact]
    public async Task RunAsync_InstallsEachPackageAndHasVisualStudioLoadThem()
    {
        using var ws = new TempDirectory();
        var project = WorkspacePackagesFixture.Create(ws);
        // A package with no CMakeLists.txt still gets presets, but isn't a CMake project for VS.
        File.Delete(Path.Combine(ws.Path, "liba", "CMakeLists.txt"));
        var settings = new VsConanSettings { HostProfiles = { "default" } };
        settings.Save(ws.Path);
        var cli = new ConanCli("conan", ws.Path);
        var output = new List<string>();
        var sync = new DependencySync(cli);
        var gate = new CMakeGate(ws.Path);
        gate.Close();

        var result = await sync.RunAsync(project, settings, force: false, line => { lock (output) { output.Add(line); } }, CancellationToken.None);

        Assert.True(result.Outcome == SyncOutcome.Installed, string.Join("\n", output));
        Assert.Contains(output, line => line.Contains("conan workspace install: profile 'default'"));
        var liba = Path.Combine(ws.Path, "liba");
        var app = Path.Combine(ws.Path, "app");

        // Dependencies first, each with its own presets, and none at the root.
        Assert.Equal(new[] { "liba", "app" }, VsConanState.Load(ws.Path).PackagePresets);
        Assert.Equal(new[] { liba, app }, DependencySync.PresetFolders(project));
        foreach (var folder in new[] { liba, app })
        {
            var include = Assert.Single(UserPresetsFile.ReadIncludes(folder));
            Assert.StartsWith(Path.Combine(folder, "build", "default"), include);
            Assert.Contains("conan-default-release", UserPresetsFile.CurrentConfigurePresetNames(folder));

            // Anchored to the package, the folder VS configures it from.
            var toolchain = (string?)JObject.Parse(File.ReadAllText(include))["configurePresets"]![0]!["toolchainFile"];
            Assert.StartsWith("${sourceDir}/", toolchain);
        }

        Assert.False(File.Exists(UserPresetsFile.GetPath(ws.Path)));
        Assert.Equal(new[] { app }, CMakeSourceDirectories.Read(ws.Path));
        Assert.True(gate.IsCMakeEnabled);

        var report = InstallReport.Create(project, result);
        Assert.Equal(new[] { "conan-default-release" }, report.ConfigurePresets);
        Assert.Null(report.CMakeUsage);
        Assert.Null(report.Hints);

        Assert.True(await DependencySync.IsUpToDateAsync(project, settings, cli, CancellationToken.None));
        Assert.Equal(SyncOutcome.UpToDate, (await sync.RunAsync(project, settings, force: false, _ => { }, CancellationToken.None)).Outcome);

        var status = await ProjectStatus.CreateAsync(project, cli, null, CancellationToken.None);
        Assert.Equal("workspacePerPackage", status.Kind);
        Assert.Equal(new[] { liba, app }, status.WorkspacePackages);
        Assert.True(status.UpToDate);
        Assert.Equal(new[] { "conan-default-release" }, status.ConfigurePresets);

        // A package's presets went missing: out of date until they're installed again.
        File.Delete(UserPresetsFile.GetPath(app));
        Assert.False(await DependencySync.IsUpToDateAsync(project, settings, cli, CancellationToken.None));
        Assert.Equal(SyncOutcome.Installed, (await sync.RunAsync(project, settings, force: false, _ => { }, CancellationToken.None)).Outcome);
        Assert.True(File.Exists(UserPresetsFile.GetPath(app)));

        // The workspace gains a root CMakeLists.txt: one CMake project again, so VS loads the root.
        File.WriteAllText(Path.Combine(ws.Path, "CMakeLists.txt"), "cmake_minimum_required(VERSION 3.25)\nproject(ws CXX)\n");
        var oneProject = ConanProject.Find(ws.Path)!;
        Assert.False(await DependencySync.IsUpToDateAsync(oneProject, settings, cli, CancellationToken.None));
        await sync.RunAsync(oneProject, settings, force: false, _ => { }, CancellationToken.None);
        Assert.Empty(CMakeSourceDirectories.Read(ws.Path));
        Assert.Null(VsConanState.Load(ws.Path).PackagePresets);
    }

    [Fact]
    public async Task RunAsync_LeavesAPackagesOwnUserPresets()
    {
        using var ws = new TempDirectory();
        var project = WorkspacePackagesFixture.Create(ws);
        var mine = ws.Write(Path.Combine("app", "CMakeUserPresets.json"), """{ "version": 4, "configurePresets": [] }""");
        var output = new List<string>();

        var result = await new DependencySync(new ConanCli("conan", ws.Path)).RunAsync(
            project, new VsConanSettings { HostProfiles = { "default" } }, force: false, output.Add, CancellationToken.None);

        Assert.Equal(SyncOutcome.UserPresetsNotOwned, result.Outcome);
        Assert.Contains(output, line => line.Contains(mine));
        Assert.False(File.Exists(UserPresetsFile.GetPath(Path.Combine(ws.Path, "liba"))));
    }
}
