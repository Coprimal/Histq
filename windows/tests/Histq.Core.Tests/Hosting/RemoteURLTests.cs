// Remote URL parsing. Security-relevant: the parsed host decides where a token goes, so a bent host must never
// parse, and the userinfo must never stand in for the host. Ported from RemoteURLTests.swift at 888c259 (the first
// case), and its GitHub, GitLab, Bitbucket Cloud, Bitbucket Data Center and Azure DevOps provider rows and the
// repository path row from RemoteURLTests.swift at 76522de.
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

    // url, then the repository's host, owner and name; a null host means the URL names no GitHub repository.
    public static TheoryData<string, string?, string?, string?> GitHubUrls => new()
    {
        { "git@ghe.example.com:Team/app.git", "ghe.example.com", "Team", "app" },
        { "org-1@GHE.Example.com:/team/my.repo", "ghe.example.com", "team", "my.repo" },
        { "https://github.com/octo/hello.git", "github.com", "octo", "hello" },
        { "https://user@ghe.example.com:8443/team/app/", "ghe.example.com:8443", "team", "app" },
        { "ssh://git@ghe.example.com:2222/team/app.git", "ghe.example.com", "team", "app" },
        { "https://user:tok@github.com/o/r", "github.com", "o", "r" },
        { "https://gitlab.com/group/sub/proj.git", null, null, null },
        { "https://github.com/o/my%20repo", null, null, null },
        { "https://github.com/o/r%2Fx", null, null, null },
    };

    // GitHub resolves its forms as before and still wants exactly two plain segments.
    [Theory]
    [MemberData(nameof(GitHubUrls))]
    public void GitHubRepository(string url, string? host, string? owner, string? name)
    {
        var expected = host is null ? null : new HostedRepository(host, owner!, name!);
        Assert.Equal(expected, GitHubClient.RepositoryFromRemoteUrl(url));
    }

    // url, base path, then the repository's host, owner (its groups) and name; a null host means the URL names no
    // GitLab project.
    public static TheoryData<string, string?, string?, string?, string?> GitLabUrls => new()
    {
        // Relative root: stripped, subgroups kept.
        { "https://example.com/gitlab/group/sub/proj.git", "gitlab", "example.com", "group/sub", "proj" },
        { "https://example.com:8443/a/b/group/proj.git", "a/b", "example.com:8443", "group", "proj" },
        { "https://gitlab.com/group/sub/sub2/proj.git", null, "gitlab.com", "group/sub/sub2", "proj" },
        // An https remote not under the relative root, a near-miss root, or one segment left: nothing.
        { "https://example.com/group/sub/proj.git", "gitlab", null, null, null },
        { "https://example.com/gitlabx/group/proj.git", "gitlab", null, null, null },
        { "https://example.com/gitlab/proj.git", "gitlab", null, null, null },
        { "https://example.com/gitlab/group/my%20proj.git", "gitlab", null, null, null },
        { "https://example.com/gitlab/group/proj.git", "../gitlab", null, null, null },
        // ssh and scp remotes never carry the root, so nothing is stripped, even a first segment that matches it.
        { "git@example.com:group/sub/sub2/proj.git", "gitlab", "example.com", "group/sub/sub2", "proj" },
        { "ssh://git@example.com:2222/group/sub/proj.git", "gitlab", "example.com", "group/sub", "proj" },
        { "git@example.com:gitlab/group/proj.git", "gitlab", "example.com", "gitlab/group", "proj" },
    };

    // GitLab keeps subgroups and strips the relative root from https remotes only.
    [Theory]
    [MemberData(nameof(GitLabUrls))]
    public void GitLabRepository(string url, string? basePath, string? host, string? owner, string? name)
    {
        var expected = host is null ? null : new HostedRepository(host, owner!, name!);
        Assert.Equal(expected, GitLabClient.RepositoryFromRemoteUrl(url, basePath));
    }

    // url, then the repository's host and path; a null host means the URL names no Bitbucket Cloud repository.
    public static TheoryData<string, string?, string[]?> BitbucketCloudUrls => new()
    {
        { "https://bitbucket.org/ws/repo.git", "bitbucket.org", ["ws", "repo"] },
        { "https://me@bitbucket.org/ws/repo.git", "bitbucket.org", ["ws", "repo"] },
        { "git@bitbucket.org:ws/repo.git", "bitbucket.org", ["ws", "repo"] },
        { "ssh://git@bitbucket.org/ws/repo.git", "bitbucket.org", ["ws", "repo"] },
        { "https://Bitbucket.org/ws/my.repo", "bitbucket.org", ["ws", "my.repo"] },
        // Another host, the host hidden in the userinfo, three segments or one, a segment that is not plain.
        { "https://bitbucket.example.com/ws/repo.git", null, null },
        { "https://bitbucket.org@evil.example/ws/repo.git", null, null },
        { "https://bitbucket.org/ws/sub/repo.git", null, null },
        { "git@bitbucket.org:ws/sub/repo.git", null, null },
        { "https://bitbucket.org/repo.git", null, null },
        { "https://bitbucket.org/ws/my%20repo", null, null },
    };

    // Bitbucket Cloud wants bitbucket.org and exactly a workspace and a repository.
    [Theory]
    [MemberData(nameof(BitbucketCloudUrls))]
    public void BitbucketCloudRepository(string url, string? host, string[]? path)
    {
        var expected = host is null ? null : new HostedRepository(host, path!);
        Assert.Equal(expected, BitbucketCloudClient.RepositoryFromRemoteUrl(url));
    }

    // url, base path, then the repository's host and path; a null host means the URL names no Data Center
    // repository.
    public static TheoryData<string, string?, string?, string[]?> BitbucketDataCenterUrls => new()
    {
        { "https://bitbucket.example.com/scm/PROJ/repo.git", null, "bitbucket.example.com", ["PROJ", "repo"] },
        { "https://Bitbucket.Example.com:8443/scm/PROJ/my.repo", null, "bitbucket.example.com:8443", ["PROJ", "my.repo"] },
        { "https://me@bitbucket.example.com/scm/PROJ/repo.git", null, "bitbucket.example.com", ["PROJ", "repo"] },
        { "https://example.com/bitbucket/scm/PROJ/repo.git", "/bitbucket", "example.com", ["PROJ", "repo"] },
        { "https://bitbucket.example.com/scm/~jdoe/repo.git", null, "bitbucket.example.com", ["~jdoe", "repo"] },
        { "ssh://git@bitbucket.example.com:7999/proj/repo.git", "/bitbucket", "bitbucket.example.com", ["proj", "repo"] },
        { "ssh://git@bitbucket.example.com:7999/~jdoe/repo.git", null, "bitbucket.example.com", ["~jdoe", "repo"] },
        // No scm, a wrong or missing context path, scm on ssh, a third segment, a password, a bare or doubled `~`.
        { "https://bitbucket.example.com/PROJ/repo.git", null, null, null },
        { "https://example.com/scm/PROJ/repo.git", "/bitbucket", null, null },
        { "https://example.com/other/scm/PROJ/repo.git", "/bitbucket", null, null },
        { "ssh://git@bitbucket.example.com:7999/scm/proj/repo.git", null, null, null },
        { "https://bitbucket.example.com/scm/PROJ/sub/repo.git", null, null, null },
        { "https://user:tok@bitbucket.example.com/scm/PROJ/repo.git", null, null, null },
        { "https://bitbucket.example.com/scm/~/repo.git", null, null, null },
        { "https://bitbucket.example.com/scm/PROJ/~repo.git", null, null, null },
    };

    // Bitbucket Data Center wants scm and the context path on https, neither on ssh, then a project and a repo.
    [Theory]
    [MemberData(nameof(BitbucketDataCenterUrls))]
    public void BitbucketDataCenterRepository(string url, string? basePath, string? host, string[]? path)
    {
        var expected = host is null ? null : new HostedRepository(host, path!);
        Assert.Equal(expected, BitbucketDCClient.RepositoryFromRemoteUrl(url, basePath));
    }

    // url, then the repository's path on dev.azure.com; a null path means the URL names no Azure DevOps repository.
    public static TheoryData<string, string[]?> AzureDevOpsUrls => new()
    {
        { "https://dev.azure.com/org/project/_git/repo", ["org", "project", "repo"] },
        { "https://org@dev.azure.com/org/project/_git/repo.git", ["org", "project", "repo"] },
        { "https://org.visualstudio.com/project/_git/repo", ["org", "project", "repo"] },
        { "https://Org.VisualStudio.com/DefaultCollection/project/_git/repo", ["org", "project", "repo"] },
        { "git@ssh.dev.azure.com:v3/org/project/repo", ["org", "project", "repo"] },
        { "ssh://git@ssh.dev.azure.com/v3/org/project/repo", ["org", "project", "repo"] },
        { "org@vs-ssh.visualstudio.com:v3/org/project/repo", ["org", "project", "repo"] },
        { "https://dev.azure.com/org/My%20Project/_git/my%20repo", ["org", "My Project", "my repo"] },
        { "git@ssh.dev.azure.com:v3/org/My%20Project/my%20repo", ["org", "My Project", "my repo"] },
        // A password, no `_git`, an extra segment, a wrong host or port, `v3` missing on ssh, `v3` on https or `_git`
        // on ssh, an ssh host on https, a two-label visualstudio.com host, a reserved character, a leading `_`, the
        // legacy short form without a project.
        { "https://user:pass@dev.azure.com/org/project/_git/repo", null },
        { "https://dev.azure.com/org/project/repo", null },
        { "https://dev.azure.com/org/project/_git/repo/extra", null },
        { "https://org.visualstudio.com/DefaultCollection/sub/project/_git/repo", null },
        { "https://dev.azure.example.com/org/project/_git/repo", null },
        { "https://dev.azure.com:8443/org/project/_git/repo", null },
        { "git@ssh.dev.azure.com:org/project/repo", null },
        { "https://dev.azure.com/v3/org/project/repo", null },
        { "git@ssh.dev.azure.com:v3/org/_git/repo", null },
        { "https://ssh.dev.azure.com/v3/org/project/repo", null },
        { "https://vs-ssh.visualstudio.com/project/_git/repo", null },
        { "https://app.vssps.visualstudio.com/project/_git/repo", null },
        { "https://dev.azure.com/org/project/_git/repo%3Fx", null },
        { "https://dev.azure.com/org/_project/_git/repo", null },
        { "https://org.visualstudio.com/DefaultCollection/_git/repo", null },
    };

    // Azure DevOps maps its https, legacy and ssh forms to org/project/repo on dev.azure.com.
    [Theory]
    [MemberData(nameof(AzureDevOpsUrls))]
    public void AzureDevOpsRepository(string url, string[]? path)
    {
        var expected = path is null ? null : new HostedRepository("dev.azure.com", path);
        Assert.Equal(expected, AzureDevOpsClient.RepositoryFromRemoteUrl(url));
    }

    // kind, url, base path, then the repository's host, owner and name (null: none).
    public static TheoryData<HostingKind, string, string?, string?, string?, string?> KindUrls => new()
    {
        { HostingKind.GitLab, "https://gitlab.com/group/sub/proj.git", null, "gitlab.com", "group/sub", "proj" },
        { HostingKind.GitLab, "https://example.com/gitlab/group/sub/proj.git", "gitlab", "example.com", "group/sub", "proj" },
        { HostingKind.GitLab, "git@example.com:group/sub/proj.git", "gitlab", "example.com", "group/sub", "proj" },
        { HostingKind.GitLab, "https://example.com/group/proj.git", "gitlab", null, null, null },
        { HostingKind.GitHub, "https://github.com/octo/hello.git", null, "github.com", "octo", "hello" },
        { HostingKind.GitHub, "git@ghe.example.com:Team/app.git", "ignored", "ghe.example.com", "Team", "app" },
        { HostingKind.GitHub, "https://gitlab.com/group/sub/proj.git", null, null, null, null },
        { HostingKind.BitbucketCloud, "git@bitbucket.org:ws/repo.git", null, "bitbucket.org", "ws", "repo" },
        { HostingKind.BitbucketCloud, "https://github.com/octo/hello.git", null, null, null, null },
        { HostingKind.BitbucketDataCenter, "https://example.com/bitbucket/scm/PROJ/repo.git", "bitbucket", "example.com", "PROJ", "repo" },
        { HostingKind.BitbucketDataCenter, "https://github.com/octo/hello.git", null, null, null, null },
        { HostingKind.AzureDevOps, "https://org.visualstudio.com/project/_git/repo", null, "dev.azure.com", "org/project", "repo" },
        { HostingKind.AzureDevOps, "https://github.com/octo/hello.git", null, null, null, null },
    };

    // An account's kind resolves its remotes: GitLab subgroups and base paths, GitHub's two segments as before (its
    // base path unused), Bitbucket Cloud's workspace and repository, Data Center's project and repo after its context
    // path, Azure DevOps's organization, project and repository on dev.azure.com.
    [Theory]
    [MemberData(nameof(KindUrls))]
    public void KindRepository(HostingKind kind, string url, string? basePath, string? host, string? owner, string? name)
    {
        var expected = host is null ? null : new HostedRepository(host, owner!, name!);
        Assert.Equal(expected, kind.RepositoryFromRemoteUrl(url, basePath));
        if (kind == HostingKind.GitHub)
            Assert.Equal(expected, GitHubClient.RepositoryFromRemoteUrl(url));
    }

    // A repository's path splits into owner and name, and the owner/name init round-trips.
    [Fact]
    public void RepositoryPath()
    {
        var repo = new HostedRepository("gitlab.com", ["group", "sub", "proj"]);
        Assert.Equal("group/sub", repo.Owner);
        Assert.Equal("proj", repo.Name);
        Assert.Equal(new HostedRepository("gitlab.com", "group/sub", "proj"), repo);
        var slashedName = new HostedRepository("github.com", "octo", "a/b");
        Assert.Equal(["octo", "a/b"], slashedName.Path);
        Assert.Equal("octo", slashedName.Owner);
        Assert.Equal("a/b", slashedName.Name);
    }
}
