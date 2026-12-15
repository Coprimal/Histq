// Rows for the issue page model (IssuePage): the requests one GitHub issue open makes, a comment shown at once and
// loaded again after its write, the header's reload shown from the click, a failed comment put back, a newer load or
// close dropping an older answer, a failure after the user moved on going to the action notice, and a reaction's
// rollback on the same load only. Ported from
// IssueDetailView.swift at 76522de (IssueDetailModel.fetch 516-581, perform 301-418). No Mac test spec: the Mac model
// is App code and no Mac test at 76522de counts an issue's requests (PROpenRequestTests covers pull requests only);
// these rows are Windows-only and record the request set the ported fetch makes. Served by StubHandler with a fake
// token and an injected clock; a Gate holds one request in the route until the row lets it go.
namespace Histq.Core.Tests;

public sealed class IssuePageTests(ITestOutputHelper output)
{
    private static readonly HostedRepository Repo = new("github.com", "octo", "hello");
    private const string Repository = "/repos/octo/hello";
    private const string User = """{"id": 1, "login": "octo"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // GitHub's layout reads the issue, its comments (with their viewer states), the token's user (general Edit on the
    // description), the timeline events, the description's reactions and the issue's extras (with its projects' titles
    // and count), each once; no member roles request (GitHub's come from `author_association`), no sidebar lists (no
    // host sidebar on GitHub).
    [Fact]
    public async Task OneGitHubIssueOpenReadsTheFetchsRequestSet()
    {
        using var stub = new StubHandler(request => Route(request, failsComment: false));
        var host = new Host(new PrPageApi(GitHubClientTests.Client(stub), Repo, "origin"));
        var page = new IssuePage(now: () => DateTimeOffset.UnixEpoch);

        var load = page.Load(7, host);
        Assert.Equal(LoadableState.Loading, page.State.State);
        await load.WaitAsync(StubHandler.Patience, Ct);

        var detail = page.State.Value;
        Assert.NotNull(detail);
        Assert.Equal(7, detail.Issue.Number);
        Assert.Equal(1, detail.CommentCount);
        Assert.Equal("Bug", detail.Extras?.Type);
        // GitHub says whether the viewer may edit the issue in its extras.
        Assert.True(detail.Issue.ViewerCanEditDescription);
        Assert.Equal("octo", detail.Viewer?.Login);
        Assert.Contains("Hi there", detail.Timeline.Html, StringComparison.Ordinal);
        Assert.Empty(stub.Unmatched);
        var routes = stub.Requests.Select(Route).GroupBy(route => route, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"issue-open-route github {group.Key} count={group.Count()}").ToList();
        foreach (var line in routes)
            output.WriteLine(line);
        Assert.Equal(
        [
            "issue-open-route github GET /repos/octo/hello/issues/7 count=1",
            "issue-open-route github GET /repos/octo/hello/issues/7/comments count=1",
            "issue-open-route github GET /repos/octo/hello/issues/7/timeline count=1",
            "issue-open-route github GET /user count=1",
            "issue-open-route github POST /graphql CommentViewerStates count=1",
            "issue-open-route github POST /graphql IssueExtras count=1",
            "issue-open-route github POST /graphql ItemProjectCount count=1",
            "issue-open-route github POST /graphql ItemProjects count=1",
            "issue-open-route github POST /graphql ItemReactions count=1",
        ], routes);
    }

    // A comment shows at once at the end of the page (on it before the write reaches the host), the box cleared; once
    // written the lists are read again and the issue loads again (quietly: the detail stays on screen). The write is
    // held until the at-once checks ran: the action runs off the caller's thread and the stub answers at once, so it
    // could otherwise finish before them.
    [Fact]
    public async Task ACommentShowsAtOnceThenTheIssueLoadsAgain()
    {
        IssuePage? shown = null;
        int? countAtWrite = null;
        using var checkedAtOnce = new ManualResetEventSlim();
        using var stub = new StubHandler(request =>
        {
            if (request.Method == "POST" && request.Path == Repository + "/issues/7/comments")
            {
                countAtWrite = shown?.State.Value?.CommentCount;
                Assert.True(checkedAtOnce.Wait(StubHandler.Patience), "the at-once checks never ran");
            }

            return Route(request, failsComment: false);
        });
        var host = new Host(new PrPageApi(GitHubClientTests.Client(stub), Repo, "origin"));
        var page = new IssuePage(now: () => DateTimeOffset.UnixEpoch);
        shown = page;
        await page.Load(7, host).WaitAsync(StubHandler.Patience, Ct);
        page.Draft = "Thanks";

        var write = page.Perform(new IssueAction.Comment("Thanks"), 7, host);
        Assert.Equal("", page.Draft);
        Assert.IsType<IssueAction.Comment>(page.Running);
        checkedAtOnce.Set();
        await write.WaitAsync(StubHandler.Patience, Ct);

        Assert.Equal(2, countAtWrite);
        Assert.Null(page.Running);
        Assert.Null(page.ActionError);
        Assert.Equal(1, host.Refreshes);
        Assert.Equal(1, stub.Requests.Count(request => request.Method == "POST" && request.Path == Repository + "/issues/7/comments"));
        Assert.Equal(2, stub.Requests.Count(request => request.Method == "GET" && request.Path == Repository + "/issues/7"));
        Assert.Equal(LoadableState.Loaded, page.State.State);
    }

    // The header's reload shows at once (its spinner from the click), the shown detail kept until the new one is in.
    [Fact]
    public async Task AReloadSpinsFromTheClickAndKeepsTheDetail()
    {
        // The reload's issue read is held until the at-once checks ran, so the reload cannot end before them.
        var reloading = 0;
        using var checkedAtOnce = new ManualResetEventSlim();
        using var stub = new StubHandler(request =>
        {
            if (Volatile.Read(ref reloading) == 1 && request.Method == "GET" && request.Path == Repository + "/issues/7")
                Assert.True(checkedAtOnce.Wait(StubHandler.Patience), "the at-once checks never ran");
            return Route(request, failsComment: false);
        });
        var host = new Host(new PrPageApi(GitHubClientTests.Client(stub), Repo, "origin"));
        var page = new IssuePage(now: () => DateTimeOffset.UnixEpoch);
        await page.Load(7, host).WaitAsync(StubHandler.Patience, Ct);
        var changes = 0;
        page.Changed += () => Interlocked.Increment(ref changes);

        Volatile.Write(ref reloading, 1);
        var reload = page.Reload(host);
        Assert.True(page.Reloading);
        Assert.True(Volatile.Read(ref changes) >= 1);
        Assert.Equal(LoadableState.Loaded, page.State.State);
        Assert.False(reload.IsCompleted);
        checkedAtOnce.Set();
        await reload.WaitAsync(StubHandler.Patience, Ct);

        Assert.False(page.Reloading);
        Assert.Equal(LoadableState.Loaded, page.State.State);
    }

    // A refused comment puts the page and the box's text back and says why above the cards.
    [Fact]
    public async Task AFailedCommentPutsThePageAndTheTextBack()
    {
        using var stub = new StubHandler(request => Route(request, failsComment: true));
        var host = new Host(new PrPageApi(GitHubClientTests.Client(stub), Repo, "origin"));
        var page = new IssuePage(now: () => DateTimeOffset.UnixEpoch);
        await page.Load(7, host).WaitAsync(StubHandler.Patience, Ct);
        var loaded = page.State.Value!;

        await page.Perform(new IssueAction.Comment("Thanks"), 7, host).WaitAsync(StubHandler.Patience, Ct);

        Assert.Equal("Thanks", page.Draft);
        Assert.StartsWith("The comment was not posted: ", page.ActionError, StringComparison.Ordinal);
        Assert.Equal(loaded.Comments, page.State.Value?.Comments);
        Assert.Equal(1, page.State.Value?.CommentCount);
        Assert.Equal(0, host.Refreshes);
    }

    // A load the user left (another issue opened, or the detail closed) never puts its answer in, however late it comes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewerLoadOrACloseDropsAnOlderLoadsAnswer(bool closes)
    {
        var gate = new Gate();
        using var stub = new StubHandler(request =>
        {
            if (request.Method == "GET" && request.Path == Repository + "/issues/7")
                gate.Hold();
            return Route(request, failsComment: false);
        });
        var host = new Host(new PrPageApi(GitHubClientTests.Client(stub), Repo, "origin"));
        var page = new IssuePage(now: () => DateTimeOffset.UnixEpoch);

        var older = page.Load(7, host);
        await gate.Arrived.WaitAsync(StubHandler.Patience, Ct);
        if (closes)
            page.Close();
        else
            await page.Load(8, host).WaitAsync(StubHandler.Patience, Ct);
        gate.Release();
        await older.WaitAsync(StubHandler.Patience, Ct);

        Assert.Equal(closes ? LoadableState.Idle : LoadableState.Loaded, page.State.State);
        if (!closes)
            Assert.Equal(8, page.State.Value?.Issue.Number);
        Assert.Null(page.ActionError);
    }

    // A write that fails once the user opened another issue says so in the PRs tab (the host's action notice, naming
    // the number), not above the other issue's cards.
    [Fact]
    public async Task AFailureAfterTheUserMovedOnGoesToTheActionNotice()
    {
        var gate = new Gate();
        using var stub = new StubHandler(request =>
        {
            if (request.Method == "POST" && request.Path == Repository + "/issues/7/comments")
                gate.Hold();
            return Route(request, failsComment: true);
        });
        var host = new Host(new PrPageApi(GitHubClientTests.Client(stub), Repo, "origin"));
        var page = new IssuePage(now: () => DateTimeOffset.UnixEpoch);
        await page.Load(7, host).WaitAsync(StubHandler.Patience, Ct);

        var write = page.Perform(new IssueAction.Comment("Thanks"), 7, host);
        await gate.Arrived.WaitAsync(StubHandler.Patience, Ct);
        await page.Load(8, host).WaitAsync(StubHandler.Patience, Ct);
        gate.Release();
        await write.WaitAsync(StubHandler.Patience, Ct);

        Assert.Equal(8, page.State.Value?.Issue.Number);
        Assert.Null(page.ActionError);
        var notice = Assert.Single(host.Notices);
        Assert.StartsWith("The comment on #7 was not posted: ", notice, StringComparison.Ordinal);
    }

    // A refused reaction puts the bar back only on the load it changed: a load that came in meanwhile keeps the
    // reactions the host gave it.
    [Fact]
    public async Task AReactionRollsBackOnTheSameLoadOnly()
    {
        var gate = new Gate();
        var writing = 0;
        using var stub = new StubHandler(request =>
        {
            if (request.Method == "POST" && request.Path == "/graphql" && PROpenServer.Operation(request) == "AddReaction")
            {
                Interlocked.Exchange(ref writing, 1);
                gate.Hold();
                return StubReply.Json("""{"message": "Validation Failed"}""", 422);
            }

            // Once the write is on its way, the host has two hearts and no thumbs up.
            return Route(request, failsComment: false, reactionGroups: Volatile.Read(ref writing) == 1
                ? """[{"content": "HEART", "viewerHasReacted": false, "reactors": {"totalCount": 2}}]"""
                : "[]");
        });
        var host = new Host(new PrPageApi(GitHubClientTests.Client(stub), Repo, "origin"));
        var page = new IssuePage(now: () => DateTimeOffset.UnixEpoch);
        await page.Load(7, host).WaitAsync(StubHandler.Patience, Ct);
        Assert.Empty(page.State.Value!.Issue.Reactions);

        var write = page.Perform(new IssueAction.ItemReaction("+1", true), 7, host);
        Assert.Equal(["+1"], page.State.Value!.Issue.Reactions.Select(reaction => reaction.Kind));
        await gate.Arrived.WaitAsync(StubHandler.Patience, Ct);
        await page.Reload(host).WaitAsync(StubHandler.Patience, Ct);
        gate.Release();
        await write.WaitAsync(StubHandler.Patience, Ct);

        Assert.Equal([("heart", 2)], page.State.Value!.Issue.Reactions.Select(reaction => (reaction.Kind, reaction.Count)));
        Assert.StartsWith("The reaction was not added: ", page.ActionError, StringComparison.Ordinal);
    }

    /// <summary>A request as a route line: its method and path, and a GraphQL request's operation.</summary>
    private static string Route(StubRequest request) =>
        request.Path == "/graphql"
            ? $"{request.Method} {request.Path} {PROpenServer.Operation(request)}"
            : $"{request.Method} {request.Path}";

    /// <summary>An issue numbered by its path with one comment, its timeline, the token's user and the GraphQL parts
    /// (the item's reactions are <paramref name="reactionGroups"/>); a comment written is answered 201, or refused (422)
    /// with <paramref name="failsComment"/>.</summary>
    private static StubReply? Route(StubRequest request, bool failsComment, string reactionGroups = "[]")
    {
        const string date = "2026-01-02T03:04:05Z";
        if (request.Method == "POST" && request.Path == "/graphql")
        {
            return PROpenServer.Operation(request) switch
            {
                "IssueExtras" => StubReply.Json("""
                    {"data": {"repository": {"pinnedIssueFields": {"nodes": []},
                     "issue": {"viewerCanUpdate": true, "issueType": {"name": "Bug", "pinnedFields": []},
                      "pinnedIssueComment": null, "parent": null, "subIssuesSummary": {"total": 0, "completed": 0},
                      "issueDependenciesSummary": {"blockedBy": 0, "blocking": 0}, "issueFieldValues": {"nodes": []}}}}}
                    """),
                "CommentViewerStates" => StubReply.Json("""{"data": {"nodes": []}}"""),
                "ItemProjectCount" => StubReply.Json(
                    """{"data": {"repository": {"issueOrPullRequest": {"projectItems": {"totalCount": 0}}}}}"""),
                "ItemProjects" => StubReply.Json(
                    """{"data": {"repository": {"issueOrPullRequest": {"projectItems": {"totalCount": 0, "nodes": []}}}}}"""),
                "ItemReactions" => StubReply.Json($$"""
                    {"data": {"repository": {"issueOrPullRequest": {"__typename": "Issue", "id": "I_7",
                     "reactionGroups": {{reactionGroups}} } } } }
                    """),
                _ => null,
            };
        }

        if (request.Method == "GET" && request.Path == "/user")
            return StubReply.Json(User);
        var segments = request.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments is not ["repos", "octo", "hello", "issues", var number, .. var rest])
            return null;
        return (request.Method, rest) switch
        {
            ("GET", []) => StubReply.Json($$"""
                {"id": {{number}}, "number": {{number}}, "title": "Crash on start", "state": "open", "user": {{User}},
                 "body": "Hi there", "html_url": "https://github.com/octo/hello/issues/{{number}}", "comments": 1,
                 "created_at": "{{date}}", "labels": [], "assignees": []}
                """),
            ("GET", ["comments"]) => StubReply.Json($$"""
                [{"id": 101, "node_id": "IC_1", "user": {{User}}, "body": "c", "created_at": "{{date}}",
                  "author_association": "OWNER"}]
                """),
            ("GET", ["timeline"]) => StubReply.Json("[]"),
            ("POST", ["comments"]) => failsComment
                ? StubReply.Json("""{"message": "Validation Failed"}""", 422)
                : StubReply.Json($$"""{"id": 102, "user": {{User}}, "body": "Thanks", "created_at": "{{date}}"}""", 201),
            _ => null,
        };
    }

    /// <summary>Holds the request whose route calls <see cref="Hold"/> (on the stub's thread, bounded by
    /// <see cref="StubHandler.Patience"/>) until <see cref="Release"/>.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes once the held request came in.</summary>
        public Task Arrived => _arrived.Task;

        public void Hold()
        {
            _arrived.TrySetResult();
            _open.Task.Wait(StubHandler.Patience);
        }

        public void Release() => _open.TrySetResult();
    }

    private sealed class Host(PrPageApi api) : IPrPageHost
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _notices = new();
        private int _refreshes;

        public int Refreshes => Volatile.Read(ref _refreshes);

        /// <summary>The action notices shown, in order.</summary>
        public IReadOnlyList<string> Notices => [.. _notices];

        public PrPageApi? Api => api;

        public string? RowHeadSha(int number) => null;

        public HostedPullRequest? OpenPull(int number) => null;

        public void RefreshLists() => Interlocked.Increment(ref _refreshes);

        public void ShowActionNotice(string notice) => _notices.Enqueue(notice);
    }
}
