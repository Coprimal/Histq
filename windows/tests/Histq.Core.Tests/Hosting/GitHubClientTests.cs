// Contract and security tests for the GitHub client, served by StubHandler with inline JSON: no test reaches the
// network, and the token is a made-up one. They guard the token: it only travels in the `Authorization` header to the
// API origin (under `/api` on Enterprise), and no error or description shows it. This file has the transport rows
// (paging, redirects, typed errors), the repository, search, pull request, merge, history and web URL rows;
// GitHubClientTests.Reviews.cs has the reviews, GraphQL, pending review and comment rows.
//
// Ported from GitHubClientTests.swift at 76522de (and its 0b17218 rows at ee39bcc), plus the rows phase 3 left to the
// real client (the next-link and last-link refusal on the API origin and under `/api`, the page cap, the one-at-a-time
// fallback, a write that drops a repository-wide list, the client's description, no Authorization without a token)
// and Windows rows for the `.` and `..` path segments System.Uri would fold. The device flow rows of that file come
// with DeviceFlow (phase 5).
using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;

namespace Histq.Core.Tests;

public sealed partial class GitHubClientTests
{
    /// <summary>A made-up token; the tests look for it where it must never be.</summary>
    internal const string Token = "ghp_HistqFakeToken0123456789";

    private static readonly HostedRepository Repo = new("github.com", "octo", "hello");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static GitHubClient Client(StubHandler stub, string host = "github.com", string? token = Token) =>
        new(host, token, stub.Client);

    internal static string PullJson(int number) => $$"""
        {"id": {{number}}, "number": {{number}}, "title": "PR {{number}}", "state": "open", "draft": false,
         "html_url": "https://github.com/octo/hello/pull/{{number}}",
         "user": {"id": 1, "login": "octo", "avatar_url": "https://avatars.example/u/1"},
         "head": {"label": "octo:feature", "ref": "feature", "sha": "aaaa"}, "base": {"ref": "main", "sha": "bbbb"},
         "body": "Hi", "body_html": "<p>Hi</p>", "created_at": "2026-11-01T10:00:00Z", "labels": []}
        """;

    /// <summary>The request's JSON body.</summary>
    internal static JsonNode Body(StubRequest request) =>
        JsonNode.Parse(request.Body ?? throw new InvalidOperationException("no body"))!;

    /// <summary>Whether <paramref name="actual"/> is the JSON <paramref name="expected"/> (keys in any order).</summary>
    internal static void AssertJson(string expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual?.ToJsonString() ?? "null");

    /// <summary>The token went to <paramref name="host"/> in the Authorization header, never in the URL.</summary>
    internal static void AssertTokenOnlyInHeader(StubRequest request, string host = "api.github.com")
    {
        Assert.Equal(host, request.Url.Authority);
        Assert.Equal($"Bearer {Token}", request.Header("Authorization"));
        Assert.DoesNotContain(Token, request.Url.AbsoluteUri, StringComparison.Ordinal);
    }

    private static Dictionary<string, string> Link(string value) => new() { ["Link"] = value };

    // Pagination

    // A list follows Link rel="next" (with rel="last" there: page 2 by number) with the token only in the
    // Authorization header.
    [Fact]
    public async Task AListReadsEveryPageWithTheTokenOnlyInTheAuthorizationHeader()
    {
        const string Page2 = "https://api.github.com/repositories/1/pulls?state=open&per_page=100&page=2";
        using var stub = new StubHandler(request => request.Query("page") == "2"
            ? StubReply.Json($"[{PullJson(2)}]")
            : StubReply.Json($"[{PullJson(1)}]", headers: Link($"<{Page2}>; rel=\"next\", <{Page2}>; rel=\"last\"")));

        var pulls = await Client(stub).PullRequestsAsync(Repo, HostedListState.Open, Ct);

        Assert.Equal([1, 2], pulls.Select(pull => pull.Number));
        Assert.Equal("<p>Hi</p>", pulls[0].BodyHTML);
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal("/repos/octo/hello/pulls", stub.Requests[0].Path);
        Assert.Equal("100", stub.Requests[0].Query("per_page"));
        Assert.All(stub.Requests, request => AssertTokenOnlyInHeader(request));
    }

    // With rel="next" alone the next page is the link itself, still with the token only in the header.
    [Fact]
    public async Task AListFollowsANextLinkAsItIs()
    {
        const string Page2 = "https://api.github.com/repositories/1/pulls?state=open&per_page=100&page=2";
        using var stub = new StubHandler(request => request.Query("page") == "2"
            ? StubReply.Json($"[{PullJson(2)}]")
            : StubReply.Json($"[{PullJson(1)}]", headers: Link($"<{Page2}>; rel=\"next\"")));

        var pulls = await Client(stub).PullRequestsAsync(Repo, HostedListState.Open, Ct);

        Assert.Equal([1, 2], pulls.Select(pull => pull.Number));
        Assert.Equal(["/repos/octo/hello/pulls", "/repositories/1/pulls"], stub.Requests.Select(request => request.Path));
        Assert.Equal("2", stub.Requests[1].Query("page"));
        Assert.All(stub.Requests, request => AssertTokenOnlyInHeader(request));
    }

    // No read comes from a URL cache: a reload right after a merge sees the merged pull request. (The Mac row checks
    // URLSession's cache settings; HttpClient has no HTTP cache, so here every read must reach the host, and without
    // an account key none carries an ETag.)
    [Fact]
    public async Task NoReadComesFromAUrlCache()
    {
        using var stub = new StubHandler(_ => StubReply.Json(
            PullJson(1), headers: new Dictionary<string, string> { ["Cache-Control"] = "private, max-age=60" }));
        var client = Client(stub);

        _ = await client.PullRequestAsync(1, Repo, Ct);
        _ = await client.PullRequestAsync(1, Repo, Ct);

        // Each read: the pull request, then (without nested permissions) its repository's: none from a URL cache.
        Assert.Equal(
            ["/repos/octo/hello/pulls/1", "/repos/octo/hello", "/repos/octo/hello/pulls/1", "/repos/octo/hello"],
            stub.Requests.Select(request => request.Path));
        Assert.All(stub.Requests, request => Assert.Null(request.Header("If-None-Match")));
    }

    // The user's repositories come sorted by name from every page, with the token only in the header.
    [Fact]
    public async Task TheUsersRepositoriesComeFromEveryPage()
    {
        static string RepoJson(int id, string owner, string name, bool isPrivate) => $$"""
            {"id": {{id}}, "name": "{{name}}", "full_name": "{{owner}}/{{name}}", "private": {{(isPrivate ? "true" : "false")}},
             "fork": false, "owner": {"id": {{id * 10}}, "login": "{{owner}}"},
             "clone_url": "https://github.com/{{owner}}/{{name}}.git"}
            """;
        const string Page2 = "https://api.github.com/user/repos?sort=full_name&per_page=100&page=2";
        using var stub = new StubHandler(request => request.Query("page") == "2"
            ? StubReply.Json($"[{RepoJson(2, "acme", "tools", true)}]")
            : StubReply.Json(
                $"[{RepoJson(1, "octo", "hello", false)}]",
                headers: Link($"<{Page2}>; rel=\"next\", <{Page2}>; rel=\"last\"")));

        var repos = await Client(stub).UserRepositoriesAsync(Ct);

        Assert.Equal(["octo/hello", "acme/tools"], repos.Select(repo => repo.FullName));
        Assert.Equal(["octo", "acme"], repos.Select(repo => repo.Owner.Login));
        Assert.Equal(
            ["https://github.com/octo/hello.git", "https://github.com/acme/tools.git"], repos.Select(repo => repo.CloneURL));
        Assert.Equal([false, true], repos.Select(repo => repo.IsPrivate));
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal("/user/repos", stub.Requests[0].Path);
        Assert.Equal("full_name", stub.Requests[0].Query("sort"));
        Assert.Equal("100", stub.Requests[0].Query("per_page"));
        Assert.All(stub.Requests, request => AssertTokenOnlyInHeader(request));
    }

    /// <summary>The page a request asks for (1 without <c>page</c>).</summary>
    private static int PageOf(StubRequest request) => int.TryParse(request.Query("page"), out var page) ? page : 1;

    /// <summary>A pull request list of <paramref name="count"/> pages (one pull request a page, numbered by page)
    /// at <paramref name="path"/>; with <paramref name="told"/>, each page's Link also has <c>rel="last"</c>.</summary>
    private static Func<StubRequest, StubReply?> Pages(string path, int count, bool told) => request =>
    {
        if (request.Method != "GET" || request.Path != path)
            return null;
        var page = PageOf(request);
        var links = new List<string>();
        if (page < count)
            links.Add($"<{request.Link(page + 1)}>; rel=\"next\"");
        if (told)
            links.Add($"<{request.Link(count)}>; rel=\"last\"");
        return StubReply.Json($"[{PullJson(page)}]", headers: Link(string.Join(", ", links)));
    };

    // The page count page 1 tells is capped by MaxPages: min(last, MaxPages) pages, pages 2... together.
    [Fact]
    public async Task APageNumberedListStopsAtTheClientsPageCap()
    {
        using var stub = new StubHandler(Pages("/repos/octo/hello/pulls", 6, told: true), hold: true);
        var client = new GitHubClient("github.com", Token, stub.Client) { MaxPages = 3 };

        var reading = client.PullRequestsAsync(Repo, HostedListState.Open, Ct);
        foreach (var wave in new[] { 1, 2 })
        {
            await stub.WaitForHeldAsync(wave);
            Assert.Equal(wave, stub.Held.Count);
            stub.Release();
        }

        var pulls = await reading.WaitAsync(StubHandler.Patience, Ct);
        Assert.Equal([1, 2, 3], pulls.Select(pull => pull.Number));
        Assert.Equal([1, 2, 3], stub.Requests.Select(PageOf).Order());
        Assert.Equal([1, 2, 2], stub.Levels());
        Assert.Empty(stub.Unmatched);
    }

    // The clone picker's list of the user's repositories follows up to 30 pages, whatever the client's MaxPages.
    [Fact]
    public async Task TheUsersRepositoriesStopAtThirtyPages()
    {
        static string RepoJson(int page) => $$"""
            [{"id": {{page}}, "name": "r{{page}}", "full_name": "octo/r{{page}}", "private": false,
              "owner": {"id": 1, "login": "octo"}, "clone_url": "https://github.com/octo/r{{page}}.git"}]
            """;
        using var stub = new StubHandler(request =>
        {
            if (request.Path != "/user/repos")
                return null;
            var page = PageOf(request);
            return StubReply.Json(
                RepoJson(page),
                headers: Link($"<{request.Link(page + 1)}>; rel=\"next\", <{request.Link(40)}>; rel=\"last\""));
        });

        var repos = await Client(stub).UserRepositoriesAsync(Ct);

        Assert.Equal(30, repos.Count);
        Assert.Equal(Enumerable.Range(1, 30), stub.Requests.Select(PageOf).Order());
        Assert.Empty(stub.Unmatched);
    }

    // Without a page count (no rel="last"), pages load one after another, each from the page before's next link.
    [Fact]
    public async Task AListWithoutAPageCountLoadsOnePageAtATime()
    {
        using var stub = new StubHandler(Pages("/repos/octo/hello/pulls", 4, told: false), hold: true);

        var reading = Client(stub).PullRequestsAsync(Repo, HostedListState.Open, Ct);
        for (var page = 1; page <= 4; page++)
        {
            await stub.WaitForHeldAsync(1);
            stub.Release();
        }

        var pulls = await reading.WaitAsync(StubHandler.Patience, Ct);
        Assert.Equal([1, 2, 3, 4], pulls.Select(pull => pull.Number));
        Assert.Equal([1, 2, 3, 4], stub.Requests.Select(PageOf));
        Assert.Equal([1, 2, 3, 4], stub.Levels());
        Assert.Empty(stub.Unmatched);
    }

    public static TheoryData<string, string> RefusedNextLinks => new()
    {
        // github.com: another host, another scheme or port, a relative link.
        { "github.com", "<https://evil.example/repos/octo/hello/pulls?page=2>; rel=\"next\"" },
        { "github.com", "<http://api.github.com/repos/octo/hello/pulls?page=2>; rel=\"next\"" },
        { "github.com", "<https://api.github.com:8443/repos/octo/hello/pulls?page=2>; rel=\"next\"" },
        { "github.com", "<https://github.com/repos/octo/hello/pulls?page=2>; rel=\"next\"" },
        // Enterprise: another host, or its own host outside /api (its web pages), plain or by a dot segment.
        { "ghe.example.com", "<https://evil.example/api/v3/repos/octo/hello/pulls?page=2>; rel=\"next\"" },
        { "ghe.example.com", "<https://ghe.example.com/login?page=2>; rel=\"next\"" },
        { "ghe.example.com", "<https://ghe.example.com/api/v3/../../login?page=2>; rel=\"next\"" },
    };

    // A next-page link off the API origin, or outside /api on Enterprise, is refused, so the token never goes there.
    [Theory]
    [MemberData(nameof(RefusedNextLinks))]
    public async Task ANextPageLinkOffTheApiIsRefused(string host, string link)
    {
        using var stub = new StubHandler(_ => StubReply.Json($"[{PullJson(1)}]", headers: Link(link)));
        var repo = new HostedRepository(host, "octo", "hello");

        var error = await Assert.ThrowsAsync<HostingError>(
            () => Client(stub, host).PullRequestsAsync(repo, HostedListState.Open, Ct));

        Assert.Equal(HostingError.InvalidResponse("a next-page link to another host"), error);
        var request = Assert.Single(stub.Requests);
        AssertTokenOnlyInHeader(request, host == "github.com" ? "api.github.com" : host);
        Assert.StartsWith(host == "github.com" ? "/repos/" : "/api/v3/repos/", request.Path, StringComparison.Ordinal);
    }

    public static TheoryData<string, string> IgnoredLastLinks => new()
    {
        { "github.com", "https://evil.example/repos/octo/hello/pulls?page=6" },
        { "ghe.example.com", "https://ghe.example.com/login?page=6" },
    };

    // A rel="last" off the API origin, or outside /api on Enterprise, tells no page count: its claim of 6 pages is not
    // taken, and the list follows its next links instead (2 pages here).
    [Theory]
    [MemberData(nameof(IgnoredLastLinks))]
    public async Task ALastPageLinkOffTheApiTellsNoPageCount(string host, string last)
    {
        var path = host == "github.com" ? "/repos/octo/hello/pulls" : "/api/v3/repos/octo/hello/pulls";
        using var stub = new StubHandler(request =>
        {
            if (request.Path != path)
                return null;
            var page = PageOf(request);
            var links = page < 2 ? $"<{request.Link(page + 1)}>; rel=\"next\", <{last}>; rel=\"last\"" : "";
            return StubReply.Json($"[{PullJson(page)}]", headers: Link(links));
        });
        var repo = new HostedRepository(host, "octo", "hello");

        var pulls = await Client(stub, host).PullRequestsAsync(repo, HostedListState.Open, Ct);

        Assert.Equal([1, 2], pulls.Select(pull => pull.Number));
        Assert.Equal([1, 2], stub.Requests.Select(PageOf));
        Assert.All(stub.Requests, request => Assert.Equal(path, request.Path));
        Assert.Empty(stub.Unmatched);
    }

    // GitHub's capabilities: comment edit, delete, reactions and new inline comments, but no unapprove (refused
    // unsent) and no apply API for a suggestion.
    [Fact]
    public async Task GitHubsCapabilitiesHaveNoUnapprove()
    {
        using var stub = new StubHandler(_ => StubReply.Json("{}"));
        var client = Client(stub);

        Assert.Equal(
            HostingCapabilities.Labels | HostingCapabilities.Assignees | HostingCapabilities.Issues
            | HostingCapabilities.RequestChanges | HostingCapabilities.ResolveThreads | HostingCapabilities.Draft
            | HostingCapabilities.Reopen | HostingCapabilities.ReviewRequests | HostingCapabilities.EditComments
            | HostingCapabilities.DeleteComments | HostingCapabilities.Reactions | HostingCapabilities.NewInlineComments
            | HostingCapabilities.MultiLineInlineComments | HostingCapabilities.ItemReactions
            | HostingCapabilities.TimelineEvents | HostingCapabilities.UpdateBranch | HostingCapabilities.DeleteHeadBranch
            | HostingCapabilities.IssueExtras | HostingCapabilities.PullRequestExtras
            | HostingCapabilities.EditDescription | HostingCapabilities.PendingReviews | HostingCapabilities.Suggestions
            | HostingCapabilities.HideComments | HostingCapabilities.EditPendingComments
            | HostingCapabilities.RevertPullRequest,
            client.Capabilities);
        Assert.Equal(["+1", "-1", "laugh", "hooray", "confused", "heart", "rocket", "eyes"], client.ReactionKinds);
        IHostingProvider provider = client;
        await Assert.ThrowsAsync<HostingError>(() => provider.UnapproveAsync(1, Repo, Ct));
        // No apply API: Apply on GitHub opens the comment.
        await Assert.ThrowsAsync<HostingError>(() => provider.ApplySuggestionAsync(1, Repo, Ct));
        Assert.Empty(stub.Requests);
    }

    // Redirects

    public static TheoryData<string, bool> GitHubRedirects => new()
    {
        { "https://api.github.com/moved", true },
        { "https://evil.example/user", false },
        { "https://github.com/user", false },
    };

    // A redirect to another origin is not followed (one on the API origin is, with the token).
    [Theory]
    [MemberData(nameof(GitHubRedirects))]
    public async Task ARedirectToAnotherOriginIsNotFollowed(string target, bool isFollowed)
    {
        using var stub = new StubHandler(request => request.Path == "/user"
            ? StubReply.Redirect(target)
            : StubReply.Json("""{"id": 9, "login": "moved"}"""));
        var client = Client(stub);

        if (isFollowed)
        {
            // Positive control: the stub redirects.
            Assert.Equal("moved", (await client.CurrentUserAsync(Ct)).Login);
            Assert.Equal(["/user", "/moved"], stub.Requests.Select(request => request.Path));
            Assert.All(stub.Requests, request => AssertTokenOnlyInHeader(request));
        }
        else
        {
            await Assert.ThrowsAsync<HostingError>(() => client.CurrentUserAsync(Ct));
            var request = Assert.Single(stub.Requests);
            Assert.Equal("api.github.com", request.Url.Authority);
        }
    }

    public static TheoryData<string, bool> EnterpriseRedirects => new()
    {
        { "https://ghe.example.com/api/v3/moved", true },
        { "https://ghe.example.com/api/graphql", true },
        { "https://ghe.example.com/login", false },
        { "https://ghe.example.com/api/v3/../../login", false },
        { "https://ghe.example.com/apix/v3/moved", false },
    };

    // On Enterprise a same-host redirect is followed with the token only under /api.
    [Theory]
    [MemberData(nameof(EnterpriseRedirects))]
    public async Task OnEnterpriseARedirectStaysUnderApi(string target, bool isFollowed)
    {
        using var stub = new StubHandler(request => request.Path == "/api/v3/user"
            ? StubReply.Redirect(target)
            : StubReply.Json("""{"id": 9, "login": "moved"}"""));
        var client = Client(stub, "ghe.example.com");

        if (isFollowed)
        {
            Assert.Equal("moved", (await client.CurrentUserAsync(Ct)).Login);
            Assert.Equal(2, stub.Requests.Count);
            Assert.All(stub.Requests, request => AssertTokenOnlyInHeader(request, "ghe.example.com"));
        }
        else
        {
            await Assert.ThrowsAsync<HostingError>(() => client.CurrentUserAsync(Ct));
            // Nothing reaches the target.
            Assert.Equal(["/api/v3/user"], stub.Requests.Select(request => request.Path));
        }
    }

    // Typed errors

    private static readonly (int Status, Dictionary<string, string> Headers, string Body, HostingError Expected)[] ErrorCases =
    [
        (401, [], """{"message": "Bad credentials"}""", HostingError.Unauthorized()),
        (403, new() { ["X-RateLimit-Remaining"] = "0", ["X-RateLimit-Reset"] = "1800000000" },
            """{"message": "API rate limit exceeded"}""",
            HostingError.RateLimited(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000))),
        (429, new() { ["Retry-After"] = "60" }, "{}", HostingError.SecondaryRateLimited(60)),
        (403, new() { ["X-RateLimit-Remaining"] = "4000" },
            """{"message": "You have exceeded a secondary rate limit."}""", HostingError.SecondaryRateLimited(null)),
        (403, new() { ["X-RateLimit-Remaining"] = "4000" },
            """{"message": "Resource not accessible by integration"}""",
            HostingError.Forbidden("Resource not accessible by integration")),
        (404, [], """{"message": "Not Found"}""", HostingError.NotFound()),
        (200, [], "not json", HostingError.InvalidResponse("unexpected JSON for HostedUser")),
        // A host that echoes the token: the error text masks it.
        (500, [], $$"""{"message": "bad header Authorization: Bearer {{Token}}"}""",
            HostingError.Http(500, "bad header Authorization: [redacted]")),
    ];

    public static TheoryData<int> ErrorCaseIndexes => [.. Enumerable.Range(0, ErrorCases.Length)];

    /// <summary>Every text a client and an error show of themselves: their descriptions, every public property, and
    /// (C# has no Swift <c>dump</c>) every field a debugger would show.</summary>
    internal static IEnumerable<string> Descriptions(object value)
    {
        yield return value.ToString() ?? "";
        if (value is Exception error)
            yield return error.Message;
        if (value is HostingError hostingError)
        {
            yield return hostingError.Text ?? "";
            yield return hostingError.Description("GitLab", "merge request");
        }

        for (var type = value.GetType(); type is not null && type != typeof(object); type = type.BaseType)
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (property.GetIndexParameters().Length == 0 && property.Name != nameof(Exception.TargetSite))
                    yield return Shown(property.GetValue(value));
            }

            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (field.GetCustomAttribute<DebuggerBrowsableAttribute>()?.State != DebuggerBrowsableState.Never)
                    yield return Shown(field.GetValue(value));
            }
        }
    }

    private static string Shown(object? value) => value switch
    {
        null => "",
        string text => text,
        System.Collections.IEnumerable items => string.Join(", ", items.Cast<object?>().Select(item => item?.ToString())),
        _ => value.ToString() ?? "",
    };

    // HTTP failures become typed errors whose descriptions never show the token, nor does the client's.
    [Theory]
    [MemberData(nameof(ErrorCaseIndexes))]
    public async Task HttpFailuresAreTypedAndNeverShowTheToken(int index)
    {
        var (status, headers, body, expected) = ErrorCases[index];
        using var stub = new StubHandler(_ => StubReply.Json(body, status, headers));
        var client = Client(stub);

        var error = await Assert.ThrowsAsync<HostingError>(() => client.CurrentUserAsync(Ct));

        Assert.Equal(expected, error);
        foreach (var text in Descriptions(error).Concat(Descriptions(client)))
            Assert.DoesNotContain(Token, text, StringComparison.Ordinal);
    }

    // The client keeps the token in one field, hidden from the debugger, and its description says only whether it
    // has one.
    [Fact]
    public void TheClientsDescriptionNeverShowsTheToken()
    {
        using var stub = new StubHandler(_ => null);
        var client = Client(stub);

        Assert.Equal("GitHubClient(github.com, token: set)", client.ToString());
        Assert.Equal("GitHubClient(github.com, token: none)", Client(stub, token: null).ToString());
        var holders = typeof(GitHubClient)
            .GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
            .Where(field => field.GetValue(client) is string text && text.Contains(Token, StringComparison.Ordinal))
            .ToList();
        var holder = Assert.Single(holders);
        Assert.Equal(DebuggerBrowsableState.Never, holder.GetCustomAttribute<DebuggerBrowsableAttribute>()?.State);
        Assert.All(Descriptions(client), text => Assert.DoesNotContain(Token, text, StringComparison.Ordinal));
    }

    // A client without a token reads public data with no Authorization header at all.
    [Fact]
    public async Task AClientWithoutATokenSendsNoAuthorization()
    {
        using var stub = new StubHandler(request => request.Path == "/repos/octo/hello/pulls/7"
            ? StubReply.Json(PullJson(7))
            : StubReply.Json($"[{PullJson(1)}]"));
        var client = Client(stub, token: null);

        _ = await client.PullRequestAsync(7, Repo, Ct);
        _ = await client.PullRequestsAsync(Repo, HostedListState.Open, Ct);

        // The pull request, its repository's push right (it nests none), and the list.
        Assert.Equal(3, stub.Requests.Count);
        Assert.All(stub.Requests, request =>
        {
            Assert.Null(request.Header("Authorization"));
            Assert.Equal("api.github.com", request.Url.Authority);
            Assert.Equal("Histq", request.Header("User-Agent"));
            Assert.Equal("2022-11-28", request.Header("X-GitHub-Api-Version"));
        });
    }

    // A bent host or a token that would break the header is refused when the client is made.
    [Fact]
    public void ABentHostOrTokenIsRefusedAtOnce()
    {
        foreach (var host in new[] { "ho st", "*.example.com", "user@github.com", "", "github.com/x" })
        {
            var error = Assert.Throws<HostingError>(() => new GitHubClient(host, Token));
            Assert.Equal(HostingErrorKind.InvalidHost, error.Kind);
        }

        foreach (var token in new[] { "ghp_a\nX-Evil: 1", "tok en", "töken", "" })
            Assert.Equal(HostingError.InvalidToken(), Assert.Throws<HostingError>(() => new GitHubClient("github.com", token)));
    }

    // A `.` or `..` path segment (an owner, a name, a ref) is refused unsent: System.Uri would fold it and move the
    // request, and the token, elsewhere on the origin. (Windows only: Foundation sends it as it is.)
    [Fact]
    public async Task ADotSegmentInARequestPathIsRefusedUnsent()
    {
        using var stub = new StubHandler(request => request.Path.EndsWith("/check-runs", StringComparison.Ordinal)
            ? StubReply.Json("""{"total_count": 0, "check_runs": []}""")
            : StubReply.Json("[]"));
        var client = Client(stub);

        foreach (var repo in new[] { new HostedRepository("github.com", "octo", ".."), new HostedRepository("github.com", ".", "x") })
        {
            var error = await Assert.ThrowsAsync<HostingError>(() => client.PullRequestsAsync(repo, HostedListState.Open, Ct));
            Assert.Equal(HostingErrorKind.ValidationFailed, error.Kind);
        }

        foreach (var reference in new[] { "..", "." })
        {
            var error = await Assert.ThrowsAsync<HostingError>(() => client.CheckRunsAsync(reference, Repo, Ct));
            Assert.Equal(HostingErrorKind.ValidationFailed, error.Kind);
        }

        Assert.Empty(stub.Requests);
        // Encoded, a dot segment is a plain name: it stays inside its segment.
        _ = await client.CheckRunsAsync("%2E%2E", Repo, Ct);
        Assert.Equal("/repos/octo/hello/commits/%252E%252E/check-runs", Assert.Single(stub.Requests).Path);
    }

    // Search

    /// <summary>One <c>/search/issues</c> answer as GitHub sends it: issue-shaped, with <c>pull_request</c> and
    /// <c>draft</c> for a PR.</summary>
    private static string SearchJson(int number, bool isPullRequest)
    {
        var pull = isPullRequest
            ? $$""", "draft": true, "pull_request": {"url": "https://api.github.com/repos/octo/hello/pulls/{{number}}"}"""
            : "";
        return $$"""
            {"total_count": 1, "incomplete_results": false, "items": [
             {"id": {{number}}, "number": {{number}}, "title": "Item {{number}}", "state": "open",
              "html_url": "https://github.com/octo/hello/issues/{{number}}", "comments": 0,
              "user": {"id": 1, "login": "octo"}, "labels": [], "updated_at": "2026-11-01T10:00:00Z"{{pull}}}]}
            """;
    }

    public static TheoryData<string, string, bool> SearchLists => new()
    {
        { "mine", "repo:octo/hello is:pr is:open author:@me", true },
        { "reviewRequested", "repo:octo/hello is:pr is:open review-requested:@me", true },
        { "assigned", "repo:octo/hello is:issue is:open assignee:@me", false },
    };

    // The My PRs, Review requested and Assigned lists search this repo for @me, with the token to the API host.
    [Theory]
    [MemberData(nameof(SearchLists))]
    public async Task TheSearchListsQueryTheRepo(string list, string query, bool isPullRequest)
    {
        using var stub = new StubHandler(_ => StubReply.Json(SearchJson(7, isPullRequest)));
        var client = Client(stub);

        var items = list switch
        {
            "mine" => await client.MyOpenPullRequestsAsync(Repo, Ct),
            "reviewRequested" => await client.ReviewRequestedPullRequestsAsync(Repo, Ct),
            _ => await client.AssignedOpenIssuesAsync(Repo, Ct),
        };

        Assert.Equal([7], items.Select(item => item.Number));
        Assert.Equal(isPullRequest, items[0].IsPullRequest);
        Assert.Equal(isPullRequest ? true : null, items[0].Draft);
        var request = Assert.Single(stub.Requests);
        Assert.Equal("/search/issues", request.Path);
        Assert.Equal(query, request.Query("q"));
        Assert.Equal("100", request.Query("per_page"));
        AssertTokenOnlyInHeader(request);
    }

    // A search refuses a repository name that would add its own qualifiers, or a repo on another host.
    [Fact]
    public async Task ASearchRefusesAnUnsafeRepository()
    {
        using var stub = new StubHandler(_ => StubReply.Json(SearchJson(1, true)));
        var client = Client(stub);

        var injected = new HostedRepository("github.com", "octo", "hello is:closed repo:evil/x");
        Assert.Equal(
            HostingError.ValidationFailed("not a repository name: octo/hello is:closed repo:evil/x"),
            await Assert.ThrowsAsync<HostingError>(() => client.MyOpenPullRequestsAsync(injected, Ct)));
        var otherHost = new HostedRepository("ghe.example.com", "octo", "hello");
        Assert.Equal(
            HostingError.WrongHost("ghe.example.com"),
            await Assert.ThrowsAsync<HostingError>(() => client.AssignedOpenIssuesAsync(otherHost, Ct)));
        Assert.Empty(stub.Requests);
    }

    // A repository on another host than the client's is refused unsent by every request, so the token never goes
    // to that host's account.
    [Fact]
    public async Task ARepositoryOnAnotherHostIsRefusedUnsent()
    {
        using var stub = new StubHandler(_ => StubReply.Json("[]"));
        var client = Client(stub);
        var other = new HostedRepository("evil.example", "octo", "hello");

        Assert.Equal(
            HostingError.WrongHost("evil.example"),
            await Assert.ThrowsAsync<HostingError>(() => client.PullRequestsAsync(other, HostedListState.Open, Ct)));
        Assert.Equal(
            HostingError.WrongHost("evil.example"),
            await Assert.ThrowsAsync<HostingError>(
                () => client.MergeAsync(1, other, HostedMergeMethod.Merge, "abc", Ct)));
        Assert.Equal(
            HostingError.WrongHost("evil.example"),
            await Assert.ThrowsAsync<HostingError>(() => client.ReviewThreadStatesAsync(1, other, Ct)));
        Assert.Empty(stub.Requests);
    }

    // Merge

    // A merge pins the reviewed head: the body carries the method and the head sha.
    [Fact]
    public async Task AMergeSendsTheHeadSha()
    {
        using var stub = new StubHandler(_ => StubReply.Json("""{"sha": "cafe", "merged": true, "message": "Merged"}"""));

        await Client(stub).MergeAsync(7, Repo, HostedMergeMethod.Squash, "abc123", Ct);

        var request = Assert.Single(stub.Requests);
        Assert.Equal("PUT", request.Method);
        Assert.Equal("/repos/octo/hello/pulls/7/merge", request.Path);
        AssertJson("""{"merge_method": "squash", "sha": "abc123"}""", Body(request));
        AssertTokenOnlyInHeader(request);
    }

    // A merge GitHub refuses with 409 (the head moved) throws headChanged; another endpoint's 409 stays http.
    [Fact]
    public async Task AMergeConflictIsHeadChanged()
    {
        using var stub = new StubHandler(_ => StubReply.Json(
            """{"message": "Head branch was modified. Review and try the merge again."}""", 409));
        var client = Client(stub);

        Assert.Equal(
            HostingError.HeadChanged(),
            await Assert.ThrowsAsync<HostingError>(() => client.MergeAsync(7, Repo, HostedMergeMethod.Merge, "abc123", Ct)));
        Assert.Equal("The pull request's head changed: reload and review it again.", HostingError.HeadChanged().Description());
        Assert.Equal(
            HostingError.Http(409, "Head branch was modified. Review and try the merge again."),
            await Assert.ThrowsAsync<HostingError>(() => client.SetOpenAsync(false, new HostedItem.PullRequest(7), Repo, Ct)));
    }

    // Pull request commits and files

    // A PR's commits and files come from their endpoints; a file without a patch or a commit without an account
    // decodes, and a patch parses as read-only hunks.
    [Fact]
    public async Task APullRequestsCommitsAndFiles()
    {
        using var stub = new StubHandler(request => request.Path == "/repos/octo/hello/pulls/7/commits"
            ? StubReply.Json("""
                [{"sha": "aaaa", "html_url": "https://github.com/octo/hello/commit/aaaa",
                  "commit": {"message": "First\n\nBody", "author": {"name": "Octo", "email": "o@x.invalid",
                             "date": "2026-11-01T10:00:00Z"}}, "author": null}]
                """)
            : StubReply.Json("""
                [{"filename": "src/new.swift", "status": "renamed", "previous_filename": "src/old.swift",
                  "additions": 1, "deletions": 1, "changes": 2, "patch": "@@ -1,2 +1,2 @@ func a()\n keep\n-old\n+new"},
                 {"filename": "logo.png", "status": "added", "additions": 0, "deletions": 0, "changes": 0}]
                """));
        var client = Client(stub);

        var commits = await client.PullRequestCommitsAsync(7, Repo, Ct);
        var files = await client.PullRequestFilesAsync(7, Repo, Ct);

        Assert.Equal(["aaaa"], commits.Select(commit => commit.Sha));
        Assert.Null(commits[0].Author);
        Assert.Equal("Octo", commits[0].Commit.Author?.Name);
        Assert.Equal(["src/new.swift", "logo.png"], files.Select(file => file.Filename));
        Assert.Null(files[1].Patch);
        Assert.Null(files[1].Diff);
        var diff = files[0].Diff;
        Assert.NotNull(diff);
        Assert.Equal(FileDiffChange.Renamed, diff.Change);
        Assert.Equal("src/old.swift", diff.OldPath);
        Assert.Equal("src/new.swift", diff.NewPath);
        var hunk = Assert.Single(diff.Hunks);
        Assert.Equal("func a()", hunk.Section);
        Assert.Equal([DiffLineKind.Context, DiffLineKind.Removed, DiffLineKind.Added], hunk.Lines.Select(line => line.Kind));
        Assert.Equal(["keep", "old", "new"], hunk.Lines.Select(line => line.Text));
        Assert.Equal((1, 1), (diff.Additions, diff.Deletions));
        Assert.Equal(
            ["/repos/octo/hello/pulls/7/commits", "/repos/octo/hello/pulls/7/files"],
            stub.Requests.Select(request => request.Path));
        Assert.All(stub.Requests, request => AssertTokenOnlyInHeader(request));
    }

    // Creating a pull request

    // A new PR's form reads the default branch, labels, assignable users and collaborators from the repo's endpoints.
    [Fact]
    public async Task TheCreateFormsListsComeFromTheirEndpoints()
    {
        using var stub = new StubHandler(request => request.Path switch
        {
            "/repos/octo/hello" => StubReply.Json("""{"full_name": "octo/hello", "default_branch": "trunk"}"""),
            "/repos/octo/hello/labels" => StubReply.Json("""[{"name": "bug", "color": "d73a4a"}]"""),
            "/repos/octo/hello/assignees" => StubReply.Json("""[{"id": 1, "login": "octo"}]"""),
            _ => StubReply.Json(
                """{"message": "Must have push access to view repository collaborators."}""", 403,
                new Dictionary<string, string> { ["X-RateLimit-Remaining"] = "4000" }),
        });
        var client = Client(stub);

        Assert.Equal("trunk", (await client.RepositoryInfoAsync(Repo, Ct)).DefaultBranch);
        Assert.Equal(["bug"], (await client.LabelsAsync(Repo, Ct)).Select(label => label.Name));
        Assert.Equal(["octo"], (await client.AssignableUsersAsync(Repo, Ct)).Select(user => user.Login));
        // A token without push access: the form leaves the reviewers out instead of failing.
        Assert.Equal(
            HostingError.Forbidden("Must have push access to view repository collaborators."),
            await Assert.ThrowsAsync<HostingError>(() => client.CollaboratorsAsync(Repo, Ct)));
        Assert.Equal(
            ["/repos/octo/hello", "/repos/octo/hello/labels", "/repos/octo/hello/assignees", "/repos/octo/hello/collaborators"],
            stub.Requests.Select(request => request.Path));
    }

    // After a create, reviewers, labels and assignees are POSTed to their endpoints with GitHub's body keys.
    [Fact]
    public async Task TheCreateFollowUpsPostTheirBodies()
    {
        using var stub = new StubHandler(request => request.Path.EndsWith("/labels", StringComparison.Ordinal)
            ? StubReply.Json("""[{"name": "bug"}]""")
            : StubReply.Json(PullJson(7), 201));
        var client = Client(stub);

        var created = await client.CreatePullRequestAsync(
            new NewPullRequest("Add a", "feature/a", "main", "Why", Draft: true), Repo, Ct);
        await client.RequestReviewersAsync([new HostedUser(1, "alice"), new HostedUser(2, "bob")], created.Number, Repo, Ct);
        await client.AddLabelsAsync(["bug"], new HostedItem.PullRequest(created.Number), Repo, Ct);
        await client.AddAssigneesAsync([new HostedUser(3, "octo")], new HostedItem.PullRequest(created.Number), Repo, Ct);

        var requests = stub.Requests;
        Assert.Equal(["POST", "POST", "POST", "POST"], requests.Select(request => request.Method));
        Assert.Equal(
            ["/repos/octo/hello/pulls", "/repos/octo/hello/pulls/7/requested_reviewers",
             "/repos/octo/hello/issues/7/labels", "/repos/octo/hello/issues/7/assignees"],
            requests.Select(request => request.Path));
        AssertJson("""{"title": "Add a", "head": "feature/a", "base": "main", "body": "Why", "draft": true}""", Body(requests[0]));
        AssertJson("""{"reviewers": ["alice", "bob"]}""", Body(requests[1]));
        AssertJson("""{"labels": ["bug"]}""", Body(requests[2]));
        AssertJson("""{"assignees": ["octo"]}""", Body(requests[3]));
        Assert.All(requests, request =>
        {
            AssertTokenOnlyInHeader(request);
            Assert.Equal("application/json", request.Header("Content-Type"));
        });
    }

    // History entries

    // History entries from the REST timeline: comments and reviews left out, consecutive commits by one author
    // grouped with links, GitHub's words escaped, a merged pull request's closed left out, an unknown or malformed
    // event left out.
    [Fact]
    public async Task HistoryEntriesComeFromTheRestTimeline()
    {
        const string Actor = """{"id": 7, "login": "octo"}""";
        const string Other = """{"id": 8, "login": "mona"}""";
        var a = new string('a', 40);
        var b = new string('b', 40);
        var body = "[" + string.Join(", ",
            $$$"""{"event": "committed", "sha": "{{{a}}}", "message": "First <b>\n\nmore", "author": {"name": "Octo", "date": "2026-11-01T10:00:00Z"}}""",
            $$$"""{"event": "committed", "sha": "{{{b}}}", "message": "Second", "author": {"name": "Octo", "date": "2026-11-01T11:00:00Z"}}""",
            $$"""{"id": 1, "event": "commented", "actor": {{Actor}}, "created_at": "2026-11-02T10:00:00Z"}""",
            $$"""{"id": 2, "event": "reviewed", "user": {{Other}}, "submitted_at": "2026-11-02T11:00:00Z"}""",
            $$$"""{"id": 3, "event": "labeled", "actor": {{{Actor}}}, "created_at": "2026-11-03T10:00:00Z", "label": {"name": "<img src=x>"}}""",
            $$"""{"id": 4, "event": "assigned", "actor": {{Actor}}, "created_at": "2026-11-03T11:00:00Z", "assignee": {{Actor}}}""",
            $$"""{"id": 5, "event": "review_requested", "actor": {{Actor}}, "created_at": "2026-11-03T12:00:00Z", "requested_reviewer": {{Other}}}""",
            $$"""{"id": 6, "event": "merged", "actor": {{Actor}}, "created_at": "2026-11-04T10:00:00Z", "commit_id": "{{b}}"}""",
            $$"""{"id": 8, "event": "closed", "actor": {{Actor}}, "created_at": "2026-11-04T10:00:00Z"}""",
            $$"""{"id": 7, "event": "subscribed", "actor": {{Actor}}, "created_at": "2026-11-04T11:00:00Z"}""",
            """{"id": "not a number", "event": "closed"}""") + "]";
        using var stub = new StubHandler(_ => StubReply.Json(body));

        var events = await Client(stub).TimelineEventsAsync(new HostedItem.PullRequest(7), Repo, Ct);

        Assert.Equal("/repos/octo/hello/issues/7/timeline", stub.Requests[0].Path);
        Assert.Equal(
            ["added 2 commits", "added the <img src=x> label", "self-assigned this", "requested a review from mona",
             "merged commit bbbbbbb"],
            events.Select(entry => entry.Text));
        Assert.Equal(["committed", "labeled", "assigned", "review_requested", "merged"], events.Select(entry => entry.Action));
        Assert.Equal("Octo", events[0].Actor?.Login);
        Assert.Equal("octo", events[1].Actor?.Login);
        Assert.Equal(
            "<p>added 2 commits</p><ul>"
            + $"<li><a href=\"https://github.com/octo/hello/commit/{a}\"><code>aaaaaaa</code></a> First &lt;b&gt;</li>"
            + $"<li><a href=\"https://github.com/octo/hello/commit/{b}\"><code>bbbbbbb</code></a> Second</li></ul>",
            events[0].TextHTML);
        // A label name is plain text.
        Assert.Equal("<p>added the &lt;img src=x&gt; label</p>", events[1].TextHTML);
        Assert.Equal(events.Count, events.Select(entry => entry.Id).Distinct().Count());
    }

    public static TheoryData<string, string> MarkupInsideAGrapheme => new()
    {
        // A Prepend char (U+0600) joins the '<' after it into one grapheme.
        { "\u0600<img src=x>", "\u0600&lt;img src=x&gt;" },
        // A combining mark (U+0301) joins the quote or the '<' before it.
        { "\"\u0301", "&quot;\u0301" },
        { "<\u0301", "&lt;\u0301" },
        // An emoji ZWJ sequence next to a '&', which the ZWJ after it joins into one grapheme.
        { "\U0001F469\u200D\U0001F4BB&\u200D\U0001F469", "\U0001F469\u200D\U0001F4BB&amp;\u200D\U0001F469" },
    };

    // A markup char sharing a grapheme with its neighbour is still escaped, every other char kept: the escape works per
    // UTF-16 char, unlike the Swift per-Character one.
    [Theory]
    [MemberData(nameof(MarkupInsideAGrapheme))]
    public async Task AMarkupCharInsideAGraphemeIsEscaped(string name, string escaped)
    {
        var label = JsonValue.Create(name).ToJsonString();
        var body = $$$"""
            [{"id": 3, "event": "labeled", "actor": {"id": 7, "login": "octo"}, "created_at": "2026-11-03T10:00:00Z",
              "label": {"name": {{{label}}}}}]
            """;
        using var stub = new StubHandler(_ => StubReply.Json(body));

        var events = await Client(stub).TimelineEventsAsync(new HostedItem.PullRequest(7), Repo, Ct);

        var entry = Assert.Single(events);
        Assert.Equal($"added the {name} label", entry.Text);
        Assert.Equal($"<p>added the {escaped} label</p>", entry.TextHTML);
    }

    // Merge box: update and head branch

    // Update branch: PUT with expected_head_sha, 202 is done; a 422 naming the sha is headChanged, another 422 stays
    // a validation error.
    [Fact]
    public async Task UpdateBranchPinsTheExpectedHead()
    {
        var answers = new Queue<(int Status, string Body)>(
        [
            (202, """{"message": "Updating pull request branch.", "url": "https://github.com/octo/hello/pull/7"}"""),
            (422, """{"message": "expected head sha didn't match current head ref."}"""),
            (422, """{"message": "merge conflict between base and head"}"""),
        ]);
        var gate = new Lock();
        using var stub = new StubHandler(_ =>
        {
            lock (gate)
            {
                var (status, body) = answers.Dequeue();
                return StubReply.Json(body, status);
            }
        });
        var client = Client(stub);

        await client.UpdateBranchAsync(7, Repo, "abc123", Ct);
        Assert.Equal(
            HostingError.HeadChanged(),
            await Assert.ThrowsAsync<HostingError>(() => client.UpdateBranchAsync(7, Repo, "abc123", Ct)));
        Assert.Equal(
            HostingError.ValidationFailed("merge conflict between base and head"),
            await Assert.ThrowsAsync<HostingError>(() => client.UpdateBranchAsync(7, Repo, "abc123", Ct)));
        var request = stub.Requests[0];
        Assert.Equal("PUT", request.Method);
        Assert.Equal("/repos/octo/hello/pulls/7/update-branch", request.Path);
        AssertJson("""{"expected_head_sha": "abc123"}""", Body(request));
    }

    // Head branch: exists by git/ref (404 is gone), delete by DELETE git/refs (a 422 is an error), restore by POST
    // git/refs at the sha; a branch with a dot segment is refused unsent.
    [Fact]
    public async Task TheHeadBranchCalls()
    {
        using var stub = new StubHandler(request => (request.Method, request.Path) switch
        {
            ("GET", "/repos/octo/hello/git/ref/heads/feature/x") =>
                StubReply.Json("""{"ref": "refs/heads/feature/x", "object": {"sha": "abc"}}"""),
            ("GET", _) => StubReply.Json("""{"message": "Not Found"}""", 404),
            ("DELETE", "/repos/octo/hello/git/refs/heads/main") =>
                StubReply.Json("""{"message": "Cannot delete the default branch"}""", 422),
            ("DELETE", _) => StubReply.Json("", 204),
            _ => StubReply.Json("""{"ref": "refs/heads/feature/x"}""", 201),
        });
        var client = Client(stub);

        Assert.True(await client.HeadBranchExistsAsync("feature/x", Repo, Ct));
        Assert.False(await client.HeadBranchExistsAsync("gone", Repo, Ct));
        await client.DeleteHeadBranchAsync("feature/x", Repo, Ct);
        await Assert.ThrowsAsync<HostingError>(() => client.DeleteHeadBranchAsync("main", Repo, Ct));
        await client.RestoreHeadBranchAsync("feature/x", "abc", Repo, Ct);

        var requests = stub.Requests;
        Assert.Equal(["GET", "GET", "DELETE", "DELETE", "POST"], requests.Select(request => request.Method));
        Assert.Equal("/repos/octo/hello/git/refs/heads/feature/x", requests[2].Path);
        Assert.Equal("/repos/octo/hello/git/refs", requests[4].Path);
        AssertJson("""{"ref": "refs/heads/feature/x", "sha": "abc"}""", Body(requests[4]));
        foreach (var branch in new[] { "a/../b", "..", "a/./b", "a//b", "" })
            await Assert.ThrowsAsync<HostingError>(() => client.DeleteHeadBranchAsync(branch, Repo, Ct));
        await Assert.ThrowsAsync<HostingError>(() => client.RestoreHeadBranchAsync("../x", "abc", Repo, Ct));
        Assert.Equal(5, stub.Requests.Count);
    }

    // The single pull request carries who merged it, its merge commit, the viewer's push permission and its
    // milestone.
    [Fact]
    public async Task TheSinglePullRequestCarriesItsExtras()
    {
        using var stub = new StubHandler(_ => StubReply.Json("""
            {"id": 1, "number": 7, "title": "T", "state": "closed", "html_url": "https://github.com/octo/hello/pull/7",
             "head": {"ref": "f", "sha": "h", "label": "octo:f"},
             "base": {"ref": "main", "sha": "b", "label": "octo:main", "repo": {"permissions": {"push": true}}},
             "merged_at": "2026-11-01T10:00:00Z", "merged_by": {"id": 7, "login": "octo"},
             "merge_commit_sha": "m123", "milestone": {"title": "1.0", "due_on": "2026-12-01T08:00:00Z"}}
            """));

        var pull = await Client(stub).PullRequestAsync(7, Repo, Ct);

        Assert.Equal("octo", pull.MergedBy?.Login);
        Assert.Equal("m123", pull.MergeCommitSHA);
        Assert.True(pull.ViewerCanPush);
        Assert.Equal(new HostedMilestone("1.0", "2026-12-01T08:00:00Z"), pull.Milestone);
    }

    // Without permissions nested in the pull request's base repository, the push right comes from the repository.
    [Fact]
    public async Task PullRequestPushFromRepository()
    {
        using var stub = new StubHandler(request => request.Path == "/repos/octo/push-fallback"
            ? StubReply.Json("""{"full_name": "octo/push-fallback", "permissions": {"push": true}}""")
            : StubReply.Json("""
                {"id": 1, "number": 7, "title": "T", "state": "closed", "html_url": "https://github.com/octo/x/pull/7",
                 "head": {"ref": "f", "sha": "h", "label": "octo:f"},
                 "base": {"ref": "main", "sha": "b", "label": "octo:main", "repo": {"full_name": "octo/push-fallback"}}}
                """));

        var pull = await Client(stub).PullRequestAsync(7, new HostedRepository("github.com", "octo", "push-fallback"), Ct);

        Assert.True(pull.ViewerCanPush == true && pull.ViewerCanEditDescription == true);
        Assert.Equal(
            ["/repos/octo/push-fallback/pulls/7", "/repos/octo/push-fallback"], stub.Requests.Select(request => request.Path));
    }

    // Revert: the pull request's node id, then GraphQL revertPullRequest on it (values in variables), answering the new
    // number. (Called through IHostingProvider, so the client's method is the one the interface reaches.)
    [Fact]
    public async Task RevertPullRequest()
    {
        using var stub = new StubHandler(request =>
            GraphQL(request).Query.Contains("PullRequestNodeID", StringComparison.Ordinal)
            ? StubReply.Json("""{"data": {"repository": {"pullRequest": {"id": "PR_n7"}}}}""")
            : StubReply.Json("""{"data": {"revertPullRequest": {"revertPullRequest": {"number": 9}}}}"""));
        IHostingProvider provider = Client(stub);

        var created = await provider.RevertPullRequestAsync(7, Repo, Ct);

        Assert.Equal(9, created);
        Assert.All(stub.Requests, request => Assert.Equal("/graphql", request.Path));
        Assert.Equal(2, stub.Requests.Count);
        var (query, variables, _) = GraphQL(stub.Requests[^1]);
        Assert.Contains("revertPullRequest(input: $input)", query, StringComparison.Ordinal);
        AssertJson("""{"input": {"pullRequestId": "PR_n7"}}""", variables);
    }

    // Remote URLs

    public static TheoryData<string, string, string, string> ResolvingUrls => new()
    {
        { "git@ghe.example.com:Team/app.git", "ghe.example.com", "Team", "app" },
        { "org-1@GHE.Example.com:/team/my.repo", "ghe.example.com", "team", "my.repo" },
        { "https://github.com/octo/hello.git", "github.com", "octo", "hello" },
        { "https://user@ghe.example.com:8443/team/app/", "ghe.example.com:8443", "team", "app" },
        { "ssh://git@ghe.example.com:2222/team/app.git", "ghe.example.com", "team", "app" },
    };

    // Remote URLs resolve to host/owner/repo, Enterprise scp-style ones included, and the host's client talks to its
    // API base.
    [Theory]
    [MemberData(nameof(ResolvingUrls))]
    public void ARemoteUrlResolvesToItsRepositoryAndApiBase(string url, string host, string owner, string name)
    {
        Assert.Equal(new HostedRepository(host, owner, name), GitHubClient.RepositoryFromRemoteUrl(url));
        var client = new GitHubClient(host, null);
        Assert.Equal(new Uri(host == "github.com" ? "https://api.github.com" : $"https://{host}/api/v3"), client.ApiBase);
        Assert.Equal(host, client.Host);
    }

    public static TheoryData<string> OtherUrls =>
    [
        "https://github.com/octo", "https://gitlab.com/group/sub/repo.git", "/srv/repo:x", "../repo",
        "git@host:owner/repo/extra", "https://*.example.com/o/r", "file:///tmp/o/r", "git@ho st:o/r",
        "http://github.com/o/r", "git@-oops:o/r",
    ];

    // URLs that are not host/owner/repo, or whose host could widen a config key, resolve to nothing.
    [Theory]
    [MemberData(nameof(OtherUrls))]
    public void OtherUrlsResolveToNothing(string url) => Assert.Null(GitHubClient.RepositoryFromRemoteUrl(url));

    // Web URLs

    // Web URLs keep GitHub's layout on the client's host.
    [Fact]
    public void WebUrlsKeepGitHubsLayout()
    {
        var client = new GitHubClient("github.com", null);
        var repo = new HostedRepository("github.com", "octo", "hello.world");
        const string Sha = "0123456789abcdef0123456789ABCDEF01234567";
        (HostedWebTarget Target, string Url)[] expected =
        [
            (new HostedWebTarget.Repository(), "https://github.com/octo/hello.world"),
            (new HostedWebTarget.Branch("main"), "https://github.com/octo/hello.world/tree/main"),
            (new HostedWebTarget.Branch("feature/a-b_c.d"), "https://github.com/octo/hello.world/tree/feature/a-b_c.d"),
            (new HostedWebTarget.Branch("my fix#2"), "https://github.com/octo/hello.world/tree/my%20fix%232"),
            (new HostedWebTarget.Commit(Sha), $"https://github.com/octo/hello.world/commit/{Sha}"),
            (new HostedWebTarget.PullRequest(12), "https://github.com/octo/hello.world/pull/12"),
            (new HostedWebTarget.Issue(7), "https://github.com/octo/hello.world/issues/7"),
        ];
        foreach (var (target, url) in expected)
            Assert.Equal(url, client.WebURL(target, repo)?.AbsoluteUri);
        var enterprise = new GitHubClient("GHE.example.com:8443", null);
        Assert.Equal(
            "https://ghe.example.com:8443/team/app/pull/3",
            enterprise.WebURL(new HostedWebTarget.PullRequest(3), new HostedRepository("ghe.example.com:8443", "team", "app"))
                ?.AbsoluteUri);
    }

    // No web URL for another host, a dot segment or a sha that is not hex.
    [Fact]
    public void NoWebUrlForAnotherHostADotSegmentOrABadSha()
    {
        var client = new GitHubClient("github.com", null);
        Assert.Null(client.WebURL(new HostedWebTarget.Repository(), new HostedRepository("evil.example", "octo", "hello")));
        Assert.Null(client.WebURL(new HostedWebTarget.Repository(), new HostedRepository("github.com", "octo", "..")));
        Assert.Null(client.WebURL(new HostedWebTarget.Repository(), new HostedRepository("github.com", ".", "x")));
        Assert.Null(client.WebURL(new HostedWebTarget.Repository(), new HostedRepository("github.com", ["a", "..", "x"])));
        foreach (var branch in new[] { "..", "../../evil", "a/../b", "a/./b", "a//b", "" })
            Assert.Null(client.WebURL(new HostedWebTarget.Branch(branch), Repo));
        foreach (var sha in new[] { "", "xyz", "abc/def", "../abc", "０１" })
            Assert.Null(client.WebURL(new HostedWebTarget.Commit(sha), Repo));
    }
}

/// <summary>The GitHub client rows that read or drop HostingCache.Shared entries (a client with an account key): in
/// the cache collection, which runs alone.</summary>
[Collection(HostingCacheTests.Collection)]
public sealed class GitHubClientCacheTests
{
    private static readonly HostedRepository Repo = new("github.com", "octo", "hello");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StubReply? Routes(StubRequest request) => (request.Method, request.Path) switch
    {
        ("GET", "/repos/octo/hello/labels") => StubReply.Json("""[{"name": "bug", "color": "ffffff"}]"""),
        ("GET", "/repos/octo/hello/assignees") => StubReply.Json("""[{"id": 1, "login": "octo"}]"""),
        ("GET", "/repos/octo/hello/collaborators") => StubReply.Json("""[{"id": 1, "login": "octo"}]"""),
        ("POST", "/repos/octo/hello/issues/7/labels") => StubReply.Json("""[{"name": "new", "color": "ffffff"}]"""),
        ("POST", "/repos/octo/hello/issues/7/assignees") => StubReply.Json(GitHubClientTests.PullJson(7), 201),
        _ => null,
    };

    private static int Reads(StubHandler stub, string path) =>
        stub.Requests.Count(request => request.Method == "GET" && request.Path == path);

    // A repository-wide list is read once per account until the client's own write to it drops it: adding a label
    // drops the labels (an unknown name makes a new one), adding an assignee drops both user lists.
    [Fact]
    public async Task AClientWriteDropsTheRepositoryWideListItChanges()
    {
        using var stub = new StubHandler(Routes);
        var client = new GitHubClient(
            "github.com", GitHubClientTests.Token, stub.Client,
            new HostingCacheKey(Guid.NewGuid(), new HostingAccount(HostingKind.GitHub, "github.com", "octo")));

        _ = await client.LabelsAsync(Repo, Ct);
        _ = await client.LabelsAsync(Repo, Ct);
        _ = await client.AssignableUsersAsync(Repo, Ct);
        _ = await client.CollaboratorsAsync(Repo, Ct);
        Assert.Equal(1, Reads(stub, "/repos/octo/hello/labels"));

        await client.AddLabelsAsync(["new"], new HostedItem.Issue(7), Repo, Ct);
        _ = await client.LabelsAsync(Repo, Ct);
        _ = await client.AssignableUsersAsync(Repo, Ct);
        Assert.Equal(2, Reads(stub, "/repos/octo/hello/labels"));
        Assert.Equal(1, Reads(stub, "/repos/octo/hello/assignees"));

        await client.AddAssigneesAsync([new HostedUser(1, "octo")], new HostedItem.Issue(7), Repo, Ct);
        _ = await client.AssignableUsersAsync(Repo, Ct);
        _ = await client.CollaboratorsAsync(Repo, Ct);
        _ = await client.LabelsAsync(Repo, Ct);
        Assert.Equal(2, Reads(stub, "/repos/octo/hello/assignees"));
        Assert.Equal(2, Reads(stub, "/repos/octo/hello/collaborators"));
        Assert.Equal(2, Reads(stub, "/repos/octo/hello/labels"));
        Assert.Empty(stub.Unmatched);
    }

    // A failed write drops the list too: the host may have made the label before it failed.
    [Fact]
    public async Task AFailedWriteDropsTheListToo()
    {
        using var stub = new StubHandler(request => request.Method == "POST"
            ? StubReply.Json("""{"message": "boom"}""", 500)
            : Routes(request));
        var client = new GitHubClient(
            "github.com", GitHubClientTests.Token, stub.Client,
            new HostingCacheKey(Guid.NewGuid(), new HostingAccount(HostingKind.GitHub, "github.com", "octo")));

        _ = await client.LabelsAsync(Repo, Ct);
        await Assert.ThrowsAsync<HostingError>(
            () => client.AddLabelsAsync(["new"], new HostedItem.Issue(7), Repo, Ct));
        _ = await client.LabelsAsync(Repo, Ct);

        Assert.Equal(2, Reads(stub, "/repos/octo/hello/labels"));
    }
}
