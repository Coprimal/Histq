// Rows for the per-tab hosting store (HostingStore): the account is picked by the remote's own host (origin first) and
// its token never goes to another host, the first load fills the four lists, the PR chips by branch, the open pull
// requests by number and the checks, a stale load reloads only while the tab shows, polling runs only while the PRs
// tab shows and ends with the watch, the token is read once per source, a refused token offers Reconnect and is read
// again, a rate limit pauses the refreshes, another repository clears the lists, Stop drops answers in flight, the
// token seam's null is Unauthorized, and a Bitbucket Data Center client reads its version once before the lists (a
// failed read still connects). Also the phase-4 carry-in of HostingProviders.ForAsync: a bent GitHub host is refused
// before the token is asked for.
// Ported from GitHubStore.swift at 76522de (the behaviours of the type HostingStore ports). No Mac test spec: the Mac store is App code (GitHubStore.swift at 76522de) and no Mac test exercises it (no Tests
// file at 76522de names GitHubStore or HostingStore): these rows are Windows-only. Served by StubHandler, fake tokens,
// an injected clock and an injected polling wait the test releases, so nothing sleeps and every wait is bounded.
//
// The clients the store makes always carry an account key, so their requests look up HostingCache.Shared: these rows
// run in the cache collection, which runs alone; every test uses fresh profiles (fresh cache keys).
using System.Globalization;

namespace Histq.Core.Tests;

[Collection(HostingCacheTests.Collection)]
public sealed class HostingStoreTests
{
    private const string TokenA = "histq-fake-github-com";
    private const string TokenB = "histq-fake-ghe-example";
    private const string Ghe = "ghe.example.com";
    private const string UrlA = "https://github.com/octo/hello.git";
    private const string UrlB = "git@ghe.example.com:team/app.git";

    private static readonly HostingAccount AccountA = new(HostingKind.GitHub, "github.com", "octo");
    private static readonly HostingAccount AccountB = new(HostingKind.GitHub, Ghe, "team-octo");
    private static readonly HostedRepository RepoA = new("github.com", "octo", "hello");
    private static readonly HostedRepository RepoB = new(Ghe, "team", "app");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Fakes

    /// <summary>The token seam: a token per account host (null: none stored), recording every ask.</summary>
    private sealed class Tokens(string? tokenA = TokenA, string? tokenB = TokenB)
    {
        private readonly List<(string Host, string? Rejected)> _asked = [];

        public IReadOnlyList<(string Host, string? Rejected)> Asked
        {
            get
            {
                lock (_asked)
                    return [.. _asked];
            }
        }

        public HostingAccessToken Seam => (account, _, rejected, _) =>
        {
            var host = account.Host.ToLowerInvariant();
            lock (_asked)
                _asked.Add((host, rejected));
            return Task.FromResult(host == Ghe ? tokenB : tokenA);
        };
    }

    /// <summary>The polling wait: each call waits until the test calls <see cref="Tick"/> (or the watch is
    /// cancelled).</summary>
    private sealed class Sleeper
    {
        private readonly Lock _lock = new();
        private readonly List<TaskCompletionSource> _pending = [];
        private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = [];
        private readonly List<TimeSpan> _delays = [];

        public IReadOnlyList<TimeSpan> Delays
        {
            get
            {
                lock (_lock)
                    return [.. _delays];
            }
        }

        public Task Sleep(TimeSpan delay, CancellationToken ct)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                _pending.Add(gate);
                _delays.Add(delay);
                foreach (var waiter in _waiters.Where(waiter => _delays.Count >= waiter.Count).ToList())
                {
                    _waiters.Remove(waiter);
                    waiter.Signal.TrySetResult();
                }
            }

            return gate.Task.WaitAsync(ct);
        }

        /// <summary>Completes once the wait was called at least <paramref name="count"/> times.</summary>
        public Task WaitForCallsAsync(int count)
        {
            TaskCompletionSource signal;
            lock (_lock)
            {
                if (_delays.Count >= count)
                    return Task.CompletedTask;
                signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, signal));
            }

            return signal.Task.WaitAsync(StubHandler.Patience);
        }

        /// <summary>Ends the waits called so far.</summary>
        public void Tick()
        {
            List<TaskCompletionSource> pending;
            lock (_lock)
            {
                pending = [.. _pending];
                _pending.Clear();
            }

            foreach (var gate in pending)
                gate.TrySetResult();
        }
    }

    private sealed class Clock
    {
        private long _ticks = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero).UtcTicks;

        public DateTimeOffset Now => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private static string PullJson(int number, string label, string headRef, string sha, bool draft = false) => $$"""
        {"id": {{number}}, "number": {{number}}, "title": "PR {{number}}", "state": "open", "draft": {{(draft ? "true" : "false")}},
         "html_url": "https://example.invalid/pull/{{number}}",
         "user": {"id": 7, "login": "mona", "avatar_url": "https://avatars.example/u/7"},
         "head": {"label": "{{label}}", "ref": "{{headRef}}", "sha": "{{sha}}"}, "base": {"ref": "main", "sha": "base"} }
        """;

    private static string HitJson(int number, bool pullRequest, bool? draft = null)
    {
        var pull = pullRequest ? $$""", "pull_request": {"url": "https://example.invalid/pulls/{{number}}"}""" : "";
        var draftFlag = draft is { } value ? ", \"draft\": " + (value ? "true" : "false") : "";
        return $$"""
            {"id": {{100 + number}}, "number": {{number}}, "title": "Item {{number}}", "state": "open",
             "html_url": "https://example.invalid/{{number}}", "user": {"id": 8, "login": "lisa"}{{pull}}{{draftFlag}} }
            """;
    }

    private static string Search(params string[] items) =>
        $$"""{"total_count": {{items.Length}}, "items": [{{string.Join(",", items)}}]}""";

    private static string Run(int id, string status, string? conclusion) =>
        $$"""{"id": {{id}}, "name": "ci {{id}}", "status": "{{status}}", "conclusion": {{(conclusion is null ? "null" : "\"" + conclusion + "\"")}}}""";

    private static string Runs(params (string Status, string? Conclusion)[] runs) =>
        $$"""{"total_count": {{runs.Length}}, "check_runs": [{{string.Join(",", runs.Select((run, index) => Run(index + 1, run.Status, run.Conclusion)))}}]}""";

    /// <summary>
    /// A GitHub host (github.com's API or an Enterprise one under <c>/api/v3</c>) whose repository's owner is
    /// <c>octo</c> on github.com and <c>team</c> on the Enterprise host. All open: #1 (head feature, a1), #2 a fork's
    /// feature (a2), #3 another pull request on feature (a3), #4 a draft on wip (a4). My PRs: #1. Review requested: #4
    /// (no draft flag) and #9 (not in All open). Issues: issue #5 and pull request #1 (left out). Checks: a1 passed, a3
    /// failed, a4 running, a2 none. <paramref name="pulls"/> answers <c>/pulls</c> instead when set.
    /// </summary>
    private static StubReply? Routes(StubRequest request, Func<StubReply>? pulls = null)
    {
        var path = request.Path.StartsWith("/api/v3/", StringComparison.Ordinal) ? request.Path["/api/v3".Length..] : request.Path;
        var owner = request.Url.Authority == Ghe ? "team" : "octo";
        if (path.EndsWith("/pulls", StringComparison.Ordinal))
        {
            return pulls?.Invoke() ?? StubReply.Json("[" + string.Join(",",
                PullJson(1, $"{owner}:feature", "feature", "a1"),
                PullJson(2, "fork:feature", "feature", "a2"),
                PullJson(3, $"{owner.ToUpperInvariant()}:feature", "feature", "a3"),
                PullJson(4, $"{owner}:wip", "wip", "a4", draft: true)) + "]");
        }

        if (path == "/search/issues")
        {
            var query = request.Query("q") ?? "";
            if (query.Contains("author:@me", StringComparison.Ordinal))
                return StubReply.Json(Search(HitJson(1, pullRequest: true, draft: false)));
            if (query.Contains("review-requested:@me", StringComparison.Ordinal))
                return StubReply.Json(Search(HitJson(4, pullRequest: true), HitJson(9, pullRequest: true)));
            if (query.Contains("assignee:@me", StringComparison.Ordinal))
                return StubReply.Json(Search(HitJson(5, pullRequest: false), HitJson(1, pullRequest: true)));
            return null;
        }

        if (path.EndsWith("/check-runs", StringComparison.Ordinal))
        {
            return path.Split('/')[^2] switch
            {
                "a1" => StubReply.Json(Runs(("completed", "success"), ("completed", "skipped"))),
                "a3" => StubReply.Json(Runs(("completed", "success"), ("completed", "timed_out"))),
                "a4" => StubReply.Json(Runs(("in_progress", null))),
                _ => StubReply.Json(Runs()),
            };
        }

        return null;
    }

    private static Profile ProfileWith(params HostingAccount[] accounts) =>
        accounts.Aggregate(
            new Profile("Work", "#3366FF", new ProfileIdentity("Octo", "octo@histq.invalid")),
            (profile, account) => profile.WithAccount(account));

    private static HostingStore.Source SourceOf(
        Profile? profile, IReadOnlyList<HostingRemote> remotes, bool visible = true, bool shown = true,
        bool listsShown = false, bool settingsOpen = false, bool profilesLoaded = true, bool remotesKnown = true) =>
        new(profilesLoaded, profile?.Id, profile?.Accounts ?? [], remotes, remotesKnown, settingsOpen, visible, listsShown,
            shown);

    private static HostingRemote[] Remotes(params (string Name, string Url)[] remotes) =>
        [.. remotes.Select(remote => new HostingRemote(remote.Name, remote.Url))];

    private static HostingStore Store(
        StubHandler stub, Tokens tokens, Sleeper sleeper, Clock? clock = null,
        Func<IReadOnlyCollection<HostingList>>? shownLists = null) =>
        new(tokens.Seam, stub.Client, shownLists, clock is null ? null : () => clock.Now, sleeper.Sleep);

    private static int PullsReads(StubHandler stub) =>
        stub.Requests.Count(request => request.Path.EndsWith("/pulls", StringComparison.Ordinal));

    private static int[] Numbers(HostingStore store, HostingList list) =>
        [.. store.Lists[list].Rows!.Select(row => row.Number)];

    // Picking the account

    // origin when it names a repository on an account's host, else the first remote (in git's order) that does; a
    // remote off every account's host (another host, a local path) is passed over, and none at all picks none.
    [Theory]
    [InlineData("upstream=https://github.com/octo/hello.git|origin=git@ghe.example.com:team/app.git", "origin", Ghe, "team-octo")]
    [InlineData("origin=C:\\repos\\hello|other=https://gitlab.com/x/y.git|upstream=https://github.com/octo/hello", "upstream", "github.com", "octo")]
    [InlineData("origin=https://evil.example/octo/hello.git|other=/srv/hello.git", null, null, null)]
    public void ARemotePicksOriginFirstThenTheFirstOnAnAccountsHost(string remotes, string? name, string? host, string? login)
    {
        var list = Remotes([.. remotes.Split('|').Select(item => item.Split('=', 2)).Select(pair => (pair[0], pair[1]))]);

        var found = HostingStore.Remote(list, ProfileWith(AccountA, AccountB));

        Assert.Equal(name, found?.Name);
        Assert.Equal(host, found?.Repository.Host);
        Assert.Equal(login, found?.Account.Login);
    }

    // Security: a token of host A never goes to host B. With only a github.com account and a remote on the Enterprise
    // host, nothing is sent and no token is read; with origin on a host without an account, the github.com remote is
    // read with the github.com token only; with accounts on both, origin's Enterprise host gets its own token only.
    // Every recorded request carries exactly the token of its own host, in the header, and the other token nowhere.
    [Theory]
    [InlineData("only-a")]
    [InlineData("origin-unowned")]
    [InlineData("both")]
    public async Task ATokenOfOneHostNeverGoesToAnother(string scenario)
    {
        using var stub = new StubHandler(request => Routes(request));
        var tokens = new Tokens();
        var sleeper = new Sleeper();
        var store = Store(stub, tokens, sleeper);
        var (profile, remotes) = scenario switch
        {
            "only-a" => (ProfileWith(AccountA), Remotes(("origin", UrlB))),
            "origin-unowned" => (ProfileWith(AccountA), Remotes(("origin", UrlB), ("upstream", UrlA))),
            _ => (ProfileWith(AccountA, AccountB), Remotes(("upstream", UrlA), ("origin", UrlB))),
        };

        await store.WatchAsync(SourceOf(profile, remotes), profile, Ct).WaitAsync(StubHandler.Patience, Ct);

        switch (scenario)
        {
            case "only-a":
                Assert.Equal(new HostingConnection.NoRemote("github.com"), store.Connection);
                Assert.Empty(stub.Requests);
                Assert.Empty(tokens.Asked);
                Assert.Null(store.Api);
                break;
            case "origin-unowned":
                Assert.Equal(new HostingConnection.Connected(RepoA), store.Connection);
                Assert.Equal("upstream", store.Api?.Remote);
                Assert.Equal(1, PullsReads(stub));
                Assert.Equal([("github.com", (string?)null)], tokens.Asked);
                Assert.All(stub.Requests, request => Assert.Equal("api.github.com", request.Url.Authority));
                break;
            default:
                Assert.Equal(new HostingConnection.Connected(RepoB), store.Connection);
                Assert.Equal("origin", store.Api?.Remote);
                Assert.Equal(1, PullsReads(stub));
                Assert.Equal([(Ghe, (string?)null)], tokens.Asked);
                Assert.All(stub.Requests, request => Assert.Equal(Ghe, request.Url.Authority));
                break;
        }

        foreach (var request in stub.Requests)
        {
            var (own, other) = request.Url.Authority == Ghe ? (TokenB, TokenA) : (TokenA, TokenB);
            Assert.Equal($"Bearer {own}", request.Header("Authorization"));
            Assert.DoesNotContain(own, request.Url.AbsoluteUri, StringComparison.Ordinal);
            Assert.DoesNotContain(other, request.Url.AbsoluteUri, StringComparison.Ordinal);
            Assert.All(request.Headers.Values, value => Assert.DoesNotContain(other, value, StringComparison.Ordinal));
            Assert.DoesNotContain(other, request.BodyText ?? "", StringComparison.Ordinal);
        }

        Assert.Empty(stub.Unmatched);
        Assert.Empty(sleeper.Delays);
    }

    // Loading

    // The first load (here in a background window: one load, no polling) fills the four lists, the chips by remote
    // branch (a fork's head left out, the lowest number on a shared head, the owner compared case-insensitively), the
    // open pull requests by number, and the checks of the rows' heads (a head without check runs has no state). A
    // search hit takes its head and draft flag from All open; the Issues list keeps issues only.
    [Fact]
    public async Task TheFirstLoadFillsTheListsTheChipsAndTheChecks()
    {
        using var stub = new StubHandler(request => Routes(request));
        var sleeper = new Sleeper();
        var store = Store(stub, new Tokens(), sleeper);
        var changes = 0;
        store.Changed += () => Interlocked.Increment(ref changes);
        var profile = ProfileWith(AccountA);

        await store.WatchAsync(SourceOf(profile, Remotes(("origin", UrlA)), visible: false, listsShown: true), profile, Ct)
            .WaitAsync(StubHandler.Patience, Ct);

        Assert.Equal([1, 2, 3, 4], Numbers(store, HostingList.AllOpen));
        Assert.Equal([1], Numbers(store, HostingList.Mine));
        Assert.Equal("a1", store.Lists[HostingList.Mine].Rows![0].HeadSHA);
        var review = store.Lists[HostingList.ReviewRequested].Rows!;
        Assert.Equal(new HostedRow(new HostedItem.PullRequest(4), "Item 4", "lisa", 8, null, true, "a4"), review[0]);
        Assert.Equal(new HostedRow(new HostedItem.PullRequest(9), "Item 9", "lisa", 8, null, false, null), review[1]);
        Assert.Equal([new HostedItem.Issue(5)], store.Lists[HostingList.Assigned].Rows!.Select(row => row.Item));
        Assert.All(HostingLists.All, list => Assert.True(store.IsRead(list)));
        Assert.Equal(new HostedItem.Issue(5), store.Item(5));
        Assert.Equal(new HostedItem.PullRequest(1), store.Item(1));
        Assert.Equal(2, store.BranchPullRequests.Count);
        Assert.Equal(new PullRequestChip(1, false, "origin/main", "#"), store.BranchPullRequests["origin/feature"]);
        Assert.Equal(new PullRequestChip(4, true, "origin/main", "#"), store.BranchPullRequests["origin/wip"]);
        Assert.Equal([1, 2, 3, 4], store.OpenPulls.Keys.Order());
        Assert.Equal("a2", store.OpenPulls[2].Head.Sha);
        Assert.Equal(3, store.Checks.Count);
        Assert.Equal(ChecksState.Success, store.Checks["a1"]);
        Assert.Equal(ChecksState.Failure, store.Checks["a3"]);
        Assert.Equal(ChecksState.Pending, store.Checks["a4"]);
        Assert.Equal(1, PullsReads(stub));
        Assert.Equal(4, stub.Requests.Count(request => request.Path.EndsWith("/check-runs", StringComparison.Ordinal)));
        Assert.Empty(stub.Unmatched);
        Assert.Empty(sleeper.Delays);
        Assert.True(Volatile.Read(ref changes) > 0);
    }

    // A list the sidebar hides is not read and keeps no state; shown again, the next refresh reads it, and hidden
    // again it is dropped. All open is always read (the chips need it).
    [Fact]
    public async Task AHiddenListIsNotRead()
    {
        using var stub = new StubHandler(request => Routes(request));
        IReadOnlyCollection<HostingList> shown = [HostingList.Assigned];
        var store = Store(stub, new Tokens(), new Sleeper(), shownLists: () => Volatile.Read(ref shown));
        var profile = ProfileWith(AccountA);

        await store.WatchAsync(SourceOf(profile, Remotes(("origin", UrlA))), profile, Ct).WaitAsync(StubHandler.Patience, Ct);

        Assert.Equal([HostingList.AllOpen, HostingList.Assigned], store.Lists.Keys.Order());
        Assert.DoesNotContain(stub.Requests, request => request.Query("q") is { } query
            && (query.Contains("author:@me", StringComparison.Ordinal) || query.Contains("review-requested:@me", StringComparison.Ordinal)));
        Volatile.Write(ref shown, HostingLists.All);
        await store.RefreshNow().WaitAsync(StubHandler.Patience, Ct);
        Assert.Equal([1], Numbers(store, HostingList.Mine));
        Volatile.Write(ref shown, [HostingList.ReviewRequested]);
        await store.RefreshNow().WaitAsync(StubHandler.Patience, Ct);
        Assert.Equal([HostingList.ReviewRequested, HostingList.AllOpen], store.Lists.Keys.Order());
    }

    // The checks state of a commit: none without check runs; any failed run fails; else any unfinished run is
    // pending (success, with neutral and skipped runs counting as passed, is the first load's a1).
    [Theory]
    [InlineData("", null)]
    [InlineData("completed:success,completed:neutral,in_progress:", ChecksState.Pending)]
    [InlineData("queued:,completed:skipped,completed:timed_out", ChecksState.Failure)]
    public void ChecksSumUpTheirRuns(string runs, ChecksState? expected)
    {
        var list = runs.Split(',', StringSplitOptions.RemoveEmptyEntries).Select((run, index) =>
        {
            var parts = run.Split(':');
            return new HostedCheckRun
            {
                Id = index,
                Name = $"run {index}",
                Status = parts[0],
                Conclusion = parts[1].Length == 0 ? null : parts[1],
            };
        }).ToList();

        Assert.Equal(expected, ChecksStates.From(list));
    }

    // Stale reload: a watch reloads lists older than StaleAfter, only while the window is visible and the tab is the
    // shown one; RefreshIfStale (the app becoming active) reloads only stale lists.
    [Fact]
    public async Task StaleListsReloadOnlyWhileTheTabShows()
    {
        using var stub = new StubHandler(request => Routes(request));
        var clock = new Clock();
        var store = Store(stub, new Tokens(), new Sleeper(), clock);
        var profile = ProfileWith(AccountA);
        var remotes = Remotes(("origin", UrlA));
        Task Watch(bool visible = true, bool shown = true) =>
            store.WatchAsync(SourceOf(profile, remotes, visible, shown), profile, Ct).WaitAsync(StubHandler.Patience, Ct);

        await Watch();
        Assert.Equal(1, PullsReads(stub));
        clock.Advance(TimeSpan.FromSeconds(10));
        await Watch();
        Assert.Equal(1, PullsReads(stub));
        clock.Advance(TimeSpan.FromSeconds(21));
        await Watch(visible: false);
        await Watch(shown: false);
        Assert.Equal(1, PullsReads(stub));
        await Watch();
        Assert.Equal(2, PullsReads(stub));
        clock.Advance(TimeSpan.FromSeconds(5));
        await store.RefreshIfStale().WaitAsync(StubHandler.Patience, Ct);
        Assert.Equal(2, PullsReads(stub));
        clock.Advance(TimeSpan.FromSeconds(30));
        await store.RefreshIfStale().WaitAsync(StubHandler.Patience, Ct);
        Assert.Equal(3, PullsReads(stub));
    }

    // Polling: while the PRs tab shows, the lists reload every RefreshInterval (the injected wait), until the watch is
    // cancelled, which ends it without an error; a watch while the PRs tab is not shown loads once and never waits.
    [Fact]
    public async Task PollingRunsOnlyWhileThePRsTabShows()
    {
        using var stub = new StubHandler(request => Routes(request));
        var sleeper = new Sleeper();
        var clock = new Clock();
        var store = Store(stub, new Tokens(), sleeper, clock);
        var profile = ProfileWith(AccountA);
        var remotes = Remotes(("origin", UrlA));
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var changes = 0;
        store.Changed += () => Interlocked.Increment(ref changes);

        var watch = store.WatchAsync(SourceOf(profile, remotes, listsShown: true), profile, watching.Token);
        await sleeper.WaitForCallsAsync(1);
        Assert.Equal(1, PullsReads(stub));
        var afterFirst = Volatile.Read(ref changes);
        sleeper.Tick();
        await sleeper.WaitForCallsAsync(2);
        Assert.Equal(2, PullsReads(stub));
        // The same answers again change nothing, so nothing is raised.
        Assert.Equal(afterFirst, Volatile.Read(ref changes));
        await watching.CancelAsync();
        await watch.WaitAsync(StubHandler.Patience, Ct);
        Assert.Equal(2, PullsReads(stub));
        Assert.Equal([HostingStore.RefreshInterval, HostingStore.RefreshInterval], sleeper.Delays);

        clock.Advance(TimeSpan.FromMinutes(5));
        await store.WatchAsync(SourceOf(profile, remotes, listsShown: false), profile, Ct).WaitAsync(StubHandler.Patience, Ct);
        Assert.Equal(3, PullsReads(stub));
        Assert.Equal(2, sleeper.Delays.Count);
        Assert.Empty(stub.Unmatched);
    }

    // The token is read once per source: watches that differ only in what decides the polling keep the client;
    // Settings opening or closing reads it again (a reconnect changes nothing else), keeping the lists.
    [Fact]
    public async Task TheTokenIsReadOncePerSource()
    {
        using var stub = new StubHandler(request => Routes(request));
        var tokens = new Tokens();
        var store = Store(stub, tokens, new Sleeper());
        var profile = ProfileWith(AccountA);
        var remotes = Remotes(("origin", UrlA));
        Task Watch(bool visible, bool shown, bool settingsOpen = false) =>
            store.WatchAsync(SourceOf(profile, remotes, visible, shown, settingsOpen: settingsOpen), profile, Ct)
                .WaitAsync(StubHandler.Patience, Ct);

        await Watch(visible: false, shown: false);
        await Watch(visible: true, shown: false);
        await Watch(visible: true, shown: true);
        Assert.Single(tokens.Asked);
        await Watch(visible: true, shown: true, settingsOpen: true);
        Assert.Equal(2, tokens.Asked.Count);
        Assert.Equal([1, 2, 3, 4], Numbers(store, HostingList.AllOpen));
        Assert.Equal(1, PullsReads(stub));
    }

    // A refused token: every list says so and offers Reconnect (in the account's product name); the next watch reads
    // the token again at once, even with fresh lists, and the lists load.
    [Fact]
    public async Task ARefusedTokenOffersReconnectAndIsReadAgain()
    {
        var refuse = 1;
        using var stub = new StubHandler(request => Volatile.Read(ref refuse) == 1
            ? StubReply.Json("""{"message": "Bad credentials"}""", 401)
            : Routes(request));
        var tokens = new Tokens();
        var store = Store(stub, tokens, new Sleeper());
        var profile = ProfileWith(AccountB);
        var source = SourceOf(profile, Remotes(("origin", UrlB)));

        await store.WatchAsync(source, profile, Ct).WaitAsync(StubHandler.Patience, Ct);

        var refused = new HostingListError("GitHub Enterprise Server refused the token (revoked or expired).", true);
        Assert.All(HostingLists.All, list => Assert.Equal(new HostingListState(null, refused), store.Lists[list]));
        Volatile.Write(ref refuse, 0);
        await store.WatchAsync(source, profile, Ct).WaitAsync(StubHandler.Patience, Ct);
        Assert.Equal(2, tokens.Asked.Count);
        Assert.Equal([1, 2, 3, 4], Numbers(store, HostingList.AllOpen));
        Assert.All(HostingLists.All, list => Assert.Null(store.Lists[list].Error));
    }

    // A rate limit shows on the list and pauses the refreshes until it resets: a refresh before then sends nothing.
    [Fact]
    public async Task ARateLimitPausesTheRefreshes()
    {
        var clock = new Clock();
        var reset = clock.Now.AddMinutes(2).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var limited = 1;
        using var stub = new StubHandler(request => Routes(request, Volatile.Read(ref limited) == 1
            ? () => StubReply.Json(
                """{"message": "API rate limit exceeded"}""", 403,
                new Dictionary<string, string> { ["X-RateLimit-Remaining"] = "0", ["X-RateLimit-Reset"] = reset })
            : null));
        var store = Store(stub, new Tokens(), new Sleeper(), clock);
        var profile = ProfileWith(AccountA);

        await store.WatchAsync(SourceOf(profile, Remotes(("origin", UrlA))), profile, Ct).WaitAsync(StubHandler.Patience, Ct);

        var error = store.Lists[HostingList.AllOpen].Error;
        Assert.NotNull(error);
        Assert.False(error.Reconnect);
        Assert.EndsWith(" Histq tries again then.", error.Message, StringComparison.Ordinal);
        Assert.StartsWith("GitHub's rate limit is used up until ", error.Message, StringComparison.Ordinal);
        Assert.Empty(store.BranchPullRequests);
        Volatile.Write(ref limited, 0);
        var before = stub.Requests.Count;
        clock.Advance(TimeSpan.FromSeconds(119));
        await store.RefreshNow().WaitAsync(StubHandler.Patience, Ct);
        Assert.Equal(before, stub.Requests.Count);
        clock.Advance(TimeSpan.FromSeconds(2));
        await store.RefreshNow().WaitAsync(StubHandler.Patience, Ct);
        Assert.Equal(2, PullsReads(stub));
        Assert.Null(store.Lists[HostingList.AllOpen].Error);
        Assert.Equal(2, store.BranchPullRequests.Count);
    }

    // Another repository: the lists of the old one never show while the new one's token is read (the store says
    // Resolving with no lists in between), then the new repository's lists load.
    [Fact]
    public async Task AnotherRepositoryClearsTheLists()
    {
        using var stub = new StubHandler(request => Routes(request));
        var store = Store(stub, new Tokens(), new Sleeper());
        var profile = ProfileWith(AccountA, AccountB);
        await store.WatchAsync(SourceOf(profile, Remotes(("origin", UrlA))), profile, Ct).WaitAsync(StubHandler.Patience, Ct);
        Assert.Equal(4, store.Lists.Count);
        var seen = new List<(HostingConnection Connection, int Lists)>();
        store.Changed += () =>
        {
            lock (seen)
                seen.Add((store.Connection, store.Lists.Count));
        };

        await store.WatchAsync(SourceOf(profile, Remotes(("origin", UrlB))), profile, Ct).WaitAsync(StubHandler.Patience, Ct);

        lock (seen)
            Assert.Equal((new HostingConnection.Resolving(), 0), seen[0]);
        Assert.Equal(new HostingConnection.Connected(RepoB), store.Connection);
        Assert.Equal([1, 2, 3, 4], Numbers(store, HostingList.AllOpen));
        Assert.Equal(new PullRequestChip(1, false, "origin/main", "#"), store.BranchPullRequests["origin/feature"]);
        Assert.Equal(Ghe, stub.Requests.Last(request => request.Path.EndsWith("/pulls", StringComparison.Ordinal)).Url.Authority);
    }

    // Stop (the tab closed): the answers still in flight are dropped, and the watch ends.
    [Fact]
    public async Task StopDropsTheAnswersInFlight()
    {
        using var stub = new StubHandler(request => Routes(request), hold: true);
        var store = Store(stub, new Tokens(), new Sleeper());
        var profile = ProfileWith(AccountA);

        var watch = store.WatchAsync(SourceOf(profile, Remotes(("origin", UrlA))), profile, Ct);
        await stub.WaitForHeldAsync(4);
        store.Stop();
        stub.Release();
        await watch.WaitAsync(StubHandler.Patience, Ct);

        Assert.Empty(store.Lists);
        Assert.Empty(store.BranchPullRequests);
        Assert.Equal(4, stub.Requests.Count);
    }

    // Why there are no lists: Resolving until the profiles and the remotes are read, the Connect card without a
    // profile or an account (NotConnected without an account) or without a stored token (NotConnected with the
    // account), and no request in any of them.
    [Fact]
    public async Task TheConnectionSaysWhyThereAreNoLists()
    {
        using var stub = new StubHandler(request => Routes(request));
        var profile = ProfileWith(AccountA);
        var remotes = Remotes(("origin", UrlA));
        async Task<HostingConnection> After(HostingStore.Source source, Profile? readAs, Tokens? tokens = null)
        {
            var store = Store(stub, tokens ?? new Tokens(), new Sleeper());
            await store.WatchAsync(source, readAs, Ct).WaitAsync(StubHandler.Patience, Ct);
            Assert.Null(store.Api);
            return store.Connection;
        }

        Assert.Equal(new HostingConnection.Resolving(), await After(SourceOf(profile, remotes, profilesLoaded: false), profile));
        Assert.Equal(new HostingConnection.Resolving(), await After(SourceOf(profile, [], remotesKnown: false), profile));
        Assert.Equal(new HostingConnection.NotConnected(null), await After(SourceOf(null, remotes), null));
        var empty = ProfileWith();
        Assert.Equal(new HostingConnection.NotConnected(null), await After(SourceOf(empty, remotes), empty));
        var noToken = new Tokens(tokenA: null);
        Assert.Equal(new HostingConnection.NotConnected(AccountA), await After(SourceOf(profile, remotes), profile, noToken));
        Assert.Single(noToken.Asked);
        Assert.Empty(stub.Requests);
    }

    // The token seam's answer as a client's token provider: a token (the rejected one passed through), a missing
    // token or a sign-in that cannot be renewed is Unauthorized, a failed renewal throws its own failure, and any other
    // failure comes out as it is.
    [Fact]
    public async Task TheTokenSeamsNullIsUnauthorized()
    {
        var thrown = new Dictionary<string, Exception?>
        {
            ["missing"] = null,
            ["reconnect"] = RefresherError.ReconnectNeeded(),
            ["failed"] = RefresherError.RefreshFailed(HostingError.Transport("offline")),
            ["store"] = RefresherError.StoreFailed(),
        };
        string? asked = null;
        HostingTokenProvider Provider(string scenario) => HostingStore.TokenProvider(
            (account, _, rejected, _) =>
            {
                asked = rejected;
                return scenario == "token" ? Task.FromResult<string?>(TokenA)
                    : thrown[scenario] is { } error ? Task.FromException<string?>(error)
                    : Task.FromResult<string?>(null);
            },
            AccountA, Guid.NewGuid());

        Assert.Equal(TokenA, await Provider("token")("histq-fake-old", Ct));
        Assert.Equal("histq-fake-old", asked);
        Assert.Equal(HostingError.Unauthorized(), await Assert.ThrowsAsync<HostingError>(() => Provider("missing")(null, Ct)));
        Assert.Equal(HostingError.Unauthorized(), await Assert.ThrowsAsync<HostingError>(() => Provider("reconnect")(null, Ct)));
        Assert.Same(thrown["failed"]!.InnerException, await Assert.ThrowsAsync<HostingError>(() => Provider("failed")(null, Ct)));
        Assert.Same(thrown["store"], await Assert.ThrowsAsync<RefresherError>(() => Provider("store")(null, Ct)));
    }

    // A Bitbucket Data Center client reads its version (application-properties) once, before the first list read, so
    // Draft is offered from the start (Mac makeClient); a version read that fails still connects and reads the lists,
    // without Draft.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADataCenterVersionIsReadOnceBeforeTheListsAndAFailureStillConnects(bool versionAnswers)
    {
        const string api = "/rest/api/latest";
        using var stub = new StubHandler(request => request.Path switch
        {
            api + "/application-properties" => versionAnswers
                ? StubReply.Json(
                    """{"version": "8.19.1", "displayName": "Bitbucket"}""",
                    headers: new Dictionary<string, string> { ["X-AUSERNAME"] = "octo" })
                : StubReply.Json("""{"errors": [{"message": "down"}]}""", 500),
            api + "/users" => StubReply.Json("""
                {"isLastPage": true, "values": [{"name": "octo", "slug": "octo", "id": 1, "displayName": "Octo"}]}
                """),
            api + "/projects/PROJ/repos/repo/pull-requests" or api + "/dashboard/pull-requests" =>
                StubReply.Json("""{"isLastPage": true, "values": []}"""),
            _ => null,
        });
        var account = new HostingAccount(HostingKind.BitbucketDataCenter, "bb.example.com", "octo");
        var profile = ProfileWith(account);
        var remotes = Remotes(("origin", "https://bb.example.com/scm/PROJ/repo.git"));
        var store = Store(stub, new Tokens(), new Sleeper());

        await store.WatchAsync(SourceOf(profile, remotes, visible: false), profile, Ct)
            .WaitAsync(StubHandler.Patience, Ct);

        var repository = new HostedRepository("bb.example.com", ["PROJ", "repo"]);
        Assert.Equal(new HostingConnection.Connected(repository), store.Connection);
        var paths = stub.Requests.Select(request => request.Path).ToList();
        Assert.Equal(1, paths.Count(path => path == api + "/application-properties"));
        Assert.Equal(api + "/application-properties", paths[0]);
        Assert.Contains(api + "/projects/PROJ/repos/repo/pull-requests", paths);
        Assert.Equal(versionAnswers, store.Offers(HostingCapabilities.Draft));
        Assert.Empty(stub.Unmatched);
    }

    // Carry-in (phase 4): a bent GitHub account host is refused before the token is asked for, as Bitbucket Cloud's
    // and Azure DevOps's are.
    [Theory]
    [InlineData("ho st")]
    [InlineData("github.com@evil.example")]
    [InlineData("*.example.com")]
    public async Task ABentGitHubHostIsRefusedBeforeTheTokenIsAskedFor(string host)
    {
        using var stub = new StubHandler(request => Routes(request));
        var asked = 0;

        var error = await Assert.ThrowsAsync<HostingError>(() => HostingProviders.ForAsync(
            new HostingAccount(HostingKind.GitHub, host, "octo"), Guid.NewGuid(),
            (_, _) =>
            {
                Interlocked.Increment(ref asked);
                return Task.FromResult(TokenA);
            },
            stub.Client, Ct));

        Assert.Equal(HostingError.InvalidHost(host), error);
        Assert.Equal(0, asked);
        Assert.Empty(stub.Requests);
    }
}
