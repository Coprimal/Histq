// The GitHub client's review rows: review comments and replies, the GraphQL thread states, the pending review (read,
// writes, routing, merge), comment writes and reactions, the item's reactions, the issue and pull request extras, the
// viewer states and hidden state, hiding, and the thread grouping. GraphQL rows check that values go only in the
// variables, never into the query text. Ported from GitHubClientTests.swift at 76522de, plus Windows rows for a
// redacted and capped GraphQL error and SyntheticIds (no Mac test of its own).
using System.Text.Json.Nodes;

namespace Histq.Core.Tests;

public sealed partial class GitHubClientTests
{
    /// <summary>A GraphQL request's query text, its variables and their <c>input</c>.</summary>
    private static (string Query, JsonObject Variables, JsonNode? Input) GraphQL(StubRequest request)
    {
        var body = request.Body is { Length: > 0 } ? JsonNode.Parse(request.Body)?.AsObject() : null;
        var variables = body?["variables"] as JsonObject ?? [];
        return (body?["query"]?.GetValue<string>() ?? "", variables, variables["input"]);
    }

    private static T Decode<T>(string json) => HostingHttp.Decode<T>(System.Text.Encoding.UTF8.GetBytes(json));

    // Review threads

    // Review comments decode with file, line, reply root, review and HTML; a reply POSTs to the root's /replies.
    [Fact]
    public async Task ReviewCommentsDecodeAndAReplyGoesToTheRootsReplies()
    {
        using var stub = new StubHandler(request => request.Method == "POST"
            ? StubReply.Json("""{"id": 12, "in_reply_to_id": 10, "path": "a.swift", "body": "Done"}""", 201)
            : StubReply.Json("""
                [{"id": 10, "pull_request_review_id": 701, "path": "a.swift", "line": 4, "side": "RIGHT",
                  "body": "Why?", "body_html": "<p>Why?</p>", "created_at": "2026-11-01T10:00:00Z",
                  "user": {"id": 1, "login": "octo"}},
                 {"id": 11, "pull_request_review_id": 702, "in_reply_to_id": 10, "path": "a.swift", "line": null,
                  "original_line": 4, "body_html": "<p>Because</p>"}]
                """));
        var client = Client(stub);

        var comments = await client.ReviewCommentsAsync(7, Repo, Ct);
        var reply = await client.ReplyAsync(new HostedThreadRef(10), 7, Repo, "Done", Ct);

        Assert.Equal(["a.swift", "a.swift"], comments.Select(comment => comment.Path));
        Assert.Equal([4, null], comments.Select(comment => comment.Line));
        Assert.Equal([null, 10], comments.Select(comment => comment.InReplyToID));
        Assert.Equal([701, 702], comments.Select(comment => comment.PullRequestReviewID));
        Assert.Equal(["<p>Why?</p>", "<p>Because</p>"], comments.Select(comment => comment.BodyHTML));
        Assert.Equal(12, reply.Id);
        Assert.Equal(["GET", "POST"], stub.Requests.Select(request => request.Method));
        Assert.Equal(
            ["/repos/octo/hello/pulls/7/comments", "/repos/octo/hello/pulls/7/comments/10/replies"],
            stub.Requests.Select(request => request.Path));
        AssertJson("""{"body": "Done"}""", Body(stub.Requests[1]));
        Assert.All(stub.Requests, request => AssertTokenOnlyInHeader(request));
    }

    public static TheoryData<string, string, string> ThreadStateHosts => new()
    {
        { "github.com", "https://api.github.com/graphql", """{"fullDatabaseId": "10"}""" },
        { "github.com", "https://api.github.com/graphql", """{"fullDatabaseId": 10}""" },
        { "ghe.example.com", "https://ghe.example.com/api/graphql", """{"databaseId": 10}""" },
    };

    // Thread states come from the host's GraphQL endpoint with the token; owner, name and number go in variables.
    // github.com is asked for `fullDatabaseId` alone (a BigInt sent as a string or a number), Enterprise for
    // `databaseId` alone; each row's root id decodes to the same REST id.
    [Theory]
    [MemberData(nameof(ThreadStateHosts))]
    public async Task ThreadStatesUseGraphQLVariables(string host, string endpoint, string rootComment)
    {
        using var stub = new StubHandler(_ => StubReply.Json("""
            {"data": {"repository": {"pullRequest": {"reviewThreads": {
              "nodes": [{"id": "PRRT_1", "isResolved": true, "isOutdated": false, "viewerCanResolve": false,
                         "viewerCanUnresolve": true, "comments": {"nodes": [
            """ + rootComment + """
            ]}}],
              "pageInfo": {"hasNextPage": false, "endCursor": null}}}}}}
            """));
        var client = Client(stub, host);

        var states = await client.ReviewThreadStatesAsync(4242, new HostedRepository(host, "octo", "hello"), Ct);

        Assert.Equal([new HostedReviewThreadState("PRRT_1", true, false, false, true, 10)], states);
        var request = Assert.Single(stub.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(endpoint, request.Url.AbsoluteUri);
        AssertTokenOnlyInHeader(request, host == "github.com" ? "api.github.com" : host);
        var (query, variables, _) = GraphQL(request);
        AssertJson("""{"owner": "octo", "name": "hello", "number": 4242}""", variables);
        foreach (var value in new[] { "octo", "hello", "4242" })
            Assert.DoesNotContain(value, query, StringComparison.Ordinal);
        Assert.Equal(host == "github.com", query.Contains("fullDatabaseId", StringComparison.Ordinal));
        Assert.Equal(host != "github.com", query.Contains("databaseId", StringComparison.Ordinal));
    }

    // Pending review

    // The pending review: one query (values in variables) for the viewer's PENDING review; its comments map as
    // pending, ids in their own band, a removed line's side from its hunk, a reply's root by replyTo, the viewer's
    // rights and reactions as GitHub gives them (none when left out); none is empty with the pull request's key.
    [Fact]
    public async Task ThePendingReviewIsReadFromGraphQL()
    {
        const string Reviews = """
            {"id": "PRR_p", "fullDatabaseId": "90", "comments": {"nodes": [
              {"id": "PRRC_a", "fullDatabaseId": "41", "body": "Root", "bodyHTML": "<p>Root</p>", "path": "a.swift",
               "diffHunk": "@@ -1,2 +1,2 @@\n-old\n+new", "line": 2, "originalLine": 2, "startLine": null,
               "originalStartLine": null, "createdAt": "2026-11-20T10:00:00Z",
               "viewerCanUpdate": true, "viewerCanDelete": true, "viewerCanReact": true,
               "reactionGroups": [{"content": "HEART", "viewerHasReacted": true, "reactors": {"totalCount": 1}},
                                  {"content": "THUMBS_UP", "viewerHasReacted": false, "reactors": {"totalCount": 0}}],
               "author": {"login": "octo", "avatarUrl": null, "databaseId": 1}, "replyTo": null},
              {"id": "PRRC_b", "fullDatabaseId": 42, "body": "Gone line", "path": "a.swift",
               "diffHunk": "@@ -1,2 +1,2 @@\n-old", "line": 1, "createdAt": "2026-11-20T10:01:00Z",
               "author": {"login": "octo"}, "replyTo": {"fullDatabaseId": "41"}},
              {"id": "PRRC_c", "fullDatabaseId": 43, "body": "On a published thread", "path": "a.swift",
               "diffHunk": "@@ -1 +1 @@\n+new", "line": 1, "createdAt": "2026-11-20T10:02:00Z",
               "author": {"login": "octo"}, "replyTo": {"fullDatabaseId": 10}}]}}
            """;
        using var stub = new StubHandler(request =>
        {
            var reviews = GraphQL(request).Variables["number"]?.GetValue<int>() == 7 ? "" : Reviews;
            return StubReply.Json(
                """{"data": {"repository": {"pullRequest": {"id": "PR_node", "reviews": {"nodes": [""" + reviews
                + "]}}}}}");
        });
        var client = Client(stub);

        var review = await client.PendingReviewAsync(5, Repo, Ct);

        Assert.Equal(("PRR_p", 90L, "PR_node"), (review.HostKey, review.ReviewID, review.PullRequestKey));
        Assert.Equal(new long[] { 41, 42, 43 }.Select(HostedPendingReview.Id), review.Comments.Select(comment => comment.Id));
        Assert.All(review.Comments, comment =>
        {
            Assert.True(comment.IsPending);
            Assert.Null(comment.PullRequestReviewID);
            Assert.InRange(comment.Id, HostedPendingReview.IdBase, (1L << 62) - 1);
        });
        var root = review.Comments[0];
        Assert.True(root.ViewerCanEdit && root.ViewerCanDelete && root.ViewerCanReact == true);
        Assert.Equal([new HostedReaction("heart", 1, ViewerReacted: true)], root.Reactions);
        Assert.All(review.Comments.Skip(1), comment =>
        {
            Assert.False(comment.ViewerCanEdit || comment.ViewerCanDelete);
            Assert.False(comment.ViewerCanReact);
            Assert.Empty(comment.Reactions);
        });
        Assert.Equal(["RIGHT", "LEFT", "RIGHT"], review.Comments.Select(comment => comment.Side));
        Assert.Equal([null, HostedPendingReview.Id(41), 10], review.Comments.Select(comment => comment.InReplyToID));
        Assert.Equal(["PRRC_a", "PRRC_b", "PRRC_c"], review.Comments.Select(comment => comment.HostKey));
        Assert.Equal("<p>Root</p>", root.BodyHTML);
        Assert.Equal("octo", root.User?.Login);
        var (query, _, _) = GraphQL(stub.Requests[0]);
        Assert.Contains("reviews(states: [PENDING], first: 1)", query, StringComparison.Ordinal);
        Assert.Contains("ReadPendingReview", query, StringComparison.Ordinal);
        Assert.Contains("viewerCanUpdate viewerCanDelete viewerCanReact", query, StringComparison.Ordinal);
        Assert.Contains("reactionGroups", query, StringComparison.Ordinal);
        Assert.DoesNotContain("octo", query, StringComparison.Ordinal);
        Assert.DoesNotContain("hello", query, StringComparison.Ordinal);

        var none = await client.PendingReviewAsync(7, Repo, Ct);
        Assert.True(none.IsEmpty);
        Assert.Equal("PR_node", none.PullRequestKey);
    }

    /// <summary>The pending review mutations' answers: the field the query names, with its payload.</summary>
    private static StubReply PendingAnswer(StubRequest request, string reviewKey)
    {
        var (query, _, _) = GraphQL(request);
        var field = new[]
        {
            "addPullRequestReviewThreadReply", "addPullRequestReviewThread", "addPullRequestReview",
            "submitPullRequestReview", "deletePullRequestReview",
        }.FirstOrDefault(name => query.Contains(name + "(", StringComparison.Ordinal)) ?? "";
        var payload = field switch
        {
            "addPullRequestReviewThread" => """{"thread": {"id": "PRRT_n"}}""",
            "addPullRequestReviewThreadReply" => """{"comment": {"id": "PRRC_n"}}""",
            _ => $$$"""{"pullRequestReview": {"id": "{{{reviewKey}}}"}}""",
        };
        return StubReply.Json($$$"""{"data": {"{{{field}}}": {{{payload}}}}}""");
    }

    // Pending comments: a first line starts the review in one addPullRequestReview with its thread (no event, no
    // comments); then threads and replies go into it; submit and discard name it; a reply without its thread's key is
    // refused unsent.
    [Fact]
    public async Task PendingCommentsGoIntoThePendingReview()
    {
        using var stub = new StubHandler(request => PendingAnswer(request, "PRR_new"));
        var client = Client(stub);
        var range = new HostedInlinePosition("a.swift", null, 6, HostedLineKind.Added, "cafe", StartNewLine: 4);
        var removed = new HostedInlinePosition("a.swift", 3, null, HostedLineKind.Removed, "cafe");
        var thread = new HostedThreadRef(10, "PRRT_x");

        await client.AddPendingCommentAsync(
            new HostedPendingTarget.Line(range), new HostedPendingReview { PullRequestKey = "PR_node" }, 5, Repo, "First", Ct);
        var pending = new HostedPendingReview { HostKey = "PRR_p", PullRequestKey = "PR_node" };
        await client.AddPendingCommentAsync(new HostedPendingTarget.Line(removed), pending, 5, Repo, "Second", Ct);
        await client.AddPendingCommentAsync(new HostedPendingTarget.Reply(thread), pending, 5, Repo, "Third", Ct);
        await client.SubmitPendingReviewAsync(pending, 5, Repo, HostedReviewEvent.RequestChanges, "Fix these", Ct);
        await client.DiscardPendingReviewAsync(pending, 5, Repo, Ct);

        var sent = stub.Requests.Select(GraphQL).ToList();
        Assert.Equal(5, sent.Count);
        Assert.All(sent, request => Assert.StartsWith("mutation", request.Query, StringComparison.Ordinal));
        Assert.All(stub.Requests, request => Assert.Equal("https://api.github.com/graphql", request.Url.AbsoluteUri));
        Assert.Contains("addPullRequestReview(input:", sent[0].Query, StringComparison.Ordinal);
        AssertJson("""
            {"pullRequestId": "PR_node", "commitOID": "cafe",
             "threads": [{"path": "a.swift", "line": 6, "side": "RIGHT", "startLine": 4, "startSide": "RIGHT", "body": "First"}]}
            """, sent[0].Input);
        Assert.Contains("addPullRequestReviewThread(input:", sent[1].Query, StringComparison.Ordinal);
        AssertJson(
            """{"pullRequestReviewId": "PRR_p", "path": "a.swift", "line": 3, "side": "LEFT", "body": "Second"}""",
            sent[1].Input);
        Assert.Contains("addPullRequestReviewThreadReply(input:", sent[2].Query, StringComparison.Ordinal);
        AssertJson(
            """{"pullRequestReviewId": "PRR_p", "pullRequestReviewThreadId": "PRRT_x", "body": "Third"}""", sent[2].Input);
        Assert.Contains("submitPullRequestReview(input:", sent[3].Query, StringComparison.Ordinal);
        AssertJson("""{"pullRequestReviewId": "PRR_p", "event": "REQUEST_CHANGES", "body": "Fix these"}""", sent[3].Input);
        Assert.Contains("deletePullRequestReview(input:", sent[4].Query, StringComparison.Ordinal);
        AssertJson("""{"pullRequestReviewId": "PRR_p"}""", sent[4].Input);
        Assert.All(sent, request =>
        {
            Assert.DoesNotContain("addPullRequestReviewComment", request.Query, StringComparison.Ordinal);
            Assert.DoesNotContain("comments:", request.Query, StringComparison.Ordinal);
            Assert.DoesNotContain("PRR_p", request.Query, StringComparison.Ordinal);
            Assert.DoesNotContain("First", request.Query, StringComparison.Ordinal);
        });

        // A reply with no review yet: the review first (empty), then the reply into it.
        await client.AddPendingCommentAsync(
            new HostedPendingTarget.Reply(thread), new HostedPendingReview { PullRequestKey = "PR_node" }, 5, Repo,
            "Fourth", Ct);
        var reply = stub.Requests.TakeLast(2).Select(GraphQL).ToList();
        AssertJson("""{"pullRequestId": "PR_node"}""", reply[0].Input);
        Assert.Equal("PRR_new", reply[1].Input?["pullRequestReviewId"]?.GetValue<string>());

        var count = stub.Requests.Count;
        await Assert.ThrowsAsync<HostingError>(() => client.AddPendingCommentAsync(
            new HostedPendingTarget.Reply(new HostedThreadRef(10)), pending, 5, Repo, "No key", Ct));
        await Assert.ThrowsAsync<HostingError>(() => client.SubmitPendingReviewAsync(
            new HostedPendingReview(), 5, Repo, HostedReviewEvent.Comment, null, Ct));
        await Assert.ThrowsAsync<HostingError>(() => client.DiscardPendingReviewAsync(new HostedPendingReview(), 5, Repo, Ct));
        // Refused unsent.
        Assert.Equal(count, stub.Requests.Count);
    }

    // While a pending review exists GitHub routes a new inline comment, a reply and a review through it (the
    // provider's `pending:` routes); without one they stay REST.
    [Fact]
    public async Task ThePendingRoutesGoThroughThePendingReviewOnlyWhileOneExists()
    {
        using var stub = new StubHandler(request =>
        {
            if (request.Path == "/graphql")
                return PendingAnswer(request, "PRR_p");
            if (request.Path.EndsWith("/reviews", StringComparison.Ordinal))
                return StubReply.Json("""{"id": 3, "state": "APPROVED", "user": {"id": 1, "login": "octo"}}""");
            return StubReply.Json("""{"id": 77, "path": "a.swift", "body": "x"}""", 201);
        });
        IHostingProvider client = Client(stub);
        var position = new HostedInlinePosition("a.swift", null, 2, HostedLineKind.Added, "cafe");
        var thread = new HostedThreadRef(10, "PRRT_x");
        var pending = new HostedPendingReview { HostKey = "PRR_p" };
        Assert.True(client.Capabilities.HasFlag(HostingCapabilities.PendingReviews));
        Assert.True(client.RoutesThroughPendingReview);

        await client.CreateInlineCommentAsync(position, 5, Repo, "a", pending: pending, cancellationToken: Ct);
        await client.ReplyAsync(thread, 5, Repo, "b", pending: pending, cancellationToken: Ct);
        await client.ReviewAsync(5, Repo, HostedReviewEvent.Approve, null, pending: pending, cancellationToken: Ct);
        var routed = stub.Requests.Select(GraphQL).ToList();
        Assert.Equal(
            [true, false, false],
            routed.Select(request => request.Query.Contains("addPullRequestReviewThread(input:", StringComparison.Ordinal)));
        Assert.Contains("addPullRequestReviewThreadReply(input:", routed[1].Query, StringComparison.Ordinal);
        Assert.Contains("submitPullRequestReview(input:", routed[2].Query, StringComparison.Ordinal);
        Assert.Equal("APPROVE", routed[2].Input?["event"]?.GetValue<string>());

        var before = stub.Requests.Count;
        await client.CreateInlineCommentAsync(position, 5, Repo, "a", pending: new HostedPendingReview(), cancellationToken: Ct);
        await client.ReplyAsync(thread, 5, Repo, "b", pending: null, cancellationToken: Ct);
        await client.ReviewAsync(
            5, Repo, HostedReviewEvent.Approve, null, pending: new HostedPendingReview(), cancellationToken: Ct);
        Assert.Equal(
            ["POST /repos/octo/hello/pulls/5/comments", "POST /repos/octo/hello/pulls/5/comments/10/replies",
             "POST /repos/octo/hello/pulls/5/reviews"],
            stub.Requests.Skip(before).Select(request => $"{request.Method} {request.Path}"));
    }

    /// <summary>A review comment with only these values set.</summary>
    private static HostedReviewComment ReviewComment(
        long id, long? review = null, long? root = null, string path = "a.swift", string? key = null) =>
        Decode<HostedReviewComment>($$"""{"id": 1, "path": "{{path}}"}""") with
        {
            Id = id, PullRequestReviewID = review, InReplyToID = root, HostKey = key,
        };

    // A pending review merges into the published comments: its own copies there left out, a reply named by its
    // thread's key joined to that root, one without a thread left out.
    [Fact]
    public void APendingReviewMergesIntoThePublishedComments()
    {
        var root = ReviewComment(HostedPendingReview.Id(41), path: "b.swift") with { IsPending = true };
        var reply = ReviewComment(HostedPendingReview.Id(5), path: "", key: "disc-1") with { IsPending = true };
        var lost = ReviewComment(HostedPendingReview.Id(6), path: "", key: "disc-gone") with { IsPending = true };
        var review = new HostedPendingReview { HostKey = "PRR_p", ReviewID = 90, Comments = [root, reply, lost] };
        HostedReviewComment[] published =
        [
            ReviewComment(10, key: "disc-1"), ReviewComment(11, root: 10, key: "disc-1"), ReviewComment(41, review: 90),
            ReviewComment(12, review: 90),
        ];

        var merged = review.Merged(published);

        Assert.Equal([10, 11, root.Id, reply.Id], merged.Select(comment => comment.Id));
        Assert.Equal(10, merged[^1].InReplyToID);
        Assert.Equal("a.swift", merged[^1].Path);
    }

    // A pending id is in its own band: the host's id maps in and back out, and a published id is never pending.
    [Fact]
    public void APendingIdIsInItsOwnBand()
    {
        foreach (var id in new long[] { 0, 41, HostedPendingReview.IdBase - 1 })
        {
            var pending = HostedPendingReview.Id(id);
            Assert.True(HostedPendingReview.IsPending(pending));
            Assert.Equal(id, HostedPendingReview.HostID(pending));
            Assert.False(HostedPendingReview.IsPending(id));
            Assert.Null(HostedPendingReview.HostID(id));
        }

        Assert.False(HostedPendingReview.IsPending(HostedPendingReview.IdBase << 1));
    }

    // A pending comment's edit and delete are GraphQL updatePullRequestReviewComment / deletePullRequestReviewComment
    // on its node id (values in variables), never REST; a published id or one without a node id is refused unsent,
    // and REST edit and delete refuse a pending id unsent.
    [Fact]
    public async Task APendingCommentsEditAndDeleteAreGraphQLOnItsNodeId()
    {
        using var stub = new StubHandler(request => GraphQL(request).Query.Contains("updatePullRequestReviewComment(", StringComparison.Ordinal)
            ? StubReply.Json("""{"data": {"updatePullRequestReviewComment": {"pullRequestReviewComment": {"id": "PRRC_a"}}}}""")
            : StubReply.Json("""{"data": {"deletePullRequestReviewComment": {"clientMutationId": null}}}"""));
        var client = Client(stub);
        var pending = new HostedCommentRef(HostedCommentKind.Review, HostedPendingReview.Id(41), "PRRC_a");

        await client.EditPendingCommentAsync(pending, 5, Repo, "New \"text\"", Ct);
        await client.DeletePendingCommentAsync(pending, 5, Repo, Ct);

        var sent = stub.Requests.Select(GraphQL).ToList();
        Assert.Equal(2, sent.Count);
        Assert.All(stub.Requests, request =>
        {
            Assert.Equal("https://api.github.com/graphql", request.Url.AbsoluteUri);
            AssertTokenOnlyInHeader(request);
        });
        Assert.All(sent, request => Assert.StartsWith("mutation", request.Query, StringComparison.Ordinal));
        Assert.Contains("updatePullRequestReviewComment(input: $input)", sent[0].Query, StringComparison.Ordinal);
        AssertJson("""{"pullRequestReviewCommentId": "PRRC_a", "body": "New \"text\""}""", sent[0].Input);
        Assert.Contains("deletePullRequestReviewComment(input: $input)", sent[1].Query, StringComparison.Ordinal);
        AssertJson("""{"id": "PRRC_a"}""", sent[1].Input);
        Assert.All(sent, request =>
        {
            Assert.DoesNotContain("PRRC_a", request.Query, StringComparison.Ordinal);
            Assert.DoesNotContain("New", request.Query, StringComparison.Ordinal);
            Assert.DoesNotContain("addPullRequestReviewComment", request.Query, StringComparison.Ordinal);
        });

        var count = stub.Requests.Count;
        var published = new HostedCommentRef(HostedCommentKind.Review, 41, "PRRC_a");
        var keyless = new HostedCommentRef(HostedCommentKind.Review, HostedPendingReview.Id(41));
        await Assert.ThrowsAsync<HostingError>(() => client.EditPendingCommentAsync(published, 5, Repo, "x", Ct));
        await Assert.ThrowsAsync<HostingError>(() => client.DeletePendingCommentAsync(keyless, 5, Repo, Ct));
        await Assert.ThrowsAsync<HostingError>(
            () => client.EditCommentAsync(pending, new HostedItem.PullRequest(5), Repo, "x", Ct));
        await Assert.ThrowsAsync<HostingError>(() => client.DeleteCommentAsync(pending, new HostedItem.PullRequest(5), Repo, Ct));
        // Refused unsent.
        Assert.Equal(count, stub.Requests.Count);
    }

    // A thread whose first comment is still PENDING joins the pending root's id (its own band), so a reply goes into
    // it; a published one keeps its REST id.
    [Fact]
    public async Task APendingThreadJoinsThePendingRootsId()
    {
        using var stub = new StubHandler(_ => StubReply.Json("""
            {"data": {"repository": {"pullRequest": {"reviewThreads": {"nodes": [
              {"id": "PRRT_p", "isResolved": false, "isOutdated": false, "viewerCanResolve": true,
               "viewerCanUnresolve": false, "comments": {"nodes": [{"fullDatabaseId": "41", "state": "PENDING"}]}},
              {"id": "PRRT_s", "isResolved": false, "isOutdated": false, "viewerCanResolve": true,
               "viewerCanUnresolve": false, "comments": {"nodes": [{"fullDatabaseId": 10, "state": "SUBMITTED"}]}}],
              "pageInfo": {"hasNextPage": false, "endCursor": null}}}}}}
            """));

        var states = await Client(stub).ReviewThreadStatesAsync(5, Repo, Ct);

        Assert.Equal([HostedPendingReview.Id(41), 10], states.Select(state => state.RootCommentID));
        Assert.Contains(
            "comments(first: 1) { nodes { fullDatabaseId state } }", GraphQL(stub.Requests[0]).Query, StringComparison.Ordinal);
        var root = ReviewComment(HostedPendingReview.Id(41)) with { IsPending = true };
        Assert.Equal("PRRT_p", HostedReviewThread.Group([root], states).Unattached[0].State?.Id);
    }

    // A GraphQL answer with errors throws its first message, even with status 200.
    [Fact]
    public async Task AGraphQLAnswerWithErrorsThrowsItsFirstMessage()
    {
        using var stub = new StubHandler(_ => StubReply.Json("""
            {"data": null, "errors": [{"message": "Could not resolve to a node with the global id of 'PRRT_x'"},
                                      {"message": "second"}]}
            """));

        var error = await Assert.ThrowsAsync<HostingError>(() => Client(stub).SetReviewThreadAsync(
            new HostedReviewThreadState("PRRT_x", false, false, true, false), resolved: true, Ct));

        Assert.Equal(HostingError.GraphQL("Could not resolve to a node with the global id of 'PRRT_x'"), error);
        var (query, variables, _) = GraphQL(Assert.Single(stub.Requests));
        Assert.Equal("PRRT_x", variables["threadId"]?.GetValue<string>());
        Assert.DoesNotContain("PRRT_x", query, StringComparison.Ordinal);
    }

    // A GraphQL error message that echoes a token is redacted, and a long one is cut to 500 characters.
    [Fact]
    public async Task AGraphQLErrorIsRedactedAndCapped()
    {
        var message = $"bad credentials {Token} " + new string('x', 2000);
        using var stub = new StubHandler(_ => StubReply.Json($$"""{"data": null, "errors": [{"message": "{{message}}"}]}"""));

        var error = await Assert.ThrowsAsync<HostingError>(() => Client(stub).SetReviewThreadAsync(
            new HostedReviewThreadState("PRRT_x", false, false, true, false), resolved: false, Ct));

        Assert.Equal(HostingErrorKind.GraphQL, error.Kind);
        Assert.StartsWith("bad credentials ghp_[redacted] xxx", error.Text, StringComparison.Ordinal);
        Assert.Equal(500, error.Text?.Length);
        Assert.All(Descriptions(error), text => Assert.DoesNotContain(Token, text, StringComparison.Ordinal));
    }

    // Comment writes

    // Comment writes: edit and delete per comment kind, inline comments on line and side, reactions by GraphQL; every
    // write goes to the API host with the token, and a kind GitHub lacks, a comment without a node id or a position
    // without a line on its side is refused unsent.
    [Fact]
    public async Task CommentWritesGoToTheirEndpoints()
    {
        using var stub = new StubHandler(request => request.Method switch
        {
            "DELETE" => StubReply.Json("", 204),
            "PATCH" => StubReply.Json("""{"id": 5}"""),
            _ => request.Path == "/graphql"
                ? StubReply.Json("""{"data": {}}""")
                : StubReply.Json("""{"id": 99, "path": "a.swift", "node_id": "PRRC_new"}""", 201),
        });
        var client = Client(stub);
        var general = new HostedCommentRef(HostedCommentKind.General, 5, "IC_5");
        var review = new HostedCommentRef(HostedCommentKind.Review, 6, "PRRC_6");
        var pull = new HostedItem.PullRequest(7);
        async Task Inline(HostedInlinePosition position)
        {
            var comment = await client.CreateInlineCommentAsync(position, 7, Repo, "Hm", Ct);
            Assert.Equal(99, comment.Id);
            Assert.True(comment.ViewerCanEdit && comment.ViewerCanDelete);
        }

        const string Comments = "/repos/octo/hello/pulls/7/comments";
        (string Method, string Path, string? Body, Func<Task> Run)[] rows =
        [
            ("PATCH", "/repos/octo/hello/issues/comments/5", """{"body": "new"}""",
                () => client.EditCommentAsync(general, pull, Repo, "new", Ct)),
            ("PATCH", "/repos/octo/hello/pulls/comments/6", """{"body": "new"}""",
                () => client.EditCommentAsync(review, pull, Repo, "new", Ct)),
            ("PATCH", "/repos/octo/hello/pulls/7", """{"body": "new"}""",
                () => client.EditDescriptionAsync(pull, Repo, "new", Ct)),
            ("DELETE", "/repos/octo/hello/issues/comments/5", null,
                () => client.DeleteCommentAsync(general, new HostedItem.Issue(7), Repo, Ct)),
            ("DELETE", "/repos/octo/hello/pulls/comments/6", null, () => client.DeleteCommentAsync(review, pull, Repo, Ct)),
            ("POST", Comments, """{"body": "Hm", "commit_id": "abc123", "path": "a.swift", "line": 12, "side": "RIGHT"}""",
                () => Inline(new HostedInlinePosition("a.swift", null, 12, HostedLineKind.Added, "abc123"))),
            ("POST", Comments, """{"body": "Hm", "commit_id": "abc123", "path": "a.swift", "line": 8, "side": "LEFT"}""",
                () => Inline(new HostedInlinePosition("a.swift", 8, null, HostedLineKind.Removed, "abc123"))),
            ("POST", Comments,
                """
                {"body": "Hm", "commit_id": "abc123", "path": "b.swift", "line": 14, "side": "RIGHT",
                 "start_line": 11, "start_side": "RIGHT"}
                """,
                () => Inline(new HostedInlinePosition(
                    "b.swift", 10, 14, HostedLineKind.Context, "abc123", "old.swift", StartOldLine: 7, StartNewLine: 11))),
            ("POST", Comments,
                """
                {"body": "Hm", "commit_id": "abc123", "path": "a.swift", "line": 5, "side": "RIGHT",
                 "start_line": 3, "start_side": "LEFT"}
                """,
                () => Inline(new HostedInlinePosition("a.swift", null, 5, HostedLineKind.Added, "abc123", StartOldLine: 3))),
            ("POST", "/graphql", """{"subjectId": "PRRC_6", "content": "THUMBS_UP"}""",
                () => client.AddReactionAsync("+1", review, pull, Repo, Ct)),
            ("POST", "/graphql", """{"subjectId": "IC_5", "content": "EYES"}""",
                () => client.RemoveReactionAsync("eyes", general, new HostedItem.Issue(7), Repo, Ct)),
        ];

        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            await row.Run();
            Assert.Equal(index + 1, stub.Requests.Count);
            var request = stub.Requests[^1];
            Assert.Equal(row.Method, request.Method);
            Assert.Equal(row.Path, request.Path);
            AssertTokenOnlyInHeader(request);
            if (row.Body is null)
            {
                Assert.True(request.Body is null or { Length: 0 }, $"row {index}");
                continue;
            }

            if (row.Path == "/graphql")
            {
                var (query, variables, _) = GraphQL(request);
                // The last row removes, the one before adds.
                Assert.Contains(index == rows.Length - 1 ? "removeReaction(input:" : "addReaction(input:", query, StringComparison.Ordinal);
                Assert.DoesNotContain(JsonNode.Parse(row.Body)!["subjectId"]!.GetValue<string>(), query, StringComparison.Ordinal);
                AssertJson(row.Body, variables);
            }
            else
            {
                AssertJson(row.Body, Body(request));
            }
        }

        var sent = stub.Requests.Count;
        await Assert.ThrowsAsync<HostingError>(() => client.AddReactionAsync("tada", review, pull, Repo, Ct));
        await Assert.ThrowsAsync<HostingError>(
            () => client.AddReactionAsync("+1", new HostedCommentRef(HostedCommentKind.Review, 6), pull, Repo, Ct));
        await Assert.ThrowsAsync<HostingError>(
            () => Inline(new HostedInlinePosition("a.swift", 4, null, HostedLineKind.Added, "abc123")));
        Assert.Equal(sent, stub.Requests.Count);
    }

    // The item's own reactions: one issueOrPullRequest query (values in variables), groups in GitHub's order with the
    // viewer's; a write reads the node id, then adds or removes on it; the wrong kind of item or an unknown kind is
    // refused.
    [Fact]
    public async Task TheItemsOwnReactions()
    {
        using var stub = new StubHandler(request => !GraphQL(request).Query.Contains("issueOrPullRequest", StringComparison.Ordinal)
            ? StubReply.Json("""{"data": {}}""")
            : StubReply.Json("""
                {"data": {"repository": {"issueOrPullRequest": {"__typename": "PullRequest", "id": "PR_n7",
                 "reactionGroups": [
                  {"content": "HEART", "viewerHasReacted": false, "reactors": {"totalCount": 1}},
                  {"content": "THUMBS_UP", "viewerHasReacted": true, "reactors": {"totalCount": 3}},
                  {"content": "EYES", "viewerHasReacted": false, "reactors": {"totalCount": 0}}]}}}}
                """));
        var client = Client(stub);
        var pull = new HostedItem.PullRequest(7);

        var reactions = await client.ItemReactionsAsync(pull, Repo, Ct);
        await client.AddItemReactionAsync("heart", pull, Repo, Ct);
        await client.RemoveItemReactionAsync("+1", pull, Repo, Ct);

        // GitHub's order; a zero group left out.
        Assert.Equal([new HostedReaction("+1", 3, ViewerReacted: true), new HostedReaction("heart", 1)], reactions);
        Assert.All(stub.Requests, request => Assert.Equal("/graphql", request.Path));
        // A read, then a read and a mutation per write.
        var bodies = stub.Requests.Select(GraphQL).ToList();
        Assert.Equal(5, bodies.Count);
        AssertJson("""{"owner": "octo", "name": "hello", "number": 7}""", bodies[0].Variables);
        Assert.Contains("addReaction(input:", bodies[2].Query, StringComparison.Ordinal);
        AssertJson("""{"subjectId": "PR_n7", "content": "HEART"}""", bodies[2].Variables);
        Assert.Contains("removeReaction(input:", bodies[4].Query, StringComparison.Ordinal);
        AssertJson("""{"subjectId": "PR_n7", "content": "THUMBS_UP"}""", bodies[4].Variables);

        var sent = stub.Requests.Count;
        await Assert.ThrowsAsync<HostingError>(() => client.AddItemReactionAsync("tada", pull, Repo, Ct));
        // An unknown kind is refused unsent.
        Assert.Equal(sent, stub.Requests.Count);
        await Assert.ThrowsAsync<HostingError>(() => client.ItemReactionsAsync(new HostedItem.Issue(7), Repo, Ct));
    }

    // Extras

    // Issue extras: one query for the pin, type, fields and relationships (the type's pinned fields first, then other
    // valued ones; numbers without .0), then the projects' titles, or only their count when the token lacks
    // read:project.
    [Fact]
    public async Task IssueExtrasComeFromOneQueryAndTheProjects()
    {
        using var stub = new StubHandler(request =>
        {
            var query = GraphQL(request).Query;
            if (query.Contains("IssueExtras", StringComparison.Ordinal))
            {
                return StubReply.Json("""
                    {"data": {"repository": {"pinnedIssueFields": {"nodes": [{"name": "Priority"}]},
                     "issue": {"viewerCanUpdate": true,
                      "issueType": {"name": "Bug", "pinnedFields": [{"name": "Priority"}, {"name": "Effort"}]},
                      "pinnedIssueComment": {"pinnedAt": "2026-11-24T02:50:32Z",
                       "pinnedBy": {"login": "octo", "avatarUrl": "https://avatars.githubusercontent.com/u/7", "databaseId": 7},
                       "issueComment": {"databaseId": 9001}},
                      "parent": {"number": 3, "title": "Epic"}, "subIssuesSummary": {"total": 4, "completed": 1},
                      "issueDependenciesSummary": {"blockedBy": 2, "blocking": 0},
                      "issueFieldValues": {"nodes": [{"value": "High", "field": {"name": "Priority"}},
                       {"numberValue": 3.0, "field": {"name": "Points"}}, {}]}}}}}
                    """);
            }

            return query.Contains("ItemProjects", StringComparison.Ordinal)
                ? StubReply.Json("""{"errors": [{"type": "INSUFFICIENT_SCOPES", "message": "needs read:project"}]}""")
                : StubReply.Json("""{"data": {"repository": {"issueOrPullRequest": {"projectItems": {"totalCount": 2}}}}}""");
        });
        var client = Client(stub);

        var extras = await client.IssueExtrasAsync(4, Repo, Ct);

        Assert.True(client.Capabilities.HasFlag(HostingCapabilities.IssueExtras));
        Assert.Equal(
            new HostedIssueExtras.PinnedComment(
                9001, new HostedUser(7, "octo", "https://avatars.githubusercontent.com/u/7"),
                DateTimeOffset.Parse("2026-11-24T02:50:32Z", System.Globalization.CultureInfo.InvariantCulture)),
            extras.Pin);
        Assert.Equal("Bug", extras.Type);
        Assert.Equal(
            [new HostedIssueExtras.Field("Priority", "High"), new HostedIssueExtras.Field("Effort"),
             new HostedIssueExtras.Field("Points", "3")],
            extras.Fields);
        Assert.Equal(new HostedIssueExtras.ParentIssue(3, "Epic"), extras.Parent);
        Assert.Equal((4, 1), (extras.SubIssues, extras.SubIssuesCompleted));
        Assert.Equal((2, 0), (extras.BlockedBy, extras.Blocking));
        Assert.True(extras.ViewerCanUpdate);
        // Titles refused: the count alone.
        Assert.Null(extras.Projects);
        Assert.Equal(2, extras.ProjectCount);
        Assert.Equal(3, stub.Requests.Count);
        // Values only in variables.
        Assert.All(stub.Requests, request =>
            AssertJson("""{"owner": "octo", "name": "hello", "number": 4}""", GraphQL(request).Variables));
    }

    // Pull request extras: the issues it closes (another repository's kept with its name, state read), and the
    // projects' titles with their count.
    [Fact]
    public async Task PullRequestExtrasComeWithTheIssuesItCloses()
    {
        using var stub = new StubHandler(request => GraphQL(request).Query.Contains("PullRequestExtras", StringComparison.Ordinal)
            ? StubReply.Json("""
                {"data": {"repository": {"pullRequest": {"closingIssuesReferences": {"nodes": [
                 {"number": 4, "title": "Crash", "state": "OPEN", "url": "https://github.com/octo/hello/issues/4",
                  "repository": {"nameWithOwner": "octo/hello"}},
                 {"number": 15, "title": "Elsewhere", "state": "CLOSED", "url": "https://github.com/octo/other/issues/15",
                  "repository": {"nameWithOwner": "octo/other"}}, null]}}}}}
                """)
            : StubReply.Json("""
                {"data": {"repository": {"issueOrPullRequest": {"projectItems": {"totalCount": 1,
                 "nodes": [{"project": {"title": "Roadmap"}}]}}}}}
                """));

        var extras = await Client(stub).PullRequestExtrasAsync(2, Repo, Ct);

        Assert.Equal(
            [new HostedPullRequestExtras.ClosingIssue(4, "Crash", true, "octo/hello", "https://github.com/octo/hello/issues/4"),
             new HostedPullRequestExtras.ClosingIssue(15, "Elsewhere", false, "octo/other", "https://github.com/octo/other/issues/15")],
            extras.ClosingIssues!);
        Assert.Equal(["Roadmap"], extras.Projects!);
        Assert.Equal(1, extras.ProjectCount);
        // The closing issues, then the projects' titles and count at once.
        Assert.Equal(3, stub.Requests.Count);
    }

    // Viewer states

    // A comment with GitHub's reactions rollup and node_id decodes its counts and node id; one without both too.
    // Without a token there is no viewer: no GraphQL request, and no rights.
    [Fact]
    public async Task AReactionsRollupDecodesAndATokenlessClientAsksNoViewerStates()
    {
        const string Rollup = """
            "node_id": "IC_kwDO1", "reactions": {"url": "https://api.github.com/x", "total_count": 3, "+1": 2,
            "-1": 0, "laugh": 0, "hooray": 0, "confused": 0, "heart": 1, "rocket": 0, "eyes": 0}
            """;
        using var stub = new StubHandler(request => request.Path == "/repos/octo/hello/pulls/7/comments"
            ? StubReply.Json($$"""[{"id": 20, "path": "a.swift", {{Rollup.Replace("IC_", "PRRC_", StringComparison.Ordinal)}}}]""")
            : StubReply.Json($$"""[{"id": 10, "body": "Hi", {{Rollup}}}, {"id": 11, "body": "Old"}]"""));
        var client = Client(stub, token: null);

        var comments = await client.CommentsAsync(new HostedItem.PullRequest(7), Repo, Ct);
        var reviewComments = await client.ReviewCommentsAsync(7, Repo, Ct);

        HostedReaction[] counts = [new("+1", 2), new("heart", 1)];
        Assert.Equal([10, 11], comments.Select(comment => comment.Id));
        Assert.Equal(["IC_kwDO1", null], comments.Select(comment => comment.HostKey));
        Assert.Equal(counts, comments[0].Reactions);
        Assert.Empty(comments[1].Reactions);
        Assert.Equal("PRRC_kwDO1", reviewComments[0].HostKey);
        Assert.Equal(counts, reviewComments[0].Reactions);
        Assert.All(comments, comment => Assert.False(comment.ViewerCanEdit || comment.ViewerCanDelete));
        Assert.Equal(["GET", "GET"], stub.Requests.Select(request => request.Method));
        Assert.All(stub.Requests, request => Assert.Null(request.Header("Authorization")));
    }

    public static TheoryData<string, string> GraphQLHosts => new()
    {
        { "github.com", "https://api.github.com/graphql" },
        { "ghe.example.com", "https://ghe.example.com/api/graphql" },
    };

    // Rights and the viewer's reactions come from one nodes(ids:) query, joined on type and database id; a NOT_FOUND
    // node or a failed query leaves the rest. Issue comment 10 and review comment 10 share an id in separate id
    // spaces; the answer for issue comment 12 is a review comment node with that id, which must not join.
    [Theory]
    [MemberData(nameof(GraphQLHosts))]
    public async Task ViewerStatesJoinOnTypeAndDatabaseId(string host, string endpoint)
    {
        string Node(string type, int id, bool edit, bool delete, string groups)
        {
            var databaseId = host == "github.com" ? $"\"fullDatabaseId\": \"{id}\"" : $"\"databaseId\": {id}";
            return $$"""
                {"__typename": "{{type}}", {{databaseId}}, "viewerCanUpdate": {{(edit ? "true" : "false")}},
                 "viewerCanDelete": {{(delete ? "true" : "false")}}, "reactionGroups": [{{groups}}]}
                """;
        }

        using var stub = new StubHandler(request =>
        {
            if (request.Path.EndsWith("/graphql", StringComparison.Ordinal))
            {
                var ids = GraphQL(request).Variables["ids"]?.AsArray().Select(id => id?.GetValue<string>()).ToArray() ?? [];
                if (ids.SequenceEqual(["IC_10", "IC_11", "IC_12"]))
                {
                    const string Groups = """
                        {"content": "THUMBS_UP", "viewerHasReacted": true}, {"content": "LAUGH", "viewerHasReacted": false}
                        """;
                    return StubReply.Json($$"""
                        {"data": {"nodes": [{{Node("IssueComment", 10, true, true, Groups)}}, null,
                          {{Node("PullRequestReviewComment", 12, true, true, "")}}]},
                         "errors": [{"type": "NOT_FOUND", "path": ["nodes", 1],
                                     "message": "Could not resolve to a node with the global id of 'IC_11'."}]}
                        """);
                }

                const string Eyes = """{"content": "EYES", "viewerHasReacted": true}""";
                if (ids.SequenceEqual(["PRRC_10"]))
                {
                    return StubReply.Json($$$"""
                        {"data": {"nodes": [
                          {{{Node("PullRequestReviewComment", 10, false, true, Eyes)}}}]}}
                        """);
                }

                return StubReply.Json("""{"data": null, "errors": [{"type": "FORBIDDEN", "message": "Not accessible"}]}""");
            }

            if (request.Path.EndsWith("/pulls/7/comments", StringComparison.Ordinal))
                return StubReply.Json("""[{"id": 10, "path": "a.swift", "node_id": "PRRC_10", "reactions": {"eyes": 3}}]""");
            var prefix = request.Path.EndsWith("/issues/8/comments", StringComparison.Ordinal) ? "IC_8" : "IC_1";
            return StubReply.Json($$$"""
                [{"id": 10, "node_id": "{{{prefix}}}0", "reactions": {"total_count": 3, "+1": 2, "laugh": 1}},
                 {"id": 11, "node_id": "{{{prefix}}}1", "reactions": {"heart": 1}},
                 {"id": 12, "node_id": "{{{prefix}}}2"}]
                """);
        });
        var client = Client(stub, host);
        var repo = new HostedRepository(host, "octo", "hello");

        var comments = await client.CommentsAsync(new HostedItem.PullRequest(7), repo, Ct);
        var reviewComments = await client.ReviewCommentsAsync(7, repo, Ct);
        var failed = await client.CommentsAsync(new HostedItem.Issue(8), repo, Ct);

        Assert.Equal([true, false, false], comments.Select(comment => comment.ViewerCanEdit));
        Assert.Equal([true, false, false], comments.Select(comment => comment.ViewerCanDelete));
        Assert.Equal([new HostedReaction("+1", 2, ViewerReacted: true), new HostedReaction("laugh", 1)], comments[0].Reactions);
        Assert.Equal([new HostedReaction("heart", 1)], comments[1].Reactions);
        Assert.Empty(comments[2].Reactions);
        Assert.Equal([false], reviewComments.Select(comment => comment.ViewerCanEdit));
        Assert.Equal([true], reviewComments.Select(comment => comment.ViewerCanDelete));
        Assert.Equal([new HostedReaction("eyes", 3, ViewerReacted: true)], reviewComments[0].Reactions);
        Assert.Equal([false, false, false], failed.Select(comment => comment.ViewerCanEdit));
        Assert.Equal([new HostedReaction("+1", 2), new HostedReaction("laugh", 1)], failed[0].Reactions);
        var queries = stub.Requests.Where(request => request.Method == "POST").ToList();
        Assert.Equal(3, queries.Count);
        Assert.All(queries, request =>
        {
            Assert.Equal(endpoint, request.Url.AbsoluteUri);
            AssertTokenOnlyInHeader(request, host == "github.com" ? "api.github.com" : host);
            var query = GraphQL(request).Query;
            Assert.Contains("nodes(ids: $ids)", query, StringComparison.Ordinal);
            Assert.DoesNotContain("IC_1", query, StringComparison.Ordinal);
            Assert.DoesNotContain("PRRC_", query, StringComparison.Ordinal);
            Assert.Equal(host == "github.com", query.Contains("fullDatabaseId", StringComparison.Ordinal));
            Assert.Equal(host != "github.com", query.Contains("databaseId", StringComparison.Ordinal));
        });
    }

    // The hidden state comes with the rights in the same nodes(ids:) query: isMinimized, the reason and the viewer's
    // minimize rights on both comment kinds; a node without them stays shown.
    [Fact]
    public async Task TheHiddenStateComesWithTheRights()
    {
        using var stub = new StubHandler(request =>
        {
            if (request.Path == "/graphql")
            {
                var ids = GraphQL(request).Variables["ids"]?.AsArray().Select(id => id?.GetValue<string>()).ToArray() ?? [];
                return ids.SequenceEqual(["PRRC_20"])
                    ? StubReply.Json("""
                        {"data": {"nodes": [{"__typename": "PullRequestReviewComment", "fullDatabaseId": "20",
                          "isMinimized": true, "minimizedReason": "off-topic", "viewerCanMinimize": false,
                          "viewerCanUnminimize": true}]}}
                        """)
                    : StubReply.Json("""
                        {"data": {"nodes": [
                          {"__typename": "IssueComment", "fullDatabaseId": "10", "viewerCanUpdate": false,
                           "isMinimized": true, "minimizedReason": "outdated", "viewerCanMinimize": false,
                           "viewerCanUnminimize": true},
                          {"__typename": "IssueComment", "fullDatabaseId": "11", "isMinimized": false,
                           "minimizedReason": null, "viewerCanMinimize": true, "viewerCanUnminimize": false},
                          {"__typename": "IssueComment", "fullDatabaseId": "12"}]}}
                        """);
            }

            return request.Path.EndsWith("/pulls/7/comments", StringComparison.Ordinal)
                ? StubReply.Json("""[{"id": 20, "path": "a.swift", "node_id": "PRRC_20"}]""")
                : StubReply.Json("""[{"id": 10, "node_id": "IC_10"}, {"id": 11, "node_id": "IC_11"}, {"id": 12, "node_id": "IC_12"}]""");
        });
        var client = Client(stub);

        var comments = await client.CommentsAsync(new HostedItem.PullRequest(7), Repo, Ct);
        var reviewComments = await client.ReviewCommentsAsync(7, Repo, Ct);

        Assert.Equal([true, false, false], comments.Select(comment => comment.IsMinimized));
        Assert.Equal(["outdated", null, null], comments.Select(comment => comment.MinimizedReason));
        Assert.Equal([false, true, false], comments.Select(comment => comment.ViewerCanMinimize));
        Assert.Equal([true, false, false], comments.Select(comment => comment.ViewerCanUnminimize));
        Assert.True(reviewComments[0].IsMinimized);
        Assert.Equal("off-topic", reviewComments[0].MinimizedReason);
        Assert.False(reviewComments[0].ViewerCanMinimize);
        Assert.True(reviewComments[0].ViewerCanUnminimize);
        // One round trip per comment list: the hidden state rides on the rights query.
        var queries = stub.Requests.Where(request => request.Method == "POST").ToList();
        Assert.Equal(2, queries.Count);
        Assert.All(queries, request =>
        {
            var query = GraphQL(request).Query;
            Assert.Contains("CommentViewerStates", query, StringComparison.Ordinal);
            foreach (var field in new[] { "isMinimized", "minimizedReason", "viewerCanMinimize", "viewerCanUnminimize" })
                Assert.Contains(field, query, StringComparison.Ordinal);
        });
    }

    public static TheoryData<string, string, string[]> HideHosts => new()
    {
        { "github.com", "https://api.github.com/graphql", ["ABUSE", "DUPLICATE", "LOW_QUALITY", "OFF_TOPIC", "OUTDATED", "RESOLVED", "SPAM"] },
        { "ghe.example.com", "https://ghe.example.com/api/graphql", ["DUPLICATE", "OFF_TOPIC", "OUTDATED", "RESOLVED"] },
    };

    // Hide and unhide: minimizeComment and unminimizeComment on the node id with the classifier, values only in
    // variables; github.com offers seven reasons, Enterprise four; a reason the host lacks or a comment without a node
    // id is refused unsent.
    [Theory]
    [MemberData(nameof(HideHosts))]
    public async Task HideAndUnhideAreGraphQLOnTheNodeId(string host, string endpoint, string[] reasons)
    {
        using var stub = new StubHandler(_ => StubReply.Json("""{"data": {}}"""));
        var client = Client(stub, host);
        var repo = new HostedRepository(host, "octo", "hello");
        var general = new HostedCommentRef(HostedCommentKind.General, 5, "IC_5");
        var review = new HostedCommentRef(HostedCommentKind.Review, 6, "PRRC_6");

        Assert.Equal(reasons, client.HideReasons);
        await client.HideCommentAsync(general, new HostedItem.Issue(7), repo, "OUTDATED", Ct);
        await client.UnhideCommentAsync(review, new HostedItem.PullRequest(7), repo, Ct);

        (string Mutation, string Variables)[] rows =
        [
            ("minimizeComment(input: {subjectId: $subjectId, classifier: $classifier})",
                """{"subjectId": "IC_5", "classifier": "OUTDATED"}"""),
            ("unminimizeComment(input: {subjectId: $subjectId})", """{"subjectId": "PRRC_6"}"""),
        ];
        Assert.Equal(rows.Length, stub.Requests.Count);
        foreach (var (request, row) in stub.Requests.Zip(rows))
        {
            Assert.Equal("POST", request.Method);
            Assert.Equal(endpoint, request.Url.AbsoluteUri);
            AssertTokenOnlyInHeader(request, host == "github.com" ? "api.github.com" : host);
            var (query, variables, _) = GraphQL(request);
            Assert.StartsWith("mutation", query, StringComparison.Ordinal);
            Assert.Contains(row.Mutation, query, StringComparison.Ordinal);
            foreach (var value in new[] { "IC_5", "PRRC_6", "OUTDATED" })
                Assert.DoesNotContain(value, query, StringComparison.Ordinal);
            AssertJson(row.Variables, variables);
        }

        var sent = stub.Requests.Count;
        // Not a classifier.
        await Assert.ThrowsAsync<HostingError>(() => client.HideCommentAsync(general, new HostedItem.Issue(7), repo, "outdated", Ct));
        if (host != "github.com")
        {
            // Enterprise has no SPAM.
            await Assert.ThrowsAsync<HostingError>(() => client.HideCommentAsync(general, new HostedItem.Issue(7), repo, "SPAM", Ct));
        }

        // No node id.
        await Assert.ThrowsAsync<HostingError>(() => client.HideCommentAsync(
            new HostedCommentRef(HostedCommentKind.General, 5), new HostedItem.Issue(7), repo, "OUTDATED", Ct));
        await Assert.ThrowsAsync<HostingError>(() => client.UnhideCommentAsync(
            new HostedCommentRef(HostedCommentKind.Review, 6), new HostedItem.PullRequest(7), repo, Ct));
        Assert.Equal(sent, stub.Requests.Count);
    }

    // No inline comment is lost: replies join their root's review, and a comment without a review stays. A review
    // that only holds a reply is reported, and states join by root id. The reply comes before its root, and the
    // states come in the other order than the threads.
    [Fact]
    public void ReviewThreadsGroupWithoutLosingAComment()
    {
        var comments = Decode<List<HostedReviewComment>>("""
            [{"id": 11, "pull_request_review_id": 702, "in_reply_to_id": 10, "path": "a.swift", "line": 4,
              "created_at": "2026-11-01T11:00:00Z"},
             {"id": 20, "pull_request_review_id": 701, "path": "b.swift", "line": 9,
              "created_at": "2026-11-01T10:01:00Z"},
             {"id": 10, "pull_request_review_id": 701, "path": "a.swift", "line": 4,
              "created_at": "2026-11-01T10:00:00Z"},
             {"id": 30, "pull_request_review_id": null, "path": "c.swift", "line": 1,
              "created_at": "2026-11-01T09:00:00Z"}]
            """);
        HostedReviewThreadState[] states =
        [
            new("PRRT_20", false, false, true, false, 20),
            new("PRRT_10", true, false, false, true, 10),
        ];

        var grouped = HostedReviewThread.Group(comments, states);

        Assert.Equal([701], grouped.ThreadsByReview.Keys);
        var threads = grouped.ThreadsByReview[701];
        Assert.Equal([10, 20], threads.Select(thread => thread.Id));
        Assert.Equal([10, 11], threads[0].Comments.Select(comment => comment.Id));
        Assert.Equal([702], grouped.ReplyOnlyReviewIDs);
        Assert.Equal(["PRRT_10", "PRRT_20"], threads.Select(thread => thread.State?.Id));
        Assert.Equal([true, false], threads.Select(thread => thread.State?.IsResolved));
        Assert.Equal([30], grouped.Unattached.Select(thread => thread.Id));
        Assert.Null(grouped.Unattached[0].ReviewID);
    }

    // SyntheticIds (no Mac test of its own; the GitLab, Bitbucket and Azure DevOps clients use it): an id is the same
    // on every load of the same data, the kind and the key never run together, an id the host gave is never handed
    // out, and a collision takes the next free value.
    [Fact]
    public void SyntheticIdsAreStableAndUnique()
    {
        var first = new SyntheticIds().Id("thread", "abc");
        Assert.Equal(first, new SyntheticIds().Id("thread", "abc"));
        Assert.InRange(first, 0, long.MaxValue);
        Assert.NotEqual(new SyntheticIds().Id("ab", "c"), new SyntheticIds().Id("a", "bc"));
        Assert.NotEqual(first, new SyntheticIds().Id("note", "abc"));

        var ids = new SyntheticIds();
        Assert.Equal(first, ids.Id("thread", "abc"));
        // The same key twice in one pull request: the next free value.
        Assert.Equal(first == long.MaxValue ? 0 : first + 1, ids.Id("thread", "abc"));

        var reserved = new SyntheticIds();
        reserved.Reserve(first);
        Assert.Equal(first == long.MaxValue ? 0 : first + 1, reserved.Id("thread", "abc"));
    }
}
