// The GitLab client's discussion rows: replies and resolves, the comment interactions (nesting, rights and reactions
// from one GraphQL read, the writes), history entries, suggested changes and draft notes (the pending review). Served by
// StubHandler with inline JSON, no network; the helpers are in GitLabClientTests.cs.
//
// Ported from GitLabClientTests.swift at 76522de (replyGoesToDiscussion through resolveThread, commitListSystemNote and
// the "Comment interactions", "Suggested changes" and "Draft notes" marks).
using System.Globalization;
using System.Text.Json.Nodes;

namespace Histq.Core.Tests;

public sealed partial class GitLabClientTests
{
    private const string IssuePath = "/gitlab/api/v4/projects/group%2Fproj/issues";
    private const string GraphQLPath = "/gitlab/api/graphql";

    private const string IndividualID = "1111111111111111111111111111111111111111";
    private const string ThreadID = "2222222222222222222222222222222222222222";
    private const string DiffID = "3333333333333333333333333333333333333333";
    private const string SystemID = "4444444444444444444444444444444444444444";
    private const string IssueThreadID = "5555555555555555555555555555555555555555";
    private const string NewThreadID = "6666666666666666666666666666666666666666";

    // Replies and resolves

    // A reply posts to the discussion's notes; a ref without the discussion id is refused.
    [Fact]
    public async Task ReplyGoesToDiscussion()
    {
        const string discussion = "6a9c1750b37d513a43987b574953fceb50b03ce7";
        using var stub = new StubHandler(_ => StubReply.Json(
            $$"""{"id": 77, "type": "DiscussionNote", "body": "ok", "author": {{User(7, "me")}} }""", 201));
        var client = Client(stub, Refreshed());

        var reply = await client.ReplyAsync(new HostedThreadRef(10, discussion), 5, WriteRepo, "ok", Ct);

        Assert.True(reply.Id == 77 && reply.InReplyToID == 10 && reply.User?.Login == "me");
        var request = stub.Requests[0];
        Assert.Equal("POST", request.Method);
        Assert.Equal(MrPath + $"/5/discussions/{discussion}/notes", request.Path);
        Assert.Equal("ok", Json(request)["body"]?.GetValue<string>());

        await Assert.ThrowsAsync<HostingError>(() => client.ReplyAsync(new HostedThreadRef(10), 5, WriteRepo, "ok", Ct));
        Assert.Single(stub.Requests);
    }

    // A reply without a discussion id goes to the discussion of its root note, once the client mapped the threads.
    [Fact]
    public async Task ReplyFindsDiscussionOfRoot()
    {
        const string discussion = "6a9c1750b37d513a43987b574953fceb50b03ce7";
        using var stub = new StubHandler(request =>
        {
            if (request.Method == "GET" && request.Path == MrPath + "/5/discussions")
            {
                return StubReply.Json($$"""
                    [{"id": "{{discussion}}", "notes": [{"id": 10, "type": "DiffNote", "body": "x", "resolvable": false,
                      "position": {"new_path": "a.swift", "old_path": "a.swift", "new_line": 1} }]}]
                    """);
            }

            if (request.Method == "POST")
                return StubReply.Json($$"""{"id": 77, "type": "DiffNote", "body": "ok", "author": {{User(7, "me")}} }""", 201);
            return NotFound();
        });
        var client = Client(stub, Refreshed());
        await Assert.ThrowsAsync<HostingError>(() => client.ReplyAsync(new HostedThreadRef(10), 5, WriteRepo, "ok", Ct));
        // An unknown thread is refused unsent.
        Assert.Empty(stub.Requests);

        _ = await client.ReviewCommentsAsync(5, WriteRepo, Ct);
        var reply = await client.ReplyAsync(new HostedThreadRef(10), 5, WriteRepo, "ok", Ct);

        Assert.True(reply.Id == 77 && reply.InReplyToID == 10);
        // The load's GraphQL read is a POST too.
        var post = stub.Requests.Last(request => request.Method == "POST");
        Assert.Equal(MrPath + $"/5/discussions/{discussion}/notes", post.Path);
        await Assert.ThrowsAsync<HostingError>(() => client.ReplyAsync(new HostedThreadRef(10), 6, WriteRepo, "ok", Ct));
    }

    // Resolving PUTs the discussion with resolved=, for a thread the client mapped.
    [Fact]
    public async Task ResolveThread()
    {
        const string discussion = "87805b7c09016a7058e91bdbe7b29d1f284a39e6";
        static string Thread(bool resolved) => $$"""
            {"id": "{{discussion}}", "notes": [{"id": 20, "type": "DiffNote", "body": "x", "resolvable": true,
             "resolved": {{(resolved ? "true" : "false")}}, "position": {"new_path": "a.swift", "old_path": "a.swift", "new_line": 1} }]}
            """;
        using var stub = new StubHandler(request => request.Path switch
        {
            MrPath + "/5/discussions" => StubReply.Json($"[{Thread(false)}]"),
            MrPath + "/5/discussions/" + discussion => StubReply.Json(
                Thread(request.Url.Query.Contains("resolved=true", StringComparison.Ordinal))),
            MrPath + "/5" => StubReply.Json(MinimalMR()),
            _ => NotFound(),
        });
        var client = Client(stub, Refreshed());
        var unknown = new HostedReviewThreadState(discussion, false, false, ViewerCanResolve: true, ViewerCanUnresolve: true);
        await Assert.ThrowsAsync<HostingError>(() => client.SetReviewThreadAsync(unknown, true, Ct));

        var state = (await client.ReviewThreadStatesAsync(5, WriteRepo, Ct))[0];
        Assert.Equal(discussion, state.Id);
        Assert.True(await client.SetReviewThreadAsync(state, true, Ct));
        Assert.False(await client.SetReviewThreadAsync(state, false, Ct));

        var puts = stub.Requests.Where(request => request.Method == "PUT").ToList();
        Assert.Equal(
            [MrPath + $"/5/discussions/{discussion}", MrPath + $"/5/discussions/{discussion}"],
            puts.Select(request => request.Path));
        Assert.Equal(["resolved=true", "resolved=false"], puts.Select(RawQuery));
    }

    // A commit-list system note: its HTML list becomes a Markdown list, each sha an 8-character commit link, <code> a
    // code span, titles plain; the compare link resolves on the host.
    [Fact]
    public async Task CommitListSystemNote()
    {
        const string body = "added 3 commits\n\n<ul><li>b4e5f17a1934f0d791b8af65d1f9c6e4159d066e...16ae9ad775e427262903c27c0499e5af353bee10 - 2 commits from branch <code>main</code></li>"
            + "<li>b11661e081418cbdc5366e80e72ab2498fbc35f1 - Fix &lt;b&gt; *bold* [x](javascript:alert(1)) &amp; more</li></ul>\n\n"
            + "[Compare with previous version](/group/proj/-/merge_requests/5/diffs?diff_id=1&start_sha=b11661e081418cbdc5366e80e72ab2498fbc35f1)";
        var note = $$"""{"id": 900, "type": null, "body": {{JsonValue.Create(body).ToJsonString()}}, "author": {{User(8, "u8")}}, "created_at": "2026-11-02T10:00:00Z", "system": true}""";
        var discussions = "[" + RestDiscussion(SystemID, [note], individual: true) + "]";
        using var stub = new StubHandler(request => request.Path == MrPath + "/5/discussions"
            ? StubReply.Json(discussions)
            : NotFound("""{"message": "404 Not Found"}"""));
        var client = Client(stub, Refreshed());

        var events = await client.TimelineEventsAsync(new HostedItem.PullRequest(5), WriteRepo, Ct);
        var html = events.First(entry => entry.Id == "note-900").TextHTML;
        Assert.NotNull(html);

        const string commit = "https://git.example.com/gitlab/group/proj/-/commit/";
        Assert.StartsWith("<p>added 3 commits</p>\n<ul>", html, StringComparison.Ordinal);
        Assert.Contains(
            $"<li><a href=\"{commit}b4e5f17a1934f0d791b8af65d1f9c6e4159d066e\"><code>b4e5f17a</code></a>...<a href=\"{commit}16ae9ad775e427262903c27c0499e5af353bee10\"><code>16ae9ad7</code></a> - 2 commits from branch <code>main</code></li>",
            html, StringComparison.Ordinal);
        // A title is plain text: no HTML, emphasis or link.
        Assert.Contains(
            $"<li><a href=\"{commit}b11661e081418cbdc5366e80e72ab2498fbc35f1\"><code>b11661e0</code></a> - Fix &lt;b&gt; *bold* [x](javascript:alert(1)) &amp; more</li>",
            html, StringComparison.Ordinal);
        Assert.Contains(
            "<a href=\"https://git.example.com/group/proj/-/merge_requests/5/diffs?diff_id=1&amp;start_sha=b11661e081418cbdc5366e80e72ab2498fbc35f1\">Compare with previous version</a>",
            html, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript:alert(1)\"", html, StringComparison.Ordinal);

        var comment = $$"""{"id": 77, "body": "see [log.txt](/uploads/abc/log.txt)", "author": {{User(8, "u8")}} }""";
        using var commentStub = new StubHandler(_ => StubReply.Json(comment, 201));
        var posted = await Client(commentStub, Refreshed()).CommentAsync(new HostedItem.PullRequest(5), WriteRepo, "x", Ct);
        // A comment's root-relative attachment link is project-relative on GitLab: it stays text.
        Assert.Equal("<p>see log.txt</p>\n", posted.BodyHTML);
    }

    // A hostile system note with tens of thousands of lists converts in a loop: no stack overflow, quick.
    [Fact]
    public void ManyListSystemNoteDoesNotOverflow()
    {
        const int count = 50_000;
        var body = string.Concat(Enumerable.Repeat("<ul><li>x</li></ul>", count));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var markdown = GitLabClient.SystemNoteMarkdown(body, _ => null);
        watch.Stop();
        Assert.Equal(count, markdown.Split("- x").Length - 1);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    // Comment interactions

    /// <summary>A REST note of a discussions fixture: <paramref name="diff"/> gives it a position on new line 1 of
    /// <c>a.swift</c>.</summary>
    private static string RestNote(
        long id, int author, string? type = "DiscussionNote", bool resolvable = false, bool resolved = false,
        bool system = false, bool diff = false)
    {
        var position = diff ? """, "position": {"old_path": "a.swift", "new_path": "a.swift", "new_line": 1}""" : "";
        var kind = type is null ? "null" : $"\"{type}\"";
        return $$"""
            {"id": {{id}}, "type": {{kind}}, "body": "note {{id}}",
             "author": {{User(author, $"u{author}")}}, "created_at": "2026-11-02T10:00:00Z", "system": {{Bool(system)}},
             "resolvable": {{Bool(resolvable)}}, "resolved": {{Bool(resolved)}}{{position}} }
            """;
    }

    private static string Bool(bool value) => value ? "true" : "false";

    private static string RestDiscussion(string id, IEnumerable<string> notes, bool individual = false) =>
        $$"""{"id": "{{id}}", "individual_note": {{Bool(individual)}}, "notes": [{{string.Join(", ", notes)}}]}""";

    /// <summary>A GraphQL note: its global id, <c>adminNote</c>, <c>resolveNote</c> and awards (emoji name, user
    /// id).</summary>
    private static string GraphQLNote(string gid, bool admin, bool? resolve = null, params (string Name, int User)[] awards)
    {
        var nodes = awards.Select(award => $$"""{"name": "{{award.Name}}", "user": {"id": "gid://gitlab/User/{{award.User}}"} }""");
        var resolveNote = resolve is { } value ? $", \"resolveNote\": {Bool(value)}" : "";
        return $$"""
            {"id": "{{gid}}", "userPermissions": {"adminNote": {{Bool(admin)}}{{resolveNote}} },
             "awardEmoji": {"nodes": [{{string.Join(", ", nodes)}}]} }
            """;
    }

    /// <summary>A <c>NoteStates</c> answer page for a merge request (<paramref name="field"/> <c>mergeRequest</c>,
    /// global id <c>MergeRequest/9005</c>, awards thumbsup by user 8 and thumbsdown and clap by the viewer 7) or an issue
    /// (<c>issue</c>, <c>Issue/9003</c>, no awards): discussions as (REST id, resolved, notes), <paramref name="next"/>
    /// the end cursor when another page follows.</summary>
    private static string NoteStatesPage(string field, (string Id, bool? Resolved, string[] Notes)[] discussions, string? next = null)
    {
        var nodes = discussions.Select(discussion =>
            $$"""{"id": "gid://gitlab/Discussion/{{discussion.Id}}", "resolved": {{(discussion.Resolved is { } resolved ? Bool(resolved) : "null")}}, "notes": {"nodes": [{{string.Join(", ", discussion.Notes)}}]} }""");
        var cursor = next is null ? "null" : $"\"{next}\"";
        var item = field == "issue"
            ? """ "id": "gid://gitlab/Issue/9003", "awardEmoji": {"nodes": []} """
            : """ "id": "gid://gitlab/MergeRequest/9005", "awardEmoji": {"nodes": [ """
                + string.Join(", ", new[] { ("thumbsup", 8), ("thumbsdown", 7), ("clap", 7) }
                    .Select(award => $$"""{"name": "{{award.Item1}}", "user": {"id": "gid://gitlab/User/{{award.Item2}}"} }"""))
                + "]}";
        return $$"""
            {"data": {"project": {"{{field}}": { {{item}}, "discussions": {"nodes": [{{string.Join(", ", nodes)}}],
             "pageInfo": {"hasNextPage": {{Bool(next is not null)}}, "endCursor": {{cursor}} } } } } } }
            """;
    }

    /// <summary>Merge request !5's discussions: an individual note 100 by the viewer (7); a resolvable general thread
    /// (root 200 by user 8, reply 201 by the viewer, a system note 202 inside); a resolvable diff thread (300 by user
    /// 8, reply 301 by the viewer); an individual system note 400. Issue #3: a resolvable general thread, root
    /// 500.</summary>
    private static readonly string MrDiscussions = "[" + string.Join(", ", new[]
    {
        RestDiscussion(IndividualID, [RestNote(100, 7, type: null)], individual: true),
        RestDiscussion(ThreadID,
        [
            RestNote(200, 8, resolvable: true), RestNote(201, 7, resolvable: true),
            RestNote(202, 8, type: null, system: true),
        ]),
        RestDiscussion(DiffID,
        [
            RestNote(300, 8, type: "DiffNote", resolvable: true, diff: true),
            RestNote(301, 7, type: "DiffNote", resolvable: true, diff: true),
        ]),
        RestDiscussion(SystemID, [RestNote(400, 8, type: null, system: true)], individual: true),
    }) + "]";

    private static readonly string IssueDiscussions = "[" + RestDiscussion(IssueThreadID, [RestNote(500, 8, resolvable: true)]) + "]";

    /// <summary>The GraphQL answers for !5 (two pages: the general discussions, then the diff one) and issue #3.</summary>
    private static string NoteStates(StubRequest request)
    {
        var body = Json(request);
        var query = body["query"]?.GetValue<string>() ?? "";
        var after = body["variables"]?["after"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        if (query.Contains("issue(iid:", StringComparison.Ordinal))
        {
            return NoteStatesPage("issue",
            [
                (IssueThreadID, true, [GraphQLNote("gid://gitlab/Note/500", admin: false, resolve: true)]),
            ]);
        }

        if (after == "page2")
        {
            return NoteStatesPage("mergeRequest",
            [
                (DiffID, false,
                [
                    GraphQLNote("gid://gitlab/DiffNote/300", admin: false, resolve: false, ("eyes", 7)),
                    GraphQLNote("gid://gitlab/DiffNote/301", admin: true, resolve: false),
                ]),
            ]);
        }

        return NoteStatesPage("mergeRequest",
        [
            (IndividualID, null,
            [
                GraphQLNote("gid://gitlab/Note/100", admin: true, resolve: null, ("thumbsup", 7), ("100", 8), ("thumbsup", 8)),
            ]),
            (ThreadID, false,
            [
                GraphQLNote("gid://gitlab/DiscussionNote/200", admin: false, resolve: true, ("rocket", 7), ("tada", 8)),
                GraphQLNote("gid://gitlab/DiscussionNote/201", admin: true, resolve: true),
                GraphQLNote("gid://gitlab/Note/202", admin: false),
            ]),
        ], next: "page2");
    }

    /// <summary>The reads of the comment fixtures; <paramref name="graphQL"/> answers a <c>NoteStates</c> query (null:
    /// the fixtures').</summary>
    private static StubReply? CommentReads(StubRequest request, string? graphQL = null) => (request.Method, request.Path) switch
    {
        ("GET", MrPath + "/5/discussions") => StubReply.Json(MrDiscussions),
        ("GET", IssuePath + "/3/discussions") => StubReply.Json(IssueDiscussions),
        ("GET", "/gitlab/api/v4/user") => StubReply.Json(User(7, "me")),
        ("POST", GraphQLPath) when Json(request)["query"]?.GetValue<string>().Contains("NoteStates", StringComparison.Ordinal) == true =>
            StubReply.Json(graphQL ?? NoteStates(request)),
        _ => null,
    };

    // Discussions split into general comments (roots, one level of replies, hostKey, resolvable) and diff threads;
    // rights and reactions come from one GraphQL read per page, else the author and no reactions.
    [Fact]
    public async Task CommentNestingRightsAndReactions()
    {
        using var stub = new StubHandler(request => CommentReads(request) ?? NotFound("""{"message": "404 Not Found"}"""));
        var client = Client(stub, Refreshed());

        var comments = await client.CommentsAsync(new HostedItem.PullRequest(5), WriteRepo, Ct);
        // No system note, no diff thread.
        Assert.Equal([100, 200, 201], comments.Select(comment => comment.Id));
        Assert.Equal([null, null, 200], comments.Select(comment => comment.ParentID));
        Assert.Equal([IndividualID, ThreadID, ThreadID], comments.Select(comment => comment.HostKey));
        Assert.Equal([null, true, null], comments.Select(comment => comment.Resolvable));
        Assert.Equal([null, false, null], comments.Select(comment => comment.Resolved));
        Assert.Equal([true, false, true], comments.Select(comment => comment.ViewerCanEdit));
        Assert.Equal([true, false, true], comments.Select(comment => comment.ViewerCanDelete));
        // The default kinds first, another name still shown.
        Assert.Equal([new HostedReaction("thumbsup", 2, true), new HostedReaction("100", 1)], comments[0].Reactions);
        // In ReactionKinds order.
        Assert.Equal([new HostedReaction("tada", 1), new HostedReaction("rocket", 1, true)], comments[1].Reactions);
        Assert.Empty(comments[2].Reactions);
        Assert.Equal("https://git.example.com/gitlab/group/proj/-/merge_requests/5#note_200", comments[1].HtmlURL);

        var reviewComments = await client.ReviewCommentsAsync(5, WriteRepo, Ct);
        Assert.Equal([300, 301], reviewComments.Select(comment => comment.Id));
        Assert.Equal([null, 300], reviewComments.Select(comment => comment.InReplyToID));
        Assert.Equal([DiffID, DiffID], reviewComments.Select(comment => comment.HostKey));
        Assert.Equal([false, true], reviewComments.Select(comment => comment.ViewerCanEdit));
        Assert.Equal([new HostedReaction("eyes", 1, true)], reviewComments[0].Reactions);
        var states = await client.ReviewThreadStatesAsync(5, WriteRepo, Ct);
        Assert.Equal([DiffID], states.Select(state => state.Id));
        // resolveNote is read but not applied yet.
        Assert.True(states[0].ViewerCanResolve);

        var queries = stub.Requests.Where(request => request.Path == GraphQLPath).ToList();
        // Two pages per load, three loads one after another.
        Assert.Equal(6, queries.Count);
        var first = Json(queries[0]);
        Assert.Equal("group/proj", first["variables"]?["projectPath"]?.GetValue<string>());
        Assert.Equal("5", first["variables"]?["iid"]?.GetValue<string>());
        Assert.Null(first["variables"]?["after"]);
        Assert.Equal("page2", Json(queries[1])["variables"]?["after"]?.GetValue<string>());
        var query = first["query"]!.GetValue<string>();
        Assert.Contains("mergeRequest(iid: $iid)", query, StringComparison.Ordinal);
        Assert.Contains("discussions(first: 20", query, StringComparison.Ordinal);
        // Values only in variables.
        Assert.DoesNotContain("group/proj", query, StringComparison.Ordinal);
        // No REST per note.
        Assert.DoesNotContain(stub.Requests, request => request.Path.EndsWith("/award_emoji", StringComparison.Ordinal));
        Assert.DoesNotContain(stub.Requests, request => request.Path.EndsWith("/notes", StringComparison.Ordinal));

        // GraphQL refused: rights fall back to author == viewer, reactions hidden; the issue reads its own path.
        using var failing = new StubHandler(request =>
            CommentReads(request, """{"errors": [{"message": "boom"}], "data": null}""") ?? NotFound("""{"message": "404 Not Found"}"""));
        var fallback = Client(failing, Refreshed());
        var degraded = await fallback.CommentsAsync(new HostedItem.PullRequest(5), WriteRepo, Ct);
        Assert.Equal([true, false, true], degraded.Select(comment => comment.ViewerCanEdit));
        Assert.All(degraded, comment => Assert.Empty(comment.Reactions));
        // REST's resolved without GraphQL.
        Assert.Equal([null, false, null], degraded.Select(comment => comment.Resolved));
        var issueComments = await fallback.CommentsAsync(new HostedItem.Issue(3), WriteRepo, Ct);
        Assert.True(issueComments.Select(comment => comment.Id).SequenceEqual([500L]) && issueComments[0].Resolvable == true);
        Assert.False(issueComments[0].ViewerCanEdit);
        var issueQuery = Json(failing.Requests.Last(request => request.Path == GraphQLPath))["query"]?.GetValue<string>();
        Assert.Contains("issue(iid: $iid)", issueQuery, StringComparison.Ordinal);
    }

    // The five reads of one detail load share one discussions fetch and one GraphQL read; a later read fetches again.
    [Fact]
    public async Task DiscussionsLoadedOnce()
    {
        // Holds the discussions read until the five readers joined the load (the Mac sleeps 0.3 s there).
        using var joined = new ManualResetEventSlim();
        using var stub = new StubHandler(request =>
        {
            if (request.Path == MrPath + "/5/discussions")
                Assert.True(joined.Wait(StubHandler.Patience), "the readers never joined");
            if (request.Path == MrPath + "/5")
                return StubReply.Json(MinimalMR());
            if (request.Path.EndsWith("_events", StringComparison.Ordinal))
                return StubReply.Json("[]");
            return CommentReads(request) ?? NotFound("""{"message": "404 Not Found"}""");
        });
        var client = Client(stub, Refreshed());
        int Count(string path) => stub.Requests.Count(request => request.Path == path);

        // Each reader joins the shared load before its first await.
        var comments = client.CommentsAsync(new HostedItem.PullRequest(5), WriteRepo, Ct);
        var reviewComments = client.ReviewCommentsAsync(5, WriteRepo, Ct);
        var states = client.ReviewThreadStatesAsync(5, WriteRepo, Ct);
        var itemReactions = client.ItemReactionsAsync(new HostedItem.PullRequest(5), WriteRepo, Ct);
        var events = client.TimelineEventsAsync(new HostedItem.PullRequest(5), WriteRepo, Ct);
        joined.Set();

        Assert.Equal([100, 200, 201], (await comments).Select(comment => comment.Id));
        Assert.Equal([300, 301], (await reviewComments).Select(comment => comment.Id));
        Assert.Single(await states);
        // The item's awards join the same load.
        Assert.Equal(["thumbsup", "thumbsdown", "clap"], (await itemReactions).Select(reaction => reaction.Kind));
        // The system notes join the same load.
        Assert.Equal(["note-202", "note-400"], (await events).Select(entry => entry.Id));
        Assert.Equal(1, Count(MrPath + "/5/discussions"));
        // One NoteStates read of two pages.
        Assert.Equal(2, Count(GraphQLPath));

        _ = await client.CommentsAsync(new HostedItem.PullRequest(5), WriteRepo, Ct);
        // The finished load is not kept.
        Assert.Equal(2, Count(MrPath + "/5/discussions"));
    }

    /// <summary>One row of <see cref="CommentWrites"/>: the request it must send last, and what runs it.</summary>
    private sealed record WriteRow(string Method, string Path, string? Query, string? Body, Func<Task> Run);

    // Comment writes send GitLab's method, path and body, on a merge request and an issue; refusals send nothing.
    [Fact]
    public async Task CommentWrites()
    {
        const string mrWithRefs = """
            {"id": 9005, "iid": 5, "title": "T", "state": "opened", "sha": "abc1",
             "web_url": "https://git.example.com/gitlab/group/proj/-/merge_requests/5",
             "source_branch": "feature", "target_branch": "main",
             "diff_refs": {"base_sha": "b0", "start_sha": "s0", "head_sha": "abc1"}}
            """;
        using var stub = new StubHandler(request =>
        {
            if (CommentReads(request) is { } read)
                return read;
            var path = request.Path;
            var query = Json(request)["query"]?.GetValue<string>() ?? "";
            switch (request.Method)
            {
                case "DELETE":
                    return StubReply.Json("", 204);
                case "PUT" when path.EndsWith($"/discussions/{ThreadID}", StringComparison.Ordinal):
                    return StubReply.Json(RestDiscussion(ThreadID, [RestNote(200, 8, resolvable: true, resolved: true)]));
                case "PUT" when path == MrPath + "/5":
                    return StubReply.Json(mrWithRefs);
                case "PUT":
                    return StubReply.Json(RestNote(200, 7));
                case "GET" when path == MrPath + "/5":
                    return StubReply.Json(mrWithRefs);
                case "POST" when path == GraphQLPath:
                    if (query.Contains("discussionToggleResolve", StringComparison.Ordinal))
                        return StubReply.Json("""{"data": {"discussionToggleResolve": {"errors": [], "discussion": {"resolved": true}}}}""");
                    var name = query.Contains("awardEmojiAdd", StringComparison.Ordinal) ? "awardEmojiAdd" : "awardEmojiRemove";
                    return StubReply.Json($$"""{"data": {"{{name}}": {"errors": []} } }""");
                case "POST" when path == MrPath + "/5/discussions" && Json(request)["position"] is null:
                    return StubReply.Json(RestDiscussion(NewThreadID, [RestNote(700, 7, resolvable: true)]), 201);
                case "POST" when path == MrPath + "/5/discussions":
                    return StubReply.Json(RestDiscussion(DiffID, [RestNote(310, 7, type: "DiffNote", resolvable: true, diff: true)]), 201);
                case "POST":
                    return StubReply.Json(RestNote(600, 7), 201);
                default:
                    return NotFound();
            }
        });
        var client = Client(stub, Refreshed());
        var repo = WriteRepo;
        HostedItem pull = new HostedItem.PullRequest(5);
        HostedItem issue = new HostedItem.Issue(3);
        // The loads the detail did: they give the resolvable threads and the global ids the mutations take.
        _ = await client.CommentsAsync(pull, repo, Ct);
        _ = await client.CommentsAsync(issue, repo, Ct);
        // The item's own awards ride the same GraphQL read, counted as a note's (default kinds first).
        Assert.Equal(
            [new HostedReaction("thumbsup", 1), new HostedReaction("thumbsdown", 1, true), new HostedReaction("clap", 1, true)],
            await client.ItemReactionsAsync(pull, repo, Ct));
        Assert.Empty(await client.ItemReactionsAsync(issue, repo, Ct));
        var mrRoot = new HostedCommentRef(HostedCommentKind.General, 200, ThreadID);
        var issueRoot = new HostedCommentRef(HostedCommentKind.General, 500, IssueThreadID);
        var diffNote = new HostedCommentRef(HostedCommentKind.Review, 300, DiffID);
        async Task Inline(HostedInlinePosition position)
        {
            var created = await client.CreateInlineCommentAsync(position, 5, repo, "Hm", Ct);
            Assert.True(created.Id == 310 && created.HostKey == DiffID && created.ViewerCanEdit);
        }

        static string Base(string old = "a.swift", string @new = "a.swift") =>
            "\"position_type\": \"text\", \"base_sha\": \"b0\", \"start_sha\": \"s0\", \"head_sha\": \"abc1\", "
            + $"\"old_path\": \"{old}\", \"new_path\": \"{@new}\"";
        const string discussions = MrPath + "/5/discussions";
        WriteRow[] rows =
        [
            new("POST", MrPath + $"/5/discussions/{ThreadID}/notes", null, """{"body": "hi"}""", async () =>
            {
                var reply = await client.ReplyAsync(mrRoot, pull, repo, "hi", Ct);
                Assert.True(reply.ParentID == 200 && reply.HostKey == ThreadID);
            }),
            new("POST", IssuePath + $"/3/discussions/{IssueThreadID}/notes", null, """{"body": "hi"}""",
                () => client.ReplyAsync(issueRoot, issue, repo, "hi", Ct)),
            new("PUT", MrPath + $"/5/discussions/{ThreadID}", "resolved=true", null, async () =>
                Assert.True(await client.SetGeneralThreadAsync(mrRoot, pull, repo, true, Ct))),
            new("POST", GraphQLPath, null, $$"""{"id": "gid://gitlab/Discussion/{{IssueThreadID}}", "resolve": true}""", async () =>
                Assert.True(await client.SetGeneralThreadAsync(issueRoot, issue, repo, true, Ct))),
            new("PUT", MrPath + "/5/notes/200", null, """{"body": "new"}""", () => client.EditCommentAsync(mrRoot, pull, repo, "new", Ct)),
            new("PUT", MrPath + "/5/notes/300", null, """{"body": "new"}""", () => client.EditCommentAsync(diffNote, pull, repo, "new", Ct)),
            new("PUT", IssuePath + "/3/notes/500", null, """{"body": "new"}""", () => client.EditCommentAsync(issueRoot, issue, repo, "new", Ct)),
            new("PUT", MrPath + "/5", null, """{"description": "new"}""", () => client.EditDescriptionAsync(pull, repo, "new", Ct)),
            new("DELETE", MrPath + "/5/notes/200", null, null, () => client.DeleteCommentAsync(mrRoot, pull, repo, Ct)),
            new("DELETE", IssuePath + "/3/notes/500", null, null, () => client.DeleteCommentAsync(issueRoot, issue, repo, Ct)),
            new("POST", GraphQLPath, null, """{"awardableId": "gid://gitlab/DiscussionNote/200", "name": "thumbsup"}""",
                () => client.AddReactionAsync("thumbsup", mrRoot, pull, repo, Ct)),
            new("POST", GraphQLPath, null, """{"awardableId": "gid://gitlab/Note/500", "name": "eyes"}""",
                () => client.RemoveReactionAsync("eyes", issueRoot, issue, repo, Ct)),
            new("POST", GraphQLPath, null, """{"awardableId": "gid://gitlab/MergeRequest/9005", "name": "thumbsup"}""",
                () => client.AddItemReactionAsync("thumbsup", pull, repo, Ct)),
            new("POST", GraphQLPath, null, """{"awardableId": "gid://gitlab/Issue/9003", "name": "thumbsdown"}""",
                () => client.RemoveItemReactionAsync("thumbsdown", issue, repo, Ct)),
            new("POST", discussions, null, """{"body": "Start"}""", async () =>
            {
                var thread = await client.StartThreadAsync(pull, repo, "Start", Ct);
                Assert.True(thread.Id == 700 && thread.HostKey == NewThreadID && thread.ParentID is null);
                Assert.True(thread.Resolvable == true && thread.Resolved == false && thread.ViewerCanEdit);
            }),
            new("POST", discussions, null, $$"""{"body": "Hm", "position": { {{Base()}}, "new_line": 12} }""",
                () => Inline(new HostedInlinePosition("a.swift", null, 12, HostedLineKind.Added, "abc1"))),
            new("POST", discussions, null, $$"""{"body": "Hm", "position": { {{Base()}}, "old_line": 8} }""",
                () => Inline(new HostedInlinePosition("a.swift", 8, null, HostedLineKind.Removed, "abc1"))),
            new("POST", discussions, null,
                $$"""
                {"body": "Hm", "position": { {{Base("old.swift", "b.swift")}}, "old_line": 10, "new_line": 14,
                 "line_range": {"start": {"old_line": 7, "new_line": 11}, "end": {"old_line": 10, "new_line": 14} } } }
                """,
                () => Inline(new HostedInlinePosition(
                    "b.swift", 10, 14, HostedLineKind.Context, "abc1", OldPath: "old.swift", StartOldLine: 7, StartNewLine: 11))),
            new("POST", discussions, null,
                $$"""
                {"body": "Hm", "position": { {{Base()}}, "new_line": 5,
                 "line_range": {"start": {"type": "new", "new_line": 3}, "end": {"type": "new", "new_line": 5} } } }
                """,
                () => Inline(new HostedInlinePosition("a.swift", null, 5, HostedLineKind.Added, "abc1", StartNewLine: 3))),
        ];

        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            await row.Run();
            var request = stub.Requests[^1];
            Assert.True(row.Method == request.Method, $"row {index}: {request.Method}");
            Assert.True(request.Url.Host == "git.example.com", $"row {index}");
            Assert.True(row.Path == request.Path, $"row {index}: {request.Path}");
            Assert.True(row.Query == RawQuery(request), $"row {index}: {RawQuery(request)}");
            Assert.True($"Bearer {Token}" == request.Header("Authorization"), $"row {index}");
            if (row.Body is null)
            {
                Assert.True(request.Body is null or { Length: 0 }, $"row {index}");
                continue;
            }

            var body = Json(request);
            if (row.Path == GraphQLPath)
            {
                var query = body["query"]?.GetValue<string>() ?? "";
                var expected = JsonNode.Parse(row.Body)!.AsObject();
                foreach (var (_, value) in expected)
                {
                    if (value is JsonValue text && text.TryGetValue<string>(out var word))
                        Assert.False(query.Contains(word, StringComparison.Ordinal), $"row {index}: a value in the query text");
                }

                AssertJson(row.Body, body["variables"], $"row {index}:");
            }
            else
            {
                AssertJson(row.Body, body, $"row {index}:");
            }
        }

        var graphQL = stub.Requests.Where(request => request.Method == "POST" && request.Path == GraphQLPath)
            .Select(request => Json(request)["query"]?.GetValue<string>() ?? "").ToList();
        Assert.Contains(graphQL, query => query.Contains("discussionToggleResolve(input:", StringComparison.Ordinal));
        Assert.Contains(graphQL, query => query.Contains("awardEmojiAdd(input:", StringComparison.Ordinal));
        Assert.Contains(graphQL, query => query.Contains("awardEmojiRemove(input:", StringComparison.Ordinal));

        var sent = stub.Requests.Count;
        // No discussion id.
        await Assert.ThrowsAsync<HostingError>(
            () => client.ReplyAsync(new HostedCommentRef(HostedCommentKind.General, 200), pull, repo, "hi", Ct));
        // An individual note is not resolvable.
        await Assert.ThrowsAsync<HostingError>(() => client.SetGeneralThreadAsync(
            new HostedCommentRef(HostedCommentKind.General, 100, IndividualID), pull, repo, true, Ct));
        // A note without a global id.
        await Assert.ThrowsAsync<HostingError>(
            () => client.AddReactionAsync("tada", new HostedCommentRef(HostedCommentKind.General, 999), pull, repo, Ct));
        // An added line without its new line.
        await Assert.ThrowsAsync<HostingError>(() => Inline(new HostedInlinePosition("a.swift", 4, null, HostedLineKind.Added, "abc1")));
        Assert.Equal(sent, stub.Requests.Count);
    }

    // A new diff thread is refused unsent when the merge request has no diff_refs, or its head is not the patch's.
    [Theory]
    [InlineData("\"diff_refs\": null", false)]
    [InlineData("\"diff_refs\": {\"base_sha\": \"b0\", \"start_sha\": \"s0\", \"head_sha\": \"newer\"}", true)]
    public async Task InlineCommentNeedsDiffRefs(string refs, bool headChanged)
    {
        using var stub = new StubHandler(request => request.Method != "GET"
            ? StubReply.Json("{}", 201)
            : StubReply.Json($$"""
                {"id": 9005, "iid": 5, "title": "T", "state": "opened", "sha": "newer",
                 "web_url": "https://git.example.com/gitlab/group/proj/-/merge_requests/5",
                 "source_branch": "feature", "target_branch": "main", {{refs}}}
                """));
        var client = Client(stub, Refreshed());
        var position = new HostedInlinePosition("a.swift", null, 2, HostedLineKind.Added, "abc1");

        var error = await Assert.ThrowsAsync<HostingError>(() => client.CreateInlineCommentAsync(position, 5, WriteRepo, "Hm", Ct));

        Assert.Equal(headChanged ? HostingErrorKind.HeadChanged : HostingErrorKind.ValidationFailed, error.Kind);
        // Only the merge request read, no POST.
        Assert.Equal(["GET"], stub.Requests.Select(request => request.Method));
    }

    // History entries: every system note (inside a thread too) with GraphQL's action and icon, and the state, label and
    // milestone events in Histq's words; resolved threads say who resolved them (GraphQL, else REST's resolved_by); a
    // refused event list is left out.
    [Fact]
    public async Task HistoryEntriesAndResolvedBy()
    {
        var resolvedNote = $$"""
            {"id": 300, "type": "DiffNote", "body": "note 300", "author": {{User(8, "u8")}},
             "created_at": "2026-11-02T10:00:00Z", "system": false, "resolvable": true, "resolved": true,
             "resolved_by": {{User(7, "u7")}}, "resolved_at": "2026-11-03T09:00:00Z",
             "position": {"old_path": "a.swift", "new_path": "a.swift", "new_line": 1} }
            """;
        var discussions = "[" + string.Join(", ", new[]
        {
            RestDiscussion(ThreadID,
            [
                RestNote(200, 8, resolvable: true, resolved: true), RestNote(201, 7, resolvable: true, resolved: true),
                RestNote(202, 8, type: null, system: true),
            ]),
            RestDiscussion(DiffID, [resolvedNote]),
            RestDiscussion(SystemID, [RestNote(400, 8, type: null, system: true)], individual: true),
        }) + "]";
        var graphQL = $$"""
            {"data": {"project": {"mergeRequest": {"id": "gid://gitlab/MergeRequest/9005", "awardEmoji": {"nodes": []},
             "discussions": {"nodes": [
              {"id": "gid://gitlab/Discussion/{{ThreadID}}", "resolved": true,
               "resolvedAt": "2026-11-04T08:00:00Z", "resolvedBy": {"id": "gid://gitlab/User/8", "username": "u8",
               "name": "User 8", "avatarUrl": "/gitlab/uploads/a/8.png"},
               "notes": {"nodes": [
                {"id": "gid://gitlab/DiscussionNote/200", "userPermissions": {"adminNote": false} },
                {"id": "gid://gitlab/Note/202", "systemNoteIconName": "comment",
                 "systemNoteMetadata": {"action": "discussion"} }]} },
              {"id": "gid://gitlab/Discussion/{{DiffID}}", "resolved": true, "resolvedAt": null,
               "resolvedBy": null, "notes": {"nodes": []} },
              {"id": "gid://gitlab/Discussion/{{SystemID}}", "resolved": null,
               "notes": {"nodes": [{"id": "gid://gitlab/Note/400", "systemNoteIconName": "commit",
                                    "systemNoteMetadata": {"action": "commit"} }]} }],
             "pageInfo": {"hasNextPage": false, "endCursor": null} } } } } }
            """;
        using var stub = new StubHandler(request => request.Path switch
        {
            MrPath + "/5/discussions" => StubReply.Json(discussions),
            GraphQLPath => StubReply.Json(graphQL),
            "/gitlab/api/v4/user" => StubReply.Json(User(7, "me")),
            MrPath + "/5/resource_state_events" => StubReply.Json($$"""
                [{"id": 11, "user": {{User(8, "u8")}}, "created_at": "2026-11-05T10:00:00Z", "state": "closed",
                  "source_merge_request": {"iid": 9} },
                 {"id": 12, "user": {{User(8, "u8")}}, "created_at": "2026-11-06T10:00:00Z", "state": "opened"},
                 {"id": 13, "user": {{User(7, "u7")}}, "created_at": "2026-11-07T10:00:00Z", "state": "merged"}]
                """),
            MrPath + "/5/resource_label_events" => StubReply.Json($$"""
                [{"id": 21, "user": {{User(7, "u7")}}, "created_at": "2026-11-05T11:00:00Z", "action": "add",
                  "label": {"id": 1, "name": "bug", "color": "#d73a4a"} },
                 {"id": 22, "user": {{User(7, "u7")}}, "created_at": "2026-11-05T12:00:00Z",
                  "action": "remove", "label": {"id": 2, "name": "needs <b>review</b> *now*"} },
                 {"id": 23, "user": null, "created_at": "2026-11-05T13:00:00Z", "action": "add", "label": null}]
                """),
            MrPath + "/5/resource_milestone_events" => StubReply.Json("""{"message": "403 Forbidden"}""", 403),
            _ => NotFound("""{"message": "404 Not Found"}"""),
        });
        var client = Client(stub, Refreshed());

        var events = await client.TimelineEventsAsync(new HostedItem.PullRequest(5), WriteRepo, Ct);
        Assert.Equal(
            ["note-202", "note-400", "state-11", "state-12", "state-13", "label-21", "label-22", "label-23"],
            events.Select(entry => entry.Id));
        Assert.Equal(
            [
                "note 202", "note 400", "closed via merge request !9", "reopened", "merged", "added ~bug label",
                "removed ~\"needs <b>review</b> *now*\" label", "added a label",
            ],
            events.Select(entry => entry.Text));
        // A host's label name is escaped plain text, never Markdown or HTML.
        Assert.Equal("<p>removed ~&quot;needs &lt;b&gt;review&lt;/b&gt; *now*&quot; label</p>", events[6].TextHTML);
        Assert.Equal(["discussion", "commit", "state", "state", "state", "label", "label", "label"], events.Select(entry => entry.Action));
        Assert.Equal(
            ["comment", "commit", "merge-request-close", "work-item-issue", "merge", "label", "label", "label"],
            events.Select(entry => entry.Icon));
        Assert.True(events[0].Actor?.Login == "u8" && events[2].Actor?.Login == "u8" && events[7].Actor is null);
        Assert.Equal(DateTimeOffset.Parse("2026-11-05T10:00:00Z", CultureInfo.InvariantCulture), events[2].CreatedAt);
        // The body through MarkdownHtml, never raw.
        Assert.Equal("<p>note 202</p>\n", events[0].TextHTML);
        // A refused list is left out.
        Assert.DoesNotContain(events, entry => entry.Id.StartsWith("milestone-", StringComparison.Ordinal));

        var comments = await client.CommentsAsync(new HostedItem.PullRequest(5), WriteRepo, Ct);
        // System notes stay out of the comments.
        Assert.Equal([200, 201], comments.Select(comment => comment.Id));
        // GraphQL's resolver.
        Assert.True(comments[0].ResolvedBy?.Login == "u8" && comments[0].ResolvedBy?.Id == 8);
        // GraphQL's avatar path on the host.
        Assert.Equal("https://git.example.com/gitlab/uploads/a/8.png", comments[0].ResolvedBy?.AvatarURL);
        Assert.Equal(DateTimeOffset.Parse("2026-11-04T08:00:00Z", CultureInfo.InvariantCulture), comments[0].ResolvedAt);
        // Only the root.
        Assert.Null(comments[1].ResolvedBy);
        var reviewComments = await client.ReviewCommentsAsync(5, WriteRepo, Ct);
        // REST's resolved_by without GraphQL's.
        Assert.Equal("u7", reviewComments[0].ResolvedBy?.Login);
        Assert.Equal(DateTimeOffset.Parse("2026-11-03T09:00:00Z", CultureInfo.InvariantCulture), reviewComments[0].ResolvedAt);

        var query = Json(stub.Requests.First(request => request.Path == GraphQLPath))["query"]?.GetValue<string>();
        Assert.Contains("systemNoteMetadata { action }", query, StringComparison.Ordinal);
    }

    // GitLab offers the comment interactions and its 8 default reactions.
    [Fact]
    public void CommentCapabilities()
    {
        var client = new GitLabClient(Fixed);
        const HostingCapabilities wanted =
            HostingCapabilities.GeneralReplies | HostingCapabilities.ResolveGeneralThreads | HostingCapabilities.EditComments
            | HostingCapabilities.DeleteComments | HostingCapabilities.Reactions | HostingCapabilities.NewInlineComments
            | HostingCapabilities.MultiLineInlineComments;
        Assert.True(client.Capabilities.HasFlag(wanted));
        Assert.Equal(["thumbsup", "thumbsdown", "laughing", "tada", "confused", "heart", "rocket", "eyes"], client.ReactionKinds);
    }

    // Suggested changes

    // A diff note's suggestions come from the discussions list onto its comment, old lines in its HTML; applying one PUTs
    // /suggestions/:id/apply under the API root, without a body; another host's project is refused unsent.
    [Fact]
    public async Task SuggestionsReadAndApply()
    {
        using var stub = new StubHandler(request => (request.Method, request.Path) switch
        {
            ("GET", MrPath + "/5/discussions") => StubReply.Json($$"""
                [{"id": "{{DiffID}}", "notes": [{"id": 10, "type": "DiffNote", "resolvable": true,
                  "body": "Shorter:\n\n```suggestion:-0+0\nlet a = <b>\n```",
                  "position": {"new_path": "a.swift", "old_path": "a.swift", "new_line": 3},
                  "suggestions": [{"id": 77, "from_line": 3, "to_line": 3, "appliable": true, "applied": false,
                                   "from_content": "let a = 1 & 2\n", "to_content": "let a = <b>\n"},
                                  {"id": 78, "appliable": false, "applied": true}]},
                 {"id": 11, "type": "DiffNote", "body": "ok", "resolvable": true,
                  "position": {"new_path": "a.swift", "old_path": "a.swift", "new_line": 3} }]}]
                """),
            ("PUT", "/gitlab/api/v4/suggestions/77/apply") => StubReply.Json("""{"id": 77, "appliable": false, "applied": true}"""),
            ("PUT", "/gitlab/api/v4/suggestions/batch_apply") => StubReply.Json(
                """[{"id": 77, "appliable": false, "applied": true}, {"id": 79, "applied": true}]"""),
            _ => NotFound(),
        });
        var client = Client(stub, Refreshed());
        Assert.True(client.Capabilities.HasFlag(HostingCapabilities.Suggestions | HostingCapabilities.ApplySuggestions));

        var comments = await client.ReviewCommentsAsync(5, WriteRepo, Ct);
        Assert.Equal([2, 0], comments.Select(comment => comment.Suggestions.Count));
        Assert.Equal(
            new HostedSuggestion(77, Appliable: true, Applied: false, FromLine: 3, ToLine: 3, FromContent: "let a = 1 & 2\n", ToContent: "let a = <b>\n"),
            comments[0].Suggestions[0]);
        Assert.True(comments[0].Suggestions[1].Applied && !comments[0].Suggestions[1].Appliable);
        // from_content as the old lines, all escaped.
        Assert.Contains(
            "<div class=\"del\">let a = 1 &amp; 2</div><div class=\"add\">let a = &lt;b&gt;</div>",
            comments[0].BodyHTML, StringComparison.Ordinal);

        await client.ApplySuggestionAsync(77, WriteRepo, Ct);
        var apply = stub.Requests[^1];
        Assert.Equal("PUT", apply.Method);
        Assert.Equal("https://git.example.com/gitlab/api/v4/suggestions/77/apply", apply.Url.AbsoluteUri);
        Assert.True(apply.Body is null or { Length: 0 });
        AssertFresh(apply);

        var sent = stub.Requests.Count;
        await Assert.ThrowsAsync<HostingError>(
            () => client.ApplySuggestionAsync(77, new HostedRepository("gitlab.com", ["group", "proj"]), Ct));
        Assert.Equal(sent, stub.Requests.Count);

        // A batch: one PUT with every id, under the API root.
        await client.ApplySuggestionsAsync([77, 79], WriteRepo, Ct);
        var batch = stub.Requests[^1];
        Assert.Equal("PUT", batch.Method);
        Assert.Equal("https://git.example.com/gitlab/api/v4/suggestions/batch_apply", batch.Url.AbsoluteUri);
        AssertJson("""{"ids": [77, 79]}""", Json(batch));
        var batched = stub.Requests.Count;
        await Assert.ThrowsAsync<HostingError>(() => client.ApplySuggestionsAsync([], WriteRepo, Ct));
        await Assert.ThrowsAsync<HostingError>(
            () => client.ApplySuggestionsAsync([77], new HostedRepository("gitlab.com", ["group", "proj"]), Ct));
        // An empty batch and another host are refused unsent.
        Assert.Equal(batched, stub.Requests.Count);
    }

    // Draft notes (pending review)

    // The pending review is the user's draft notes: a diff draft at its place, a reply named by its discussion (joined to
    // its thread on merge), a general draft left out, each pending with an id in its own band, the user as author,
    // theirs to edit and delete, no reactions; none is empty.
    [Fact]
    public async Task DraftNotesRead()
    {
        using var stub = new StubHandler(request =>
        {
            if (request.Path == "/gitlab/api/v4/user")
                return StubReply.Json(User(7, "me"));
            if (request.Path == MrPath + "/6/draft_notes")
                return StubReply.Json("[]");
            return StubReply.Json("""
                [{"id": 5, "author_id": 7, "merge_request_id": 11, "resolve_discussion": false, "discussion_id": null,
                  "note": "On a line", "commit_id": null, "line_code": null,
                  "position": {"base_sha": "b0", "start_sha": "s0", "head_sha": "abc1", "old_path": "a.swift",
                               "new_path": "a.swift", "position_type": "text", "old_line": null, "new_line": 4,
                               "line_range": null}},
                 {"id": 6, "author_id": 7, "discussion_id": "disc-1", "note": "A reply", "position": null},
                 {"id": 7, "author_id": 7, "discussion_id": null, "note": "General",
                  "position": {"base_sha": null, "start_sha": null, "head_sha": null, "old_path": null,
                               "new_path": null, "position_type": "text", "old_line": null, "new_line": null,
                               "line_range": null}}]
                """);
        });
        var client = Client(stub, Refreshed());

        var review = await client.PendingReviewAsync(5, WriteRepo, Ct);

        Assert.True(review.HostKey is null && !review.IsEmpty);
        Assert.Equal([HostedPendingReview.Id(5), HostedPendingReview.Id(6)], review.Comments.Select(comment => comment.Id));
        Assert.All(review.Comments, comment => Assert.True(comment.IsPending && comment.User?.Login == "me"));
        Assert.All(review.Comments, comment => Assert.True(comment.ViewerCanEdit && comment.ViewerCanDelete && comment.ViewerCanReact == false));
        Assert.True(review.Comments[0].Path == "a.swift" && review.Comments[0].Line == 4 && review.Comments[0].Side == "RIGHT");
        Assert.True(review.Comments[1].Path.Length == 0 && review.Comments[1].HostKey == "disc-1");
        Assert.Equal(MrPath + "/5/draft_notes", stub.Requests[0].Path);
        var root = new HostedReviewComment { Id = 300, Path = "b.swift", HostKey = "disc-1" };
        var merged = review.Merged([root]);
        Assert.Equal([300, HostedPendingReview.Id(5), HostedPendingReview.Id(6)], merged.Select(comment => comment.Id));
        Assert.True(merged[^1].InReplyToID == 300 && merged[^1].Path == "b.swift");

        Assert.True((await client.PendingReviewAsync(6, WriteRepo, Ct)).IsEmpty);
    }

    // Draft note writes: a line's draft has the diff position of a new thread, a reply its discussion; submit
    // bulk-publishes then approves or posts the summary as a note; discard deletes each draft read again.
    [Fact]
    public async Task DraftNoteWrites()
    {
        const string mrWithRefs = """
            {"id": 9005, "iid": 5, "title": "T", "state": "opened", "sha": "abc1",
             "web_url": "https://git.example.com/gitlab/group/proj/-/merge_requests/5",
             "source_branch": "feature", "target_branch": "main",
             "diff_refs": {"base_sha": "b0", "start_sha": "s0", "head_sha": "abc1"}}
            """;
        using var stub = new StubHandler(request => (request.Method, request.Path) switch
        {
            ("GET", "/gitlab/api/v4/user") => StubReply.Json(User(7, "me")),
            ("GET", MrPath + "/5") => StubReply.Json(mrWithRefs),
            ("GET", MrPath + "/5/draft_notes") => StubReply.Json("""[{"id": 21, "note": "a", "position": null}, {"id": 22, "note": "b"}]"""),
            ("POST", MrPath + "/5/draft_notes") => StubReply.Json("""{"id": 30, "note": "x"}""", 201),
            ("POST", MrPath + "/5/draft_notes/bulk_publish") or ("DELETE", _) => StubReply.Json("", 204),
            ("POST", MrPath + "/5/approve") => StubReply.Json($$"""{"approved_by": [{"user": {{User(7, "me")}} }]}""", 201),
            ("POST", MrPath + "/5/notes") => StubReply.Json(RestNote(400, 7), 201),
            _ => NotFound(),
        });
        var client = Client(stub, Refreshed());
        var repo = WriteRepo;
        var position = new HostedInlinePosition("a.swift", null, 5, HostedLineKind.Added, "abc1", StartNewLine: 3);

        await client.AddPendingCommentAsync(new HostedPendingTarget.Line(position), new HostedPendingReview(), 5, repo, "Line", Ct);
        var line = stub.Requests[^1];
        Assert.True(line.Method == "POST" && line.Path == MrPath + "/5/draft_notes");
        AssertJson("""
            {"note": "Line",
             "position": {"position_type": "text", "base_sha": "b0", "start_sha": "s0", "head_sha": "abc1",
                          "old_path": "a.swift", "new_path": "a.swift", "new_line": 5,
                          "line_range": {"start": {"type": "new", "new_line": 3}, "end": {"type": "new", "new_line": 5}}}}
            """, Json(line));
        await client.AddPendingCommentAsync(
            new HostedPendingTarget.Reply(new HostedThreadRef(300, "disc-1")), new HostedPendingReview(), 5, repo, "Reply", Ct);
        AssertJson("""{"note": "Reply", "in_reply_to_discussion_id": "disc-1"}""", Json(stub.Requests[^1]));

        var sent = stub.Requests.Count;
        await client.SubmitPendingReviewAsync(new HostedPendingReview(), 5, repo, HostedReviewEvent.Approve, null, Ct);
        Assert.Equal(
            [$"POST {MrPath}/5/draft_notes/bulk_publish", $"POST {MrPath}/5/approve"],
            stub.Requests.Skip(sent).Select(Line).Where(text => !text.EndsWith("/user", StringComparison.Ordinal)));
        var publish = stub.Requests[sent];
        // No summary in bulk_publish: it records no approval.
        Assert.True(publish.Body is null or { Length: 0 });
        sent = stub.Requests.Count;
        await client.SubmitPendingReviewAsync(new HostedPendingReview(), 5, repo, HostedReviewEvent.Comment, "Summary", Ct);
        var summary = stub.Requests.Skip(sent).ToList();
        Assert.Equal([$"{MrPath}/5/draft_notes/bulk_publish", $"{MrPath}/5/notes"], summary.Select(request => request.Path));
        Assert.Equal("Summary", Json(summary[^1])["body"]?.GetValue<string>());

        sent = stub.Requests.Count;
        await client.DiscardPendingReviewAsync(new HostedPendingReview(), 5, repo, Ct);
        Assert.Equal(
            [$"GET {MrPath}/5/draft_notes", $"DELETE {MrPath}/5/draft_notes/21", $"DELETE {MrPath}/5/draft_notes/22"],
            stub.Requests.Skip(sent).Select(Line));
        Assert.All(stub.Requests, AssertFresh);
    }

    // A pending comment's edit and delete are PUT and DELETE .../draft_notes/:draft_note_id with the draft's own id (the
    // band taken off), never the notes endpoints; a published id is refused unsent, and the note edit, delete and award
    // writes refuse a draft's id unsent.
    [Fact]
    public async Task DraftNoteEditAndDelete()
    {
        using var stub = new StubHandler(request => request.Method == "PUT"
            ? StubReply.Json("""{"id": 21, "note": "New", "position": null}""")
            : StubReply.Json("", 204));
        var client = Client(stub, Refreshed());
        var draft = new HostedCommentRef(HostedCommentKind.Review, HostedPendingReview.Id(21));
        Assert.True(client.Capabilities.HasFlag(HostingCapabilities.EditPendingComments));

        await client.EditPendingCommentAsync(draft, 5, WriteRepo, "New", Ct);
        await client.DeletePendingCommentAsync(draft, 5, WriteRepo, Ct);

        Assert.Equal([$"PUT {MrPath}/5/draft_notes/21", $"DELETE {MrPath}/5/draft_notes/21"], stub.Requests.Select(Line));
        AssertJson("""{"note": "New"}""", Json(stub.Requests[0]));
        Assert.All(stub.Requests, AssertFresh);

        var count = stub.Requests.Count;
        var published = new HostedCommentRef(HostedCommentKind.Review, 21);
        HostedItem pull = new HostedItem.PullRequest(5);
        await Assert.ThrowsAsync<HostingError>(() => client.EditPendingCommentAsync(published, 5, WriteRepo, "x", Ct));
        await Assert.ThrowsAsync<HostingError>(() => client.DeletePendingCommentAsync(published, 5, WriteRepo, Ct));
        await Assert.ThrowsAsync<HostingError>(() => client.EditCommentAsync(draft, pull, WriteRepo, "x", Ct));
        await Assert.ThrowsAsync<HostingError>(() => client.DeleteCommentAsync(draft, pull, WriteRepo, Ct));
        await Assert.ThrowsAsync<HostingError>(() => client.AddReactionAsync("thumbsup", draft, pull, WriteRepo, Ct));
        // Refused unsent.
        Assert.Equal(count, stub.Requests.Count);
    }

    // A GitLab without draft notes (404): the read throws NotFound (the app hides the feature), a write says it in
    // words; GitLab never routes immediate writes through drafts.
    [Fact]
    public async Task DraftNotesUnavailable()
    {
        using var stub = new StubHandler(request =>
        {
            if (request.Path == "/gitlab/api/v4/user")
                return StubReply.Json(User(7, "me"));
            if (request.Path.EndsWith("/discussions/disc-1/notes", StringComparison.Ordinal))
                return StubReply.Json(RestNote(401, 7), 201);
            return NotFound("""{"message": "404 Not Found"}""");
        });
        var client = Client(stub, Refreshed());

        Assert.Equal(HostingError.NotFound(), await Assert.ThrowsAsync<HostingError>(() => client.PendingReviewAsync(5, WriteRepo, Ct)));
        var refused = await Assert.ThrowsAsync<HostingError>(() => client.AddPendingCommentAsync(
            new HostedPendingTarget.Reply(new HostedThreadRef(300, "disc-1")), new HostedPendingReview(), 5, WriteRepo, "x", Ct));
        Assert.Equal(HostingErrorKind.ValidationFailed, refused.Kind);
        Assert.Contains("15.11", refused.Text, StringComparison.Ordinal);
        Assert.True(client.Capabilities.HasFlag(HostingCapabilities.PendingReviews) && !((IHostingProvider)client).RoutesThroughPendingReview);
        var pending = new HostedReviewComment { Id = 1, Path = "a", IsPending = true };
        var sent = stub.Requests.Count;
        IHostingProvider provider = client;
        await provider.ReplyAsync(
            new HostedThreadRef(300, "disc-1"), 5, WriteRepo, "now", new HostedPendingReview { Comments = [pending] }, Ct);
        Assert.Equal([$"{MrPath}/5/discussions/disc-1/notes"], stub.Requests.Skip(sent).Select(request => request.Path));
    }
}
