// Contract tests for the Azure DevOps Services client, served by StubHandler with inline JSON shaped as the REST 7.1
// reference (`{count, value}` lists, thread statuses and comment types as names, `properties` as `{"$type", "$value"}`
// pairs): no test reaches the network, and the tokens are made-up ones. They guard the token (only in the
// `Authorization` header, only to `https://dev.azure.com/<org>/…` or `https://app.vssps.visualstudio.com/_apis/…`, never
// to a redirect elsewhere, and a continuation only moves the token query parameter), the merge's head check and
// completion polling, the mapping of threads into combined comment ids, and the order of a review's writes.
//
// Ported from AzureDevOpsClientTests.swift at 76522de: its 22 tests, one named row each (the parameterized Swift test is
// one Theory, its arguments as InlineData). How the Swift stub maps: a redirect is a 3xx with a Location header that
// HostingHttp's guard follows itself (the stub never does); the merge polls wait no time (MergePollDelay zero, 3 polls),
// as the Swift client's `mergePollDelay = .zero`, `mergePolls = 3`; `String(describing:)` and `String(reflecting:)`
// are the client's ToString.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Histq.Core.Tests;

public sealed class AzureDevOpsClientTests
{
    /// <summary>Made-up tokens; the tests look for them where they must never be.</summary>
    private const string Token = "histq-fake-azure-fresh-0123456789";

    private const string StaleToken = "histq-fake-azure-stale-0123456789";

    private const string Api = "https://dev.azure.com";
    private const string ProfileHost = "https://app.vssps.visualstudio.com";
    private static readonly HostedRepository Repo = new("dev.azure.com", ["fabrikam", "Web", "app"]);
    private const string RepoPath = "/fabrikam/Web/_apis/git/repositories/app";
    private const string PrPath = RepoPath + "/pullrequests/7";
    private const string PolicyPath = "/fabrikam/Web/_apis/policy/configurations";
    private const string EvaluationsPath = "/fabrikam/Web/_apis/policy/evaluations";
    private const string ProfilePath = "/_apis/profile/profiles/me";
    private const string Head = "abc123def4567890abc123def4567890abc12345";
    private const string MeID = "d6245f20-2af8-44f4-9451-8107cb2767db";
    private const string ProjectID = "a7573007-bbb3-4341-b726-0c4148a07853";
    private const string RepositoryID = "3411ebc1-d5aa-464f-9615-0b527bc66719";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Identity(string name, string id) =>
        $$"""{"displayName": "{{name}}", "url": "https://spsprodweu5.vssps.visualstudio.com/A0/_apis/Identities/{{id}}", "id": "{{id}}", "descriptor": "aad.ZmFrZQ"}""";

    private static readonly string Me = Identity("Jane Doe", MeID);

    private const string Profile = $$"""
        {"displayName": "Jane Doe", "publicAlias": "{{MeID}}", "emailAddress": "jane@example.com",
         "coreRevision": 1, "timeStamp": "2026-01-02T10:00:00.1234567+00:00", "id": "{{MeID}}", "revision": 1}
        """;

    /// <summary>Pull request #<paramref name="id"/> from <c>feature</c> (at <paramref name="hash"/>) into <c>main</c>,
    /// <paramref name="status"/>, <paramref name="mergeStatus"/> and <paramref name="reviewers"/> (a JSON array; the
    /// token's user without a vote by default) as given.</summary>
    private static string PullRequest(
        int id = 7, string hash = Head, string status = "active", string mergeStatus = "succeeded",
        string? failure = null, string? reviewers = null)
    {
        var failureField = failure is null ? "" : $"\"mergeFailureMessage\": \"{failure}\", ";
        reviewers ??= $$"""
            [{"reviewerUrl": "https://dev.azure.com/fabrikam/_apis/git/repositories/{{RepositoryID}}/pullRequests/{{id}}/reviewers/{{MeID}}",
              "vote": 0, "hasDeclined": false, "isRequired": false, "displayName": "Jane Doe", "id": "{{MeID}}"}]
            """;
        return FormattableString.Invariant($$"""
            {"repository": {"id": "{{RepositoryID}}", "name": "app",
                            "project": {"id": "{{ProjectID}}", "name": "Web", "state": "wellFormed", "visibility": "private"} },
             "pullRequestId": {{id}}, "codeReviewId": {{id}}, "status": "{{status}}", "createdBy": {{Me}},
             "creationDate": "2026-11-02T10:00:00.1234567Z", "title": "Add feature", "description": "Body",
             "sourceRefName": "refs/heads/feature", "targetRefName": "refs/heads/main", "mergeStatus": "{{mergeStatus}}",
             {{failureField}}"isDraft": false,
             "lastMergeSourceCommit": {"commitId": "{{hash}}"},
             "lastMergeTargetCommit": {"commitId": "0011223344aa0011223344aa0011223344aa0011"},
             "reviewers": {{reviewers}},
             "url": "https://dev.azure.com/fabrikam/{{ProjectID}}/_apis/git/repositories/{{RepositoryID}}/pullRequests/{{id}}",
             "supportsIterations": true}
            """);
    }

    private static string List(params string[] values) =>
        FormattableString.Invariant($"{{\"count\": {values.Length}, \"value\": [{string.Join(", ", values)}]}}");

    private static readonly string Empty = List();

    /// <summary>An Azure DevOps error body.</summary>
    private static string Error(
        string message, string typeName = "Microsoft.TeamFoundation.Git.Server.GitPullRequestCannotBeActivated") => $$"""
        {"$id": "1", "innerException": null, "message": "{{message}}", "typeName": "{{typeName}}, Microsoft.TeamFoundation.Git.Server",
         "typeKey": "GitPullRequestCannotBeActivated", "errorCode": 0, "eventId": 3000}
        """;

    private static StubReply NotFound() =>
        StubReply.Json(Error("TF401019: not found.", "Microsoft.TeamFoundation.Git.Server.GitRepositoryNotFoundException"), 404);

    /// <summary>Counts a provider's forced refreshes: it hands out <see cref="StaleToken"/> until it is told that token
    /// was refused, then <see cref="Token"/>.</summary>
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

    /// <summary>A client whose provider hands out <see cref="StaleToken"/> until it is told that token was refused,
    /// then <see cref="Token"/> (by default one that already refreshed); merges poll without waiting.</summary>
    private static AzureDevOpsClient Client(StubHandler stub, Refreshes? refreshes = null) =>
        new((refreshes ?? new Refreshes(1)).Provider, stub.Client)
        {
            MergePollDelay = TimeSpan.Zero,
            MergePolls = 3,
        };

    private static JsonObject Json(StubRequest request) => GitLabClientTests.Json(request);

    private static string[] Query(StubRequest request, string name) => BitbucketCloudClientTests.Query(request, name);

    private static string Route(StubRequest request) => request.Method + " " + request.Path;

    private static void AssertJson(string expected, JsonNode? actual, string? because = null) =>
        GitLabClientTests.AssertJson(expected, actual, because);

    // Token

    // The token goes only in the Authorization header of https requests to dev.azure.com/<org>/ or
    // app.vssps.visualstudio.com/_apis/, each with api-version=7.1 once (7.1-preview.1 only on policy evaluations); a
    // 401 asks for it again once.
    [Fact]
    public async Task TokenOnlyToAllowedOrigins()
    {
        using var stub = new StubHandler(request =>
        {
            if (request.Header("Authorization") != $"Bearer {Token}")
                return StubReply.Json("", 401);
            return request.Path switch
            {
                ProfilePath => StubReply.Json(Profile),
                PrPath => StubReply.Json(PullRequest()),
                PolicyPath => StubReply.Json(Empty),
                RepoPath + "/commits/" + Head + "/statuses" =>
                    StubReply.Json(List("""{"id": 1, "state": "succeeded", "context": {"name": "build", "genre": "ci"}}""")),
                PrPath + "/statuses" =>
                    StubReply.Json(List("""{"id": 2, "state": "pending", "context": {"name": "deploy", "genre": "cd"}}""")),
                EvaluationsPath => StubReply.Json(List(
                    """{"evaluationId": "e1", "status": "approved", "configuration": {"isEnabled": true, "isBlocking": true, "type": {"displayName": "Minimum number of reviewers"}}}""")),
                PrPath + "/commits" => StubReply.Json(List(
                    $$"""{"commitId": "{{Head}}", "comment": "Add feature", "author": {"name": "Jane Doe", "email": "jane@example.com", "date": "2026-11-02T10:00:00Z"} }""")),
                _ => NotFound(),
            };
        });
        var refreshes = new Refreshes();
        var client = Client(stub, refreshes);

        var user = await client.CurrentUserAsync(Ct);
        Assert.True(user is { Login: "jane@example.com", ReviewerID: MeID }, $"{user}");
        Assert.Equal(Head, (await client.PullRequestAsync(7, Repo, Ct)).Head.Sha);
        var runs = await client.CheckRunsAsync(Head, Repo, Ct);
        Assert.Equal(["ci/build", "cd/deploy", "Minimum number of reviewers"], runs.Select(run => run.Name));
        Assert.Equal([Head], (await client.PullRequestCommitsAsync(7, Repo, Ct)).Select(commit => commit.Sha));

        Assert.Equal(1, refreshes.Count);
        var requests = stub.Requests;
        Assert.Equal(
            [
                "GET " + ProfilePath, "GET " + ProfilePath, "GET " + PrPath, "GET " + PolicyPath,
                "GET " + RepoPath + "/commits/" + Head + "/statuses", "GET " + PrPath + "/statuses",
                "GET " + EvaluationsPath, "GET " + PrPath + "/commits",
            ],
            requests.Select(Route));
        Assert.Equal($"Bearer {StaleToken}", requests[0].Header("Authorization"));
        Assert.All(requests.Skip(1), request => Assert.Equal($"Bearer {Token}", request.Header("Authorization")));
        Assert.All(requests, request =>
        {
            var url = request.Url.AbsoluteUri;
            var onAPI = url.StartsWith(Api + "/fabrikam/", StringComparison.Ordinal);
            var onProfile = url.StartsWith(ProfileHost + "/_apis/", StringComparison.Ordinal);
            Assert.True(request.Url.Scheme == "https" && (onAPI || onProfile), url);
            var version = request.Path.EndsWith("/_apis/policy/evaluations", StringComparison.Ordinal) ? "7.1-preview.1" : "7.1";
            Assert.True(Query(request, "api-version").SequenceEqual([version]), url);
            Assert.DoesNotContain(Token, url, StringComparison.Ordinal);
            Assert.DoesNotContain(StaleToken, url, StringComparison.Ordinal);
        });
        Assert.Equal([$"vstfs:///CodeReview/CodeReviewId/{ProjectID}/7"], Query(requests[6], "artifactId"));
        Assert.DoesNotContain(Token, client.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(StaleToken, client.ToString(), StringComparison.Ordinal);
    }

    // A redirect is followed with the token only on https://dev.azure.com under the request's own organization.
    [Theory]
    [InlineData("https://dev.azure.com/fabrikam/Web/_apis/git/repositories/app/pullrequests/8?api-version=7.1", true)]
    [InlineData("https://dev.azure.com/otherorg/Web/_apis/git/repositories/app/pullrequests/8?api-version=7.1", false)]
    [InlineData("https://dev.azure.com/fabrikam/%2E%2E/otherorg/Web/_apis/git/repositories/app/pullrequests/8", false)]
    [InlineData("https://evil.example/fabrikam/Web/_apis/git/repositories/app/pullrequests/8?api-version=7.1", false)]
    [InlineData("http://dev.azure.com/fabrikam/Web/_apis/git/repositories/app/pullrequests/8?api-version=7.1", false)]
    [InlineData("https://app.vssps.visualstudio.com/_apis/profile/profiles/me?api-version=7.1", false)]
    public async Task Redirects(string target, bool isFollowed)
    {
        using var stub = new StubHandler(request => request.Path switch
        {
            PrPath => StubReply.Redirect(target),
            PolicyPath => StubReply.Json(Empty),
            _ => StubReply.Json(PullRequest(id: 8)),
        });
        var client = Client(stub);

        if (isFollowed)
        {
            // Positive control: the stub redirects.
            Assert.Equal(8, (await client.PullRequestAsync(7, Repo, Ct)).Number);
            Assert.Equal(
                ["GET " + PrPath, "GET " + RepoPath + "/pullrequests/8", "GET " + PolicyPath],
                stub.Requests.Select(Route));
            // HostingHttp puts the token back on a redirect it follows.
            Assert.Equal($"Bearer {Token}", stub.Requests[1].Header("Authorization"));
        }
        else
        {
            await Assert.ThrowsAsync<HostingError>(() => client.PullRequestAsync(7, Repo, Ct));
            // Nothing reaches the target.
            Assert.Equal([Api + PrPath + "?api-version=7.1"], stub.Requests.Select(request => request.Url.AbsoluteUri));
        }
    }

    // The token's organization prefix: none for an organization that hides a dot segment or cannot be decoded.
    [Theory]
    [InlineData("fabrikam", "/fabrikam")]
    [InlineData("..%2Fx", null)]
    [InlineData("..%2Fx%FF", null)]
    [InlineData("..%2F%CC%81x", null)]
    [InlineData("fab%FF", null)]
    [InlineData("%C0%AE%C0%AE", null)]
    public void OrganizationPrefix(string organization, string? prefix) =>
        Assert.Equal(prefix, AzureDevOpsClient.AllowedPrefix(new Uri($"https://dev.azure.com/{organization}/_apis/projects")));

    // A profile request's redirect out of /_apis on its own origin is not followed.
    [Fact]
    public async Task ProfileRedirectStaysUnderApis()
    {
        const string target = "https://app.vssps.visualstudio.com/other/profile/me";
        using var stub = new StubHandler(request => request.Path == ProfilePath
            ? StubReply.Redirect(target)
            : StubReply.Json(Profile));

        await Assert.ThrowsAsync<HostingError>(() => Client(stub).CurrentUserAsync(Ct));
        Assert.Equal([ProfilePath], stub.Requests.Select(request => request.Path));
    }

    // A continuation token holding a URL or junk only fills the continuationToken query parameter of the same URL
    // (api-version still once), and a repeated token stops paging.
    [Fact]
    public async Task ContinuationKeepsTheOrigin()
    {
        const string foreign = "https://evil.example/fabrikam/Web/_apis/git/repositories/app/pullrequests/7/commits?api-version=7.1";
        const string junk = "x&api-version=1.0#f";
        static string Commit(int n) =>
            $$"""{"commitId": "{{new string((char)('0' + n), 40)}}", "comment": "c{{n.ToString(CultureInfo.InvariantCulture)}}"}""";
        static StubReply Answer(string next, int n) =>
            StubReply.Json(List(Commit(n)), headers: new Dictionary<string, string> { ["x-ms-continuationtoken"] = next });
        using var stub = new StubHandler(request => Query(request, "continuationToken") switch
        {
            [] => Answer(foreign, 1),
            [foreign] => Answer(junk, 2),
            _ => Answer(junk, 3),
        });

        var commits = await Client(stub).PullRequestCommitsAsync(7, Repo, Ct);

        // Oldest first.
        Assert.Equal(["c3", "c2", "c1"], commits.Select(commit => commit.Commit.Message));
        var requests = stub.Requests;
        Assert.Equal([[], [foreign], [junk]], requests.Select(request => Query(request, "continuationToken")));
        Assert.All(requests, request =>
        {
            Assert.True(request.Url is { Scheme: "https", Host: "dev.azure.com" }, request.Url.AbsoluteUri);
            Assert.Equal(PrPath + "/commits", request.Path);
            Assert.Equal(["7.1"], Query(request, "api-version"));
            Assert.Equal(["100"], Query(request, "$top"));
        });
    }

    // Merge

    /// <summary>Pull request #7 reads <paramref name="first"/> once, then each of <paramref name="polls"/> in turn (the
    /// last repeats); its PATCH answers <paramref name="patch"/> and no merge strategy policy applies.</summary>
    private static StubHandler MergeServer(StubReply patch, string? first = null, string[]? polls = null)
    {
        first ??= PullRequest();
        polls ??= [];
        var reads = 0;
        return new StubHandler(request =>
        {
            switch (Route(request))
            {
                case "GET " + PrPath:
                    var n = Interlocked.Increment(ref reads) - 1;
                    return StubReply.Json(n == 0 || polls.Length == 0 ? first : polls[Math.Min(n - 1, polls.Length - 1)]);
                case "PATCH " + PrPath:
                    return patch;
                case "GET " + PolicyPath:
                    return StubReply.Json(Empty);
                default:
                    return NotFound();
            }
        });
    }

    // A merge PATCHes pullrequests/<n>?api-version=7.1 with status completed, the full head just read and the
    // strategy, then reads the pull request until it is completed.
    [Fact]
    public async Task MergeSendsHeadAndPolls()
    {
        using var stub = MergeServer(
            StubReply.Json(PullRequest(mergeStatus: "queued")),
            polls: [PullRequest(mergeStatus: "queued"), PullRequest(status: "completed")]);

        await Client(stub).MergeAsync(7, Repo, HostedMergeMethod.Merge, Head[..12], Ct);

        var requests = stub.Requests;
        Assert.Equal(
            ["GET " + PrPath, "GET " + PolicyPath, "PATCH " + PrPath, "GET " + PrPath, "GET " + PrPath],
            requests.Select(Route));
        Assert.Equal(Api + PrPath + "?api-version=7.1", requests[2].Url.AbsoluteUri);
        AssertJson(
            $$"""
            {"status": "completed", "lastMergeSourceCommit": {"commitId": "{{Head}}"},
             "completionOptions": {"mergeStrategy": "noFastForward"} }
            """,
            Json(requests[2]));
    }

    // A merge is refused as headChanged when the head moved, with no PATCH sent.
    [Fact]
    public async Task MergeRefusedWhenHeadMoved()
    {
        using var stub = MergeServer(StubReply.Json(PullRequest(status: "completed")));

        Assert.Equal(
            HostingError.HeadChanged(),
            await Assert.ThrowsAsync<HostingError>(
                () => Client(stub).MergeAsync(7, Repo, HostedMergeMethod.Merge, "fff000fff000", Ct)));
        // No PATCH sent.
        Assert.Equal(["GET " + PrPath], stub.Requests.Select(Route));
    }

    // A stale mergeStatus failure on the PATCH answer (an earlier attempt's) is not judged: a completed read after it
    // is a success.
    [Fact]
    public async Task StaleFailureOnThePatchAnswer()
    {
        using var stub = MergeServer(
            StubReply.Json(PullRequest(mergeStatus: "failure", failure: "An earlier attempt failed.")),
            polls: [PullRequest(status: "completed")]);

        await Client(stub).MergeAsync(7, Repo, HostedMergeMethod.Merge, Head, Ct);

        Assert.Equal(["GET", "GET", "PATCH", "GET"], stub.Requests.Select(request => request.Method));
    }

    // A read after the PATCH with conflicts is validationFailed with its mergeFailureMessage.
    [Fact]
    public async Task PollWithConflicts()
    {
        const string message = "Merge conflicts in src/app.swift.";
        using var stub = MergeServer(
            StubReply.Json(PullRequest(mergeStatus: "queued")),
            polls: [PullRequest(mergeStatus: "conflicts", failure: message)]);

        Assert.Equal(
            HostingError.ValidationFailed(message),
            await Assert.ThrowsAsync<HostingError>(() => Client(stub).MergeAsync(7, Repo, HostedMergeMethod.Merge, Head, Ct)));
        Assert.Equal(["GET", "GET", "PATCH", "GET"], stub.Requests.Select(request => request.Method));
    }

    // Threads

    private static string Comment(
        long id, long parent = 0, string text = "Text", string type = "text", int minute = 0, bool deleted = false)
    {
        var at = $"2026-11-02T10:{minute.ToString("00", CultureInfo.InvariantCulture)}:00.1234567Z";
        return FormattableString.Invariant($$"""
            {"id": {{id}}, "parentCommentId": {{parent}}, "author": {{Me}}, "content": "{{text}}",
             "publishedDate": "{{at}}", "lastUpdatedDate": "{{at}}", "lastContentUpdatedDate": "{{at}}",
             "commentType": "{{type}}"{{(deleted ? ", \"isDeleted\": true" : "")}}}
            """);
    }

    private static string Thread(
        int id, string[] comments, string? status = "active", string? context = null, string properties = "{}",
        bool deleted = false)
    {
        var statusField = status is null ? "" : $"\"status\": \"{status}\", ";
        var contextField = context is null ? "" : $"\"threadContext\": {context}, ";
        return FormattableString.Invariant($$"""
            {"id": {{id}}, "publishedDate": "2026-11-02T10:00:00.1234567Z", "lastUpdatedDate": "2026-11-02T10:00:00.1234567Z",
             "comments": [{{string.Join(", ", comments)}}], {{statusField}}
             {{contextField}}"properties": {{properties}}, "identities": null,
             "isDeleted": {{(deleted ? "true" : "false")}}}
            """);
    }

    private static string Context(string path, string side, int start, int end) => FormattableString.Invariant($$"""
        {"filePath": "{{path}}", "{{side}}FileStart": {"line": {{start}}, "offset": 1}, "{{side}}FileEnd": {"line": {{end}}, "offset": 5} }
        """);

    /// <summary>A PR-level thread 1 (root, reply, reply of the reply); file threads 2 (right side, lines 10-12, fixed,
    /// with a deleted reply), 3 (left side, line 4, wontFix), 4 closed, 5 byDesign, 6 pending (with a comment id of
    /// 1 &lt;&lt; 20) and 8 active; a system thread 9 (property and comment type), a thread 10 with a system comment only,
    /// and a deleted thread 11.</summary>
    private static string Threads()
    {
        var file = Context("/src/app.swift", "right", 2, 2);
        return List(
            Thread(1, [Comment(1, minute: 1), Comment(2, parent: 1, minute: 2), Comment(3, parent: 2, minute: 3)]),
            Thread(2, [
                Comment(1, text: "Rename this", minute: 4), Comment(2, parent: 1, text: "Done", minute: 5),
                Comment(3, parent: 1, text: "Gone", minute: 6, deleted: true),
            ], status: "fixed", context: Context("/src/app.swift", "right", 10, 12)),
            Thread(3, [Comment(1, minute: 7)], status: "wontFix", context: Context("/src/old.swift", "left", 4, 4)),
            Thread(4, [Comment(1, minute: 8)], status: "closed", context: file),
            Thread(5, [Comment(1, minute: 9)], status: "byDesign", context: file),
            Thread(6, [Comment(1, minute: 10), Comment(1L << 20, parent: 1, minute: 11)], status: "pending", context: file),
            Thread(8, [Comment(1, minute: 12)], status: "active", context: file),
            Thread(9, [Comment(1, text: "Jane Doe voted 10", type: "system", minute: 13)], status: null,
                properties: """{"CodeReviewThreadType": {"$type": "System.String", "$value": "VoteUpdate"}, "CodeReviewVoteResult": {"$type": "System.String", "$value": "10"}}"""),
            Thread(10, [Comment(1, text: "Jane Doe pushed", type: "system", minute: 14)], status: null),
            Thread(11, [Comment(1, text: "Deleted thread", minute: 15)], deleted: true));
    }

    private static long Id(long thread, long comment) => thread << 20 | comment;

    // Threads map into combined ids (thread << 20 | comment): the PR-level thread into general comments with their
    // direct parents, file threads on either side into review comments, statuses into resolved flags; system, deleted
    // and out-of-range entries are skipped.
    [Fact]
    public async Task ThreadsIntoCombinedIDs()
    {
        var threads = Threads();
        using var stub = new StubHandler(request => request.Path == PrPath + "/threads" ? StubReply.Json(threads) : NotFound());
        var client = Client(stub);

        var general = await client.CommentsAsync(new HostedItem.PullRequest(7), Repo, Ct);
        Assert.Equal([Id(1, 1), Id(1, 2), Id(1, 3)], general.Select(comment => comment.Id));
        Assert.Equal([null, Id(1, 1), Id(1, 2)], general.Select(comment => comment.ParentID));
        Assert.Equal(["1", "1", "1"], general.Select(comment => comment.HostKey));
        Assert.True(general[0] is { Resolvable: true, Resolved: false });

        var inline = await client.ReviewCommentsAsync(7, Repo, Ct);
        Assert.Equal([Id(2, 1), Id(2, 2), Id(3, 1), Id(4, 1), Id(5, 1), Id(6, 1), Id(8, 1)], inline.Select(comment => comment.Id));
        var (root, reply, left) = (inline[0], inline[1], inline[2]);
        Assert.True(root is { Path: "src/app.swift", Side: "RIGHT", Line: 12, StartLine: 10 }, $"{root}");
        Assert.True(root.InReplyToID is null && reply.InReplyToID == Id(2, 1) && reply.Body == "Done", $"{reply}");
        Assert.True(left is { Path: "src/old.swift", Side: "LEFT", Line: 4, StartLine: null }, $"{left}");

        var states = await client.ReviewThreadStatesAsync(7, Repo, Ct);
        Assert.Equal(new[] { 2, 3, 4, 5, 6, 8 }.Select(id => $"fabrikam/Web/app#7/{id}"), states.Select(state => state.Id));
        Assert.Equal([true, true, true, true, false, false], states.Select(state => state.IsResolved));
        Assert.Equal(
            [Id(2, 1), Id(3, 1), Id(4, 1), Id(5, 1), Id(6, 1), Id(8, 1)],
            states.Select(state => state.RootCommentID));
    }

    // Small reads and writes

    // currentUser reads profiles/me: login the email address, reviewerID the profile's GUID.
    [Fact]
    public async Task CurrentUserFromProfile()
    {
        using var stub = new StubHandler(_ => StubReply.Json(Profile));

        var user = await Client(stub).CurrentUserAsync(Ct);

        Assert.True(user is { Login: "jane@example.com", Name: "Jane Doe", ReviewerID: MeID }, $"{user}");
        Assert.Equal([ProfileHost + ProfilePath + "?api-version=7.1"], stub.Requests.Select(request => request.Url.AbsoluteUri));
    }

    // The clone list reads the member's organizations, each one's repositories, skips a disabled repository and an
    // organization it cannot read, sorted by full name.
    [Fact]
    public async Task CloneList()
    {
        static string Repository(string name, bool disabled = false) => $$"""
            {"id": "id-{{name}}", "name": "{{name}}", "project": {"id": "{{ProjectID}}", "name": "Web", "visibility": "private"},
             "remoteUrl": "https://fabrikam@dev.azure.com/fabrikam/Web/_git/{{name}}", "defaultBranch": "refs/heads/main",
             "isDisabled": {{(disabled ? "true" : "false")}}}
            """;
        using var stub = new StubHandler(request => request.Path switch
        {
            ProfilePath => StubReply.Json(Profile),
            "/_apis/accounts" => StubReply.Json(List(
                """{"accountId": "1", "accountUri": "https://fabrikam.vssps.visualstudio.com/", "accountName": "fabrikam"}""",
                """{"accountId": "2", "accountUri": "https://contoso.vssps.visualstudio.com/", "accountName": "contoso"}""")),
            "/fabrikam/_apis/git/repositories" =>
                StubReply.Json(List(Repository("docs"), Repository("old", disabled: true), Repository("app"))),
            _ => StubReply.Json(Error("TF400813: not authorized."), 403),
        });

        var repos = await Client(stub).UserRepositoriesAsync(Ct);

        Assert.Equal(["fabrikam/Web/app", "fabrikam/Web/docs"], repos.Select(repo => repo.FullName));
        Assert.True(repos[0] is { CloneURL: "https://fabrikam@dev.azure.com/fabrikam/Web/_git/app", IsPrivate: true }, $"{repos[0]}");
        var requests = stub.Requests;
        Assert.Equal(
            [ProfilePath, "/_apis/accounts", "/fabrikam/_apis/git/repositories", "/contoso/_apis/git/repositories"],
            requests.Select(request => request.Path));
        Assert.Equal([MeID], Query(requests[1], "memberId"));
    }

    // Windows row (no Mac counterpart: the Mac clones any https remote URL): a repository whose remote URL does not
    // parse is listed from its project and name only when that URL is https on dev.azure.com or a plain
    // <org>.visualstudio.com without a password; another host or a password drops it.
    [Fact]
    public void CloneFallbackKeepsAzureLinksOnly()
    {
        static HostedCloneRepository? Clone(string link) => AzureDevOpsClient.CloneRepository(
            new AzureDevOpsRepository("id-app", "app", new AzureDevOpsProject(ProjectID, "Web", "private"), link),
            "fabrikam");

        Assert.Equal("fabrikam/Web/app", Clone("https://dev.azure.com/fabrikam/Web/app")?.FullName);
        Assert.Equal("fabrikam/Web/app", Clone("https://fabrikam.visualstudio.com/x")?.FullName);
        Assert.Null(Clone("https://other.example/x"));
        Assert.Null(Clone("https://user:pw@dev.azure.com/fabrikam/Web/app"));
        Assert.Null(Clone("https://user:pw@dev.azure.com/fabrikam/Web/_git/app"));
    }

    /// <summary>Answers the profile, the vote with <paramref name="vote"/>, and a new thread.</summary>
    private static StubHandler ReviewServer(StubReply vote) => new(request => Route(request) switch
    {
        "GET " + ProfilePath => StubReply.Json(Profile),
        "PUT " + PrPath + "/reviewers/" + MeID => vote,
        "POST " + PrPath + "/threads" => StubReply.Json(Thread(42, [Comment(1, text: "Looks good", minute: 1)])),
        _ => NotFound(),
    });

    // Approving PUTs a vote of 10 for the token's user, then posts the body as a new thread.
    [Fact]
    public async Task ApproveVotesThenPosts()
    {
        using var stub = ReviewServer(StubReply.Json($$"""{"vote": 10, "id": "{{MeID}}", "displayName": "Jane Doe"}"""));

        var review = await Client(stub).ReviewAsync(7, Repo, HostedReviewEvent.Approve, "Looks good", Ct);

        Assert.Equal("APPROVED", review.State);
        var requests = stub.Requests;
        Assert.Equal(
            ["GET " + ProfilePath, "PUT " + PrPath + "/reviewers/" + MeID, "POST " + PrPath + "/threads"],
            requests.Select(Route));
        AssertJson($$"""{"vote": 10, "id": "{{MeID}}"}""", Json(requests[1]));
        Assert.Equal("Looks good", Json(requests[2])["comments"]?[0]?["content"]?.GetValue<string>());
    }

    // A refused vote (400) is validationFailed with Azure's message, and the body is never posted.
    [Fact]
    public async Task RefusedVotePostsNothing()
    {
        const string message = "TF401181: The pull request cannot be edited due to its state.";
        using var stub = ReviewServer(StubReply.Json(Error(message), 400));

        Assert.Equal(
            HostingError.ValidationFailed(message),
            await Assert.ThrowsAsync<HostingError>(
                () => Client(stub).ReviewAsync(7, Repo, HostedReviewEvent.Approve, "Looks good", Ct)));
        Assert.DoesNotContain(stub.Requests, request => request.Method == "POST");
    }

    // setReviewThread PATCHes the repository, pull request and thread its state's id names; an id that is not such a
    // key, or names an invalid repository path, is refused unsent; a reply takes that key or the plain thread id as its
    // hostKey, never another pull request's.
    [Fact]
    public async Task SetReviewThreadNeedsAKnownThread()
    {
        using var stub = new StubHandler(request => Route(request) switch
        {
            "PATCH " + PrPath + "/threads/2" or "PATCH " + RepoPath + "/pullrequests/8/threads/2" =>
                StubReply.Json(Thread(2, [Comment(1, minute: 1)], status: "fixed")),
            "POST " + PrPath + "/threads/2/comments" => StubReply.Json(Comment(2, parent: 1, minute: 2)),
            _ => NotFound(),
        });
        var client = Client(stub);
        static HostedReviewThreadState State(string id) => new(id, false, false, true, true);

        foreach (var id in (string[])[
                     "2", "", "fabrikam/Web#7/2", "fabrikam/Web/app/x#7/2", "fabrikam/Web/app#0/2", "fabrikam/Web/app#7/x",
                     "fabrikam/Web/app#7/2/3", "fabrikam/Web/app#7#2", "fabrikam//app#7/2", "bad org/Web/app#7/2",
                     "fabrikam/%2E%2E/app#7/2", "fabrikam/Web/app#7/x/2", "fabrikam/%ZZ/Web/app#7/2",
                 ])
        {
            var error = await Record.ExceptionAsync(() => client.SetReviewThreadAsync(State(id), true, Ct));
            Assert.True(error is HostingError, $"{id}: {error}");
        }

        // Refused unsent.
        Assert.Empty(stub.Requests);

        Assert.True(await client.SetReviewThreadAsync(State("fabrikam/Web/app#7/2"), true, Ct));
        var patch = stub.Requests[^1];
        Assert.Equal("PATCH " + PrPath + "/threads/2", Route(patch));
        Assert.Equal(["7.1"], Query(patch, "api-version"));
        AssertJson("""{"status": "fixed"}""", Json(patch));
        await client.SetReviewThreadAsync(State("fabrikam/Web/app#8/2"), false, Ct);
        Assert.Equal("PATCH " + RepoPath + "/pullrequests/8/threads/2", Route(stub.Requests[^1]));
        AssertJson("""{"status": "active"}""", Json(stub.Requests[^1]));

        var root = Id(2, 1);
        foreach (var key in (string[])["fabrikam/Web/app#7/2", "2"])
        {
            var reply = await client.ReplyAsync(new HostedThreadRef(root, key), 7, Repo, "Done", Ct);
            Assert.True(reply.Id == Id(2, 2) && reply.InReplyToID == root, $"{key}: {reply}");
        }

        var sent = stub.Requests.Count;
        foreach (var key in (string[])["fabrikam/Web/app#8/2", "fabrikam/Web/app#7/3", "fabrikam/Web/other#7/2", "3"])
        {
            var error = await Record.ExceptionAsync(
                () => client.ReplyAsync(new HostedThreadRef(root, key), 7, Repo, "Done", Ct));
            Assert.True(error is HostingError, $"{key}: {error}");
        }

        // Refused unsent.
        Assert.Equal(sent, stub.Requests.Count);
    }

    // A blocking merge strategy policy on the target branch narrows allowedMergeMethods, and a merge with a method it
    // does not allow is refused unsent.
    [Fact]
    public async Task MergeStrategyPolicy()
    {
        static string Policy(string reference, bool squash, bool noFastForward, bool rebase, bool enabled = true, bool blocking = true)
        {
            static string Bool(bool value) => value ? "true" : "false";
            return $$"""
                {"isEnabled": {{Bool(enabled)}}, "isBlocking": {{Bool(blocking)}}, "isDeleted": false, "id": 3, "revision": 1,
                 "type": {"id": "fa4e907d-c16b-4a4c-9dfa-4916e5d171ab", "displayName": "Require a merge strategy"},
                 "settings": {"allowSquash": {{Bool(squash)}}, "allowNoFastForward": {{Bool(noFastForward)}}, "allowRebase": {{Bool(rebase)}},
                              "allowRebaseMerge": false,
                              "scope": [{"refName": "{{reference}}", "matchKind": "Exact", "repositoryId": "{{RepositoryID}}"}]} }
                """;
        }

        using var stub = new StubHandler(request => Route(request) switch
        {
            "GET " + PrPath => StubReply.Json(PullRequest()),
            "GET " + PolicyPath => StubReply.Json(List(
                Policy("refs/heads/main", squash: true, noFastForward: false, rebase: false),
                Policy("refs/heads/main", squash: true, noFastForward: true, rebase: true, blocking: false),
                Policy("refs/heads/release", squash: false, noFastForward: false, rebase: true))),
            _ => NotFound(),
        });
        var client = Client(stub);

        Assert.Equal([HostedMergeMethod.Squash], (await client.PullRequestAsync(7, Repo, Ct)).AllowedMergeMethods);
        Assert.Equal(["fa4e907d-c16b-4a4c-9dfa-4916e5d171ab"], Query(stub.Requests[1], "policyType"));
        await Assert.ThrowsAsync<HostingError>(() => client.MergeAsync(7, Repo, HostedMergeMethod.Merge, Head, Ct));
        // Refused unsent.
        Assert.DoesNotContain(stub.Requests, request => request.Method == "PATCH");
    }

    // createPullRequest refuses a description over 4000 characters unsent.
    [Fact]
    public async Task CreatePullRequestRefusesLongDescription()
    {
        using var stub = new StubHandler(_ => NotFound());
        var pull = new NewPullRequest("Add feature", "feature", "main", new string('a', 4001));

        await Assert.ThrowsAsync<HostingError>(() => Client(stub).CreatePullRequestAsync(pull, Repo, Ct));
        Assert.Empty(stub.Requests);
    }

    // Comment interactions

    // Comment writes split the combined id into thread and comment: a general reply, resolving, editing, deleting,
    // liking and unliking each go to their own URL and body; a new inline thread names its side's lines, the file's
    // change tracking id and the last iteration; a refused delete is Azure's message; bad ids, an issue, a review
    // comment's ref where a general one is needed, another reaction kind and a range across sides are refused unsent.
    [Fact]
    public async Task CommentWrites()
    {
        const string deleteRefused = "TF401181: The comment cannot be deleted because it has replies.";
        const string threads = PrPath + "/threads";
        using var stub = new StubHandler(request =>
        {
            switch (Route(request))
            {
                case "POST " + threads + "/1/comments":
                    return StubReply.Json(Comment(4, parent: 2, text: "Thanks", minute: 4));
                case "PATCH " + threads + "/1":
                    return StubReply.Json(Thread(1, [Comment(1, minute: 1)], status: "fixed"));
                case "PATCH " + PrPath:
                    return StubReply.Json(PullRequest());
                case "PATCH " + threads + "/1/comments/2":
                    return StubReply.Json(Comment(2, parent: 1, text: "Edited", minute: 2));
                case "DELETE " + threads + "/1/comments/2" or "POST " + threads + "/1/comments/2/likes"
                    or "DELETE " + threads + "/1/comments/2/likes":
                    return StubReply.Json("");
                case "DELETE " + threads + "/1/comments/3":
                    return StubReply.Json(
                        Error(deleteRefused, "Microsoft.TeamFoundation.Git.Server.GitPullRequestCommentCannotBeDeleted"), 400);
                case "GET " + PrPath + "/iterations":
                    return StubReply.Json(List("""{"id": 1}""", """{"id": 3}""", """{"id": 2}"""));
                case "GET " + PrPath + "/iterations/3/changes":
                    return StubReply.Json("""
                        {"changeEntries": [
                          {"changeTrackingId": 5, "changeId": 1, "item": {"objectId": "a1", "path": "/src/app.swift"}, "changeType": "edit"},
                          {"changeTrackingId": 6, "changeId": 2, "item": {"objectId": "a2", "path": "/src/old.swift"}, "changeType": "edit"}]}
                        """);
                case "POST " + threads:
                    var context = (Json(request)["threadContext"] ?? new JsonObject()).ToJsonString();
                    return StubReply.Json(Thread(12, [Comment(1, text: "Nit", minute: 5)], context: context));
                default:
                    return NotFound();
            }
        });
        var client = Client(stub);
        var id = Id(1, 2);
        var general = new HostedCommentRef(HostedCommentKind.General, id, "1");
        var review = new HostedCommentRef(HostedCommentKind.Review, id, "1");
        var item = new HostedItem.PullRequest(7);
        var newSide = new HostedInlinePosition(
            Path: "src/app.swift", OldLine: null, NewLine: 12, LineKind: HostedLineKind.Added, HeadSHA: Head, StartNewLine: 10);
        var oldSide = new HostedInlinePosition(
            Path: "src/old.swift", OldLine: 4, NewLine: 6, LineKind: HostedLineKind.Removed, HeadSHA: Head);
        static string Inline(string side, int start, int end, int tracking) => FormattableString.Invariant($$"""
            {"comments": [{"parentCommentId": 0, "content": "Nit", "commentType": 1}], "status": 1,
             "threadContext": {"filePath": "/src/{{(side == "right" ? "app" : "old")}}.swift",
                               "{{side}}FileStart": {"line": {{start}}, "offset": 1}, "{{side}}FileEnd": {"line": {{end}}, "offset": 1} },
             "pullRequestThreadContext": {"changeTrackingId": {{tracking}},
                                          "iterationContext": {"firstComparingIteration": 1, "secondComparingIteration": 3} } }
            """);

        // Each write, the request it must send last (null: refused, nothing sent) and its JSON body (null: none), and
        // the error it must throw (null: none).
        (string Name, Func<AzureDevOpsClient, Task> Run, string? Route, string? Body, HostingError? Error)[] writes =
        [
            ("general reply", async c =>
            {
                var reply = await c.ReplyAsync(general, item, Repo, "Thanks", Ct);
                Assert.True(
                    reply is { Id: (1L << 20) | 4, HostKey: "1", ViewerCanEdit: true, ViewerCanDelete: true } && reply.ParentID == id,
                    $"{reply}");
            }, "POST " + threads + "/1/comments", """{"content": "Thanks", "parentCommentId": 2, "commentType": 1}""", null),
            ("resolve", async c => Assert.True(await c.SetGeneralThreadAsync(general, item, Repo, true, Ct)),
                "PATCH " + threads + "/1", """{"status": "fixed"}""", null),
            ("edit", c => c.EditCommentAsync(review, item, Repo, "Edited", Ct),
                "PATCH " + threads + "/1/comments/2", """{"content": "Edited"}""", null),
            ("delete", c => c.DeleteCommentAsync(general, item, Repo, Ct), "DELETE " + threads + "/1/comments/2", null, null),
            ("like", c => c.AddReactionAsync("+1", general, item, Repo, Ct), "POST " + threads + "/1/comments/2/likes", null, null),
            ("unlike", c => c.RemoveReactionAsync("+1", review, item, Repo, Ct), "DELETE " + threads + "/1/comments/2/likes", null, null),
            ("inline, new side", async c =>
            {
                var root = await c.CreateInlineCommentAsync(newSide, 7, Repo, "Nit", Ct);
                Assert.True(
                    root is { Id: (12L << 20) | 1, Path: "src/app.swift", Side: "RIGHT", Line: 12, StartLine: 10 },
                    $"{root}");
                Assert.True(root is { ViewerCanEdit: true, HostKey: "12" }, $"{root}");
            }, "POST " + threads, Inline("right", 10, 12, 5), null),
            ("inline, old side", async c =>
            {
                var root = await c.CreateInlineCommentAsync(oldSide, 7, Repo, "Nit", Ct);
                Assert.True(root is { Path: "src/old.swift", Side: "LEFT", Line: 4, StartLine: null }, $"{root}");
            }, "POST " + threads, Inline("left", 4, 4, 6), null),
            ("description", c => c.EditDescriptionAsync(item, Repo, "New", Ct), "PATCH " + PrPath, """{"description": "New"}""", null),
            ("description over 4000 characters", c => c.EditDescriptionAsync(item, Repo, new string('a', 4001), Ct), null, null, null),
            ("delete refused", c => c.DeleteCommentAsync(new HostedCommentRef(HostedCommentKind.General, Id(1, 3)), item, Repo, Ct),
                "DELETE " + threads + "/1/comments/3", null, HostingError.ValidationFailed(deleteRefused)),
            ("no thread", c => c.EditCommentAsync(new HostedCommentRef(HostedCommentKind.General, 2), item, Repo, "x", Ct), null, null, null),
            ("no comment", c => c.DeleteCommentAsync(new HostedCommentRef(HostedCommentKind.General, 1L << 20), item, Repo, Ct), null, null, null),
            ("negative id", c => c.AddReactionAsync("+1", new HostedCommentRef(HostedCommentKind.General, -id), item, Repo, Ct), null, null, null),
            ("another thread's key", c => c.EditCommentAsync(new HostedCommentRef(HostedCommentKind.General, id, "9"), item, Repo, "x", Ct),
                null, null, null),
            ("issue", c => c.AddReactionAsync("+1", general, new HostedItem.Issue(7), Repo, Ct), null, null, null),
            ("general reply to a review comment", c => c.ReplyAsync(review, item, Repo, "x", Ct), null, null, null),
            ("resolve a review comment's thread", c => c.SetGeneralThreadAsync(review, item, Repo, true, Ct), null, null, null),
            ("another reaction kind", c => c.AddReactionAsync("heart", general, item, Repo, Ct), null, null, null),
            ("range across sides", c => c.CreateInlineCommentAsync(
                new HostedInlinePosition(
                    Path: "src/app.swift", OldLine: null, NewLine: 12, LineKind: HostedLineKind.Added, HeadSHA: Head, StartOldLine: 9),
                7, Repo, "Nit", Ct), null, null, null),
        ];
        foreach (var write in writes)
        {
            var before = stub.Requests.Count;
            if (write.Route is { } route && write.Error is null)
            {
                await write.Run(client);
                Assert.True(stub.Requests.Count > 0, write.Name);
                var last = stub.Requests[^1];
                Assert.True(Route(last) == route, $"{write.Name}: {Route(last)}");
                Assert.True(Query(last, "api-version").SequenceEqual(["7.1"]), write.Name);
                if (write.Body is { } body)
                    AssertJson(body, Json(last), write.Name);
                else
                    Assert.True(last.Body is null, $"{write.Name}: {last.BodyText}");
            }
            else if (write.Error is { } expected)
            {
                var error = await Record.ExceptionAsync(() => write.Run(client));
                Assert.True(expected.Equals(error), $"{write.Name}: {error}");
                Assert.True(write.Route == (stub.Requests.Count > 0 ? Route(stub.Requests[^1]) : null), write.Name);
            }
            else
            {
                var error = await Record.ExceptionAsync(() => write.Run(client));
                Assert.True(error is HostingError, $"{write.Name}: {error}");
                Assert.True(stub.Requests.Count == before, $"{write.Name}: refused unsent");
            }
        }

        const HostingCapabilities comments = HostingCapabilities.GeneralReplies | HostingCapabilities.ResolveGeneralThreads
            | HostingCapabilities.EditComments | HostingCapabilities.DeleteComments | HostingCapabilities.Reactions
            | HostingCapabilities.NewInlineComments | HostingCapabilities.MultiLineInlineComments;
        Assert.True(client.Capabilities.HasFlag(comments));
        Assert.False(client.Capabilities.HasFlag(HostingCapabilities.ItemReactions));
        Assert.Equal(["+1"], client.ReactionKinds);
    }

    // A PR-level thread's root, reply and reply of the reply chain their parent ids; the token's user may edit and
    // delete only their own comments, and likes are one reaction with its count and whether the token's user is among
    // them.
    [Fact]
    public async Task GeneralThreadNesting()
    {
        const string other = "0f6e5b3a-1c2d-4e5f-8a9b-0c1d2e3f4a5b";
        static string Liked(int id, int parent, string author, string[] likes) => FormattableString.Invariant($$"""
            {"id": {{id}}, "parentCommentId": {{parent}}, "author": {{Identity(author == MeID ? "Jane Doe" : "John Roe", author)}},
             "content": "c{{id}}", "publishedDate": "2026-11-02T10:0{{id}}:00.1234567Z", "commentType": "text",
             "usersLiked": [{{string.Join(", ", likes.Select(like => Identity("User", like)))}}]}
            """);
        var threads = List(Thread(1, [
            Liked(1, 0, other, [MeID.ToUpperInvariant(), other]),
            Liked(2, 1, MeID, [other]),
            Liked(3, 2, other, []),
        ]));
        using var stub = new StubHandler(request => request.Path switch
        {
            ProfilePath => StubReply.Json(Profile),
            PrPath + "/threads" => StubReply.Json(threads),
            _ => NotFound(),
        });

        var comments = await Client(stub).CommentsAsync(new HostedItem.PullRequest(7), Repo, Ct);

        Assert.Equal([Id(1, 1), Id(1, 2), Id(1, 3)], comments.Select(comment => comment.Id));
        Assert.Equal([null, Id(1, 1), Id(1, 2)], comments.Select(comment => comment.ParentID));
        Assert.Equal(["1", "1", "1"], comments.Select(comment => comment.HostKey));
        Assert.True(comments[0] is { Resolvable: true, Resolved: false });
        Assert.Equal([false, true, false], comments.Select(comment => comment.ViewerCanEdit));
        Assert.Equal([false, true, false], comments.Select(comment => comment.ViewerCanDelete));
        Assert.Equal([new HostedReaction("+1", 2, true)], comments[0].Reactions);
        Assert.Equal([new HostedReaction("+1", 1, false)], comments[1].Reactions);
        Assert.Empty(comments[2].Reactions);
    }

    // Page data

    /// <summary>A system comment by Azure's service accounts (a group), as the REST reference's sample has
    /// them.</summary>
    private static string SystemComment(string text, int minute) => $$"""
        {"id": 1, "parentCommentId": 0, "author": {"id": "41113706-4320-4083-9150-925feb93fc22", "displayName": "[DefaultCollection]\\Project Collection Service Accounts", "isContainer": true},
         "content": "{{text}}", "publishedDate": "2026-11-03T09:{{minute.ToString("00", CultureInfo.InvariantCulture)}}:00.74Z", "commentType": "system", "usersLiked": []}
        """;

    /// <summary><c>properties</c> with a <c>CodeReviewThreadType</c> of <paramref name="type"/> and
    /// <paramref name="fields"/> (string values, a number as a number).</summary>
    private static string Properties(string type, params (string Name, object Value)[] fields) =>
        "{" + string.Join(", ", ((IEnumerable<(string Name, object Value)>)[("CodeReviewThreadType", type), .. fields])
            .Select(field => $"\"{field.Name}\": " + (field.Value is int number
                ? FormattableString.Invariant($"{{\"$type\": \"System.Int32\", \"$value\": {number}}}")
                : $"{{\"$type\": \"System.String\", \"$value\": \"{field.Value}\"}}"))) + "}";

    // timelineEvents reads the system threads (votes of -5 and 10, from the property before the comment's words, else
    // from those, a reviewer added and one who joined, a push with its commit count, a merge attempt and an unknown type
    // in the comment's escaped words without the actor's name), actors from the properties (a GUID with or without
    // dashes), never the service account group, then the created entry; user and deleted threads are left out.
    [Fact]
    public async Task TimelineFromSystemThreads()
    {
        const string paulk = "b335b0d4578f4944b94ca45216eb1a1a";
        const string paulkGUID = "b335b0d4-578f-4944-b94c-a45216eb1a1a";
        var threads = List(
            Thread(141, [SystemComment("The pull request is mergable and the target commit would be 39f52d2.", 1)], status: null,
                properties: Properties("MergeAttempt", ("CodeReviewMergeStatus", "Succeeded"))),
            Thread(142, [SystemComment("Normal Paulk added Johnnie McLeod as a reviewer", 2)], status: null,
                properties: Properties("ReviewersUpdate",
                    ("CodeReviewReviewersUpdatedAddedDisplayName", "Johnnie McLeod"), ("CodeReviewReviewersUpdatedAddedTfId", "2428198325304a9caeb788d60d57acfd"),
                    ("CodeReviewReviewersUpdatedByDisplayname", "Normal Paulk"), ("CodeReviewReviewersUpdatedByTfId", paulk),
                    ("CodeReviewReviewersUpdatedNumAdded", 1), ("CodeReviewReviewersUpdatedNumRemoved", 0))),
            Thread(143, [SystemComment("Jane Doe joined as a reviewer", 3)], status: null,
                properties: Properties("ReviewersUpdate",
                    ("CodeReviewReviewersUpdatedAddedDisplayName", "Jane Doe"), ("CodeReviewReviewersUpdatedAddedTfId", MeID),
                    ("CodeReviewReviewersUpdatedByDisplayname", "Jane Doe"), ("CodeReviewReviewersUpdatedByTfId", MeID.Replace("-", "", StringComparison.Ordinal)))),
            Thread(144, [SystemComment("Jane Doe voted 10", 4)], status: null,
                properties: Properties("VoteUpdate",
                    ("CodeReviewVotedByDisplayName", "Jane Doe"), ("CodeReviewVotedByTfId", MeID), ("CodeReviewVoteResult", "-5"))),
            Thread(145, [SystemComment("Normal Paulk voted 10", 5)], status: null,
                properties: Properties("VoteUpdate", ("CodeReviewVotedByDisplayName", "Normal Paulk"), ("CodeReviewVotedByTfId", paulkGUID))),
            Thread(146, [SystemComment("The reference refs/heads/feature was updated.", 6)], status: null,
                properties: Properties("RefUpdate",
                    ("CodeReviewRefNewCommitsCount", 2), ("CodeReviewRefUpdatedByDisplayName", "Jane Doe"), ("CodeReviewRefUpdatedByTfId", MeID))),
            Thread(147, [Comment(1, text: "Jane Doe marked it <ready> & done", type: "system", minute: 7)], status: null,
                properties: Properties("IsDraftUpdated")),
            Thread(148, [Comment(1, text: "A user comment", minute: 8)],
                properties: """{"Microsoft.TeamFoundation.Discussion.SupportsMarkdown": {"$type": "System.Int32", "$value": 1}}"""),
            Thread(149, [SystemComment("Jane Doe voted 5", 9)], status: null,
                properties: Properties("VoteUpdate", ("CodeReviewVoteResult", "5")), deleted: true));
        using var stub = new StubHandler(request => request.Path switch
        {
            PrPath => StubReply.Json(PullRequest()),
            PrPath + "/threads" => StubReply.Json(threads),
            _ => NotFound(),
        });
        var client = Client(stub);
        Assert.True(client.Capabilities.HasFlag(HostingCapabilities.TimelineEvents | HostingCapabilities.MergeChecks));

        var events = await client.TimelineEventsAsync(new HostedItem.PullRequest(7), Repo, Ct);

        Assert.Equal(
            ["thread-141", "thread-142", "thread-143", "thread-144", "thread-145", "thread-146", "thread-147", "created"],
            events.Select(entry => entry.Id));
        Assert.Equal(
            [
                "The pull request is mergable and the target commit would be 39f52d2.", "added Johnnie McLeod as a reviewer",
                "joined as a reviewer", "is waiting for the author", "approved", "pushed 2 commits", "marked it <ready> & done",
                "created the pull request",
            ],
            events.Select(entry => entry.Text));
        Assert.Equal(
            ["mergeattempt", "reviewer", "reviewer", "changes_requested", "approved", "commit", "isdraftupdated", "opened"],
            events.Select(entry => entry.Action));
        Assert.Equal("<p>marked it &lt;ready&gt; &amp; done</p>", events[6].TextHTML);
        Assert.Equal(
            [null, "Normal Paulk", "Jane Doe", "Jane Doe", "Normal Paulk", "Jane Doe", "Jane Doe", "Jane Doe"],
            events.Select(entry => entry.Actor?.Login));
        // The same user as the pull request's own `createdBy` (the created entry), whichever form the GUID came in.
        var jane = events[7].Actor;
        Assert.NotNull(jane);
        Assert.True(events[2].Actor == jane && events[3].Actor == jane && events[5].Actor == jane);
        Assert.True(events[1].Actor?.Id == events[4].Actor?.Id && events[1].Actor?.ReviewerID == paulkGUID, $"{events[1].Actor}");
        Assert.Equal(new DateTimeOffset(2026, 11, 3, 9, 1, 0, 740, TimeSpan.Zero), events[0].CreatedAt);
        var created = new DateTimeOffset(2026, 11, 2, 10, 0, 0, 123, TimeSpan.Zero);
        Assert.True(events[7].CreatedAt is { } at && Math.Abs((at - created).TotalSeconds) < 0.001, $"{events[7].CreatedAt:O}");
    }

    // The full thread status is kept next to the resolved flag: on general thread roots (not their replies) and on file
    // thread states, wontFix, byDesign and pending alike.
    [Fact]
    public async Task RawThreadStatusKept()
    {
        var file = Context("/src/app.swift", "right", 2, 2);
        var threads = List(
            Thread(1, [Comment(1, minute: 1)], status: "wontFix"),
            Thread(2, [Comment(1, minute: 2)], status: "byDesign"),
            Thread(3, [Comment(1, minute: 3), Comment(2, parent: 1, minute: 4)], status: "pending"),
            Thread(4, [Comment(1, minute: 5)], status: "wontFix", context: file),
            Thread(5, [Comment(1, minute: 6)], status: "byDesign", context: file),
            Thread(6, [Comment(1, minute: 7)], status: "pending", context: file));
        using var stub = new StubHandler(request => request.Path == PrPath + "/threads" ? StubReply.Json(threads) : NotFound());
        var client = Client(stub);

        var general = await client.CommentsAsync(new HostedItem.PullRequest(7), Repo, Ct);
        Assert.Equal(["wontFix", "byDesign", "pending", null], general.Select(comment => comment.ThreadStatus));
        Assert.Equal([true, true, false, null], general.Select(comment => comment.Resolved));
        var states = await client.ReviewThreadStatesAsync(7, Repo, Ct);
        Assert.Equal(["wontFix", "byDesign", "pending"], states.Select(state => state.Status));
        Assert.Equal([true, true, false], states.Select(state => state.IsResolved));
    }

    // Each reviewer's raw vote (10, 5, 0, -5, -10) and required flag are kept next to the folded state; a reviewer
    // without a vote is PENDING, a declined one is left out.
    [Fact]
    public async Task RawVotesKept()
    {
        static string Reviewer(int n, int vote, bool required, bool declined = false) => FormattableString.Invariant(
            $$"""{"id": "00000000-0000-0000-0000-00000000000{{n}}", "displayName": "R{{n}}", "vote": {{vote}}, "isRequired": {{(required ? "true" : "false")}}, "hasDeclined": {{(declined ? "true" : "false")}}}""");
        var reviewers = "[" + string.Join(", ",
            Reviewer(5, -10, false), Reviewer(1, 10, true), Reviewer(3, 0, true),
            Reviewer(2, 5, false), Reviewer(4, -5, false), Reviewer(6, 0, false, declined: true)) + "]";
        using var stub = new StubHandler(request =>
            request.Path == PrPath ? StubReply.Json(PullRequest(reviewers: reviewers)) : NotFound());

        var reviews = await Client(stub).ReviewsAsync(7, Repo, Ct);

        Assert.Equal(["R1", "R2", "R3", "R4", "R5"], reviews.Select(review => review.User?.Login));
        Assert.Equal([10, 5, 0, -5, -10], reviews.Select(review => review.Vote));
        Assert.Equal(
            ["APPROVED", "APPROVED", "PENDING", "CHANGES_REQUESTED", "CHANGES_REQUESTED"],
            reviews.Select(review => review.State));
        Assert.Equal([true, false, true, false, false], reviews.Select(review => review.IsRequired));
        Assert.Equal(reviews.Count, reviews.Select(review => review.Id).Distinct().Count());
    }

    // Merge checks are the enabled blocking policies' evaluations (passed, failed, pending), then Conflicts for a pull
    // request with conflicts; an evaluation read that fails is no check.
    [Fact]
    public async Task MergeChecksFromPolicies()
    {
        static string Evaluation(string id, string status, string name, bool enabled = true, bool blocking = true) =>
            $$"""{"evaluationId": "{{id}}", "status": "{{status}}", "configuration": {"isEnabled": {{(enabled ? "true" : "false")}}, "isBlocking": {{(blocking ? "true" : "false")}}, "type": {"displayName": "{{name}}"} } }""";
        var evaluations = List(
            Evaluation("e1", "approved", "Minimum number of reviewers"), Evaluation("e2", "rejected", "Build"),
            Evaluation("e3", "running", "Comment requirements"), Evaluation("e4", "rejected", "Work item linking", blocking: false),
            Evaluation("e5", "rejected", "Old policy", enabled: false));
        using var stub = new StubHandler(request => request.Path switch
        {
            PrPath => StubReply.Json(PullRequest(mergeStatus: "conflicts")),
            EvaluationsPath => StubReply.Json(evaluations),
            _ => NotFound(),
        });

        var checks = await Client(stub).MergeChecksAsync(7, Repo, Ct);

        Assert.Equal(
            [
                new HostedMergeCheck("Minimum number of reviewers", "PASSED", Required: true, Blocking: false),
                new HostedMergeCheck("Build", "FAILED", Required: true, Blocking: true),
                new HostedMergeCheck("Comment requirements", "PENDING", Required: true, Blocking: true),
                new HostedMergeCheck("Conflicts", "FAILED", Required: true, Blocking: true),
            ],
            checks);
        Assert.Equal(["7.1-preview.1"], Query(stub.Requests[1], "api-version"));

        using var failing = new StubHandler(request => request.Path switch
        {
            PrPath => StubReply.Json(PullRequest()),
            EvaluationsPath => StubReply.Json(Error("TF500: broken."), 500),
            _ => NotFound(),
        });
        Assert.Empty(await Client(failing).MergeChecksAsync(7, Repo, Ct));
        Assert.Equal(["GET " + PrPath, "GET " + EvaluationsPath], failing.Requests.Select(Route));
    }
}
