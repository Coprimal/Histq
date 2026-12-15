// Fetch All, Fetch <remote> and auto-fetch (`GitOperations.BackgroundFetchAllAsync`) run one `git fetch <remote>` per
// remote, each through the token gate on its own: a remote on an account's host gets that host's token, a remote on
// another host runs with the user's own helpers and no token, and one remote that fails does not stop the others. A
// remote named like a remote group (which `git fetch <remote>` would fetch instead) gets no token, and auto-fetch
// leaves it out; a group named like no remote changes nothing. After a merged pull request, a branch the host deleted
// loses its remote-tracking ref alone (pruneRemoteBranchIfDeleted). Runs in TokenSandbox (fake https transport, no
// network, no credential store), so not with Git for Windows (TokenSandbox.FakeTransportSkip). A token is never put in
// a failure message: checks compare first, then report a bool. Ported from FetchRemotesTests.swift at 24127bc
// (remoteTags at 888c259, with pushTag and deleteRemoteTag; pruneMergedBranch at 888c259). The local-remote cases
// (prune, fetch tag, remote tags) use a plain Sandbox with no credentials, so they run on Windows too; they are not
// ported from the Mac.
namespace Histq.Core.Tests;

public sealed class FetchRemotesTests
{
    private const string OtherHost = "other.histq.invalid";

    private const string Host = GitInvocationTests.TokenHost;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A transport sandbox; skips on Windows.</summary>
    private static Task<TokenSandbox> BoxAsync(bool userHelper = false)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), TokenSandbox.FakeTransportSkip);
        return TokenSandbox.CreateAsync(transport: true, userHelper: userHelper);
    }

    /// <summary>A repo whose <c>broken</c> remote (added first, so fetched first) is <c>source</c> on
    /// <see cref="OtherHost"/>, which has no account, and whose <c>origin</c> is <c>source</c> on the profile's first
    /// account host.</summary>
    private static async Task<(string Repo, string Source)> MakeRepoAsync(TokenSandbox box)
    {
        var source = await box.Sandbox.MakeRepoAsync("source");
        await box.Sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "remote only"], source);
        var repo = await box.Sandbox.MakeRepoAsync("repo");
        await box.Sandbox.GitAsync(["remote", "add", "broken", TokenSandbox.Url(source, OtherHost)], repo);
        await box.Sandbox.GitAsync(["remote", "add", "origin", TokenSandbox.Url(source)], repo);
        return (repo, source);
    }

    /// <summary>Whether the transport's last run on <paramref name="host"/> had <c>HISTQ_GIT_TOKEN_0</c> set to
    /// <paramref name="token"/>.</summary>
    private static bool Carried(string token, string host, TokenSandbox box) =>
        box.TransportEnvironment(host).Split('\n').Contains($"HISTQ_GIT_TOKEN_0={token}");

    /// <summary>Origin's fetch carried its host's token alone, and the remote on <see cref="OtherHost"/> no token.</summary>
    private static void ExpectTokenOnAccountHostOnly(TokenSandbox box)
    {
        var tokenOnAccountHost = Carried(GitInvocationTests.FakeToken, Host, box);
        Assert.True(tokenOnAccountHost, "origin's fetch did not carry its host's token");
        var secondLeaked = box.TransportEnvironment(Host).Contains(NetworkTokenTests.SecondToken, StringComparison.Ordinal);
        Assert.False(secondLeaked, "origin's fetch carried the other account's token");
        var leaked = TokenSandbox.HasCredential(box.TransportEnvironment(OtherHost));
        Assert.False(leaked, "the remote on a host without an account got a token");
    }

    // Fetch All: a remote on a host without an account fails alone, the account host's remote still fetches with its
    // token.
    [Fact]
    public async Task FailingRemoteDoesNotStopTheOthers()
    {
        using var box = await BoxAsync();
        var (repo, _) = await MakeRepoAsync(box);
        var error = await Assert.ThrowsAsync<RemoteFetchFailure>(() => box.Operations(false, repo).FetchAllAsync(ct: Token));
        Assert.Equal(["broken"], error.Failures.Select(failure => failure.Remote));
        var withheld = Assert.IsType<NetworkTokenWithheld>(error.Failures[0].Error);
        Assert.Equal(GitErrorKind.Auth, withheld.Error.Kind);
        Assert.Equal(new NetworkTokenWithheld.WithheldReason.NoAccount(OtherHost), withheld.Reason);
        Assert.True(await box.HasRefAsync("refs/remotes/origin/main", repo), "origin was not fetched");
        Assert.False(await box.HasRefAsync("refs/remotes/broken/main", repo));
        ExpectTokenOnAccountHostOnly(box);
    }

    // Fetch All: the remote on a host without an account signs in with the user's own helper, never a token.
    [Fact]
    public async Task OtherHostUsesUserHelper()
    {
        using var box = await BoxAsync(userHelper: true);
        var (repo, _) = await MakeRepoAsync(box);
        await box.Operations(false, repo).FetchAllAsync(ct: Token);
        Assert.True(await box.HasRefAsync("refs/remotes/origin/main", repo));
        Assert.True(await box.HasRefAsync("refs/remotes/broken/main", repo));

        Assert.True(box.TransportGot(GitInvocationTests.FakeToken, Host), "origin did not get its token");
        Assert.True(box.TransportGot("user-secret", OtherHost), "the user's helper did not answer");
        var leaked = TokenSandbox.HasCredential(box.TransportEnvironment(OtherHost));
        Assert.False(leaked, "the remote on a host without an account got a token");
    }

    // Fetch <remote> fetches that remote alone; its sign-in failure on a host without an account says so.
    [Fact]
    public async Task FetchOneRemote()
    {
        using var box = await BoxAsync();
        var (repo, _) = await MakeRepoAsync(box);
        var ops = box.Operations(false, repo);
        await ops.FetchAsync("origin", ct: Token);
        Assert.True(await box.HasRefAsync("refs/remotes/origin/main", repo));
        Assert.True(box.TransportGot(GitInvocationTests.FakeToken, Host));
        Assert.True(box.TransportAnswer(OtherHost).Length == 0, "Fetch origin also reached the other remote");

        var withheld = await Assert.ThrowsAsync<NetworkTokenWithheld>(() => ops.FetchAsync("broken", ct: Token));
        Assert.Equal(new NetworkTokenWithheld.WithheldReason.NoAccount(OtherHost), withheld.Reason);
        var invalid = await Assert.ThrowsAsync<GitOperationError>(() => ops.FetchAsync("-x", ct: Token));
        Assert.Equal(new GitOperationError(GitOperationErrorKind.InvalidRemoteName, "-x"), invalid);
    }

    // A sign-in failure on a host whose account has an unusable token does not say the host has no account.
    [Fact]
    public async Task UnusableTokenIsStillAnAccount()
    {
        using var box = await BoxAsync();
        var (repo, _) = await box.MakeRepoWithSourceAsync();
        var unusable = GitInvocationTests.Credential with { Token = "two words" };
        var ops = new GitOperations(
            box.Sandbox.Runner, repo, NetworkTokenTests.TokenProfile, box.Base, credentials: [unusable]);
        var error = await Assert.ThrowsAsync<GitError>(() => ops.FetchAsync("origin", ct: Token));
        Assert.Equal(GitErrorKind.Auth, error.Kind);
    }

    // Fetch <remote> takes any remote git lists, team/fork too, and no other name.
    [Fact]
    public async Task FetchExistingRemoteNames()
    {
        using var box = await BoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        await box.Sandbox.GitAsync(["remote", "add", "team/fork", TokenSandbox.Url(source)], repo);
        var ops = box.Operations(false, repo);
        await ops.FetchAsync("team/fork", ct: Token);
        Assert.True(await box.HasRefAsync("refs/remotes/team/fork/main", repo));
        Assert.True(box.TransportGot(GitInvocationTests.FakeToken, Host));
        foreach (var name in new[] { "nosuch", source })
        {
            var error = await Assert.ThrowsAsync<GitOperationError>(() => ops.FetchAsync(name, ct: Token));
            Assert.Equal(new GitOperationError(GitOperationErrorKind.InvalidRemoteName, name), error);
        }
    }

    // Fetch All shares one time limit: a remote reached after it fails with a timeout and never runs.
    [Fact]
    public async Task FetchAllSharesOneDeadline()
    {
        using var box = await BoxAsync();
        var (repo, _) = await MakeRepoAsync(box);
        var ops = new GitOperations(
            box.Sandbox.Runner, repo, NetworkTokenTests.TokenProfile, box.Base,
            credentials: NetworkTokenTests.Credentials, networkTimeout: TimeSpan.Zero);
        var error = await Assert.ThrowsAsync<RemoteFetchFailure>(() => ops.FetchAllAsync(ct: Token));
        Assert.Equal(["broken", "origin"], error.Failures.Select(failure => failure.Remote));
        Assert.All(error.Failures, failure =>
            Assert.Equal(GitErrorKind.Timeout, Assert.IsType<GitError>(failure.Error).Kind));
        Assert.False(box.TransportRan, "a remote fetched after the shared time limit");
    }

    // Auto-fetch.

    /// <summary><see cref="GitOperations.BackgroundFetchAllAsync"/> in <paramref name="repo"/> with the profile's two
    /// accounts.</summary>
    private static Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> BackgroundFetchAsync(
        TokenSandbox box, string repo) =>
        GitOperations.BackgroundFetchAllAsync(
            true, NetworkTokenTests.TokenProfile, box.Base, box.Sandbox.Runner, repo, NetworkTokenTests.Credentials,
            ct: Token);

    /// <summary>The tag names of each remote, sorted, as <c>remote: a b</c> lines.</summary>
    private static string[] TagNames(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> tags) =>
        tags.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}: {string.Join(" ", pair.Value.Keys.Order(StringComparer.Ordinal))}")
            .ToArray();

    // Auto-fetch: a remote on a host without an account fails alone, the account host's remote still fetches with its
    // token.
    [Fact]
    public async Task BackgroundFailingRemoteDoesNotStopTheOthers()
    {
        using var box = await BoxAsync();
        var (repo, source) = await MakeRepoAsync(box);
        await box.Sandbox.GitAsync(["tag", "v1"], source);
        var error = await Assert.ThrowsAsync<RemoteFetchFailure>(() => BackgroundFetchAsync(box, repo));
        Assert.Equal(["broken"], error.Failures.Select(failure => failure.Remote));
        Assert.Equal(GitErrorKind.Auth, Assert.IsType<GitError>(error.Failures[0].Error).Kind);
        // The remote that fetched was still listed: its tags come with the failure.
        Assert.Equal(["origin: v1"], TagNames(error.Tags));
        Assert.True(await box.HasRefAsync("refs/remotes/origin/main", repo), "origin was not fetched");
        Assert.False(await box.HasRefAsync("refs/remotes/broken/main", repo));
        ExpectTokenOnAccountHostOnly(box);
    }

    // Remote groups.

    // A remote named like a remote group gets no token from Fetch All or Fetch origin, and auto-fetch skips it alone.
    [Fact]
    public async Task RemoteGroupGetsNoToken()
    {
        using var box = await BoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        // Two members, so `git fetch origin` fetches them instead of origin (one member falls back to the remote).
        await box.Sandbox.GitAsync(
            ["config", "remotes.origin", $"{TokenSandbox.Url(source, OtherHost)} {TokenSandbox.Url(source)}"], repo);

        // Positive control: with every token in every child's environment, fetching origin reaches the other host.
        await Record.ExceptionAsync(() => box.Operations(true, repo).FetchAsync("origin", ct: Token));
        var controlLeaked = TokenSandbox.HasCredential(box.TransportEnvironment(OtherHost));
        Assert.True(controlLeaked, "positive control: fetching origin must reach the group's member on the other host");

        Assert.Equal(
            new GitInvocation.TokenDecision.RemoteGroup("origin"),
            await box.DecisionAsync(new GitInvocation.NetworkTarget.Fetch(["origin"]), repo));
        var ops = box.Operations(false, repo);
        foreach (var what in new[] { "Fetch All", "Fetch origin" })
        {
            box.ClearTransport();
            await Record.ExceptionAsync(() => what == "Fetch All" ? ops.FetchAllAsync(ct: Token) : ops.FetchAsync("origin", ct: Token));
            var otherLeaked = TokenSandbox.HasCredential(box.TransportEnvironment(OtherHost));
            var accountHostLeaked = TokenSandbox.HasCredential(box.TransportEnvironment(Host));
            Assert.False(otherLeaked, $"{what}: the group's member on the other host got a token");
            Assert.False(accountHostLeaked, $"{what}: a fetch in a repo with a remote group got a token");
        }

        // Auto-fetch leaves origin out (it would reach the other host) and still fetches the repo's other remote.
        await box.Sandbox.GitAsync(["remote", "add", "second", TokenSandbox.Url(source)], repo);
        // No user helper here: origin's group fetched without the token would fail on the other host and throw.
        box.ClearTransport();
        await BackgroundFetchAsync(box, repo);
        Assert.True(box.TransportAnswer(OtherHost).Length == 0, "auto-fetch fetched the group named like origin");
        Assert.True(await box.HasRefAsync("refs/remotes/second/main", repo), "auto-fetch skipped the other remote");
        var secondCarried = Carried(GitInvocationTests.FakeToken, Host, box);
        Assert.True(secondCarried, "the other remote's auto-fetch lost its token");
    }

    // A remote group named like no remote (remotes.all) leaves origin's fetch, push and auto-fetch token alone.
    [Fact]
    public async Task GroupNamedAllChangesNothing()
    {
        using var box = await BoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        await box.Sandbox.GitAsync(["remote", "add", "upstream", TokenSandbox.Url(source)], repo);
        await box.Sandbox.GitAsync(["config", "remotes.all", "origin upstream"], repo);
        var attach = new GitInvocation.TokenDecision.Attach([GitInvocationTests.Credential]);
        Assert.Equal(attach, await box.DecisionAsync(new GitInvocation.NetworkTarget.Fetch(["origin"]), repo));
        Assert.Equal(attach, await box.DecisionAsync(new GitInvocation.NetworkTarget.Push("origin"), repo));

        await box.Operations(false, repo).FetchAsync("origin", ct: Token);
        Assert.True(await box.HasRefAsync("refs/remotes/origin/main", repo));
        Assert.True(box.TransportGot(GitInvocationTests.FakeToken, Host), "Fetch origin lost the token");

        // No user helper here: a remote fetched without the token would fail the auto-fetch.
        box.ClearTransport();
        await BackgroundFetchAsync(box, repo);
        Assert.True(await box.HasRefAsync("refs/remotes/upstream/main", repo));
        var carried = Carried(GitInvocationTests.FakeToken, Host, box);
        Assert.True(carried, "auto-fetch lost the token in a repo with a remote group named all");
    }

    // Fetch All leaves out a remote with skipFetchAll, as fetch --all does.
    [Fact]
    public async Task SkipFetchAll()
    {
        using var box = await BoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        await box.Sandbox.GitAsync(["remote", "add", "skipped", TokenSandbox.Url(source)], repo);
        await box.Sandbox.GitAsync(["remote", "add", "older", TokenSandbox.Url(source)], repo);
        await box.Sandbox.GitAsync(["config", "remote.skipped.skipFetchAll", "true"], repo);
        await box.Sandbox.GitAsync(["config", "remote.older.skipDefaultUpdate", "yes"], repo);
        Assert.Equal(
            ["origin"], await GitOperations.FetchAllRemotesAsync(box.Sandbox.Runner, repo, box.Sandbox.Base, Token));
        await box.Operations(false, repo).FetchAllAsync(ct: Token);
        Assert.True(await box.HasRefAsync("refs/remotes/origin/main", repo));
        Assert.False(await box.HasRefAsync("refs/remotes/skipped/main", repo));
        Assert.False(await box.HasRefAsync("refs/remotes/older/main", repo));
    }

    // After a merge: a branch the host deleted loses its remote-tracking ref alone (with the token); one still there is
    // kept; an option-like remote is refused.
    [Fact]
    public async Task PruneMergedBranch()
    {
        using var box = await BoxAsync();
        var (repo, source) = await MakeRepoAsync(box);
        foreach (var branch in new[] { "feature", "kept", "stale" })
        {
            await box.Sandbox.GitAsync(["branch", branch], source);
        }

        var ops = box.Operations(false, repo);
        await ops.FetchAsync("origin", ct: Token);
        await box.Sandbox.GitAsync(["branch", "-D", "feature", "stale"], source);

        Assert.True(await ops.PruneRemoteBranchIfDeletedAsync("origin", "feature", Token));
        Assert.False(await box.HasRefAsync("refs/remotes/origin/feature", repo));
        // Only that branch: another one gone from the remote stays until a prune.
        Assert.True(await box.HasRefAsync("refs/remotes/origin/stale", repo));
        Assert.True(box.TransportGot(GitInvocationTests.FakeToken, Host), "ls-remote got no token");

        Assert.False(await ops.PruneRemoteBranchIfDeletedAsync("origin", "kept", Token));
        Assert.True(await box.HasRefAsync("refs/remotes/origin/kept", repo));
        // Already gone locally: nothing to delete.
        Assert.False(await ops.PruneRemoteBranchIfDeletedAsync("origin", "feature", Token));
        await Assert.ThrowsAsync<GitOperationError>(() => ops.PruneRemoteBranchIfDeletedAsync("-x", "kept", Token));
    }

    // Remote tags: a pushed tag is listed whole (light/x too) at its commit (an annotated one peeled), with the token;
    // a deleted one is gone.
    [Fact]
    public async Task RemoteTags()
    {
        using var box = await BoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        await box.Sandbox.GitAsync(["tag", "-a", "v1", "-m", "v1"], repo);
        await box.Sandbox.GitAsync(["tag", "light/x"], repo);
        var head = await box.Sandbox.GitAsync(["rev-parse", "HEAD"], repo);
        var ops = box.Operations(false, repo);
        Assert.Empty((await ops.RemoteTagsAsync("origin", ct: Token))!);
        Assert.True(box.TransportGot(GitInvocationTests.FakeToken, Host), "ls-remote got no token");

        await ops.PushTagAsync("v1", "origin", Token);
        await ops.PushTagAsync("light/x", "origin", Token);
        var listed = await ops.RemoteTagsAsync("origin", ct: Token);
        Assert.Equal(["light/x " + head, "v1 " + head], Entries(listed));

        await ops.DeleteRemoteTagAsync("v1", "origin", Token);
        Assert.Equal(["light/x " + head], Entries(await ops.RemoteTagsAsync("origin", ct: Token)));
        Assert.Equal("light/x", await box.Sandbox.GitAsync(["tag", "--list"], source));
        var error = await Assert.ThrowsAsync<GitOperationError>(() => ops.RemoteTagsAsync("-x", ct: Token));
        Assert.Equal(new GitOperationError(GitOperationErrorKind.InvalidRemoteName, "-x"), error);
    }

    /// <summary>A listing as sorted <c>name oid</c> lines.</summary>
    private static string[] Entries(IReadOnlyDictionary<string, string>? listed) =>
        listed!.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key} {pair.Value}").ToArray();

    // Fetch tag: an unsafe name never reaches the remote; a remote-only tag lands at the remote's commit; a local tag
    // elsewhere is kept.
    [Fact]
    public async Task FetchTag()
    {
        using var box = await BoxAsync();
        var (repo, source) = await box.MakeRepoWithSourceAsync();
        var ops = box.Operations(false, repo);
        var invalid = await Assert.ThrowsAsync<GitOperationError>(() => ops.FetchTagAsync("origin", "a:b", Token));
        Assert.Equal(new GitOperationError(GitOperationErrorKind.InvalidTagName, "a:b"), invalid);
        Assert.False(box.TransportRan, "an unsafe tag name reached the remote");

        await box.Sandbox.GitAsync(["tag", "v1"], source);
        var remoteHead = await box.Sandbox.GitAsync(["rev-parse", "HEAD"], source);
        await ops.FetchTagAsync("origin", "v1", Token);
        Assert.Equal(remoteHead, await box.Sandbox.GitAsync(["rev-parse", "refs/tags/v1^{commit}"], repo));

        await box.Sandbox.GitAsync(["tag", "v2"], source);
        await box.Sandbox.GitAsync(["tag", "v2"], repo);
        var localHead = await box.Sandbox.GitAsync(["rev-parse", "HEAD"], repo);
        // Git's own refusal, not a name check (the remote and the tag are both valid).
        await Assert.ThrowsAsync<GitError>(() => ops.FetchTagAsync("origin", "v2", Token));
        Assert.Equal(localHead, await box.Sandbox.GitAsync(["rev-parse", "refs/tags/v2"], repo));
    }

    // Remote tags: a remote that pushes elsewhere than it fetches (pushurl) is unknown, auto-fetch lists it not.
    [Fact]
    public async Task RemoteTagsOfTriangularRemote()
    {
        using var box = await BoxAsync();
        var (repo, source) = await MakeRepoAsync(box);
        await box.Sandbox.GitAsync(["tag", "v1"], source);
        var fork = Path.Combine(box.Sandbox.Root, "fork.git");
        await box.Sandbox.GitAsync(["init", "-q", "--bare", fork], box.Sandbox.Root);
        await box.Sandbox.GitAsync(["config", "remote.origin.pushurl", fork], repo);
        Assert.Null(await box.Operations(false, repo).RemoteTagsAsync("origin", ct: Token));
        var error = await Assert.ThrowsAsync<RemoteFetchFailure>(() => BackgroundFetchAsync(box, repo));
        // origin fetched, but its listing was skipped.
        Assert.Equal(["broken"], error.Failures.Select(failure => failure.Remote));
        Assert.Empty(error.Tags);
        Assert.True(await box.HasRefAsync("refs/remotes/origin/main", repo), "origin was not fetched");
    }

    // A local folder remote and no account: the gate gives no token and git runs with the write environment, so no
    // fake transport is needed and these cases run with Git for Windows too.

    /// <summary>A repo whose <c>origin</c> is the local folder <c>source</c>, and its operations without credentials.</summary>
    private static async Task<(string Repo, string Source, GitOperations Ops)> MakeLocalRepoAsync(Sandbox sandbox)
    {
        var source = await sandbox.MakeRepoAsync("source");
        var repo = await sandbox.MakeRepoAsync("repo");
        await sandbox.GitAsync(["remote", "add", "origin", Fixtures.ShellPath(source)], repo);
        return (repo, source, new GitOperations(sandbox.Runner, repo, profile: null, sandbox.Base));
    }

    private static async Task<bool> HasRefAsync(Sandbox sandbox, string reference, string repo) =>
        (await sandbox.Runner.RunAsync(
            ["rev-parse", "--verify", "-q", reference], repo, sandbox.Base, allowedExitCodes: [0, 1], ct: Token))
        .ExitCode == 0;

    // Fetch All and Fetch origin keep the tracking ref of a branch deleted on the remote unless asked to prune.
    [Fact]
    public async Task LocalRemotePrunesOnlyWhenAsked()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var (repo, source, ops) = await MakeLocalRepoAsync(sandbox);
        await sandbox.GitAsync(["branch", "gone"], source);
        await sandbox.GitAsync(["branch", "later"], source);
        await ops.FetchAllAsync(prune: false, ct: Token);
        Assert.True(await HasRefAsync(sandbox, "refs/remotes/origin/gone", repo), "the branch was not fetched");
        Assert.True(await HasRefAsync(sandbox, "refs/remotes/origin/later", repo), "the branch was not fetched");

        await sandbox.GitAsync(["branch", "-D", "gone"], source);
        await ops.FetchAllAsync(prune: false, ct: Token);
        Assert.True(await HasRefAsync(sandbox, "refs/remotes/origin/gone", repo), "Fetch All pruned unasked");
        await ops.FetchAsync("origin", prune: false, ct: Token);
        Assert.True(await HasRefAsync(sandbox, "refs/remotes/origin/gone", repo), "Fetch origin pruned unasked");
        await ops.FetchAllAsync(prune: true, ct: Token);
        Assert.False(await HasRefAsync(sandbox, "refs/remotes/origin/gone", repo), "Fetch All did not prune");

        await sandbox.GitAsync(["branch", "-D", "later"], source);
        await ops.FetchAsync("origin", prune: true, ct: Token);
        Assert.False(await HasRefAsync(sandbox, "refs/remotes/origin/later", repo), "Fetch origin did not prune");
        Assert.True(await HasRefAsync(sandbox, "refs/remotes/origin/main", repo));
    }

    // Fetch tag brings a remote-only tag alone; the remote's tags are listed, an annotated one peeled to its commit.
    [Fact]
    public async Task LocalRemoteFetchesTagAndListsTags()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var (repo, source, ops) = await MakeLocalRepoAsync(sandbox);
        await sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "remote only"], source);
        await sandbox.GitAsync(["tag", "v1"], source);
        await sandbox.GitAsync(["tag", "-a", "v2", "-m", "v2"], source);
        var remoteHead = await sandbox.GitAsync(["rev-parse", "HEAD"], source);
        Assert.False(await HasRefAsync(sandbox, "refs/tags/v1", repo));

        await ops.FetchTagAsync("origin", "v1", Token);
        Assert.Equal(remoteHead, await sandbox.GitAsync(["rev-parse", "refs/tags/v1^{commit}"], repo));
        Assert.False(await HasRefAsync(sandbox, "refs/tags/v2", repo), "Fetch tag brought another tag");

        var listed = await ops.RemoteTagsAsync("origin", ct: Token);
        Assert.Equal(["v1 " + remoteHead, "v2 " + remoteHead], Entries(listed));
    }
}
