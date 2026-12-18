using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VsConan.Core;

namespace VsConan.Core.Tests;

public class ConanLoginTests
{
    [Theory]
    [InlineData("testsrv", "testsrv")]
    [InlineData("my*remote", "my[*]remote")]
    [InlineData("a?b[c]", "a[?]b[[]c]")]
    [InlineData("-dash", "-dash")]
    public void RemotePattern_MatchesOnlyTheName(string remote, string expected)
    {
        Assert.Equal(expected, ConanLogin.RemotePattern(remote));
    }

    [Theory]
    [InlineData("testsrv", "CONAN_PASSWORD_TESTSRV")]
    [InlineData("my-remote", "CONAN_PASSWORD_MY_REMOTE")]
    public void PasswordVariable_IsTheNameThatConanReads(string remote, string expected)
    {
        Assert.Equal(expected, ConanLogin.PasswordVariable(remote));
    }

    [Fact]
    public void PasswordVariable_RejectsANameThatCannotBeAVariable()
    {
        Assert.Throws<ArgumentException>(() => ConanLogin.PasswordVariable("a=b"));
    }

    [Fact]
    public void LoginArguments_HaveNoPassword_AndPutTheOptionsBeforeTheNames()
    {
        var args = ConanLogin.LoginArguments("-odd*name", "-user");

        Assert.Equal(new[] { "remote", "login", "-cc", "core:non_interactive=True", "--format=json", "--", "-odd[*]name", "-user" }, args);
        Assert.DoesNotContain(args, a => a is "-p" or "--password");
    }

    [Fact]
    public void Redact_ReplacesThePassword()
    {
        Assert.Equal("ERROR: bad ****** here", ConanLogin.Redact("ERROR: bad s3cret here", "s3cret"));
        Assert.Equal("no change", ConanLogin.Redact("no change", null));
        Assert.Equal("no change", ConanLogin.Redact("no change", ""));
    }

    [Fact]
    public void OtherMatches_FindsNamesThatDifferOnlyInCase()
    {
        Assert.Equal(new[] { "TestSrv" }, ConanLogin.OtherMatches(new[] { "testsrv", "TestSrv", "other" }, "testsrv"));
        Assert.Empty(ConanLogin.OtherMatches(new[] { "testsrv", "other" }, "testsrv"));
    }

    [Fact]
    public void ParseResult_GivesTheStateAfterTheCommand()
    {
        // Conan 2.35: conan remote login testsrv tester --format=json
        const string json = """
            [{"previous_info": {"name": "testsrv", "user_name": null, "authenticated": false},
              "info": {"name": "testsrv", "user_name": "tester", "authenticated": true}}]
            """;

        Assert.Equal(("tester", true), ConanLogin.ParseResult(json, "testsrv"));
        Assert.Equal((null, false), ConanLogin.ParseResult(json, "other"));
        Assert.Equal((null, false), ConanLogin.ParseResult("not json", "testsrv"));
    }

    [Fact]
    public void CredentialFiles_FindsThePluginAndTheCredentialsFile()
    {
        using var dir = new TempDirectory();
        Assert.Empty(ConanLogin.CredentialFiles(dir.Path));

        dir.Write("credentials.json", "{}");
        dir.Write(Path.Combine("extensions", "plugins", "auth_remote.py"), "");

        Assert.Equal(2, ConanLogin.CredentialFiles(dir.Path).Count);
    }

    [Fact]
    public void Detector_FindsAWrongPasswordAtLogIn()
    {
        var detector = new ConanAuthFailure.Detector();
        detector.Add("Got password '******' from environment");
        detector.Add("ERROR: Wrong user or password. [Remote: testsrv]");

        Assert.Equal("testsrv", detector.Result?.Remote);
        Assert.Equal(ConanAuthProblem.WrongCredentials, detector.Result?.Problem);
    }
}

public class ProcessEnvironmentTests
{
    [Fact]
    public async Task RunAsync_SetsTheVariableInTheProcessOnly()
    {
        const string name = "VSCONAN_TEST_VARIABLE";
        Assert.Null(Environment.GetEnvironmentVariable(name));

        // cmd reports whether the variable is set, and does not print its value.
        var result = await ProcessRunner.RunCommandLineAsync(
            "cmd.exe", $"/d /c if defined {name} (echo set) else (echo unset)", null, null, CancellationToken.None,
            environment: new Dictionary<string, string> { [name] = "value" });

        Assert.Equal("set", result.StandardOutput.Trim());
        Assert.Null(Environment.GetEnvironmentVariable(name));
    }
}

/// <summary>
/// Requires Conan 2 on PATH. Uses a throwaway Conan home with one remote: a local fake server that
/// accepts one user and password at /v2/users/authenticate, as a Conan server does.
/// </summary>
[Trait("Category", "Integration")]
public sealed class LoginIntegrationTests
{
    private const string User = "tester";

    // Not a real password: made for each test run.
    private static readonly string Password = "pw-" + Guid.NewGuid().ToString("N");

    private static (int, string) Authenticate(System.Net.HttpListenerRequest request, string password)
    {
        if (!request.Url!.AbsolutePath.EndsWith("/users/authenticate", StringComparison.Ordinal)) return (404, string.Empty);
        return request.Headers["Authorization"] == FakeConanServer.Basic(User, password) ? (200, "fake-token") : (401, "Wrong user or password");
    }

    private static ConanCli Setup(TempDirectory dir, FakeConanServer server)
    {
        dir.Write(".conanrc", "conan_home=" + Path.Combine(dir.Path, "home") + "\n");
        dir.Write(Path.Combine("home", "remotes.json"),
            "{\"remotes\": [{\"name\": \"fake-remote\", \"url\": \"" + server.Url + "\", \"verify_ssl\": true}]}");
        return new ConanCli("conan", dir.Path);
    }

    [Fact]
    public async Task LoginAsync_GivesThePasswordToConan_AndLogoutAsyncDeletesTheToken()
    {
        using var dir = new TempDirectory();
        using var server = new FakeConanServer(request => Authenticate(request, Password));
        var cli = Setup(dir, server);
        var log = new ConcurrentQueue<string>();

        var login = await cli.LoginAsync("fake-remote", User, Password, log.Enqueue, CancellationToken.None);

        Assert.True(login.Succeeded, login.Error);
        Assert.Equal((User, true), (login.User, login.Authenticated));
        var remote = Assert.Single(await cli.ListRemotesAsync(CancellationToken.None));
        Assert.Equal((User, true), (remote.User, remote.Authenticated));
        Assert.DoesNotContain(log, line => line.Contains(Password));
        Assert.DoesNotContain(Directory.EnumerateFiles(Path.Combine(dir.Path, "home"), "*", SearchOption.AllDirectories),
            file => File.ReadAllText(file).Contains(Password));

        var logout = await cli.LogoutAsync("fake-remote", log.Enqueue, CancellationToken.None);

        Assert.True(logout.Succeeded, logout.Error);
        Assert.False(logout.Authenticated);
    }

    [Fact]
    public async Task LoginAsync_ReportsAWrongPassword()
    {
        using var dir = new TempDirectory();
        using var server = new FakeConanServer(request => Authenticate(request, "another-password"));
        var cli = Setup(dir, server);

        var login = await cli.LoginAsync("fake-remote", User, Password, null, CancellationToken.None);

        Assert.False(login.Succeeded);
        Assert.Equal(ConanAuthProblem.WrongCredentials, login.AuthFailure?.Problem);
        Assert.Equal("fake-remote", login.AuthFailure?.Remote);
    }

    [Fact]
    public async Task LoginAsync_HidesThePassword_IfTheServerSendsItBack()
    {
        using var dir = new TempDirectory();
        using var server = new FakeConanServer(_ => (500, "Internal error for password " + Password));
        var cli = Setup(dir, server);
        var log = new ConcurrentQueue<string>();

        var login = await cli.LoginAsync("fake-remote", User, Password, log.Enqueue, CancellationToken.None);

        Assert.False(login.Succeeded);
        Assert.Contains(ConanLogin.Mask, login.Error);
        Assert.DoesNotContain(Password, login.Error);
        Assert.Contains(log, line => line.Contains(ConanLogin.Mask));
        Assert.DoesNotContain(log, line => line.Contains(Password));
    }

    [Fact]
    public async Task LoginAsync_RejectsAnUnknownRemote()
    {
        using var dir = new TempDirectory();
        using var server = new FakeConanServer();
        var cli = Setup(dir, server);

        await Assert.ThrowsAsync<InvalidOperationException>(() => cli.LoginAsync("other", User, Password, null, CancellationToken.None));
        Assert.Equal(0, server.Requests);
    }
}
