// Contract tests for the Bitbucket Cloud client, served by StubHandler with inline JSON: no test reaches the network,
// and the tokens are made-up ones. They guard the token (only in the `Authorization` header, only under
// `https://api.bitbucket.org/2.0`, refreshed once after a 401, never sent to a `next` page or a merge's `Location`
// elsewhere), the merge's head check, and the mapping of a pull request's threads into the hosted models.
//
// Ported from BitbucketCloudClientTests.swift at 76522de: its 23 tests, one named row each (a parameterized Swift test
// is one Theory, its arguments as InlineData, or as TheoryData where they are not constants). How the Swift stub maps:
// a redirect is a 3xx with a Location header that HostingHttp follows itself (the stub never does); the merge polls
// wait no time (MergePollDelay zero), as the Swift client's `mergePollDelay = .zero`; methods the client leaves to the
// protocol's defaults are called through IHostingProvider.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Histq.Core.Tests;

public sealed class BitbucketCloudClientTests
{
    /// <summary>Made-up tokens; the tests look for them where they must never be.</summary>
    private const string Token = GitLabClientTests.Token;

    private const string StaleToken = GitLabClientTests.StaleToken;

    private static readonly HostedRepository Repo = new("bitbucket.org", ["ws", "repo"]);

    private const string RepoPath = "/2.0/repositories/ws/repo";

    private const string PrPath = RepoPath + "/pullrequests/5";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Account(string uuid, string nickname) =>
        $$$"""{"uuid": "{{{{uuid}}}}", "display_name": "User {{{nickname}}}", "nickname": "{{{nickname}}}", "links": {"avatar": {"href": "https://avatar.example/{{{nickname}}}.png"} } }""";

    /// <summary>A pull request #<paramref name="id"/> whose source is <paramref name="hash"/> on <c>feature</c>, in
    /// <c>ws/repo</c> or (<paramref name="fork"/>) in another repository.</summary>
    private static string PullRequest(int id = 5, string hash = "abc123def456", bool fork = false) => $$$"""
        {"id": {{{id}}}, "title": "Add feature", "state": "OPEN", "draft": true, "author": {{{Account("u1", "me")}}},
         "summary": {"raw": "Body", "markup": "markdown", "html": "<p>Body</p>"},
         "rendered": {"description": {"raw": "Body", "html": "<p>Rendered</p>"}},
         "source": {"branch": {"name": "feature"}, "commit": {"hash": "{{{hash}}}"},
                    "repository": {"uuid": "{{{(fork ? "{r2}" : "{r1}")}}}", "full_name": "{{{(fork ? "someone/repo" : "ws/repo")}}}"}},
         "destination": {"branch": {"name": "main", "merge_strategies": ["merge_commit", "squash"]},
                         "commit": {"hash": "0011223344aa"}, "repository": {"uuid": "{r1}", "full_name": "ws/repo"}},
         "reviewers": [{{{Account("u2", "rev")}}}],
         "participants": [{"user": {{{Account("u2", "rev")}}}, "role": "REVIEWER", "approved": true, "state": "approved",
                           "participated_on": "2026-11-03T10:00:00.123456+00:00"},
                          {"user": {{{Account("u3", "other")}}}, "role": "PARTICIPANT", "approved": false,
                           "state": "changes_requested"},
                          {"user": {{{Account("u4", "quiet")}}}, "role": "PARTICIPANT", "approved": false, "state": null}],
         "comment_count": 3, "created_on": "2026-11-01T10:00:00.123456+00:00",
         "updated_on": "2026-11-02T10:00:00+00:00",
         "links": {"html": {"href": "https://bitbucket.org/ws/repo/pull-requests/{{{id}}}"} } }
        """;

    /// <summary>A client whose provider hands out <see cref="StaleToken"/> until it is told that token was refused,
    /// then <see cref="Token"/> (by default one that already refreshed), and whose merge polls do not wait.</summary>
    private static BitbucketCloudClient Client(
        StubHandler stub, GitLabClientTests.Refreshes? refreshes = null, int mergePolls = 30) =>
        new((refreshes ?? GitLabClientTests.Refreshed()).Provider, stub.Client)
        {
            MergePollDelay = TimeSpan.Zero,
            MergePolls = mergePolls,
        };

    private static JsonObject Json(StubRequest request) => GitLabClientTests.Json(request);

    /// <summary>Every value of the query item <paramref name="name"/> (percent-decoded), in order (Swift's
    /// <c>queryItems</c> filtered by name).</summary>
    internal static string[] Query(StubRequest request, string name)
    {
        var query = request.Url.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
        return
        [
            .. query.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Split('=', 2))
                .Where(pair => Uri.UnescapeDataString(pair[0]) == name)
                .Select(pair => pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : ""),
        ];
    }

    private static void AssertFresh(StubRequest request) => Assert.Equal($"Bearer {Token}", request.Header("Authorization"));

    private static StubReply NotFound() => StubReply.Json("{}", 404);

    private static DateTimeOffset Date(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);

    // Token

    // The token goes only in the Authorization header, only to api.bitbucket.org under /2.0; a 401 refreshes it once
    // and retries.
    [Fact]
    public async Task TokenOnlyUnderAPIBase()
    {
        static string Repository(string fullName, string clone) => $$$"""
            {"uuid": "{{{{fullName}}}}", "full_name": "{{{fullName}}}", "name": "Name", "is_private": true,
             "links": {"clone": [{"name": "https", "href": "{{{clone}}}"}, {"name": "ssh", "href": "git@bitbucket.org:{{{fullName}}}.git"}]}}
            """;
        using var stub = new StubHandler(request =>
        {
            if (request.Header("Authorization") != $"Bearer {Token}")
                return StubReply.Json("""{"type": "error", "error": {"message": "Unauthorized"}}""", 401);
            switch (request.Path)
            {
                case "/2.0/user":
                    return StubReply.Json(Account("u1", "me"));
                case "/2.0/user/workspaces":
                    if (Query(request, "page") is ["2"])
                        return StubReply.Json("""{"values": [{"workspace": {"slug": "other"}}]}""");
                    return StubReply.Json(
                        """{"values": [{"workspace": {"slug": "ws"}}], "next": "https://api.bitbucket.org/2.0/user/workspaces?pagelen=50&page=2"}""");
                case "/2.0/repositories/ws":
                    return StubReply.Json($$$"""
                        {"values": [{{{Repository("ws/repo", "https://me@bitbucket.org/ws/repo.git")}}},
                                    {{{Repository("ws/elsewhere", "https://evil.example/ws/elsewhere.git")}}}]}
                        """);
                case "/2.0/repositories/other":
                    return StubReply.Json($"{{\"values\": [{Repository("other/tools", "https://bitbucket.org/other/tools.git")}]}}");
                default:
                    return NotFound();
            }
        });
        var refreshes = new GitLabClientTests.Refreshes();
        var client = Client(stub, refreshes);

        var me = await client.CurrentUserAsync(Ct);
        Assert.True(me is { Login: "me", ReviewerID: "{u1}", Name: "User me" }, $"{me}");
        var repos = await client.UserRepositoriesAsync(Ct);

        Assert.Equal(1, refreshes.Count);
        // A clone link off bitbucket.org is left out.
        Assert.Equal(["other/tools", "ws/repo"], repos.Select(repo => repo.FullName));
        Assert.Equal(["https://bitbucket.org/other/tools.git", "https://me@bitbucket.org/ws/repo.git"], repos.Select(repo => repo.CloneURL));
        Assert.Equal(["other", "ws"], repos.Select(repo => repo.Owner.Login));
        Assert.All(repos, repo => Assert.True(repo.IsPrivate));
        var requests = stub.Requests;
        Assert.Equal(
            ["/2.0/user", "/2.0/user", "/2.0/user/workspaces", "/2.0/user/workspaces", "/2.0/repositories/ws", "/2.0/repositories/other"],
            requests.Select(request => request.Path));
        Assert.Equal($"Bearer {StaleToken}", requests[0].Header("Authorization"));
        Assert.All(requests.Skip(1), AssertFresh);
        Assert.All(requests, request =>
        {
            Assert.True(request.Url is { Scheme: "https", Host: "api.bitbucket.org" }, request.Url.AbsoluteUri);
            Assert.DoesNotContain(Token, request.Url.AbsoluteUri, StringComparison.Ordinal);
            Assert.DoesNotContain(StaleToken, request.Url.AbsoluteUri, StringComparison.Ordinal);
        });
        Assert.DoesNotContain(Token, client.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(StaleToken, client.ToString(), StringComparison.Ordinal);
    }

    // A next page outside api.bitbucket.org/2.0 is refused, so the token never goes there.
    [Theory]
    [InlineData("https://evil.example/2.0/repositories/ws/repo/pullrequests?page=2")]
    [InlineData("http://api.bitbucket.org/2.0/repositories/ws/repo/pullrequests?page=2")]
    [InlineData("https://api.bitbucket.org/internal/repositories/ws/repo/pullrequests?page=2")]
    [InlineData("https://api.bitbucket.org/2.0evil/repositories/ws/repo/pullrequests?page=2")]
    [InlineData("https://api.bitbucket.org/2.0/../internal?page=2")]
    [InlineData("https://bitbucket.org/2.0/repositories/ws/repo/pullrequests?page=2")]
    public async Task NextPageOutsideAPIIsRefused(string next)
    {
        using var stub = new StubHandler(_ => StubReply.Json($"{{\"values\": [{PullRequest()}], \"next\": \"{next}\"}}"));
        var client = Client(stub);

        Assert.Equal(
            HostingError.InvalidResponse("a next-page link to another host"),
            await Assert.ThrowsAsync<HostingError>(() => client.PullRequestsAsync(Repo, HostedListState.Open, Ct)));
        Assert.Equal([RepoPath + "/pullrequests"], stub.Requests.Select(request => request.Path));
    }

    // The diff's redirect to the repository diff (same origin, under /2.0) is followed with the token; one elsewhere is
    // not.
    [Theory]
    [InlineData("https://api.bitbucket.org/2.0/repositories/ws/repo/diff/abc123def456..0011223344aa?topic=true", true)]
    [InlineData("https://bitbucket.org/ws/repo/diff/abc..def", false)]
    [InlineData("https://api.bitbucket.org/internal/diff/abc..def", false)]
    [InlineData("https://evil.example/2.0/repositories/ws/repo/diff/abc..def", false)]
    public async Task DiffRedirect(string target, bool isFollowed)
    {
        const string diff = """
            diff --git a/src/app.swift b/src/app.swift
            index 1111111..2222222 100644
            --- a/src/app.swift
            +++ b/src/app.swift
            @@ -1,3 +1,3 @@
             line one
            -old two
            +new two
             line three
            diff --git a/new.txt b/new.txt
            new file mode 100644
            index 0000000..3333333
            --- /dev/null
            +++ b/new.txt
            @@ -0,0 +1 @@
            +hello
            diff --git a/old.txt b/renamed.txt
            similarity index 100%
            rename from old.txt
            rename to renamed.txt
            diff --git a/logo.png b/logo.png
            index 4444444..5555555 100644
            Binary files a/logo.png and b/logo.png differ

            """;
        using var stub = new StubHandler(request => request.Path == PrPath + "/diff"
            ? StubReply.Redirect(target)
            : StubReply.Json(diff, headers: new Dictionary<string, string> { ["Content-Type"] = "text/plain" }));
        var client = Client(stub);

        if (isFollowed)
        {
            var files = await client.PullRequestFilesAsync(5, Repo, Ct);
            Assert.Equal(["src/app.swift", "new.txt", "renamed.txt", "logo.png"], files.Select(file => file.Filename));
            Assert.Equal(["modified", "added", "renamed", "modified"], files.Select(file => file.Status));
            Assert.Equal([1, 1, 0, 0], files.Select(file => file.Additions));
            Assert.Equal([1, 0, 0, 0], files.Select(file => file.Deletions));
            Assert.Equal("@@ -1,3 +1,3 @@\n line one\n-old two\n+new two\n line three", files[0].Patch);
            Assert.Equal("@@ -0,0 +1 @@\n+hello", files[1].Patch);
            Assert.True(files[2] is { Patch: null, PreviousFilename: "old.txt" });
            Assert.Null(files[3].Patch); // a binary file has no patch
            Assert.Equal(["https://api.bitbucket.org" + PrPath + "/diff", target], stub.Requests.Select(request => request.Url.AbsoluteUri));
            // HostingHttp puts the token back on a redirect it follows.
            AssertFresh(stub.Requests[^1]);
            Assert.Equal("text/plain", stub.Requests[0].Header("Accept"));
        }
        else
        {
            await Assert.ThrowsAsync<HostingError>(() => client.PullRequestFilesAsync(5, Repo, Ct));
            // Nothing reaches the target.
            Assert.Equal([PrPath + "/diff"], stub.Requests.Select(request => request.Path));
        }
    }

    // A file whose lines end in CRLF keeps them and does not swallow the next file.
    [Fact]
    public async Task CrlfDiff()
    {
        const string diff = "diff --git a/win.txt b/win.txt\n--- a/win.txt\n+++ b/win.txt\n@@ -1 +1 @@\n-old\r\n+new\r\n"
            + "diff --git a/b.txt b/b.txt\n--- a/b.txt\n+++ b/b.txt\n@@ -1 +1 @@\n-x\n+y\n";
        using var stub = new StubHandler(_ => StubReply.Json(diff));

        var files = await Client(stub).PullRequestFilesAsync(5, Repo, Ct);

        Assert.Equal(["win.txt", "b.txt"], files.Select(file => file.Filename));
        Assert.Equal("@@ -1 +1 @@\n-old\r\n+new\r", files[0].Patch);
        Assert.Equal("@@ -1 +1 @@\n-x\n+y", files[^1].Patch);
        Assert.Equal([1, 1], files.Select(file => file.Additions));
        Assert.Equal([1, 1], files.Select(file => file.Deletions));
    }

    // Bitbucket's error body gives the message.
    [Fact]
    public async Task ErrorMessage()
    {
        using var stub = new StubHandler(_ => StubReply.Json(
            """{"type": "error", "error": {"message": "Your credentials lack one or more required privilege scopes."}}""", 403));

        Assert.Equal(
            HostingError.Forbidden("Your credentials lack one or more required privilege scopes."),
            await Assert.ThrowsAsync<HostingError>(() => Client(stub).CurrentUserAsync(Ct)));
    }

    // Merge

    /// <summary>A Bitbucket whose pull request #5 has source <paramref name="hash"/> and whose merge answers
    /// <paramref name="merge"/>, and whose task status answers <paramref name="tasks"/> in turn (the last one
    /// repeats).</summary>
    private static StubHandler MergeServer(
        string hash = "abc123def456", StubReply? merge = null, IReadOnlyList<StubReply>? tasks = null)
    {
        var polls = 0;
        return new StubHandler(request =>
        {
            if (request.Path == PrPath)
                return StubReply.Json(PullRequest(hash: hash));
            if (request.Path == PrPath + "/merge")
                return merge ?? StubReply.Json("{}");
            if (request.Path.StartsWith(PrPath + "/merge/task-status/", StringComparison.Ordinal))
            {
                var index = Interlocked.Increment(ref polls) - 1;
                return tasks![Math.Min(index, tasks.Count - 1)];
            }

            return NotFound();
        });
    }

    // A merge with the head's sha (the PR's abbreviated hash a prefix of it) POSTs the mapped strategy only.
    [Fact]
    public async Task MergeSendsStrategy()
    {
        using var stub = MergeServer();
        await Client(stub).MergeAsync(5, Repo, HostedMergeMethod.Squash, "abc123def4567890abc123def4567890abc12345", Ct);

        var requests = stub.Requests;
        Assert.Equal(["GET", "POST"], requests.Select(request => request.Method));
        Assert.Equal([PrPath, PrPath + "/merge"], requests.Select(request => request.Path));
        var body = Json(requests[1]);
        Assert.Equal(["merge_strategy"], GitLabClientTests.Keys(body));
        Assert.Equal("squash", (string?)body["merge_strategy"]);
    }

    // Write or admin permission on the repository lets the viewer edit an open pull request's description.
    [Fact]
    public async Task DescriptionRightsFromPermission()
    {
        foreach (var (permission, expected) in new (string?, bool?)[] { ("write", true), ("admin", true), ("read", null), (null, null) })
        {
            var page = permission is null
                ? """{"values": []}"""
                : $$$"""{"values": [{"type": "repository_permission", "permission": "{{{permission}}}"}]}""";
            using var stub = new StubHandler(request => request.Path.EndsWith("/permissions/repositories", StringComparison.Ordinal)
                ? StubReply.Json(page)
                : StubReply.Json(PullRequest()));
            var client = Client(stub);
            var pull = await client.PullRequestAsync(5, Repo, Ct);
            Assert.True(pull.ViewerCanEditDescription == expected, permission ?? "none");
            var asked = stub.Requests[^1];
            Assert.Equal("/2.0/user/workspaces/ws/permissions/repositories", asked.Path);
            Assert.Equal(["repository.full_name=\"ws/repo\""], Query(asked, "q"));
            // Asked once per repository.
            _ = await client.PullRequestAsync(5, Repo, Ct);
            var permissionReads = stub.Requests.Count(request => request.Path.EndsWith("/permissions/repositories", StringComparison.Ordinal));
            Assert.True(permissionReads == (permission is null ? 2 : 1), permission ?? "none");
        }

        // A merged pull request: no permission read, and no Edit.
        using var merged = new StubHandler(_ => StubReply.Json(PullRequest().Replace("\"state\": \"OPEN\"", "\"state\": \"MERGED\"", StringComparison.Ordinal)));
        var mergedPull = await Client(merged).PullRequestAsync(5, Repo, Ct);
        Assert.False(mergedPull.ViewerCanEditDescription);
        Assert.Single(merged.Requests);
    }

    public static TheoryData<string[], string, HostedMergeMethod[]?, HostedMergeMethod?> Strategies => new()
    {
        {
            ["merge_commit", "squash", "fast_forward", "squash_fast_forward", "rebase_fast_forward", "rebase_merge"],
            "squash",
            [
                HostedMergeMethod.Merge, HostedMergeMethod.Squash, HostedMergeMethod.FastForward,
                HostedMergeMethod.SquashFastForward, HostedMergeMethod.RebaseFastForward, HostedMergeMethod.Rebase,
            ],
            HostedMergeMethod.Squash
        },
        { ["rebase_merge", "fast_forward"], "merge_commit", [HostedMergeMethod.FastForward, HostedMergeMethod.Rebase], null },
        { ["octopus"], "octopus", null, null },
    };

    // Strategies: the destination branch's ids map to methods in the dialog's order (unknown ids left out, none left is
    // null), the default only when allowed; a merge sends close_source_branch only when set, and a Data Center method
    // is refused unsent.
    [Theory]
    [MemberData(nameof(Strategies))]
    public async Task MergeStrategies(string[] ids, string preferred, HostedMergeMethod[]? allowed, HostedMergeMethod? chosen)
    {
        var quoted = string.Join(", ", ids.Select(id => $"\"{id}\""));
        var json = PullRequest().Replace(
            "\"merge_strategies\": [\"merge_commit\", \"squash\"]",
            $"\"merge_strategies\": [{quoted}], \"default_merge_strategy\": \"{preferred}\"", StringComparison.Ordinal);
        using var read = new StubHandler(_ => StubReply.Json(json));
        var pull = await Client(read).PullRequestAsync(5, Repo, Ct);
        Assert.Equal(allowed, pull.AllowedMergeMethods?.ToArray());
        Assert.Equal(chosen, pull.DefaultMergeMethod);
        string[] fields = ["+destination.branch.merge_strategies,+destination.branch.default_merge_strategy"];
        // The strategies are left out unless asked for.
        Assert.Equal(fields, Query(read.Requests[0], "fields"));

        using var stub = MergeServer();
        await Client(stub).MergeAsync(
            5, Repo, HostedMergeMethod.Merge, "abc123def456", new HostedMergeOptions(DeleteSourceBranch: true), Ct);
        Assert.Equal(fields, Query(stub.Requests[0], "fields"));
        var body = Json(stub.Requests[1]);
        Assert.Equal("merge_commit", (string?)body["merge_strategy"]);
        Assert.True((bool?)body["close_source_branch"]);
        var sent = stub.Requests.Count;
        await Assert.ThrowsAsync<HostingError>(
            () => Client(stub).MergeAsync(5, Repo, HostedMergeMethod.FastForwardIfPossible, "abc123def456", Ct));
        // Only the head check: nothing merged.
        Assert.Equal(sent + 1, stub.Requests.Count);
    }

    // Activity: update snapshots in date order become Opened, Updated with the commits between (linked), Merged, edited
    // the title and description, added and removed reviewers (named, from the changes when given); approvals and change
    // requests kept; tasks created and resolved; comments left out.
    [Fact]
    public async Task ActivityEvents()
    {
        string a = new('a', 40), b = new('b', 40), c = new('c', 40);
        static string Update(
            string date, string hash, string state = "OPEN", string title = "T", string description = "D",
            string[]? reviewers = null, string? changes = null)
        {
            var list = string.Join(", ", (reviewers ?? ["r1"]).Select(reviewer => Account(reviewer, reviewer)));
            var more = changes is null ? "" : $", \"changes\": {changes}";
            return $$$"""
                {"update": {"date": "{{{date}}}", "state": "{{{state}}}", "title": "{{{title}}}",
                 "description": "{{{description}}}", "author": {{{Account("u1", "me")}}},
                 "source": {"commit": {"hash": "{{{hash[..12]}}}"} }, "reviewers": [{{{list}}}]{{{more}}} } }
                """;
        }

        var activity = "{\"values\": [" + string.Join(", ",
        [
            // An odd `changes` shape is read as none; one that names the added reviewer wins over the snapshots.
            Update("2026-11-05T10:00:00+00:00", c, state: "MERGED", title: "T2", description: "D2", reviewers: ["r2"], changes: "[]"),
            Update("2026-11-04T10:00:00+00:00", c, state: "MERGED", title: "T2", description: "D2", reviewers: ["r2"],
                changes: $$$"""{"reviewers": {"added": [{{{Account("r3", "<ann>")}}}]}}"""),
            Update("2026-11-03T10:00:00+00:00", c, state: "MERGED", title: "T2", description: "D2", reviewers: ["r2"]),
            """{"comment": {"id": 9, "content": {"raw": "hi"}}}""",
            $$$"""{"approval": {"date": "2026-11-02T12:00:00+00:00", "user": {{{Account("u2", "rev")}}}}}""",
            $$$"""{"changes_requested": {"date": "2026-11-02T11:00:00+00:00", "user": {{{Account("u3", "other")}}}}}""",
            Update("2026-11-02T10:00:00+00:00", c, title: "T2", description: "D2"),
            Update("2026-11-01T10:00:00+00:00", a),
        ]) + "]}";
        string[] hashes = [c, b, a];
        var commits = "{\"values\": [" + string.Join(", ", hashes.Select((hash, index) =>
        {
            var parent = index < 2 ? $$$"""{"hash": "{{{hashes[index + 1]}}}"}""" : "";
            return $$$"""{"hash": "{{{hash}}}", "message": "m", "date": "2026-11-01T10:00:00+00:00", "parents": [{{{parent}}}]}""";
        })) + "]}";
        var tasks = $$$"""
            {"values": [{"id": 7, "content": {"raw": "Do <it>"}, "state": "RESOLVED",
             "creator": {{{Account("u2", "rev")}}}, "created_on": "2026-11-02T13:00:00+00:00",
             "resolved_on": "2026-11-02T14:00:00+00:00", "resolved_by": {{{Account("u1", "me")}}} },
             {"id": 8, "content": {"raw": "Open one"}, "state": "UNRESOLVED",
             "creator": {{{Account("u1", "me")}}}, "created_on": "2026-11-02T15:00:00+00:00"}]}
            """;
        using var stub = new StubHandler(request => StubReply.Json(
            request.Path.EndsWith("/activity", StringComparison.Ordinal) ? activity
            : request.Path.EndsWith("/tasks", StringComparison.Ordinal) ? tasks
            : commits));
        var events = await Client(stub).TimelineEventsAsync(new HostedItem.PullRequest(5), Repo, Ct);

        Assert.Equal(
            [
                "Opened the pull request", "Updated the pull request with 2 commits", "edited the title",
                "edited the description", "Merged the pull request", "added 1 reviewer", "removed 1 reviewer",
                "added 1 reviewer", "Approved the pull request", "Requested changes", "created a task", "resolved a task",
                "created a task",
            ],
            events.Select(entry => entry.Text));
        Assert.Equal(
            [
                "opened", "commit", "title", "description", "merged", "reviewer", "reviewer", "reviewer", "approved",
                "changes_requested", "task", "task", "task",
            ],
            events.Select(entry => entry.Action));
        Assert.Equal("<p>+ <b>User r2</b></p>", events[5].DetailHTML);
        Assert.Equal("<p>− <b>User r1</b></p>", events[6].DetailHTML);
        // Named from the update's changes, escaped.
        Assert.Equal("<p>+ <b>User &lt;ann&gt;</b></p>", events[7].DetailHTML);
        Assert.Equal("<p class=\"task\">☐ Do &lt;it&gt;</p>", events[10].DetailHTML);
        Assert.Equal("rev", events[10].Actor?.Login);
        Assert.Equal("<p class=\"task done\">☑ Do &lt;it&gt;</p>", events[11].DetailHTML);
        Assert.Equal("me", events[11].Actor?.Login);
        Assert.Equal(Date("2026-11-02T14:00:00Z"), events[11].CreatedAt);
        var html = events[1].TextHTML;
        Assert.NotNull(html);
        // Both commits after the first.
        Assert.Contains(">bbbbbbb</a>, <a ", html, StringComparison.Ordinal);
        Assert.Contains(">ccccccc</a>", html, StringComparison.Ordinal);
        Assert.Equal("me", events[0].Actor?.Login);
        Assert.Equal("rev", events[8].Actor?.Login);
        await Assert.ThrowsAsync<HostingError>(() => Client(stub).TimelineEventsAsync(new HostedItem.Issue(5), Repo, Ct));
    }

    // Tasks: listed with state, creator and comment; create POSTs the raw text, resolve and reopen PUT the state, delete
    // DELETEs; merge checks named by Bitbucket or by type; reports of a commit with https pages only.
    [Theory]
    [InlineData("create", "POST", "/tasks", """{"content":{"raw":"Do it"}}""")]
    [InlineData("resolve", "PUT", "/tasks/7", """{"state":"RESOLVED"}""")]
    [InlineData("reopen", "PUT", "/tasks/7", """{"state":"UNRESOLVED"}""")]
    [InlineData("delete", "DELETE", "/tasks/7", "")]
    public async Task TasksAndChecks(string write, string method, string path, string body)
    {
        var task = $$$"""
            {"id": 7, "content": {"raw": "Do it"}, "state": "UNRESOLVED", "creator": {{{Account("u1", "me")}}},
             "created_on": "2026-11-01T10:00:00+00:00", "comment": {"id": 9}}
            """;
        const string reports = """
            {"values": [{"uuid": "{a}", "title": "Scan", "result": "PASSED", "report_type": "SECURITY",
             "reporter": "S", "link": "https://scan.example/1"}, {"external_id": "cov", "reporter": "Cov",
             "result": "FAILED", "link": "http://insecure.example/2"}]}
            """;
        using var stub = new StubHandler(request =>
        {
            if (request.Path.EndsWith("/reports", StringComparison.Ordinal))
                return StubReply.Json(reports);
            if (request.Path.EndsWith("/checks", StringComparison.Ordinal))
            {
                return StubReply.Json("""{"values": [{"type": "git_mergeability_check", "status": "PASSED", "required": true}, """
                    + """{"type": "custom_pre_merge_check", "name": "Jira key", "status": "FAILED", "blocking": true}]}""");
            }

            if (request.Method == "GET")
                return StubReply.Json($"{{\"values\": [{task}]}}");
            return StubReply.Json(request.Method == "DELETE" ? "" : task);
        });
        var client = Client(stub);
        var tasks = await client.TasksAsync(5, Repo, Ct);
        Assert.Equal([new HostedTask(7, "Do it", false, tasks[0].Creator, Date("2026-11-01T10:00:00Z"), CommentID: 9)], tasks);
        Assert.Equal("me", tasks[0].Creator?.Login);
        var checks = await client.MergeChecksAsync(5, Repo, Ct);
        Assert.Equal(
            [new HostedMergeCheck("No conflicts", "PASSED", Required: true), new HostedMergeCheck("Jira key", "FAILED", Blocking: true)],
            checks);
        var read = await client.ReportsAsync("abc123def456", Repo, Ct);
        Assert.Equal(RepoPath + "/commit/abc123def456/reports", stub.Requests[^1].Path);
        // Named by the reporter without a title; an http page left out.
        Assert.Equal(
            [
                new HostedReport("{a}", "Scan", "PASSED", "SECURITY", "S", new Uri("https://scan.example/1")),
                new HostedReport("cov", "Cov", "FAILED", Reporter: "Cov"),
            ],
            read);
        var sentBefore = stub.Requests.Count;
        Assert.Empty(await client.ReportsAsync("../../user", Repo, Ct));
        // A sha that is not hex is never sent.
        Assert.Equal(sentBefore, stub.Requests.Count);

        switch (write)
        {
            case "create":
                _ = await client.CreateTaskAsync(5, Repo, "Do it", Ct);
                break;
            case "resolve":
                await client.SetTaskAsync(7, true, 5, Repo, Ct);
                break;
            case "reopen":
                await client.SetTaskAsync(7, false, 5, Repo, Ct);
                break;
            default:
                await client.DeleteTaskAsync(7, 5, Repo, Ct);
                break;
        }

        var sent = stub.Requests[^1];
        Assert.Equal(method, sent.Method);
        Assert.Equal(PrPath + path, sent.Path);
        Assert.Equal(body, sent.BodyText ?? "");
    }

    // A merge is refused as headChanged when the source moved, before Bitbucket is asked to merge.
    [Fact]
    public async Task MergeRefusedWhenHeadMoved()
    {
        using var stub = MergeServer(hash: "fff000fff000");
        Assert.Equal(
            HostingError.HeadChanged(),
            await Assert.ThrowsAsync<HostingError>(() => Client(stub).MergeAsync(5, Repo, HostedMergeMethod.Merge, "abc123def456", Ct)));
        Assert.Equal([PrPath], stub.Requests.Select(request => request.Path));
    }

    // A merge with an empty, too short or non-hex sha is refused as headChanged unsent.
    [Theory]
    [InlineData("")]
    [InlineData("abc12")]
    [InlineData("abc123")]
    [InlineData("zzzzzzzz")]
    [InlineData("abc123de f")]
    public async Task MergeRefusedForBadSHA(string sha)
    {
        using var stub = MergeServer();
        Assert.Equal(
            HostingError.HeadChanged(),
            await Assert.ThrowsAsync<HostingError>(() => Client(stub).MergeAsync(5, Repo, HostedMergeMethod.Merge, sha, Ct)));
        Assert.Empty(stub.Requests);
    }

    // A 409 from the merge is headChanged, a 400 is validationFailed with Bitbucket's message, a strategy the branch
    // does not allow is refused unsent.
    [Fact]
    public async Task MergeErrors()
    {
        using var conflict = MergeServer(merge: StubReply.Json("", 409));
        Assert.Equal(
            HostingError.HeadChanged(),
            await Assert.ThrowsAsync<HostingError>(() => Client(conflict).MergeAsync(5, Repo, HostedMergeMethod.Merge, "abc123def456", Ct)));
        Assert.Equal("merge_commit", (string?)Json(conflict.Requests[1])["merge_strategy"]);

        using var refused = MergeServer(
            merge: StubReply.Json("""{"type": "error", "error": {"message": "You can't merge until..."}}""", 400));
        Assert.Equal(
            HostingError.ValidationFailed("You can't merge until..."),
            await Assert.ThrowsAsync<HostingError>(() => Client(refused).MergeAsync(5, Repo, HostedMergeMethod.Merge, "abc123def456", Ct)));

        using var notOffered = MergeServer();
        await Assert.ThrowsAsync<HostingError>(
            () => Client(notOffered).MergeAsync(5, Repo, HostedMergeMethod.Rebase, "abc123def456", Ct));
        // rebase_merge is not in the branch's strategies.
        Assert.Equal(["GET"], notOffered.Requests.Select(request => request.Method));
    }

    // A 202 is polled through the task status built from its Location's task id until SUCCESS.
    [Fact]
    public async Task MergeQueuedIsPolled()
    {
        const string location = "https://api.bitbucket.org/2.0/repositories/ws/repo/pullrequests/5/merge/task-status/task-1";
        var queued = new StubReply { Status = 202, Headers = new Dictionary<string, string> { ["Location"] = location } };
        var pending = StubReply.Json("""{"task_status": "PENDING"}""");
        using var stub = MergeServer(
            merge: queued, tasks: [pending, pending, StubReply.Json("""{"task_status": "SUCCESS", "merge_result": {}}""")]);

        await Client(stub).MergeAsync(5, Repo, HostedMergeMethod.Merge, "abc123def456", Ct);

        var polls = stub.Requests.Where(request => request.Path.Contains("/task-status/", StringComparison.Ordinal)).ToList();
        Assert.Equal(Enumerable.Repeat(location, 3), polls.Select(request => request.Url.AbsoluteUri));
        Assert.All(polls, request => Assert.Equal("GET", request.Method));

        using var failed = MergeServer(
            merge: queued,
            tasks: [pending, StubReply.Json("""{"type": "error", "error": {"message": "Left the merge queue"}}""", 400)]);
        Assert.Equal(
            HostingError.ValidationFailed("Left the merge queue"),
            await Assert.ThrowsAsync<HostingError>(() => Client(failed).MergeAsync(5, Repo, HostedMergeMethod.Merge, "abc123def456", Ct)));

        using var endless = MergeServer(merge: queued, tasks: [pending]);
        var bounded = Client(endless, mergePolls: 4);
        await Assert.ThrowsAsync<HostingError>(() => bounded.MergeAsync(5, Repo, HostedMergeMethod.Merge, "abc123def456", Ct));
        // Bounded.
        Assert.Equal(4, endless.Requests.Count(request => request.Path.Contains("/task-status/", StringComparison.Ordinal)));
    }

    // A 202 whose Location is not this pull request's task status is never requested.
    [Theory]
    [InlineData("https://evil.example/2.0/repositories/ws/repo/pullrequests/5/merge/task-status/task-1")]
    [InlineData("//evil.example/2.0/repositories/ws/repo/pullrequests/5/merge/task-status/task-1")]
    [InlineData("http://api.bitbucket.org/2.0/repositories/ws/repo/pullrequests/5/merge/task-status/task-1")]
    [InlineData("https://api.bitbucket.org/2.0/user")]
    [InlineData("https://api.bitbucket.org/2.0/repositories/ws/repo/pullrequests/6/merge/task-status/task-1")]
    [InlineData("https://api.bitbucket.org/2.0/repositories/ws/repo/pullrequests/5/merge/task-status/a/../../../../../user")]
    [InlineData("https://api.bitbucket.org/2.0/repositories/ws/repo/pullrequests/5/merge/task-status/%2E%2E")]
    [InlineData("https://api.bitbucket.org/2.0/repositories/ws/repo/pullrequests/5/merge/task-status/")]
    public async Task HostileLocationIsNotRequested(string location)
    {
        using var stub = MergeServer(
            merge: new StubReply { Status = 202, Headers = new Dictionary<string, string> { ["Location"] = location } },
            tasks: [StubReply.Json("""{"task_status": "SUCCESS"}""")]);

        Assert.Equal(
            HostingError.ValidationFailed("Bitbucket queued the merge: reload to see when it is done"),
            await Assert.ThrowsAsync<HostingError>(() => Client(stub).MergeAsync(5, Repo, HostedMergeMethod.Merge, "abc123def456", Ct)));
        Assert.Equal([PrPath, PrPath + "/merge"], stub.Requests.Select(request => request.Path));
        Assert.All(stub.Requests, request => Assert.Equal("api.bitbucket.org", request.Url.Host));
    }

    // Mapping

    // A pull request list and detail map with draft, rendered HTML, reviews and labels; inline comments become threads
    // with old and new side lines, hunks and resolved states.
    [Fact]
    public async Task PullRequestsAndThreads()
    {
        static string Comment(
            int id, string? inline = null, int? parent = null, bool resolved = false, bool deleted = false, bool pending = false) => $$$"""
            {"id": {{{id}}}, "content": {"raw": "note **{{{id}}}**", "markup": "markdown", "html": "<p>note <strong>{{{id}}}</strong></p>"},
             "user": {{{Account($"c{id}", $"u{id}")}}}, "deleted": {{{(deleted ? "true" : "false")}}}, "pending": {{{(pending ? "true" : "false")}}},
             "created_on": "2026-11-02T10:{{{id}}}:00.000000+00:00",
             "links": {"html": {"href": "https://bitbucket.org/ws/repo/pull-requests/5/_/diff#comment-{{{id}}}"}}
             {{{(inline is null ? "" : $", \"inline\": {inline}")}}}{{{(parent is { } up ? $", \"parent\": {{\"id\": {up}}}" : "")}}}
             {{{(resolved ? """, "resolution": {"type": "comment_resolution", "created_on": "2026-11-03T10:00:00+00:00"}""" : "")}}}}
            """;
        const string newLine = """{"path": "src/app.swift", "from": null, "to": 2}""";
        const string oldLine = """{"path": "src/app.swift", "from": 2, "to": null}""";
        const string range = """{"path": "src/app.swift", "from": null, "to": 3, "start_from": null, "start_to": 1}""";
        var comments = $$$"""
            {"values": [{{{Comment(10, inline: newLine, resolved: true)}}}, {{{Comment(11, inline: newLine, parent: 10)}}},
                        {{{Comment(12, parent: 11)}}}, {{{Comment(20, inline: oldLine)}}}, {{{Comment(25, inline: range)}}},
                        {{{Comment(30)}}}, {{{Comment(31, deleted: true)}}}, {{{Comment(32, inline: newLine, pending: true)}}},
                        {{{Comment(33, parent: 30)}}}]}
            """;
        const string diff = """
            diff --git a/src/app.swift b/src/app.swift
            --- a/src/app.swift
            +++ b/src/app.swift
            @@ -1,3 +1,3 @@
             line one
            -old two
            +new two
             line three

            """;
        using var stub = new StubHandler(request =>
        {
            var body = request.Path switch
            {
                RepoPath + "/pullrequests" => $"{{\"values\": [{PullRequest(id: 5)}, {PullRequest(id: 6, fork: true)}]}}",
                PrPath => PullRequest(),
                PrPath + "/comments" => comments,
                PrPath + "/diff" => diff,
                _ => "",
            };
            return body.Length == 0 ? NotFound() : StubReply.Json(body);
        });
        var client = Client(stub);
        var repo = BitbucketCloudClient.RepositoryFromRemoteUrl("git@bitbucket.org:ws/repo.git");
        Assert.NotNull(repo);
        Assert.Equal(Repo, repo);

        var listed = await client.PullRequestsAsync(repo, HostedListState.Open, Ct);
        Assert.Equal(["OPEN"], Query(stub.Requests[0], "state"));
        Assert.Equal([5, 6], listed.Select(pull => pull.Number));
        Assert.All(listed, pull => Assert.True(pull is { State: "open", Draft: true }));
        // A fork's head has no label.
        Assert.Equal(["ws:feature", null], listed.Select(pull => pull.Head.Label));
        Assert.Equal(
            [new HostedCheckout.Ref("heads/feature"), new HostedCheckout.Unavailable("Pull requests from forks can't be checked out here")],
            listed.Select(client.Checkout));
        _ = await client.PullRequestsAsync(repo, HostedListState.Closed, Ct);
        Assert.Equal(["MERGED", "DECLINED", "SUPERSEDED"], Query(stub.Requests[1], "state"));

        var pull = await client.PullRequestAsync(5, repo, Ct);
        Assert.True(pull is { Title: "Add feature", Body: "Body", BodyHTML: "<p>Rendered</p>" }, $"{pull}");
        Assert.True(pull.Head is { Ref: "feature", Sha: "abc123def456" } && pull.Base.Ref == "main", $"{pull}");
        Assert.Equal("ws:main", pull.Base.Label);
        Assert.Equal("me", pull.User?.Login);
        Assert.Equal("{u1}", pull.User?.ReviewerID);
        Assert.Equal(["rev"], pull.RequestedReviewers?.Select(user => user.Login));
        Assert.False(pull.Merged);
        Assert.Null(pull.MergedAt);
        Assert.Equal("https://bitbucket.org/ws/repo/pull-requests/5", pull.HtmlURL);
        // Microseconds.
        Assert.True(
            Math.Abs((pull.CreatedAt!.Value - DateTimeOffset.FromUnixTimeSeconds(1_793_527_200)).TotalSeconds - 0.123) < 0.001,
            $"{pull.CreatedAt:O}");

        var reviews = await client.ReviewsAsync(5, repo, Ct);
        Assert.Equal(["rev", "other"], reviews.Select(review => review.User?.Login));
        Assert.Equal(["APPROVED", "CHANGES_REQUESTED"], reviews.Select(review => review.State));
        Assert.Equal(["{u2}", "{u3}"], reviews.Select(review => review.User?.ReviewerID));

        var conversation = await client.CommentsAsync(new HostedItem.PullRequest(5), repo, Ct);
        // No inline thread, deleted or pending comment.
        Assert.Equal([30, 33], conversation.Select(comment => comment.Id));
        Assert.Equal("<p>note <strong>30</strong></p>", conversation[0].BodyHTML);

        var reviewComments = await client.ReviewCommentsAsync(5, repo, Ct);
        var byID = reviewComments.ToDictionary(comment => comment.Id);
        Assert.Equal([10, 11, 12, 20, 25], byID.Keys.Order());
        Assert.True(byID[10] is { Side: "RIGHT", Line: 2, InReplyToID: null }, $"{byID[10]}");
        // A reply's reply joins the root.
        Assert.True(byID[11].InReplyToID == 10 && byID[12].InReplyToID == 10);
        Assert.True(byID[12] is { Path: "src/app.swift", Line: 2 }, $"{byID[12]}");
        Assert.True(byID[20] is { Side: "LEFT", Line: 2 }, $"{byID[20]}");
        Assert.True(byID[25] is { Side: "RIGHT", Line: 3, StartLine: 1 }, $"{byID[25]}");
        // No diff is read: the page cuts the hunks.
        Assert.All(reviewComments, comment => Assert.Null(comment.DiffHunk));
        Assert.DoesNotContain(stub.Requests, request => request.Path == PrPath + "/diff");
        // The page's cut, from the Files part's patch: each thread's hunk up to its line.
        var patch = (await client.PullRequestFilesAsync(5, repo, Ct))[0].Patch;
        Assert.NotNull(patch);
        Assert.Equal("@@ -1,3 +1,3 @@\n line one\n-old two\n+new two", PrThreads.Hunk(patch, "RIGHT", 2));
        Assert.Equal("@@ -1,3 +1,3 @@\n line one\n-old two", PrThreads.Hunk(patch, "LEFT", 2));

        var states = await client.ReviewThreadStatesAsync(5, repo, Ct);
        Assert.Equal([10, 20, 25], states.Select(state => state.RootCommentID));
        Assert.Equal([true, false, false], states.Select(state => state.IsResolved));
        var grouped = HostedReviewThread.Group(reviewComments, states);
        Assert.Equal([10, 20, 25], grouped.Unattached.Select(thread => thread.Id));
        Assert.Equal([3, 1, 1], grouped.Unattached.Select(thread => thread.Comments.Count));
        Assert.Equal([true, false, false], grouped.Unattached.Select(thread => thread.State?.IsResolved));

        long[] ids = [.. reviews.Select(review => review.Id), .. conversation.Select(comment => comment.Id), .. reviewComments.Select(comment => comment.Id)];
        Assert.Equal(ids.Length, ids.Distinct().Count());
        // Besides the pull request's own URLs: who the token's user is, and their permission on the repository.
        string[] others = ["/2.0/user", "/2.0/user/workspaces/ws/permissions/repositories"];
        Assert.All(
            stub.Requests.Where(request => !others.Contains(request.Path)),
            request => Assert.StartsWith(RepoPath + "/pullrequests", request.Path, StringComparison.Ordinal));
    }

    /// <summary>A general or inline comment <paramref name="id"/> by account <paramref name="uuid"/> (<c>me</c> is
    /// <c>u1</c>, the token's user), as <c>/comments</c> lists it.</summary>
    private static string Listed(
        int id, string uuid, int? parent = null, bool inline = false, bool deleted = false, bool resolved = false)
    {
        var extra = (parent is { } up ? $", \"parent\": {{\"id\": {up}}}" : "")
            + (inline ? """, "inline": {"path": "a.swift", "from": null, "to": 3}""" : "")
            + (resolved ? """, "resolution": {"type": "comment_resolution"}""" : "");
        var raw = deleted ? "\"\"" : $"\"text {id}\"";
        return $$$"""
            {"id": {{{id}}}, "content": {"raw": {{{raw}}}, "html": "<p>text {{{id}}}</p>"},
             "user": {{{Account(uuid, uuid == "u1" ? "me" : "other")}}}, "deleted": {{{(deleted ? "true" : "false")}}}, "pending": false,
             "created_on": "2026-11-02T10:{{{id}}}:00.000000+00:00"{{{extra}}}}
            """;
    }

    // General comments keep their direct parent at any depth, a deleted one stays as a placeholder only above a live
    // reply, a top-level one is resolvable, and only the token's user's own comments are editable.
    [Fact]
    public async Task CommentNestingAndRights()
    {
        // 40 (mine, resolved) <- 41 (other) <- 42 (mine); 50 (deleted) <- 51 (mine) <- 52 (deleted leaf);
        // 60 (deleted) <- 61 (deleted) <- 62 (other); 70 (deleted leaf); 80 (inline, mine) <- 81 (other).
        string[] comments =
        [
            Listed(40, "u1", resolved: true), Listed(41, "u2", parent: 40),
            Listed(42, "u1", parent: 41), Listed(50, "u1", deleted: true),
            Listed(51, "u1", parent: 50), Listed(52, "u1", parent: 51, deleted: true),
            Listed(60, "u2", deleted: true), Listed(61, "u2", parent: 60, deleted: true),
            Listed(62, "u2", parent: 61), Listed(70, "u1", deleted: true),
            Listed(80, "u1", inline: true), Listed(81, "u2", parent: 80),
        ];
        StubHandler Server(StubReply user) => new(request => request.Path switch
        {
            "/2.0/user" => user,
            PrPath + "/comments" => StubReply.Json($"{{\"values\": [{string.Join(", ", comments)}]}}"),
            _ => NotFound(),
        });
        using var stub = Server(StubReply.Json(Account("u1", "me")));
        var client = Client(stub);

        var general = await client.CommentsAsync(new HostedItem.PullRequest(5), Repo, Ct);
        // Deleted leaves 52 and 70 are dropped.
        Assert.Equal([40, 41, 42, 50, 51, 60, 61, 62], general.Select(comment => comment.Id));
        Assert.Equal([null, 40, 41, null, 50, null, 60, 61], general.Select(comment => comment.ParentID));
        Assert.Equal([true, null, null, false, null, false, null, null], general.Select(comment => comment.Resolvable));
        Assert.Equal([true, null, null, false, null, false, null, null], general.Select(comment => comment.Resolved));
        Assert.Equal([true, false, true, false, true, false, false, false], general.Select(comment => comment.ViewerCanEdit));
        Assert.Equal(general.Select(comment => comment.ViewerCanEdit), general.Select(comment => comment.ViewerCanDelete));
        var placeholders = general.Where(comment => comment.Id is 50 or 60 or 61).ToList();
        Assert.All(placeholders, comment => Assert.Equal("This comment was deleted", comment.Body));
        Assert.All(placeholders, comment => Assert.Contains("This comment was deleted", comment.BodyHTML ?? "", StringComparison.Ordinal));
        Assert.True(general[0] is { Body: "text 40", BodyHTML: "<p>text 40</p>" }, $"{general[0]}");
        Assert.All(general, comment => Assert.True(comment.Reactions.Count == 0 && comment.HostKey is null));

        var inline = await client.ReviewCommentsAsync(5, Repo, Ct);
        Assert.Equal([80, 81], inline.Select(comment => comment.Id));
        Assert.Equal([null, 80], inline.Select(comment => comment.InReplyToID));
        Assert.Equal([true, false], inline.Select(comment => comment.ViewerCanEdit));
        Assert.Equal([true, false], inline.Select(comment => comment.ViewerCanDelete));
        // The uuid is asked once.
        Assert.Equal(1, stub.Requests.Count(request => request.Path == "/2.0/user"));

        using var noUser = Server(StubReply.Json("{}", 500));
        var fallback = await Client(noUser).CommentsAsync(new HostedItem.PullRequest(5), Repo, Ct);
        // The comments load without the user.
        Assert.Equal(general.Select(comment => comment.Id), fallback.Select(comment => comment.Id));
        Assert.All(fallback, comment => Assert.True(!comment.ViewerCanEdit && !comment.ViewerCanDelete));
    }

    // Comment writes send the documented method, path and body; an issue, a review ref on a general write, and a line
    // missing on its side are refused unsent.
    [Fact]
    public async Task CommentWrites()
    {
        using var stub = new StubHandler(request =>
        {
            var path = request.Path;
            switch (request.Method)
            {
                case "DELETE":
                    return StubReply.Json("", 204);
                case "POST" when path.EndsWith("/42/resolve", StringComparison.Ordinal):
                    return StubReply.Json("{}", 409);
                case "POST" when path.EndsWith("/resolve", StringComparison.Ordinal):
                    return StubReply.Json("""{"type": "comment_resolution"}""");
                case "GET" or "PUT" when path == PrPath:
                    return StubReply.Json(PullRequest());
                case "PUT":
                    return StubReply.Json(Listed(40, "u1"));
                case "POST":
                {
                    var body = Json(request);
                    var parent = (long?)body["parent"]?["id"];
                    var inline = body["inline"]?.ToJsonString();
                    var extra = (parent is { } up ? $", \"parent\": {{\"id\": {up}}}" : "")
                        + (inline is null ? "" : $", \"inline\": {inline}");
                    return StubReply.Json(
                        $$$"""{"id": 90, "content": {"raw": "hi"}, "user": {{{Account("u1", "me")}}}{{{extra}}}}""", 201);
                }

                default:
                    return NotFound();
            }
        });
        var client = Client(stub);
        IHostingProvider provider = client;
        var pr = new HostedItem.PullRequest(5);
        var root = new HostedCommentRef(HostedCommentKind.General, 40);
        var inlineRef = new HostedCommentRef(HostedCommentKind.Review, 80);
        const string comments = PrPath + "/comments";
        async Task<HostedReviewComment> Inline(HostedInlinePosition position)
        {
            var created = await client.CreateInlineCommentAsync(position, 5, Repo, "hi", Ct);
            Assert.True(created is { Id: 90, Path: "a.swift", ViewerCanEdit: true, ViewerCanDelete: true }, $"{created}");
            return created;
        }

        (string Method, string Path, string? Body, Func<Task> Run)[] rows =
        [
            ("POST", comments, """{"content": {"raw": "hi"}, "parent": {"id": 40}}""", async () =>
            {
                var reply = await client.ReplyAsync(root, pr, Repo, "hi", Ct);
                Assert.True(reply is { Id: 90, ParentID: 40, ViewerCanEdit: true, ViewerCanDelete: true }, $"{reply}");
            }),
            ("POST", comments + "/40/resolve", null, async () =>
                Assert.True(await client.SetGeneralThreadAsync(root, pr, Repo, true, Ct))),
            ("POST", comments + "/42/resolve", null, async () =>
            {
                var already = new HostedCommentRef(HostedCommentKind.General, 42);
                // A 409 says it already is.
                Assert.True(await client.SetGeneralThreadAsync(already, pr, Repo, true, Ct));
            }),
            ("DELETE", comments + "/40/resolve", null, async () =>
                Assert.False(await client.SetGeneralThreadAsync(root, pr, Repo, false, Ct))),
            ("PUT", comments + "/40", """{"content": {"raw": "new"}}""", () => client.EditCommentAsync(root, pr, Repo, "new", Ct)),
            ("PUT", comments + "/80", """{"content": {"raw": "new"}}""", () => client.EditCommentAsync(inlineRef, pr, Repo, "new", Ct)),
            ("DELETE", comments + "/40", null, () => client.DeleteCommentAsync(root, pr, Repo, Ct)),
            ("DELETE", comments + "/80", null, () => client.DeleteCommentAsync(inlineRef, pr, Repo, Ct)),
            ("POST", comments, """{"content": {"raw": "hi"}, "inline": {"path": "a.swift", "to": 12}}""", async () =>
            {
                var created = await Inline(new("a.swift", null, 12, HostedLineKind.Added, "abc1"));
                Assert.True(created is { Side: "RIGHT", Line: 12, InReplyToID: null }, $"{created}");
            }),
            ("POST", comments, """{"content": {"raw": "hi"}, "inline": {"path": "a.swift", "to": 14}}""", async () =>
                _ = await Inline(new("a.swift", 10, 14, HostedLineKind.Context, "abc1", OldPath: "old.swift"))),
            ("POST", comments, """{"content": {"raw": "hi"}, "inline": {"path": "a.swift", "from": 8}}""", async () =>
            {
                var created = await Inline(new("a.swift", 8, null, HostedLineKind.Removed, "abc1"));
                Assert.True(created is { Side: "LEFT", Line: 8 }, $"{created}");
            }),
            ("POST", comments, """{"content": {"raw": "hi"}, "inline": {"path": "a.swift", "to": 5, "start_to": 3}}""", async () =>
            {
                var created = await Inline(new("a.swift", null, 5, HostedLineKind.Added, "abc1", StartNewLine: 3));
                Assert.True(created is { Line: 5, StartLine: 3 }, $"{created}");
            }),
            ("POST", comments, """{"content": {"raw": "hi"}, "inline": {"path": "a.swift", "from": 9, "start_from": 6}}""", async () =>
                _ = await Inline(new("a.swift", 9, null, HostedLineKind.Removed, "abc1", StartOldLine: 6, StartNewLine: null))),
        ];

        foreach (var (row, index) in rows.Select((row, index) => (row, index)))
        {
            var before = stub.Requests.Count;
            await row.Run();
            Assert.True(stub.Requests.Count == before + 1, $"row {index}: one request");
            var request = stub.Requests[^1];
            Assert.True(request.Method == row.Method, $"row {index}");
            Assert.True(request.Url.AbsoluteUri == "https://api.bitbucket.org" + row.Path, $"row {index}: {request.Url.AbsoluteUri}");
            Assert.True(request.Header("Authorization") == $"Bearer {Token}", $"row {index}");
            if (row.Body is null)
            {
                Assert.True(request.Body is null or { Length: 0 }, $"row {index}");
                continue;
            }

            GitLabClientTests.AssertJson(row.Body, Json(request), $"row {index}:");
        }

        // The description: the pull request read first on its own URL, then a PUT that sends its title and reviewers
        // back (one without `reviewers` drops them).
        var sentBefore = stub.Requests.Count;
        await client.EditDescriptionAsync(pr, Repo, "new", Ct);
        Assert.Equal(sentBefore + 2, stub.Requests.Count);
        Assert.Equal("GET", stub.Requests[sentBefore].Method);
        Assert.Equal(PrPath, stub.Requests[sentBefore].Path);
        var put = stub.Requests[^1];
        Assert.True(put.Method == "PUT" && put.Path == PrPath, $"{put.Method} {put.Path}");
        GitLabClientTests.AssertJson("""{"title": "Add feature", "description": "new", "reviewers": [{"uuid": "{u2}"}]}""", Json(put));

        var issue = new HostedItem.Issue(3);
        var position = new HostedInlinePosition("a.swift", null, 2, HostedLineKind.Added, "a");
        (string Name, Func<Task> Run)[] refusals =
        [
            ("issue reply", () => client.ReplyAsync(root, issue, Repo, "hi", Ct)),
            ("issue resolve", () => client.SetGeneralThreadAsync(root, issue, Repo, true, Ct)),
            ("issue edit", () => client.EditCommentAsync(root, issue, Repo, "x", Ct)),
            ("issue delete", () => client.DeleteCommentAsync(root, issue, Repo, Ct)),
            ("issue description", () => client.EditDescriptionAsync(issue, Repo, "x", Ct)),
            ("review ref reply", () => client.ReplyAsync(inlineRef, pr, Repo, "hi", Ct)),
            ("review ref resolve", () => client.SetGeneralThreadAsync(inlineRef, pr, Repo, true, Ct)),
            ("added without its new line", () => client.CreateInlineCommentAsync(
                new("a.swift", 4, null, HostedLineKind.Added, "a"), 5, Repo, "hi", Ct)),
            ("removed without its old line", () => client.CreateInlineCommentAsync(
                new("a.swift", null, 4, HostedLineKind.Removed, "a"), 5, Repo, "hi", Ct)),
            ("a range across sides", () => client.CreateInlineCommentAsync(position with { StartOldLine = 1 }, 5, Repo, "hi", Ct)),
        ];
        var sent = stub.Requests.Count;
        foreach (var (name, run) in refusals)
            Assert.IsType<HostingError>(await Record.ExceptionAsync(run), exactMatch: false);
        // A refusal sends nothing.
        Assert.Equal(sent, stub.Requests.Count);
        // No reactions.
        await Assert.ThrowsAsync<HostingError>(() => provider.AddReactionAsync("+1", root, pr, Repo, Ct));
    }

    // Resolving POSTs and reopening DELETEs the root's resolve, for a thread the client mapped.
    [Fact]
    public async Task ResolveThread()
    {
        using var stub = new StubHandler(request =>
        {
            if (request.Path == PrPath + "/comments")
                return StubReply.Json("""{"values": [{"id": 10, "inline": {"path": "a.swift", "to": 1}, "content": {"raw": "x"}}]}""");
            if (request.Path == PrPath + "/comments/10/resolve")
                return request.Method == "POST" ? StubReply.Json("""{"type": "comment_resolution"}""") : StubReply.Json("", 204);
            return NotFound();
        });
        var client = Client(stub);
        var unknown = new HostedReviewThreadState("10", false, false, true, true);
        await Assert.ThrowsAsync<HostingError>(() => client.SetReviewThreadAsync(unknown, true, Ct));
        Assert.Empty(stub.Requests);

        var state = (await client.ReviewThreadStatesAsync(5, Repo, Ct))[0];
        Assert.True(await client.SetReviewThreadAsync(state, true, Ct));
        Assert.False(await client.SetReviewThreadAsync(state, false, Ct));
        var writes = stub.Requests.Where(request => request.Method != "GET").ToList();
        Assert.Equal(["POST", "DELETE"], writes.Select(request => request.Method));
        Assert.All(writes, request => Assert.Equal(PrPath + "/comments/10/resolve", request.Path));
    }

    // A reply posts a comment with the root as parent; requesting changes posts the body only after Bitbucket accepted.
    [Fact]
    public async Task ReplyAndRequestChanges()
    {
        using var stub = new StubHandler(request => request.Path switch
        {
            PrPath + "/comments" => StubReply.Json(
                $$$"""{"id": 77, "content": {"raw": "ok"}, "user": {{{Account("u1", "me")}}}, "parent": {"id": 10}, "inline": {"path": "a.swift", "to": 4}}""",
                201),
            PrPath + "/request-changes" => StubReply.Json($$$"""{"user": {{{Account("u1", "me")}}}, "state": "changes_requested"}"""),
            _ => NotFound(),
        });
        var client = Client(stub);

        var reply = await client.ReplyAsync(new HostedThreadRef(10), 5, Repo, "ok", Ct);
        Assert.True(reply is { Id: 77, InReplyToID: 10, Path: "a.swift", Line: 4 }, $"{reply}");
        var post = Json(stub.Requests[0]);
        Assert.Equal(10, (long?)post["parent"]?["id"]);
        Assert.Equal("ok", (string?)post["content"]?["raw"]);

        var review = await client.ReviewAsync(5, Repo, HostedReviewEvent.RequestChanges, "Fix it", Ct);
        Assert.True(review is { State: "CHANGES_REQUESTED", Body: "Fix it" } && review.User?.Login == "me", $"{review}");
        Assert.Equal([PrPath + "/request-changes", PrPath + "/comments"], stub.Requests.Skip(1).Select(request => request.Path));
        Assert.Null(Json(stub.Requests[2])["parent"]);
    }

    // BBQL values are quoted with backslashes and quotes escaped: my and review-requested lists filter by the user's
    // uuid.
    [Fact]
    public async Task BbqlEscaping()
    {
        using var stub = new StubHandler(request => request.Path == "/2.0/user"
            ? StubReply.Json("""{"uuid": "{a\"b\\c}", "nickname": "me"}""")
            : StubReply.Json($"{{\"values\": [{PullRequest()}]}}"));
        var client = Client(stub);

        var mine = await client.MyOpenPullRequestsAsync(Repo, Ct);
        _ = await client.ReviewRequestedPullRequestsAsync(Repo, Ct);

        Assert.Equal([5], mine.Select(item => item.Number));
        Assert.True(mine[0] is { IsPullRequest: true, Draft: true }, $"{mine[0]}");
        var lists = stub.Requests.Where(request => request.Path == RepoPath + "/pullrequests").ToList();
        Assert.Equal(
            [["author.uuid=\"{a\\\"b\\\\c}\""], ["reviewers.uuid=\"{a\\\"b\\\\c}\""]],
            lists.Select(request => Query(request, "q")));
        Assert.All(lists, request => Assert.Equal(["OPEN"], Query(request, "state")));
        // The uuid is asked once.
        Assert.Equal(1, stub.Requests.Count(request => request.Path == "/2.0/user"));
    }

    // Web URLs use Bitbucket's layout; none for an issue, another host or a sha that is not hex.
    [Fact]
    public void WebURLs()
    {
        using var stub = new StubHandler(_ => StubReply.Json("{}"));
        var client = Client(stub);
        const string site = "https://bitbucket.org/ws/repo";
        Assert.Equal(site, client.WebURL(new HostedWebTarget.Repository(), Repo)?.AbsoluteUri);
        Assert.Equal(site + "/src/feat/x%20y", client.WebURL(new HostedWebTarget.Branch("feat/x y"), Repo)?.AbsoluteUri);
        Assert.Equal(site + "/commits/abc123", client.WebURL(new HostedWebTarget.Commit("abc123"), Repo)?.AbsoluteUri);
        Assert.Equal(site + "/pull-requests/5", client.WebURL(new HostedWebTarget.PullRequest(5), Repo)?.AbsoluteUri);
        Assert.Null(client.WebURL(new HostedWebTarget.Issue(6), Repo));
        Assert.Null(client.WebURL(new HostedWebTarget.Repository(), new HostedRepository("github.com", ["ws", "repo"])));
        Assert.Null(client.WebURL(new HostedWebTarget.Commit("abc;x"), Repo));
        Assert.Equal(
            HostingCapabilities.RequestChanges | HostingCapabilities.ResolveThreads | HostingCapabilities.Draft
            | HostingCapabilities.ReviewRequests | HostingCapabilities.Unapprove | HostingCapabilities.GeneralReplies
            | HostingCapabilities.ResolveGeneralThreads | HostingCapabilities.EditComments
            | HostingCapabilities.DeleteComments | HostingCapabilities.NewInlineComments
            | HostingCapabilities.MultiLineInlineComments | HostingCapabilities.TimelineEvents | HostingCapabilities.Tasks
            | HostingCapabilities.MergeChecks | HostingCapabilities.Reports | HostingCapabilities.EditDescription,
            client.Capabilities);
        Assert.False(client.Capabilities.HasFlag(HostingCapabilities.Reactions));
        Assert.Empty(((IHostingProvider)client).ReactionKinds);
        // Nothing is sent.
        Assert.Empty(stub.Requests);
    }

    // No pending comments to edit or delete: refused unsent by the protocol's defaults.
    [Fact]
    public async Task PendingCommentWritesRefused()
    {
        using var stub = new StubHandler(_ => StubReply.Json("{}"));
        IHostingProvider client = Client(stub);
        var pending = new HostedCommentRef(HostedCommentKind.Review, HostedPendingReview.Id(3));
        Assert.False(client.Capabilities.HasFlag(HostingCapabilities.EditPendingComments));
        await Assert.ThrowsAsync<HostingError>(() => client.EditPendingCommentAsync(pending, 1, Repo, "x", Ct));
        await Assert.ThrowsAsync<HostingError>(() => client.DeletePendingCommentAsync(pending, 1, Repo, Ct));
        Assert.Empty(stub.Requests);
    }
}
