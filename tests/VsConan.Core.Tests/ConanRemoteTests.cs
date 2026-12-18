using System;
using System.Linq;
using VsConan.Core;

namespace VsConan.Core.Tests;

public class ConanRemoteTests
{
    // Conan 2.35: conan remote list --format=json
    private const string Remotes = """
        [
          {"name": "conancenter", "url": "https://center2.conan.io", "verify_ssl": true, "enabled": true},
          {"name": "testsrv", "url": "http://localhost:9300", "verify_ssl": false, "enabled": false,
           "allowed_packages": ["authpkg/*", "zlib/*"], "recipes_only": true, "force_auth": true},
          {"name": "local", "url": "C:\\recipes", "verify_ssl": true, "enabled": true, "remote_type": "local-recipes-index"}
        ]
        """;

    // Conan 2.35: conan remote list-users --format=json
    private const string Users = """
        [
          {"name": "conancenter", "user_name": null, "authenticated": false},
          {"name": "testsrv", "user_name": "tester", "authenticated": true}
        ]
        """;

    [Fact]
    public void Parse_KeepsConanOrder_AndJoinsTheUsers()
    {
        var remotes = ConanRemote.Parse(Remotes, Users);

        Assert.Equal(new[] { "conancenter", "testsrv", "local" }, remotes.Select(r => r.Name));

        var center = remotes[0];
        Assert.True(center.Enabled);
        Assert.True(center.VerifySsl);
        Assert.Null(center.User);
        Assert.False(center.Authenticated);
        Assert.Null(center.AllowedPackages);
        Assert.False(center.IsUnencrypted);

        var test = remotes[1];
        Assert.False(test.Enabled);
        Assert.False(test.VerifySsl);
        Assert.True(test.ForceAuth);
        Assert.True(test.RecipesOnly);
        Assert.Equal(new[] { "authpkg/*", "zlib/*" }, test.AllowedPackages);
        Assert.Equal("tester", test.User);
        Assert.True(test.Authenticated);
        Assert.True(test.IsUnencrypted);

        Assert.Equal("local-recipes-index", remotes[2].RemoteType);
    }

    [Fact]
    public void Parse_WithoutUsers_GivesAnonymousRemotes()
    {
        Assert.All(ConanRemote.Parse(Remotes, null), r => Assert.Null(r.User));
        Assert.All(ConanRemote.Parse(Remotes, "not json"), r => Assert.Null(r.User));
    }

    [Fact]
    public void Parse_RejectsARemoteListThatIsNotUnderstood()
    {
        Assert.Throws<FormatException>(() => ConanRemote.Parse("ERROR: something", null));
    }

    [Theory]
    [InlineData("https://user:secret@example.com/artifactory/api/conan/repo", "https://(not shown)@example.com/artifactory/api/conan/repo")]
    [InlineData("https://token123@example.com", "https://(not shown)@example.com")]
    [InlineData("https://example.com/path@v1", "https://example.com/path@v1")]
    [InlineData("http://localhost:9300", "http://localhost:9300")]
    public void HideCredentials_HidesTheUserInfoOnly(string url, string expected)
    {
        Assert.Equal(expected, ConanRemote.HideCredentials(url));
        Assert.Equal(expected, new ConanRemote("r", url).Url);
    }
}
