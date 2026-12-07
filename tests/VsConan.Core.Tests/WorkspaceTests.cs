using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VsConan.Core;

namespace VsConan.Core.Tests;

/// <summary>A Conan workspace built as one CMake project, as 'conan new workspace' lays it out.</summary>
internal static class WorkspaceFixture
{
    public const string ConanwsPy = """
        from conan import ConanFile, Workspace
        from conan.tools.cmake import cmake_layout


        class Root(ConanFile):
            settings = "os", "compiler", "build_type", "arch"
            generators = "CMakeToolchain", "CMakeDeps"

            def layout(self):
                cmake_layout(self)


        class Ws(Workspace):
            def root_conanfile(self):
                return Root
        """;

    public const string ConanwsYml = "packages:\n  - path: liba\n    ref: liba/0.1\n  - path: app\n    ref: app/0.1\n";

    /// <summary>Writes the workspace; liba requires <paramref name="externalRequire"/>, if any, and app requires liba.</summary>
    public static ConanProject Create(TempDirectory dir, string? externalRequire = null, string conanwsPy = ConanwsPy)
    {
        dir.Write("CMakeLists.txt", "cmake_minimum_required(VERSION 3.25)\nproject(monorepo CXX)\n");
        dir.Write("conanws.yml", ConanwsYml);
        if (conanwsPy.Length > 0)
        {
            dir.Write("conanws.py", conanwsPy);
        }

        dir.Write(Path.Combine("liba", "conanfile.py"), Package("liba", externalRequire));
        dir.Write(Path.Combine("app", "conanfile.py"), Package("app", "liba/0.1"));
        return ConanProject.Find(dir.Path)!;
    }

    public static string Package(string name, string? require) => $$"""
        from conan import ConanFile


        class Package(ConanFile):
            name = "{{name}}"
            version = "0.1"
            settings = "os", "compiler", "build_type", "arch"
        {{(require is null ? string.Empty : $"    requires = \"{require}\"\n")}}
        """;
}

public class WorkspaceProjectTests
{
    [Theory]
    [InlineData("conanws.yml")]
    [InlineData("conanws.py")]
    public void Find_RecognisesAWorkspaceWithARootCMakeLists(string workspaceFile)
    {
        using var dir = new TempDirectory();
        dir.Write("CMakeLists.txt");
        dir.Write(workspaceFile);

        var project = ConanProject.Find(dir.Path);

        Assert.True(ConanProject.IsConanCMakeProject(dir.Path));
        Assert.True(project!.IsWorkspace);
        Assert.Equal(ConanProjectKind.Workspace, project.Kind);
        Assert.EndsWith(workspaceFile, project.ConanfilePath);
    }

    [Fact]
    public void Find_IgnoresAWorkspaceWithoutARootCMakeLists()
    {
        // Each package builds on its own: not one CMake project.
        using var dir = new TempDirectory();
        dir.Write("conanws.yml", WorkspaceFixture.ConanwsYml);
        dir.Write(Path.Combine("liba", "CMakeLists.txt"));

        Assert.Null(ConanProject.Find(dir.Path));
    }

    [Fact]
    public void Find_PrefersTheWorkspaceToAConanfileAndConanwsPyToConanwsYml()
    {
        using var dir = new TempDirectory();
        var project = WorkspaceFixture.Create(dir);
        dir.Write("conanfile.txt", "[layout]\ncmake_layout\n");

        project = ConanProject.Find(dir.Path)!;

        Assert.True(project.IsWorkspace);
        Assert.EndsWith("conanws.py", project.ConanfilePath);
        Assert.True(project.HasRootConanfile);
        Assert.True(project.UsesCmakeLayout);
    }

    [Fact]
    public void Find_NoticesAWorkspaceWithoutARootConanfile()
    {
        using var dir = new TempDirectory();
        var project = WorkspaceFixture.Create(dir, conanwsPy: string.Empty);

        Assert.True(project.IsWorkspace);
        Assert.EndsWith("conanws.yml", project.ConanfilePath);
        Assert.False(project.HasRootConanfile);
        Assert.False(project.UsesCmakeLayout);
    }

    [Fact]
    public void Find_TreatsAPackageInsideAWorkspaceAsAConanfileProject()
    {
        using var dir = new TempDirectory();
        WorkspaceFixture.Create(dir);
        dir.Write(Path.Combine("liba", "CMakeLists.txt"));

        var package = ConanProject.Find(Path.Combine(dir.Path, "liba"))!;

        Assert.False(package.IsWorkspace);
        Assert.True(package.HasRootConanfile);
    }

    [Fact]
    public void BuildArguments_SuperInstallsAWorkspaceFromItsFolder()
    {
        var args = new ConanInstallRequest(@"C:\src\ws", "msvc-debug", "default") { Workspace = true }.BuildArguments();

        Assert.Equal(
            new[]
            {
                "workspace", "super-install",
                "-pr:h", "msvc-debug",
                "-pr:b", "default",
                "-c", "tools.cmake.cmake_layout:build_folder_vars=['const.msvc-debug']",
                "-c", "tools.cmake.cmaketoolchain:generator=Ninja",
                "-c", "tools.cmake.cmaketoolchain:user_presets=",
                "--format=json",
                "--build=missing",
            },
            args);
    }

    [Theory]
    [InlineData("Conan version 2.35.0\n", "2.35.0")]
    [InlineData("Conan version 2.4\n", "2.4.0")]
    [InlineData("Conan version 2.36.0-dev\n", "2.36.0")]
    public void ParseVersion_ReadsConansVersionLine(string output, string expected)
    {
        Assert.Equal(Version.Parse(expected), ConanCli.ParseVersion(output));
    }

    [Fact]
    public void ParseVersion_ReturnsNullForUnexpectedOutput()
    {
        Assert.Null(ConanCli.ParseVersion("not conan"));
    }

    [Fact]
    public void ParseWorkspacePackageFolders_ResolvesPathsAgainstTheRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "ws");
        var elsewhere = Path.Combine(Path.GetTempPath(), "elsewhere", "libc");
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(new
        {
            name = "ws",
            folder = root,
            packages = new object[]
            {
                new { path = "liba", @ref = "liba/0.1" },
                new { path = Path.Combine("nested", "libb") },
                new { path = elsewhere },
            },
        });

        Assert.Equal(
            new[] { Path.Combine(root, "liba"), Path.Combine(root, "nested", "libb"), elsewhere },
            ConanCli.ParseWorkspacePackageFolders(json));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{ \"packages\": [] }")]
    [InlineData("{ \"folder\": \"C:\\\\ws\", \"packages\": [ 3 ] }")]
    public void ParseWorkspacePackageFolders_ReturnsNullForUnexpectedOutput(string json)
    {
        Assert.Null(ConanCli.ParseWorkspacePackageFolders(json));
    }

    [Fact]
    public void ParseWorkspacePackageFolders_AcceptsAWorkspaceWithNoPackages()
    {
        Assert.Empty(ConanCli.ParseWorkspacePackageFolders("{ \"folder\": \"C:\\\\ws\" }")!);
    }

    [Fact]
    public void Fingerprint_ChangesWithTheWorkspaceFilesAndEachPackagesInputs()
    {
        using var dir = new TempDirectory();
        var project = WorkspaceFixture.Create(dir);
        var settings = new VsConanSettings { HostProfiles = { "default" } };
        var packages = new[] { Path.Combine(dir.Path, "liba"), Path.Combine(dir.Path, "app") };
        string Fingerprint(IReadOnlyList<string> folders) =>
            InstallFingerprint.Compute(project, settings, new ResolvedConanInputs("/conan-home", new[] { "{}" }, folders));

        var original = Fingerprint(packages);
        Assert.Equal(original, Fingerprint(packages));

        // The packages themselves, whether conanws.yml lists them or conanws.py computes them.
        Assert.NotEqual(original, Fingerprint(new[] { packages[0] }));

        foreach (var file in new[]
        {
            "conanws.yml", "conanws.py", "conan.lock", "conandata.yml",
            Path.Combine("liba", "conanfile.py"), Path.Combine("app", "conandata.yml"), Path.Combine("app", "conan.lock"),
        })
        {
            var before = Fingerprint(packages);
            File.AppendAllText(Path.Combine(dir.Path, file), "\n# changed\n");
            Assert.NotEqual(before, Fingerprint(packages));
        }

        // Sources aren't inputs: the install doesn't depend on them.
        var unchanged = Fingerprint(packages);
        dir.Write(Path.Combine("liba", "src", "liba.cpp"), "int f() { return 1; }");
        Assert.Equal(unchanged, Fingerprint(packages));
    }

    [Fact]
    public void Fingerprint_OfAConanfileProjectDoesntDependOnWorkspaces()
    {
        using var dir = new TempDirectory();
        dir.Write("CMakeLists.txt");
        dir.Write("conanfile.txt", "[requires]\nzlib/1.3\n");
        var project = ConanProject.Find(dir.Path)!;
        var settings = new VsConanSettings { HostProfiles = { "default" } };

        Assert.Equal(
            InstallFingerprint.Compute(project, settings, new ResolvedConanInputs("/conan-home", new[] { "{}" })),
            InstallFingerprint.Compute(project, settings, new ResolvedConanInputs("/conan-home", new[] { "{}" }, Array.Empty<string>())));
    }

    [Fact]
    public async Task Hints_ExplainAWorkspaceWithoutARootConanfileOrCmakeLayout()
    {
        using var noRoot = new TempDirectory();
        var project = WorkspaceFixture.Create(noRoot, conanwsPy: string.Empty);
        new VsConanSettings { HostProfiles = { "default" } }.Save(noRoot.Path);
        var status = await ProjectStatus.CreateAsync(project, new ConanCli("conan", noRoot.Path), null, CancellationToken.None);
        Assert.Contains(CallerHints.NoRootConanfile, status.Hints!);
        Assert.DoesNotContain(CallerHints.NoCmakeLayout, status.Hints!);

        // Conan ran and wrote no presets: the root conanfile hint says why, so there's no generic one.
        var ran = new SyncResult(SyncOutcome.Installed, new[] { new ProfileInstallResult("default", 0, null) });
        Assert.Equal(new[] { CallerHints.NoRootConanfile }, InstallReport.Create(project, ran).Hints);

        using var noLayout = new TempDirectory();
        var withoutLayout = WorkspaceFixture.Create(noLayout, conanwsPy: WorkspaceFixture.ConanwsPy.Replace("cmake_layout", "basic_layout"));
        Assert.Contains(CallerHints.WorkspaceNoCmakeLayout, InstallReport.Create(withoutLayout, ran).Hints!);
    }

    [Fact]
    public async Task RunAsync_LeavesAWorkspaceAloneWithAnOlderConan()
    {
        using var ws = new TempDirectory();
        var project = WorkspaceFixture.Create(ws);
        // A stand-in for Conan 2.30, whose workspaces were still behind CONAN_WORKSPACE_ENABLE.
        var conan = ws.Write(Path.Combine("fake", "conan.cmd"), "@echo Conan version 2.30.0\r\n");
        var gate = new CMakeGate(ws.Path);
        gate.Close();
        var output = new List<string>();

        var result = await new DependencySync(new ConanCli(conan, ws.Path)).RunAsync(
            project, new VsConanSettings { HostProfiles = { "default" } }, force: false, output.Add, CancellationToken.None);

        Assert.Equal(SyncOutcome.ConanTooOld, result.Outcome);
        Assert.Empty(result.Profiles);
        Assert.Contains(output, line => line.Contains("2.35.0 or later") && line.Contains("2.30.0"));
        Assert.True(gate.IsCMakeEnabled);
        Assert.False(File.Exists(UserPresetsFile.GetPath(ws.Path)));
    }

    [Fact]
    public async Task Status_OfAWorkspaceWithAnOlderConan_SaysToUpgradeRatherThanInstall()
    {
        using var ws = new TempDirectory();
        var project = WorkspaceFixture.Create(ws);
        new VsConanSettings { HostProfiles = { "default" } }.Save(ws.Path);
        var conan = ws.Write(Path.Combine("fake", "conan.cmd"), "@echo Conan version 2.30.0\r\n");

        var status = await ProjectStatus.CreateAsync(project, new ConanCli(conan, ws.Path), null, CancellationToken.None);

        Assert.Equal("workspace", status.Kind);
        Assert.Equal("conanws.py", status.Conanfile);
        Assert.Null(status.WorkspacePackages);
        Assert.False(status.UpToDate);
        var hint = Assert.Single(status.Hints!);
        Assert.Equal(CallerHints.WorkspaceNeedsNewerConan(new Version(2, 30, 0)), hint);
        Assert.Contains("2.30.0", hint);
    }

    [Fact]
    public async Task Status_OfAConanfileProjectListsNoWorkspacePackages()
    {
        using var dir = new TempDirectory();
        dir.Write("CMakeLists.txt");
        dir.Write("conanfile.txt", "[layout]\ncmake_layout\n");

        // No profiles selected: nothing to ask Conan.
        var status = await ProjectStatus.CreateAsync(ConanProject.Find(dir.Path)!, new ConanCli("no-such-conan", dir.Path), null, CancellationToken.None);

        Assert.Equal("conanfile", status.Kind);
        Assert.Null(status.WorkspacePackages);
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(status);
        Assert.Contains("\"kind\":\"conanfile\"", json);
        Assert.DoesNotContain("workspacePackages", json);
    }

    [Fact]
    public void InstallReport_ConanTooOld_SaysToUpgrade()
    {
        using var dir = new TempDirectory();
        var report = InstallReport.Create(WorkspaceFixture.Create(dir), new SyncResult(SyncOutcome.ConanTooOld, Array.Empty<ProfileInstallResult>()));

        Assert.Equal("conanTooOld", report.Outcome);
        var hint = Assert.Single(report.Hints!);
        Assert.Contains(DependencySync.MinimumWorkspaceConanVersion.ToString(), hint);
    }
}

/// <summary>Requires Conan 2.35 or later on PATH with a 'default' profile. Uses no remote packages.</summary>
[Trait("Category", "Integration")]
public class WorkspaceIntegrationTests
{
    [Fact]
    public async Task RunAsync_SuperInstallsTheWorkspaceAndTracksItsPackages()
    {
        // A header-only external dependency (nothing to compile), as in the conanfile tests.
        using var dir = new TempDirectory();
        dir.Write(Path.Combine("dep", "conanfile.py"), """
            from conan import ConanFile

            class Dep(ConanFile):
                name = "vsconan-wsdep"
                version = "0.1"
                package_type = "header-library"

                def package_info(self):
                    self.cpp_info.bindirs = []
                    self.cpp_info.libdirs = []
                    self.cpp_info.set_property("cmake_file_name", "VsConanWsDep")
                    self.cpp_info.set_property("cmake_target_name", "VsConanWsDep::headers")
            """);
        var export = await ProcessRunner.RunAsync("conan", new[] { "export", Path.Combine(dir.Path, "dep") }, dir.Path, null, CancellationToken.None);
        Assert.Equal(0, export.ExitCode);

        using var ws = new TempDirectory();
        try
        {
            var project = WorkspaceFixture.Create(ws, externalRequire: "vsconan-wsdep/0.1");
            var settings = new VsConanSettings { HostProfiles = { "default" } };
            settings.Save(ws.Path);
            var cli = new ConanCli("conan", ws.Path);
            var output = new List<string>();
            var sync = new DependencySync(cli);

            var result = await sync.RunAsync(project, settings, force: false, line => { lock (output) { output.Add(line); } }, CancellationToken.None);

            Assert.True(result.Outcome == SyncOutcome.Installed, string.Join("\n", output));
            Assert.Contains(output, line => line.Contains("conan workspace super-install: profile 'default'"));
            var include = Assert.Single(UserPresetsFile.ReadIncludes(ws.Path));
            Assert.StartsWith(Path.Combine(ws.Path, "build", "default"), include);
            Assert.True(File.Exists(include));
            Assert.Contains("conan-default-release", UserPresetsFile.CurrentConfigurePresetNames(ws.Path));
            Assert.True(new CMakeGate(ws.Path).IsCMakeEnabled);

            // The external dependency of a package, reported as the root project's.
            var usage = Assert.Single(InstallReport.Create(project, result).CMakeUsage!);
            Assert.Equal(new[] { "VsConanWsDep" }, usage.Value.FindPackages);

            Assert.True(await DependencySync.IsUpToDateAsync(project, settings, cli, CancellationToken.None));
            Assert.Equal(SyncOutcome.UpToDate, (await sync.RunAsync(project, settings, force: false, _ => { }, CancellationToken.None)).Outcome);

            var status = await ProjectStatus.CreateAsync(project, cli, null, CancellationToken.None);
            Assert.Equal("workspace", status.Kind);
            Assert.Equal(new[] { Path.Combine(ws.Path, "liba"), Path.Combine(ws.Path, "app") }, status.WorkspacePackages);
            Assert.True(status.UpToDate);
            Assert.Null(status.Hints);

            // A package's requirements changed: the super-install resolves them, so it's out of date.
            File.WriteAllText(Path.Combine(ws.Path, "app", "conanfile.py"), WorkspaceFixture.Package("app", "vsconan-wsdep/0.1"));
            Assert.False(await DependencySync.IsUpToDateAsync(project, settings, cli, CancellationToken.None));
        }
        finally
        {
            await ProcessRunner.RunAsync("conan", new[] { "remove", "vsconan-wsdep/*", "-c" }, dir.Path, null, CancellationToken.None);
        }
    }

    [Fact]
    public async Task RunAsync_ReportsAFailedSuperInstall()
    {
        using var ws = new TempDirectory();
        var project = WorkspaceFixture.Create(ws);
        // Fails while loading the package, before Conan would look for anything in a remote.
        File.WriteAllText(Path.Combine(ws.Path, "liba", "conanfile.py"), "this is not a conanfile\n");

        var result = await new DependencySync(new ConanCli("conan", ws.Path)).RunAsync(
            project, new VsConanSettings { HostProfiles = { "default" } }, force: false, _ => { }, CancellationToken.None);

        Assert.Equal(SyncOutcome.PartiallyFailed, result.Outcome);
        var profile = Assert.Single(result.Profiles);
        Assert.Contains("ERROR", profile.ErrorOutput);
        Assert.Contains("liba", profile.ErrorOutput);
    }
}

public class WorkspaceWatcherTests
{
    [Fact]
    public async Task WatchesEachPackagesInputs_AndFollowsTheWorkspaceFile()
    {
        using var ws = new TempDirectory();
        WorkspaceFixture.Create(ws);
        var liba = Path.Combine(ws.Path, "liba");
        var app = Path.Combine(ws.Path, "app");
        var libb = Path.Combine(ws.Path, "libb");
        Directory.CreateDirectory(libb);

        // The root itself is already watched, and a folder that doesn't exist can't be.
        IReadOnlyList<string>? packages = new[] { liba, app, ws.Path, Path.Combine(ws.Path, "missing") };
        var reasons = new List<string>();
        using var watcher = new ConanInputWatcher(
            ws.Path,
            _ => Task.FromResult<string?>(null),
            report => { lock (reasons) reasons.AddRange(report); },
            _ => Task.FromResult<IReadOnlyList<string>?>(Volatile.Read(ref packages)))
        {
            DebounceInterval = TimeSpan.FromMilliseconds(200),
        };
        await watcher.StartAsync();
        Assert.Equal(new[] { liba, app }, watcher.PackageFolders);

        File.WriteAllText(Path.Combine(liba, "liba.cpp"), "int f() { return 1; }");   // not a Conan input
        File.AppendAllText(Path.Combine(liba, "conanfile.py"), "\n# changed\n");
        await Eventually(() => Reported(reasons, $"{Path.Combine("liba", "conanfile.py")} changed"));
        lock (reasons) Assert.DoesNotContain(reasons, reason => reason.Contains("liba.cpp"));

        // The workspace gains libb.
        Volatile.Write(ref packages, new[] { liba, app, libb });
        File.AppendAllText(Path.Combine(ws.Path, "conanws.yml"), "  - path: libb\n    ref: libb/0.1\n");
        await Eventually(() => watcher.PackageFolders.Count == 3);
        File.WriteAllText(Path.Combine(libb, "conanfile.txt"), "[requires]\n");
        await Eventually(() => Reported(reasons, $"{Path.Combine("libb", "conanfile.txt")} changed"));
        Assert.True(Reported(reasons, "conanws.yml changed"));

        // Conan can't read the workspace mid-edit: what was watched stays watched.
        lock (reasons) reasons.Clear();
        Volatile.Write(ref packages, null);
        File.AppendAllText(Path.Combine(ws.Path, "conanws.yml"), "packages: [\n");
        await Eventually(() => Reported(reasons, "conanws.yml changed"));
        File.AppendAllText(Path.Combine(app, "conandata.yml"), "sources: {}\n");
        await Eventually(() => Reported(reasons, $"{Path.Combine("app", "conandata.yml")} changed"));
        Assert.Equal(new[] { liba, app, libb }, watcher.PackageFolders);
    }

    [Fact]
    public async Task WatchesNoPackagesOfAConanfileProject()
    {
        using var dir = new TempDirectory();
        using var watcher = new ConanInputWatcher(dir.Path, _ => Task.FromResult<string?>(null), _ => { });

        await watcher.StartAsync();

        Assert.Empty(watcher.PackageFolders);
    }

    private static bool Reported(List<string> reasons, string reason)
    {
        lock (reasons)
        {
            return reasons.Contains(reason);
        }
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var waited = TimeSpan.Zero; !condition(); waited += TimeSpan.FromMilliseconds(50))
        {
            Assert.True(waited < TimeSpan.FromSeconds(10), "timed out");
            await Task.Delay(50);
        }
    }
}
