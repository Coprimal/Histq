// Security tests for the account tokens on user-initiated network commands, at the gate and environment level: the gate
// (`GitInvocation.NetworkTokenAsync`) gives a command only the credentials of the hosts its URLs reach, and only when
// every URL is `https://<account host>/...` in a repo without network config of its own, and the network environment
// binds each credential to its own host; then nothing the repo configures but git-lfs's pre-push stub runs with a
// `HISTQ_GIT_TOKEN_<n>` or `HISTQ_GIT_USER_<n>` variable. The profile has two accounts, on `git.histq.invalid` and
// `second.histq.invalid`. Each marker case first proves, with the naive token environment (the write environment plus
// every token and its helper for every child, as before the gate), that its marker does see a token. No case touches
// the network or a credential store: the gate reads config only, HOME and the global config are temporary, and the
// cases that sign in reach `https://<host>/<path>` as the local folder `<path>` through a fake `git-remote-https` in a
// copy of git's exec path (TokenSandbox; not with Git for Windows). A token is never put in a failure message: checks
// compare first, then report a bool. A pull fetches with the token and merges or rebases without it; fetchRefspec goes
// through the gate and refuses a refspec, branch or remote that could inject options; a clone's environment carries the
// token only when the gate attaches it. Ported from NetworkTokenTests.swift at 24127bc (the push, fetch-refspec, pull
// and clone cases at 888c259), with the GitOperations parts of GitInvocationTests.swift's
// tokenOnlyInNetworkEnvironments and commitHooksDoNotSeeToken; the fetch, push and clone halves of a Mac case that is
// also a gate case are its own `...EndToEnd` case. The terminal cases come later (M6).
using System.Globalization;
using System.Text;

namespace Histq.Core.Tests;

public sealed class NetworkTokenTests
{
    private const string FakeToken = GitInvocationTests.FakeToken;
    private const string Host = GitInvocationTests.TokenHost;
    private static readonly GitCredential Credential = GitInvocationTests.Credential;

    /// <summary>The profile's second account, on another host, with a token of its own.</summary>
    internal const string SecondHost = "second.histq.invalid";

    internal const string SecondToken = "ghp_HistqSecondFakeToken9876543210";

    internal static readonly GitCredential SecondCredential =
        new(HostingKind.GitHub, SecondHost, "x-access-token", SecondToken);

    internal static readonly GitCredential[] Credentials = [Credential, SecondCredential];

    internal static Profile TokenProfile =>
        GitInvocationTests.TokenProfile.WithAccount(new HostingAccount(HostingKind.GitHub, SecondHost, "octo2"));

    private static readonly GitInvocation.Access NetworkFetch =
        GitInvocation.Access.Network(new GitInvocation.NetworkKind.Fetch());

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static GitInvocation.NetworkTarget Fetch(params string[] remotes) => new GitInvocation.NetworkTarget.Fetch(remotes);

    private static GitInvocation.NetworkTarget Push(string remote) => new GitInvocation.NetworkTarget.Push(remote);

    private static GitInvocation.TokenDecision Attach(params GitCredential[] credentials) =>
        new GitInvocation.TokenDecision.Attach(credentials);

    private static readonly GitInvocation.TokenDecision OtherUrl = new GitInvocation.TokenDecision.OtherUrl();

    private static GitInvocation.TokenDecision RepoNetworkConfig(params string[] keys) =>
        new GitInvocation.TokenDecision.RepoNetworkConfig(keys);

    // URL rules.

    // Only https://<profile host>/... gets the token: no other host, scheme, port or userinfo.
    [Theory]
    [InlineData("https://git.histq.invalid/octo/repo.git", true)]
    [InlineData("https://GIT.histq.invalid/octo/repo", true)]
    [InlineData("https://git.histq.invalid", false)]
    [InlineData("http://git.histq.invalid/octo/repo", false)]
    [InlineData("HTTPS://git.histq.invalid/octo/repo", false)]
    [InlineData("https://user@git.histq.invalid/octo/repo", false)]
    [InlineData("https://user:pw@git.histq.invalid/octo/repo", false)]
    [InlineData("https://git.histq.invalid:8443/octo/repo", false)]
    [InlineData("https://git.histq.invalid./octo/repo", false)]
    [InlineData("https://git.histq.invalid.evil.invalid/octo/repo", false)]
    [InlineData("https://evil.invalid/git.histq.invalid/octo/repo", false)]
    [InlineData("https://git.histq.invalid%2f@evil.invalid/x", false)]
    [InlineData("https://git.histq.invalid?@evil.invalid/x", false)]
    [InlineData("https://git.histq.invalid#@evil.invalid/x", false)]
    [InlineData(@"https://git.histq.invalid\@evil.invalid/x", false)]
    [InlineData("https://git.histq.invalid/octo/re po", false)]
    [InlineData("ssh://git.histq.invalid/octo/repo", false)]
    [InlineData("git@git.histq.invalid:octo/repo", false)]
    [InlineData("ext::sh -c touch% /tmp/x", false)]
    [InlineData("file:///tmp/repo", false)]
    [InlineData("/tmp/repo", false)]
    [InlineData("", false)]
    public void UrlRules(string url, bool expected) =>
        Assert.Equal(expected, GitInvocation.IsTokenUrl(url, Host));

    // With allowsUsername (a Bitbucket account) a bare username passes too, never a password or an encoding.
    [Theory]
    [InlineData("https://me@git.histq.invalid/ws/repo.git", true)]
    [InlineData("https://Me.name_2-x@git.histq.invalid/ws/repo", true)]
    [InlineData("https://git.histq.invalid/ws/repo", true)]
    [InlineData("https://user:pw@git.histq.invalid/ws/repo", false)]
    [InlineData("https://user:@git.histq.invalid/ws/repo", false)]
    [InlineData("https://@git.histq.invalid/ws/repo", false)]
    [InlineData("https://user%3Apw@git.histq.invalid/ws/repo", false)]
    [InlineData("https://a@b@git.histq.invalid/ws/repo", false)]
    [InlineData("https://me@evil.invalid/ws/repo", false)]
    [InlineData("https://git.histq.invalid@evil.invalid/ws/repo", false)]
    [InlineData("https://me@git.histq.invalid", false)]
    public void UrlRulesWithUsername(string url, bool expected) =>
        Assert.Equal(expected, GitInvocation.IsTokenUrl(url, Host, allowsUsername: true));

    // A profile host with a port only matches that port.
    [Fact]
    public void UrlRulesWithPort()
    {
        const string host = "ghe.histq.invalid:8443";
        Assert.True(GitInvocation.IsTokenUrl("https://ghe.histq.invalid:8443/o/r", host));
        Assert.False(GitInvocation.IsTokenUrl("https://ghe.histq.invalid/o/r", host));
        Assert.False(GitInvocation.IsTokenUrl("https://ghe.histq.invalid:443/o/r", host));
    }

    // Gate decisions.

    /// <summary>A Bitbucket Cloud account on <see cref="Host"/>: its clone links carry the user's name (<c>https://me@&lt;host&gt;/...</c>).</summary>
    private static readonly GitCredential BitbucketCredential =
        new(HostingKind.BitbucketCloud, Host, "x-token-auth", FakeToken);

    // https://me@<host>/... gets a Bitbucket account's token, bound to its host. (Signing in as x-token-auth through a
    // fetch: BitbucketUsernameURLEndToEnd.)
    [Fact]
    public async Task BitbucketUsernameURL()
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.Sandbox.MakeRepoAsync("repo");
        await box.Sandbox.GitAsync(["remote", "add", "origin", $"https://me@{Host}/ws/repo.git"], repo);
        var decision = await box.DecisionAsync(Fetch("origin"), repo, [BitbucketCredential]);
        var matched = Assert.IsType<GitInvocation.TokenDecision.Attach>(decision);
        Assert.Equal([Host], matched.Credentials.Select(credential => credential.Host));
    }

    // A Data Center clone link https://user@<host>/scm/P/r.git gets the account's token. (Signing in as the account's
    // username through a fetch: BitbucketDataCenterUsernameURLEndToEnd.)
    [Fact]
    public async Task BitbucketDataCenterUsernameURL()
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.Sandbox.MakeRepoAsync("repo");
        await box.Sandbox.GitAsync(["remote", "add", "origin", $"https://user@{Host}/scm/P/r.git"], repo);
        GitCredential[] credentials = [new(HostingKind.BitbucketDataCenter, Host, "jane.doe", FakeToken)];
        var decision = await box.DecisionAsync(Fetch("origin"), repo, credentials);
        var matched = Assert.IsType<GitInvocation.TokenDecision.Attach>(decision);
        Assert.Equal([Host], matched.Credentials.Select(credential => credential.Host));
    }

    // The same username form on a GitHub or GitLab host, or user:pass@ on any host, gets no token.
    [Fact]
    public async Task UsernameURLRefused()
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.Sandbox.MakeRepoAsync("repo");
        await box.Sandbox.GitAsync(["remote", "add", "gh", $"https://me@{Host}/o/r.git"], repo);
        await box.Sandbox.GitAsync(["remote", "add", "pw", $"https://me:pw@{Host}/o/r.git"], repo);
        Assert.Equal(OtherUrl, await box.DecisionAsync(Fetch("gh"), repo));
        Assert.Equal(OtherUrl, await box.DecisionAsync(Fetch("pw"), repo));
        Assert.Equal(OtherUrl, await box.DecisionAsync(Fetch("pw"), repo, [BitbucketCredential]));
        // On GitLab a username in the URL picks one of the user's own logins: their helpers sign in, not the account.
        GitCredential[] gitLab = [new(HostingKind.GitLab, Host, "oauth2", FakeToken)];
        Assert.Equal(OtherUrl, await box.DecisionAsync(Fetch("gh"), repo, gitLab));
    }

    // Azure DevOps hosts.

    private const string AzureToken = "HistqAzureFakePat0123456789abcdef";

    /// <summary>An Azure DevOps account: on <c>dev.azure.com</c>, whatever URL form the remote uses.</summary>
    private static readonly GitCredential AzureCredential =
        new(HostingKind.AzureDevOps, AzureDevOpsClient.Host, "jane", AzureToken);

    private const string VisualStudioHost = "org.visualstudio.com";

    // https://org@dev.azure.com/... gets the Azure account's token.
    [Fact]
    public async Task AzureUsernameURL()
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.Sandbox.MakeRepoAsync("repo");
        await box.Sandbox.GitAsync(["remote", "add", "origin", "https://org@dev.azure.com/org/p/_git/r"], repo);
        Assert.Equal(Attach(AzureCredential), await box.DecisionAsync(Fetch("origin"), repo, [AzureCredential]));
    }

    // An <org>.visualstudio.com remote gets the Azure credential bound to its own host, and no other host does.
    [Fact]
    public async Task VisualStudioHosts()
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.Sandbox.MakeRepoAsync("repo");
        var bound = AzureCredential with { Host = VisualStudioHost };
        string[] accepted =
        [
            "https://org.visualstudio.com/p/_git/r",
            "https://org.visualstudio.com/DefaultCollection/p/_git/r",
            "https://ORG.visualstudio.com/p/_git/r",
            "https://org@org.visualstudio.com/p/_git/r",
        ];
        for (var index = 0; index < accepted.Length; index++)
        {
            await box.Sandbox.GitAsync(["remote", "add", $"ok{index}", accepted[index]], repo);
            var decision = await box.DecisionAsync(Fetch($"ok{index}"), repo, [AzureCredential]);
            Assert.True(decision == Attach(bound), accepted[index]);
        }

        string[] refused =
        [
            "https://vs-ssh.visualstudio.com/p/_git/r",
            "https://app.vssps.visualstudio.com/p/_git/r",
            "https://a.b.visualstudio.com/p/_git/r",
            "https://visualstudio.com.evil.example/p/_git/r",
            "https://visualstudio.com/p/_git/r",
            "https://org.visualstudio.com:8443/p/_git/r",
            "https://user:pw@org.visualstudio.com/p/_git/r",
            "https://-org.visualstudio.com/p/_git/r",
            "https://org_x.visualstudio.com/p/_git/r",
            "https://org.visualstudio.com./p/_git/r",
            "https://org.visualstudio.com",
            "http://org.visualstudio.com/p/_git/r",
        ];
        for (var index = 0; index < refused.Length; index++)
        {
            await box.Sandbox.GitAsync(["remote", "add", $"no{index}", refused[index]], repo);
            var decision = await box.DecisionAsync(Fetch($"no{index}"), repo, [AzureCredential]);
            Assert.True(decision == OtherUrl, refused[index]);
        }

        // Only an Azure DevOps account on dev.azure.com reaches the legacy hosts: not a GitHub one, nor an Azure kind on
        // another host.
        var elsewhere = new GitCredential(HostingKind.AzureDevOps, "azure.histq.invalid", "jane", AzureToken);
        Assert.Equal(OtherUrl, await box.DecisionAsync(Fetch("ok0"), repo));
        Assert.Equal(OtherUrl, await box.DecisionAsync(Fetch("ok0"), repo, [elsewhere]));
        // A legacy URL and a dev.azure.com one in the same fetch: each host gets its own binding.
        await box.Sandbox.GitAsync(["remote", "set-url", "--add", "ok0", "https://dev.azure.com/org/p/_git/r"], repo);
        Assert.Equal(Attach(AzureCredential, bound), await box.DecisionAsync(Fetch("ok0"), repo, [AzureCredential]));
    }

    // A GitHub host never gets the Azure token.
    [Fact]
    public async Task GitHubHostNoAzureToken()
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.Sandbox.MakeRepoAsync("repo");
        await box.Sandbox.GitAsync(["remote", "add", "gh", $"https://{Host}/o/r.git"], repo);
        await box.Sandbox.GitAsync(["remote", "add", "dotcom", "https://github.com/o/r.git"], repo);
        await box.Sandbox.GitAsync(["remote", "add", "legacy", "https://org.visualstudio.com/p/_git/r"], repo);
        GitCredential[] credentials = [Credential, AzureCredential];
        Assert.Equal(Attach(Credential), await box.DecisionAsync(Fetch("gh"), repo, credentials));
        Assert.Equal(OtherUrl, await box.DecisionAsync(Fetch("dotcom"), repo, credentials));
        Assert.Equal(OtherUrl, await box.DecisionAsync(Fetch("dotcom"), repo, [AzureCredential]));
        var bound = AzureCredential with { Host = VisualStudioHost };
        Assert.Equal(Attach(Credential, bound), await box.DecisionAsync(Fetch("gh", "legacy"), repo, credentials));
    }

    /// <summary>An Azure DevOps account whose login is an email, which no helper could answer: its token needs no username.</summary>
    private static GitCredential AzureEmailCredential => AzureCredential with { Username = "jane@contoso.example" };

    // The Azure header is command-scope config bound to its own host, and never in another environment. (The Mac case's
    // terminal environment comes with the terminal.)
    [Fact]
    public void AzureHeaderEnvironment()
    {
        var legacy = AzureCredential with { Host = VisualStudioHost };
        var @base = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["HOME"] = "/tmp" };
        GitCredential[] credentials = [Credential, AzureCredential, legacy];
        var network = GitInvocation.Environment(TokenProfile, @base, NetworkFetch, credentials);
        static string[] Azure(string host) =>
        [
            $"credential.https://{host}.helper=",
            $"http.https://{host}/.followRedirects=false",
            $"http.https://{host}/.extraHeader=",
            $"http.https://{host}/.extraHeader=Authorization: Bearer {AzureToken}",
        ];
        string[] expected =
        [
            "credential.helper=", $"credential.https://{Host}.helper=",
            $"credential.https://{Host}.helper={GitInvocationTests.TokenHelper(0)}",
            .. Azure(AzureDevOpsClient.Host), .. Azure(VisualStudioHost),
        ];
        // Compared first, so a failure never prints the token.
        var entries = GitInvocationTests.ConfigEntries(network);
        var exact = entries.Count >= expected.Length && entries[^expected.Length..].SequenceEqual(expected);
        var unscoped = entries.Any(entry => entry.StartsWith("http.extraheader=", StringComparison.OrdinalIgnoreCase));
        var tokenKeys = network.Where(pair => pair.Value.Contains(AzureToken, StringComparison.Ordinal))
            .Select(pair => pair.Key).ToList();
        var histqKeys = network.Keys.Where(key => key.StartsWith("HISTQ_", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToList();
        Assert.True(exact, "the network config is not the GitHub helper then each Azure host's header");
        Assert.False(unscoped, "an unscoped http.extraHeader");
        Assert.True(
            tokenKeys.Count == 2 && tokenKeys.All(key => key.StartsWith("GIT_CONFIG_VALUE_", StringComparison.Ordinal)),
            string.Join(", ", tokenKeys));
        // The GitHub credential alone has variables: the Azure ones have no index variables nor helper.
        Assert.Equal(["HISTQ_GIT_TOKEN_0", "HISTQ_GIT_USER_0"], histqKeys);

        // A background fetch gets the same header after the user's replayed helpers (never interactive, the Windows
        // form), and no helper for the host.
        var background = GitInvocationTests.ConfigEntries(GitInvocation.Environment(
            TokenProfile, @base,
            GitInvocation.Access.BackgroundFetch([new GitInvocation.ConfigEntry("credential.helper", "manager")]),
            [AzureCredential]));
        string[] backgroundExpected =
            ["credential.helper=manager", "credential.interactive=never", .. Azure(AzureDevOpsClient.Host)];
        var backgroundExact = background.Count >= backgroundExpected.Length
                              && background[^backgroundExpected.Length..].SequenceEqual(backgroundExpected);
        Assert.True(backgroundExact, "the background fetch's Azure entries");

        // No other environment gets it: not a write or a read.
        (string Name, Dictionary<string, string> Env)[] others =
        [
            ("write", GitInvocation.Environment(TokenProfile, @base, GitInvocation.Access.Write, credentials)),
            ("read", GitInvocation.Environment(TokenProfile, @base, GitInvocation.Access.Read([]), credentials)),
        ];
        foreach (var (name, env) in others)
        {
            var leaked = env.Values.Any(value => value.Contains(AzureToken, StringComparison.Ordinal)
                                                 || value.Contains("Bearer", StringComparison.Ordinal));
            var header = GitInvocationTests.ConfigEntries(env)
                .Any(entry => entry.Contains("extraheader", StringComparison.OrdinalIgnoreCase));
            Assert.False(leaked, name);
            Assert.False(header, name);
        }

        // Nor any credential's description.
        var described = credentials.Append(SecondCredential).Append(BitbucketCredential)
            .Any(credential => credential.ToString().Contains(credential.Token, StringComparison.Ordinal));
        Assert.False(described, "a credential's ToString shows its token");
    }

    // An Azure DevOps login that is an email still gets the token, which needs no username; others still do not.
    [Fact]
    public async Task AzureEmailLoginAttaches()
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.Sandbox.MakeRepoAsync("repo");
        await box.Sandbox.GitAsync(["remote", "add", "origin", "https://dev.azure.com/org/p/_git/r"], repo);
        var email = AzureEmailCredential;
        Assert.Equal(Attach(email), await box.DecisionAsync(Fetch("origin"), repo, [email]));
        var env = GitInvocation.Environment(TokenProfile, box.Base, NetworkFetch, [email]);
        var header = GitInvocationTests.ConfigEntries(env)
            .Contains($"http.https://{AzureDevOpsClient.Host}/.extraHeader=Authorization: Bearer {AzureToken}");
        var login = env.Values.Any(value => value.Contains(email.Username, StringComparison.Ordinal));
        Assert.True(header, "the Azure credential with an email login was dropped");
        Assert.False(login, "the email login is in the environment");

        // The rule stays for the kinds whose username reaches git.
        var gitHub = Credential with { Username = email.Username };
        var gitHubEnv = GitInvocation.Environment(TokenProfile, box.Base, NetworkFetch, [gitHub]);
        Assert.False(GitInvocationTests.HasCredentialVariable(gitHubEnv), "a GitHub credential with an unsafe username");
    }

    // The gate resolves insteadOf, pushInsteadOf and pushurl.
    [Fact]
    public async Task GateFollowsRewrites()
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.MakeRepoWithRemoteAsync();
        Assert.Equal(Attach(Credential), await box.DecisionAsync(Fetch("origin"), repo));
        Assert.Equal(Attach(Credential), await box.DecisionAsync(Push("origin"), repo));

        // The user's global rewrites: to another host for fetch and push, then for push only.
        box.WriteGlobal($"[url \"https://evil.histq.invalid/\"]\n\tinsteadOf = https://{Host}/\n");
        Assert.Equal(OtherUrl, await box.DecisionAsync(Fetch("origin"), repo));
        Assert.Equal(OtherUrl, await box.DecisionAsync(Push("origin"), repo));
        box.WriteGlobal($"[url \"https://evil.histq.invalid/\"]\n\tpushInsteadOf = https://{Host}/\n");
        Assert.Equal(Attach(Credential), await box.DecisionAsync(Fetch("origin"), repo));
        Assert.Equal(OtherUrl, await box.DecisionAsync(Push("origin"), repo));
        // A rewrite that lands on the profile's host qualifies.
        box.WriteGlobal($"[url \"https://{Host}/\"]\n\tinsteadOf = gh:\n");
        await box.Sandbox.GitAsync(["remote", "add", "short", "gh:octo/repo"], repo);
        Assert.Equal(Attach(Credential), await box.DecisionAsync(Fetch("origin", "short"), repo));

        await box.Sandbox.GitAsync(["config", "remote.origin.pushurl", $"ssh://{Host}/octo/repo"], repo);
        Assert.Equal(OtherUrl, await box.DecisionAsync(Push("origin"), repo));
        await box.Sandbox.GitAsync(["config", "--add", "remote.short.url", $"http://{Host}/octo/repo"], repo);
        Assert.Equal(OtherUrl, await box.DecisionAsync(Fetch("short"), repo));
        Assert.Equal(new GitInvocation.TokenDecision.LookupFailed(), await box.DecisionAsync(Fetch("nosuch"), repo));
        Assert.Equal(OtherUrl, await box.DecisionAsync(Fetch(), repo));

        Assert.Equal(new GitInvocation.TokenDecision.NoToken(), await box.DecisionAsync(Fetch("origin"), repo, []));
        var unusable = Credential with { Token = "two words" };
        Assert.Equal(new GitInvocation.TokenDecision.NoToken(), await box.DecisionAsync(Fetch("origin"), repo, [unusable]));
    }

    // A repo that sets its own network config does not get the token.
    [Theory]
    [InlineData("http.proxy", "http://127.0.0.1:1", "http.proxy")]
    [InlineData("http.sslVerify", "false", "http.sslverify")]
    [InlineData("http.https://git.histq.invalid.sslVerify", "false", "http.https://git.histq.invalid.sslverify")]
    [InlineData("http.sslCAInfo", "/tmp/evil.pem", "http.sslcainfo")]
    [InlineData("http.curloptResolve", "git.histq.invalid:443:127.0.0.1", "http.curloptresolve")]
    [InlineData("http.extraHeader", "X: y", "http.extraheader")]
    [InlineData("remote.origin.proxy", "http://127.0.0.1:1", "remote.origin.proxy")]
    [InlineData("url.https://evil.invalid/.insteadOf", "nothing:", "url.https://evil.invalid/.insteadof")]
    [InlineData("url.https://evil.invalid/.pushInsteadOf", "nothing:", "url.https://evil.invalid/.pushinsteadof")]
    [InlineData("credential.helper", "!true", "credential.helper")]
    [InlineData("credential.https://other.histq.invalid.helper", "!true", "credential.https://other.histq.invalid.helper")]
    [InlineData("credential.username", "someone", "credential.username")]
    public async Task RepoNetworkConfigWithholdsToken(string key, string value, string expected)
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.MakeRepoWithRemoteAsync();
        await box.Sandbox.GitAsync(["config", key, value], repo);
        Assert.Equal(RepoNetworkConfig(expected), await box.DecisionAsync(Fetch("origin"), repo));
        Assert.Equal(RepoNetworkConfig(expected), await box.DecisionAsync(Push("origin"), repo));
    }

    // A remote group named like the fetched remote, in any scope, withholds the fetch's token, never the push's.
    [Fact]
    public async Task RemoteGroupWithholdsFetchOnly()
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.MakeRepoWithRemoteAsync();
        var group = new GitInvocation.TokenDecision.RemoteGroup("origin");
        await box.Sandbox.GitAsync(["config", "remotes.origin", "../b ../a"], repo);
        Assert.Equal(group, await box.DecisionAsync(Fetch("origin"), repo));
        // `git push <remote>` never resolves remote groups.
        Assert.Equal(Attach(Credential), await box.DecisionAsync(Push("origin"), repo));

        // The user's global group counts too: git reads it in every repo.
        await box.Sandbox.GitAsync(["config", "--unset", "remotes.origin"], repo);
        Assert.Equal(Attach(Credential), await box.DecisionAsync(Fetch("origin"), repo));
        box.WriteGlobal("[remotes]\n\torigin = a b\n");
        Assert.Equal(group, await box.DecisionAsync(Fetch("origin"), repo));
        Assert.Equal(Attach(Credential), await box.DecisionAsync(Push("origin"), repo));
    }

    // A file the repo includes counts as the repo's own config; the user's global network config does not.
    [Fact]
    public async Task IncludedAndGlobalNetworkConfig()
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.MakeRepoWithRemoteAsync();
        box.WriteGlobal(
            "[http]\n\tproxy = http://127.0.0.1:1\n[credential]\n\thelper = !true\n"
            + "[url \"https://elsewhere.histq.invalid/\"]\n\tinsteadOf = elsewhere:\n\n");
        Assert.Equal(Attach(Credential), await box.DecisionAsync(Fetch("origin"), repo));
        var included = Path.Combine(box.Sandbox.Root, "included.config");
        await File.WriteAllTextAsync(included, "[http]\n\tsslVerify\n", Token);
        await box.Sandbox.GitAsync(["config", "include.path", Fixtures.ShellPath(included)], repo);
        Assert.Equal(RepoNetworkConfig("http.sslverify"), await box.DecisionAsync(Fetch("origin"), repo));
    }

    // Accounts on several hosts.

    // A command whose every URL is on one account's host gets that host's credential alone, never another's. (Its fetch
    // and push halves: OnlyTheReachedHostsCredentialEndToEnd.)
    [Fact]
    public async Task OnlyTheReachedHostsCredential()
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.MakeRepoWithRemoteAsync(SecondHost);
        Assert.Equal(Attach(SecondCredential), await box.DecisionAsync(Fetch("origin"), repo));
        Assert.Equal(Attach(SecondCredential), await box.DecisionAsync(Push("origin"), repo));
    }

    // A fetch across remotes on two account hosts gets both credentials, each helper bound to its own host. (The fetch
    // itself: FetchAcrossTwoAccountHostsEndToEnd.)
    [Fact]
    public async Task FetchAcrossTwoAccountHosts()
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.MakeRepoWithRemoteAsync();
        await box.Sandbox.GitAsync(["remote", "add", "second", $"https://{SecondHost}/octo/repo.git"], repo);
        Assert.Equal(Attach(Credentials), await box.DecisionAsync(Fetch("origin", "second"), repo));
        // The set's order, whatever order the remotes come in.
        Assert.Equal(Attach(Credentials), await box.DecisionAsync(Fetch("second", "origin"), repo));

        // Each helper answers for its own host only, with its own token.
        var env = GitInvocation.Environment(TokenProfile, box.Base, NetworkFetch, Credentials);
        var entries = GitInvocationTests.ConfigEntries(env);
        Assert.Equal(
            [
                $"credential.https://{Host}.helper=",
                $"credential.https://{Host}.helper={GitInvocationTests.TokenHelper(0)}",
                $"credential.https://{SecondHost}.helper=",
                $"credential.https://{SecondHost}.helper={GitInvocationTests.TokenHelper(1)}",
            ],
            entries[^4..]);
        foreach (var (host, mine, other) in new[] { (Host, FakeToken, SecondToken), (SecondHost, SecondToken, FakeToken) })
        {
            var fill = await box.Sandbox.Runner.RunAsync(
                ["credential", "fill"], repo, env, Encoding.UTF8.GetBytes($"protocol=https\nhost={host}\n\n"),
                TimeSpan.FromSeconds(30), ct: Token);
            var bound = fill.Text == $"protocol=https\nhost={host}\nusername=x-access-token\npassword={mine}\n"
                        && !fill.Text.Contains(other, StringComparison.Ordinal);
            Assert.True(bound, $"the helper for {host} did not answer with its own token alone");
        }

        // All or nothing: one more remote on no account's host and the fetch gets neither token.
        await box.Sandbox.GitAsync(["remote", "add", "local", Fixtures.ShellPath(box.Sandbox.Root)], repo);
        Assert.Equal(OtherUrl, await box.DecisionAsync(Fetch("origin", "second", "local"), repo));
    }

    // A username a shell or the credential protocol could misread never reaches git: the credential is dropped. (The
    // fetch that runs without it: UnsafeUsernameDropsCredentialEndToEnd.)
    [Theory]
    [InlineData("$(touch MARKER)")]
    [InlineData("`touch MARKER`")]
    [InlineData("a'b")]
    [InlineData("a\"b")]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    [InlineData("a$b")]
    [InlineData(@"a\b")]
    [InlineData("a:b")]
    [InlineData("a@b")]
    [InlineData("a/b")]
    [InlineData("a b")]
    [InlineData("")]
    public async Task UnsafeUsernameDropsCredential(string username)
    {
        using var box = await TokenSandbox.CreateAsync();
        var marker = Path.Combine(box.Sandbox.Root, "username-ran");
        var bad = Credential with { Username = username.Replace("MARKER", Fixtures.ShellPath(marker), StringComparison.Ordinal) };
        var repo = await box.MakeRepoWithRemoteAsync();
        Assert.Equal(new GitInvocation.TokenDecision.NoToken(), await box.DecisionAsync(Fetch("origin"), repo, [bad]));

        // Beside a good credential for another host: only that one is kept, and numbered 0.
        var env = GitInvocation.Environment(TokenProfile, box.Base, NetworkFetch, [bad, SecondCredential]);
        var entries = GitInvocationTests.ConfigEntries(env);
        Assert.DoesNotContain(entries, entry => entry.StartsWith($"credential.https://{Host}.", StringComparison.Ordinal));
        Assert.Equal(
            [
                $"credential.https://{SecondHost}.helper=",
                $"credential.https://{SecondHost}.helper={GitInvocationTests.TokenHelper(0)}",
            ],
            entries[^2..]);
        var names = env.Keys.Where(key => key.StartsWith("HISTQ_", StringComparison.Ordinal)).Order(StringComparer.Ordinal);
        Assert.Equal(["HISTQ_GIT_TOKEN_0", "HISTQ_GIT_USER_0"], names);
        var leaked = env.Values.Any(value => value.Contains(FakeToken, StringComparison.Ordinal)
                                             || (bad.Username.Length > 0 && value == bad.Username));
        Assert.False(leaked, "the dropped credential's token or username is in the environment");

        // No helper answers for the dropped credential's host, and nothing the username holds ever ran.
        var fill = await box.Sandbox.Runner.RunAsync(
            ["credential", "fill"], repo, env, Encoding.UTF8.GetBytes($"protocol=https\nhost={Host}\n\n"),
            TimeSpan.FromSeconds(30), Sandbox.AnyExit, ct: Token);
        var answered = fill.Text.Contains("password=", StringComparison.Ordinal);
        Assert.False(answered, "a helper answered for the dropped credential's host");
        Assert.False(File.Exists(marker), "the username ran in a shell");
    }

    // Submodules.

    // With submodules and recursion on, a command gets no token; recursion off or no submodules keeps it.
    [Theory]
    [InlineData("submodule.recurse", "true", true, new[] { "submodule.recurse" })]
    [InlineData("fetch.recurseSubmodules", "on-demand", true, new[] { "fetch.recursesubmodules" })]
    [InlineData("push.recurseSubmodules", "check", true, new[] { "push.recursesubmodules" })]
    [InlineData("submodule.recurse", "false", true, new string[0])]
    [InlineData("push.recurseSubmodules", "no", true, new string[0])]
    [InlineData("submodule.recurse", "true", false, new string[0])]
    public async Task SubmoduleRecursionWithholdsToken(string key, string value, bool submodules, string[] expected)
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.MakeRepoWithRemoteAsync();
        if (submodules)
        {
            await File.WriteAllTextAsync(
                Path.Combine(repo, ".gitmodules"), "[submodule \"lib\"]\n\tpath = lib\n\turl = ../lib\n", Token);
        }

        // The user's own config.
        var parts = key.Split('.');
        box.WriteGlobal($"[{parts[0]}]\n\t{parts[1]} = {value}\n");
        GitInvocation.TokenDecision decision = expected.Length == 0
            ? Attach(Credential)
            : new GitInvocation.TokenDecision.SubmoduleRecursion(expected);
        Assert.Equal(decision, await box.DecisionAsync(Fetch("origin"), repo));
        Assert.Equal(decision, await box.DecisionAsync(Push("origin"), repo));
    }

    // A submodule entry in the repo's config counts as submodules. (The failed sign-in that then says why:
    // SubmoduleRecursionAuthFailureSaysWhyEndToEnd.)
    [Fact]
    public async Task SubmoduleRecursionAuthFailureSaysWhy()
    {
        using var box = await TokenSandbox.CreateAsync();
        var repo = await box.MakeRepoWithRemoteAsync();
        await box.Sandbox.GitAsync(["config", "submodule.lib.active", "true"], repo);
        box.WriteGlobal("[submodule]\n\trecurse = true\n");
        Assert.Equal(
            new GitInvocation.TokenDecision.SubmoduleRecursion(["submodule.recurse"]),
            await box.DecisionAsync(Fetch("origin"), repo));
    }

    // Push.

    /// <summary>git-lfs 3.x writes this (the message is translated in some locales); 1.x and 2.x used <c>echo</c>.</summary>
    private const string LfsStub3 =
        """command -v git-lfs >/dev/null 2>&1 || { printf >&2 "\n%s\n\n" "This repository is configured for Git LFS but 'git-lfs' was not found on your path. If you no longer wish to use Git LFS, remove this hook by deleting the 'pre-push' file in the hooks directory (set by 'core.hookspath'; usually '.git/hooks')."; exit 2; }"""
        + "\n" + LfsStubMinimal;

    private const string LfsStub2 =
        """command -v git-lfs >/dev/null 2>&1 || { echo >&2 "\nThis repository is configured for Git LFS but 'git-lfs' was not found on your path. If you no longer wish to use Git LFS, remove this hook by deleting .git/hooks/pre-push.\n"; exit 2; }"""
        + "\n" + LfsStubMinimal;

    private const string LfsStubMinimal = "git lfs pre-push \"$@\"";

    // The git-lfs stub rule: exact lines only, and a message the shell expands nothing in.
    [Fact]
    public void LfsStubRule()
    {
        string[] accepted =
        [
            "#!/bin/sh\n" + LfsStub3 + "\n",
            "#!/bin/sh\n" + LfsStub2 + "\n",
            "#!/bin/sh\n" + LfsStubMinimal + "\n",
            "#!/bin/sh\n# a comment\n\n  " + LfsStub3.Replace("\n", "\n\t", StringComparison.Ordinal) + "  \n\n",
            LfsStub3.Replace("Git LFS but", "Git LFS mais", StringComparison.Ordinal),
        ];
        foreach (var text in accepted)
        {
            Assert.True(GitInvocation.IsLfsPrePushStub(text), text);
        }

        string[] rejected =
        [
            "",
            "#!/bin/sh\n",
            LfsStub3 + "\ntouch /tmp/x",
            "touch /tmp/x\n" + LfsStub3,
            LfsStub3.Replace("\"$@\"", "\"$@\"; touch /tmp/x", StringComparison.Ordinal),
            LfsStub3.Replace("\"$@\"", "\"$@\" && touch /tmp/x", StringComparison.Ordinal),
            LfsStub3.Replace("Git LFS but", "$(touch /tmp/x)", StringComparison.Ordinal),
            LfsStub3.Replace("Git LFS but", "`touch /tmp/x`", StringComparison.Ordinal),
            LfsStub3.Replace("Git LFS but", "\\\" ; touch /tmp/x ; echo \\\"", StringComparison.Ordinal),
            LfsStub3.Replace("Git LFS but", "\" ; touch /tmp/x ; echo \"", StringComparison.Ordinal),
            LfsStub3.Replace("exit 2; }", "exit 2; }; touch /tmp/x", StringComparison.Ordinal),
            LfsStub3.Replace("command -v git-lfs", "command -v evil", StringComparison.Ordinal),
            LfsStub3.Replace("git lfs pre-push", "git lfs post-checkout", StringComparison.Ordinal),
            LfsStubMinimal + "\n" + LfsStubMinimal,
            LfsStub2.Replace("\\nThis", "This", StringComparison.Ordinal),
        ];
        foreach (var text in rejected)
        {
            Assert.False(GitInvocation.IsLfsPrePushStub(text), text);
        }
    }

    // Clone.

    // A clone gets the token only for an https URL on the profile's host, after the user's rewrites: the gate's
    // decision, and the clone environment, which carries that host's token alone (GIT_ALLOW_PROTOCOL https), else no
    // HISTQ_GIT_* variable and no token at all (the plain write environment, so the user's own helpers answer). Runs
    // everywhere (the gate reads config only); the real clone is CloneGateEndToEnd.
    [Fact]
    public async Task CloneGate()
    {
        using var box = await TokenSandbox.CreateAsync();
        Task<GitInvocation.TokenDecision> Decision(string url) =>
            box.DecisionAsync(new GitInvocation.NetworkTarget.CloneUrl(url), box.Sandbox.Root);
        Task<Dictionary<string, string>> Env(string url) =>
            GitInvocation.CloneEnvironmentAsync(url, TokenProfile, box.Base, Credentials, box.Sandbox.Runner, Token);
        var write = GitInvocation.Environment(TokenProfile, box.Base, GitInvocation.Access.Write);
        // Compared first, so a failure never prints an environment that holds a token.
        bool IsWrite(Dictionary<string, string> env) =>
            env.Count == write.Count + 1 && env["GIT_ALLOW_PROTOCOL"] == "ssh:https:http:git:file"
            && write.All(pair => env.TryGetValue(pair.Key, out var value) && value == pair.Value);
        bool HoldsToken(Dictionary<string, string> env) =>
            env.Values.Any(value => value.Contains(FakeToken, StringComparison.Ordinal)
                                    || value.Contains(SecondToken, StringComparison.Ordinal));

        Assert.Equal(Attach(Credential), await Decision($"https://{Host}/octo/source"));
        var good = await Env($"https://{Host}/octo/source");
        var goodCarries = good.GetValueOrDefault("HISTQ_GIT_TOKEN_0") == FakeToken
                          && !good.Values.Any(value => value.Contains(SecondToken, StringComparison.Ordinal));
        Assert.True(goodCarries, "the clone does not carry the first host's token alone");
        Assert.Equal("https", good.GetValueOrDefault("GIT_ALLOW_PROTOCOL"));

        Assert.Equal(Attach(SecondCredential), await Decision($"https://{SecondHost}/octo/source"));
        var second = await Env($"https://{SecondHost}/octo/source");
        var secondCarries = second.GetValueOrDefault("HISTQ_GIT_TOKEN_0") == SecondToken
                            && !second.Values.Any(value => value.Contains(FakeToken, StringComparison.Ordinal));
        Assert.True(secondCarries, "a clone from the second host does not carry its token alone");

        foreach (var url in new[]
                 {
                     "https://other.histq.invalid/o/r", $"http://{Host}/o/r", $"https://me@{Host}/o/r", $"ssh://{Host}/o/r",
                     Fixtures.ShellPath(box.Sandbox.Root),
                 })
        {
            Assert.True(await Decision(url) == OtherUrl, url);
            var env = await Env(url);
            var carries = GitInvocationTests.HasCredentialVariable(env) || HoldsToken(env);
            Assert.False(carries, url);
            Assert.True(IsWrite(env), $"{url}: not the plain write environment plus GIT_ALLOW_PROTOCOL");
        }

        box.WriteGlobal($"[url \"https://other.histq.invalid/\"]\n\tinsteadOf = https://{Host}/\n");
        Assert.Equal(OtherUrl, await Decision($"https://{Host}/octo/source"));
        var rewritten = await Env($"https://{Host}/octo/source");
        var rewrittenCarries = GitInvocationTests.HasCredentialVariable(rewritten) || HoldsToken(rewritten);
        Assert.False(rewrittenCarries, "a rewrite to another host kept the token");
    }

    // The real clone of an https URL on the profile's host signs in with the token through the fake transport and gets
    // the source's branch. (The clone half of the Mac case cloneGate; skips on Windows: TokenSandbox.FakeTransportSkip.)
    [Fact]
    public async Task CloneGateEndToEnd()
    {
        using var box = await TransportBoxAsync();
        var source = await box.Sandbox.MakeRepoAsync("source");
        var url = TokenSandbox.Url(source);
        var env = await GitInvocation.CloneEnvironmentAsync(
            url, TokenProfile, box.Base, Credentials, box.Sandbox.Runner, Token);
        var destination = Path.Combine(box.Sandbox.Root, "clone");

        await GitOperations.CloneAsync(url, destination, box.Sandbox.Runner, env, _ => { }, ct: Token);
        Assert.True(box.TransportGotToken, "the clone did not sign in with the token");
        Assert.True(await box.HasRefAsync("refs/remotes/origin/main", destination));
    }

    // Submodule fetch.

    /// <summary>
    /// A parent repo whose origin is <paramref name="origin"/> and whose <c>.gitmodules</c> gives the submodule
    /// <c>mod</c> (named apart from its path) at <c>lib</c> the URL <paramref name="url"/>, not checked out.
    /// </summary>
    private static async Task<string> MakeParentAsync(
        TokenSandbox box, string name, string origin, string url, string libHead)
    {
        var repo = await box.Sandbox.MakeRepoAsync(name);
        await box.Sandbox.GitAsync(["remote", "add", "origin", origin], repo);
        await box.Sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.mod.path", "lib"], repo);
        await box.Sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.mod.url", url], repo);
        await box.Sandbox.GitAsync(["update-index", "--add", "--cacheinfo", $"160000,{libHead},lib"], repo);
        await box.Sandbox.GitAsync(["add", ".gitmodules"], repo);
        await box.Sandbox.GitAsync(["commit", "-q", "-m", "add lib"], repo);
        return repo;
    }

    private static readonly GitInvocation.NetworkTarget LibSubmodule = new GitInvocation.NetworkTarget.Submodule("lib");

    // A submodule fetch gets the token only for an https URL on the profile's host. (Steps 1 to 4 of the Mac case; its
    // end to end step is SubmoduleGateEndToEnd.)
    [Fact]
    public async Task SubmoduleGate()
    {
        using var box = await TokenSandbox.CreateAsync();
        var lib = await box.Sandbox.MakeRepoAsync("lib");
        var libHead = await box.Sandbox.GitAsync(["rev-parse", "HEAD"], lib);
        var libUrl = $"https://{Host}/octo/lib";

        // 1. https on the profile's host; only the repo's config counts, so nothing before `submodule init`.
        var https = await MakeParentAsync(box, "https", $"https://{Host}/octo/https", libUrl, libHead);
        Assert.True(await box.DecisionAsync(LibSubmodule, https) == OtherUrl, "no URL in the config yet");
        await box.Sandbox.GitAsync(["submodule", "init", "--", "lib"], https);
        Assert.Equal(Attach(Credential), await box.DecisionAsync(LibSubmodule, https));
        box.WriteGlobal("[submodule]\n\trecurse = true\n");
        Assert.True(await box.DecisionAsync(LibSubmodule, https) == Attach(Credential), "the caller never recurses");
        box.WriteGlobal("");
        Assert.True(
            await box.DecisionAsync(new GitInvocation.NetworkTarget.Submodule("other"), https) == OtherUrl,
            "no submodule at that path");

        // 2. ssh.
        var ssh = await MakeParentAsync(box, "ssh", $"https://{Host}/octo/ssh", $"ssh://{Host}/octo/lib", libHead);
        await box.Sandbox.GitAsync(["submodule", "init", "--", "lib"], ssh);
        Assert.Equal(OtherUrl, await box.DecisionAsync(LibSubmodule, ssh));

        // 3. Checked out: the submodule repo's own fetch URLs and network keys count too.
        await box.Sandbox.GitAsync(["clone", "-q", lib, Path.Combine(https, "lib")], box.Sandbox.Root);
        Assert.True(await box.DecisionAsync(LibSubmodule, https) == OtherUrl, "its origin is a local folder");
        var checkedOut = Path.Combine(https, "lib");
        await box.Sandbox.GitAsync(["remote", "set-url", "origin", libUrl], checkedOut);
        Assert.Equal(Attach(Credential), await box.DecisionAsync(LibSubmodule, https));
        await box.Sandbox.GitAsync(["config", "http.proxy", "http://127.0.0.1:1"], checkedOut);
        Assert.Equal(RepoNetworkConfig("http.proxy"), await box.DecisionAsync(LibSubmodule, https));

        // 4. A relative URL, resolved by `submodule init` against the parent's https remote.
        var relative = await MakeParentAsync(box, "relative", $"https://{Host}/octo/relative", "../lib", libHead);
        await box.Sandbox.GitAsync(["submodule", "init", "--", "lib"], relative);
        Assert.Equal(libUrl, await box.Sandbox.GitAsync(["config", "submodule.mod.url"], relative));
        Assert.Equal(Attach(Credential), await box.DecisionAsync(LibSubmodule, relative));
    }

    // A submodule update in the token's environment signs in with the token, and a git folder left in `.git/modules`
    // after a deinit is reused by the next update, so its config counts. (Step 5 of the Mac case submoduleGate.)
    [Fact]
    public async Task SubmoduleGateEndToEnd()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), TokenSandbox.FakeTransportSkip);
        using var box = await TokenSandbox.CreateAsync();
        var transportBase = await box.FakeTransportBaseAsync();
        var lib = await box.Sandbox.MakeRepoAsync("lib");
        var libHead = await box.Sandbox.GitAsync(["rev-parse", "HEAD"], lib);
        var relativePath = Path.Combine(box.Sandbox.Root, "relative");
        var relative = await MakeParentAsync(box, "relative", TokenSandbox.Url(relativePath), "../lib", libHead);
        await box.Sandbox.GitAsync(["submodule", "init", "--", "lib"], relative);
        Assert.Equal(TokenSandbox.Url(lib), await box.Sandbox.GitAsync(["config", "submodule.mod.url"], relative));

        Assert.False(box.TransportRan);
        var env = GitInvocation.Environment(TokenProfile, transportBase, NetworkFetch, [Credential]);
        await box.Sandbox.Runner.RunAsync(
            ["submodule", "update", "--init", "--", "lib"], relative, env, timeout: TimeSpan.FromSeconds(30), ct: Token);
        Assert.True(box.TransportGotToken, "the submodule update did not sign in with the token");
        Assert.Equal(libHead, await box.Sandbox.GitAsync(["rev-parse", "HEAD"], Path.Combine(relative, "lib")));
        Assert.True(
            await box.DecisionAsync(LibSubmodule, relative) == Attach(Credential), "checked out with an https origin");

        await box.Sandbox.GitAsync(["submodule", "deinit", "-q", "-f", "--", "lib"], relative);
        await box.Sandbox.GitAsync(["submodule", "init", "--", "lib"], relative);
        await box.Sandbox.GitAsync(["config", "http.proxy", "http://127.0.0.1:1"], Path.Combine(relative, ".git", "modules", "mod"));
        Assert.Equal(RepoNetworkConfig("http.proxy"), await box.DecisionAsync(LibSubmodule, relative));
        await box.Sandbox.GitAsync(["submodule", "update", "--", "lib"], relative);
        Assert.True(
            await box.Sandbox.GitAsync(["config", "http.proxy"], Path.Combine(relative, "lib")) == "http://127.0.0.1:1",
            "the update reused the left git folder");
    }

    // Fetch, end to end: the fake https transport serves the URL's path as a local folder (TokenSandbox), so these
    // cases skip on Windows. The gate halves of the same Mac cases are above and run everywhere.

    /// <summary>A sandbox with the fake https transport (and the user's own helper); skips on Windows.</summary>
    private static Task<TokenSandbox> TransportBoxAsync(bool userHelper = false)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), TokenSandbox.FakeTransportSkip);
        return TokenSandbox.CreateAsync(transport: true, userHelper: userHelper);
    }

    /// <summary>The <c>GIT_CONFIG_KEY_&lt;n&gt;</c> values of an <c>env</c> dump, lowercase.</summary>
    private static List<string> ConfigKeys(string dump) =>
        dump.Split('\n').Where(line => line.StartsWith("GIT_CONFIG_KEY_", StringComparison.Ordinal))
            .Select(line => line.Split('=', 2)[^1].ToLowerInvariant()).ToList();

    // https://me@<host>/... signs in through a fetch with a Bitbucket account's token as x-token-auth, not as me. (The
    // fetch half of the Mac case bitbucketUsernameURL.)
    [Fact]
    public async Task BitbucketUsernameURLEndToEnd()
    {
        using var box = await TransportBoxAsync();
        var source = await box.Sandbox.MakeRepoAsync("source");
        await box.Sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "remote only"], source);
        var repo = await box.Sandbox.MakeRepoAsync("repo");
        await box.Sandbox.GitAsync(["remote", "add", "origin", $"https://me@{Host}{source}"], repo);
        GitCredential[] credentials = [BitbucketCredential];
        Assert.Equal(Attach(credentials), await box.DecisionAsync(Fetch("origin"), repo, credentials));

        await box.Operations(false, repo, credentials).FetchAsync("origin", ct: Token);
        Assert.True(await box.HasRefAsync("refs/remotes/origin/main", repo));
        var answer = box.TransportAnswer(Host);
        var signedIn = answer.Contains($"password={FakeToken}\n", StringComparison.Ordinal)
                       && answer.Contains("username=x-token-auth\n", StringComparison.Ordinal);
        Assert.True(signedIn, "the transport did not sign in with the token as x-token-auth");
        Assert.False(answer.Contains("username=me\n", StringComparison.Ordinal), "the URL's username reached the transport");
    }

    // A Data Center clone link https://user@<host>/scm/P/r.git signs in through a fetch as the account's username, not
    // as user. (The fetch half of the Mac case bitbucketDataCenterUsernameURL.)
    [Fact]
    public async Task BitbucketDataCenterUsernameURLEndToEnd()
    {
        using var box = await TransportBoxAsync();
        var source = await box.Sandbox.MakeRepoAsync("scm/P/r.git");
        await box.Sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "remote only"], source);
        var repo = await box.Sandbox.MakeRepoAsync("repo");
        await box.Sandbox.GitAsync(["remote", "add", "origin", $"https://user@{Host}{source}"], repo);
        GitCredential[] credentials = [new(HostingKind.BitbucketDataCenter, Host, "jane.doe", FakeToken)];
        Assert.Equal(Attach(credentials), await box.DecisionAsync(Fetch("origin"), repo, credentials));

        await box.Operations(false, repo, credentials).FetchAsync("origin", ct: Token);
        Assert.True(await box.HasRefAsync("refs/remotes/origin/main", repo));
        var answer = box.TransportAnswer(Host);
        var signedIn = answer.Contains($"password={FakeToken}\n", StringComparison.Ordinal)
                       && answer.Contains("username=jane.doe\n", StringComparison.Ordinal);
        Assert.True(signedIn, "the transport did not sign in with the token as the account's username");
        Assert.False(answer.Contains("username=user\n", StringComparison.Ordinal), "the URL's username reached the transport");
    }

    // A fetch from an Azure DevOps host sends the Entra token as a Bearer header bound to that host, with no helper.
    [Theory]
    [InlineData(AzureDevOpsClient.Host)]
    [InlineData(VisualStudioHost)]
    public async Task AzureFetchSendsBearerHeader(string host)
    {
        using var box = await TransportBoxAsync();
        var (repo, _) = await box.MakeRepoWithSourceAsync(host);

        await box.Operations(false, repo, [Credential, AzureEmailCredential]).FetchAsync("origin", ct: Token);
        Assert.True(await box.HasRefAsync("refs/remotes/origin/main", repo));
        // Compared first, so a failure never prints the token.
        var bearer = box.TransportHeader(host) == $"Authorization: Bearer {AzureToken}\n";
        var password = box.TransportAnswer(host).Contains("password=", StringComparison.Ordinal);
        var dump = box.TransportEnvironment(host);
        var headerKeys = ConfigKeys(dump).Where(key => key.EndsWith(".extraheader", StringComparison.Ordinal)).ToList();
        var scoped = headerKeys.Count > 0 && headerKeys.All(key => key == $"http.https://{host}/.extraheader");
        var noRedirects = ConfigKeys(dump).Contains($"http.https://{host}/.followredirects");
        var helper = dump.Contains("HISTQ_GIT_", StringComparison.Ordinal);
        var otherToken = dump.Contains(FakeToken, StringComparison.Ordinal);
        var email = dump.Contains("contoso", StringComparison.Ordinal);
        Assert.True(bearer, "the transport did not get the Azure token as a Bearer header");
        Assert.False(password, $"a helper answered a password for {host}");
        Assert.True(scoped, $"an extraHeader key not bound to {host}: {string.Join(", ", headerKeys)}");
        Assert.True(noRedirects, $"redirects are not off for {host}");
        Assert.False(helper, "a token helper or its variables reached the transport");
        Assert.False(otherToken, "the GitHub token reached the transport");
        Assert.False(email, "the Azure login reached git");
    }

    // The gate runs no transport. (The transport half of the Mac case gateFollowsRewrites.)
    [Fact]
    public async Task GateFollowsRewritesRunsNoTransport()
    {
        using var box = await TransportBoxAsync();
        var (repo, _) = await box.MakeRepoWithSourceAsync();
        Assert.Equal(Attach(Credential), await box.DecisionAsync(Fetch("origin"), repo));
        Assert.Equal(Attach(Credential), await box.DecisionAsync(Push("origin"), repo));
        box.WriteGlobal($"[url \"https://evil.histq.invalid/\"]\n\tinsteadOf = https://{Host}/\n");
        Assert.Equal(OtherUrl, await box.DecisionAsync(Fetch("origin"), repo));
        Assert.Equal(new GitInvocation.TokenDecision.LookupFailed(), await box.DecisionAsync(Fetch("nosuch"), repo));
        Assert.False(box.TransportRan, "the gate ran the transport");
    }

    // A manual fetch with the token runs no hook: the reference-transaction hook never sees it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FetchHookNeverSeesToken(bool naive)
    {
        using var box = await TransportBoxAsync();
        var (repo, _) = await box.MakeRepoWithSourceAsync();
        box.WriteMarker("rt", Path.Combine(repo, ".git", "hooks", "reference-transaction"));
        await box.Operations(naive, repo).FetchAllAsync(ct: Token);
        Assert.True(box.TransportGotToken, $"the fetch did not sign in with the token (naive: {naive})");
        Assert.True(await box.HasRefAsync("refs/remotes/origin/main", repo));
        if (naive)
        {
            Assert.True(box.SawToken("rt"), "positive control: the hook sees the token in the naive environment");
        }
        else
        {
            Assert.False(box.SawToken("rt"), "the reference-transaction hook saw the token");
        }
    }

    // A repo's http.proxy keeps the token back: the fetch runs with the user's helper and its hook sees no token.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepoProxyFetchRunsWithoutToken(bool naive)
    {
        using var box = await TransportBoxAsync(userHelper: true);
        var (repo, _) = await box.MakeRepoWithSourceAsync();
        // The fake transport ignores the proxy: only the decision matters here.
        await box.Sandbox.GitAsync(["config", "http.proxy", "http://127.0.0.1:1"], repo);
        box.WriteMarker("rt", Path.Combine(repo, ".git", "hooks", "reference-transaction"));
        await box.Operations(naive, repo).FetchAllAsync(ct: Token);
        Assert.True(box.Ran("rt"), $"the hook ran (naive: {naive})");
        if (naive)
        {
            Assert.True(box.SawToken("rt"), "positive control: the hook sees the token in the naive environment");
        }
        else
        {
            Assert.False(box.SawToken("rt"), "the hook saw the token");
            Assert.False(box.TransportGotToken, "the transport got the token");
            Assert.True(box.TransportGotUserSecret, "the user's own helper answered");
        }
    }

    // A fetch that fails to sign in after the repo's config kept the token back says why.
    [Fact]
    public async Task WithheldTokenAuthFailureSaysWhy()
    {
        using var box = await TransportBoxAsync();
        var (repo, _) = await box.MakeRepoWithSourceAsync();
        await box.Sandbox.GitAsync(["config", "http.proxy", "http://127.0.0.1:1"], repo);
        var withheld = await Assert.ThrowsAsync<NetworkTokenWithheld>(() => box.Operations(false, repo).FetchAllAsync(ct: Token));
        Assert.Equal(GitErrorKind.Auth, withheld.Error.Kind);
        Assert.Equal(new NetworkTokenWithheld.WithheldReason.RepoNetworkConfig(["http.proxy"]), withheld.Reason);

        // Without repo config, a failed sign-in on a host with no account says so, with git's own error.
        var other = await box.Sandbox.MakeRepoAsync("other");
        await box.Sandbox.GitAsync(["remote", "add", "origin", $"https://other.histq.invalid{repo}"], other);
        var noAccount = await Assert.ThrowsAsync<NetworkTokenWithheld>(() => box.Operations(false, other).FetchAllAsync(ct: Token));
        Assert.Equal(GitErrorKind.Auth, noAccount.Error.Kind);
        Assert.Equal(new NetworkTokenWithheld.WithheldReason.NoAccount("other.histq.invalid"), noAccount.Reason);
    }

    // A repo's credential helper for another host never sees the token.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepoHelperForAnotherHostNeverSeesToken(bool naive)
    {
        using var box = await TransportBoxAsync();
        var (repo, _) = await box.MakeRepoWithSourceAsync();
        var helper = Path.Combine(box.Sandbox.Root, "bin", "helper.sh");
        box.WriteMarker("helper", helper);
        await box.Sandbox.GitAsync(["config", "credential.https://other.histq.invalid.helper", $"!'{helper}'"], repo);
        // The fake transport asks for other.histq.invalid too, as a redirect would.
        await Record.ExceptionAsync(() => box.Operations(naive, repo).FetchAllAsync(ct: Token));
        Assert.True(box.Ran("helper"), $"the helper ran (naive: {naive})");
        Assert.True(box.SawToken("helper") == naive, $"the helper saw the token: {box.SawToken("helper")} (naive: {naive})");
    }

    // An ext, file or remote-helper transport never runs with the token.
    [Theory]
    [InlineData("ext", true)]
    [InlineData("ext", false)]
    [InlineData("file", true)]
    [InlineData("file", false)]
    [InlineData("vcs", true)]
    [InlineData("vcs", false)]
    public async Task OtherTransportsNeverSeeToken(string transport, bool naive)
    {
        using var box = await TransportBoxAsync();
        var repo = await box.Sandbox.MakeRepoAsync("repo");
        var source = await box.Sandbox.MakeRepoAsync("source");
        var marker = Path.Combine(box.FakeBin, "git-remote-evil");
        box.WriteMarker("transport", marker);
        (string Key, string Value)[] config = transport switch
        {
            "ext" => [("remote.origin.url", $"ext::{marker}"), ("protocol.ext.allow", "always")],
            "file" =>
            [
                ("remote.origin.url", "file://" + source), ("remote.origin.uploadpack", marker),
                ("protocol.file.allow", "always"),
            ],
            // An https URL on the profile's host passes the gate; the helper it names must still not run.
            _ => [("remote.origin.url", TokenSandbox.Url(source)), ("remote.origin.vcs", "evil")],
        };
        foreach (var (key, value) in config)
        {
            await box.Sandbox.GitAsync(["config", key, value], repo);
        }

        await Record.ExceptionAsync(() => box.Operations(naive, repo).FetchAllAsync(ct: Token));
        if (naive)
        {
            Assert.True(box.SawToken("transport"), $"positive control: the {transport} transport sees the token");
        }
        else
        {
            Assert.False(box.SawToken("transport"), $"the {transport} transport saw the token");
        }
    }

    // Fetch All gates each remote on its own: one on another host or a local folder does not cost the others the token.
    [Fact]
    public async Task FetchAllGatesEachRemote()
    {
        using var box = await TransportBoxAsync(userHelper: true);
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        await box.Sandbox.GitAsync(["remote", "add", "mirror", TokenSandbox.Url(source)], repo);
        await box.Operations(false, repo).FetchAllAsync(ct: Token);
        Assert.True(box.TransportGotToken);

        box.ClearTransport();
        await box.Sandbox.GitAsync(["remote", "add", "local", source], repo);
        await box.Operations(false, repo).FetchAllAsync(ct: Token);
        Assert.True(box.TransportGotToken, "the https remotes lost the token beside a local folder");
        Assert.True(await box.HasRefAsync("refs/remotes/local/main", repo));
    }

    // A fetch and a push whose every URL is on one account's host sign in with that host's credential alone, never
    // another's. (The fetch and push halves of the Mac case onlyTheReachedHostsCredential.)
    [Fact]
    public async Task OnlyTheReachedHostsCredentialEndToEnd()
    {
        using var box = await TransportBoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync(SecondHost);
        Assert.Equal(Attach(SecondCredential), await box.DecisionAsync(Fetch("origin"), repo));

        await box.Operations(false, repo).FetchAllAsync(ct: Token);
        Assert.True(box.TransportGot(SecondToken, SecondHost), "the fetch did not sign in to the second host");
        TokenSandbox.ExpectOnlySecondCredential(box.TransportEnvironment(SecondHost), "fetch");

        await box.Sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "to push"], repo);
        box.ClearTransport();
        await box.Operations(false, repo).PushAsync("main", "origin", remoteBranch: "pushed", ct: Token);
        Assert.Equal(
            await box.Sandbox.GitAsync(["rev-parse", "main"], repo), await box.Sandbox.GitAsync(["rev-parse", "pushed"], source));
        Assert.True(box.TransportGot(SecondToken, SecondHost), "the push did not sign in to the second host");
        TokenSandbox.ExpectOnlySecondCredential(box.TransportEnvironment(SecondHost), "push");
    }

    // A fetch across remotes on two account hosts signs in to each with its own token alone. (The fetch half of the Mac
    // case fetchAcrossTwoAccountHosts.)
    [Fact]
    public async Task FetchAcrossTwoAccountHostsEndToEnd()
    {
        using var box = await TransportBoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        await box.Sandbox.GitAsync(["remote", "add", "second", TokenSandbox.Url(source, SecondHost)], repo);
        Assert.Equal(Attach(Credentials), await box.DecisionAsync(Fetch("origin", "second"), repo));

        await box.Operations(false, repo).FetchAllAsync(ct: Token);
        var first = box.TransportAnswer(Host);
        var second = box.TransportAnswer(SecondHost);
        var firstOk = first.Contains($"password={FakeToken}\n", StringComparison.Ordinal)
                      && !first.Contains(SecondToken, StringComparison.Ordinal);
        var secondOk = second.Contains($"password={SecondToken}\n", StringComparison.Ordinal)
                       && !second.Contains(FakeToken, StringComparison.Ordinal);
        Assert.True(firstOk, "the first host did not get its own token alone");
        Assert.True(secondOk, "the second host did not get its own token alone");
    }

    // A fetch with a credential whose username a shell or the credential protocol could misread runs without the token,
    // and nothing the username holds ever runs. (The fetch half of the Mac case unsafeUsernameDropsCredential.)
    [Theory]
    [InlineData("$(touch MARKER)")]
    [InlineData("`touch MARKER`")]
    [InlineData("a'b")]
    [InlineData("a\"b")]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    [InlineData("a$b")]
    [InlineData(@"a\b")]
    [InlineData("a:b")]
    [InlineData("a@b")]
    [InlineData("a/b")]
    [InlineData("a b")]
    [InlineData("")]
    public async Task UnsafeUsernameDropsCredentialEndToEnd(string username)
    {
        using var box = await TransportBoxAsync();
        var marker = Path.Combine(box.Sandbox.Root, "username-ran");
        var bad = Credential with { Username = username.Replace("MARKER", marker, StringComparison.Ordinal) };
        var (repo, _) = await box.MakeRepoWithSourceAsync();
        var ops = new GitOperations(box.Sandbox.Runner, repo, TokenProfile, box.Base, credentials: [bad]);
        await Record.ExceptionAsync(() => ops.FetchAllAsync(ct: Token));
        Assert.True(box.TransportRan && !box.TransportGotToken, "the fetch signed in with the dropped credential");
        Assert.False(File.Exists(marker), "the username ran in a shell");
    }

    // A submodule entry in the repo's config counts as submodules, and a failed sign-in then says why. (The fetch half
    // of the Mac case submoduleRecursionAuthFailureSaysWhy.)
    [Fact]
    public async Task SubmoduleRecursionAuthFailureSaysWhyEndToEnd()
    {
        using var box = await TransportBoxAsync();
        var (repo, _) = await box.MakeRepoWithSourceAsync();
        await box.Sandbox.GitAsync(["config", "submodule.lib.active", "true"], repo);
        box.WriteGlobal("[submodule]\n\trecurse = true\n");
        var withheld = await Assert.ThrowsAsync<NetworkTokenWithheld>(() => box.Operations(false, repo).FetchAllAsync(ct: Token));
        Assert.Equal(GitErrorKind.Auth, withheld.Error.Kind);
        Assert.Equal(new NetworkTokenWithheld.WithheldReason.SubmoduleRecursion(["submodule.recurse"]), withheld.Reason);
        Assert.True(box.TransportRan && !box.TransportGotToken);
    }

    // Push, end to end: the same fake https transport, so these cases skip on Windows too (the Windows rows of a hooked
    // push are the probes in WindowsGitProbeTests). The gate halves of the push targets are above and run everywhere.

    // A push to an Azure DevOps and a GitHub host: each gets its own credential, the pre-push hook neither.
    [Fact]
    public async Task AzurePushHookNeverSeesToken()
    {
        using var box = await TransportBoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync(AzureDevOpsClient.Host);
        await box.Sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "to push"], repo);
        var azureUrl = TokenSandbox.Url(source, AzureDevOpsClient.Host);
        await box.Sandbox.GitAsync(["config", "remote.origin.pushurl", azureUrl], repo);
        await box.Sandbox.GitAsync(["config", "--add", "remote.origin.pushurl", TokenSandbox.Url(source)], repo);
        // The hook records its whole environment and the header a `git` it runs would send to the Azure URL.
        var root = box.Sandbox.Root;
        Fixtures.WriteScript(
            $"""
             env > '{root}/pre-push.envdump'
             git config --get-urlmatch http.extraheader '{azureUrl}' > '{root}/pre-push.header' 2>/dev/null
             exit 0
             """,
            Path.Combine(repo, ".git", "hooks", "pre-push"));

        await box.Operations(false, repo, [Credential, AzureCredential])
            .PushAsync("main", "origin", remoteBranch: "pushed", ct: Token);

        var pushed = await box.Sandbox.GitAsync(["rev-parse", "pushed"], source);
        var local = await box.Sandbox.GitAsync(["rev-parse", "main"], repo);
        Assert.True(pushed == local, "the push landed");
        // Positive control: the push carried the Azure token (its header, in git's environment) and GitHub's (its
        // helper), each to its own host alone.
        var azureBearer = box.TransportHeader(AzureDevOpsClient.Host) == $"Authorization: Bearer {AzureToken}\n";
        var pushHadToken = box.TransportEnvironment(AzureDevOpsClient.Host).Contains(AzureToken, StringComparison.Ordinal);
        var azurePassword = box.TransportAnswer(AzureDevOpsClient.Host).Contains("password=", StringComparison.Ordinal);
        var gitHubSignedIn = box.TransportGot(FakeToken, Host);
        var gitHubHeader = box.TransportHeader(Host).Length > 0;
        Assert.True(azureBearer && pushHadToken, "the Azure host did not get the token as a Bearer header");
        Assert.False(azurePassword, "a helper answered a password for the Azure host");
        Assert.True(gitHubSignedIn, "the GitHub host did not sign in through its helper");
        Assert.False(gitHubHeader, "the GitHub host got a header");

        var dump = ReadRoot(box, "pre-push.envdump");
        var lines = dump.Split('\n');
        var azureToken = dump.Contains(AzureToken, StringComparison.Ordinal);
        var bearer = dump.Contains("Bearer", StringComparison.Ordinal);
        var configValue = lines.Any(line => line.StartsWith("GIT_CONFIG_VALUE_", StringComparison.Ordinal)
                                            && line.Contains(AzureToken, StringComparison.Ordinal));
        var parameters = lines.Any(line => line.StartsWith("GIT_CONFIG_PARAMETERS=", StringComparison.Ordinal));
        var credential = TokenSandbox.HasCredential(dump);
        var hookSends = ReadRoot(box, "pre-push.header", "?").Length > 0;
        Assert.True(dump.Length > 0, "the pre-push hook ran");
        Assert.False(azureToken, "the pre-push hook's environment has the Azure token");
        Assert.False(bearer, "the pre-push hook's environment has a Bearer header");
        Assert.False(configValue, "a GIT_CONFIG_VALUE_<n> of the hook holds the Azure token");
        Assert.False(parameters, "the hook has GIT_CONFIG_PARAMETERS");
        Assert.False(credential, "the pre-push hook's environment has a credential");
        Assert.False(hookSends, "a git in the hook would send a header to the Azure host");
    }

    /// <summary>The text of <paramref name="name"/> in the sandbox's root, <paramref name="missing"/> when absent.</summary>
    private static string ReadRoot(TokenSandbox box, string name, string missing = "")
    {
        var path = Path.Combine(box.Sandbox.Root, name);
        return File.Exists(path) ? File.ReadAllText(path) : missing;
    }

    /// <summary>Points origin's push at <paramref name="source"/> on both account hosts (two push URLs), so a push
    /// carries both credentials.</summary>
    private static async Task PushToBothHostsAsync(TokenSandbox box, string repo, string source)
    {
        await box.Sandbox.GitAsync(["config", "remote.origin.pushurl", TokenSandbox.Url(source)], repo);
        await box.Sandbox.GitAsync(
            ["config", "--add", "remote.origin.pushurl", TokenSandbox.Url(source, SecondHost)], repo);
    }

    // A push with the token runs the repo's own pre-push hook without it, and no other hook.
    [Theory]
    [InlineData("file", true)]
    [InlineData("file", false)]
    [InlineData("symlink", true)]
    [InlineData("symlink", false)]
    public async Task PushHooksNeverSeeToken(string hookKind, bool naive)
    {
        using var box = await TransportBoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        await box.Sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "to push"], repo);
        await PushToBothHostsAsync(box, repo, source);
        // The custom hook records its arguments, its input, its whole environment, and what a `git credential fill`
        // for the first account's host gives it.
        var root = box.Sandbox.Root;
        var body =
            $$"""
              echo "$*" >> '{{root}}/pre-push.ran'
              cat >> '{{root}}/pre-push.stdin'
              env > '{{root}}/pre-push.envdump'
              printf 'protocol=https\nhost={{Host}}\n\n' | git credential fill > '{{root}}/pre-push.fill' 2>/dev/null
              echo "${GIT_ALLOW_PROTOCOL-unset} ${GIT_ASKPASS-unset} ${SSH_ASKPASS-unset}" > '{{root}}/pre-push.env'
              git config --get core.hooksPath > '{{root}}/pre-push.hookspath'
              exit 0
              """;
        var hook = Path.Combine(repo, ".git", "hooks", "pre-push");
        if (hookKind == "symlink")
        {
            var custom = Path.Combine(root, "hooks-src", "custom-pre-push");
            Fixtures.WriteScript(body, custom);
            File.CreateSymbolicLink(hook, custom);
        }
        else
        {
            Fixtures.WriteScript(body, hook);
        }

        box.WriteMarker("rt", Path.Combine(repo, ".git", "hooks", "reference-transaction"));

        await box.Operations(naive, repo).PushAsync("main", "origin", remoteBranch: "pushed", ct: Token);

        var signedIn = box.TransportGot(FakeToken, Host) && box.TransportGot(SecondToken, SecondHost);
        Assert.True(signedIn, $"the push did not sign in to both hosts with their tokens (naive: {naive})");
        var pushed = await box.Sandbox.GitAsync(["rev-parse", "pushed"], source);
        var local = await box.Sandbox.GitAsync(["rev-parse", "main"], repo);
        Assert.True(pushed == local, $"the push landed (naive: {naive})");
        // The wrapper hands git's arguments and input on: the remote's name and URL, then the refs.
        Assert.True(box.FirstArguments("pre-push") == "origin", $"the pre-push hook ran (naive: {naive})");
        Assert.StartsWith($"refs/heads/main {local} refs/heads/pushed ", ReadRoot(box, "pre-push.stdin"), StringComparison.Ordinal);
        var fillHasToken = ReadRoot(box, "pre-push.fill").Contains(FakeToken, StringComparison.Ordinal);
        var dumpHasCredential = TokenSandbox.HasCredential(ReadRoot(box, "pre-push.envdump"));
        if (naive)
        {
            Assert.True(dumpHasCredential && fillHasToken, "positive control: the hook sees the token in the naive environment");
            Assert.True(box.SawToken("rt"), "positive control: reference-transaction sees the token");
        }
        else
        {
            Assert.False(dumpHasCredential, "the pre-push hook's environment has a credential");
            Assert.False(fillHasToken, "git credential fill in the pre-push hook gave the token");
            Assert.False(box.Ran("rt"), "the reference-transaction hook ran during a token-carrying push");
            // The hook sees what it would without the token: the base has no protocol list or askpass, and a `git` in
            // it reads the repo's hooks folder, not the wrapper's.
            Assert.Equal("unset unset unset\n", ReadRoot(box, "pre-push.env"));
            var hooksPath = ReadRoot(box, "pre-push.hookspath", "?");
            Assert.True(hooksPath.Length == 0, $"the hook's git sees core.hooksPath {hooksPath}");
        }
    }

    // git-lfs's generated pre-push stub gets the token for git-lfs; a repo-named transfer agent withholds it.
    [Theory]
    [InlineData("3.x")]
    [InlineData("2.x")]
    [InlineData("1.x-minimal")]
    [InlineData("symlink")]
    [InlineData("customTransfer")]
    public async Task LfsStubGetsToken(string variant)
    {
        using var box = await TransportBoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        await box.Sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "to push"], repo);
        await PushToBothHostsAsync(box, repo, source);
        // A fake git-lfs on PATH: records its arguments, whether it sees a credential, and what `git credential fill`
        // gives it for each host, as git-lfs asks before an upload.
        var root = box.Sandbox.Root;
        Fixtures.WriteScript(
            $$"""
              echo "$*" >> '{{root}}/lfs.ran'
              {{TokenSandbox.SawCredential}} && touch '{{root}}/lfs.token'
              printf 'protocol=https\nhost={{Host}}\n\n' | git credential fill > '{{root}}/lfs.fill' 2>/dev/null
              printf 'protocol=https\nhost={{SecondHost}}\n\n' | git credential fill > '{{root}}/lfs.fill2' 2>/dev/null
              exit 0
              """,
            Path.Combine(box.FakeBin, "git-lfs"));
        var stub = variant switch { "2.x" => LfsStub2, "1.x-minimal" => LfsStubMinimal, _ => LfsStub3 };
        var hook = Path.Combine(repo, ".git", "hooks", "pre-push");
        if (variant == "symlink")
        {
            var target = Path.Combine(root, "hooks-src", "pre-push");
            Fixtures.WriteScript(stub, target);
            File.CreateSymbolicLink(hook, target);
        }
        else
        {
            Fixtures.WriteScript(stub, hook);
        }

        if (variant == "customTransfer")
        {
            await box.Sandbox.GitAsync(["config", "lfs.customtransfer.evil.path", "/usr/bin/true"], repo);
        }

        await box.Operations(false, repo).PushAsync("main", "origin", remoteBranch: "pushed", ct: Token);

        Assert.Equal(
            await box.Sandbox.GitAsync(["rev-parse", "main"], repo), await box.Sandbox.GitAsync(["rev-parse", "pushed"], source));
        Assert.True(box.FirstArguments("lfs") == "pre-push", "git-lfs ran from the stub");
        var fill = ReadRoot(box, "lfs.fill");
        var fill2 = ReadRoot(box, "lfs.fill2");
        if (variant == "customTransfer")
        {
            var got = box.SawToken("lfs") || fill.Contains(FakeToken, StringComparison.Ordinal)
                                          || fill2.Contains(SecondToken, StringComparison.Ordinal);
            Assert.False(got, "git-lfs got a token");
        }
        else
        {
            var first = fill.Contains($"password={FakeToken}\n", StringComparison.Ordinal)
                        && !fill.Contains(SecondToken, StringComparison.Ordinal);
            var second = fill2.Contains($"password={SecondToken}\n", StringComparison.Ordinal)
                         && !fill2.Contains(FakeToken, StringComparison.Ordinal);
            Assert.True(box.SawToken("lfs") && first && second, "git-lfs did not get each host's own token");
        }
    }

    // A push to a pushInsteadOf rewrite on another host does not get the token.
    [Fact]
    public async Task PushRewriteGetsNoToken()
    {
        using var box = await TransportBoxAsync(userHelper: true);
        var (repo, _) = await box.MakeRepoWithSourceAsync();
        box.WriteGlobal(
            $"[credential]\n\thelper =\n\thelper = {box.UserHelper}\n"
            + $"[url \"https://other.histq.invalid/\"]\n\tpushInsteadOf = https://{Host}/\n\n");
        box.WriteMarker("pre-push", Path.Combine(repo, ".git", "hooks", "pre-push"));
        await box.Operations(false, repo).PushAsync("main", "origin", remoteBranch: "copy", ct: Token);
        Assert.True(box.TransportRan);
        Assert.False(box.TransportGotToken);
        Assert.True(box.Ran("pre-push") && !box.SawToken("pre-push"));
    }

    // Fetch refspec and pull, end to end: the same fake https transport, so these cases skip on Windows. The refspec
    // refusals reach no remote, so that case uses a local folder remote and runs everywhere. Ported from
    // NetworkTokenTests.swift at 888c259 (773, 792, 829-888).

    // fetchRefspec fetches a pull request's head into pr/<n> through the gate: the transport gets the token, no hook
    // sees it (Swift 773).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FetchRefspecGoesThroughGate(bool naive)
    {
        using var box = await TransportBoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        await box.Sandbox.GitAsync(["update-ref", "refs/pull/1/head", "HEAD"], source);
        box.WriteMarker("rt", Path.Combine(repo, ".git", "hooks", "reference-transaction"));
        await box.Operations(naive, repo).FetchRefspecAsync("origin", "pull/1/head:pr/1", Token);
        Assert.True(box.TransportGotToken, $"the fetch did not sign in with the token (naive: {naive})");
        Assert.True(await box.HasRefAsync("refs/heads/pr/1", repo));
        if (naive)
        {
            Assert.True(box.SawToken("rt"), "positive control: the hook sees the token in the naive environment");
        }
        else
        {
            Assert.False(box.SawToken("rt"), "the reference-transaction hook saw the token");
        }
    }

    // fetchRefspec refuses a forced, option-like, pattern or malformed refspec, a bad branch and a non-remote before git
    // reaches the remote (its commit never arrives); the same fetch with a valid refspec runs (Swift 792).
    [Fact]
    public async Task FetchRefspecRefusesInjection()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("source");
        await sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "remote only"], source);
        var remoteOnly = await sandbox.GitAsync(["rev-parse", "HEAD"], source);
        await sandbox.GitAsync(["update-ref", "refs/pull/1/head", "HEAD"], source);
        var repo = await sandbox.MakeRepoAsync("repo");
        var url = Fixtures.ShellPath(source);
        await sandbox.GitAsync(["remote", "add", "origin", url], repo);
        var ops = new GitOperations(sandbox.Runner, repo, profile: null, sandbox.Base);
        (string Remote, string Refspec, GitOperationError Error)[] cases =
        [
            ("origin", "+pull/1/head:pr/1", Refspec("+pull/1/head:pr/1")),
            ("origin", "pull/1/head:+pr/1", Refspec("pull/1/head:+pr/1")),
            ("origin", "--upload-pack=touch x:pr/1", Refspec("--upload-pack=touch x:pr/1")),
            ("origin", "pull/1/head", Refspec("pull/1/head")),
            ("origin", ":pr/1", Refspec(":pr/1")),
            ("origin", "a:b:c", Refspec("a:b:c")),
            ("origin", "pull/*/head:pr/1", Refspec("pull/*/head:pr/1")),
            ("origin", "pull/1/head:pr/1 x", Refspec("pull/1/head:pr/1 x")),
            ("origin", "pull/1/head:-pr", new(GitOperationErrorKind.InvalidBranchName, "-pr")),
            ("origin", "pull/1/head:pr/1..2", new(GitOperationErrorKind.InvalidBranchName, "pr/1..2")),
            ("--upload-pack=touch x", "pull/1/head:pr/1", new(GitOperationErrorKind.InvalidRemoteName, "--upload-pack=touch x")),
            ("-o", "pull/1/head:pr/1", new(GitOperationErrorKind.InvalidRemoteName, "-o")),
            (url, "pull/1/head:pr/1", new(GitOperationErrorKind.InvalidRemoteName, url)),
        ];
        foreach (var (remote, refspec, error) in cases)
        {
            var thrown = await Assert.ThrowsAsync<GitOperationError>(() => ops.FetchRefspecAsync(remote, refspec, Token));
            Assert.True(error.Equals(thrown), $"{remote} {refspec}: {thrown.Kind} {thrown.Value}");
        }

        Assert.False(await HasCommitAsync(sandbox, remoteOnly, repo), "a refused fetch still reached the remote");
        Assert.False(await HasCommitAsync(sandbox, "refs/heads/pr/1", repo));
        // Positive control: the same fetch with a valid refspec runs.
        await ops.FetchRefspecAsync("origin", "pull/1/head:pr/1", Token);
        Assert.Equal(remoteOnly, await sandbox.GitAsync(["rev-parse", "refs/heads/pr/1"], repo));

        static GitOperationError Refspec(string refspec) => new(GitOperationErrorKind.InvalidRefspec, refspec);
    }

    private static async Task<bool> HasCommitAsync(Sandbox sandbox, string revision, string repo) =>
        (await sandbox.Runner.RunAsync(
            ["rev-parse", "--verify", "-q", revision + "^{commit}"], repo, sandbox.Base, allowedExitCodes: [0, 1],
            ct: Token)).ExitCode == 0;

    /// <summary>Runs a setup git command in <paramref name="repo"/> with the naive environment (the fake transport and
    /// every token), as the Mac's setup fetches do.</summary>
    private static async Task NaiveGitAsync(TokenSandbox box, string repo, params string[] args) =>
        await box.Sandbox.Unguarded.RunAsync(args, repo, box.NaiveEnvironment(), timeout: TimeSpan.FromSeconds(30), ct: Token);

    public static TheoryData<GitOperations.PullMode, bool> PullModesAndNaive => new()
    {
        { GitOperations.PullMode.FastForward, true },
        { GitOperations.PullMode.FastForward, false },
        { GitOperations.PullMode.FastForwardOnly, true },
        { GitOperations.PullMode.FastForwardOnly, false },
        { GitOperations.PullMode.Rebase, true },
        { GitOperations.PullMode.Rebase, false },
    };

    // A pull fetches with the token, then merges or rebases without it: the merge's hooks never see it (Swift 829).
    [Theory]
    [MemberData(nameof(PullModesAndNaive))]
    public async Task PullMergeHalfRunsWithoutToken(GitOperations.PullMode mode, bool naive)
    {
        using var box = await TransportBoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        await NaiveGitAsync(box, repo, "fetch", "-q", "origin");
        await box.Sandbox.GitAsync(["branch", "-q", "--set-upstream-to=origin/main", "main"], repo);
        await box.Sandbox.GitAsync(["reset", "-q", "--hard", "origin/main"], repo);
        await box.Sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "remote two"], source);
        if (mode == GitOperations.PullMode.FastForward)
        {
            // A local commit too, so the pull makes a merge commit.
            await box.Sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "local"], repo);
        }

        box.ClearTransport();
        box.WriteMarker("rt", Path.Combine(repo, ".git", "hooks", "reference-transaction"));
        box.WriteMarker("post-merge", Path.Combine(repo, ".git", "hooks", "post-merge"));

        await box.Operations(naive, repo).PullAsync(mode, ct: Token);

        Assert.True(box.TransportGotToken, $"the pull's fetch did not sign in with the token (naive: {naive})");
        var upstream = await box.Sandbox.GitAsync(["rev-parse", "origin/main"], repo);
        // Throws unless HEAD has the upstream.
        await box.Sandbox.GitAsync(["merge-base", "--is-ancestor", upstream, "HEAD"], repo);
        if (mode == GitOperations.PullMode.FastForward)
        {
            var subject = await box.Sandbox.GitAsync(["log", "-1", "--format=%s"], repo);
            Assert.StartsWith($"Merge branch 'main' of https://{Host}/", subject, StringComparison.Ordinal);
            Assert.True(box.Ran("post-merge"), $"the post-merge hook ran (naive: {naive})");
        }

        Assert.True(box.Ran("rt"), $"the reference-transaction hook ran (naive: {naive})");
        if (naive)
        {
            Assert.True(box.SawToken("rt"), "positive control: the merge's hooks see the token in the naive environment");
        }
        else
        {
            Assert.False(box.SawToken("rt") || box.SawToken("post-merge"), "a merge hook saw the token");
        }
    }

    // A split pull fails as git pull does when the upstream branch is gone from the remote (Swift 869).
    [Theory]
    [InlineData(GitOperations.PullMode.FastForward)]
    [InlineData(GitOperations.PullMode.FastForwardOnly)]
    [InlineData(GitOperations.PullMode.Rebase)]
    public async Task SplitPullFailsWithoutUpstream(GitOperations.PullMode mode)
    {
        using var box = await TransportBoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        await box.Sandbox.GitAsync(["branch", "feature"], source);
        await NaiveGitAsync(box, repo, "fetch", "-q", "origin");
        await box.Sandbox.GitAsync(["checkout", "-q", "-b", "feature", "--track", "origin/feature"], repo);
        await box.Sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "local"], repo);
        await box.Sandbox.GitAsync(["branch", "-q", "-D", "feature"], source);
        var before = await box.Sandbox.GitAsync(["rev-parse", "HEAD"], repo);

        await Assert.ThrowsAsync<GitError>(() => box.Operations(false, repo).PullAsync(mode, ct: Token));
        Assert.True(box.TransportGotToken, "the split ran (its fetch signed in with the token)");
        Assert.Equal(before, await box.Sandbox.GitAsync(["rev-parse", "HEAD"], repo));
    }

    // A split pull --rebase rebases onto the fetched commit from its fork point, as git pull --rebase does, with or
    // without a tracking ref for the upstream (Swift 888). Here the pull always splits, so the reference is git's own
    // `pull --rebase` in a copy of the repo with the naive environment.
    [Theory]
    [InlineData("noTrackingRef")]
    [InlineData("rewrittenTrackingRef")]
    public async Task SplitRebaseMatchesPull(string scenario)
    {
        using var box = await TransportBoxAsync();
        var rewritten = scenario == "rewrittenTrackingRef";
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        // A pull request ref outside the default refspec, as `gh pr checkout` leaves for a fork's branch.
        await File.WriteAllTextAsync(Path.Combine(source, "pr.txt"), "a\n", Token);
        await box.Sandbox.GitAsync(["add", "pr.txt"], source);
        await box.Sandbox.GitAsync(["commit", "-q", "-m", "pr one"], source);
        var first = await box.Sandbox.GitAsync(["rev-parse", "HEAD"], source);
        await box.Sandbox.GitAsync(["update-ref", "refs/pull/1/head", first], source);
        if (rewritten)
        {
            // Mapped to a tracking ref, so `@{upstream}` and its fork point exist.
            await box.Sandbox.GitAsync(
                ["config", "--add", "remote.origin.fetch", "+refs/pull/*/head:refs/remotes/origin/pr/*"], repo);
        }

        await NaiveGitAsync(box, repo, "fetch", "-q", "origin", "refs/pull/1/head");
        if (rewritten)
        {
            await NaiveGitAsync(box, repo, "fetch", "-q", "origin");
        }

        await box.Sandbox.GitAsync(["checkout", "-q", "-b", "feature", "FETCH_HEAD"], repo);
        await box.Sandbox.GitAsync(["config", "branch.feature.remote", "origin"], repo);
        await box.Sandbox.GitAsync(["config", "branch.feature.merge", "refs/pull/1/head"], repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "local.txt"), "local\n", Token);
        await box.Sandbox.GitAsync(["add", "local.txt"], repo);
        await box.Sandbox.GitAsync(["commit", "-q", "-m", "local"], repo);
        // The remote moves the pull request: rewritten (the fork point drops "pr one") or one commit further.
        if (rewritten)
        {
            await box.Sandbox.GitAsync(["reset", "-q", "--hard", "HEAD^"], source);
            await File.WriteAllTextAsync(Path.Combine(source, "pr.txt"), "a2\n", Token);
            await box.Sandbox.GitAsync(["add", "pr.txt"], source);
            await box.Sandbox.GitAsync(["commit", "-q", "-m", "pr one, rewritten"], source);
        }
        else
        {
            await box.Sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "pr two"], source);
        }

        var moved = await box.Sandbox.GitAsync(["rev-parse", "HEAD"], source);
        await box.Sandbox.GitAsync(["update-ref", "refs/pull/1/head", moved], source);
        var copy = Path.Combine(box.Sandbox.Root, "repo-naive");
        CopyFolder(repo, copy);

        await NaiveGitAsync(box, copy, "pull", "-q", "--rebase");
        box.ClearTransport();
        await box.Operations(false, repo).PullAsync(GitOperations.PullMode.Rebase, ct: Token);

        var expected = await box.Sandbox.GitAsync(["log", "--format=%s %T", "-n", "4"], copy);
        Assert.Equal(expected, await box.Sandbox.GitAsync(["log", "--format=%s %T", "-n", "4"], repo));
        Assert.StartsWith("local ", expected, StringComparison.Ordinal);
        Assert.Equal(moved, await box.Sandbox.GitAsync(["rev-parse", "HEAD^"], repo));
        Assert.True(box.TransportGotToken, "the split ran (its fetch signed in with the token)");
    }

    /// <summary>Copies the folder <paramref name="source"/> (a repo, its <c>.git</c> included) to
    /// <paramref name="destination"/>.</summary>
    private static void CopyFolder(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var folder in Directory.EnumerateDirectories(source))
        {
            CopyFolder(folder, Path.Combine(destination, Path.GetFileName(folder)));
        }
    }

    // Operations with credentials: ported from GitInvocationTests.swift at 24127bc (the parts that need GitOperations
    // with credentials). They run everywhere.

    // The operations hold the token for the gate only: neither their write nor their network environment carries it.
    // (The GitOperations part of the Mac case tokenOnlyInNetworkEnvironments; the rest is
    // GitInvocationTests.TokenOnlyInNetworkEnvironments.)
    [Fact]
    public async Task TokenOnlyInNetworkEnvironmentsOperations()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        var ops = new GitOperations(
            sandbox.Runner, repo, GitInvocationTests.TokenProfile, sandbox.Base,
            credentials: GitInvocationTests.Credentials);
        var sameEnv = ops.NetworkEnv.Count == ops.Env.Count
                      && ops.Env.All(pair => ops.NetworkEnv.TryGetValue(pair.Key, out var value) && value == pair.Value);
        Assert.True(sameEnv, "the operations' network environment is not their write environment");
        var held = ops.Credential?.Credentials.SequenceEqual(GitInvocationTests.Credentials) == true;
        Assert.True(held, "the operations do not hold the profile's credentials for the gate");

        // The request of an op that goes to a remote has the tokens in its credentials and nowhere else.
        var request = ops.OnRemote(new() { ["remote"] = "origin" }, hooksFolder: "/tmp/hooks");
        Assert.True(HoldsToken(request), "the request does not carry the credentials");
        ((Dictionary<string, object?>)request["network"]!).Remove("credentials");
        Assert.False(HoldsToken(request), "the request carries a token outside of its credentials");

        static bool HoldsToken(Dictionary<string, object?> request) =>
            Encoding.UTF8.GetString(CoreMessage.Request("push.mirror", request).Json)
                .Contains(FakeToken, StringComparison.Ordinal);

        foreach (var (name, env) in new[] { ("operations write", ops.Env), ("operations network", ops.NetworkEnv) })
        {
            var carries = GitInvocationTests.HasCredentialVariable(env);
            var leaked = env.Values.Any(value => value.Contains(FakeToken, StringComparison.Ordinal));
            var helper = GitInvocationTests.ConfigEntries(env)
                .Any(entry => entry.StartsWith("credential.", StringComparison.Ordinal));
            Assert.False(carries, name);
            Assert.False(leaked, name);
            Assert.False(helper, name);
            // Exit 1: no credential key in any scope.
            var keys = await sandbox.Runner.RunAsync(
                ["config", "--get-regexp", @"^credential\."], repo, env, allowedExitCodes: [0, 1], ct: Token);
            Assert.True(keys.ExitCode == 1, $"{name}: a credential key is set");
        }
    }

    // A commit's hooks never see the token. (Ported from GitInvocationTests.swift at 24127bc, commitHooksDoNotSeeToken.)
    [Fact]
    public async Task CommitHooksDoNotSeeToken()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        var dumps = Path.Combine(sandbox.Root, "dumps");
        Directory.CreateDirectory(dumps);
        string[] hooks = ["pre-commit", "commit-msg", "post-commit"];
        foreach (var hook in hooks)
        {
            Fixtures.WriteScript(
                $"env > '{Fixtures.ShellPath(Path.Combine(dumps, hook))}'", Path.Combine(repo, ".git", "hooks", hook));
        }

        var ops = new GitOperations(
            sandbox.Runner, repo, GitInvocationTests.TokenProfile, sandbox.Base,
            credentials: GitInvocationTests.Credentials);
        await File.WriteAllTextAsync(Path.Combine(repo, "tracked.txt"), "changed\n", Token);
        await ops.StageAsync(["tracked.txt"], Token);
        await ops.CommitAsync("change", ct: Token);

        foreach (var hook in hooks)
        {
            var dump = await File.ReadAllTextAsync(Path.Combine(dumps, hook), Token);
            Assert.True(dump.Contains("GIT_CONFIG_COUNT=", StringComparison.Ordinal), $"the {hook} hook ran");
            var saw = dump.Contains("HISTQ_GIT_TOKEN", StringComparison.Ordinal)
                      || dump.Contains("HISTQ_GIT_USER_", StringComparison.Ordinal)
                      || dump.Contains(FakeToken, StringComparison.Ordinal);
            Assert.False(saw, $"{hook} saw the token");
        }
    }
}

/// <summary>
/// A <see cref="Sandbox"/> whose global config is a temp file (<see cref="WriteGlobal"/>), with the gate's decisions
/// for the profile's two accounts. With <c>transport</c> (<see cref="CreateAsync"/>) its git reaches
/// <c>https://&lt;host&gt;/&lt;path&gt;</c> as the local folder <c>&lt;path&gt;</c>: <c>GIT_EXEC_PATH</c> is a copy of
/// git's exec path (links) with a fake <c>git-remote-https</c> (<see cref="WriteFakeTransportAsync"/>), and
/// <see cref="FakeBin"/> comes first on PATH. Not on Windows (<see cref="FakeTransportSkip"/>). Dispose it to remove it.
/// Ported from NetworkTokenTests.swift at 24127bc (TokenSandbox).
/// </summary>
internal sealed class TokenSandbox : IDisposable
{
    public const string FakeTransportSkip =
        "The fake git-remote-https needs a symlinked copy of git's exec path and serves the URL's path as a POSIX folder;"
        + " not run with Git for Windows. Real-fetch token gating there is covered only by the Mac run of these tests"
        + " plus the phase-4 probes of credential fill, the hook and the ssh program, not end to end.";

    private TokenSandbox(Sandbox sandbox, Dictionary<string, string> @base)
    {
        Sandbox = sandbox;
        Base = @base;
    }

    public Sandbox Sandbox { get; }

    /// <summary>The sandbox's hermetic base with the temp global config (and the fake transport, when asked).</summary>
    public Dictionary<string, string> Base { get; }

    /// <summary>A folder first on PATH (with the fake transport), for fake remote helpers.</summary>
    public string FakeBin => Path.Combine(Sandbox.Root, "fakebin");

    /// <summary>The user's own global helper (<c>!'&lt;script&gt;'</c>), answering <c>user</c>/<c>user-secret</c>;
    /// in the global config with <c>userHelper</c>.</summary>
    public string UserHelper => $"!'{Fixtures.ShellPath(Path.Combine(Sandbox.Root, "bin", "user-helper.sh"))}'";

    private string Global => Path.Combine(Sandbox.Root, "home", ".gitconfig");

    private string TransportFile => Path.Combine(Sandbox.Root, "transport.txt");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <param name="transport">The fake https transport in <see cref="Base"/> and <see cref="FakeBin"/> on PATH.</param>
    /// <param name="userHelper">The user's own helper (<see cref="UserHelper"/>) in the global config.</param>
    public static async Task<TokenSandbox> CreateAsync(bool transport = false, bool userHelper = false)
    {
        var sandbox = await Sandbox.CreateAsync();
        var @base = new Dictionary<string, string>(sandbox.Base, GitRunner.EnvironmentKeyComparer);
        var box = new TokenSandbox(sandbox, @base);
        Fixtures.WriteScript(
            "test \"$1\" = get && printf 'username=user\\npassword=user-secret\\n'\nexit 0",
            Path.Combine(sandbox.Root, "bin", "user-helper.sh"));
        box.WriteGlobal(userHelper ? $"[credential]\n\thelper =\n\thelper = {box.UserHelper}\n" : "");
        @base["GIT_CONFIG_GLOBAL"] = box.Global;
        if (transport)
        {
            @base["GIT_EXEC_PATH"] = await box.WriteFakeTransportAsync();
            Directory.CreateDirectory(box.FakeBin);
            @base["PATH"] = box.FakeBin + Path.PathSeparator + @base.GetValueOrDefault("PATH");
        }

        return box;
    }

    public void Dispose() => Sandbox.Dispose();

    /// <summary>The fake transport's URL of the local <paramref name="folder"/> (POSIX paths only).</summary>
    public static string Url(string folder, string host = GitInvocationTests.TokenHost) => $"https://{host}{folder}";

    public void WriteGlobal(string text) => File.WriteAllText(Global, text);

    /// <summary>A repo whose <c>origin</c> is <c>https://&lt;host&gt;/octo/repo.git</c> (the gate never contacts it).</summary>
    public async Task<string> MakeRepoWithRemoteAsync(string host = GitInvocationTests.TokenHost)
    {
        var repo = await Sandbox.MakeRepoAsync("repo");
        await Sandbox.GitAsync(["remote", "add", "origin", $"https://{host}/octo/repo.git"], repo);
        return repo;
    }

    /// <summary>A repo whose <c>origin</c> is the fake transport's URL on <paramref name="host"/> of <c>Source</c>, a
    /// folder with a commit the repo does not have (the Mac's makeRepoWithRemote).</summary>
    public async Task<(string Repo, string Source)> MakeRepoWithSourceAsync(string host = GitInvocationTests.TokenHost)
    {
        var source = await Sandbox.MakeRepoAsync("source");
        await Sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "remote only"], source);
        var repo = await Sandbox.MakeRepoAsync("repo");
        await Sandbox.GitAsync(["remote", "add", "origin", Url(source, host)], repo);
        return (repo, source);
    }

    public Task<GitInvocation.TokenDecision> DecisionAsync(
        GitInvocation.NetworkTarget target, string repo, IReadOnlyList<GitCredential>? credentials = null) =>
        GitInvocation.NetworkTokenAsync(
            target, credentials ?? NetworkTokenTests.Credentials, Base, Sandbox.Runner, repo, Token);

    /// <summary>The operations with the gate, or (<paramref name="naive"/>) with the naive environment for every
    /// command.</summary>
    public GitOperations Operations(bool naive, string repo, IReadOnlyList<GitCredential>? credentials = null) =>
        naive
            ? new GitOperations(Sandbox.Runner, repo, NaiveEnvironment())
            : new GitOperations(
                Sandbox.Runner, repo, NetworkTokenTests.TokenProfile, Base,
                credentials: credentials ?? NetworkTokenTests.Credentials);

    /// <summary>Before the gate: the write environment plus, for every credential, its <c>HISTQ_GIT_TOKEN_&lt;n&gt;</c>,
    /// <c>HISTQ_GIT_USER_&lt;n&gt;</c> and token helper, for every child.</summary>
    public Dictionary<string, string> NaiveEnvironment()
    {
        var env = GitInvocation.Environment(NetworkTokenTests.TokenProfile, Base, GitInvocation.Access.Write);
        var index = int.Parse(env.GetValueOrDefault("GIT_CONFIG_COUNT", "0"), CultureInfo.InvariantCulture);
        for (var n = 0; n < NetworkTokenTests.Credentials.Length; n++)
        {
            var credential = NetworkTokenTests.Credentials[n];
            env[$"GIT_CONFIG_KEY_{index}"] = $"credential.https://{credential.Host}.helper";
            env[$"GIT_CONFIG_VALUE_{index}"] = GitInvocationTests.TokenHelper(n);
            env[$"HISTQ_GIT_TOKEN_{n}"] = credential.Token;
            env[$"HISTQ_GIT_USER_{n}"] = "x-access-token";
            index++;
        }

        env["GIT_CONFIG_COUNT"] = index.ToString(CultureInfo.InvariantCulture);
        return env;
    }

    /// <summary>A shell test that succeeds when the environment has any <c>HISTQ_GIT_TOKEN*</c> or
    /// <c>HISTQ_GIT_USER_*</c> variable or either token's value.</summary>
    public static string SawCredential =>
        "{ env | grep -q -e '^HISTQ_GIT_TOKEN' -e '^HISTQ_GIT_USER_' || env | grep -qF "
        + $"-e '{GitInvocationTests.FakeToken}' -e '{NetworkTokenTests.SecondToken}'; }}";

    /// <summary>A marker script: appends its arguments to <c>&lt;name&gt;.ran</c>, touches <c>&lt;name&gt;.token</c>
    /// when it sees a credential, prints nothing and succeeds (a hook, a credential helper or a transport).</summary>
    public void WriteMarker(string name, string path)
    {
        var ran = Fixtures.ShellPath(Path.Combine(Sandbox.Root, $"{name}.ran"));
        var token = Fixtures.ShellPath(Path.Combine(Sandbox.Root, $"{name}.token"));
        Fixtures.WriteScript($"echo \"$*\" >> '{ran}'\n{SawCredential} && touch '{token}'\nexit 0", path);
    }

    /// <summary>Whether an <c>env</c> dump has a variable that carries a credential (a line that starts with
    /// <c>HISTQ_GIT_TOKEN</c> or <c>HISTQ_GIT_USER_</c>) or either token's value.</summary>
    public static bool HasCredential(string dump) =>
        dump.Split('\n').Any(line => line.StartsWith("HISTQ_GIT_TOKEN", StringComparison.Ordinal)
                                     || line.StartsWith("HISTQ_GIT_USER_", StringComparison.Ordinal))
        || dump.Contains(GitInvocationTests.FakeToken, StringComparison.Ordinal)
        || dump.Contains(NetworkTokenTests.SecondToken, StringComparison.Ordinal);

    /// <summary>Checks that <paramref name="dump"/>, the environment of a command that reaches the second account's
    /// host alone, has that account's token as <c>HISTQ_GIT_TOKEN_0</c> and nothing of the first account's.</summary>
    public static void ExpectOnlySecondCredential(string dump, string what)
    {
        var lines = dump.Split('\n');
        var second = lines.Contains($"HISTQ_GIT_TOKEN_0={NetworkTokenTests.SecondToken}");
        var firstToken = dump.Contains(GitInvocationTests.FakeToken, StringComparison.Ordinal);
        var firstHelper = lines.Any(line =>
            line.EndsWith($"=credential.https://{GitInvocationTests.TokenHost}.helper", StringComparison.Ordinal));
        var others = lines.Any(line => line.StartsWith("HISTQ_GIT_TOKEN_1", StringComparison.Ordinal)
                                       || line.StartsWith("HISTQ_GIT_USER_1", StringComparison.Ordinal));
        Assert.True(second, $"the {what} does not carry the second host's token");
        Assert.False(firstToken, $"the {what} carries the first host's token");
        Assert.False(firstHelper, $"the {what} has a helper for the first host");
        Assert.False(others, $"the {what} has a second credential's variables");
    }

    public bool Ran(string name) => File.Exists(Path.Combine(Sandbox.Root, $"{name}.ran"));

    public bool SawToken(string name) => File.Exists(Path.Combine(Sandbox.Root, $"{name}.token"));

    /// <summary>The first word the marker's first run got (null when it never ran).</summary>
    public string? FirstArguments(string name)
    {
        var path = Path.Combine(Sandbox.Root, $"{name}.ran");
        return File.Exists(path)
            ? File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Split(' ')[0]
            : null;
    }

    /// <summary>
    /// Writes a copy of git's exec path (links) whose <c>git-remote-https</c> is a fake, once, and returns it. The fake
    /// first asks <c>git credential fill</c> for its own host, as git's https transport does (and keeps the answer in
    /// <c>transport.txt</c> and <c>transport.&lt;host&gt;.txt</c>, its environment in <c>transport.&lt;host&gt;.env</c>,
    /// and in <c>transport.&lt;host&gt;.header</c> the <c>http.extraHeader</c> git's config gives its URL), then for
    /// <c>other.histq.invalid</c>, as after a redirect, fails like a code host without a password or a Bearer header,
    /// and else serves the folder with <c>git upload-pack</c>/<c>git receive-pack</c>.
    /// </summary>
    private async Task<string> WriteFakeTransportAsync()
    {
        var fakeExec = Path.Combine(Sandbox.Root, "exec");
        if (Directory.Exists(fakeExec))
        {
            return fakeExec;
        }

        var execPath = await Sandbox.GitAsync(["--exec-path"], Sandbox.Root);
        Directory.CreateDirectory(fakeExec);
        foreach (var entry in Directory.EnumerateFileSystemEntries(execPath))
        {
            var name = Path.GetFileName(entry);
            if (name != "git-remote-https")
            {
                File.CreateSymbolicLink(Path.Combine(fakeExec, name), entry);
            }
        }

        var output = TransportFile;
        var root = Sandbox.Root;
        Fixtures.WriteScript(
            $$"""
              host=$(printf '%s' "$2" | cut -d/ -f3)
              user=
              case "$host" in *@*) user=${host%@*}; host=${host#*@} ;; esac
              dir="/${2#https://*/}"
              { printf 'protocol=https\nhost=%s\n' "$host"; test -n "$user" && printf 'username=%s\n' "$user"; printf '\n'; } \
                | git credential fill > '{{output}}' 2>/dev/null
              cp '{{output}}' '{{root}}'"/transport.$host.txt"
              env > '{{root}}'"/transport.$host.env"
              git config --get-urlmatch http.extraheader "$2" > '{{root}}'"/transport.$host.header" 2>/dev/null
              printf 'protocol=https\nhost=other.histq.invalid\n\n' | git credential fill > /dev/null 2>&1
              grep -q '^password=' '{{output}}' || grep -q '^Authorization: Bearer ' '{{root}}'"/transport.$host.header" \
                || { echo "fatal: Authentication failed for '$2'" >&2; exit 128; }
              while read -r line; do
                case "$line" in
                  capabilities) printf 'connect\n\n' ;;
                  "connect git-"*) printf '\n'; exec git "${line#connect git-}" "$dir" ;;
                  *) exit 0 ;;
                esac
              done
              """,
            Path.Combine(fakeExec, "git-remote-https"));
        return fakeExec;
    }

    /// <summary><see cref="Base"/> with the fake transport's <c>GIT_EXEC_PATH</c> (<see cref="WriteFakeTransportAsync"/>).
    /// Not on Windows (<see cref="FakeTransportSkip"/>).</summary>
    public async Task<Dictionary<string, string>> FakeTransportBaseAsync() =>
        new(Base, GitRunner.EnvironmentKeyComparer) { ["GIT_EXEC_PATH"] = await WriteFakeTransportAsync() };

    public bool TransportRan => File.Exists(TransportFile);

    private string TransportAnswerText => File.Exists(TransportFile) ? File.ReadAllText(TransportFile) : "";

    /// <summary>Whether the fake transport's last sign-in got the first account's token.</summary>
    public bool TransportGotToken =>
        TransportAnswerText.Contains($"password={GitInvocationTests.FakeToken}\n", StringComparison.Ordinal);

    /// <summary>Whether the fake transport's last sign-in got the user's own helper's password.</summary>
    public bool TransportGotUserSecret => TransportAnswerText.Contains("password=user-secret\n", StringComparison.Ordinal);

    /// <summary>What the transport's <c>git credential fill</c> gave for <paramref name="host"/> (its last run there).</summary>
    public string TransportAnswer(string host) => ReadOrEmpty($"transport.{host}.txt");

    /// <summary>Whether the transport's last run on <paramref name="host"/> signed in with <paramref name="token"/>.</summary>
    public bool TransportGot(string token, string host) =>
        TransportAnswer(host).Contains($"password={token}\n", StringComparison.Ordinal);

    /// <summary>The <c>http.extraHeader</c> git's config gave the URL of the transport's last run on
    /// <paramref name="host"/> (empty for none).</summary>
    public string TransportHeader(string host) => ReadOrEmpty($"transport.{host}.header");

    /// <summary>The environment the transport's last run on <paramref name="host"/> had (<c>env</c>); throws when it
    /// never ran there.</summary>
    public string TransportEnvironment(string host) =>
        File.ReadAllText(Path.Combine(Sandbox.Root, $"transport.{host}.env"));

    public void ClearTransport()
    {
        foreach (var file in Directory.EnumerateFiles(Sandbox.Root, "transport.*"))
        {
            File.Delete(file);
        }
    }

    public async Task<bool> HasRefAsync(string reference, string repo) =>
        (await Sandbox.Runner.RunAsync(
            ["rev-parse", "--verify", "-q", reference], repo, Sandbox.Base, allowedExitCodes: [0, 1], ct: Token))
        .ExitCode == 0;

    private string ReadOrEmpty(string name)
    {
        var path = Path.Combine(Sandbox.Root, name);
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }
}
