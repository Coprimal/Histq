// Remote URL parsing. Security-relevant: the parsed host decides where a token goes, so a bent host must never
// parse, and the userinfo must never stand in for the host. Ported from RemoteURLTests.swift at 888c259 (the first
// case only; the provider cases come with the hosting milestone, M8).
namespace Histq.Core.Tests;

public sealed class RemoteURLTests
{
    // url, then host, segments, user name only, password; a null host means the URL gives nothing.
    public static TheoryData<string, string?, string[]?, bool, bool> Urls => new()
    {
        // GitHub forms.
        { "git@ghe.example.com:Team/app.git", "ghe.example.com", ["Team", "app"], true, false },
        { "org-1@GHE.Example.com:/team/my.repo", "ghe.example.com", ["team", "my.repo"], true, false },
        { "https://github.com/octo/hello.git", "github.com", ["octo", "hello"], false, false },
        { "https://user@ghe.example.com:8443/team/app/", "ghe.example.com:8443", ["team", "app"], true, false },
        { "ssh://git@ghe.example.com:2222/team/app.git", "ghe.example.com", ["team", "app"], true, false },
        { "https://user:tok@github.com/o/r", "github.com", ["o", "r"], false, true },
        // The host is after the last `@`, the one ssh and curl reach.
        { "https://github.com@evil.example/o/r", "evil.example", ["o", "r"], true, false },
        // GitLab subgroups, Bitbucket Data Center, Azure DevOps.
        { "https://gitlab.com/group/sub/proj.git", "gitlab.com", ["group", "sub", "proj"], false, false },
        { "https://bitbucket.example.com/scm/PROJ/repo.git", "bitbucket.example.com", ["scm", "PROJ", "repo"], false, false },
        { "https://bitbucket.example.com/scm/~user/repo.git", "bitbucket.example.com", ["scm", "~user", "repo"], false, false },
        { "https://org@dev.azure.com/org/project/_git/repo", "dev.azure.com", ["org", "project", "_git", "repo"], true, false },
        { "git@ssh.dev.azure.com:v3/org/project/repo", "ssh.dev.azure.com", ["v3", "org", "project", "repo"], true, false },
        { "https://dev.azure.com/org/My%20Project/_git/my%20repo", "dev.azure.com", ["org", "My Project", "_git", "my repo"], false, false },
        // Bent hosts: a wildcard, whitespace, an empty host (nothing after the `@`), a leading `-`.
        { "https://*.example.com/o/r", null, null, false, false },
        { "git@ho st:o/r", null, null, false, false },
        { "git@:o/r", null, null, false, false },
        { "https://u@/o/r", null, null, false, false },
        { "git@-oops:o/r", null, null, false, false },
        // Empty, `.` and `..` segments, encoded or not, an encoded `/`, and a bad escape (Foundation gives nil for it,
        // where Uri.UnescapeDataString would keep the `%`).
        { "https://github.com//o/r", null, null, false, false },
        { "https://github.com/o//r", null, null, false, false },
        { "https://github.com/", null, null, false, false },
        { "https://github.com/./r", null, null, false, false },
        { "https://github.com/o/..", null, null, false, false },
        { "https://github.com/o/%2E%2E", null, null, false, false },
        { "https://github.com/o/r%2Fx", null, null, false, false },
        { "https://github.com/o/r%", null, null, false, false },
        // Other transports and local paths.
        { "http://github.com/o/r", null, null, false, false },
        { "file:///tmp/o/r", null, null, false, false },
        { "/srv/repo:x", null, null, false, false },
        { "../repo", null, null, false, false },
        // A one-letter drive is a local path on Windows, never scp host `c` (roadmap M6 follow-up).
        { "C:\\x", null, null, false, false },
        { "C:/x", null, null, false, false },
        { "c:/Users/me/repo.git", null, null, false, false },
        // Any non-ASCII char in the authority (userinfo, host or port), as a combining mark that the Mac's Character
        // split would join to a delimiter, gives nothing (roadmap M6 follow-up).
        { "git\u0301@github.com:o/r", null, null, false, false },
        { "https://u\u0301@github.com/o/r", null, null, false, false },
        { "https://evil.example\u0301@github.com/o/r", null, null, false, false },
        { "ssh://git@github.com:22\u0301/o/r", null, null, false, false },
        { "git@github.com\u0301:o/r", null, null, false, false },
        // A mark after the `/` that ends the authority is in the path here: the host is the one git reaches.
        { "https://evil.example/\u0301@github.com/o/r", "evil.example", ["\u0301@github.com", "o", "r"], false, false },
    };

    // Remote URLs give their host and decoded path segments; bent hosts and paths give nothing.
    [Theory]
    [MemberData(nameof(Urls))]
    public void Parses(string url, string? host, string[]? segments, bool username, bool password)
    {
        var parsed = RemoteUrl.Parse(url);
        if (host is null)
        {
            Assert.Null(parsed);
            return;
        }

        Assert.NotNull(parsed);
        Assert.Equal(host, parsed.Host);
        Assert.Equal(segments, parsed.Segments);
        Assert.Equal(username, parsed.HasUsername);
        Assert.Equal(password, parsed.HasPassword);
    }
}
