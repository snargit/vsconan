using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VsConan.Core;

namespace VsConan.Core.Tests;

public class WorkspaceBuildTests
{
    [Theory]
    [InlineData("conan-default-release (conan-default-release-conan-default-release)", "conan-default-release")]
    [InlineData("conan-default-debug", "conan-default-debug")]
    [InlineData("", null)]
    public void ActiveConfigurePreset_IsTheConfigurePresetVisualStudioSelected(string setting, string? expected)
    {
        using var dir = new TempDirectory();
        dir.Write(Path.Combine(".vs", "ProjectSettings.json"), $$"""{ "CurrentProjectSetting": "{{setting}}" }""");

        Assert.Equal(expected, WorkspaceBuild.ActiveConfigurePreset(dir.Path));
    }

    [Fact]
    public void ActiveConfigurePreset_IsNullWithoutSettings()
    {
        using var dir = new TempDirectory();
        Assert.Null(WorkspaceBuild.ActiveConfigurePreset(dir.Path));

        dir.Write(Path.Combine(".vs", "ProjectSettings.json"), "not json");
        Assert.Null(WorkspaceBuild.ActiveConfigurePreset(dir.Path));
    }

    [Fact]
    public void FindConfiguration_ReadsTheIncludedPresets()
    {
        using var dir = new TempDirectory();
        var folder = Path.Combine(dir.Path, "liba");
        var presets = WritePresets(folder, withBuildPreset: true);
        var script = dir.Write(Path.Combine("liba", "build", "default", "Release", "generators", "conanbuild.bat"));

        var configuration = WorkspaceBuild.FindConfiguration(folder, "conan-default-release")!;

        Assert.Equal("conan-default-release", configuration.ConfigurePreset);
        Assert.Equal("conan-default-release-build", configuration.BuildPreset);
        Assert.Equal(Path.Combine(folder, "build", "default", "Release"), configuration.BinaryDirectory);
        Assert.Equal(script, configuration.EnvironmentScript);
        Assert.Null(WorkspaceBuild.FindConfiguration(folder, "conan-default-debug"));
        Assert.Null(WorkspaceBuild.FindConfiguration(Path.Combine(dir.Path, "app"), "conan-default-release"));
        Assert.True(File.Exists(presets));
    }

    [Fact]
    public void UnconfiguredPackages_AreThoseWithoutBuildFiles()
    {
        using var dir = new TempDirectory();
        var project = WorkspacePackagesFixture.Create(dir);
        new VsConanState { PackagePresets = new List<string> { "liba", "app" } }.Save(dir.Path);
        var liba = Path.Combine(dir.Path, "liba");
        var app = Path.Combine(dir.Path, "app");
        WritePresets(liba, withBuildPreset: true);
        WritePresets(app, withBuildPreset: true);

        Assert.Equal(new[] { liba, app }, WorkspaceBuild.UnconfiguredPackages(project, "conan-default-release"));

        dir.Write(Path.Combine("liba", "build", "default", "Release", "build.ninja"));
        Assert.Equal(new[] { app }, WorkspaceBuild.UnconfiguredPackages(project, "conan-default-release"));

        // No such preset: nothing to configure (the build reports it instead).
        Assert.Empty(WorkspaceBuild.UnconfiguredPackages(project, "conan-default-debug"));
    }

    [Fact]
    public void CommandLine_SetsUpTheEnvironmentThenConfiguresAndBuilds()
    {
        var configuration = new PackageConfiguration(
            @"C:\ws\liba", "conan-default-release", "conan-default-release-build", @"C:\ws\liba\build\default\Release", @"C:\ws\liba\gen\conanbuild.bat");

        Assert.Equal(
            "/d /s /c \"set \"PATH=C:\\vs\\cmake\\bin;C:\\vs\\ninja;C:\\vs\\installer;%PATH%\" && call \"C:\\ws\\liba\\gen\\conanbuild.bat\" >nul"
            + " && \"C:\\vs\\cmake\\bin\\cmake.exe\" --preset \"conan-default-release\""
            + " && \"C:\\vs\\cmake\\bin\\cmake.exe\" --build --preset \"conan-default-release-build\"\"",
            new WorkspaceBuild(@"C:\vs\cmake\bin", @"C:\vs\ninja", null, @"C:\vs\installer").CommandLine(configuration, configure: true));
    }

    [Fact]
    public void CommandLine_BuildsTheBinaryDirectoryWithoutABuildPreset()
    {
        var configuration = new PackageConfiguration(@"C:\ws\liba", "conan-default-release", null, @"C:\ws\liba\out", null);

        Assert.Equal(
            "/d /s /c \"cmake --build \"C:\\ws\\liba\\out\"\"",
            new WorkspaceBuild(null, null).CommandLine(configuration, configure: false));
    }

    [Fact]
    public void BuildReport_PointsAtTheFirstFailure()
    {
        using var dir = new TempDirectory();
        var project = WorkspacePackagesFixture.Create(dir);
        var result = new WorkspaceBuildResult("conan-default-release", new[]
        {
            new PackageBuildResult(Path.Combine(dir.Path, "liba"), PackageBuildOutcome.Failed, configured: true, exitCode: 1, errorOutput: "error C2065"),
            new PackageBuildResult(Path.Combine(dir.Path, "app"), PackageBuildOutcome.NotBuilt),
        });

        var report = BuildReport.Create(project, new InstallReport(), result);

        Assert.False(result.Succeeded);
        Assert.Equal(new[] { "liba", "app" }, report.Packages.Select(p => p.Folder));
        Assert.Equal(new[] { "failed", "notBuilt" }, report.Packages.Select(p => p.Outcome));
        Assert.Equal(1, report.Packages[0].ExitCode);
        Assert.Null(report.Packages[1].ExitCode);
        Assert.Equal("error C2065", report.Packages[0].ErrorOutput);
        Assert.StartsWith("liba failed to build", Assert.Single(report.Hints!));
    }

    [Fact]
    public void Parse_ReadsTheConfigurePreset()
    {
        Assert.Equal("conan-default-debug", AutomationArguments.Parse("/preset:conan-default-debug /id:1").ConfigurePreset);
        Assert.Single(AutomationArguments.Parse("/preset:").Errors);
    }

    /// <summary>Conan's presets for one package, with binaryDir anchored to the package, as VsConan installs them.</summary>
    private static string WritePresets(string folder, bool withBuildPreset)
    {
        var generators = Path.Combine(folder, "build", "default", "Release", "generators");
        Directory.CreateDirectory(generators);
        var presets = Path.Combine(generators, "CMakePresets.json");
        var buildPresets = withBuildPreset
            ? """, "buildPresets": [ { "name": "conan-default-release-build", "configurePreset": "conan-default-release" } ]"""
            : string.Empty;
        File.WriteAllText(presets, $$"""
            { "version": 3,
              "configurePresets": [ { "name": "conan-default-release", "binaryDir": "${sourceDir}/build/default/Release" } ]{{buildPresets}} }
            """);
        UserPresetsFile.Write(folder, new[] { presets });
        return presets;
    }
}

public class WorkspaceBuildIntegrationTests
{
    [Fact]
    public async Task RunAsync_ConfiguresAndBuildsEachPackageInOrder()
    {
        using var ws = new TempDirectory();
        var project = WorkspacePackagesFixture.Create(ws);
        var settings = new VsConanSettings { HostProfiles = { "default" } };
        settings.Save(ws.Path);
        var output = new List<string>();
        void Log(string line)
        {
            lock (output)
            {
                output.Add(line);
            }
        }

        var install = await new DependencySync(new ConanCli("conan", ws.Path)).RunAsync(project, settings, force: false, Log, CancellationToken.None);
        Assert.True(install.Outcome == SyncOutcome.Installed, string.Join("\n", output));
        var preset = Assert.Single(DependencySync.CurrentConfigurePresetNames(project));
        var liba = Path.Combine(ws.Path, "liba");
        var app = Path.Combine(ws.Path, "app");
        Assert.Equal(new[] { liba, app }, WorkspaceBuild.UnconfiguredPackages(project, preset));

        var build = new WorkspaceBuild(cmakeDirectory: null);
        var result = await build.RunAsync(project, preset, Log, CancellationToken.None);

        Assert.True(result.Succeeded, string.Join("\n", output));
        Assert.Equal(new[] { liba, app }, result.Packages.Select(p => p.Folder));
        Assert.All(result.Packages, p => Assert.True(p.Configured));
        Assert.Empty(WorkspaceBuild.UnconfiguredPackages(project, preset));
        Assert.True(
            output.FindIndex(l => l.Contains("Building liba")) < output.FindIndex(l => l.Contains("Building app")),
            string.Join("\n", output));

        // Configured now, so the next build only builds.
        result = await build.RunAsync(project, preset, _ => { }, CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.All(result.Packages, p => Assert.False(p.Configured));

        // A package with no such preset stops the build there.
        result = await build.RunAsync(project, "conan-nonexistent", _ => { }, CancellationToken.None);
        Assert.Equal(new[] { PackageBuildOutcome.NoConfiguration, PackageBuildOutcome.NotBuilt }, result.Packages.Select(p => p.Outcome));
    }

    [Fact]
    public async Task RunAsync_StopsAtAPackageThatFailsToBuild()
    {
        using var ws = new TempDirectory();
        var project = WorkspacePackagesFixture.Create(ws);
        ws.Write(Path.Combine("liba", "CMakeLists.txt"), "cmake_minimum_required(VERSION 3.25)\nproject(liba CXX)\nmessage(FATAL_ERROR \"liba is broken\")\n");
        var settings = new VsConanSettings { HostProfiles = { "default" } };
        var install = await new DependencySync(new ConanCli("conan", ws.Path)).RunAsync(project, settings, force: false, _ => { }, CancellationToken.None);
        Assert.Equal(SyncOutcome.Installed, install.Outcome);
        var preset = Assert.Single(DependencySync.CurrentConfigurePresetNames(project));

        var result = await new WorkspaceBuild(null, null).RunAsync(project, preset, _ => { }, CancellationToken.None);

        Assert.Equal(new[] { PackageBuildOutcome.Failed, PackageBuildOutcome.NotBuilt }, result.Packages.Select(p => p.Outcome));
        Assert.NotEqual(0, result.Packages[0].ExitCode);
        Assert.Contains("liba is broken", result.Packages[0].ErrorOutput);
    }
}
