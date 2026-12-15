// Security rows for the provider registry (HostingProviders): the token only ever goes to the account's own host
// (GitHub, GitLab, Bitbucket Cloud and Data Center, Azure DevOps), each asks the token provider once with no rejected token, the
// client keeps the account's cache entries under the key HostingCacheKey makes of (profile, account), a bent account
// host is refused, and a remote picks only the account on its own host. No Mac test spec (the Mac registry is App
// code, GitHubStore.swift at 76522de, with no HostingStoreTests there): these rows are Windows-only. Served by
// StubHandler, fake tokens, no network.
//
// The clients ForAsync makes always carry an account key, so their requests look up HostingCache.Shared: these rows
// run in the cache collection, which runs alone.
namespace Histq.Core.Tests;

[Collection(HostingCacheTests.Collection)]
public sealed class HostingProvidersTests
{
    private const string Token = GitHubClientTests.Token;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A token provider that hands out <see cref="Token"/> and records every <c>rejected</c> it was asked
    /// with.</summary>
    private sealed class Tokens
    {
        private readonly List<string?> _asked = [];

        public IReadOnlyList<string?> Asked
        {
            get
            {
                lock (_asked)
                    return [.. _asked];
            }
        }

        public HostingTokenProvider Provider => (rejected, _) =>
        {
            lock (_asked)
                _asked.Add(rejected);
            return Task.FromResult(Token);
        };
    }

    private static StubReply? Routes(StubRequest request) => request.Path switch
    {
        "/user" or "/api/v3/user" => StubReply.Json("""{"id": 1, "login": "octo"}"""),
        "/repos/octo/hello/labels" or "/api/v3/repos/octo/hello/labels" =>
            StubReply.Json("""[{"name": "bug", "color": "ffffff"}]"""),
        _ => null,
    };

    // A GitHub account's client talks to that account's host only: its API there gets the token (asked once, with no
    // rejected token), and a repository on any other host is refused unsent.
    [Theory]
    [InlineData("github.com", "api.github.com", "/user")]
    [InlineData("GHE.Example.com", "ghe.example.com", "/api/v3/user")]
    public async Task AGitHubClientSendsTheTokenOnlyToItsAccountsHost(string accountHost, string apiHost, string userPath)
    {
        using var stub = new StubHandler(Routes);
        var tokens = new Tokens();
        var account = new HostingAccount(HostingKind.GitHub, accountHost, "octo");

        var provider = await HostingProviders.ForAsync(account, Guid.NewGuid(), tokens.Provider, stub.Client, Ct);

        var client = Assert.IsType<GitHubClient>(provider);
        Assert.Equal(accountHost.ToLowerInvariant(), client.Host);
        Assert.Equal("octo", (await client.CurrentUserAsync(Ct)).Login);
        _ = await client.LabelsAsync(new HostedRepository(accountHost.ToLowerInvariant(), "octo", "hello"), Ct);
        foreach (var other in new[] { "evil.example", accountHost == "github.com" ? "ghe.example.com" : "github.com" })
        {
            Assert.Equal(
                HostingError.WrongHost(other),
                await Assert.ThrowsAsync<HostingError>(() => client.LabelsAsync(new HostedRepository(other, "octo", "hello"), Ct)));
        }

        Assert.Equal(new string?[] { null }, tokens.Asked);
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal(userPath, stub.Requests[0].Path);
        Assert.All(stub.Requests, request => GitHubClientTests.AssertTokenOnlyInHeader(request, apiHost));
        Assert.Empty(stub.Unmatched);
    }

    // A GitLab account (Self-Managed, under a base path) gets the GitLab client of its host and base path: the token
    // provider is asked once with no rejected token to tell an account without a token, then on each request; the token
    // goes only to that host's API under the base path, and a project on any other host is refused unsent.
    [Fact]
    public async Task AGitLabClientSendsTheTokenOnlyToItsAccountsHostAndBasePath()
    {
        using var stub = new StubHandler(request => request.Path == "/gitlab/api/v4/user"
            ? StubReply.Json("""{"id": 1, "username": "octo"}""")
            : null);
        var tokens = new Tokens();
        var account = new HostingAccount(HostingKind.GitLab, "Git.Example.com", "octo", "/gitlab/");

        var provider = await HostingProviders.ForAsync(account, Guid.NewGuid(), tokens.Provider, stub.Client, Ct);

        var client = Assert.IsType<GitLabClient>(provider);
        Assert.Equal("git.example.com", client.Host);
        Assert.Equal(["gitlab"], client.BasePath);
        Assert.Equal(new string?[] { null }, tokens.Asked);
        Assert.Equal("octo", (await client.CurrentUserAsync(Ct)).Login);
        Assert.Equal(
            HostingError.WrongHost("evil.example"),
            await Assert.ThrowsAsync<HostingError>(() => client.LabelsAsync(new HostedRepository("evil.example", "octo", "hello"), Ct)));
        Assert.Equal(new string?[] { null, null }, tokens.Asked);
        var request = Assert.Single(stub.Requests);
        Assert.Equal("/gitlab/api/v4/user", request.Path);
        GitHubClientTests.AssertTokenOnlyInHeader(request, "git.example.com");
        Assert.Empty(stub.Unmatched);
        Assert.Equal(
            new HostedRepository("git.example.com", ["group", "sub", "proj"]),
            HostingProviders.RepositoryFor(
                "https://git.example.com/gitlab/group/sub/proj.git",
                new Profile("Work", "#3366FF", new ProfileIdentity("Octo", "octo@histq.invalid")).WithAccount(account))?.Repository);
    }

    // A GitLab host or base path that is not plain is refused before the token provider is asked.
    [Theory]
    [InlineData("ho st", null)]
    [InlineData("git.example.com", "a/../b")]
    [InlineData("git.example.com", "a b")]
    public async Task ABentGitLabHostOrBasePathIsRefusedBeforeTheToken(string host, string? basePath)
    {
        using var stub = new StubHandler(Routes);
        var tokens = new Tokens();

        var error = await Assert.ThrowsAsync<HostingError>(() => HostingProviders.ForAsync(
            new HostingAccount(HostingKind.GitLab, host, "octo", basePath), Guid.NewGuid(), tokens.Provider, stub.Client, Ct));

        Assert.Equal(HostingError.InvalidHost(host), error);
        Assert.Empty(stub.Requests);
        Assert.Empty(tokens.Asked);
    }

    // A Bitbucket Cloud account gets the Bitbucket Cloud client: the token provider is asked once with no rejected
    // token to tell an account without a token, then on each request; the token goes only to api.bitbucket.org under
    // /2.0, and a repository on any other host is refused unsent.
    [Fact]
    public async Task ABitbucketCloudClientSendsTheTokenOnlyToItsAPI()
    {
        using var stub = new StubHandler(request => request.Path == "/2.0/user"
            ? StubReply.Json("""{"uuid": "{u1}", "display_name": "Octo", "nickname": "octo"}""")
            : null);
        var tokens = new Tokens();
        var account = new HostingAccount(HostingKind.BitbucketCloud, "Bitbucket.org", "octo");

        var provider = await HostingProviders.ForAsync(account, Guid.NewGuid(), tokens.Provider, stub.Client, Ct);

        var client = Assert.IsType<BitbucketCloudClient>(provider);
        Assert.Equal(new string?[] { null }, tokens.Asked);
        Assert.Equal("octo", (await client.CurrentUserAsync(Ct)).Login);
        Assert.Equal(
            HostingError.WrongHost("evil.example"),
            await Assert.ThrowsAsync<HostingError>(() => client.CollaboratorsAsync(new HostedRepository("evil.example", ["ws", "repo"]), Ct)));
        Assert.Equal(new string?[] { null, null }, tokens.Asked);
        var request = Assert.Single(stub.Requests);
        Assert.Equal("/2.0/user", request.Path);
        GitHubClientTests.AssertTokenOnlyInHeader(request, "api.bitbucket.org");
        Assert.Empty(stub.Unmatched);
        Assert.Equal(
            new HostedRepository("bitbucket.org", ["ws", "repo"]),
            HostingProviders.RepositoryFor(
                "git@bitbucket.org:ws/repo.git",
                new Profile("Work", "#3366FF", new ProfileIdentity("Octo", "octo@histq.invalid")).WithAccount(account))?.Repository);
    }

    // A Bitbucket Data Center account (under a context path) gets the Data Center client of its host and base path:
    // the token provider is asked once with no rejected token, then on each request; the token goes only under that
    // host's /<base path>/rest/, and a repository on any other host is refused unsent.
    [Fact]
    public async Task ABitbucketDataCenterClientSendsTheTokenOnlyToItsAccountsHostAndBasePath()
    {
        using var stub = new StubHandler(request => request.Path switch
        {
            "/bitbucket/rest/api/latest/application-properties" => StubReply.Json(
                """{"version": "8.19.1", "displayName": "Bitbucket"}""",
                headers: new Dictionary<string, string> { ["X-AUSERNAME"] = "octo" }),
            "/bitbucket/rest/api/latest/users" => StubReply.Json(
                """{"size": 1, "limit": 100, "start": 0, "isLastPage": true, "values": [{"name": "octo", "id": 1, "displayName": "Octo", "slug": "octo"}]}"""),
            _ => null,
        });
        var tokens = new Tokens();
        var account = new HostingAccount(HostingKind.BitbucketDataCenter, "BB.Example.com", "octo", "/bitbucket/");

        var provider = await HostingProviders.ForAsync(account, Guid.NewGuid(), tokens.Provider, stub.Client, Ct);

        var client = Assert.IsType<BitbucketDCClient>(provider);
        Assert.Equal("bb.example.com", client.Host);
        Assert.Equal(["bitbucket"], client.BasePath);
        Assert.Equal(new string?[] { null }, tokens.Asked);
        Assert.Equal("octo", (await client.CurrentUserAsync(Ct)).Login);
        Assert.Equal(
            HostingError.WrongHost("evil.example"),
            await Assert.ThrowsAsync<HostingError>(() => client.CollaboratorsAsync(new HostedRepository("evil.example", ["PROJ", "repo"]), Ct)));
        Assert.Equal(new string?[] { null, null, null }, tokens.Asked);
        Assert.Equal(
            ["/bitbucket/rest/api/latest/application-properties", "/bitbucket/rest/api/latest/users"],
            stub.Requests.Select(request => request.Path));
        Assert.All(stub.Requests, request => GitHubClientTests.AssertTokenOnlyInHeader(request, "bb.example.com"));
        Assert.Empty(stub.Unmatched);
        Assert.Equal(
            new HostedRepository("bb.example.com", ["PROJ", "repo"]),
            HostingProviders.RepositoryFor(
                "https://bb.example.com/bitbucket/scm/PROJ/repo.git",
                new Profile("Work", "#3366FF", new ProfileIdentity("Octo", "octo@histq.invalid")).WithAccount(account))?.Repository);
    }

    // A Bitbucket Data Center host or base path that is not plain is refused before the token provider is asked.
    [Theory]
    [InlineData("ho st", null)]
    [InlineData("bb.example.com@evil.example", null)]
    [InlineData("bb.example.com", "a/../b")]
    [InlineData("bb.example.com", "a b")]
    public async Task ABentBitbucketDataCenterHostOrBasePathIsRefusedBeforeTheToken(string host, string? basePath)
    {
        using var stub = new StubHandler(Routes);
        var tokens = new Tokens();

        var error = await Assert.ThrowsAsync<HostingError>(() => HostingProviders.ForAsync(
            new HostingAccount(HostingKind.BitbucketDataCenter, host, "octo", basePath), Guid.NewGuid(), tokens.Provider,
            stub.Client, Ct));

        Assert.Equal(HostingError.InvalidHost(host), error);
        Assert.Empty(stub.Requests);
        Assert.Empty(tokens.Asked);
    }

    // An Azure DevOps account gets the Azure DevOps client: the token provider is asked once with no rejected token,
    // then on each request; the token goes only under https://dev.azure.com/<org> and to the token's user's profile
    // under https://app.vssps.visualstudio.com/_apis, never to the legacy <org>.visualstudio.com host (a remote form
    // only), the ssh host or any other host, whose repository is refused unsent. Every Azure DevOps remote form picks the
    // account on dev.azure.com.
    [Fact]
    public async Task AnAzureDevOpsClientSendsTheTokenOnlyToItsOrganizationAndProfileAPIs()
    {
        const string Repo = "/fabrikam/Web/_apis/git/repositories/app";
        using var stub = new StubHandler(request => request.Path switch
        {
            "/_apis/profile/profiles/me" => StubReply.Json(
                """{"id": "d6245f20-2af8-44f4-9451-8107cb2767db", "displayName": "Jane Doe", "emailAddress": "jane@example.com"}"""),
            Repo => StubReply.Json("""{"id": "r1", "name": "app", "defaultBranch": "refs/heads/main"}"""),
            _ => null,
        });
        var tokens = new Tokens();
        var account = new HostingAccount(HostingKind.AzureDevOps, "Dev.Azure.com", "jane");

        var provider = await HostingProviders.ForAsync(account, Guid.NewGuid(), tokens.Provider, stub.Client, Ct);

        var client = Assert.IsType<AzureDevOpsClient>(provider);
        Assert.Equal(new string?[] { null }, tokens.Asked);
        Assert.Equal("jane@example.com", (await client.CurrentUserAsync(Ct)).Login);
        var repo = new HostedRepository("dev.azure.com", ["fabrikam", "Web", "app"]);
        Assert.Equal("main", (await client.RepositoryInfoAsync(repo, Ct)).DefaultBranch);
        foreach (var host in new[] { "evil.example", "fabrikam.visualstudio.com", "ssh.dev.azure.com" })
        {
            Assert.Equal(
                HostingError.WrongHost(host),
                await Assert.ThrowsAsync<HostingError>(() => client.RepositoryInfoAsync(repo with { Host = host }, Ct)));
        }

        Assert.Equal(new string?[] { null, null, null }, tokens.Asked);
        Assert.Collection(
            stub.Requests,
            request =>
            {
                Assert.Equal("/_apis/profile/profiles/me", request.Path);
                GitHubClientTests.AssertTokenOnlyInHeader(request, "app.vssps.visualstudio.com");
            },
            request =>
            {
                Assert.Equal(Repo, request.Path);
                GitHubClientTests.AssertTokenOnlyInHeader(request, "dev.azure.com");
            });
        Assert.Empty(stub.Unmatched);
        var profile = new Profile("Work", "#3366FF", new ProfileIdentity("Octo", "octo@histq.invalid")).WithAccount(account);
        foreach (var url in new[]
                 {
                     "https://fabrikam@dev.azure.com/fabrikam/Web/_git/app", "git@ssh.dev.azure.com:v3/fabrikam/Web/app",
                     "https://fabrikam.visualstudio.com/DefaultCollection/Web/_git/app",
                 })
        {
            Assert.Equal("dev.azure.com", HostingProviders.AccountHost(url));
            Assert.Equal(repo, HostingProviders.RepositoryFor(url, profile)?.Repository);
        }
    }

    // The client keeps the account's lists under HostingCacheKey(profile, account): a second client of the same
    // profile and account reads them from there, a key made the same way drops them, and another profile or login
    // never shares them.
    [Fact]
    public async Task TheClientsCacheKeyIsTheAccountsKey()
    {
        using var stub = new StubHandler(Routes);
        var tokens = new Tokens();
        var profile = Guid.NewGuid();
        var account = new HostingAccount(HostingKind.GitHub, "github.com", "octo");
        var repo = new HostedRepository("github.com", "octo", "hello");
        async Task<int> ReadsAfter(HostingAccount readAs, Guid profileId)
        {
            var client = await HostingProviders.ForAsync(readAs, profileId, tokens.Provider, stub.Client, Ct);
            _ = await client!.LabelsAsync(repo, Ct);
            return stub.Requests.Count;
        }

        Assert.Equal(1, await ReadsAfter(account, profile));
        Assert.Equal(1, await ReadsAfter(account, profile));
        Assert.Equal(1, await ReadsAfter(account with { Host = "GitHub.com" }, profile));
        HostingCache.Shared.Forget(["labels"], new HostingCacheKey(profile, account), repo);
        Assert.Equal(2, await ReadsAfter(account, profile));
        Assert.Equal(3, await ReadsAfter(account, Guid.NewGuid()));
        Assert.Equal(4, await ReadsAfter(account with { Login = "mona" }, profile));
        Assert.Equal(4, await ReadsAfter(account, profile));
    }

    // A bent account host is refused before any client exists: a GitHub host that is not plain, a Bitbucket Cloud
    // account off bitbucket.org, an Azure DevOps account off dev.azure.com.
    [Theory]
    [InlineData(HostingKind.GitHub, "ho st")]
    [InlineData(HostingKind.GitHub, "github.com@evil.example")]
    [InlineData(HostingKind.GitHub, "*.example.com")]
    [InlineData(HostingKind.BitbucketCloud, "bitbucket.example.com")]
    [InlineData(HostingKind.BitbucketCloud, "bitbucket.org.evil.example")]
    [InlineData(HostingKind.AzureDevOps, "azure.example.com")]
    [InlineData(HostingKind.AzureDevOps, "dev.azure.com.evil.example")]
    [InlineData(HostingKind.AzureDevOps, "fabrikam.visualstudio.com")]
    public async Task ABentAccountHostIsRefused(HostingKind kind, string host)
    {
        using var stub = new StubHandler(Routes);
        var tokens = new Tokens();

        var error = await Assert.ThrowsAsync<HostingError>(() => HostingProviders.ForAsync(
            new HostingAccount(kind, host, "octo"), Guid.NewGuid(), tokens.Provider, stub.Client, Ct));

        Assert.Equal(HostingError.InvalidHost(host), error);
        Assert.Empty(stub.Requests);
        // Bitbucket Cloud and Azure DevOps check the host before they ask for a token.
        if (kind != HostingKind.GitHub)
            Assert.Empty(tokens.Asked);
    }

    // What the token provider throws (no token stored, a refresh refused) comes out of ForAsync as it is.
    [Fact]
    public async Task ATokenProviderFailureComesOutAsItIs()
    {
        var failure = HostingError.Unauthorized();
        var thrown = await Assert.ThrowsAsync<HostingError>(() => HostingProviders.ForAsync(
            new HostingAccount(HostingKind.GitHub, "github.com", "octo"), Guid.NewGuid(), (_, _) => throw failure,
            ct: Ct));
        // The same object, not an equal one: HostingError compares by value, so a fresh Unauthorized() would pass Equal.
        Assert.Same(failure, thrown);
    }

    private static readonly Profile Work = new Profile("Work", "#3366FF", new ProfileIdentity("Octo", "octo@histq.invalid"))
        .WithAccount(new HostingAccount(HostingKind.GitHub, "github.com", "octo"))
        .WithAccount(new HostingAccount(HostingKind.GitHub, "GHE.example.com", "team-octo"));

    // A remote picks the profile's account on the remote's own host (hosts compare case-insensitively); its kind reads
    // the URL.
    [Theory]
    [InlineData("https://github.com/octo/hello.git", "github.com", "octo", "hello", "octo")]
    [InlineData("git@ghe.example.com:Team/app.git", "ghe.example.com", "Team", "app", "team-octo")]
    [InlineData("https://GHE.Example.com/team/app", "ghe.example.com", "team", "app", "team-octo")]
    public void ARemotePicksTheAccountOnItsOwnHost(string url, string host, string owner, string name, string login)
    {
        var found = HostingProviders.RepositoryFor(url, Work);

        Assert.NotNull(found);
        Assert.Equal(new HostedRepository(host, owner, name), found.Value.Repository);
        Assert.Equal(login, found.Value.Account.Login);
        Assert.Equal(host, found.Value.Account.Host.ToLowerInvariant());
        Assert.Equal(host, HostingProviders.AccountHost(url));
    }

    // No account on the remote's host, a host hidden behind userinfo, a host that only ends like an account's, a
    // local path, or a URL that names no repository there: no account is picked, so no token goes anywhere.
    [Theory]
    [InlineData("https://evil.example/octo/hello.git")]
    [InlineData("https://github.com@evil.example/octo/hello.git")]
    [InlineData("https://notgithub.com/octo/hello.git")]
    [InlineData("https://github.com.evil.example/octo/hello.git")]
    [InlineData("https://gitlab.com/octo/hello.git")]
    [InlineData("https://github.com/group/sub/proj.git")]
    [InlineData("/srv/repos/hello.git")]
    [InlineData("C:\\repos\\hello")]
    public void ARemoteOffEveryAccountsHostPicksNone(string url) => Assert.Null(HostingProviders.RepositoryFor(url, Work));

    // A profile without accounts picks none, even for github.com.
    [Fact]
    public void AProfileWithoutAccountsPicksNone() => Assert.Null(HostingProviders.RepositoryFor(
        "https://github.com/octo/hello.git", new Profile("Home", "#000000", new ProfileIdentity("A", "a@histq.invalid"))));
}
