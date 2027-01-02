// Contract tests for the GitLab client, served by StubHandler with inline JSON: no test reaches the network, and the
// tokens are made-up ones. They guard the token (only in the `Authorization` header, only under the API's origin and
// base path, refreshed once after a 401) and the mapping of a merge request and its threads into the hosted models.
// This file has the token, transport, mapping and merge request rows (writes, approvals, the merge box, rebase);
// GitLabClientTests.Discussions.cs has the replies, resolves, comment interactions, history entries, suggestions and
// draft notes.
//
// Ported from GitLabClientTests.swift at 76522de: its 48 tests, one named row each (a parameterized Swift test is one
// Theory, its arguments as InlineData, or as an index into a table where they are not constants). How the Swift stub
// maps: a redirect is a 3xx with a Location header that HostingHttp follows itself (the stub never does); the two rows
// that kept a shared load running with `Thread.sleep(0.3)` hold that read on a gate the test opens once every reader
// has joined (each joins before its first await), so they never depend on the machine's speed.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Histq.Core.Tests;

public sealed partial class GitLabClientTests
{
    /// <summary>Made-up tokens; the tests look for them where they must never be.</summary>
    internal const string Token = "histq-fake-fresh-0123456789";

    internal const string StaleToken = "histq-fake-stale-0123456789";

    private const string Api = "https://git.example.com/gitlab/api/v4";

    private const string MrPath = "/gitlab/api/v4/projects/group%2Fproj/merge_requests";

    private static readonly HostedRepository WriteRepo = new("git.example.com", ["group", "proj"]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static string User(long id, string username) =>
        $$"""{"id": {{id}}, "username": "{{username}}", "name": "User {{id}}", "avatar_url": "https://git.example.com/a/{{id}}.png", "web_url": "https://git.example.com/gitlab/{{username}}"}""";

    /// <summary>A token provider that hands out <see cref="StaleToken"/> until it is told that token was refused, then
    /// <see cref="Token"/>; any other refused token is counted as wrong (1000).</summary>
    internal sealed class Refreshes(int count = 0)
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

    /// <summary>A provider that already refreshed: it hands out <see cref="Token"/> from the first request.</summary>
    internal static Refreshes Refreshed() => new(1);

    /// <summary>A client of a GitLab under <c>https://git.example.com/gitlab</c> asking <paramref name="refreshes"/>
    /// (a fresh one: stale first) for the token.</summary>
    internal static GitLabClient Client(StubHandler stub, Refreshes? refreshes = null) =>
        new((refreshes ?? new Refreshes()).Provider, "git.example.com", "/gitlab/", stub.Client);

    /// <summary>A provider of <see cref="Token"/> alone.</summary>
    internal static HostingTokenProvider Fixed => (_, _) => Task.FromResult(Token);

    /// <summary>The request's JSON body as an object; empty without one.</summary>
    internal static JsonObject Json(StubRequest request) =>
        request.Body is { Length: > 0 } body && JsonNode.Parse(body) is JsonObject json ? json : [];

    /// <summary>The keys of <paramref name="json"/>, sorted (a Swift <c>Set</c> of them).</summary>
    internal static string[] Keys(JsonObject json) => [.. json.Select(pair => pair.Key).Order(StringComparer.Ordinal)];

    /// <summary>Whether <paramref name="actual"/> is the JSON <paramref name="expected"/> (keys in any order).</summary>
    internal static void AssertJson(string expected, JsonNode? actual, string? because = null) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"{because} {actual?.ToJsonString() ?? "null"}");

    /// <summary>The query as sent (percent-encoded), null without one (the Swift <c>url.query()</c>).</summary>
    internal static string? RawQuery(StubRequest request) =>
        request.Url.Query.Length > 1 ? request.Url.Query[1..] : null;

    /// <summary>"<c>METHOD path</c>" of a request.</summary>
    internal static string Line(StubRequest request) => $"{request.Method} {request.Path}";

    internal static void AssertFresh(StubRequest request) => Assert.Equal($"Bearer {Token}", request.Header("Authorization"));

    internal static StubReply NotFound(string body = "{}") => StubReply.Json(body, 404);

    internal static string MinimalMR(
        int iid = 5, string title = "T", string sha = "abc1", int? sourceProject = null, int? targetProject = null)
    {
        var projects = (sourceProject is { } source ? $", \"source_project_id\": {source}" : "")
            + (targetProject is { } target ? $", \"target_project_id\": {target}" : "");
        return $$"""
            {"id": 900{{iid}}, "iid": {{iid}}, "title": "{{title}}", "state": "opened",
             "web_url": "https://git.example.com/gitlab/group/proj/-/merge_requests/{{iid}}",
             "source_branch": "feature", "target_branch": "main", "sha": "{{sha}}"{{projects}}}
            """;
    }

    // Token

    // The token goes only in the Authorization header, only under the API's origin and base path; a 401 refreshes it
    // once and retries.
    [Fact]
    public async Task TokenOnlyUnderAPIBase()
    {
        static string Project(int id, string path, string visibility) => $$"""
            {"id": {{id}}, "name": "Name {{id}}", "path_with_namespace": "{{path}}", "visibility": "{{visibility}}",
             "http_url_to_repo": "https://git.example.com/gitlab/{{path}}.git",
             "namespace": {"id": {{id * 10}}, "full_path": "{{string.Join("/", path.Split('/')[..^1])}}"} }
            """;
        using var stub = new StubHandler(request =>
        {
            if (request.Header("Authorization") != $"Bearer {Token}")
                return StubReply.Json("""{"message": "401 Unauthorized"}""", 401);
            if (request.Path == "/gitlab/api/v4/user")
                return StubReply.Json(User(7, "me"));
            if (request.Url.Query.Contains("page=2", StringComparison.Ordinal))
                return StubReply.Json($"[{Project(2, "acme/tools", "public")}]");
            var page2 = $"{Api}/projects?membership=true&simple=true&per_page=100&page=2";
            return StubReply.Json(
                $"[{Project(1, "group/sub/proj", "private")}]",
                headers: new Dictionary<string, string> { ["Link"] = $"<{page2}>; rel=\"next\"" });
        });
        var refreshes = new Refreshes();
        var client = Client(stub, refreshes);

        Assert.Equal("me", (await client.CurrentUserAsync(Ct)).Login);
        var repos = await client.UserRepositoriesAsync(Ct);

        Assert.Equal(1, refreshes.Count);
        Assert.Equal(["acme/tools", "group/sub/proj"], repos.Select(repo => repo.FullName));
        Assert.Equal(["tools", "proj"], repos.Select(repo => repo.Name));
        Assert.Equal(["acme", "group/sub"], repos.Select(repo => repo.Owner.Login));
        Assert.Equal([false, true], repos.Select(repo => repo.IsPrivate));
        var requests = stub.Requests;
        Assert.Equal(
            ["/gitlab/api/v4/user", "/gitlab/api/v4/user", "/gitlab/api/v4/projects", "/gitlab/api/v4/projects"],
            requests.Select(request => request.Path));
        Assert.Equal($"Bearer {StaleToken}", requests[0].Header("Authorization"));
        Assert.Contains("membership=true", requests.First(request => request.Path == "/gitlab/api/v4/projects").Url.Query, StringComparison.Ordinal);
        Assert.All(requests.Skip(1), AssertFresh);
        Assert.All(requests, request =>
        {
            Assert.Equal("git.example.com", request.Url.Host);
            Assert.DoesNotContain(Token, request.Url.AbsoluteUri, StringComparison.Ordinal);
            Assert.DoesNotContain(StaleToken, request.Url.AbsoluteUri, StringComparison.Ordinal);
        });
        Assert.DoesNotContain(Token, client.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(StaleToken, client.ToString(), StringComparison.Ordinal);
    }

    // A 401 after the forced refresh is unauthorized: one retry only.
    [Fact]
    public async Task SecondUnauthorizedStops()
    {
        using var stub = new StubHandler(_ => StubReply.Json("""{"message": "401 Unauthorized"}""", 401));
        var refreshes = new Refreshes();
        var client = Client(stub, refreshes);

        Assert.Equal(HostingError.Unauthorized(), await Assert.ThrowsAsync<HostingError>(() => client.CurrentUserAsync(Ct)));
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal(1, refreshes.Count);
    }

    // A next-page link outside the API's origin or base path is refused, so the token never goes there.
    [Theory]
    [InlineData("https://evil.example/gitlab/api/v4/projects?page=2")]
    [InlineData("https://git.example.com/other/api/v4/projects?page=2")]
    [InlineData("https://git.example.com/gitlab/api/v4evil/projects?page=2")]
    [InlineData("https://git.example.com/gitlab/api/v4/../../x?page=2")]
    [InlineData("http://git.example.com/gitlab/api/v4/projects?page=2")]
    [InlineData("https://git.example.com/gitlab/api/graphql?page=2")]
    [InlineData("https://git.example.com/gitlab/api/graphqlx?page=2")]
    [InlineData("https://git.example.com/gitlab/api/other?page=2")]
    public async Task PaginationRefusesOutsideAPIBase(string next)
    {
        using var stub = new StubHandler(_ => StubReply.Json(
            "[]", headers: new Dictionary<string, string> { ["Link"] = $"<{next}>; rel=\"next\"" }));
        var client = Client(stub);

        var error = await Assert.ThrowsAsync<HostingError>(
            () => client.LabelsAsync(new HostedRepository("git.example.com", ["group", "proj"]), Ct));

        Assert.Equal(HostingError.InvalidResponse("a next-page link to another host"), error);
        var request = Assert.Single(stub.Requests);
        Assert.Equal("/gitlab/api/v4/projects/group%2Fproj/labels", request.Path);
    }

    // A redirect to another host is not followed (one under the API is).
    [Theory]
    [InlineData("https://git.example.com/gitlab/api/v4/moved", true)]
    [InlineData("https://evil.example/user", false)]
    public async Task RedirectToOtherOriginIsNotFollowed(string target, bool isFollowed)
    {
        using var stub = new StubHandler(request => request.Path == "/gitlab/api/v4/user"
            ? StubReply.Redirect(target)
            : StubReply.Json(User(9, "moved")));
        var client = new GitLabClient(Fixed, "git.example.com", "gitlab", stub.Client);

        if (isFollowed)
        {
            // Positive control: the stub redirects.
            Assert.Equal("moved", (await client.CurrentUserAsync(Ct)).Login);
            Assert.Equal(["/gitlab/api/v4/user", "/gitlab/api/v4/moved"], stub.Requests.Select(request => request.Path));
            AssertFresh(stub.Requests[^1]);
        }
        else
        {
            await Assert.ThrowsAsync<HostingError>(() => client.CurrentUserAsync(Ct));
            Assert.Equal(["https://git.example.com/gitlab/api/v4/user"], stub.Requests.Select(request => request.Url.AbsoluteUri));
        }
    }

    // A base path or host that is not plain is refused.
    [Theory]
    [InlineData("../x")]
    [InlineData("a/../b")]
    [InlineData("a b")]
    [InlineData("a?b")]
    [InlineData("a//b")]
    public void BasePathIsValidated(string basePath) =>
        Assert.Throws<HostingError>(() => new GitLabClient(Fixed, "git.example.com", basePath));

    // Mapping

    // A merge request, alone and in the open list, maps with its merge status, comments skip system and diff notes, and
    // discussions become threads with sides, lines, hunks and resolved states.
    [Fact]
    public async Task MergeRequestAndThreads()
    {
        const string head = "aaaa1111";
        var mr = $$"""
            {"id": 9005, "iid": 5, "title": "Add feature", "description": "Body", "description_html": "<p>Body</p>",
             "state": "opened", "draft": true, "author": {{User(7, "me")}}, "assignees": [],
             "reviewers": [{{User(8, "rev")}}], "labels": ["bug"],
             "web_url": "https://git.example.com/gitlab/group/sub/proj/-/merge_requests/5",
             "source_branch": "feature", "target_branch": "main", "sha": "{{head}}",
             "diff_refs": {"base_sha": "cccc", "head_sha": "{{head}}", "start_sha": "dddd"},
             "created_at": "2026-11-01T10:00:00.123Z", "detailed_merge_status": "conflict", "changes_count": "1"}
            """;
        static string Note(int id, string? type, int minute, bool system = false, bool? resolved = null, string? position = null)
        {
            var kind = type is null ? "null" : $"\"{type}\"";
            var place = position is null ? "" : $", \"position\": {position}";
            return $$"""
                {"id": {{id}}, "type": {{kind}}, "body": "note **{{id}}**",
                 "author": {{User(id, $"u{id}")}}, "created_at": "2026-11-02T10:{{minute}}:00.000+00:00",
                 "system": {{(system ? "true" : "false")}}, "resolvable": {{(resolved is null ? "false" : "true")}},
                 "resolved": {{(resolved == true ? "true" : "false")}}{{place}} }
                """;
        }

        static string Position(int? old, int? @new, string at = head) => $$"""
            {"head_sha": "{{at}}", "old_path": "src/app.swift", "new_path": "src/app.swift", "position_type": "text",
             "old_line": {{(old?.ToString(CultureInfo.InvariantCulture) ?? "null")}}, "new_line": {{(@new?.ToString(CultureInfo.InvariantCulture) ?? "null")}} }
            """;
        var added = Position(null, 2);
        var removed = Position(2, null);
        var outdated = Position(1, 1, "bbbb2222");
        var discussions = $$"""
            [{"id": "6a9c1750b37d513a43987b574953fceb50b03ce7", "individual_note": false, "notes": [
               {{Note(10, "DiffNote", 10, resolved: true, position: added)}},
               {{Note(11, "DiffNote", 11, resolved: true, position: added)}}]},
             {"id": "87805b7c09016a7058e91bdbe7b29d1f284a39e6", "individual_note": false, "notes": [
               {{Note(20, "DiffNote", 20, resolved: false, position: removed)}}]},
             {"id": "1f2e3d4c5b6a79881f2e3d4c5b6a79881f2e3d4c", "individual_note": false, "notes": [
               {{Note(40, "DiffNote", 40, resolved: false, position: outdated)}}]},
             {"id": "0000000000000000000000000000000000000030", "individual_note": true, "notes": [
               {{Note(30, null, 30)}}]},
             {"id": "0000000000000000000000000000000000000031", "individual_note": true, "notes": [
               {{Note(31, null, 31, system: true)}}]}]
            """;
        var notes = $"[{Note(10, "DiffNote", 10, resolved: true, position: added)}, {Note(30, null, 30)}, {Note(31, null, 31, system: true)}]";
        const string diffs = """
            [{"old_path": "src/app.swift", "new_path": "src/app.swift", "a_mode": "100644", "b_mode": "100644",
              "diff": "@@ -1,3 +1,3 @@\n line one\n-old two\n+new two\n line three\n", "new_file": false,
              "renamed_file": false, "deleted_file": false, "collapsed": false, "too_large": false}]
            """;
        var approvals = $$"""{"approved": true, "approved_by": [{"user": {{User(8, "rev")}}, "approved_at": "2026-11-03T10:00:00Z"}]}""";
        var reviewers = $$"""
            [{"user": {{User(8, "rev")}}, "state": "reviewed", "created_at": "2026-11-01T10:00:00Z"},
             {"user": {{User(9, "other")}}, "state": "requested_changes", "created_at": "2026-11-01T10:00:00Z"},
             {"user": {{User(12, "waiting")}}, "state": "unreviewed", "created_at": "2026-11-01T10:00:00Z"}]
            """;
        using var stub = new StubHandler(request =>
        {
            const string prefix = "/gitlab/api/v4/projects/group%2Fsub%2Fproj/merge_requests/5";
            var body = request.Path switch
            {
                "/gitlab/api/v4/projects/group%2Fsub%2Fproj/merge_requests" => $"[{mr}]",
                prefix => mr,
                prefix + "/discussions" => discussions,
                prefix + "/notes" => notes,
                prefix + "/diffs" => diffs,
                prefix + "/approvals" => approvals,
                prefix + "/reviewers" => reviewers,
                _ => "",
            };
            return body.Length == 0 ? NotFound("""{"message": "404 Not Found"}""") : StubReply.Json(body);
        });
        var client = new GitLabClient(Fixed, "git.example.com", "gitlab", stub.Client);
        var repo = GitLabClient.RepositoryFromRemoteUrl("https://git.example.com/gitlab/group/sub/proj.git", "gitlab");
        Assert.NotNull(repo);
        Assert.Equal(["group", "sub", "proj"], repo.Path);

        var pull = await client.PullRequestAsync(5, repo, Ct);
        Assert.True(pull.Number == 5 && pull.State == "open" && pull.Draft == true);
        Assert.True(pull.MergeableState == "dirty" && pull.Mergeable == false);
        Assert.Equal("<p>Body</p>", pull.BodyHTML);
        Assert.True(pull.Head.Ref == "feature" && pull.Head.Sha == head && pull.Base.Ref == "main");
        // A single MR's labels are names.
        Assert.Equal(["bug"], pull.Labels?.Select(label => label.Name));
        Assert.Null(pull.Labels?.First().Color);
        Assert.Equal(["rev"], pull.RequestedReviewers?.Select(user => user.Login));
        // Fractional seconds.
        Assert.True(Math.Abs(pull.CreatedAt!.Value.ToUnixTimeMilliseconds() / 1000.0 - 1_793_527_200.123) < 0.001);
        Assert.Equal(new HostedCheckout.Ref("merge-requests/5/head"), client.Checkout(pull));
        Assert.Contains("render_html=true", stub.Requests[0].Url.Query, StringComparison.Ordinal);

        var listed = await client.PullRequestsAsync(repo, HostedListState.Open, Ct);
        Assert.Equal([5], listed.Select(item => item.Number));
        Assert.True(listed[0].State == "open" && listed[0].Draft == true);
        Assert.Equal("dirty", listed[0].MergeableState);
        Assert.Contains("state=opened", stub.Requests[^1].Url.Query, StringComparison.Ordinal);

        var comments = await client.CommentsAsync(new HostedItem.PullRequest(5), repo, Ct);
        // No system note, no diff note.
        Assert.Equal([30], comments.Select(comment => comment.Id));
        Assert.Contains("<strong>30</strong>", comments[0].BodyHTML, StringComparison.Ordinal);
        Assert.Equal("https://git.example.com/gitlab/group/sub/proj/-/merge_requests/5#note_30", comments[0].HtmlURL);

        var reviewComments = await client.ReviewCommentsAsync(5, repo, Ct);
        var byID = reviewComments.ToDictionary(comment => comment.Id);
        Assert.Equal([10, 11, 20, 40], byID.Keys.Order());
        Assert.True(byID[10].Side == "RIGHT" && byID[10].Line == 2 && byID[10].InReplyToID is null);
        Assert.Equal(10, byID[11].InReplyToID);
        Assert.True(byID[20].Side == "LEFT" && byID[20].Line == 2);
        Assert.True(byID[40].Side == "RIGHT" && byID[40].Line is null && byID[40].OriginalLine == 1);
        // No diff is read: the page cuts the hunks.
        Assert.All(reviewComments, comment => Assert.Null(comment.DiffHunk));
        Assert.DoesNotContain(stub.Requests, request => request.Path.EndsWith("/diffs", StringComparison.Ordinal));
        // The page's cut, from the Files part's patch: each current thread's hunk up to its line.
        var patch = (await client.PullRequestFilesAsync(5, repo, Ct))[0].Patch;
        Assert.NotNull(patch);
        Assert.Equal("@@ -1,3 +1,3 @@\n line one\n-old two\n+new two", PrThreads.Hunk(patch, "RIGHT", 2));
        Assert.Equal("@@ -1,3 +1,3 @@\n line one\n-old two", PrThreads.Hunk(patch, "LEFT", 2));
        // A line not in the diff has no hunk.
        Assert.Null(PrThreads.Hunk(patch, "RIGHT", 9));

        var states = await client.ReviewThreadStatesAsync(5, repo, Ct);
        var byRoot = states.Where(state => state.RootCommentID is not null).ToDictionary(state => state.RootCommentID!.Value);
        Assert.Equal("6a9c1750b37d513a43987b574953fceb50b03ce7", byRoot[10].Id);
        Assert.True(byRoot[10].IsResolved && !byRoot[10].IsOutdated);
        Assert.False(byRoot[20].IsResolved);
        Assert.True(byRoot[40].IsOutdated);

        var grouped = HostedReviewThread.Group(reviewComments, states);
        Assert.Empty(grouped.ThreadsByReview);
        Assert.Equal([10, 20, 40], grouped.Unattached.Select(thread => thread.Id));
        Assert.Equal([2, 1, 1], grouped.Unattached.Select(thread => thread.Comments.Count));
        Assert.Equal([true, false, false], grouped.Unattached.Select(thread => thread.State?.IsResolved));

        var reviews = await client.ReviewsAsync(5, repo, Ct);
        Assert.Equal(["rev", "other"], reviews.Select(review => review.User?.Login));
        Assert.Equal(["APPROVED", "CHANGES_REQUESTED"], reviews.Select(review => review.State));
        Assert.Equal(reviews.Count, reviews.Select(review => review.Id).Distinct().Count());
        Assert.Empty(reviews.Select(review => review.Id)
            .Intersect(comments.Select(comment => comment.Id).Concat(reviewComments.Select(comment => comment.Id))));

        Assert.All(stub.Requests, request =>
        {
            // The discussions load also asks GraphQL for rights and awards, and `/user` for the viewer (both 404 here,
            // so the load falls back).
            Assert.True(
                request.Path.StartsWith("/gitlab/api/v4/projects/group%2Fsub%2Fproj/", StringComparison.Ordinal)
                || request.Path is "/gitlab/api/v4/user" or "/gitlab/api/graphql",
                request.Path);
            AssertFresh(request);
        });
    }

    // Checks of a head sha: its open merge request's source-branch statuses, plus the head pipeline when that list
    // misses it.
    [Fact]
    public async Task CheckRunsOfHead()
    {
        const string mr = """
            {"id": 9005, "iid": 5, "title": "T", "state": "opened", "web_url": "https://git.example.com/gitlab/g/p/-/merge_requests/5",
             "source_branch": "feature", "target_branch": "main", "sha": "abc1",
             "head_pipeline": {"id": 77, "status": "running", "ref": "refs/merge-requests/5/head", "sha": "abc1",
                               "web_url": "https://git.example.com/gitlab/g/p/-/pipelines/77"}}
            """;
        const string statuses = """
            [{"id": 91, "name": "test", "status": "failed", "allow_failure": false, "started_at": "2026-11-02T10:00:00.000Z"},
             {"id": 92, "name": "lint", "status": "failed", "allow_failure": true},
             {"id": 93, "name": "deploy", "status": "manual"}]
            """;
        using var stub = new StubHandler(request => request.Path switch
        {
            "/gitlab/api/v4/projects/g%2Fp/merge_requests" => StubReply.Json($"[{mr}]"),
            "/gitlab/api/v4/projects/g%2Fp/merge_requests/5" => StubReply.Json(mr),
            "/gitlab/api/v4/projects/g%2Fp/repository/commits/abc1/statuses" => StubReply.Json(statuses),
            _ => NotFound(),
        });
        var client = new GitLabClient(Fixed, "git.example.com", "gitlab", stub.Client);
        var repo = new HostedRepository("git.example.com", ["g", "p"]);

        var runs = await client.CheckRunsAsync("abc1", repo, Ct);

        Assert.Equal(["Pipeline #77", "test", "lint", "deploy"], runs.Select(run => run.Name));
        Assert.Equal(["in_progress", "completed", "completed", "completed"], runs.Select(run => run.Status));
        Assert.Equal([null, "failure", "neutral", "manual"], runs.Select(run => run.Conclusion));
        Assert.Equal(runs.Count, runs.Select(run => run.Id).Distinct().Count());
        Assert.Contains(stub.Requests, request => request.Url.Query.Contains("ref=feature", StringComparison.Ordinal));
        // No open merge request has that head.
        Assert.Empty(await client.CheckRunsAsync("ffff", repo, Ct));
    }

    // A merged-results head pipeline (its sha the temporary merge commit) is shown while the merge request's head is the
    // ref; a + in the branch is %2B.
    [Fact]
    public async Task CheckRunsOfMergedResultsPipeline()
    {
        const string mr = """
            {"id": 9005, "iid": 5, "title": "T", "state": "opened", "web_url": "https://git.example.com/gitlab/g/p/-/merge_requests/5",
             "source_branch": "feat+x", "target_branch": "main", "sha": "abc1",
             "head_pipeline": {"id": 77, "status": "success", "ref": "refs/merge-requests/5/merge", "sha": "e1e1",
                               "web_url": "https://git.example.com/gitlab/g/p/-/pipelines/77"}}
            """;
        using var stub = new StubHandler(request => request.Path switch
        {
            "/gitlab/api/v4/projects/g%2Fp/merge_requests" => StubReply.Json($"[{mr}]"),
            "/gitlab/api/v4/projects/g%2Fp/merge_requests/5" => StubReply.Json(mr),
            "/gitlab/api/v4/projects/g%2Fp/repository/commits/abc1/statuses" => StubReply.Json("[]"),
            _ => NotFound(),
        });
        var client = new GitLabClient(Fixed, "git.example.com", "gitlab", stub.Client);

        var runs = await client.CheckRunsAsync("abc1", new HostedRepository("git.example.com", ["g", "p"]), Ct);

        Assert.Equal(["Pipeline #77"], runs.Select(run => run.Name));
        Assert.Equal(["success"], runs.Select(run => run.Conclusion));
        var statusesQuery = RawQuery(stub.Requests.First(request => request.Path.EndsWith("/statuses", StringComparison.Ordinal)));
        Assert.Contains("ref=feat%2Bx", statusesQuery, StringComparison.Ordinal);
    }

    // detailed_merge_status maps to a conflict-only mergeable and GitHub's mergeable_state words.
    [Theory]
    [InlineData("mergeable", true, "clean")]
    [InlineData("conflict", false, "dirty")]
    [InlineData("ci_still_running", true, "blocked")]
    [InlineData("ci_must_pass", true, "blocked")]
    [InlineData("not_approved", true, "blocked")]
    [InlineData("need_rebase", true, "behind")]
    [InlineData("draft_status", true, "draft")]
    [InlineData("checking", null, "unknown")]
    public async Task MergeStatusMapping(string status, bool? mergeable, string state)
    {
        var mr = $$"""
            {"id": 9005, "iid": 5, "title": "T", "state": "opened", "web_url": "https://git.example.com/gitlab/g/p/-/merge_requests/5",
             "source_branch": "feature", "target_branch": "main", "sha": "abc1", "detailed_merge_status": "{{status}}"}
            """;
        using var stub = new StubHandler(request => request.Path == "/gitlab/api/v4/projects/g%2Fp/merge_requests/5"
            ? StubReply.Json(mr)
            : NotFound());
        var client = new GitLabClient(Fixed, "git.example.com", "gitlab", stub.Client);

        var pull = await client.PullRequestAsync(5, new HostedRepository("git.example.com", ["g", "p"]), Ct);

        Assert.Equal(mergeable, pull.Mergeable);
        Assert.Equal(state, pull.MergeableState);
    }

    // Web URLs keep GitLab's layout under the base path; none for another host, a dot segment or a sha that is not hex.
    [Fact]
    public void WebURLs()
    {
        var client = new GitLabClient(Fixed, "git.example.com", "gitlab");
        var repo = new HostedRepository("git.example.com", ["group", "sub", "proj"]);
        const string @base = "https://git.example.com/gitlab/group/sub/proj";
        Assert.Equal(@base, client.WebURL(new HostedWebTarget.Repository(), repo)?.AbsoluteUri);
        Assert.Equal(@base + "/-/tree/feat/x%20y", client.WebURL(new HostedWebTarget.Branch("feat/x y"), repo)?.AbsoluteUri);
        Assert.Equal(@base + "/-/commit/abc123", client.WebURL(new HostedWebTarget.Commit("abc123"), repo)?.AbsoluteUri);
        Assert.Equal(@base + "/-/merge_requests/5", client.WebURL(new HostedWebTarget.PullRequest(5), repo)?.AbsoluteUri);
        Assert.Equal(@base + "/-/issues/6", client.WebURL(new HostedWebTarget.Issue(6), repo)?.AbsoluteUri);
        Assert.Null(client.WebURL(new HostedWebTarget.Repository(), new HostedRepository("gitlab.com", ["group", "proj"])));
        Assert.Null(client.WebURL(new HostedWebTarget.Branch("a/../b"), repo));
        Assert.Null(client.WebURL(new HostedWebTarget.Commit("abc;x"), repo));
    }

    // Remote URLs resolve to the whole project path, the base path stripped from https ones.
    [Fact]
    public void RemoteURLs()
    {
        Assert.Equal(["group", "sub", "proj"], GitLabClient.RepositoryFromRemoteUrl("https://gitlab.com/group/sub/proj.git")?.Path);
        Assert.Equal(["group", "proj"], GitLabClient.RepositoryFromRemoteUrl("git@git.example.com:group/proj.git", "gitlab")?.Path);
        Assert.Null(GitLabClient.RepositoryFromRemoteUrl("https://git.example.com/other/group/proj.git", "gitlab")?.Path);
        Assert.Null(GitLabClient.RepositoryFromRemoteUrl("https://gitlab.com/proj.git"));
    }

    // A same-origin redirect outside the API's base path is not followed; one under it is (with the token put back).
    [Theory]
    [InlineData("https://git.example.com/gitlab/api/v4/moved", true)]
    [InlineData("https://git.example.com/other/user", false)]
    [InlineData("https://git.example.com/gitlab/user", false)]
    [InlineData("https://git.example.com/gitlab/api/v4evil/user", false)]
    [InlineData("https://git.example.com/gitlab/api/v4/%2E%2E/%2E%2E/user", false)]
    [InlineData("https://git.example.com/gitlab/api/v4/..%2F..%2Fuser", false)]
    [InlineData("https://git.example.com/gitlab/api/graphql", false)]
    public async Task RedirectOutsideBasePathIsNotFollowed(string target, bool isFollowed)
    {
        using var stub = new StubHandler(request => request.Path == "/gitlab/api/v4/user"
            ? StubReply.Redirect(target)
            : StubReply.Json(User(9, "moved")));
        var client = Client(stub, Refreshed());

        if (isFollowed)
        {
            // Positive control: the stub redirects.
            Assert.Equal("moved", (await client.CurrentUserAsync(Ct)).Login);
            Assert.Equal(["/gitlab/api/v4/user", "/gitlab/api/v4/moved"], stub.Requests.Select(request => request.Path));
            AssertFresh(stub.Requests[^1]);
        }
        else
        {
            await Assert.ThrowsAsync<HostingError>(() => client.CurrentUserAsync(Ct));
            // Nothing reaches the target.
            Assert.Equal(["/gitlab/api/v4/user"], stub.Requests.Select(request => request.Path));
        }
    }

    // A redirect or next-page link whose path cannot be decoded is refused: a server that decodes bytes sees its dot
    // segments. So is one that hides its `..` behind a slash with a combining mark, which ordinal comparison splits.
    [Theory]
    [InlineData("https://git.example.invalid/gitlab/api/v4/..%2F..%2Fuser%FF")]
    [InlineData("https://git.example.invalid/gitlab/api/v4/%2E%2E%2Fx%C3")]
    [InlineData("https://git.example.invalid/gitlab/api/v4/%C0%AE%C0%AE/user")]
    [InlineData("https://git.example.invalid/gitlab/api/v4/..%2F%CC%81x")]
    public async Task UndecodablePathIsRefused(string target)
    {
        using var stub = new StubHandler(request => request.Path switch
        {
            "/gitlab/api/v4/user" => StubReply.Redirect(target),
            "/gitlab/api/v4/projects/group%2Fproj/labels" => StubReply.Json(
                "[]", headers: new Dictionary<string, string> { ["Link"] = $"<{target}>; rel=\"next\"" }),
            _ => StubReply.Json(User(9, "moved")),
        });
        var client = new GitLabClient(Fixed, "git.example.invalid", "gitlab", stub.Client);

        await Assert.ThrowsAsync<HostingError>(() => client.CurrentUserAsync(Ct));
        var error = await Assert.ThrowsAsync<HostingError>(
            () => client.LabelsAsync(new HostedRepository("git.example.invalid", ["group", "proj"]), Ct));

        Assert.Equal(HostingError.InvalidResponse("a next-page link to another host"), error);
        // Nothing reaches the target.
        Assert.Equal(2, stub.Requests.Count);
    }

    // IsPath decodes strictly: bytes that are not UTF-8 are refused, an encoded project path is not. A `%` without two
    // hex digits never reaches it: Uri sends it as `%25`, which decodes.
    [Theory]
    [InlineData("group%2Fproj", true)]
    [InlineData("caf%C3%A9", true)]
    [InlineData("100%25", true)]
    [InlineData("..%2F..%2Fuser%FF", false)]
    [InlineData("%C0%AE%C0%AE", false)]
    [InlineData("..%2F%CC%81x", false)]
    [InlineData("x%", true)]
    [InlineData("x%2", true)]
    [InlineData("x%zz", true)]
    public void PathSegmentsAreDecodedStrictly(string segment, bool isUnder) =>
        Assert.Equal(isUnder, HostingHttp.IsPath(new Uri("https://git.example.invalid/api/v4/" + segment), "/api/v4"));

    // GitLab error bodies give readable messages: error, error_description, an object or array message.
    [Fact]
    public async Task GitLabErrorBodies()
    {
        (int Status, string Body, HostingError Error)[] cases =
        [
            (403, """{"error": "insufficient_scope", "error_description": "The request requires higher privileges."}""",
                HostingError.Forbidden("The request requires higher privileges.")),
            (403, """{"error": "insufficient_scope"}""", HostingError.Forbidden("insufficient_scope")),
            (422, """{"message": {"title": ["is too long"], "base": ["one", "two"]}}""",
                HostingError.ValidationFailed("base: one, two; title: is too long")),
            (400, """{"message": ["source_branch is missing"]}""", HostingError.Http(400, "source_branch is missing")),
            (405, """{"message": "405 Method Not Allowed"}""", HostingError.Http(405, "405 Method Not Allowed")),
        ];
        foreach (var (status, body, expected) in cases)
        {
            using var stub = new StubHandler(_ => StubReply.Json(body, status));
            var client = Client(stub, Refreshed());
            Assert.Equal(expected, await Assert.ThrowsAsync<HostingError>(() => client.CurrentUserAsync(Ct)));
        }
    }

    // Writes

    // A same-project merge request's head is labeled owner:branch (the whole subgroup path), a fork's is not.
    [Fact]
    public async Task HeadLabelOnlyForSameProject()
    {
        using var stub = new StubHandler(request =>
        {
            const string prefix = "/gitlab/api/v4/projects/group%2Fsub%2Fproj/merge_requests";
            return request.Path switch
            {
                prefix => StubReply.Json(
                    $"[{MinimalMR(5, sourceProject: 3, targetProject: 3)},{MinimalMR(6, sourceProject: 4, targetProject: 3)}]"),
                prefix + "/5" => StubReply.Json(MinimalMR(5, sourceProject: 3, targetProject: 3)),
                prefix + "/6" => StubReply.Json(MinimalMR(6, sourceProject: 4, targetProject: 3)),
                _ => NotFound(),
            };
        });
        var client = Client(stub, Refreshed());
        var repo = new HostedRepository("git.example.com", ["group", "sub", "proj"]);

        var same = await client.PullRequestAsync(5, repo, Ct);
        Assert.True(same.Head.Label == "group/sub:feature" && same.Base.Label == "group/sub:main");
        var fork = await client.PullRequestAsync(6, repo, Ct);
        Assert.True(fork.Head.Label is null && fork.Base.Label == "group/sub:main");
        var listed = await client.PullRequestsAsync(repo, HostedListState.Open, Ct);
        Assert.Equal(["group/sub:feature", null], listed.Select(pull => pull.Head.Label));
    }

    // Merge PUTs with the head's sha and the squash choice; a 409 is HeadChanged.
    [Fact]
    public async Task MergeSendsSHA()
    {
        using var stub = new StubHandler(request => Json(request)["sha"]?.GetValue<string>() == "abc1"
            ? StubReply.Json(MinimalMR())
            : StubReply.Json("""{"message": "SHA does not match HEAD of source branch"}""", 409));
        var client = Client(stub, Refreshed());

        await client.MergeAsync(5, WriteRepo, HostedMergeMethod.Squash, "abc1", Ct);
        var request = stub.Requests[0];
        Assert.Equal("PUT", request.Method);
        Assert.Equal(MrPath + "/5/merge", request.Path);
        var body = Json(request);
        Assert.True(body["sha"]?.GetValue<string>() == "abc1" && body["squash"]?.GetValue<bool>() == true);
        // No deprecated merge_when_pipeline_succeeds.
        Assert.Equal(["sha", "squash"], Keys(body));

        Assert.Equal(
            HostingError.HeadChanged(),
            await Assert.ThrowsAsync<HostingError>(() => client.MergeAsync(5, WriteRepo, HostedMergeMethod.Merge, "old0", Ct)));
        Assert.False(Json(stub.Requests[1])["squash"]?.GetValue<bool>());
        await Assert.ThrowsAsync<HostingError>(() => client.MergeAsync(5, WriteRepo, HostedMergeMethod.Rebase, "abc1", Ct));
        // A rebase is refused before any request.
        Assert.Equal(2, stub.Requests.Count);
    }

    // A draft merge request gets a Draft: title prefix and GitLab's field names.
    [Fact]
    public async Task CreateDraftMergeRequest()
    {
        using var stub = new StubHandler(request =>
            StubReply.Json(MinimalMR(12, title: Json(request)["title"]?.GetValue<string>() ?? ""), 201));
        var client = Client(stub, Refreshed());

        var pull = await client.CreatePullRequestAsync(new NewPullRequest("Add it", "feature", "main", "Why", Draft: true), WriteRepo, Ct);

        Assert.True(pull.Number == 12 && pull.Title == "Draft: Add it");
        var request = stub.Requests[0];
        Assert.True(request.Method == "POST" && request.Path == MrPath);
        var body = Json(request);
        Assert.Equal(["description", "source_branch", "target_branch", "title"], Keys(body));
        AssertJson("""{"title": "Draft: Add it", "source_branch": "feature", "target_branch": "main", "description": "Why"}""", body);

        _ = await client.CreatePullRequestAsync(new NewPullRequest("Draft: Twice", "feature", "main", Draft: true), WriteRepo, Ct);
        // No second prefix.
        Assert.Equal("Draft: Twice", Json(stub.Requests[1])["title"]?.GetValue<string>());
        foreach (var title in new[] { "[Draft] Brackets", "(draft) Parens", "DRAFT: Loud" })
        {
            _ = await client.CreatePullRequestAsync(new NewPullRequest(title, "feature", "main", Draft: true), WriteRepo, Ct);
            // GitLab's draft prefixes are kept.
            Assert.Equal(title, Json(stub.Requests[^1])["title"]?.GetValue<string>());
        }

        await Assert.ThrowsAsync<HostingError>(
            () => client.CreatePullRequestAsync(new NewPullRequest("Fork", "someone:feature", "main"), WriteRepo, Ct));
        Assert.Equal(5, stub.Requests.Count);
    }

    // Approving pins the head the client last loaded (409 is HeadChanged).
    [Fact]
    public async Task ApprovePinsHead()
    {
        using var stub = new StubHandler(request => request.Path switch
        {
            "/gitlab/api/v4/user" => StubReply.Json(User(7, "me")),
            MrPath + "/5" => StubReply.Json(MinimalMR(sha: "abc1")),
            MrPath + "/5/approve" => Json(request)["sha"]?.GetValue<string>() == "abc1"
                ? StubReply.Json($$"""{"approved_by": [{"user": {{User(7, "me")}} }]}""", 201)
                : StubReply.Json("""{"message": "SHA does not match HEAD of source branch"}""", 409),
            _ => NotFound(),
        });
        var client = Client(stub, Refreshed());

        Assert.Equal(
            HostingError.HeadChanged(),
            await Assert.ThrowsAsync<HostingError>(() => client.ReviewAsync(5, WriteRepo, HostedReviewEvent.Approve, null, Ct)));
        _ = await client.PullRequestAsync(5, WriteRepo, Ct);
        var review = await client.ReviewAsync(5, WriteRepo, HostedReviewEvent.Approve, null, Ct);
        Assert.True(review.State == "APPROVED" && review.User?.Login == "me");
        var approvals = stub.Requests.Where(request => request.Path == MrPath + "/5/approve");
        Assert.Equal([null, "abc1"], approvals.Select(request => Json(request)["sha"]?.GetValue<string>()));
    }

    // An approve still 401 after the forced refresh is GitLab refusing the approval, not an expired token.
    [Fact]
    public async Task ApproveRefusedIsNotUnauthorized()
    {
        using var stub = new StubHandler(request => request.Path == "/gitlab/api/v4/user"
            ? StubReply.Json(User(7, "me"))
            : StubReply.Json("""{"message": "401 Unauthorized"}""", 401));
        var refreshes = new Refreshes();
        var client = Client(stub, refreshes);

        var error = await Assert.ThrowsAsync<HostingError>(() => client.ReviewAsync(5, WriteRepo, HostedReviewEvent.Approve, null, Ct));

        Assert.Equal(HostingErrorKind.ValidationFailed, error.Kind);
        Assert.Equal(2, stub.Requests.Count(request => request.Path == MrPath + "/5/approve"));
        Assert.Equal(1, refreshes.Count);
    }

    // Unapprove POSTs .../unapprove with the token and no body; 404 and a 401 the refresh does not clear are refusals,
    // 403 is forbidden.
    [Fact]
    public async Task UnapprovePostsAndMapsErrors()
    {
        const string unapprovePath = MrPath + "/5/unapprove";
        using (var ok = new StubHandler(request => request.Path == unapprovePath
            ? StubReply.Json("""{"approved": false, "approved_by": []}""", 201)
            : NotFound()))
        {
            await Client(ok, Refreshed()).UnapproveAsync(5, WriteRepo, Ct);
            var sent = Assert.Single(ok.Requests);
            Assert.True(sent.Method == "POST" && sent.Url.AbsoluteUri == "https://git.example.com" + unapprovePath);
            AssertFresh(sent);
            Assert.True(sent.Body is null or { Length: 0 });
        }

        foreach (var (status, refreshesAfter) in new[] { (404, 0), (401, 1) })
        {
            using var refused = new StubHandler(_ => StubReply.Json($$"""{"message": "{{status}} Refused"}""", status));
            var refreshes = new Refreshes();
            var error = await Assert.ThrowsAsync<HostingError>(() => Client(refused, refreshes).UnapproveAsync(5, WriteRepo, Ct));
            Assert.Equal(HostingErrorKind.ValidationFailed, error.Kind);
            // A 401 retries once after a refresh.
            Assert.Equal(status == 401 ? 2 : 1, refused.Requests.Count);
            Assert.Equal(refreshesAfter, refreshes.Count);
        }

        using var forbidden = new StubHandler(_ => StubReply.Json("""{"message": "403 Forbidden"}""", 403));
        Assert.Equal(
            HostingError.Forbidden("403 Forbidden"),
            await Assert.ThrowsAsync<HostingError>(() => Client(forbidden, Refreshed()).UnapproveAsync(5, WriteRepo, Ct)));
    }

    /// <summary>A GitLab whose <c>/api/graphql</c> answers <paramref name="graphQL"/>, with the user <c>me</c> and a note
    /// endpoint.</summary>
    private static StubHandler RequestChangesServer(string graphQL) => new(request => request.Path switch
    {
        "/gitlab/api/v4/user" => StubReply.Json(User(7, "me")),
        MrPath + "/5/notes" => StubReply.Json($$"""{"id": 61, "body": "Fix it", "author": {{User(7, "me")}} }""", 201),
        "/gitlab/api/graphql" => StubReply.Json(graphQL),
        _ => NotFound(),
    });

    // Request changes runs the GraphQL mutation with the project path and iid as variables and the token, then posts
    // the body as a note; the review is the user's CHANGES_REQUESTED.
    [Fact]
    public async Task RequestChangesRunsMutation()
    {
        const string answer = """{"data": {"mergeRequestRequestChanges": {"errors": [], "mergeRequest": {"iid": "5"}}}}""";
        using var stub = RequestChangesServer(answer);
        var client = Client(stub, Refreshed());

        var review = await client.ReviewAsync(5, WriteRepo, HostedReviewEvent.RequestChanges, "Fix it", Ct);

        Assert.True(review.State == "CHANGES_REQUESTED" && review.User?.Login == "me" && review.Body == "Fix it");
        Assert.Equal(
            ["/gitlab/api/v4/user", "/gitlab/api/graphql", MrPath + "/5/notes"], stub.Requests.Select(request => request.Path));
        var mutation = stub.Requests[1];
        Assert.Equal("POST", mutation.Method);
        Assert.Equal(client.GraphQLUrl, mutation.Url);
        Assert.Equal("https://git.example.com/gitlab/api/graphql", mutation.Url.AbsoluteUri);
        AssertFresh(mutation);
        Assert.Equal("application/json", mutation.Header("Content-Type"));
        var json = Json(mutation);
        var query = json["query"]!.GetValue<string>();
        Assert.Contains("mergeRequestRequestChanges(input: {projectPath: $projectPath, iid: $iid})", query, StringComparison.Ordinal);
        Assert.Contains("errors", query, StringComparison.Ordinal);
        // Values go only in the variables.
        Assert.DoesNotContain("group/proj", query, StringComparison.Ordinal);
        Assert.Equal("group/proj", json["variables"]?["projectPath"]?.GetValue<string>());
        Assert.Equal("5", json["variables"]?["iid"]?.GetValue<string>());
        Assert.Equal("Fix it", Json(stub.Requests[2])["body"]?.GetValue<string>());

        using var bare = RequestChangesServer(answer);
        _ = await Client(bare, Refreshed()).ReviewAsync(5, WriteRepo, HostedReviewEvent.RequestChanges, null, Ct);
        // No body, no note.
        Assert.DoesNotContain(bare.Requests, request => request.Path == MrPath + "/5/notes");
    }

    private static readonly (string Answer, HostingError Expected)[] RequestChangesErrorCases =
    [
        ("""{"errors": [{"message": "The resource that you are attempting to access does not exist"}], "data": {"mergeRequestRequestChanges": null}}""",
            HostingError.GraphQL("The resource that you are attempting to access does not exist")),
        ("""{"data": {"mergeRequestRequestChanges": {"errors": ["Not a reviewer", "Locked"], "mergeRequest": null}}}""",
            HostingError.GraphQL("Not a reviewer; Locked")),
        ("""{"data": {"mergeRequestRequestChanges": null}}""",
            HostingError.InvalidResponse("a change request without its result")),
    ];

    public static TheoryData<int> RequestChangesErrorIndexes => [.. Enumerable.Range(0, RequestChangesErrorCases.Length)];

    // A change request GraphQL refuses, with top-level errors or the mutation's, or answers without its result, fails
    // and posts no note.
    [Theory]
    [MemberData(nameof(RequestChangesErrorIndexes))]
    public async Task RequestChangesErrorsFail(int index)
    {
        var (answer, expected) = RequestChangesErrorCases[index];
        using var stub = RequestChangesServer(answer);

        Assert.Equal(expected, await Assert.ThrowsAsync<HostingError>(
            () => Client(stub, Refreshed()).ReviewAsync(5, WriteRepo, HostedReviewEvent.RequestChanges, "Fix it", Ct)));
        Assert.DoesNotContain(stub.Requests, request => request.Path == MrPath + "/5/notes");
    }

    // The token goes to /api/graphql itself; a redirect from it to /api/graphqlx, /api/other or below it is not
    // followed.
    [Theory]
    [InlineData("https://git.example.com/gitlab/api/graphqlx")]
    [InlineData("https://git.example.com/gitlab/api/other")]
    [InlineData("https://git.example.com/gitlab/api/graphql/x")]
    [InlineData("https://git.example.com/api/graphql")]
    public async Task GraphQLTokenScope(string target)
    {
        using var stub = new StubHandler(request => request.Path switch
        {
            "/gitlab/api/v4/user" => StubReply.Json(User(7, "me")),
            "/gitlab/api/graphql" => StubReply.Redirect(target, 307),
            _ => StubReply.Json("""{"data": {"mergeRequestRequestChanges": {"errors": []}}}"""),
        });
        var client = Client(stub, Refreshed());

        await Assert.ThrowsAsync<HostingError>(() => client.ReviewAsync(5, WriteRepo, HostedReviewEvent.RequestChanges, null, Ct));
        var graphQL = stub.Requests[^1];
        Assert.Equal("https://git.example.com/gitlab/api/graphql", graphQL.Url.AbsoluteUri);
        AssertFresh(graphQL);
        // Nothing reaches the target.
        Assert.DoesNotContain(stub.Requests, request => request.Url.AbsoluteUri == target);
    }

    // Requesting reviewers reads the merge request and PUTs the union of reviewer_ids (a user's ReviewerID over its id).
    [Fact]
    public async Task RequestReviewersPutsUnion()
    {
        using var stub = new StubHandler(request => request.Method == "GET"
            ? StubReply.Json(MinimalMR()[..^1] + $", \"reviewers\": [{User(8, "rev")}, {User(3, "old")}]}}")
            : StubReply.Json("""{"iid": 5}"""));
        var client = Client(stub, Refreshed());

        await client.RequestReviewersAsync(
            [new HostedUser(8, "rev"), new HostedUser(9, "new"), new HostedUser(0, "mapped", ReviewerID: "21")], 5, WriteRepo, Ct);
        await client.RequestReviewersAsync([], 5, WriteRepo, Ct);

        var requests = stub.Requests;
        // No request for an empty list.
        Assert.Equal(["GET", "PUT"], requests.Select(request => request.Method));
        Assert.Equal([MrPath + "/5", MrPath + "/5"], requests.Select(request => request.Path));
        var body = Json(requests[1]);
        Assert.Equal(["reviewer_ids"], Keys(body));
        // Current first, no duplicate.
        AssertJson("[8, 3, 9, 21]", body["reviewer_ids"]);
    }

    // Adding assignees reads the item and PUTs the union of assignee_ids, on a merge request and on an issue.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddAssigneesPutsUnion(bool pullRequest)
    {
        HostedItem item = pullRequest ? new HostedItem.PullRequest(5) : new HostedItem.Issue(6);
        var suffix = pullRequest ? "/merge_requests/5" : "/issues/6";
        using var stub = new StubHandler(request => request.Method == "GET"
            ? StubReply.Json($$"""{"iid": 1, "assignees": [{{User(4, "a")}}]}""")
            : StubReply.Json("""{"iid": 1}"""));
        var client = Client(stub, Refreshed());

        await client.AddAssigneesAsync([new HostedUser(4, "a"), new HostedUser(6, "b")], item, WriteRepo, Ct);

        var path = "/gitlab/api/v4/projects/group%2Fproj" + suffix;
        var requests = stub.Requests;
        Assert.Equal(["GET", "PUT"], requests.Select(request => request.Method));
        Assert.Equal([path, path], requests.Select(request => request.Path));
        var body = Json(requests[1]);
        Assert.Equal(["assignee_ids"], Keys(body));
        AssertJson("[4, 6]", body["assignee_ids"]);
    }

    // Labels, close and reopen, and a plain comment send only GitLab's field, on a merge request and on an issue.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LabelsStateAndComment(bool pullRequest)
    {
        HostedItem item = pullRequest ? new HostedItem.PullRequest(5) : new HostedItem.Issue(6);
        var suffix = pullRequest ? "/merge_requests/5" : "/issues/6";
        using var stub = new StubHandler(request => request.Path.EndsWith("/notes", StringComparison.Ordinal)
            ? StubReply.Json($$"""{"id": 55, "body": "hi", "author": {{User(7, "me")}} }""", 201)
            : StubReply.Json("""{"iid": 1}"""));
        var client = Client(stub, Refreshed());
        var path = "/gitlab/api/v4/projects/group%2Fproj" + suffix;

        await client.AddLabelsAsync(["bug", "needs review"], item, WriteRepo, Ct);
        await client.AddLabelsAsync([], item, WriteRepo, Ct);
        await client.SetOpenAsync(false, item, WriteRepo, Ct);
        await client.SetOpenAsync(true, item, WriteRepo, Ct);
        var comment = await client.CommentAsync(item, WriteRepo, "hi", Ct);

        Assert.True(comment.Id == 55 && comment.User?.Login == "me");
        var requests = stub.Requests;
        // No request for no labels.
        Assert.Equal(["PUT", "PUT", "PUT", "POST"], requests.Select(request => request.Method));
        Assert.Equal([path, path, path, path + "/notes"], requests.Select(request => request.Path));
        var bodies = requests.Select(Json).ToList();
        // A comment sends no confidential or internal flag.
        Assert.Equal(["add_labels", "state_event", "state_event", "body"], bodies.Select(body => string.Join(",", Keys(body))));
        Assert.Equal("bug,needs review", bodies[0]["add_labels"]?.GetValue<string>());
        Assert.True(bodies[1]["state_event"]?.GetValue<string>() == "close" && bodies[2]["state_event"]?.GetValue<string>() == "reopen");
        Assert.Equal("hi", bodies[3]["body"]?.GetValue<string>());
    }

    // Member roles: one members/all read filtered by the unique user ids, GitLab's words by access level.
    [Fact]
    public async Task MemberRoles()
    {
        using var stub = new StubHandler(_ => StubReply.Json(
            """[{"id": 3, "username": "o", "access_level": 50}, {"id": 4, "username": "d", "access_level": 30}, {"id": 5, "username": "m", "access_level": 5}]"""));
        var client = Client(stub, Refreshed());

        var roles = await client.MemberRolesAsync([4, 3, 4, 5, 9], WriteRepo, Ct);
        var none = await client.MemberRolesAsync([], WriteRepo, Ct);

        // Minimal access (5) has no badge; a non-member is left out.
        Assert.Equal(["3=Owner", "4=Developer"], roles.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}={pair.Value}"));
        Assert.Empty(none);
        // No request without ids.
        var request = Assert.Single(stub.Requests);
        Assert.Equal("/gitlab/api/v4/projects/group%2Fproj/members/all", request.Path);
        var ids = RawQuery(request)!.Split('&').Select(item => item.Split('=', 2))
            .Where(pair => Uri.UnescapeDataString(pair[0]) == "user_ids[]").Select(pair => Uri.UnescapeDataString(pair[1]));
        Assert.Equal(["3", "4", "5", "9"], ids);
    }

    // Pages and the token provider

    private static string DiffsPath => MrPath + "/5/diffs";

    private static string Diff(string name) =>
        $$"""{"old_path": "{{name}}", "new_path": "{{name}}", "diff": "@@ -1 +1 @@\n-a\n+b\n"}""";

    // A second page comes from X-Next-Page, alone or beside a Link next on the API, with the token.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PagesFollowNextPageWithToken(bool withLink)
    {
        using var stub = new StubHandler(request =>
        {
            if (request.Query("page") == "2")
                return StubReply.Json($"[{Diff("b.swift")}]");
            var headers = new Dictionary<string, string> { ["X-Next-Page"] = "2" };
            if (withLink)
                headers["Link"] = $"<{Api}/projects/group%2Fproj/merge_requests/5/diffs?page=2&per_page=100>; rel=\"next\"";
            return StubReply.Json($"[{Diff("a.swift")}]", headers: headers);
        });
        var client = Client(stub, Refreshed());

        var files = await client.PullRequestFilesAsync(5, WriteRepo, Ct);

        Assert.Equal(["a.swift", "b.swift"], files.Select(file => file.Filename));
        var requests = stub.Requests;
        Assert.Equal([DiffsPath, DiffsPath], requests.Select(request => request.Path));
        Assert.Equal([null, "2"], requests.Select(request => request.Query("page")));
        Assert.All(requests, request => Assert.Contains("per_page=100", request.Url.Query, StringComparison.Ordinal));
        Assert.All(requests, AssertFresh);
    }

    // A Link next on another origin is refused even beside a usable X-Next-Page.
    [Fact]
    public async Task ForeignLinkWinsOverNextPage()
    {
        using var stub = new StubHandler(_ => StubReply.Json(
            $"[{Diff("a.swift")}]",
            headers: new Dictionary<string, string>
            {
                ["Link"] = "<https://evil.example/gitlab/api/v4/x?page=2>; rel=\"next\"",
                ["X-Next-Page"] = "2",
            }));
        var client = Client(stub, Refreshed());

        Assert.Equal(
            HostingError.InvalidResponse("a next-page link to another host"),
            await Assert.ThrowsAsync<HostingError>(() => client.PullRequestFilesAsync(5, WriteRepo, Ct)));
        Assert.Equal([DiffsPath], stub.Requests.Select(request => request.Path));
    }

    private sealed class ProviderFailure : Exception;

    // A provider that throws surfaces its error: before any request, or after a 401 without a retry.
    [Fact]
    public async Task ThrowingProviderSendsNothingStale()
    {
        using var failing = new StubHandler(_ => StubReply.Json(User(7, "me")));
        var client = new GitLabClient(
            (_, _) => Task.FromException<string>(new ProviderFailure()), "git.example.com", "gitlab", failing.Client);
        await Assert.ThrowsAsync<ProviderFailure>(() => client.CurrentUserAsync(Ct));
        Assert.Empty(failing.Requests);

        using var rejecting = new StubHandler(_ => StubReply.Json("""{"message": "401 Unauthorized"}""", 401));
        var refreshFails = new GitLabClient(
            (rejected, _) => rejected is not null ? Task.FromException<string>(new ProviderFailure()) : Task.FromResult(StaleToken),
            "git.example.com", "gitlab", rejecting.Client);
        await Assert.ThrowsAsync<ProviderFailure>(() => refreshFails.CurrentUserAsync(Ct));
        // The stale token is not sent again.
        Assert.Single(rejecting.Requests);
    }

    // Approval box and merge box

    // The merge box's fields map from the single merge request, the approval box's from approvals (none on Community
    // Edition), the merge rules from the project; reviews and approvals share one approvals read.
    [Fact]
    public async Task MergeBoxFields()
    {
        const string mr = """
            {"id": 9005, "iid": 5, "title": "T", "state": "opened", "draft": false,
             "web_url": "https://git.example.com/gitlab/group/proj/-/merge_requests/5", "source_branch": "feature",
             "target_branch": "main", "sha": "abc1", "detailed_merge_status": "not_approved",
             "diverged_commits_count": 6, "rebase_in_progress": false, "user": {"can_merge": false},
             "force_remove_source_branch": true, "squash_on_merge": true, "merge_error": "Rebase failed"}
            """;
        // Holds the approvals read until both readers joined it (the Mac sleeps 0.3 s there).
        using var joined = new ManualResetEventSlim();
        using var stub = new StubHandler(request =>
        {
            if (request.Path == MrPath + "/5/approvals")
                Assert.True(joined.Wait(StubHandler.Patience), "the readers never joined");
            return request.Path switch
            {
                MrPath + "/5" => StubReply.Json(mr),
                MrPath + "/6" => StubReply.Json(MinimalMR(6)),
                MrPath + "/5/approvals" => StubReply.Json($$"""
                    {"approved": false, "approvals_required": 2, "approvals_left": 1, "user_can_approve": true,
                     "user_has_approved": false, "approved_by": [{"user": {{User(7, "ann")}},
                     "approved_at": "2026-11-12T15:00:00Z"}]}
                    """),
                MrPath + "/6/approvals" => StubReply.Json(
                    """{"approved": false, "approved_by": [], "user_can_approve": true, "user_has_approved": false}"""),
                MrPath + "/5/reviewers" => StubReply.Json("[]"),
                "/gitlab/api/v4/projects/group%2Fproj" => StubReply.Json(
                    """{"id": 1, "name": "proj", "path_with_namespace": "group/proj", "default_branch": "main", "merge_method": "ff", "squash_option": "default_on"}"""),
                _ => NotFound(),
            };
        });
        var client = Client(stub, Refreshed());

        var pull = await client.PullRequestAsync(5, WriteRepo, Ct);
        var query = stub.Requests[0].Url.Query;
        Assert.Contains("include_diverged_commits_count=true", query, StringComparison.Ordinal);
        Assert.Contains("include_rebase_in_progress=true", query, StringComparison.Ordinal);
        Assert.Equal(
            new HostedMergeDetails(
                Status: "not_approved", CommitsBehind: 6, ViewerCanMerge: false, DeletesSourceBranch: true,
                SquashOnMerge: true, MergeError: "Rebase failed", RebaseInProgress: false),
            pull.MergeDetails);
        // The shared mapping is unchanged.
        Assert.Equal("blocked", pull.MergeableState);
        var bare = await client.PullRequestAsync(6, WriteRepo, Ct);
        // Fields GitLab leaves out stay null.
        Assert.Equal(new HostedMergeDetails(), bare.MergeDetails);

        // Each reader joins the shared read before its first await.
        var reviews = client.ReviewsAsync(5, WriteRepo, Ct);
        var approvals = client.ApprovalsAsync(5, WriteRepo, Ct);
        joined.Set();
        var reviewed = await reviews;
        var approved = await approvals;
        Assert.Equal(["APPROVED"], reviewed.Select(review => review.State));
        Assert.True(approved.Required == 2 && approved.Left == 1 && !approved.IsOptional);
        Assert.Equal(["ann"], approved.ApprovedBy.Select(user => user.Login));
        Assert.True(approved.ViewerCanApprove == true && approved.ViewerHasApproved == false);
        Assert.Equal(1, stub.Requests.Count(request => request.Path == MrPath + "/5/approvals"));

        var community = await client.ApprovalsAsync(6, WriteRepo, Ct);
        Assert.True(community.Required is null && community.Left is null && community.IsOptional);

        var info = await client.RepositoryInfoAsync(WriteRepo, Ct);
        Assert.True(info.DefaultBranch == "main" && info.MergeCommit == false && info.SquashOption == HostedSquashOption.DefaultOn);
        Assert.Equal([HostedMergeOption.DeleteSourceBranch], client.SupportedMergeOptions);
        Assert.True(client.Capabilities.HasFlag(HostingCapabilities.RebaseSourceBranch));
    }

    private static readonly (string Fields, HostedMilestone? Milestone, HostedTimeStats? TimeStats)[] SidebarCases =
    [
        (""", "milestone": {"id": 61, "iid": 1, "title": "1.0", "due_date": "2026-12-01"}, "time_stats": {"time_estimate": 5400, "total_time_spent": 1800, "human_time_estimate": "1h 30m", "human_total_time_spent": "30m"}""",
            new HostedMilestone("1.0", "2026-12-01"), new HostedTimeStats(5400, 1800, "1h 30m", "30m")),
        (""", "milestone": null, "time_stats": {"time_estimate": 0, "total_time_spent": 0, "human_time_estimate": null, "human_total_time_spent": null}""",
            null, new HostedTimeStats()),
        ("", null, null),
    ];

    public static TheoryData<int> SidebarIndexes => [.. Enumerable.Range(0, SidebarCases.Length)];

    // The sidebar's milestone and time stats map from the single merge request and issue; left out or null, none.
    [Theory]
    [MemberData(nameof(SidebarIndexes))]
    public async Task SidebarFields(int index)
    {
        var (fields, milestone, timeStats) = SidebarCases[index];
        const string issuePath = "/gitlab/api/v4/projects/group%2Fproj/issues";
        using var stub = new StubHandler(request => request.Path switch
        {
            MrPath + "/5" => StubReply.Json(MinimalMR()[..^1] + fields + "}"),
            issuePath + "/3" => StubReply.Json(
                """{"id": 9003, "iid": 3, "title": "I", "state": "opened", "web_url": "https://git.example.com/gitlab/group/proj/-/issues/3" """
                + fields + "}"),
            _ => NotFound(),
        });
        var client = Client(stub, Refreshed());

        var pull = await client.PullRequestAsync(5, WriteRepo, Ct);
        var issue = await client.IssueAsync(3, WriteRepo, Ct);
        Assert.True(pull.Milestone == milestone && pull.TimeStats == timeStats);
        Assert.True(issue.Milestone == milestone && issue.TimeStats == timeStats);
        // Zero seconds read as no estimate or time spent.
        Assert.Equal(timeStats is null ? null : timeStats.Estimate == 0 && timeStats.Spent == 0, pull.TimeStats?.IsEmpty);
        // No request beyond the item's own read.
        Assert.Equal(2, stub.Requests.Count);
    }

    // A merge sends should_remove_source_branch only when the options set it, true or false.
    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MergeOptionsBody(bool? delete)
    {
        using var stub = new StubHandler(_ => StubReply.Json(MinimalMR()));
        var client = Client(stub, Refreshed());

        await client.MergeAsync(5, WriteRepo, HostedMergeMethod.Squash, "abc1", new HostedMergeOptions(delete), Ct);

        var body = Json(stub.Requests[0]);
        Assert.True(body["sha"]?.GetValue<string>() == "abc1" && body["squash"]?.GetValue<bool>() == true);
        Assert.Equal(delete, body["should_remove_source_branch"]?.GetValue<bool>());
        Assert.Equal(delete is null ? ["sha", "squash"] : ["sha", "should_remove_source_branch", "squash"], Keys(body));
    }

    // Rebase checks the head, PUTs .../rebase, then polls the merge request until rebase_in_progress is false;
    // merge_error is the failure, a moved head sends nothing, a rebase past the polls is still running.
    [Theory]
    [InlineData("done")]
    [InlineData("failed")]
    [InlineData("staleHead")]
    [InlineData("stillRunning")]
    public async Task RebaseFlow(string rebaseCase)
    {
        var reads = 0;
        using var stub = new StubHandler(request =>
        {
            if (request.Method == "PUT" && request.Path == MrPath + "/5/rebase")
                return StubReply.Json("""{"rebase_in_progress": true}""", 202);
            if (request.Method != "GET" || request.Path != MrPath + "/5")
                return NotFound();
            var read = Interlocked.Increment(ref reads);
            var sha = rebaseCase == "staleHead" ? "moved" : "abc1";
            // The head check, one poll still running, then the answer.
            var running = read <= 2 || rebaseCase == "stillRunning";
            var error = rebaseCase == "failed" && !running ? "\"Rebase failed. Please rebase locally\"" : "null";
            return StubReply.Json($$"""
                {"id": 9005, "iid": 5, "title": "T", "state": "opened", "source_branch": "feature",
                 "target_branch": "main", "sha": "{{sha}}", "rebase_in_progress": {{(running && read > 1 ? "true" : "false")}},
                 "merge_error": {{error}}, "web_url": "https://git.example.com/gitlab/group/proj/-/merge_requests/5"}
                """);
        });
        var client = new GitLabClient(Refreshed().Provider, "git.example.com", "/gitlab/", stub.Client)
        {
            RebasePollDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero],
        };

        Exception? result = null;
        try
        {
            await client.RebaseSourceBranchAsync(5, WriteRepo, "abc1", Ct);
        }
        catch (HostingError error)
        {
            result = error;
        }

        var methods = stub.Requests.Select(request => request.Method).ToList();
        switch (rebaseCase)
        {
            case "done":
                Assert.Null(result);
                // The head check, the rebase, a running poll, the done one.
                Assert.Equal(["GET", "PUT", "GET", "GET"], methods);
                // GitLab's rebase takes no sha.
                Assert.True(stub.Requests[1].Body is null or { Length: 0 });
                Assert.Contains("include_rebase_in_progress=true", stub.Requests[2].Url.Query, StringComparison.Ordinal);
                break;
            case "failed":
                Assert.Equal(HostingError.ValidationFailed("Rebase failed. Please rebase locally"), result);
                Assert.Equal(["GET", "PUT", "GET", "GET"], methods);
                break;
            case "staleHead":
                Assert.Equal(HostingError.HeadChanged(), result);
                // No rebase once the head moved.
                Assert.Equal(["GET"], methods);
                break;
            default:
                var still = Assert.IsType<HostingError>(result);
                Assert.Equal(HostingErrorKind.ValidationFailed, still.Kind);
                Assert.Contains("still rebasing", still.Text, StringComparison.Ordinal);
                // One read per delay, then it stops.
                Assert.Equal(["GET", "PUT", "GET", "GET", "GET"], methods);
                break;
        }
    }
}
