// Security tests for RemoteDisplay.Shown (moved from ConfirmDialog.RemoteShown, M13 phase 9): a confirmation shows a
// remote's scheme and host only, never its userinfo, a token in its path or its query; no host gives null.
namespace Histq.Core.Tests;

public sealed class RemoteDisplayTests
{
    [Theory]
    [InlineData("https://github.com/o/r.git", "https://github.com")]
    [InlineData("https://user:ghp_secrettoken@github.com/o/r.git", "https://github.com")]
    [InlineData("HTTPS://tok@Example.com:8443/o/r?token=abc#frag", "https://example.com:8443")]
    [InlineData("ssh://git@host.example/o/r.git", "ssh://host.example")]
    [InlineData("git@github.com:o/r.git", "ssh://github.com")]
    [InlineData("  https://gitlab.com/o/r  ", "https://gitlab.com")]
    [InlineData("ftp://user:pw@files.example/path?key=secret", "ftp://files.example")]
    public void ShowsOnlyTheSchemeAndHost(string url, string expected)
    {
        string? shown = RemoteDisplay.Shown(url);

        Assert.Equal(expected, shown, ignoreCase: false);
        Assert.DoesNotContain("secret", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("pw", shown ?? "", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https:///o/r")]
    [InlineData("https://user:secret@/o/r")]
    [InlineData("://host/o/r")]
    [InlineData("token@host")]
    [InlineData("ht tp://host/o/r")]
    public void ShowsNothingWithoutAHost(string? url) => Assert.Null(RemoteDisplay.Shown(url));

    [Fact]
    public void ALocalPathShowsAsItIs() => Assert.Equal(@"C:\repos\r.git", RemoteDisplay.Shown(@"C:\repos\r.git"));
}
