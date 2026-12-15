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
// The re-read rows (PRRereads, PRDetailView.swift 510-533 at 76522de) count the requests one action reads after its
// write, the write itself not counted: GitHub reply / resolve / react 3 / 4 / 2 (the panel2-pr-perf numbers), GitLab
// reply / resolve 3 / 3. panel2-pr-perf 4.3 measured GitLab 4 / 5 before its 5.2 shared the merge request's read
// (GitLabClient.swift at 76522de: `pullRequest`, `reviewComments` and `reviewThreadStates` all join
// `memo.mergeRequestLoads`, and `reread` starts them side by side), so at 76522de a reply reads the merge request once
// beside the discussions and their note states, and a resolve's pull request joins that same read (the Mac lists no
// GitLab react). Bitbucket Cloud reply / resolve 1 / 3 and Data Center 1 / 4: PRDetailView's static `reread`
// (2273-2296) reads `.threads` as `reviewComments` beside `reviewThreadStates`, and `.pull` as `pullRequest` beside
// `mergeChecks` when the shown page has merge checks (the Bitbucket sidebar reads them). Since panel2-pr-perf 5.1 the
// two thread reads join one in-flight read (BitbucketCloudClient.swift `commentLoads`, BitbucketDCClient.swift
// `activityLoads`), which the write dropped (`forget(after:)`), so a reply reads the comments (Cloud) or activities
// (Data Center) once, where the plan's older Cloud reply 2 and Data Center 2 / 5 counted each thread read on its own.
// A resolve adds the pull request (Cloud: its permission is remembered from the open, `myPermission(in:)`; Data
// Center: the shared `pullRequestLoads` read, then its repository's strategies, `GET settings/pull-requests`, never
// remembered) and the merge checks (Cloud `mergeability/checks`, Data Center `GET {PR}/merge`); Data Center's resolve
// reads the root comment's version before its PUT, which is the write's, not counted. Neither host has a reaction.
// Azure DevOps has likes, but its row covers reply and resolve only, as the plan's figures do: 1 / 4. The plan's older
// 2 / 6 counted `reviewComments` and `reviewThreadStates` as two threads reads, and the resolve's `pullRequest` and
// `mergeChecks` (Azure's page shows its merge checks in the merge area) as two pull request reads. At 76522de
// (AzureDevOpsClient.swift `threadLoads`, `pullRequestLoads`, dropped by every non-GET in `perform`) the two thread
// reads join one `GET {PR}/threads`, and `pullRequest` and `mergeChecks` join one `GET {PR}`; what each adds on its own
// is the merge strategy policies (`GET policy/configurations`, for the allowed merge methods) and the policy
// evaluations (`GET policy/evaluations`). The viewer's profile id is remembered from the open, so no profile read
// follows a write.
// They serve the same answers with every list in one page, as
// the app's stub does (with the open's 3-page comments, a general comment's react would read 3 pages + its viewer
// states), plus the writes, which the Mac open has none of.
//
// GitHub, GitLab (PROpenRequestTests.swift 723-805: GitLab paging by `X-Next-Page` and `X-Total-Pages`, its GraphQL
// note states in one page), Bitbucket Cloud (806-874: paging by `next`), Bitbucket Data Center (878-948: paging by
// `isLastPage` and `nextPageStart`) and Azure DevOps (950-1003: its threads in one answer, no paging). As on the Mac,
// an open also asserts (PROpenSharedReads, PROpenDiffRead) that GitLab reads its merge request once (one in-flight
// read shared by the pull request, its threads' heads and the checks), Bitbucket Cloud its comments once, Data Center
// its activities and pull request once and Azure DevOps its threads and pull request once, and that GitLab and
// Bitbucket read their diff once, for the Files part only, so their conversation-depth is below the baseline's
// (GitLab 5, Bitbucket 4). Azure DevOps's files come from a local diff of the fetched branches (the page's
// `localFiles`, RepoSession's on the Mac): the Mac mirror makes no files call for a pull request whose head and base
// are known and injects no diff, so here the page keeps its default (idle) local diff, no request is made, and
// `Unloaded` accepts an idle Files part on Azure DevOps only. Neither Bitbucket client sends
// `If-None-Match`; a second open with the account's cache reads no Cloud permission again (the client remembers it).
// The member roles are only asserted where the page shows role badges (GitHub, GitLab), as the Mac reads them. The
// rows share HostingCache.Shared (process-wide) and run alone, which also keeps the waves' quiet period clear of other
// tests' load.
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
        ["gitlab"] = (
            [
                "pr-open gitlab total=19 distinct=17 depth=3 conversation-depth=3 not-modified=0",
                .. GitLabRoutes("gitlab", cached: false),
            ],
            [
                "pr-open gitlab total=19 distinct=17 depth=3 conversation-depth=3 not-modified=1",
                .. GitLabRoutes("gitlab", cached: false),
            ],
            [
                "pr-open gitlab/2 total=16 distinct=14 depth=3 conversation-depth=3 not-modified=15",
                .. GitLabRoutes("gitlab/2", cached: true),
            ]),
        ["bitbucket"] = (
            [
                "pr-open bitbucket total=18 distinct=11 depth=4 conversation-depth=3 not-modified=0",
                .. BitbucketRoutes("bitbucket", cached: false),
            ],
            [
                "pr-open bitbucket total=18 distinct=11 depth=4 conversation-depth=3 not-modified=0",
                .. BitbucketRoutes("bitbucket", cached: false),
            ],
            [
                "pr-open bitbucket/2 total=17 distinct=10 depth=4 conversation-depth=3 not-modified=0",
                .. BitbucketRoutes("bitbucket/2", cached: true),
            ]),
        ["bbdc"] = (
            [
                "pr-open bbdc total=12 distinct=10 depth=3 conversation-depth=3 not-modified=0",
                .. BitbucketDataCenterRoutes("bbdc"),
            ],
            [
                "pr-open bbdc total=12 distinct=10 depth=3 conversation-depth=3 not-modified=0",
                .. BitbucketDataCenterRoutes("bbdc"),
            ],
            [
                "pr-open bbdc/2 total=12 distinct=10 depth=3 conversation-depth=3 not-modified=0",
                .. BitbucketDataCenterRoutes("bbdc/2"),
            ]),
        ["azure"] = (
            [
                "pr-open azure total=9 distinct=8 depth=3 conversation-depth=2 not-modified=0",
                .. AzureDevOpsRoutes("azure"),
            ],
            [
                "pr-open azure total=9 distinct=8 depth=3 conversation-depth=2 not-modified=0",
                .. AzureDevOpsRoutes("azure"),
            ],
            [
                "pr-open azure/2 total=9 distinct=8 depth=3 conversation-depth=2 not-modified=0",
                .. AzureDevOpsRoutes("azure/2"),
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

    /// <summary>GitLab's route lines; a second open with the account's cache (<paramref name="cached"/>) reads no
    /// project, labels or users.</summary>
    private static string[] GitLabRoutes(string name, bool cached) =>
    [
        .. cached ? Array.Empty<string>() :
        [
            $"pr-open-route {name} GET /api/v4/projects/:x count=1 levels=1",
            $"pr-open-route {name} GET /api/v4/projects/:x/labels count=1 levels=1",
        ],
        $"pr-open-route {name} GET /api/v4/projects/:x/members/all count=1 levels=3",
        $"pr-open-route {name} GET /api/v4/projects/:x/merge_requests/:x count=1 levels=1",
        $"pr-open-route {name} GET /api/v4/projects/:x/merge_requests/:x/approvals count=1 levels=1",
        $"pr-open-route {name} GET /api/v4/projects/:x/merge_requests/:x/commits count=1 levels=1",
        $"pr-open-route {name} GET /api/v4/projects/:x/merge_requests/:x/diffs count=1 levels=1",
        $"pr-open-route {name} GET /api/v4/projects/:x/merge_requests/:x/discussions count=3 levels=1,2",
        $"pr-open-route {name} GET /api/v4/projects/:x/merge_requests/:x/draft_notes count=1 levels=1",
        $"pr-open-route {name} GET /api/v4/projects/:x/merge_requests/:x/resource_label_events count=1 levels=1",
        $"pr-open-route {name} GET /api/v4/projects/:x/merge_requests/:x/resource_milestone_events count=1 levels=1",
        $"pr-open-route {name} GET /api/v4/projects/:x/merge_requests/:x/resource_state_events count=1 levels=1",
        $"pr-open-route {name} GET /api/v4/projects/:x/merge_requests/:x/reviewers count=1 levels=1",
        $"pr-open-route {name} GET /api/v4/projects/:x/repository/commits/:x/statuses count=1 levels=2",
        .. cached ? Array.Empty<string>() : [$"pr-open-route {name} GET /api/v4/projects/:x/users count=1 levels=1"],
        $"pr-open-route {name} GET /api/v4/user count=1 levels=1",
        $"pr-open-route {name} POST /api/graphql count=1 levels=1",
    ];

    /// <summary>Bitbucket Cloud's route lines; a second open with the account's cache (<paramref name="cached"/>) reads
    /// no permission on the repository (the client remembers it).</summary>
    private static string[] BitbucketRoutes(string name, bool cached) =>
    [
        $"pr-open-route {name} GET /2.0/repositories/:x/:x/commit/:x/reports count=1 levels=4",
        $"pr-open-route {name} GET /2.0/repositories/:x/:x/commit/:x/statuses count=1 levels=1",
        $"pr-open-route {name} GET /2.0/repositories/:x/:x/pullrequests/:x count=2 levels=1",
        $"pr-open-route {name} GET /2.0/repositories/:x/:x/pullrequests/:x/activity count=3 levels=1,2,3",
        $"pr-open-route {name} GET /2.0/repositories/:x/:x/pullrequests/:x/comments count=3 levels=1,2,3",
        $"pr-open-route {name} GET /2.0/repositories/:x/:x/pullrequests/:x/commits count=2 levels=1",
        $"pr-open-route {name} GET /2.0/repositories/:x/:x/pullrequests/:x/diff count=1 levels=1",
        $"pr-open-route {name} GET /2.0/repositories/:x/:x/pullrequests/:x/mergeability/checks count=1 levels=1",
        $"pr-open-route {name} GET /2.0/repositories/:x/:x/pullrequests/:x/tasks count=2 levels=1",
        $"pr-open-route {name} GET /2.0/user count=1 levels=1",
        .. cached ? Array.Empty<string>() :
            [$"pr-open-route {name} GET /2.0/user/workspaces/:x/permissions/repositories count=1 levels=2"],
    ];

    /// <summary>Bitbucket Data Center's route lines, the same on every open (no cache, no <c>If-None-Match</c>).</summary>
    private static string[] BitbucketDataCenterRoutes(string name) =>
    [
        $"pr-open-route {name} GET /rest/api/latest/application-properties count=1 levels=1",
        $"pr-open-route {name} GET /rest/api/latest/projects/:x/repos/:x/pull-requests/:x count=1 levels=1",
        $"pr-open-route {name} GET /rest/api/latest/projects/:x/repos/:x/pull-requests/:x.diff count=1 levels=1",
        $"pr-open-route {name} GET /rest/api/latest/projects/:x/repos/:x/pull-requests/:x/activities count=3 levels=1,2,3",
        $"pr-open-route {name} GET /rest/api/latest/projects/:x/repos/:x/pull-requests/:x/blocker-comments count=1 levels=1",
        $"pr-open-route {name} GET /rest/api/latest/projects/:x/repos/:x/pull-requests/:x/commits count=1 levels=1",
        $"pr-open-route {name} GET /rest/api/latest/projects/:x/repos/:x/pull-requests/:x/merge count=1 levels=1",
        $"pr-open-route {name} GET /rest/api/latest/projects/:x/repos/:x/settings/pull-requests count=1 levels=2",
        $"pr-open-route {name} GET /rest/api/latest/users count=1 levels=2",
        $"pr-open-route {name} GET /rest/build-status/latest/commits/stats/:x count=1 levels=1",
    ];

    /// <summary>Azure DevOps's route lines, the same on every open (no cache, no <c>If-None-Match</c>; the files come
    /// from a local diff, no request).</summary>
    private static string[] AzureDevOpsRoutes(string name) =>
    [
        $"pr-open-route {name} GET /:x/:x/_apis/git/repositories/:x/commits/:x/statuses count=1 levels=1",
        $"pr-open-route {name} GET /:x/:x/_apis/git/repositories/:x/pullrequests/:x count=1 levels=1",
        $"pr-open-route {name} GET /:x/:x/_apis/git/repositories/:x/pullrequests/:x/commits count=1 levels=1",
        $"pr-open-route {name} GET /:x/:x/_apis/git/repositories/:x/pullrequests/:x/statuses count=1 levels=2",
        $"pr-open-route {name} GET /:x/:x/_apis/git/repositories/:x/pullrequests/:x/threads count=1 levels=1",
        $"pr-open-route {name} GET /:x/:x/_apis/policy/configurations count=1 levels=2",
        $"pr-open-route {name} GET /:x/:x/_apis/policy/evaluations count=2 levels=2,3",
        $"pr-open-route {name} GET /_apis/profile/profiles/:x count=1 levels=1",
    ];

    [Fact]
    public async Task RequestsPerHost()
    {
        foreach (var host in PROpenHosts.All)
        {
            var (lines, problems, records) = await PROpenRun.Run(host, Ct);
            Print(lines);
            Assert.True(problems.Count == 0, $"{host.Name}: {string.Join("; ", problems)}");
            Assert.Equal(Expected[host.Name].Open, lines);
            var requests = records[0];
            foreach (var route in PROpenSharedReads.All.GetValueOrDefault(host.Name, []))
            {
                var reads = requests.Count(request => PROpenSharedReads.IsFirstRead(request, route));
                Assert.True(reads == 1, $"{host.Name}: {route} read {reads} times per open");
            }

            if (!PROpenDiffRead.All.TryGetValue(host.Name, out var diff))
                continue;
            Assert.True(requests.Count(diff.IsRead) == 1, $"{host.Name}: one diff read per open");
            var depth = int.Parse(
                lines[0].Split(' ').Single(word => word.StartsWith("conversation-depth=", StringComparison.Ordinal))
                    ["conversation-depth=".Length..], CultureInfo.InvariantCulture);
            Assert.True(depth < diff.BaselineConversationDepth, $"{host.Name}: {lines[0]}");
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

    // On GitLab, after a reply and a resolve on its diff thread, the page reads again only the threads (the
    // discussions, their GraphQL note states, the merge request their heads come from), with the pull request for a
    // resolve, which joins the threads' merge request read: 3 / 3 requests (the 76522de client's shared reads; see the
    // header for the older 4 / 5).
    [Fact]
    public async Task OnGitLabEachActionRereadsOnlyItsParts()
    {
        var host = PROpenHosts.GitLab(pageSize: 100, writes: true);
        using var server = new PROpenServer(host.Routes);
        var api = new PrPageApi(host.Client(server.Client, null), host.Repository, "origin");
        var pageHost = new PROpenPageHost(api, host.Head);
        var page = PROpenRun.Page();
        var run = page.Load(host.Number, pageHost);
        await run.Completed.WaitAsync(Patience, Ct);
        var detail = page.State.Value;
        Assert.NotNull(detail);
        var thread = detail.Threads.Value!.All.Single();
        var counts = new List<int>();
        PullRequestAction[] actions =
        [
            new PullRequestAction.Reply(thread.Id, "r"),
            new PullRequestAction.Resolve(thread.State!, true),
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
            var rereads = records.Skip(records.ToList().IndexOf(writes[0]) + 1).ToList();
            counts.Add(rereads.Count);
            Assert.Equal(
                [
                    "GET /api/v4/projects/:x/merge_requests/:x",
                    "GET /api/v4/projects/:x/merge_requests/:x/discussions",
                    "POST /api/graphql NoteStates",
                ],
                rereads.Select(record => $"{record.Method} {PROpenServer.Route(record.Url)}"
                    + (PROpenServer.Operation(record) is { } operation ? " " + operation : "")).Order(StringComparer.Ordinal));
            Print([.. records.Select(record => $"gitlab {action.GetType().Name} {record.Method} {PROpenServer.Route(record.Url)} "
                + (PROpenServer.Operation(record) ?? ""))]);
        }

        Assert.Empty(server.Unmatched);
        Assert.Equal([3, 3], counts);
    }

    // On Bitbucket Cloud and Data Center, after a reply and a resolve on the inline thread, the page reads again only
    // the threads (one shared read: Cloud's comments, Data Center's activities), with the pull request and its merge
    // checks (shown in the Bitbucket sidebar) for a resolve: Cloud 1 / 3, Data Center 1 / 4 requests (the 76522de
    // clients' shared reads; see the header for the older figures).
    public static TheoryData<string, string[], string[]> BitbucketRereads => new()
    {
        {
            "bitbucket",
            ["GET /2.0/repositories/:x/:x/pullrequests/:x/comments"],
            [
                "GET /2.0/repositories/:x/:x/pullrequests/:x",
                "GET /2.0/repositories/:x/:x/pullrequests/:x/comments",
                "GET /2.0/repositories/:x/:x/pullrequests/:x/mergeability/checks",
            ]
        },
        {
            "bbdc",
            ["GET /rest/api/latest/projects/:x/repos/:x/pull-requests/:x/activities"],
            [
                "GET /rest/api/latest/projects/:x/repos/:x/pull-requests/:x",
                "GET /rest/api/latest/projects/:x/repos/:x/pull-requests/:x/activities",
                "GET /rest/api/latest/projects/:x/repos/:x/pull-requests/:x/merge",
                "GET /rest/api/latest/projects/:x/repos/:x/settings/pull-requests",
            ]
        },
    };

    [Theory]
    [MemberData(nameof(BitbucketRereads))]
    public async Task OnBitbucketEachActionRereadsOnlyItsParts(string name, string[] reply, string[] resolve)
    {
        var host = name == "bitbucket"
            ? PROpenHosts.Bitbucket(pageSize: 100, writes: true)
            : PROpenHosts.BitbucketDataCenter(pageSize: 100, writes: true);
        using var server = new PROpenServer(host.Routes);
        var api = new PrPageApi(host.Client(server.Client, null), host.Repository, "origin");
        var pageHost = new PROpenPageHost(api, host.Head);
        var page = PROpenRun.Page();
        var run = page.Load(host.Number, pageHost);
        await run.Completed.WaitAsync(Patience, Ct);
        var detail = page.State.Value;
        Assert.NotNull(detail);
        Assert.NotNull(detail.MergeChecks);
        var thread = detail.Threads.Value!.All.Single();
        (PullRequestAction Action, string[] Routes)[] actions =
        [
            (new PullRequestAction.Reply(thread.Id, "r"), reply),
            (new PullRequestAction.Resolve(thread.State!, true), resolve),
        ];
        var counts = new List<int>();
        foreach (var (action, routes) in actions)
        {
            server.Reset();
            await page.Perform(action, host.Number, pageHost).WaitAsync(Patience, Ct);
            var records = server.Records;
            var writes = records.Where(PROpenServer.IsWrite).ToList();
            Assert.True(writes.Count == 1, $"{action.GetType().Name}: {writes.Count} writes");
            Assert.Null(page.ActionError);
            Assert.All(records, record => Assert.True(
                record.Status is (>= 200 and < 300) or 304, $"{record.Method} {record.Path} {record.Status}"));
            var rereads = records.Skip(records.ToList().IndexOf(writes[0]) + 1).ToList();
            counts.Add(rereads.Count);
            Assert.Equal(
                routes,
                rereads.Select(record => $"{record.Method} {PROpenServer.Route(record.Url)}").Order(StringComparer.Ordinal));
            Print([.. records.Select(record => $"{name} {action.GetType().Name} {record.Method} {PROpenServer.Route(record.Url)}")]);
        }

        Assert.Empty(server.Unmatched);
        Assert.Equal([reply.Length, resolve.Length], counts);
    }

    // On Azure DevOps, after a reply and a resolve on the inline thread, the page reads again only the threads (one
    // shared read), with the pull request (its read shared with the merge checks', plus its merge strategy policies)
    // and the merge checks' policy evaluations (shown in the merge area) for a resolve: 1 / 4 requests (the 76522de
    // client's shared reads; see the header for the older 2 / 6).
    [Fact]
    public async Task OnAzureDevOpsEachActionRereadsOnlyItsParts()
    {
        var host = PROpenHosts.AzureDevOps(writes: true);
        using var server = new PROpenServer(host.Routes);
        var api = new PrPageApi(host.Client(server.Client, null), host.Repository, "origin");
        var pageHost = new PROpenPageHost(api, host.Head);
        var page = PROpenRun.Page();
        var run = page.Load(host.Number, pageHost);
        await run.Completed.WaitAsync(Patience, Ct);
        var detail = page.State.Value;
        Assert.NotNull(detail);
        Assert.NotNull(detail.MergeChecks);
        var thread = detail.Threads.Value!.All.Single();
        (PullRequestAction Action, string[] Routes)[] actions =
        [
            (new PullRequestAction.Reply(thread.Id, "r"), ["GET /:x/:x/_apis/git/repositories/:x/pullrequests/:x/threads"]),
            (new PullRequestAction.Resolve(thread.State!, true),
            [
                "GET /:x/:x/_apis/git/repositories/:x/pullrequests/:x",
                "GET /:x/:x/_apis/git/repositories/:x/pullrequests/:x/threads",
                "GET /:x/:x/_apis/policy/configurations",
                "GET /:x/:x/_apis/policy/evaluations",
            ]),
        ];
        var counts = new List<int>();
        foreach (var (action, routes) in actions)
        {
            server.Reset();
            await page.Perform(action, host.Number, pageHost).WaitAsync(Patience, Ct);
            var records = server.Records;
            Print([.. records.Select(record => $"azure {action.GetType().Name} {record.Method} {PROpenServer.Route(record.Url)}")]);
            var writes = records.Where(PROpenServer.IsWrite).ToList();
            Assert.True(writes.Count == 1, $"{action.GetType().Name}: {writes.Count} writes");
            Assert.Null(page.ActionError);
            Assert.All(records, record => Assert.True(
                record.Status is (>= 200 and < 300) or 304, $"{record.Method} {record.Path} {record.Status}"));
            var rereads = records.Skip(records.ToList().IndexOf(writes[0]) + 1).ToList();
            counts.Add(rereads.Count);
            Assert.Equal(
                routes,
                rereads.Select(record => $"{record.Method} {PROpenServer.Route(record.Url)}").Order(StringComparer.Ordinal));
        }

        Assert.Empty(server.Unmatched);
        Assert.Equal([1, 4], counts);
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

/// <summary>The lists every caller of one open shares (GitLab's merge request: the pull request, its threads' heads
/// and the checks), per host: each is read once per open, a logical read (its first page: no <c>page</c> or
/// <c>page=1</c>, no <c>start</c> or <c>start=0</c>).</summary>
internal static class PROpenSharedReads
{
    public static readonly Dictionary<string, string[]> All = new(StringComparer.Ordinal)
    {
        ["gitlab"] = ["/api/v4/projects/:x/merge_requests/:x"],
        ["bitbucket"] = ["/2.0/repositories/:x/:x/pullrequests/:x/comments"],
        ["bbdc"] =
        [
            "/rest/api/latest/projects/:x/repos/:x/pull-requests/:x/activities",
            "/rest/api/latest/projects/:x/repos/:x/pull-requests/:x",
        ],
        ["azure"] =
        [
            "/:x/:x/_apis/git/repositories/:x/pullrequests/:x/threads",
            "/:x/:x/_apis/git/repositories/:x/pullrequests/:x",
        ],
    };

    public static bool IsFirstRead(StubRequest request, string route) =>
        request.Method == "GET" && PROpenServer.Route(request.Url) == route
        && request.Query("page") is null or "1" && request.Query("start") is null or "0";
}

/// <summary>A host whose threads' hunks the page cuts from the Files part's diff: its diff route, read once per open (a
/// logical read: GitLab's <c>diffs</c> pages count once, by their first page), and the Mac Phase 2 baseline's
/// <c>conversation-depth</c>, when the review comments also read the diff.</summary>
internal sealed record PROpenDiffRead(string Route, int BaselineConversationDepth)
{
    public static readonly Dictionary<string, PROpenDiffRead> All = new(StringComparer.Ordinal)
    {
        ["gitlab"] = new("/api/v4/projects/:x/merge_requests/:x/diffs", 5),
        ["bitbucket"] = new("/2.0/repositories/:x/:x/pullrequests/:x/diff", 4),
        ["bbdc"] = new("/rest/api/latest/projects/:x/repos/:x/pull-requests/:x.diff", 4),
    };

    public bool IsRead(StubRequest request) =>
        request.Method == "GET" && PROpenServer.Route(request.Url) == Route && request.Query("page") is null or "1";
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
            problems.AddRange(Unloaded(page, client).Select(part => $"open {open}: {part}"));
        }

        problems.InsertRange(0, server.Unmatched);
        return (lines, problems, records);
    }

    /// <summary>The parts of the page's detail that did not load (the page turns a failed read into a missing
    /// part). The pull request extras only where the page asks for them (GitHub's sidebar) and the member roles only
    /// where it shows role badges (GitHub, GitLab), as the Mac's <c>fetch</c> reads them only under
    /// <c>.githubSidebar</c> and <c>.roleBadges</c>.</summary>
    private static IEnumerable<string> Unloaded(PullRequestPage page, IHostingProvider client)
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
        // Azure DevOps's files come from a local diff (the page's localFiles, idle here): the Mac mirror makes no
        // files call for it once the pull request has its head and base, so nothing loads, and nothing fails.
        var filesIdle = client.Kind == HostingKind.AzureDevOps && detail.Files.State == LoadableState.Idle;
        if (detail.Files.State != LoadableState.Loaded && !filesIdle)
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
        if (detail.Extras is null && PrPageLayout.For(client.Kind).GitHubSidebar
            && client.Capabilities.HasFlag(HostingCapabilities.PullRequestExtras))
        {
            yield return "no pull request extras";
        }
        if (detail.MemberRoles is null && PrPageLayout.For(client.Kind).RoleBadges)
            yield return "no member roles";
    }
}

/// <summary>The canned answers, per host.</summary>
internal static class PROpenHosts
{
    public static IReadOnlyList<PROpenHost> All => [GitHub(), GitLab(), Bitbucket(), BitbucketDataCenter(), AzureDevOps()];

    private const string Head = "1111111111111111111111111111111111111111";
    private const string Base = "2222222222222222222222222222222222222222";
    private const string Date = "2026-11-01T10:00:00Z";

    /// <summary>Entries in each conversation list (3 pages of 2).</summary>
    private const int ListLength = 6;

    private const string Patch = @"@@ -1 +1 @@\n-a\n+b";

    /// <summary>A made-up token the GitLab, Bitbucket and Azure DevOps clients' providers hand out.</summary>
    private const string Token = "histq-fake-token-0123456789";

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
    /// <summary>GitLab's answers (lists of <paramref name="pageSize"/> a page, 2 as the Mac's, paged by
    /// <c>X-Next-Page</c> and <c>X-Total-Pages</c> as GitLab sends them; the GraphQL note states in one page); with
    /// <paramref name="writes"/>, also a reply to the diff thread and its resolve.</summary>
    public static PROpenHost GitLab(int pageSize = 2, bool writes = false)
    {
        static string User(int id) =>
            $$"""{"id": {{id}}, "username": "u{{id}}", "name": "User {{id}}", "avatar_url": "https://git.example.com/a/{{id}}.png", "web_url": "https://git.example.com/u{{id}}"}""";
        var mergeRequest = $$"""
            {"id": 9007, "iid": 7, "title": "Add feature", "state": "opened",
             "web_url": "https://git.example.com/octo/hello/-/merge_requests/7", "source_branch": "feature",
             "target_branch": "main", "sha": "{{Head}}", "source_project_id": 1, "target_project_id": 1,
             "detailed_merge_status": "mergeable",
             "author": {{User(1)}}, "description": "Hi", "description_html": "<p>Hi</p>", "created_at": "{{Date}}",
             "diff_refs": {"base_sha": "{{Base}}", "head_sha": "{{Head}}", "start_sha": "{{Base}}"} }
            """;
        static string Note(int id, string? type, bool system = false, bool diff = false, bool resolved = false)
        {
            var position = !diff ? "" : $$"""
                , "position": {"base_sha": "{{Base}}", "start_sha": "{{Base}}", "head_sha": "{{Head}}",
                 "old_path": "a.txt", "new_path": "a.txt", "new_line": 1, "position_type": "text"}
                """;
            var kind = type is null ? "null" : $"\"{type}\"";
            return $$"""
                {"id": {{id}}, "type": {{kind}}, "body": "note {{id}}",
                 "author": {{User(id % 2 + 1)}}, "created_at": "{{Date}}", "system": {{(system ? "true" : "false")}},
                 "resolvable": {{(diff ? "true" : "false")}}, "resolved": {{(resolved ? "true" : "false")}}{{position}} }
                """;
        }

        static string Discussion(int id, bool individual, params string[] notes) =>
            $$"""{"id": "d{{id}}", "individual_note": {{(individual ? "true" : "false")}}, "notes": [{{string.Join(", ", notes)}}]}""";
        string[] discussions =
        [
            Discussion(1, true, Note(101, null)),
            Discussion(2, false, Note(201, "DiffNote", diff: true), Note(202, "DiffNote", diff: true)),
            Discussion(3, true, Note(301, null, system: true)),
            Discussion(4, true, Note(401, null)),
            Discussion(5, false, Note(501, "DiscussionNote"), Note(502, "DiscussionNote")),
            Discussion(6, true, Note(601, null)),
        ];
        const string noteStates = """
            {"data": {"project": {"mergeRequest": {"id": "gid://gitlab/MergeRequest/9007", "awardEmoji": {"nodes": []},
             "discussions": {"nodes": [], "pageInfo": {"hasNextPage": false, "endCursor": null}}}}}}
            """;

        StubReply Paged(StubRequest request, IReadOnlyList<string> items)
        {
            var index = Number(request.Query("page"));
            var (body, more) = Page(items, index, pageSize);
            return StubReply.Json(body, headers: new Dictionary<string, string>
            {
                ["X-Next-Page"] = more ? (index + 1).ToString(CultureInfo.InvariantCulture) : "",
                ["X-Total-Pages"] = Pages(items, pageSize).ToString(CultureInfo.InvariantCulture),
            });
        }

        const string project = "/api/v4/projects/octo%2Fhello";
        const string mr = project + "/merge_requests/7";
        return new PROpenHost(
            "gitlab", new HostedRepository("git.example.com", ["octo", "hello"]), 7, Head,
            request => (request.Method, request.Path) switch
            {
                ("POST", "/api/graphql") => PROpenServer.Operation(request) == "NoteStates" ? StubReply.Json(noteStates) : null,
                ("GET", "/api/v4/user") => StubReply.Json(User(1)),
                ("GET", project) => StubReply.Json(
                    """{"id": 1, "name": "hello", "path_with_namespace": "octo/hello", "default_branch": "main", "merge_method": "merge"}"""),
                ("GET", project + "/merge_requests") => StubReply.Json($"[{mergeRequest}]"),
                ("GET", project + "/users") => StubReply.Json($"[{User(1)}, {User(2)}]"),
                ("GET", project + "/labels") => StubReply.Json("""[{"name": "bug", "color": "#ff0000"}]"""),
                ("GET", project + "/members/all") => StubReply.Json(
                    """[{"id": 1, "username": "u1", "access_level": 40}, {"id": 2, "username": "u2", "access_level": 30}]"""),
                ("GET", project + "/repository/commits/" + Head + "/statuses") => StubReply.Json(
                    """[{"id": 5, "name": "ci", "status": "success"}]"""),
                ("GET", mr) => StubReply.Json(mergeRequest),
                ("GET", mr + "/discussions") => Paged(request, discussions),
                ("GET", mr + "/approvals") => StubReply.Json(
                    """{"approvals_required": 1, "approvals_left": 1, "approved_by": [], "user_can_approve": true, "user_has_approved": false}"""),
                ("GET", mr + "/reviewers") or ("GET", mr + "/draft_notes") or ("GET", mr + "/resource_state_events")
                    or ("GET", mr + "/resource_label_events") or ("GET", mr + "/resource_milestone_events") => StubReply.Json("[]"),
                ("GET", mr + "/commits") => StubReply.Json(
                    $$"""[{"id": "{{Head}}", "title": "m", "message": "m", "author_name": "n", "author_email": "n@example.com", "authored_date": "{{Date}}", "web_url": "https://git.example.com/c/1"}]"""),
                ("GET", mr + "/diffs") => StubReply.Json(
                    $$"""[{"old_path": "a.txt", "new_path": "a.txt", "diff": "{{Patch}}", "new_file": false, "renamed_file": false, "deleted_file": false}]"""),
                ("POST", mr + "/discussions/d2/notes") when writes => StubReply.Json(Note(203, "DiffNote", diff: true), 201),
                ("PUT", mr + "/discussions/d2") when writes => StubReply.Json(Discussion(
                    2, false, Note(201, "DiffNote", diff: true, resolved: request.Query("resolved") == "true"),
                    Note(202, "DiffNote", diff: true, resolved: request.Query("resolved") == "true"))),
                _ => null,
            },
            (client, cacheKey) => new GitLabClient(
                (_, _) => Task.FromResult(Token), "git.example.com", client: client, cacheKey: cacheKey));
    }

    /// <summary>Bitbucket Cloud's answers (PROpenRequestTests.swift 806-874 at 76522de: lists of
    /// <paramref name="pageSize"/> a page, 2 as the Mac's, paged by <c>next</c>); with <paramref name="writes"/>, also a
    /// reply to the inline thread (root 3) and its resolve.</summary>
    public static PROpenHost Bitbucket(int pageSize = 2, bool writes = false)
    {
        static string Account(int id) =>
            $$$"""{"uuid": "{u{{{id}}}}", "display_name": "User {{{id}}}", "nickname": "u{{{id}}}", "links": {"avatar": {"href": "https://avatar.example/{{{id}}}.png"} } }""";
        var pull = $$"""
            {"id": 7, "title": "Add feature", "state": "OPEN", "draft": false, "author": {{Account(1)}},
             "summary": {"raw": "Hi", "markup": "markdown", "html": "<p>Hi</p>"},
             "source": {"branch": {"name": "feature"}, "commit": {"hash": "{{Head}}"},
                        "repository": {"uuid": "{r1}", "full_name": "ws/hello"} },
             "destination": {"branch": {"name": "main", "merge_strategies": ["merge_commit", "squash"]},
                             "commit": {"hash": "{{Base}}"}, "repository": {"uuid": "{r1}", "full_name": "ws/hello"} },
             "reviewers": [{{Account(2)}}],
             "participants": [{"user": {{Account(2)}}, "role": "REVIEWER", "approved": true, "state": "approved",
                               "participated_on": "2026-11-03T10:00:00+00:00"}],
             "comment_count": 6, "created_on": "2026-11-01T10:00:00+00:00", "updated_on": "2026-11-02T10:00:00+00:00",
             "links": {"html": {"href": "https://bitbucket.org/ws/hello/pull-requests/7"} } }
            """;
        var comments = Enumerable.Range(1, ListLength).Select(index =>
        {
            var place = index switch
            {
                3 => """, "inline": {"path": "a.txt", "to": 1}""",
                4 => """, "parent": {"id": 3}, "inline": {"path": "a.txt", "to": 1}""",
                _ => "",
            };
            return $$"""
                {"id": {{index}}, "content": {"raw": "c", "markup": "markdown", "html": "<p>c</p>"}, "user": {{Account(index % 2 + 1)}},
                 "created_on": "2026-11-02T10:00:00+00:00", "deleted": false, "pending": false{{place}}}
                """;
        }).ToList();
        var activity = Enumerable.Range(1, ListLength).Select(index => index % 2 == 0
            ? $$"""{"approval": {"date": "2026-11-03T10:00:00+00:00", "user": {{Account(2)}} } }"""
            : $$"""{"update": {"state": "OPEN", "date": "2026-11-02T10:00:00+00:00", "author": {{Account(1)}} } }""")
            .ToList();

        StubReply Paged(StubRequest request, IReadOnlyList<string> items)
        {
            var index = Number(request.Query("page"));
            var (values, more) = Page(items, index, pageSize);
            var next = more ? $", \"next\": \"{request.Link(index + 1)}\"" : "";
            return StubReply.Json(FormattableString.Invariant(
                $"{{\"pagelen\": {pageSize}, \"page\": {index}, \"values\": {values}{next}}}"));
        }

        static StubReply One(string values) => StubReply.Json($"{{\"pagelen\": 50, \"page\": 1, \"values\": {values}}}");
        const string repo = "/2.0/repositories/ws/hello";
        const string pr = repo + "/pullrequests/7";
        return new PROpenHost(
            "bitbucket", new HostedRepository("bitbucket.org", ["ws", "hello"]), 7, Head,
            request => (request.Method, request.Path) switch
            {
                ("GET", "/2.0/user") => StubReply.Json(Account(1)),
                ("GET", "/2.0/user/workspaces/ws/permissions/repositories") => One("""[{"permission": "write"}]"""),
                ("GET", repo + "/pullrequests") => One($"[{pull}]"),
                ("GET", pr) => StubReply.Json(pull),
                ("GET", pr + "/comments") => Paged(request, comments),
                ("GET", pr + "/activity") => Paged(request, activity),
                ("GET", pr + "/commits") => One(
                    $$"""[{"hash": "{{Head}}", "message": "m", "date": "2026-11-02T10:00:00+00:00", "author": {"raw": "N <n@example.com>"} }]"""),
                ("GET", pr + "/tasks") or ("GET", pr + "/mergeability/checks") or ("GET", repo + "/commit/" + Head + "/reports")
                    => One("[]"),
                ("GET", pr + "/diff") => StubReply.Json(
                    "diff --git a/a.txt b/a.txt\n--- a/a.txt\n+++ b/a.txt\n@@ -1 +1 @@\n-a\n+b\n",
                    headers: new Dictionary<string, string> { ["Content-Type"] = "text/plain" }),
                ("GET", repo + "/commit/" + Head + "/statuses") => One(
                    """[{"state": "SUCCESSFUL", "key": "ci", "name": "ci", "created_on": "2026-11-02T10:00:00+00:00", "updated_on": "2026-11-02T10:05:00+00:00"}]"""),
                ("POST", pr + "/comments") when writes => StubReply.Json(
                    $$"""{"id": 8, "content": {"raw": "r", "markup": "markdown", "html": "<p>r</p>"}, "user": {{Account(1)}}, "created_on": "2026-11-02T11:00:00+00:00", "deleted": false, "pending": false, "parent": {"id": 3}, "inline": {"path": "a.txt", "to": 1} }""",
                    201),
                ("POST", pr + "/comments/3/resolve") when writes => StubReply.Json("""{"type": "comment_resolution"}"""),
                _ => null,
            },
            (client, cacheKey) => new BitbucketCloudClient((_, _) => Task.FromResult(Token), client, cacheKey));
    }

    /// <summary>Bitbucket Data Center's answers (PROpenRequestTests.swift 878-948 at 76522de: the activities
    /// <paramref name="pageSize"/> a page, 2 as the Mac's, paged by <c>isLastPage</c> and <c>nextPageStart</c>); with
    /// <paramref name="writes"/>, also a reply to the inline thread (root 12) and its resolve (the comment's version
    /// read first).</summary>
    public static PROpenHost BitbucketDataCenter(int pageSize = 2, bool writes = false)
    {
        const long t0 = 1_762_077_600_000;
        static string User(string name, int id) =>
            $$"""{"name": "{{name}}", "emailAddress": "{{name}}@example.com", "id": {{id}}, "displayName": "User {{name}}", "active": true, "slug": "{{name.ToLowerInvariant()}}", "type": "NORMAL"}""";
        var me = User("Jane.Doe", 101);
        var reviewer = User("rev", 102);
        const string repository = """{"slug": "hello", "id": 1, "name": "hello", "project": {"key": "PROJ", "id": 1} }""";
        var pull = FormattableString.Invariant($$"""
            {"id": 7, "version": 3, "title": "Add feature", "description": "Hi", "state": "OPEN", "open": true,
             "closed": false, "createdDate": {{t0}}, "updatedDate": {{t0 + 1000}}, "locked": false,
             "fromRef": {"id": "refs/heads/feature", "displayId": "feature", "latestCommit": "{{Head}}", "repository": {{repository}}},
             "toRef": {"id": "refs/heads/main", "displayId": "main", "latestCommit": "{{Base}}", "repository": {{repository}}},
             "author": {"user": {{me}}, "role": "AUTHOR", "approved": false, "status": "UNAPPROVED"},
             "reviewers": [{"user": {{reviewer}}, "role": "REVIEWER", "approved": false, "status": "UNAPPROVED"}],
             "participants": []}
            """);
        string Comment(int id, string threadResolved = "") => FormattableString.Invariant($$"""
            {"id": {{id}}, "version": 0, "text": "c", "author": {{me}}, "createdDate": {{t0}}, "updatedDate": {{t0}},
             "comments": [], "permittedOperations": {"editable": true, "deletable": true}, "severity": "NORMAL", "state": "OPEN"{{threadResolved}}}
            """);
        const string anchor = """{"line": 1, "lineType": "ADDED", "fileType": "TO", "path": "a.txt", "srcPath": "a.txt"}""";
        string[] activities =
        [
            FormattableString.Invariant($$"""{"id": 1, "createdDate": {{t0}}, "user": {{me}}, "action": "COMMENTED", "commentAction": "ADDED", "comment": {{Comment(11)}}}"""),
            FormattableString.Invariant($$"""{"id": 2, "createdDate": {{t0}}, "user": {{me}}, "action": "COMMENTED", "commentAction": "ADDED", "comment": {{Comment(12)}}, "commentAnchor": {{anchor}}}"""),
            FormattableString.Invariant($$"""{"id": 3, "createdDate": {{t0}}, "user": {{reviewer}}, "action": "APPROVED"}"""),
            FormattableString.Invariant($$"""{"id": 4, "createdDate": {{t0}}, "user": {{me}}, "action": "COMMENTED", "commentAction": "ADDED", "comment": {{Comment(13)}}}"""),
            FormattableString.Invariant($$"""{"id": 5, "createdDate": {{t0}}, "user": {{me}}, "action": "RESCOPED", "added": {"commits": [{"id": "{{Head}}", "displayId": "1111111", "message": "m"}], "total": 1} }"""),
            FormattableString.Invariant($$"""{"id": 6, "createdDate": {{t0}}, "user": {{me}}, "action": "OPENED"}"""),
        ];

        StubReply Paged(StubRequest request, IReadOnlyList<string> items)
        {
            var start = int.TryParse(request.Query("start") ?? "0", CultureInfo.InvariantCulture, out var value) ? value : 0;
            var (values, more) = Page(items, start / pageSize + 1, pageSize);
            var next = more ? FormattableString.Invariant($", \"nextPageStart\": {start + pageSize}") : "";
            return StubReply.Json(FormattableString.Invariant(
                $"{{\"size\": {pageSize}, \"limit\": {pageSize}, \"start\": {start}, \"isLastPage\": {(more ? "false" : "true")}, \"values\": {values}{next}}}"));
        }

        static StubReply One(string values) =>
            StubReply.Json($"{{\"size\": 1, \"limit\": 100, \"start\": 0, \"isLastPage\": true, \"values\": {values}}}");
        const string repo = "/rest/api/latest/projects/PROJ/repos/hello";
        const string pr = repo + "/pull-requests/7";
        return new PROpenHost(
            "bbdc", new HostedRepository("bb.example.com", ["PROJ", "hello"]), 7, Head,
            request => (request.Method, request.Path) switch
            {
                ("GET", "/rest/api/latest/application-properties") => StubReply.Json(
                    """{"version": "8.19.1", "displayName": "Bitbucket"}""",
                    headers: new Dictionary<string, string> { ["X-AUSERNAME"] = "Jane.Doe" }),
                ("GET", "/rest/api/latest/users") => One($"[{me}]"),
                ("GET", repo + "/pull-requests") => One($"[{pull}]"),
                ("GET", repo + "/settings/pull-requests") => StubReply.Json(
                    """{"mergeConfig": {"defaultStrategy": {"id": "no-ff"}, "strategies": [{"id": "no-ff", "enabled": true}, {"id": "squash", "enabled": true}]} }"""),
                ("GET", pr) => StubReply.Json(pull),
                ("GET", pr + "/activities") => Paged(request, activities),
                ("GET", pr + "/blocker-comments") => One("[]"),
                ("GET", pr + "/merge") => StubReply.Json("""{"canMerge": true, "conflicted": false, "outcome": "CLEAN", "vetoes": []}"""),
                ("GET", pr + "/commits") => One(FormattableString.Invariant(
                    $$"""[{"id": "{{Head}}", "displayId": "1111111", "message": "m", "author": {"name": "Jane.Doe", "emailAddress": "jane@example.com"}, "authorTimestamp": {{t0}} }]""")),
                ("GET", repo + "/pull-requests/7.diff") => StubReply.Json(
                    "diff --git src://a.txt dst://a.txt\n--- src://a.txt\n+++ dst://a.txt\n@@ -1 +1 @@\n-a\n+b\n",
                    headers: new Dictionary<string, string> { ["Content-Type"] = "text/plain" }),
                ("GET", "/rest/build-status/latest/commits/stats/" + Head) => StubReply.Json(
                    """{"successful": 1, "failed": 0, "inProgress": 0, "cancelled": 0, "unknown": 0}"""),
                ("POST", pr + "/comments") when writes => StubReply.Json(Comment(14), 201),
                ("GET", pr + "/comments/12") when writes => StubReply.Json(Comment(12)),
                ("PUT", pr + "/comments/12") when writes => StubReply.Json(Comment(12, ", \"threadResolved\": true")),
                _ => null,
            },
            (client, cacheKey) => new BitbucketDCClient((_, _) => Task.FromResult(Token), "bb.example.com", client: client, cacheKey: cacheKey));
    }

    /// <summary>Azure DevOps's answers (PROpenRequestTests.swift 950-1003 at 76522de: the threads in one answer, no
    /// paging); with <paramref name="writes"/>, also a reply to the inline thread (thread 2) and its resolve.</summary>
    public static PROpenHost AzureDevOps(bool writes = false)
    {
        const string meID = "d6245f20-2af8-44f4-9451-8107cb2767db";
        const string projectID = "a7573007-bbb3-4341-b726-0c4148a07853";
        const string repositoryID = "3411ebc1-d5aa-464f-9615-0b527bc66719";
        const string me = $$"""{"displayName": "Jane Doe", "id": "{{meID}}", "uniqueName": "jane@example.com"}""";
        const string pull = $$"""
            {"repository": {"id": "{{repositoryID}}", "name": "app", "project": {"id": "{{projectID}}", "name": "Web"} },
             "pullRequestId": 7, "codeReviewId": 7, "status": "active", "createdBy": {{me}},
             "creationDate": "2026-11-02T10:00:00.1234567Z", "title": "Add feature", "description": "Hi",
             "sourceRefName": "refs/heads/feature", "targetRefName": "refs/heads/main", "mergeStatus": "succeeded",
             "isDraft": false, "lastMergeSourceCommit": {"commitId": "{{Head}}"},
             "lastMergeTargetCommit": {"commitId": "{{Base}}"},
             "reviewers": [{"vote": 0, "hasDeclined": false, "isRequired": false, "displayName": "Jane Doe", "id": "{{meID}}"}],
             "url": "https://dev.azure.com/fabrikam/{{projectID}}/_apis/git/repositories/{{repositoryID}}/pullRequests/7"}
            """;
        static string Comment(int id, int parent = 0, string type = "text") =>
            FormattableString.Invariant($$"""{"id": {{id}}, "parentCommentId": {{parent}}, "author": {{me}}, "content": "c", "commentType": "{{type}}", "publishedDate": "2026-11-02T10:00:00Z"}""");
        var threads = $$"""
            {"count": 3, "value": [
             {"id": 1, "status": "active", "properties": {}, "isDeleted": false, "comments": [{{Comment(1)}}, {{Comment(2, parent: 1)}}]},
             {"id": 2, "status": "active", "properties": {}, "isDeleted": false,
              "threadContext": {"filePath": "/a.txt", "rightFileStart": {"line": 1, "offset": 1}, "rightFileEnd": {"line": 1, "offset": 2} },
              "comments": [{{Comment(1)}}]},
             {"id": 3, "properties": {"CodeReviewThreadType": {"$type": "System.String", "$value": "VoteUpdate"},
              "CodeReviewVoteResult": {"$type": "System.Int32", "$value": 10} }, "isDeleted": false,
              "comments": [{{Comment(1, type: "system")}}]}]}
            """;
        const string empty = """{"count": 0, "value": []}""";
        const string profile = $$"""{"displayName": "Jane Doe", "publicAlias": "{{meID}}", "emailAddress": "jane@example.com", "id": "{{meID}}"}""";
        const string repo = "/fabrikam/Web/_apis/git/repositories/app";
        const string pr = repo + "/pullrequests/7";
        return new PROpenHost(
            "azure", new HostedRepository("dev.azure.com", ["fabrikam", "Web", "app"]), 7, Head,
            request => (request.Method, request.Path) switch
            {
                ("GET", "/_apis/profile/profiles/me") => StubReply.Json(profile),
                ("GET", repo + "/pullrequests") => StubReply.Json($$"""{"count": 1, "value": [{{pull}}]}"""),
                ("GET", pr) => StubReply.Json(pull),
                ("GET", pr + "/threads") => StubReply.Json(threads),
                ("GET", pr + "/statuses") or ("GET", repo + "/commits/" + Head + "/statuses")
                    or ("GET", "/fabrikam/Web/_apis/policy/configurations")
                    or ("GET", "/fabrikam/Web/_apis/policy/evaluations") => StubReply.Json(empty),
                ("GET", pr + "/commits") => StubReply.Json(
                    $$"""{"count": 1, "value": [{"commitId": "{{Head}}", "comment": "m", "author": {"name": "n", "email": "n@example.com", "date": "2026-11-02T10:00:00Z"} }]}"""),
                ("POST", pr + "/threads/2/comments") when writes => StubReply.Json(Comment(2, parent: 1)),
                ("PATCH", pr + "/threads/2") when writes => StubReply.Json(
                    $$"""{"id": 2, "status": "fixed", "properties": {}, "isDeleted": false, "comments": [{{Comment(1)}}]}"""),
                _ => null,
            },
            (client, cacheKey) => new AzureDevOpsClient((_, _) => Task.FromResult(Token), client, cacheKey));
    }
}
