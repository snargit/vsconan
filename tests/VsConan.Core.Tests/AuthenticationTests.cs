using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VsConan.Core;

namespace VsConan.Core.Tests;

public class NonInteractiveTests
{
    [Fact]
    public void NonInteractive_AddsCoreConfToACommand()
    {
        var args = ConanCli.NonInteractive(new[] { "install", ".", "--format=json" });

        Assert.Equal(new[] { "install", ".", "--format=json", "-cc", "core:non_interactive=True" }, args);
    }

    [Fact]
    public void NonInteractive_LeavesVersionUnchanged()
    {
        // conan --version does not accept -cc.
        Assert.Equal(new[] { "--version" }, ConanCli.NonInteractive(new[] { "--version" }));
    }

    [Fact]
    public void NonInteractive_CoversTheInstallArguments()
    {
        var request = new ConanInstallRequest(@"C:\src\app", "msvc-debug", "default");

        var args = ConanCli.NonInteractive(request.BuildArguments());

        Assert.Equal(request.BuildArguments().Concat(new[] { "-cc", "core:non_interactive=True" }), args);
    }
}

public class ConanAuthFailureTests
{
    private static ConanAuthFailure? Detect(params string[] lines)
    {
        var detector = new ConanAuthFailure.Detector();
        foreach (var line in lines) detector.Add(line);
        return detector.Result;
    }

    [Fact]
    public void Detects_LogInNeeded_FromTheNonInteractiveError()
    {
        // Conan 2.35, with -cc core:non_interactive=True and a remote that needs a log-in.
        var failure = Detect(
            "Remote 'testsrv' needs authentication, obtaining credentials",
            "ERROR: Package 'authpkg/0.1' not resolved: Conan interactive mode disabled. [Remote: testsrv]");

        Assert.NotNull(failure);
        Assert.Equal("testsrv", failure!.Remote);
        Assert.Equal(ConanAuthProblem.LogInNeeded, failure.Problem);
        Assert.Equal("log-in needed for remote 'testsrv'", failure.Describe());
    }

    [Fact]
    public void Detects_LogInNeeded_WithoutTheRemoteInTheError()
    {
        var failure = Detect(
            "Remote 'my-remote' requires authentication, obtaining credentials",
            "ERROR: Conan interactive mode disabled");

        Assert.Equal("my-remote", failure?.Remote);
        Assert.Equal(ConanAuthProblem.LogInNeeded, failure?.Problem);
    }

    [Fact]
    public void Detects_WrongCredentials()
    {
        var failure = Detect(
            "Remote 'testsrv' needs authentication, obtaining credentials",
            "Got password '******' from environment",
            "ERROR: Wrong user or password",
            "ERROR: Package 'authpkg/0.1' not resolved: Authentication error in remote 'testsrv'. [Remote: testsrv]");

        Assert.Equal("testsrv", failure?.Remote);
        Assert.Equal(ConanAuthProblem.WrongCredentials, failure?.Problem);
    }

    [Fact]
    public void Detects_PermissionDenied_WithTheUser()
    {
        var failure = Detect(
            "ERROR: Package 'authpkg/0.1' not resolved: Permission denied for user: 'tester': Permission denied. [Remote: testsrv]");

        Assert.Equal("testsrv", failure?.Remote);
        Assert.Equal(ConanAuthProblem.PermissionDenied, failure?.Problem);
        Assert.Equal("tester", failure?.User);
        Assert.Equal("user 'tester' has no permission on remote 'testsrv'", failure?.Describe());
    }

    [Fact]
    public void Detects_ThroughColourEscapes()
    {
        var failure = Detect("\u001b[1;31mERROR: Conan interactive mode disabled. [Remote: testsrv]\u001b[0m");

        Assert.Equal("testsrv", failure?.Remote);
    }

    [Fact]
    public void IgnoresOtherFailures()
    {
        Assert.Null(Detect(
            "Remote 'testsrv' needs authentication, obtaining credentials",
            "ERROR: Package 'zlib/9.9' not resolved: Unable to find 'zlib/9.9' in remotes"));
        Assert.Null(Detect("ERROR: HTTPSConnectionPool(host='center2.conan.io', port=443): Max retries exceeded. [Remote: conancenter]"));
    }

    [Fact]
    public void InstallReport_ReportsTheRemoteAndAHint_WithoutAPassword()
    {
        using var dir = new TempDirectory();
        dir.Write("CMakeLists.txt");
        dir.Write("conanfile.txt", "[requires]\nauthpkg/0.1\n[layout]\ncmake_layout\n");
        var project = ConanProject.Find(dir.Path)!;
        var failure = new ConanAuthFailure("testsrv", ConanAuthProblem.LogInNeeded);
        var result = new SyncResult(SyncOutcome.PartiallyFailed, new[]
        {
            new ProfileInstallResult("msvc-debug", 1, null, "ERROR: Conan interactive mode disabled. [Remote: testsrv]", authFailure: failure),
            new ProfileInstallResult("msvc-release", 1, null, "ERROR: Conan interactive mode disabled. [Remote: testsrv]", authFailure: failure),
        });

        var report = InstallReport.Create(project, result);

        Assert.All(report.Profiles, p =>
        {
            Assert.Equal("testsrv", p.Authentication?.Remote);
            Assert.Equal("logInNeeded", p.Authentication?.Problem);
        });
        var hint = Assert.Single(report.Hints!, h => h.Contains("needs a log-in"));
        Assert.Contains("conan remote login testsrv", hint);
        Assert.Contains("Do not ask the user for a password", hint);
    }

    [Fact]
    public void AuthFailed_PointsToConanLogIn_WhenVisualStudioCanShowTheDialog()
    {
        var hint = CallerHints.AuthFailed(new ConanAuthFailure("testsrv", ConanAuthProblem.LogInNeeded));

        Assert.Contains("Run Conan.LogIn testsrv", hint);
        Assert.Contains("Do not ask the user for a password", hint);
    }

    [Fact]
    public void AuthFailed_DoesNotPointToConanLogIn_WhenUnattended()
    {
        var hint = CallerHints.AuthFailed(new ConanAuthFailure("testsrv", ConanAuthProblem.LogInNeeded), canOpenDialog: false);

        Assert.DoesNotContain("Conan.LogIn", hint);
        Assert.Contains(Unattended.VariableName, hint);
        Assert.Contains("conan remote login testsrv", hint);
    }

    [Fact]
    public void LogInReport_LoggedIn_HasTheUserAndAnInstallHint_AndNoSecret()
    {
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(LogInReport.LoggedIn("testsrv", "tester"));
        var report = Newtonsoft.Json.Linq.JObject.Parse(json);

        Assert.Equal(new[] { "remote", "outcome", "user", "hints" }, report.Properties().Select(p => p.Name));
        Assert.Equal("loggedIn", (string?)report["outcome"]);
        Assert.Equal("tester", (string?)report["user"]);
        Assert.Contains("Conan.InstallDependencies", (string?)report["hints"]![0]);
    }

    [Fact]
    public void LogInReport_Cancelled_TellsTheCallerNotToAskForThePassword()
    {
        var report = LogInReport.Cancelled("testsrv");

        Assert.Equal("cancelled", report.Outcome);
        Assert.Null(report.User);
        var hint = Assert.Single(report.Hints!);
        Assert.Contains("Do not ask the user for a password", hint);
        Assert.Contains("only if they agree", hint);
    }

    [Fact]
    public void Parse_GivesTheRemoteOfConanLogIn_AsTheOnlyWord()
    {
        var arguments = AutomationArguments.Parse("testsrv /id:42");

        Assert.Equal(new[] { "testsrv" }, arguments.Words);
        Assert.Equal("42", arguments.RequestId);
        Assert.Empty(arguments.Errors);
    }
}

/// <summary>
/// Requires Conan 2 on PATH. Uses a throwaway Conan home (through a .conanrc) with one remote: a
/// local fake server that answers 401 to every request, as a server that needs a log-in does.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AuthenticationIntegrationTests
{
    [Fact]
    public async Task InstallAsync_ReportsLogInNeeded_AndDoesNotWaitForAPrompt()
    {
        using var dir = new TempDirectory();
        using var server = new FakeConanServer();
        dir.Write(".conanrc", "conan_home=" + Path.Combine(dir.Path, "home") + "\n");
        dir.Write(Path.Combine("home", "profiles", "default"), "[settings]\nos=Windows\narch=x86_64\nbuild_type=Release\n");
        dir.Write("conanfile.txt", "[requires]\nauthpkg/0.1\n");
        dir.Write(Path.Combine("home", "remotes.json"),
            "{\"remotes\": [{\"name\": \"fake-remote\", \"url\": \"" + server.Url + "\", \"verify_ssl\": true}]}");
        var cli = new ConanCli("conan", dir.Path);

        // Without core:non_interactive, Conan would wait for a user name at a prompt that nobody can see.
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var result = await cli.InstallAsync(new ConanInstallRequest(dir.Path, "default", "default"), log.Enqueue, timeout.Token);

        Assert.False(result.Succeeded);
        Assert.True(server.Requests > 0, "Conan did not reach the fake server:\n" + string.Join("\n", log));
        Assert.Equal("fake-remote", result.AuthFailure?.Remote);
        Assert.Equal(ConanAuthProblem.LogInNeeded, result.AuthFailure?.Problem);
    }
}
