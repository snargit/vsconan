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

    private const string Msvc1436 = @"C:\VS\2022\VC\Tools\MSVC\14.36.32532\bin\HostX64\x64\cl.exe";

    private const string Msvc1444 = @"C:\VS\2022\VC\Tools\MSVC\14.44.35207\bin\Hostx64\x64\cl.exe";

    [Fact]
    public void ConfiguredCompilers_AreTheFullPathsInTheCache()
    {
        using var dir = new TempDirectory();
        Assert.Empty(WorkspaceBuild.ConfiguredCompilers(dir.Path));

        dir.Write("CMakeCache.txt", $"""
            # This is the CMakeCache file.
            CMAKE_C_COMPILER:STRING={Msvc1436.Replace('\\', '/')}
            CMAKE_CXX_COMPILER:STRING={Msvc1436.Replace('\\', '/')}
            CMAKE_GENERATOR:INTERNAL=Ninja
            """);
        Assert.Equal(new[] { Msvc1436.Replace('\\', '/') }, WorkspaceBuild.ConfiguredCompilers(dir.Path));

        // Not found on PATH yet: nothing to compare.
        dir.Write("CMakeCache.txt", "CMAKE_CXX_COMPILER:STRING=cl\nCMAKE_GENERATOR:INTERNAL=Ninja\n");
        Assert.Empty(WorkspaceBuild.ConfiguredCompilers(dir.Path));

        // A Visual Studio generator takes the compiler from the toolset, not PATH.
        dir.Write("CMakeCache.txt", $"CMAKE_CXX_COMPILER:FILEPATH={Msvc1436}\nCMAKE_GENERATOR:INTERNAL=Visual Studio 17 2022\n");
        Assert.Empty(WorkspaceBuild.ConfiguredCompilers(dir.Path));
    }

    [Fact]
    public void ConfiguredCompilers_AreThoseCMakeDetected()
    {
        // With a toolset that names the version (v143,version=14.44), Visual Studio leaves the presets'
        // "cl" in the cache, and only the detected compiler says which one it is.
        using var dir = new TempDirectory();
        dir.Write("CMakeCache.txt", """
            CMAKE_CACHE_MAJOR_VERSION:INTERNAL=3
            CMAKE_CACHE_MINOR_VERSION:INTERNAL=31
            CMAKE_CACHE_PATCH_VERSION:INTERNAL=6
            CMAKE_CXX_COMPILER:STRING=cl
            CMAKE_GENERATOR:INTERNAL=Ninja
            """);
        dir.Write(Path.Combine("CMakeFiles", "3.31.6-msvc6", "CMakeCXXCompiler.cmake"), $"""
            set(CMAKE_CXX_COMPILER "{Msvc1436.Replace('\\', '/')}")
            set(CMAKE_CXX_COMPILER_ARG1 "")
            """);
        dir.Write(Path.Combine("CMakeFiles", "3.30.1", "CMakeCXXCompiler.cmake"), $"""set(CMAKE_CXX_COMPILER "{Msvc1444}")""");

        Assert.Equal(new[] { Msvc1436.Replace('\\', '/') }, WorkspaceBuild.ConfiguredCompilers(dir.Path));
    }

    [Theory]
    [InlineData(Msvc1444, "compiler.version=194 and compiler.update=4")]
    [InlineData(Msvc1436, "compiler.version=193 and compiler.update=6")]
    [InlineData(@"C:\VS\18\VC\Tools\MSVC\14.52.37025\bin\Hostx64\x64\cl.exe", "compiler.version=195 and compiler.update=2")]
    [InlineData(@"C:\LLVM\bin\clang-cl.exe", null)]
    public void ProfileSettingsFor_NamesTheExactMsvcVersion(string compiler, string? expected)
    {
        Assert.Equal(expected, WorkspaceBuild.ProfileSettingsFor(compiler));
    }

    [Fact]
    public async Task RunAsync_StopsAtAPackageConfiguredWithAnotherCompiler()
    {
        using var dir = new TempDirectory();
        var project = WorkspacePackagesFixture.Create(dir);
        new VsConanState { PackagePresets = new List<string> { "liba", "app" } }.Save(dir.Path);
        var liba = Path.Combine(dir.Path, "liba");
        WritePresets(liba, withBuildPreset: true);
        WritePresets(Path.Combine(dir.Path, "app"), withBuildPreset: true);
        dir.Write(Path.Combine("liba", "build", "default", "Release", "CMakeCache.txt"), $"CMAKE_CXX_COMPILER:STRING={Msvc1436}\nCMAKE_GENERATOR:INTERNAL=Ninja\n");
        var lookups = new List<string>();
        var build = new WorkspaceBuild(null, null)
        {
            FindCompilerAsync = (_, name, _) =>
            {
                lookups.Add(name);
                return Task.FromResult<string?>(Msvc1444);
            },
        };
        var output = new List<string>();

        var result = await build.RunAsync(project, "conan-default-release", output.Add, CancellationToken.None);

        Assert.Equal(new[] { PackageBuildOutcome.CompilerMismatch, PackageBuildOutcome.NotBuilt }, result.Packages.Select(p => p.Outcome));
        Assert.Equal(Msvc1436, result.Packages[0].ConfiguredCompiler);
        Assert.Equal(Msvc1444, result.Packages[0].BuildCompiler);
        Assert.Equal(new[] { "cl.exe" }, lookups);
        Assert.Contains(output, l => l.Contains("compiler.update=4"));

        var report = BuildReport.Create(project, new InstallReport(), result);
        Assert.Equal("compilerMismatch", report.Packages[0].Outcome);
        Assert.Equal(Msvc1444, report.Packages[0].BuildCompiler);
        var hint = Assert.Single(report.Hints!);
        Assert.Contains("compiler.version=194 and compiler.update=4", hint);
        Assert.Contains(Path.Combine(liba, "build", "default", "Release"), hint);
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
