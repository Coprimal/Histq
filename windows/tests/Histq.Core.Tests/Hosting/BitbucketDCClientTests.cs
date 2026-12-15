// Contract tests for the Bitbucket Data Center client, served by StubHandler with inline JSON shaped as the REST 10.4
// spec (activities as the 7.21 reference example): no test reaches the network, and the tokens are made-up ones. They
// guard the token (only in the `Authorization` header, only under `https://<host>/<context path>/rest/`, never to a
// redirect elsewhere, and paging only moves a numeric `start`), the merge's head and version checks, the mapping of a
// pull request's activities into threads, and the order of a review's writes.
//
// Ported from BitbucketDCClientTests.swift at 76522de: its 22 tests, one named row each (a parameterized Swift test is
// one Theory, its arguments as InlineData, or as TheoryData where they are not constants). How the Swift stub maps: a
// redirect is a 3xx with a Location header that HostingHttp follows itself (the stub never does); methods the client
// leaves to the protocol's defaults are called through IHostingProvider. Windows row: a cancel during the branch delete
// after a merge keeps the merge (ACancelDuringTheBranchDeleteKeepsTheMerge).
namespace Histq.Core.Tests;

public sealed class BitbucketDCClientTests
{
    /// <summary>Made-up tokens; the tests look for them where they must never be.</summary>
    private const string Token = "histq-fake-dc-fresh-0123456789";

    private const string StaleToken = "histq-fake-dc-stale-0123456789";

    private const string Origin = "https://bb.example.com";

    private const string Api = "/bitbucket/rest/api/latest";

    private static readonly HostedRepository Repo = new("bb.example.com", ["PROJ", "repo"]);

    private const string RepoPath = Api + "/projects/PROJ/repos/repo";

    private const string PrPath = RepoPath + "/pull-requests/5";

    private const string Head = "abc123def4567890abc123def4567890abc12345";

    /// <summary>2025-11-02 10:00 UTC in milliseconds, the fixtures' first date.</summary>
    private const long T0 = 1_762_077_600_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string User(string name, string slug, int id) => $$$"""
        {"name": "{{{name}}}", "emailAddress": "{{{slug}}}@example.com", "id": {{{id}}}, "displayName": "User {{{name}}}",
         "active": true, "slug": "{{{slug}}}", "type": "NORMAL"}
        """;

    /// <summary>The token's user: its slug differs from its name, as Data Center allows.</summary>
    private static readonly string Me = User("Jane.Doe", "jane.doe", 101);

    private static readonly string Reviewer = User("rev", "rev", 102);

    /// <summary>Pull request #<paramref name="id"/>, at <paramref name="version"/>, whose source <c>feature</c> is at
    /// <paramref name="hash"/>, in <paramref name="source"/> (<c>PROJ/repo</c> by default, the destination).</summary>
    private static string PullRequest(
        int id = 5, int version = 3, string hash = Head, string state = "OPEN", (string Key, string Slug)? source = null)
    {
        const string repository = """{"slug": "repo", "id": 1, "name": "repo", "project": {"key": "PROJ", "id": 1}}""";
        var fromRepository = source is { } from
            ? $$$"""{"slug": "{{{from.Slug}}}", "id": 2, "name": "{{{from.Slug}}}", "project": {"key": "{{{from.Key}}}", "id": 2} }"""
            : repository;
        var open = state == "OPEN" ? "true" : "false";
        var closed = state != "OPEN" ? "true" : "false";
        return $$$"""
            {"id": {{{id}}}, "version": {{{version}}}, "title": "Add feature", "description": "Body", "state": "{{{state}}}",
             "open": {{{open}}}, "closed": {{{closed}}}, "createdDate": {{{T0}}}, "updatedDate": {{{T0 + 1000}}},
             "locked": false,
             "fromRef": {"id": "refs/heads/feature", "displayId": "feature", "latestCommit": "{{{hash}}}",
                         "repository": {{{fromRepository}}} },
             "toRef": {"id": "refs/heads/main", "displayId": "main",
                       "latestCommit": "0011223344aa0011223344aa0011223344aa0011", "repository": {{{repository}}} },
             "author": {"user": {{{Me}}}, "role": "AUTHOR", "approved": false, "status": "UNAPPROVED"},
             "reviewers": [{"user": {{{Reviewer}}}, "role": "REVIEWER", "approved": false, "status": "UNAPPROVED"}],
             "participants": [],
             "links": {"self": [{"href": "https://bb.example.com/bitbucket/projects/PROJ/repos/repo/pull-requests/{{{id}}}"}]} }
            """;
    }

    /// <summary>A comment as the activities and comment endpoints send it, with its replies nested:
    /// <paramref name="deletable"/> follows <paramref name="editable"/> unless given, and a null
    /// <paramref name="editable"/> leaves out <c>permittedOperations</c>.</summary>
    private static string Comment(
        int id, string text, long created, int version = 0, string[]? replies = null, bool? resolved = null,
        bool? editable = true, bool? deletable = null)
    {
        static string Flag(bool value) => value ? "true" : "false";
        var rights = editable is { } canEdit
            ? $"\"permittedOperations\": {{\"editable\": {Flag(canEdit)}, \"deletable\": {Flag(deletable ?? canEdit)}, \"transitionable\": true}},"
            : "";
        var thread = resolved is { } isResolved ? $", \"threadResolved\": {Flag(isResolved)}" : "";
        return $$$"""
            {"properties": {"repositoryId": 1}, "id": {{{id}}}, "version": {{{version}}}, "text": "{{{text}}}", "author": {{{Me}}},
             "createdDate": {{{created}}}, "updatedDate": {{{created}}}, "comments": [{{{string.Join(", ", replies ?? [])}}}],
             {{{rights}}} "severity": "NORMAL", "state": "OPEN"
             {{{thread}}}}
            """;
    }

    private static string Anchor(int line, string lineType, string? fileType, string path)
    {
        var type = fileType is null ? "" : $"\"fileType\": \"{fileType}\", ";
        return $$$"""{"line": {{{line}}}, "lineType": "{{{lineType}}}", {{{type}}}"path": "{{{path}}}", "srcPath": "{{{path}}}"}""";
    }

    private static string Commented(int id, string commentAction, string comment, string? anchor = null) => $$$"""
        {"id": {{{id}}}, "createdDate": {{{T0}}}, "user": {{{Me}}}, "action": "COMMENTED", "commentAction": "{{{commentAction}}}",
         "comment": {{{comment}}}{{{(anchor is null ? "" : $", \"commentAnchor\": {anchor}")}}} }
        """;

    private static string Page(IReadOnlyList<string> values, string? next = null) => $$$"""
        {"size": {{{values.Count}}}, "limit": 100, "start": 0, "isLastPage": {{{(next is null ? "true" : "false")}}},
         "values": [{{{string.Join(", ", values)}}}]{{{(next is null ? "" : $", \"nextPageStart\": {next}")}}} }
        """;

    private static string Errors(string message) =>
        $$$"""{"errors": [{"context": null, "message": "{{{message}}}", "exceptionName": "com.atlassian.bitbucket.ServiceException"}]}""";

    private static StubReply NotFound() => StubReply.Json(Errors("Not found"), 404);

    private static StubReply Properties() => StubReply.Json(
        """{"version": "8.19.1", "buildNumber": "8019001", "buildDate": "1730000000000", "displayName": "Bitbucket"}""",
        headers: new Dictionary<string, string> { ["X-AUSERNAME"] = "Jane.Doe" });

    /// <summary>A token provider that hands out <see cref="StaleToken"/> until it is told that token was refused, then
    /// <see cref="Token"/>; any other refused token is counted as wrong (1000).</summary>
    private sealed class Refreshes(int count = 0)
    {
        private readonly Lock _lock = new();
        private int _count = count;

        public int Count
        {
            get
            {
                lock (_lock)
                    return _count;
            }
        }

        public HostingTokenProvider Provider => (rejected, _) =>
        {
            lock (_lock)
            {
                if (rejected is not null)
                    _count += rejected == StaleToken ? 1 : 1000;
                return Task.FromResult(_count > 0 ? Token : StaleToken);
            }
        };
    }

    /// <summary>A client of <c>bb.example.com</c> under <c>/bitbucket</c> asking <paramref name="refreshes"/> (by default
    /// one that already refreshed) for the token.</summary>
    private static BitbucketDCClient Client(StubHandler stub, Refreshes? refreshes = null) =>
        new((refreshes ?? new Refreshes(1)).Provider, "bb.example.com", "/bitbucket", stub.Client);

    private static System.Text.Json.Nodes.JsonObject Json(StubRequest request) => GitLabClientTests.Json(request);

    private static string[] Query(StubRequest request, string name) => BitbucketCloudClientTests.Query(request, name);

    private static void AssertFresh(StubRequest request) => Assert.Equal($"Bearer {Token}", request.Header("Authorization"));

    /// <summary>"<c>METHOD absolute-URL</c>" of a request.</summary>
    private static string Sent(StubRequest request) => $"{request.Method} {request.Url.AbsoluteUri}";

    private static DateTimeOffset Seconds(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds);

    // Token

    // The token goes only in the Authorization header, only under https://bb.example.com/bitbucket/rest/; a 401 asks
    // for it again once.
    [Fact]
    public async Task TokenOnlyUnderContextPath()
    {
        using var stub = new StubHandler(request =>
        {
            if (request.Header("Authorization") != $"Bearer {Token}")
                return StubReply.Json(Errors("Authentication failed. Please check your credentials."), 401);
            return request.Path switch
            {
                Api + "/application-properties" => Properties(),
                Api + "/users" => StubReply.Json(Page([User("Jane.Doer", "jane.doer", 103), Me])),
                "/bitbucket/rest/build-status/latest/commits/stats/" + Head => StubReply.Json(
                    """{"successful": 2, "failed": 1, "inProgress": 0, "cancelled": 0, "unknown": 0}"""),
                _ => NotFound(),
            };
        });
        var refreshes = new Refreshes();
        var client = Client(stub, refreshes);

        var me = await client.CurrentUserAsync(Ct);
        Assert.True(me is { Login: "Jane.Doe", ReviewerID: "jane.doe", Name: "User Jane.Doe", Id: 101 }, $"{me}");
        // 8.19.1 has drafts.
        Assert.True(client.Capabilities.HasFlag(HostingCapabilities.Draft));
        var runs = await client.CheckRunsAsync(Head, Repo, Ct);
        Assert.Equal(["2 successful builds", "1 failed build"], runs.Select(run => run.Name));

        Assert.Equal(1, refreshes.Count);
        var requests = stub.Requests;
        Assert.Equal(
            [
                Api + "/application-properties", Api + "/application-properties", Api + "/users",
                "/bitbucket/rest/build-status/latest/commits/stats/" + Head,
            ],
            requests.Select(request => request.Path));
        Assert.Equal(["Jane.Doe"], Query(requests[2], "filter"));
        Assert.Equal($"Bearer {StaleToken}", requests[0].Header("Authorization"));
        Assert.All(requests.Skip(1), AssertFresh);
        Assert.All(requests, request =>
        {
            Assert.StartsWith(Origin + "/bitbucket/rest/", request.Url.AbsoluteUri, StringComparison.Ordinal);
            Assert.DoesNotContain(Token, request.Url.AbsoluteUri, StringComparison.Ordinal);
            Assert.DoesNotContain(StaleToken, request.Url.AbsoluteUri, StringComparison.Ordinal);
        });
        Assert.DoesNotContain(Token, client.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(StaleToken, client.ToString(), StringComparison.Ordinal);
    }

    // A redirect is followed with the token only on the same origin and under the request's own base, context path
    // included.
    [Theory]
    [InlineData("https://bb.example.com/bitbucket/rest/api/latest/projects/PROJ/repos/repo/pull-requests/6", true)]
    [InlineData("https://bb.example.com/rest/api/latest/projects/PROJ/repos/repo/pull-requests/6", false)]
    [InlineData("https://bb.example.com/other/rest/api/latest/projects/PROJ/repos/repo/pull-requests/6", false)]
    [InlineData("https://bb.example.com/bitbucket/rest/api/latestx/projects/PROJ/repos/repo/pull-requests/6", false)]
    [InlineData("https://bb.example.com/bitbucket/rest/build-status/latest/commits/stats/abc1234", false)]
    [InlineData("https://bb.example.com/bitbucket/rest/branch-utils/latest/projects/PROJ/repos/repo/branches", false)]
    [InlineData("https://evil.example/bitbucket/rest/api/latest/projects/PROJ/repos/repo/pull-requests/6", false)]
    [InlineData("http://bb.example.com/bitbucket/rest/api/latest/projects/PROJ/repos/repo/pull-requests/6", false)]
    [InlineData("https://bb.example.com:8443/bitbucket/rest/api/latest/projects/PROJ/repos/repo/pull-requests/6", false)]
    public async Task Redirects(string target, bool isFollowed)
    {
        using var stub = new StubHandler(request => request.Path == PrPath
            ? StubReply.Redirect(target)
            : StubReply.Json(PullRequest(id: 6)));
        var client = Client(stub);

        if (isFollowed)
        {
            // Positive control: the stub redirects.
            Assert.Equal(6, (await client.PullRequestAsync(5, Repo, Ct)).Number);
            // The detail reads the repository's strategies after the pull request.
            Assert.Equal(
                [Origin + PrPath, target, Origin + RepoPath + "/settings/pull-requests"],
                stub.Requests.Select(request => request.Url.AbsoluteUri));
            // HostingHttp puts the token back on a redirect it follows.
            AssertFresh(stub.Requests[1]);
        }
        else
        {
            await Assert.ThrowsAsync<HostingError>(() => client.PullRequestAsync(5, Repo, Ct));
            // Nothing reaches the target.
            Assert.Equal([Origin + PrPath], stub.Requests.Select(request => request.Url.AbsoluteUri));
        }
    }

    // Paging moves only a numeric start on the same URL (limit=100) and stops at a page that does not move forward; a
    // nextPageStart that is not a number fails the list unsent elsewhere.
    [Fact]
    public async Task PagingKeepsTheOrigin()
    {
        using var stub = new StubHandler(request => Query(request, "start") switch
        {
            ["0"] => StubReply.Json(Page([Me], next: "100")),
            ["100"] => StubReply.Json(Page([Reviewer], next: "50")),
            _ => StubReply.Json(Page([User("late", "late", 104)])),
        });
        var users = await Client(stub).CollaboratorsAsync(Repo, Ct);

        Assert.Equal(["Jane.Doe", "rev"], users.Select(user => user.Login));
        var requests = stub.Requests;
        Assert.Equal([["0"], ["100"]], requests.Select(request => Query(request, "start")));
        Assert.All(requests, request =>
        {
            Assert.True(request.Url is { Scheme: "https", Host: "bb.example.com" }, request.Url.AbsoluteUri);
            Assert.Equal(Api + "/users", request.Path);
            Assert.Equal(["100"], Query(request, "limit"));
            Assert.Equal(["PROJ"], Query(request, "permission.1.projectKey"));
            Assert.Equal(["repo"], Query(request, "permission.1.repositorySlug"));
        });

        using var hostile = new StubHandler(_ => StubReply.Json(
            Page([Me], next: "\"https://evil.example/bitbucket/rest/api/latest/users?start=100\"")));
        await Assert.ThrowsAsync<HostingError>(() => Client(hostile).CollaboratorsAsync(Repo, Ct));
        Assert.Equal(
            [
                Origin + Api + "/users?permission.1=REPO_READ&permission.1.projectKey=PROJ"
                    + "&permission.1.repositorySlug=repo&limit=100&start=0",
            ],
            hostile.Requests.Select(request => request.Url.AbsoluteUri));
    }

    // currentUser without X-AUSERNAME (the token was not accepted) is unauthorized, and no user is looked up.
    [Fact]
    public async Task CurrentUserWithoutHeader()
    {
        using var stub = new StubHandler(_ => StubReply.Json("""{"version": "8.19.1", "displayName": "Bitbucket"}"""));
        Assert.Equal(HostingError.Unauthorized(), await Assert.ThrowsAsync<HostingError>(() => Client(stub).CurrentUserAsync(Ct)));
        Assert.Equal([Api + "/application-properties"], stub.Requests.Select(request => request.Path));
    }

    // Merge

    /// <summary>A Data Center whose pull request #5 reads at <paramref name="versions"/> in turn (the last repeats) with
    /// source <paramref name="hash"/>, and whose merge answers <paramref name="merge"/>.</summary>
    private static StubHandler MergeServer(StubReply merge, int[]? versions = null, string hash = Head)
    {
        int[] read = versions ?? [3];
        var reads = 0;
        return new StubHandler(request => (request.Method, request.Path) switch
        {
            ("GET", PrPath) => StubReply.Json(PullRequest(
                version: read[Math.Min(Interlocked.Increment(ref reads) - 1, read.Length - 1)], hash: hash)),
            ("POST", PrPath + "/merge") => merge,
            _ => NotFound(),
        });
    }

    // A merge with the head's sha POSTs merge?version=N with the version just read and the strategy id.
    [Fact]
    public async Task MergeSendsVersionAndStrategy()
    {
        using var stub = MergeServer(StubReply.Json(PullRequest(version: 4, state: "MERGED")));
        await Client(stub).MergeAsync(5, Repo, HostedMergeMethod.Merge, Head, Ct);

        var requests = stub.Requests;
        Assert.Equal(["GET", "GET", "POST"], requests.Select(request => request.Method));
        // The strategies cannot be read (404): no-ff, of mergeMethods, is sent.
        Assert.Equal(
            [PrPath, RepoPath + "/settings/pull-requests", PrPath + "/merge"], requests.Select(request => request.Path));
        Assert.Equal("version=3", GitLabClientTests.RawQuery(requests[2]));
        var body = Json(requests[2]);
        Assert.Equal(["strategyId", "version"], GitLabClientTests.Keys(body));
        Assert.Equal(3, (int?)body["version"]);
        Assert.Equal("no-ff", (string?)body["strategyId"]);
    }

    // A merge is refused as headChanged when the source moved, before Data Center is asked to merge.
    [Fact]
    public async Task MergeRefusedWhenHeadMoved()
    {
        using var stub = MergeServer(StubReply.Json("{}"));
        Assert.Equal(
            HostingError.HeadChanged(),
            await Assert.ThrowsAsync<HostingError>(() => Client(stub).MergeAsync(5, Repo, HostedMergeMethod.Merge, "fff000fff000", Ct)));
        // No POST sent.
        Assert.Equal(["GET"], stub.Requests.Select(request => request.Method));
    }

    public static TheoryData<int[], HostingError> Conflicts => new()
    {
        { [3, 4], HostingError.HeadChanged() },
        { [3, 3], HostingError.ValidationFailed("The pull request has conflicts and cannot be merged.") },
    };

    // A 409 from the merge reads the pull request again: a new version is headChanged, the same one validationFailed
    // with Data Center's message.
    [Theory]
    [MemberData(nameof(Conflicts))]
    public async Task MergeConflict(int[] versions, HostingError expected)
    {
        var message = versions[1] == versions[0]
            ? "The pull request has conflicts and cannot be merged."
            : "You are attempting to modify a pull request based on out-of-date information.";
        using var stub = MergeServer(StubReply.Json(Errors(message), 409), versions);
        Assert.Equal(
            expected,
            await Assert.ThrowsAsync<HostingError>(() => Client(stub).MergeAsync(5, Repo, HostedMergeMethod.Merge, Head, Ct)));
        Assert.Equal(["GET", "GET", "POST", "GET"], stub.Requests.Select(request => request.Method));
    }

    // Threads

    /// <summary>A pull request's activities, newest first: root 10 (inline, removed line, resolved) with reply 11 added
    /// then edited, root 20 (inline, old file's context line), root 30 (inline, added line), general root 40 with reply
    /// 41 and its reply 42 (also as a REPLIED entry), and RESCOPED, APPROVED and MERGED entries.</summary>
    private static string Activities()
    {
        var reply11 = Comment(11, "Agreed", T0 + 60_000, editable: false);
        var anchor10 = Anchor(12, "REMOVED", null, "src/app.swift");
        var reply42 = Comment(42, "Third", T0 + 360_000);
        var reply41 = Comment(41, "Second", T0 + 300_000, replies: [reply42]);
        var rescoped = $$$"""
            {"id": 9008, "createdDate": {{{T0 + 400_000}}}, "user": {{{Me}}}, "action": "RESCOPED",
             "fromHash": "{{{Head}}}", "previousFromHash": "1111111111111111111111111111111111111111",
             "previousToHash": "0011223344aa0011223344aa0011223344aa0011",
             "toHash": "0011223344aa0011223344aa0011223344aa0011",
             "added": {"commits": [{"id": "{{{Head}}}", "displayId": "abc123d", "message": "Fix"}], "total": 1},
             "removed": {"commits": [], "total": 0} }
            """;
        return Page(
        [
            $$$"""{"id": 9009, "createdDate": {{{T0 + 500_000}}}, "user": {{{Me}}}, "action": "MERGED"}""",
            rescoped,
            Commented(9007, "EDITED", Comment(10, "Edited text", T0, version: 1, replies: [reply11], resolved: true), anchor10),
            $$$"""{"id": 9006, "createdDate": {{{T0 + 380_000}}}, "user": {{{Reviewer}}}, "action": "APPROVED"}""",
            Commented(9005, "REPLIED", reply41),
            Commented(9004, "ADDED", Comment(40, "General", T0 + 240_000, replies: [reply41], resolved: false)),
            Commented(
                9003, "ADDED", Comment(30, "New line", T0 + 180_000, resolved: false), Anchor(4, "ADDED", "TO", "README.md")),
            Commented(
                9002, "ADDED", Comment(20, "Old context", T0 + 120_000, resolved: false),
                Anchor(7, "CONTEXT", "FROM", "src/old.swift")),
            Commented(9001, "ADDED", Comment(10, "Old text", T0, replies: [reply11], resolved: true), anchor10),
        ]);
    }

    // Activities map into threads: anchored roots become review threads (side from fileType/lineType, resolved from
    // threadResolved), a general root keeps its replies' direct parents, other actions add nothing, and an edited root
    // is kept once at its highest version.
    [Fact]
    public async Task ActivitiesIntoThreads()
    {
        using var stub = new StubHandler(request => request.Path == PrPath + "/activities"
            ? StubReply.Json(Activities())
            : NotFound());
        var client = Client(stub);

        var inline = await client.ReviewCommentsAsync(5, Repo, Ct);
        Assert.Equal([10, 11, 20, 30], inline.Select(comment => comment.Id));
        Assert.Equal([null, 10, null, null], inline.Select(comment => comment.InReplyToID));
        Assert.Equal(["src/app.swift", "src/app.swift", "src/old.swift", "README.md"], inline.Select(comment => comment.Path));
        Assert.Equal([12, 12, 7, 4], inline.Select(comment => comment.Line));
        Assert.Equal(["LEFT", "LEFT", "LEFT", "RIGHT"], inline.Select(comment => comment.Side));
        Assert.Equal(["Edited text", "Agreed", "Old context", "New line"], inline.Select(comment => comment.Body));
        Assert.Equal(["1", "0", "0", "0"], inline.Select(comment => comment.HostKey));
        Assert.Equal([true, false, true, true], inline.Select(comment => comment.ViewerCanEdit));
        Assert.Equal(Seconds(1_762_077_600), inline[0].CreatedAt);
        Assert.Equal("Jane.Doe", inline[0].User?.Login);

        var states = await client.ReviewThreadStatesAsync(5, Repo, Ct);
        Assert.Equal(["10", "20", "30"], states.Select(state => state.Id));
        Assert.Equal([true, false, false], states.Select(state => state.IsResolved));
        Assert.Equal([10, 20, 30], states.Select(state => state.RootCommentID));

        var general = await client.CommentsAsync(new HostedItem.PullRequest(5), Repo, Ct);
        Assert.Equal([40, 41, 42], general.Select(comment => comment.Id));
        Assert.Equal([null, 40, 41], general.Select(comment => comment.ParentID));
        Assert.Equal(["General", "Second", "Third"], general.Select(comment => comment.Body));
        Assert.Equal([true, null, null], general.Select(comment => comment.Resolvable));
        Assert.Equal([false, null, null], general.Select(comment => comment.Resolved));

        var activityRequests = stub.Requests.Where(request => request.Path == PrPath + "/activities").ToList();
        Assert.Equal(3, activityRequests.Count);
        Assert.All(activityRequests, request =>
        {
            Assert.Equal(["100"], Query(request, "limit"));
            Assert.Equal(["0"], Query(request, "start"));
        });
    }

    // Nested general replies keep their own rights from permittedOperations (absent is false) and their own version as
    // hostKey, which an edit sends.
    [Fact]
    public async Task NestedRepliesRightsAndVersions()
    {
        var reply52 = Comment(52, "Third", T0 + 120_000, version: 4, editable: null);
        var reply51 = Comment(51, "Second", T0 + 60_000, version: 1, replies: [reply52], editable: false);
        var root = Comment(50, "General", T0, version: 3, replies: [reply51], resolved: false, editable: true, deletable: false);
        using var stub = new StubHandler(request => (request.Method, request.Path) switch
        {
            ("GET", PrPath + "/activities") => StubReply.Json(Page([Commented(9001, "ADDED", root)])),
            ("PUT", PrPath + "/comments/52") => StubReply.Json(Comment(52, "new", T0, version: 5)),
            _ => NotFound(),
        });
        var client = Client(stub);

        var general = await client.CommentsAsync(new HostedItem.PullRequest(5), Repo, Ct);
        Assert.Equal([50, 51, 52], general.Select(comment => comment.Id));
        Assert.Equal(["3", "1", "4"], general.Select(comment => comment.HostKey));
        Assert.Equal([true, false, false], general.Select(comment => comment.ViewerCanEdit));
        Assert.Equal([false, false, false], general.Select(comment => comment.ViewerCanDelete));

        var last = general[^1];
        await client.EditCommentAsync(
            new HostedCommentRef(HostedCommentKind.General, last.Id, last.HostKey), new HostedItem.PullRequest(5), Repo, "new", Ct);
        var put = stub.Requests[^1];
        Assert.True(put.Method == "PUT" && put.Path == PrPath + "/comments/52", Sent(put));
        GitLabClientTests.AssertJson("""{"version": 4, "text": "new"}""", Json(put));
    }

    // Writes

    // Comment interactions send the documented method, path, query and body; Data Center's 409 messages come back; an
    // issue, a review ref on a general write, a ref without its version, a range and a line missing on its side are
    // refused unsent; no reactions.
    [Fact]
    public async Task CommentInteractions()
    {
        const string stale = "You are attempting to modify a comment based on out-of-date information.";
        const string hasReplies = "The comment has replies";
        const string comments = PrPath + "/comments";
        using var stub = new StubHandler(request =>
        {
            var body = Json(request);
            switch (request.Method, request.Path)
            {
                case ("GET", comments + "/40"):
                    return StubReply.Json(Comment(40, "General", T0, version: 3));
                case ("PUT", comments + "/41"):
                    return StubReply.Json(Errors(stale), 409);
                case ("GET", PrPath):
                    return StubReply.Json(PullRequest(version: 3));
                case ("PUT", PrPath):
                    return StubReply.Json(PullRequest(version: 4));
                case ("PUT", var path):
                {
                    var id = int.Parse(path.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture);
                    return StubReply.Json(Comment(id, "new", T0, version: 8, resolved: (bool?)body["threadResolved"]));
                }

                case ("DELETE", comments + "/42"):
                    return StubReply.Json(Errors(hasReplies), 409);
                case ("DELETE", _):
                    return StubReply.Json("", 204);
                case ("POST", comments):
                {
                    var created = Comment(90, (string?)body["text"] ?? "", T0);
                    return StubReply.Json(
                        body["anchor"] is { } anchor
                            ? created.Replace("\"severity\"", $"\"anchor\": {anchor.ToJsonString()}, \"severity\"", StringComparison.Ordinal)
                            : created,
                        201);
                }

                default:
                    return NotFound();
            }
        });
        var client = Client(stub);
        IHostingProvider provider = client;
        var pr = new HostedItem.PullRequest(5);
        var root = new HostedCommentRef(HostedCommentKind.General, 40, "7");
        var inlineRef = new HostedCommentRef(HostedCommentKind.Review, 80, "1");
        async Task<HostedReviewComment> Inline(HostedInlinePosition position)
        {
            var created = await client.CreateInlineCommentAsync(position, 5, Repo, "hi", Ct);
            Assert.True(created is { Id: 90, Path: "a.swift", InReplyToID: null }, $"{created}");
            Assert.True(created is { HostKey: "0", ViewerCanEdit: true, ViewerCanDelete: true }, $"{created}");
            return created;
        }

        (string[] Requests, string? Body, Func<Task> Run)[] rows =
        [
            (["POST " + comments], """{"text": "hi", "parent": {"id": 41}}""", async () =>
            {
                var reply = await client.ReplyAsync(new HostedCommentRef(HostedCommentKind.General, 41, "2"), pr, Repo, "hi", Ct);
                Assert.True(reply is { Id: 90, ParentID: 41, Body: "hi", HostKey: "0" }, $"{reply}");
                Assert.True(reply is { ViewerCanEdit: true, ViewerCanDelete: true }, $"{reply}");
            }),
            (["GET " + comments + "/40", "PUT " + comments + "/40"], """{"version": 3, "threadResolved": true}""", async () =>
                Assert.True(await client.SetGeneralThreadAsync(root, pr, Repo, true, Ct))),
            (["PUT " + comments + "/40"], """{"version": 7, "text": "new"}""", () => client.EditCommentAsync(root, pr, Repo, "new", Ct)),
            (["PUT " + comments + "/80"], """{"version": 1, "text": "new"}""", () => client.EditCommentAsync(inlineRef, pr, Repo, "new", Ct)),
            (["PUT " + comments + "/41"], """{"version": 2, "text": "new"}""", async () => Assert.Equal(
                HostingError.ValidationFailed(stale + " Reload the pull request."),
                await Assert.ThrowsAsync<HostingError>(() => client.EditCommentAsync(
                    new HostedCommentRef(HostedCommentKind.General, 41, "2"), pr, Repo, "new", Ct)))),
            // The description: read first, then its version, title and reviewers sent back with the new text (the
            // answer's version 4 is not kept: a later write reads the pull request again).
            (["GET " + PrPath, "PUT " + PrPath],
             """{"version": 3, "title": "Add feature", "description": "new", "reviewers": [{"user": {"name": "rev"}}]}""",
             () => client.EditDescriptionAsync(pr, Repo, "new", Ct)),
            (["DELETE " + comments + "/40?version=7"], null, () => client.DeleteCommentAsync(root, pr, Repo, Ct)),
            (["DELETE " + comments + "/42?version=0"], null, async () => Assert.Equal(
                HostingError.ValidationFailed(hasReplies),
                await Assert.ThrowsAsync<HostingError>(() => client.DeleteCommentAsync(
                    new HostedCommentRef(HostedCommentKind.General, 42, "0"), pr, Repo, Ct)))),
            (["POST " + comments],
             """{"text": "hi", "anchor": {"path": "a.swift", "line": 12, "lineType": "ADDED", "fileType": "TO", "diffType": "EFFECTIVE"}}""",
             async () =>
             {
                 var created = await Inline(new("a.swift", null, 12, HostedLineKind.Added, Head));
                 Assert.True(created is { Side: "RIGHT", Line: 12 }, $"{created}");
             }),
            (["POST " + comments],
             """{"text": "hi", "anchor": {"path": "a.swift", "srcPath": "old.swift", "line": 14, "lineType": "CONTEXT", "fileType": "TO", "diffType": "EFFECTIVE"}}""",
             async () =>
             {
                 var created = await Inline(new("a.swift", 10, 14, HostedLineKind.Context, Head, OldPath: "old.swift"));
                 Assert.True(created is { Side: "RIGHT", Line: 14 }, $"{created}");
             }),
            (["POST " + comments],
             """{"text": "hi", "anchor": {"path": "a.swift", "line": 8, "lineType": "REMOVED", "fileType": "FROM", "diffType": "EFFECTIVE"}}""",
             async () =>
             {
                 var created = await Inline(new("a.swift", 8, null, HostedLineKind.Removed, Head, OldPath: "a.swift"));
                 Assert.True(created is { Side: "LEFT", Line: 8 }, $"{created}");
             }),
        ];

        foreach (var (row, index) in rows.Select((row, index) => (row, index)))
        {
            var before = stub.Requests.Count;
            await row.Run();
            var sent = stub.Requests.Skip(before).ToList();
            Assert.Equal(
                row.Requests.Select(request =>
                {
                    var parts = request.Split(' ', 2);
                    return $"{parts[0]} {Origin}{parts[1]}";
                }),
                sent.Select(Sent));
            var request = sent[^1];
            Assert.True(request.Header("Authorization") == $"Bearer {Token}", $"row {index}");
            if (row.Body is null)
            {
                Assert.True(request.Body is null or { Length: 0 }, $"row {index}");
                continue;
            }

            GitLabClientTests.AssertJson(row.Body, Json(request), $"row {index}:");
        }

        var issue = new HostedItem.Issue(3);
        (string Name, Func<Task> Run)[] refusals =
        [
            ("issue reply", () => client.ReplyAsync(root, issue, Repo, "hi", Ct)),
            ("issue edit", () => client.EditCommentAsync(root, issue, Repo, "x", Ct)),
            ("issue description", () => client.EditDescriptionAsync(issue, Repo, "x", Ct)),
            ("review ref reply", () => client.ReplyAsync(inlineRef, pr, Repo, "hi", Ct)),
            ("review ref resolve", () => client.SetGeneralThreadAsync(inlineRef, pr, Repo, true, Ct)),
            ("edit without a version", () => client.EditCommentAsync(new HostedCommentRef(HostedCommentKind.General, 40), pr, Repo, "x", Ct)),
            ("delete without a version", () => client.DeleteCommentAsync(new HostedCommentRef(HostedCommentKind.General, 40), pr, Repo, Ct)),
            ("removed without its old line", () => client.CreateInlineCommentAsync(
                new("a.swift", null, 4, HostedLineKind.Removed, Head), 5, Repo, "hi", Ct)),
            ("a range", () => client.CreateInlineCommentAsync(
                new("a.swift", null, 4, HostedLineKind.Added, Head, StartNewLine: 2), 5, Repo, "hi", Ct)),
            ("a reaction", () => provider.AddReactionAsync("+1", root, pr, Repo, Ct)),
        ];
        var sentBefore = stub.Requests.Count;
        foreach (var (name, run) in refusals)
            Assert.True(await Record.ExceptionAsync(run) is HostingError, name);
        // A refusal sends nothing.
        Assert.Equal(sentBefore, stub.Requests.Count);
        const HostingCapabilities capabilities = HostingCapabilities.GeneralReplies | HostingCapabilities.ResolveGeneralThreads
            | HostingCapabilities.EditComments | HostingCapabilities.DeleteComments | HostingCapabilities.NewInlineComments;
        Assert.Equal(capabilities, client.Capabilities & capabilities);
        Assert.Equal(
            HostingCapabilities.None,
            client.Capabilities & (HostingCapabilities.Reactions | HostingCapabilities.ItemReactions | HostingCapabilities.MultiLineInlineComments));
        Assert.Empty(provider.ReactionKinds);
    }

    // Comment POSTs the text alone and reply the text with the root as parent, each mapped from Data Center's answer.
    [Fact]
    public async Task CommentAndReply()
    {
        using var stub = new StubHandler(request =>
        {
            if (request.Method != "POST" || request.Path != PrPath + "/comments")
                return NotFound();
            var body = Json(request);
            var parent = (long?)body["parent"]?["id"];
            return StubReply.Json(Comment(parent is null ? 77 : 78, (string?)body["text"] ?? "", T0), 201);
        });
        var client = Client(stub);

        var comment = await client.CommentAsync(new HostedItem.PullRequest(5), Repo, "Looks good", Ct);
        Assert.True(comment is { Id: 77, Body: "Looks good", ParentID: null, HostKey: "0" }, $"{comment}");
        Assert.Equal("Jane.Doe", comment.User?.Login);
        Assert.True(comment is { ViewerCanEdit: true, ViewerCanDelete: true }, $"{comment}");
        Assert.Equal(Seconds(1_762_077_600), comment.CreatedAt);
        var first = Json(stub.Requests[0]);
        Assert.Equal(["text"], GitLabClientTests.Keys(first));
        Assert.Equal("Looks good", (string?)first["text"]);

        var reply = await client.ReplyAsync(new HostedThreadRef(10), 5, Repo, "Done", Ct);
        Assert.True(reply is { Id: 78, InReplyToID: 10, Body: "Done", HostKey: "0" }, $"{reply}");
        Assert.True(reply is { ViewerCanEdit: true, ViewerCanDelete: true } && reply.User?.Login == "Jane.Doe", $"{reply}");
        var second = Json(stub.Requests[1]);
        Assert.Equal(10, (long?)second["parent"]?["id"]);
        Assert.Equal("Done", (string?)second["text"]);
        Assert.Equal(["POST", "POST"], stub.Requests.Select(request => request.Method));
    }

    /// <summary>A Data Center for a review by the token's user (slug <c>jane.doe</c>): its status write answers
    /// <paramref name="status"/>.</summary>
    private static StubHandler ReviewServer(StubReply status) => new(request => (request.Method, request.Path) switch
    {
        ("GET", Api + "/application-properties") => Properties(),
        ("GET", Api + "/users") => StubReply.Json(Page([Me])),
        ("GET", PrPath) => StubReply.Json(PullRequest()),
        ("PUT", PrPath + "/participants/jane.doe") => status,
        ("POST", PrPath + "/comments") => StubReply.Json(Comment(79, "Fix it", T0), 201),
        _ => NotFound(),
    });

    // Requesting changes PUTs NEEDS_WORK with the head as lastReviewedCommit to participants/<slug> (no query), then
    // posts the body.
    [Fact]
    public async Task RequestChanges()
    {
        using var stub = ReviewServer(StubReply.Json($$$"""
            {"user": {{{Me}}}, "role": "PARTICIPANT", "approved": false, "status": "NEEDS_WORK",
             "lastReviewedCommit": "{{{Head}}}"}
            """));
        var review = await Client(stub).ReviewAsync(5, Repo, HostedReviewEvent.RequestChanges, "Fix it", Ct);

        Assert.True(review is { State: "CHANGES_REQUESTED", Body: "Fix it" } && review.User?.Login == "Jane.Doe", $"{review}");
        var requests = stub.Requests;
        Assert.Equal(["GET", "GET", "GET", "PUT", "POST"], requests.Select(request => request.Method));
        Assert.Equal(
            [Api + "/application-properties", Api + "/users", PrPath, PrPath + "/participants/jane.doe", PrPath + "/comments"],
            requests.Select(request => request.Path));
        Assert.Null(GitLabClientTests.RawQuery(requests[3]));
        var status = Json(requests[3]);
        Assert.Equal(["lastReviewedCommit", "status"], GitLabClientTests.Keys(status));
        Assert.Equal("NEEDS_WORK", (string?)status["status"]);
        Assert.Equal(Head, (string?)status["lastReviewedCommit"]);
        var comment = Json(requests[4]);
        Assert.Equal("Fix it", (string?)comment["text"]);
        Assert.Null(comment["parent"]);
    }

    // A refused review status (400) is validationFailed with Data Center's message, and the body is never posted.
    [Fact]
    public async Task RefusedReviewPostsNothing()
    {
        const string message = "You cannot approve your own pull request.";
        using var stub = ReviewServer(StubReply.Json(Errors(message), 400));
        Assert.Equal(
            HostingError.ValidationFailed(message),
            await Assert.ThrowsAsync<HostingError>(() => Client(stub).ReviewAsync(5, Repo, HostedReviewEvent.Approve, "LGTM", Ct)));
        var put = stub.Requests.FirstOrDefault(request => request.Method == "PUT");
        Assert.NotNull(put);
        Assert.Equal(PrPath + "/participants/jane.doe", put.Path);
        Assert.Null(GitLabClientTests.RawQuery(put));
        Assert.Equal("APPROVED", (string?)Json(put)["status"]);
        // No stray comment.
        Assert.DoesNotContain(stub.Requests, request => request.Path.EndsWith("/comments", StringComparison.Ordinal));
    }

    // Resolving a thread PUTs the root's current version with threadResolved; a 409 is validationFailed with Data
    // Center's message.
    [Fact]
    public async Task ResolveThreadConflict()
    {
        const string message = "You are attempting to modify a comment based on out-of-date information.";
        const string commentPath = PrPath + "/comments/10";
        using var stub = new StubHandler(request => (request.Method, request.Path) switch
        {
            ("GET", PrPath + "/activities") => StubReply.Json(Activities()),
            ("GET", commentPath) => StubReply.Json(Comment(10, "Edited text", T0, version: 2)),
            ("PUT", commentPath) => StubReply.Json(Errors(message), 409),
            _ => NotFound(),
        });
        var client = Client(stub);
        var state = (await client.ReviewThreadStatesAsync(5, Repo, Ct)).First(state => state.Id == "10");

        Assert.Equal(
            HostingError.ValidationFailed(message),
            await Assert.ThrowsAsync<HostingError>(() => client.SetReviewThreadAsync(state, false, Ct)));
        var requests = stub.Requests;
        Assert.Equal(["GET", "GET", "PUT"], requests.Select(request => request.Method));
        Assert.Equal([PrPath + "/activities", commentPath, commentPath], requests.Select(request => request.Path));
        var body = Json(requests[2]);
        Assert.Equal(["threadResolved", "version"], GitLabClientTests.Keys(body));
        Assert.Equal(2, (int?)body["version"]);
        Assert.False((bool?)body["threadResolved"]);
    }

    // Reopening and declining POST with the version just read, as ?version=N and in the body.
    [Theory]
    [InlineData(true, "reopen")]
    [InlineData(false, "decline")]
    public async Task ReopenAndDecline(bool open, string action)
    {
        using var stub = new StubHandler(request => (request.Method, request.Path) switch
        {
            ("GET", PrPath) => StubReply.Json(PullRequest(version: 7, state: open ? "DECLINED" : "OPEN")),
            ("POST", _) when request.Path == PrPath + "/" + action => StubReply.Json(PullRequest(version: 8)),
            _ => NotFound(),
        });
        await Client(stub).SetOpenAsync(open, new HostedItem.PullRequest(5), Repo, Ct);

        var requests = stub.Requests;
        Assert.Equal(["GET", "POST"], requests.Select(request => request.Method));
        Assert.Equal(PrPath + "/" + action, requests[^1].Path);
        Assert.Equal("version=7", GitLabClientTests.RawQuery(requests[^1]));
        var body = Json(requests[^1]);
        Assert.Equal(["version"], GitLabClientTests.Keys(body));
        Assert.Equal(7, (int?)body["version"]);
    }

    // Page data

    // Activities that are not comments map into history entries: approved, requested changes (REVIEWED), a rescope's
    // added and removed commits each with their list, merged, and an unknown action in its own words; comments add
    // none.
    [Fact]
    public async Task TimelineFromActivities()
    {
        const string other = "1111111111111111111111111111111111111111";
        var rescoped = $$$"""
            {"id": 9103, "createdDate": {{{T0 + 200_000}}}, "user": {{{Me}}}, "action": "RESCOPED",
             "fromHash": "{{{Head}}}", "previousFromHash": "{{{other}}}",
             "added": {"commits": [{"id": "{{{Head}}}", "displayId": "abc123d", "message": "Fix <b>\nbody"},
                                   {"id": "2222222222222222222222222222222222222222", "displayId": "2222222",
                                    "message": "Two"}], "total": 2},
             "removed": {"commits": [{"id": "{{{other}}}", "displayId": "1111111", "message": "Old"}], "total": 1} }
            """;
        using var stub = new StubHandler(request => request.Path != PrPath + "/activities"
            ? NotFound()
            : StubReply.Json(Page(
            [
                $$$"""{"id": 9106, "createdDate": {{{T0 + 500_000}}}, "user": {{{Me}}}, "action": "AUTO_MERGE_REQUESTED"}""",
                $$$"""{"id": 9105, "createdDate": {{{T0 + 400_000}}}, "user": {{{Me}}}, "action": "MERGED"}""",
                $$$"""{"id": 9104, "createdDate": {{{T0 + 300_000}}}, "user": {{{Reviewer}}}, "action": "REVIEWED"}""",
                rescoped,
                Commented(9102, "ADDED", Comment(40, "General", T0 + 100_000)),
                $$$"""{"id": 9101, "createdDate": {{{T0}}}, "user": {{{Reviewer}}}, "action": "APPROVED"}""",
            ])));
        var client = Client(stub);
        Assert.True(client.Capabilities.HasFlag(HostingCapabilities.TimelineEvents));

        var events = await client.TimelineEventsAsync(new HostedItem.PullRequest(5), Repo, Ct);
        Assert.Equal(
            ["activity-9106", "activity-9105", "activity-9104", "activity-9103-added", "activity-9103-removed", "activity-9101"],
            events.Select(entry => entry.Id));
        Assert.Equal(
            ["auto merge requested", "merged", "requested changes", "added 2 commits", "removed 1 commit", "approved"],
            events.Select(entry => entry.Text));
        Assert.Equal(
            ["auto_merge_requested", "merged", "changes_requested", "commit", "commit", "approved"],
            events.Select(entry => entry.Action));
        Assert.Equal(["Jane.Doe", "Jane.Doe", "rev", "Jane.Doe", "Jane.Doe", "rev"], events.Select(entry => entry.Actor?.Login));
        Assert.Equal(Seconds(1_762_077_600), events[^1].CreatedAt);
        Assert.Equal("<p>auto merge requested</p>", events[0].TextHTML);
        const string commitPage = "https://bb.example.com/bitbucket/projects/PROJ/repos/repo/commits/";
        Assert.Equal(
            $"<p><a href=\"{commitPage}{Head}\">abc123d</a> Fix &lt;b&gt;</p>"
                + $"<p><a href=\"{commitPage}2222222222222222222222222222222222222222\">2222222</a> Two</p>",
            events[3].DetailHTML);
        // A removed commit has no link.
        Assert.Equal("<p>1111111 Old</p>", events[4].DetailHTML);
        Assert.All(events, entry => Assert.True(entry.DetailHTML is null || entry.Action == "commit", entry.Id));
        Assert.Equal(events.Count, events.Select(entry => entry.Id).Distinct().Count());
        await Assert.ThrowsAsync<HostingError>(() => client.TimelineEventsAsync(new HostedItem.Issue(5), Repo, Ct));
    }

    // Tasks are blocker comments: read oldest first (open and resolved, on a comment or not), created by POST
    // blocker-comments {text}, resolved and reopened by PUT {version, state} with the version just read, deleted with
    // ?version=N; a 409 is validationFailed with Data Center's message.
    [Fact]
    public async Task TasksAsBlockerComments()
    {
        const string blockers = PrPath + "/blocker-comments";
        const string stale = "You are attempting to modify a comment based on out-of-date information.";
        var late = $$$"""
            {"id": 61, "version": 2, "text": "Add tests", "author": {{{Reviewer}}}, "createdDate": {{{T0 + 60_000}}},
             "severity": "BLOCKER", "state": "RESOLVED", "parent": {"id": 40}, "resolvedDate": {{{T0 + 120_000}}},
             "resolver": {{{Me}}} }
            """;
        var early = $$$"""
            {"id": 60, "version": 0, "text": "Fix docs", "author": {{{Me}}}, "createdDate": {{{T0}}},
             "severity": "BLOCKER", "state": "OPEN"}
            """;
        using var stub = new StubHandler(request =>
        {
            switch (request.Method, request.Path)
            {
                case ("GET", blockers):
                    return StubReply.Json(Page([late, early]));
                case ("GET", blockers + "/61"):
                    return StubReply.Json(late);
                case ("GET", blockers + "/62"):
                    return StubReply.Json("""{"id": 62, "version": 5, "text": "x", "severity": "BLOCKER", "state": "OPEN"}""");
                case ("PUT", blockers + "/62"):
                    return StubReply.Json(Errors(stale), 409);
                case ("PUT", blockers + "/61"):
                {
                    var state = (string?)Json(request)["state"] ?? "";
                    return StubReply.Json(late.Replace("\"RESOLVED\"", $"\"{state}\"", StringComparison.Ordinal));
                }

                case ("POST", blockers):
                {
                    var text = (string?)Json(request)["text"] ?? "";
                    return StubReply.Json(
                        $$$"""
                        {"id": 63, "version": 0, "text": "{{{text}}}", "author": {{{Me}}}, "createdDate": {{{T0}}},
                         "severity": "BLOCKER", "state": "OPEN"}
                        """,
                        201);
                }

                case ("DELETE", blockers + "/61"):
                    return StubReply.Json("", 204);
                default:
                    return NotFound();
            }
        });
        var client = Client(stub);
        Assert.True(client.Capabilities.HasFlag(HostingCapabilities.Tasks));

        var tasks = await client.TasksAsync(5, Repo, Ct);
        Assert.Equal([60, 61], tasks.Select(task => task.Id));
        Assert.Equal(["Fix docs", "Add tests"], tasks.Select(task => task.Body));
        Assert.Equal([false, true], tasks.Select(task => task.IsResolved));
        Assert.Equal([null, 40], tasks.Select(task => task.CommentID));
        Assert.Equal(["Jane.Doe", "rev"], tasks.Select(task => task.Creator?.Login));
        Assert.Equal("Jane.Doe", tasks[1].ResolvedBy?.Login);
        Assert.Equal(Seconds(1_762_077_720), tasks[1].ResolvedAt);
        Assert.True(tasks[0] is { ResolvedAt: null, ResolvedBy: null }, $"{tasks[0]}");

        var created = await client.CreateTaskAsync(5, Repo, "Ship it", Ct);
        Assert.True(created is { Id: 63, Body: "Ship it", IsResolved: false, CommentID: null }, $"{created}");
        await client.SetTaskAsync(61, true, 5, Repo, Ct);
        await client.SetTaskAsync(61, false, 5, Repo, Ct);
        await client.DeleteTaskAsync(61, 5, Repo, Ct);
        Assert.Equal(
            HostingError.ValidationFailed(stale),
            await Assert.ThrowsAsync<HostingError>(() => client.SetTaskAsync(62, true, 5, Repo, Ct)));

        var writes = stub.Requests.Skip(1).ToList();
        Assert.Equal(
            [
                $"POST {Origin}{blockers}",
                $"GET {Origin}{blockers}/61", $"PUT {Origin}{blockers}/61",
                $"GET {Origin}{blockers}/61", $"PUT {Origin}{blockers}/61",
                $"GET {Origin}{blockers}/61", $"DELETE {Origin}{blockers}/61?version=2",
                $"GET {Origin}{blockers}/62", $"PUT {Origin}{blockers}/62",
            ],
            writes.Select(Sent));
        GitLabClientTests.AssertJson("""{"text": "Ship it"}""", Json(writes[0]));
        GitLabClientTests.AssertJson("""{"version": 2, "state": "RESOLVED"}""", Json(writes[2]));
        GitLabClientTests.AssertJson("""{"version": 2, "state": "OPEN"}""", Json(writes[4]));
        Assert.True(writes[6].Body is null or { Length: 0 });
        GitLabClientTests.AssertJson("""{"version": 5, "state": "RESOLVED"}""", Json(writes[8]));
        Assert.All(stub.Requests, AssertFresh);
    }

    // Merge checks: one failing, blocking check per veto (its summary) and Conflicts when conflicted; a pull request
    // that is not open (409) has none.
    [Fact]
    public async Task MergeChecksFromVetoes()
    {
        using var stub = new StubHandler(request => request.Path switch
        {
            PrPath + "/merge" => StubReply.Json("""
                {"canMerge": false, "conflicted": true, "outcome": "CONFLICTED", "vetoes": [
                 {"summaryMessage": "Not all required builds are successful yet", "detailedMessage": "1 of 2"},
                 {"summaryMessage": "Requires approvals", "detailedMessage": "You need 2 approvals"}]}
                """),
            Api + "/projects/PROJ/repos/repo/pull-requests/6/merge" => StubReply.Json(Errors("The pull request is not open"), 409),
            _ => NotFound(),
        });
        var client = Client(stub);
        Assert.True(client.Capabilities.HasFlag(HostingCapabilities.MergeChecks));

        var checks = await client.MergeChecksAsync(5, Repo, Ct);
        Assert.Equal(
            [
                new HostedMergeCheck("Not all required builds are successful yet", "FAILED", Required: true, Blocking: true),
                new HostedMergeCheck("Requires approvals", "FAILED", Required: true, Blocking: true),
                new HostedMergeCheck("Conflicts", "FAILED", Required: true, Blocking: true),
            ],
            checks);
        Assert.Empty(await client.MergeChecksAsync(6, Repo, Ct));
        Assert.Equal(["GET", "GET"], stub.Requests.Select(request => request.Method));
    }

    /// <summary>A Data Center whose pull request #5 is from <paramref name="source"/> (the destination by default),
    /// whose settings answer <paramref name="settings"/>, whose merge answers 200 and whose branch delete answers
    /// <paramref name="delete"/>.</summary>
    private static StubHandler StrategyServer(
        StubReply settings, (string Key, string Slug)? source = null, StubReply? delete = null) =>
        new(request => (request.Method, request.Path) switch
        {
            ("GET", PrPath) => StubReply.Json(PullRequest(source: source)),
            ("GET", RepoPath + "/settings/pull-requests") => settings,
            ("POST", PrPath + "/merge") => StubReply.Json(PullRequest(version: 4, state: "MERGED")),
            ("DELETE", _) => delete ?? StubReply.Json("", 204),
            _ => NotFound(),
        });

    /// <summary>Settings with <c>no-ff</c>, <c>squash</c>, <c>ff-only</c> and an id Histq does not know enabled,
    /// <c>rebase-no-ff</c> not, and <paramref name="id"/> the default.</summary>
    private static StubReply Settings(string id = "squash") => StubReply.Json($$$"""
        {"mergeConfig": {"type": "REPOSITORY", "defaultStrategy": {"id": "{{{id}}}", "name": "Default"},
         "strategies": [
          {"id": "no-ff", "name": "Merge commit", "enabled": true},
          {"id": "squash", "name": "Squash", "enabled": true},
          {"id": "custom-x", "name": "Custom", "enabled": true},
          {"id": "rebase-no-ff", "name": "Rebase, merge", "enabled": false},
          {"id": "ff-only", "name": "Fast-forward only", "enabled": true}]},
         "requiredApprovers": 0}
        """);

    public static TheoryData<int, string, HostedMergeMethod[]?, HostedMergeMethod?> DetailStrategies => new()
    {
        { 200, "squash", [HostedMergeMethod.Merge, HostedMergeMethod.Squash, HostedMergeMethod.FastForward], HostedMergeMethod.Squash },
        { 200, "rebase-no-ff", [HostedMergeMethod.Merge, HostedMergeMethod.Squash, HostedMergeMethod.FastForward], null },
        { 403, "squash", null, null },
    };

    // The detail's allowed merge methods are the repository's enabled strategies in Data Center's order (an unknown id
    // dropped) with its default; settings Histq cannot read (403) leave both null and the detail still loads.
    [Theory]
    [MemberData(nameof(DetailStrategies))]
    public async Task MergeStrategiesOfTheDetail(
        int status, string defaultID, HostedMergeMethod[]? allowed, HostedMergeMethod? preferred)
    {
        var settings = status == 200
            ? Settings(defaultID)
            : StubReply.Json(Errors("You are not permitted to access this resource"), status);
        using var stub = StrategyServer(settings);
        var pull = await Client(stub).PullRequestAsync(5, Repo, Ct);

        Assert.True(pull is { Number: 5, Title: "Add feature" }, $"{pull}");
        Assert.Equal(allowed, pull.AllowedMergeMethods?.ToArray());
        Assert.Equal(preferred, pull.DefaultMergeMethod);
        Assert.Equal([PrPath, RepoPath + "/settings/pull-requests"], stub.Requests.Select(request => request.Path));
    }

    // A merge sends the method's strategy id when the repository enables it (ff-only for fastForward); a method it does
    // not enable, or one outside mergeMethods when the strategies cannot be read, is refused unsent.
    [Theory]
    [InlineData(HostedMergeMethod.FastForward, true, "ff-only")]
    [InlineData(HostedMergeMethod.Squash, true, "squash")]
    [InlineData(HostedMergeMethod.Rebase, true, null)]
    [InlineData(HostedMergeMethod.FastForward, false, null)]
    [InlineData(HostedMergeMethod.Rebase, false, "rebase-no-ff")]
    public async Task MergeChecksTheEnabledStrategies(HostedMergeMethod method, bool readable, string? sent)
    {
        var settings = readable ? Settings() : StubReply.Json(Errors("Unauthorized"), 401);
        using var stub = StrategyServer(settings);
        var client = Client(stub);

        if (sent is not null)
        {
            await client.MergeAsync(5, Repo, method, Head, Ct);
            var post = stub.Requests[^1];
            Assert.True(post.Method == "POST" && post.Path == PrPath + "/merge", Sent(post));
            Assert.Equal(sent, (string?)Json(post)["strategyId"]);
        }
        else
        {
            await Assert.ThrowsAsync<HostingError>(() => client.MergeAsync(5, Repo, method, Head, Ct));
            // Nothing written.
            Assert.DoesNotContain(stub.Requests, request => request.Method != "GET");
        }
    }

    // Merging with deleteSourceBranch DELETEs the branch through branch-utils in the SOURCE repository (as Data Center
    // names it) with the head read before the merge as endPoint; a refused delete keeps the merge; a false option
    // deletes nothing.
    [Theory]
    [InlineData(true, 204)]
    [InlineData(true, 400)]
    [InlineData(false, 204)]
    public async Task MergeDeletesTheSourceBranch(bool deletes, int deleteStatus)
    {
        var delete = StubReply.Json(deleteStatus == 204 ? "" : Errors("The branch has changed"), deleteStatus);
        using var stub = StrategyServer(Settings(), ("proj", "Repo"), delete);
        var client = Client(stub);
        Assert.Equal([HostedMergeOption.DeleteSourceBranch], client.SupportedMergeOptions);

        await client.MergeAsync(5, Repo, HostedMergeMethod.Merge, Head[..12], new HostedMergeOptions(DeleteSourceBranch: deletes), Ct);

        var requests = stub.Requests;
        string[] methods = deletes ? ["GET", "GET", "POST", "DELETE"] : ["GET", "GET", "POST"];
        Assert.Equal(methods, requests.Select(request => request.Method));
        if (!deletes)
            return;
        var request = requests[^1];
        Assert.Equal(Origin + "/bitbucket/rest/branch-utils/latest/projects/proj/repos/Repo/branches", request.Url.AbsoluteUri);
        AssertFresh(request);
        GitLabClientTests.AssertJson($$$"""{"name": "refs/heads/feature", "endPoint": "{{{Head}}}", "dryRun": false}""", Json(request));
        Assert.All(requests, sent =>
        {
            Assert.StartsWith(Origin + "/bitbucket/rest/", sent.Url.AbsoluteUri, StringComparison.Ordinal);
            Assert.DoesNotContain(Token, sent.Url.AbsoluteUri, StringComparison.Ordinal);
        });
    }

    // Windows row: a cancel during the branch delete after the merge went through keeps the merge (MergeAsync returns,
    // as for a refused delete); the merge itself was sent once.
    [Fact]
    public async Task ACancelDuringTheBranchDeleteKeepsTheMerge()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var stub = new StubHandler(request => (request.Method, request.Path) switch
        {
            ("GET", PrPath) => StubReply.Json(PullRequest()),
            ("GET", RepoPath + "/settings/pull-requests") => Settings(),
            ("POST", PrPath + "/merge") => StubReply.Json(PullRequest(version: 4, state: "MERGED")),
            ("DELETE", _) => Cancelled(cancel),
            _ => NotFound(),
        });

        await Client(stub).MergeAsync(
            5, Repo, HostedMergeMethod.Merge, Head, new HostedMergeOptions(DeleteSourceBranch: true), cancel.Token);

        Assert.True(cancel.IsCancellationRequested);
        Assert.Equal(["GET", "GET", "POST", "DELETE"], stub.Requests.Select(request => request.Method));

        static StubReply Cancelled(CancellationTokenSource source)
        {
            source.Cancel();
            return StubReply.Failure(new OperationCanceledException(source.Token));
        }
    }

    // deleteSourceBranch on a pull request from a fork is refused unsent: neither the merge nor a delete is sent.
    [Fact]
    public async Task ForkRefusesDeletingTheSourceBranch()
    {
        using var stub = StrategyServer(Settings(), ("~JANE", "repo"));
        var client = Client(stub);

        await Assert.ThrowsAsync<HostingError>(() => client.MergeAsync(
            5, Repo, HostedMergeMethod.Merge, Head, new HostedMergeOptions(DeleteSourceBranch: true), Ct));
        Assert.Equal(["GET"], stub.Requests.Select(request => request.Method));
        await client.MergeAsync(5, Repo, HostedMergeMethod.Merge, Head, new HostedMergeOptions(), Ct);
        // Positive control: a fork merges.
        Assert.Equal(["GET", "GET", "GET", "POST"], stub.Requests.Select(request => request.Method));
    }
}
