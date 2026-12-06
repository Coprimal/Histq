// The requests one pull request open makes, per host, at client level: the clients served by canned answers
// (PROpenServer), no network. Hard gate 3 of the Windows port: the C# lines equal the Mac's.
//
// Ported from PROpenRequestTests.swift at 76522de (header 1-40, requestsPerHost, twoOpensInARow, PROpenRun, the
// canned answers from 639). Where the Mac test mirrors the app's page in its own call list (PROpenMirror, PROpenLayout),
// this drives the real PullRequestPage through its own IPrPageHost: the page's call set is what is counted, so a C#
// read the Mac page does not make (or the other way round) changes the lines. As the app opens a pull request from its
// list, the client is warm (the open list and the token's user were read first, on the client directly, as the PR
// sidebar's lists do), the list row gives the head commit (RowHeadSha, so the checks start with the others), and the
// pull request is open with its mergeability known (no re-poll). The conversation lists (general comments, the
// timeline) hold 6 entries at 2 a page, so each read of one takes 3 pages in GitHub's paging (`Link` with
// `rel="last"`, so pages 2-3 load together); every other list fits one page.
//
// Depth is logical, never timed: the server answers in waves (PROpenServer), each request's level is 1 + the highest
// level of the requests that finished before it started; `depth` is the highest level, `conversation-depth` the highest
// level among the requests finished when the page's fetch is in (PrLoadRun.Conversation; the Parts' later waves are not
// answered yet then). It prints `pr-open <host> total=<n> distinct=<n> depth=<n> conversation-depth=<n>
// not-modified=<n>`, then one `pr-open-route <host> <METHOD> <route> count=<n> levels=<l,...>` line per route
// (sorted), and asserts them equal to the Mac's lines recorded in task 7.1. It asserts that every request had a canned
// answer and every part loaded (the page swallows a part's failure, so a gap in the canned data could otherwise hide
// requests). Every GET's 200 carries a weak `ETag`; with a cache key, a second open's reads are 304s
// (`not-modified=<n>`).
//
// The re-read row (PRRereads, PRDetailView.swift 510-533 at 76522de) counts the requests one action reads after its
// write, the write itself not counted: GitHub reply / resolve / react 3 / 4 / 2 (the panel2-pr-perf numbers). It serves
// the same answers with every list in one page, as the app's stub does (with the open's 3-page comments, a general
// comment's react would read 3 pages + its viewer states), plus the three writes, which the Mac open has none of.
//
// Only GitHub here: the other hosts join PROpenHosts.All and Expected in their Core phases (11, 13, 15). The rows share
// HostingCache.Shared (process-wide) and run alone, which also keeps the waves' quiet period clear of other tests' load.
using System.Globalization;

namespace Histq.Core.Tests;

[Collection(HostingCacheTests.Collection)]
public sealed class PROpenRequestTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>How long one open may take: a hang guard, never a pace.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>The Mac's lines (task 7.1, `swift test --filter PROpenRequestTests` at 76522de), per host: an open
    /// without a cache key, then two opens in a row with one (the first, then <c>&lt;host&gt;/2</c>).</summary>
    private static readonly Dictionary<string, (string[] Open, string[] First, string[] Second)> Expected = new()
    {
        ["github"] = (
            [
                "pr-open github total=21 distinct=10 depth=3 conversation-depth=3 not-modified=0",
                .. GitHubRoutes("github"),
            ],
            [
                "pr-open github total=21 distinct=10 depth=3 conversation-depth=3 not-modified=1",
                .. GitHubRoutes("github"),
            ],
            [
                "pr-open github/2 total=21 distinct=10 depth=3 conversation-depth=3 not-modified=13",
                .. GitHubRoutes("github/2"),
            ]),
    };

    private static string[] GitHubRoutes(string name) =>
    [
        $"pr-open-route {name} GET /repos/:x/:x/commits/:x/check-runs count=1 levels=1",
        $"pr-open-route {name} GET /repos/:x/:x/issues/:x/comments count=3 levels=1,2",
        $"pr-open-route {name} GET /repos/:x/:x/issues/:x/timeline count=3 levels=1,2",
        $"pr-open-route {name} GET /repos/:x/:x/pulls/:x count=1 levels=1",
        $"pr-open-route {name} GET /repos/:x/:x/pulls/:x/comments count=1 levels=1",
        $"pr-open-route {name} GET /repos/:x/:x/pulls/:x/commits count=1 levels=1",
        $"pr-open-route {name} GET /repos/:x/:x/pulls/:x/files count=1 levels=1",
        $"pr-open-route {name} GET /repos/:x/:x/pulls/:x/reviews count=1 levels=1",
        $"pr-open-route {name} GET /user count=1 levels=1",
        $"pr-open-route {name} POST /graphql count=8 levels=1,2,3",
    ];

    [Fact]
    public async Task RequestsPerHost()
    {
        foreach (var host in PROpenHosts.All)
        {
            var (lines, problems, _) = await PROpenRun.Run(host, Ct);
            Print(lines);
            Assert.True(problems.Count == 0, $"{host.Name}: {string.Join("; ", problems)}");
            Assert.Equal(Expected[host.Name].Open, lines);
        }
    }

    [Fact]
    public async Task TwoOpensInARow()
    {
        foreach (var host in PROpenHosts.All)
        {
            // A key of its own: the cache is process-wide.
            var key = new HostingCacheKey(
                Guid.NewGuid(), new HostingAccount(HostingKind.GitHub, host.Repository.Host, "octo"));
            var (lines, problems, records) = await PROpenRun.Run(host, Ct, key, opens: 2);
            Print(lines);
            Assert.True(problems.Count == 0, $"{host.Name}: {string.Join("; ", problems)}");
            var (first, second) = (records[0], records[1]);
            var lists = first.Count(PROpenCachedLists.IsRead);
            Assert.True(second.Count == first.Count - lists, $"{host.Name}: kept lists not read again");
            Assert.DoesNotContain(second, PROpenCachedLists.IsRead);
            Assert.Equal(first.Count(record => record.Method != "GET"), second.Count(record => record.Method != "GET"));
            var gets = second.Where(record => record.Method == "GET").ToList();
            if (PROpenCachedLists.ETagHosts.Contains(host.Name))
                Assert.True(gets.All(record => record.Status == 304), $"{host.Name}: every read asked with its ETag");
            else
                Assert.True(gets.All(record => record.Status != 304), $"{host.Name}: sends no If-None-Match");
            var expected = Expected[host.Name];
            Assert.Equal([.. expected.First, .. expected.Second], lines);
        }
    }

    // After a reply, a resolve and a reaction on a general comment, the page reads again only what the action changed
    // (PRRereads): the threads (their comments, states and viewer states), with the pull request for a resolve, the
    // comments and their viewer states for a reaction.
    [Fact]
    public async Task EachActionRereadsOnlyItsParts()
    {
        var host = PROpenHosts.GitHub(pageSize: 100, writes: true);
        using var server = new PROpenServer(host.Routes);
        var api = new PrPageApi(host.Client(server.Client, null), host.Repository, "origin");
        var pageHost = new PROpenPageHost(api, host.Head);
        var page = PROpenRun.Page();
        var run = page.Load(host.Number, pageHost);
        await run.Completed.WaitAsync(Patience, Ct);
        var detail = page.State.Value;
        Assert.NotNull(detail);
        var thread = detail.Threads.Value!.All.Single();
        var comment = detail.Comments.First();
        var counts = new List<int>();
        PullRequestAction[] actions =
        [
            new PullRequestAction.Reply(thread.Id, "r"),
            new PullRequestAction.Resolve(thread.State!, true),
            new PullRequestAction.General(new PrGeneralAction.React(
                new PrReactionTarget(HostedCommentKind.General, comment.Id, comment.HostKey, comment.Reactions, "octo"),
                "+1", true)),
        ];
        foreach (var action in actions)
        {
            server.Reset();
            await page.Perform(action, host.Number, pageHost).WaitAsync(Patience, Ct);
            var records = server.Records;
            var writes = records.Where(PROpenServer.IsWrite).ToList();
            Assert.True(writes.Count == 1, $"{action.GetType().Name}: {writes.Count} writes");
            Assert.Null(page.ActionError);
            Assert.All(records, record => Assert.True(
                record.Status is (>= 200 and < 300) or 304, $"{record.Method} {record.Path} {record.Status}"));
            counts.Add(records.Count - records.ToList().IndexOf(writes[0]) - 1);
            Print([.. records.Select(record => $"{action.GetType().Name} {record.Method} {PROpenServer.Route(record.Url)} "
                + (PROpenServer.Operation(record) ?? ""))]);
        }

        Assert.Empty(server.Unmatched);
        Assert.Equal([3, 4, 2], counts);
    }

    private void Print(IEnumerable<string> lines)
    {
        foreach (var line in lines)
            output.WriteLine(line);
    }
}

/// <summary>What a second open does not read again: the repository-wide lists a client keeps for 5 minutes per account
/// that an open reads, and the hosts whose clients ask again with <c>If-None-Match</c>.</summary>
internal static class PROpenCachedLists
{
    private static readonly HashSet<string> Routes = new(StringComparer.Ordinal)
    {
        "/api/v4/projects/:x", "/api/v4/projects/:x/users", "/api/v4/projects/:x/labels",
        "/2.0/user/workspaces/:x/permissions/repositories",
    };

    public static readonly HashSet<string> ETagHosts = new(StringComparer.Ordinal) { "github", "gitlab" };

    public static bool IsRead(StubRequest record) =>
        record.Method == "GET" && Routes.Contains(PROpenServer.Route(record.Url));
}

/// <summary>The page's host side for one open: the client on the server's HttpClient, the repository and remote; the
/// list row's head; no All open list (only Azure DevOps reads it).</summary>
internal sealed class PROpenPageHost(PrPageApi api, string head) : IPrPageHost
{
    public PrPageApi? Api => api;

    public string? RowHeadSha(int number) => head;

    public HostedPullRequest? OpenPull(int number) => null;

    public void RefreshLists()
    {
    }

    public void ShowActionNotice(string notice)
    {
    }
}

/// <summary>One host: its client on the server's HttpClient, its repository, pull request and canned answers.</summary>
internal sealed record PROpenHost(
    string Name, HostedRepository Repository, int Number, string Head, Func<StubRequest, StubReply?> Routes,
    Func<HttpClient, HostingCacheKey?, IHostingProvider> Client);

internal static class PROpenRun
{
    /// <summary>A load's now, fixed (only the page's relative dates read it).</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>A page whose clock is fixed and whose re-poll never waits.</summary>
    public static PullRequestPage Page() => new(now: () => Now, sleep: (_, _) => Task.CompletedTask);

    /// <summary>
    /// The host's report lines, and what went wrong (a request with no canned answer or not answered 200/304, a part
    /// that did not load), for <paramref name="opens"/> opens in a row of one client and one page (with
    /// <paramref name="cacheKey"/>, the client keeps the account's entries in HostingCache): each open's records. After
    /// the first, each open's lines name the host <c>&lt;name&gt;/&lt;open&gt;</c>.
    /// </summary>
    public static async Task<(
        IReadOnlyList<string> Lines, IReadOnlyList<string> Problems, IReadOnlyList<IReadOnlyList<StubRequest>> Records)> Run(
        PROpenHost host, CancellationToken cancellationToken, HostingCacheKey? cacheKey = null, int opens = 1)
    {
        using var server = new PROpenServer(host.Routes);
        var client = host.Client(server.Client, cacheKey);
        var problems = new List<string>();
        // Warm, as after the PR sidebar's lists: the open list and the token's user.
        try
        {
            await client.PullRequestsAsync(host.Repository, HostedListState.Open, cancellationToken)
                .WaitAsync(Patience, cancellationToken);
            await client.CurrentUserAsync(cancellationToken).WaitAsync(Patience, cancellationToken);
        }
        catch (Exception error) when (error is HostingError or HttpRequestException)
        {
            problems.Add($"warm-up: {error.Message}");
        }

        var pageHost = new PROpenPageHost(new PrPageApi(client, host.Repository, "origin"), host.Head);
        var page = Page();
        var lines = new List<string>();
        var records = new List<IReadOnlyList<StubRequest>>();
        for (var open = 1; open <= opens; open++)
        {
            server.Reset();
            var run = page.Load(host.Number, pageHost);
            await run.Conversation.WaitAsync(Patience, cancellationToken);
            server.MarkConversation();
            await run.Completed.WaitAsync(Patience, cancellationToken);
            var name = open == 1 ? host.Name : $"{host.Name}/{open.ToString(CultureInfo.InvariantCulture)}";
            lines.AddRange(server.Report(name));
            var openRecords = server.Records;
            records.Add(openRecords);
            problems.AddRange(openRecords.Where(record => record.Status is not ((>= 200 and < 300) or 304))
                .Select(record => $"open {open}: {record.Method} {record.Path} answered {record.Status}"));
            problems.AddRange(Unloaded(page).Select(part => $"open {open}: {part}"));
        }

        problems.InsertRange(0, server.Unmatched);
        return (lines, problems, records);
    }

    /// <summary>The parts of the page's detail that did not load (the page turns a failed read into a missing
    /// part).</summary>
    private static IEnumerable<string> Unloaded(PullRequestPage page)
    {
        if (page.State.Value is not { } detail)
        {
            yield return $"the detail is {page.State.State}: {page.State.Message}";
            yield break;
        }

        if (page.ActionError is { } error)
            yield return $"action error: {error}";
        if (detail.Commits.State != LoadableState.Loaded)
            yield return $"commits {detail.Commits.State}: {detail.Commits.Message}";
        if (detail.Files.State != LoadableState.Loaded)
            yield return $"files {detail.Files.State}: {detail.Files.Message}";
        if (detail.Checks.State != LoadableState.Loaded)
            yield return $"checks {detail.Checks.State}: {detail.Checks.Message}";
        if (detail.Threads.State != LoadableState.Loaded)
            yield return $"threads {detail.Threads.State}: {detail.Threads.Message}";
        if (detail.Threads.Value?.StatesFailed == true)
            yield return "thread states failed";
        if (detail.Viewer is null)
            yield return "no viewer";
        if (detail.Events is null)
            yield return "no timeline events";
        if (detail.Extras is null)
            yield return "no pull request extras";
        if (detail.MemberRoles is null)
            yield return "no member roles";
    }
}

/// <summary>The canned answers, per host.</summary>
internal static class PROpenHosts
{
    public static IReadOnlyList<PROpenHost> All => [GitHub()];

    private const string Head = "1111111111111111111111111111111111111111";
    private const string Base = "2222222222222222222222222222222222222222";
    private const string Date = "2026-11-01T10:00:00Z";

    /// <summary>Entries in each conversation list (3 pages of 2).</summary>
    private const int ListLength = 6;

    private const string Patch = @"@@ -1 +1 @@\n-a\n+b";

    /// <summary><paramref name="items"/>' page <paramref name="page"/> (from 1) of <paramref name="pageSize"/>, and
    /// whether another follows.</summary>
    private static (string Body, bool More) Page(IReadOnlyList<string> items, int page, int pageSize)
    {
        var start = Math.Min(Math.Max(page - 1, 0) * pageSize, items.Count);
        var end = Math.Min(start + pageSize, items.Count);
        return ("[" + string.Join(", ", items.Skip(start).Take(end - start)) + "]", end < items.Count);
    }

    private static int Number(string? text) => int.TryParse(text, CultureInfo.InvariantCulture, out var value) ? value : 1;

    /// <summary>How many pages <paramref name="items"/> take.</summary>
    private static int Pages(IReadOnlyList<string> items, int pageSize) => Math.Max((items.Count + pageSize - 1) / pageSize, 1);

    /// <summary>GitHub's answers (lists of <paramref name="pageSize"/> a page, 2 as the Mac's); with
    /// <paramref name="writes"/>, also a review reply, a thread's resolve and a reaction.</summary>
    public static PROpenHost GitHub(int pageSize = 2, bool writes = false)
    {
        const string user = """{"id": 1, "login": "octo", "avatar_url": "https://avatars.example/u/1"}""";
        var pull = $$"""
            {"id": 7, "number": 7, "title": "Add feature", "state": "open", "draft": false, "merged": false,
             "mergeable": true, "html_url": "https://github.com/octo/hello/pull/7", "user": {{user}},
             "head": {"label": "octo:feature", "ref": "feature", "sha": "{{Head}}"},
             "base": {"label": "octo:main", "ref": "main", "sha": "{{Base}}", "repo": {"permissions": {"push": true} } },
             "body": "Hi", "body_html": "<p>Hi</p>", "created_at": "{{Date}}", "labels": []}
            """;
        var comments = Enumerable.Range(1, ListLength).Select(index => $$"""
            {"id": {{100 + index}}, "node_id": "IC_{{index}}", "user": {{user}}, "body": "c", "body_html": "<p>c</p>",
             "created_at": "{{Date}}", "html_url": "https://github.com/octo/hello/pull/7#c{{index}}",
             "author_association": "OWNER"}
            """).ToList();
        var timeline = Enumerable.Range(1, ListLength).Select(index =>
            $$"""{"event": "labeled", "id": {{200 + index}}, "actor": {{user}}, "created_at": "{{Date}}", "label": {"name": "bug", "color": "ffffff"} }""")
            .ToList();
        string[] reviewComments =
        [
            $$"""{"id": 401, "node_id": "PRRC_1", "pull_request_review_id": 300, "path": "a.txt", "line": 1, "original_line": 1, "side": "RIGHT", "diff_hunk": "{{Patch}}", "body": "r", "body_html": "<p>r</p>", "user": {{user}}, "created_at": "{{Date}}"}""",
            $$"""{"id": 402, "node_id": "PRRC_2", "pull_request_review_id": 300, "in_reply_to_id": 401, "path": "a.txt", "line": 1, "original_line": 1, "side": "RIGHT", "diff_hunk": "{{Patch}}", "body": "r", "body_html": "<p>r</p>", "user": {{user}}, "created_at": "{{Date}}"}""",
        ];
        var graphQL = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ReviewThreadStates"] = """{"data": {"repository": {"pullRequest": {"reviewThreads": {"nodes": [{"id": "T1", "isResolved": false, "isOutdated": false, "viewerCanResolve": true, "viewerCanUnresolve": false, "comments": {"nodes": [{"fullDatabaseId": "401"}]}}], "pageInfo": {"hasNextPage": false, "endCursor": null}}}}}}""",
            ["CommentViewerStates"] = """{"data": {"nodes": []}}""",
            ["ReadPendingReview"] = """{"data": {"repository": {"pullRequest": {"id": "PR_7", "reviews": {"nodes": []}}}}}""",
            ["PullRequestExtras"] = """{"data": {"repository": {"pullRequest": {"closingIssuesReferences": {"nodes": []}}}}}""",
            ["ItemProjects"] = """{"data": {"repository": {"issueOrPullRequest": {"projectItems": {"totalCount": 0, "nodes": []}}}}}""",
            ["ItemProjectCount"] = """{"data": {"repository": {"issueOrPullRequest": {"projectItems": {"totalCount": 0}}}}}""",
            ["ItemReactions"] = """{"data": {"repository": {"issueOrPullRequest": {"__typename": "PullRequest", "id": "PR_7", "reactionGroups": []}}}}""",
        };
        if (writes)
        {
            graphQL["ResolveReviewThread"] = """{"data": {"resolveReviewThread": {"thread": {"isResolved": true}}}}""";
            graphQL["AddReaction"] = """{"data": {"addReaction": {"reaction": {"content": "THUMBS_UP"}}}}""";
        }

        StubReply Paged(StubRequest request, IReadOnlyList<string> items)
        {
            var index = Number(request.Query("page"));
            var (body, more) = Page(items, index, pageSize);
            var links = new List<string>();
            if (more)
                links.Add($"<{request.Link(index + 1)}>; rel=\"next\"");
            links.Add($"<{request.Link(Pages(items, pageSize))}>; rel=\"last\"");
            return StubReply.Json(body, headers: new Dictionary<string, string> { ["Link"] = string.Join(", ", links) });
        }

        const string repo = "/repos/octo/hello";
        return new PROpenHost(
            "github", new HostedRepository("github.com", "octo", "hello"), 7, Head,
            request => (request.Method, request.Path) switch
            {
                ("POST", "/graphql") => PROpenServer.Operation(request) is { } operation
                    && graphQL.TryGetValue(operation, out var answer)
                    ? StubReply.Json(answer)
                    : null,
                ("GET", "/user") => StubReply.Json(user),
                ("GET", repo + "/pulls") => StubReply.Json($"[{pull}]"),
                ("GET", repo + "/pulls/7") => StubReply.Json(pull),
                ("GET", repo + "/issues/7/comments") => Paged(request, comments),
                ("GET", repo + "/issues/7/timeline") => Paged(request, timeline),
                ("GET", repo + "/pulls/7/reviews") => StubReply.Json(
                    $$"""[{"id": 300, "user": {{user}}, "state": "COMMENTED", "body": "", "submitted_at": "{{Date}}", "author_association": "OWNER"}]"""),
                ("GET", repo + "/pulls/7/comments") => Paged(request, reviewComments),
                ("GET", repo + "/pulls/7/commits") => StubReply.Json(
                    $$"""[{"sha": "{{Head}}", "html_url": "https://github.com/octo/hello/commit/1", "commit": {"message": "m", "author": {"name": "n", "email": "n@example.com", "date": "{{Date}}"} }, "author": {{user}} }]"""),
                ("GET", repo + "/pulls/7/files") => StubReply.Json(
                    $$"""[{"filename": "a.txt", "status": "modified", "additions": 1, "deletions": 1, "patch": "{{Patch}}"}]"""),
                ("GET", repo + "/commits/" + Head + "/check-runs") => StubReply.Json(
                    $$"""{"total_count": 1, "check_runs": [{"id": 9, "name": "ci", "status": "completed", "conclusion": "success", "started_at": "{{Date}}", "completed_at": "{{Date}}"}]}"""),
                ("POST", repo + "/pulls/7/comments/401/replies") when writes => StubReply.Json(
                    $$"""{"id": 403, "node_id": "PRRC_3", "pull_request_review_id": 301, "in_reply_to_id": 401, "path": "a.txt", "line": 1, "side": "RIGHT", "body": "r", "user": {{user}}, "created_at": "{{Date}}"}""",
                    201),
                _ => null,
            },
            (client, cacheKey) => new GitHubClient("github.com", "histq-fake-github-token-0123456789", client, cacheKey));
    }
}
