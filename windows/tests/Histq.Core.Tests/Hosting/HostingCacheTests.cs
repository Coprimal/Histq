// The host cache: a load with an account's cache key asks a GET again with the `ETag` it read, and a 304 gives back the
// body and paging headers read then; repository-wide lists are kept for 5 minutes until a write drops them. Entries
// never cross accounts, a load without a key keeps nothing, and the key holds no token.
// Ported from HostingCacheTests.swift at 76522de, over HostingHttp, HostingCache and ListReader until phase 4's clients,
// plus Windows rows for the store's limits (on a private HostingCache, so they never evict the shared one's entries)
// and for InFlightLoads (no Mac test file of its own). Served by StubHandler (every GET's 200 has a weak `ETag`; its 304
// has no body or paging headers), no network. Not ported: the 5-minute lifetime (no clock seam).
//
// HostingCache.Shared is process-wide and counts its drops (a read that ran across a drop is not kept), so every row
// that uses it, and the rows that set HostingHttp.RequestObserver, run in one collection that runs alone.
using System.Text.Json;

namespace Histq.Core.Tests;

[CollectionDefinition(HostingCacheTests.Collection, DisableParallelization = true)]
public sealed class HostingCacheCollection
{
}

[Collection(HostingCacheTests.Collection)]
public sealed class HostingCacheTests
{
    internal const string Collection = "HostingCache";

    private static readonly HostedRepository Repository = new("github.com", "octo", "hello");
    private const string Date = "2026-11-01T10:00:00Z";
    private const string PullPath = "/repos/octo/hello/pulls/7";
    private const string LabelsPath = "/repos/octo/hello/labels";

    /// <summary>A fresh account key (the cache is process-wide): login <paramref name="login"/> on GitHub.</summary>
    private static HostingCacheKey Key(string login = "octo", Guid? profileId = null) =>
        new(profileId ?? Guid.NewGuid(), new HostingAccount(HostingKind.GitHub, "github.com", login));

    /// <summary>PR #7 titled <paramref name="title"/>.</summary>
    private static string Pull(string title) => $$"""
        {"id": 7, "number": 7, "title": "{{title}}", "state": "open", "draft": false, "merged": false,
         "html_url": "https://github.com/octo/hello/pull/7", "user": {"id": 1, "login": "octo"},
         "head": {"label": "octo:feature", "ref": "feature", "sha": "1111"},
         "base": {"label": "octo:main", "ref": "main", "sha": "2222"}, "body": "Hi", "created_at": "{{Date}}",
         "labels": []}
        """;

    /// <summary>GitHub's PR #7 (titled after the token that asks), its labels and the repository's push right.</summary>
    private static StubReply? Routes(StubRequest request) => (request.Method, request.Path) switch
    {
        ("GET", PullPath) => StubReply.Json(Pull(request.Header("Authorization") == "Bearer token-b" ? "B" : "A")),
        ("GET", LabelsPath) => StubReply.Json("""[{"name": "bug", "color": "ffffff"}]"""),
        // The push right the pull request does not nest (GitHubClient.PullRequestAsync).
        ("GET", "/repos/octo/hello") => StubReply.Json("""{"permissions": {"push": true}}"""),
        ("POST", "/repos/octo/hello/issues/7/labels") => StubReply.Json("""[{"name": "new", "color": "ffffff"}]"""),
        _ => null,
    };

    private static async Task<HostingResponse> Send(
        StubHandler stub, HttpMethod method, string path, string token, HostingCacheKey? key)
    {
        using var request = new HttpRequestMessage(method, $"https://api.github.com{path}");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github.full+json");
        if (method != HttpMethod.Get)
            request.Content = new StringContent("""{"labels": ["new"]}""");
        var answer = await HostingHttp.LoadAsync(
            request, stub.Client, cacheKey: key, cancellationToken: TestContext.Current.CancellationToken);
        return answer.StatusCode is >= 200 and < 300 ? answer : throw HostingHttp.Error(answer);
    }

    /// <summary>PR #7's title as <paramref name="token"/> reads it.</summary>
    private static async Task<string> PullTitle(StubHandler stub, string token, HostingCacheKey? key)
    {
        var answer = await Send(stub, HttpMethod.Get, PullPath, token, key);
        using var json = JsonDocument.Parse(answer.Body);
        Assert.Equal(7, json.RootElement.GetProperty("number").GetInt32());
        return json.RootElement.GetProperty("title").GetString()!;
    }

    /// <summary>The repository's labels as <paramref name="key"/>'s account reads them: a repository-wide list.</summary>
    private static Task<List<HostedLabel>> Labels(StubHandler stub, string token, HostingCacheKey? key) =>
        HostingCache.Shared.ListAsync(key, "labels", Repository, async () =>
            HostingHttp.Decode<List<HostedLabel>>((await Send(stub, HttpMethod.Get, LabelsPath, token, key)).Body));

    /// <summary>The statuses of the GETs of <paramref name="path"/> so far, and whether each asked with
    /// <c>If-None-Match</c>.</summary>
    private static List<(int? Status, bool Conditional)> Reads(StubHandler stub, string path) =>
        [.. stub.Requests.Where(request => request.Method == "GET" && request.Path == path)
            .Select(request => (request.Status, request.Header("If-None-Match") is not null))];

    // Security

    [Fact]
    public async Task TwoAccountsReadingOneUrlKeepTwoEntriesNeitherSendsNorGetsTheOthers()
    {
        using var stub = new StubHandler(Routes, etags: true);
        var a = Key("a");
        var b = Key("b");

        Assert.Equal("A", await PullTitle(stub, "token-a", a));
        Assert.Equal("B", await PullTitle(stub, "token-b", b));
        Assert.Equal("A", await PullTitle(stub, "token-a", a));
        Assert.Equal("B", await PullTitle(stub, "token-b", b));
        var reads = Reads(stub, PullPath);
        Assert.Equal([false, false, true, true], reads.Select(read => read.Conditional)); // B's first read asks without A's ETag
        Assert.Equal([200, 200, 304, 304], reads.Select(read => read.Status));

        _ = await Labels(stub, "token-a", a);
        _ = await Labels(stub, "token-b", b);
        Assert.Equal(2, Reads(stub, LabelsPath).Count); // B reads its own labels
        Assert.Empty(stub.Unmatched);
    }

    [Fact]
    public async Task ALoadWithoutACacheKeyNeverAsksWithAnETagAndKeepsNoList()
    {
        using var stub = new StubHandler(Routes, etags: true);
        for (var round = 0; round < 2; round++)
        {
            _ = await PullTitle(stub, "token-a", null);
            _ = await Labels(stub, "token-a", null);
        }

        var reads = Reads(stub, PullPath).Concat(Reads(stub, LabelsPath)).ToList();
        Assert.Equal(4, reads.Count);
        Assert.All(reads, read => Assert.Equal((200, false), read));
    }

    [Fact]
    public async Task TheKeyIsTheAccountNotItsTokenARenewedTokenReadsTheSameEntries()
    {
        using var stub = new StubHandler(Routes, etags: true);
        var profileId = Guid.NewGuid();
        var before = Key(profileId: profileId);
        var renewed = Key(profileId: profileId);
        Assert.Equal(before, renewed);
        Assert.Equal(before.GetHashCode(), renewed.GetHashCode());

        _ = await PullTitle(stub, "token-a", before);
        Assert.Equal("A", await PullTitle(stub, "token-a2", renewed));
        Assert.Equal([false, true], Reads(stub, PullPath).Select(read => read.Conditional));
    }

    public static TheoryData<string> OtherAccounts => new() { "profile", "kind", "host", "basePath", "login" };

    [Theory]
    [MemberData(nameof(OtherAccounts))]
    public void AKeyDiffersByEveryPartOfTheAccount(string part)
    {
        var profileId = Guid.NewGuid();
        var account = new HostingAccount(HostingKind.GitHub, "github.com", "octo");
        var key = new HostingCacheKey(profileId, account);
        var other = part switch
        {
            "profile" => new HostingCacheKey(Guid.NewGuid(), account),
            "kind" => new HostingCacheKey(profileId, account with { Kind = HostingKind.GitLab }),
            "host" => new HostingCacheKey(profileId, account with { Host = "ghe.example.com" }),
            "basePath" => new HostingCacheKey(profileId, account with { BasePath = "/api" }),
            _ => new HostingCacheKey(profileId, account with { Login = "other" }),
        };
        Assert.NotEqual(key, other);
        Assert.Equal(key, new HostingCacheKey(profileId, account with { Host = "GitHub.COM", GitUsername = "x" }));
    }

    // Contract

    [Fact]
    public async Task A304GivesBackTheBodyReadBefore()
    {
        using var stub = new StubHandler(Routes, etags: true);
        var key = Key();
        var first = await Send(stub, HttpMethod.Get, PullPath, "token-a", key);
        var second = await Send(stub, HttpMethod.Get, PullPath, "token-a", key);

        Assert.Equal([200, 304], Reads(stub, PullPath).Select(read => read.Status));
        Assert.Equal(200, second.StatusCode);
        Assert.Equal(first.Body, second.Body);
        Assert.Equal(StubHandler.ETag(first.Body), stub.Requests[^1].Header("If-None-Match"));
    }

    [Fact]
    public async Task AWriteIsNeverAskedWithAnETagNorKept()
    {
        using var stub = new StubHandler(
            request => StubReply.Json("[]", headers: new Dictionary<string, string> { ["ETag"] = "W/\"w\"" }));
        var key = Key();
        for (var round = 0; round < 2; round++)
            _ = await Send(stub, HttpMethod.Post, "/repos/octo/hello/issues/7/labels", "token-a", key);

        Assert.All(stub.Requests, request => Assert.Null(request.Header("If-None-Match")));
    }

    /// <summary>A host's 3-page commit list (2 commits a page, 6 in all).</summary>
    private static StubReply? Commits(string name, StubRequest request)
    {
        var github = name == "github";
        var path = github
            ? "/repos/octo/hello/pulls/7/commits"
            : "/api/v4/projects/octo%2Fhello/merge_requests/7/commits";
        if (request.Method != "GET" || request.Path != path)
            return null;
        var page = int.TryParse(request.Query("page"), out var number) ? number : 1;
        var items = string.Join(", ", Enumerable.Range(page * 2 - 1, 2).Select(index => $$"""{"sha": "c{{index}}"}"""));
        var headers = new Dictionary<string, string>();
        if (github)
        {
            var links = new List<string>();
            if (page < 3)
                links.Add($"<{request.Link(page + 1)}>; rel=\"next\"");
            links.Add($"<{request.Link(3)}>; rel=\"last\"");
            headers["Link"] = string.Join(", ", links);
        }
        else
        {
            headers["X-Next-Page"] = page < 3 ? $"{page + 1}" : "";
            headers["X-Total-Pages"] = "3";
        }

        return StubReply.Json($"[{items}]", headers: headers);
    }

    public static TheoryData<string> Hosts => new() { "github", "gitlab" };

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task AThreePageListReadTwiceEveryPageA304TheSecondTimeGivesAllItsItemsBothTimes(string name)
    {
        using var stub = new StubHandler(request => Commits(name, request), etags: true);
        var key = Key();
        var host = name == "github"
            ? (Url: "https://api.github.com/repos/octo/hello/pulls/7/commits", Base: "https://api.github.com/", Style: ListReader.Style.GitHub)
            : (Url: "https://git.example.com/api/v4/projects/octo%2Fhello/merge_requests/7/commits",
                Base: "https://git.example.com/api/v4", Style: ListReader.Style.GitLab);

        async Task<string[]> Read()
        {
            var answers = await ListReader.ReadAsync(
                stub.Client, new Uri(host.Url), new Uri(host.Base), host.Style, token: "token-a", cache: key,
                cancellationToken: TestContext.Current.CancellationToken);
            return [.. answers.SelectMany(answer => JsonDocument.Parse(answer.Body).RootElement.EnumerateArray()
                .Select(item => item.GetProperty("sha").GetString()!))];
        }

        var first = await Read();
        var second = await Read();

        Assert.Equal(["c1", "c2", "c3", "c4", "c5", "c6"], first.Order(StringComparer.Ordinal));
        Assert.Equal(first, second);
        // The second read's pages 2 and 3 come from page 1's rebuilt paging headers.
        Assert.Equal([200, 200, 200, 304, 304, 304], stub.Requests.Select(request => request.Status));
        Assert.Empty(stub.Unmatched);
    }

    // A repository-wide list is read once until it is forgotten (what a write does: the client rows in
    // GitHubClientCacheTests drop it through a real client write).
    [Fact]
    public async Task ARepositoryWideListIsReadOnceUntilItIsForgotten()
    {
        using var stub = new StubHandler(Routes, etags: true);
        var key = Key();
        _ = await Labels(stub, "token-a", key);
        _ = await Labels(stub, "token-a", key);
        Assert.Single(Reads(stub, LabelsPath));

        HostingCache.Shared.Forget(["labels"], key, Repository);
        _ = await Labels(stub, "token-a", key);
        Assert.Equal(2, Reads(stub, LabelsPath).Count);
    }

    [Fact]
    public async Task AListReadThatRanAcrossADropIsNotKept()
    {
        var key = Key();
        var gate = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = HostingCache.Shared.ListAsync(key, "labels", Repository, () => gate.Task);
        HostingCache.Shared.Forget(["labels"], key, Repository);
        gate.SetResult(["old"]);
        Assert.Equal(["old"], await reading);

        var reads = 0;
        var again = await HostingCache.Shared.ListAsync(key, "labels", Repository, () =>
        {
            reads++;
            return Task.FromResult<string[]>(["new"]);
        });
        Assert.Equal(["new"], again);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task AFailedListReadIsNotKept()
    {
        var key = Key();
        await Assert.ThrowsAsync<HostingError>(() => HostingCache.Shared.ListAsync<string[]>(
            key, "labels", Repository, () => throw HostingError.NotFound()));
        Assert.Equal(["x"], await HostingCache.Shared.ListAsync(key, "labels", Repository, () => Task.FromResult<string[]>(["x"])));
    }

    [Fact]
    public async Task ForgetDropsOnlyTheNamedListsOfThatAccountAndRepository()
    {
        var key = Key();
        var reads = 0;
        Task<string[]> Read()
        {
            reads++;
            return Task.FromResult<string[]>(["bug"]);
        }

        _ = await HostingCache.Shared.ListAsync(key, "labels", Repository, Read);
        HostingCache.Shared.Forget(["users", "repository"], key, Repository);
        HostingCache.Shared.Forget(["labels"], Key(), Repository);
        HostingCache.Shared.Forget(["labels"], key, new HostedRepository("github.com", "octo", "other"));
        HostingCache.Shared.Forget(["labels"], null, Repository);
        _ = await HostingCache.Shared.ListAsync(key, "labels", Repository, Read);
        Assert.Equal(1, reads);

        // The same repository named by its host and path segments, each compared exactly.
        _ = await HostingCache.Shared.ListAsync(key, "labels", "github.com", ["octo", "hello"], Read);
        Assert.Equal(1, reads);
        _ = await HostingCache.Shared.ListAsync(key, "labels", "GitHub.com", ["octo", "hello"], Read);
        Assert.Equal(2, reads);

        HostingCache.Shared.Forget(["users", "labels"], key, Repository);
        _ = await HostingCache.Shared.ListAsync(key, "labels", Repository, Read);
        Assert.Equal(3, reads);
    }

    // The store's limits, on a private HostingCache.

    private static HttpRequestMessage Get(string path, string? accept = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com{path}");
        if (accept is not null)
            request.Headers.TryAddWithoutValidation("Accept", accept);
        return request;
    }

    private static HostingResponse Answer(int status, byte[] body, params (string Name, string Value)[] headers) =>
        new(new Uri("https://api.github.com/x"), status, body,
            headers.ToDictionary(header => header.Name, header => header.Value, StringComparer.OrdinalIgnoreCase));

    [Fact]
    public void OnlyA200GetWithAnETagIsKept()
    {
        var cache = new HostingCache();
        var key = Key();
        byte[] body = [1, 2, 3];
        using var post = new HttpRequestMessage(HttpMethod.Post, "https://api.github.com/a");
        cache.Answer(Answer(200, body, ("ETag", "W/\"1\"")), null, post, key);
        Assert.Null(cache.Stored(post, key));

        using var notFound = Get("/b");
        cache.Answer(Answer(404, body, ("ETag", "W/\"1\"")), null, notFound, key);
        Assert.Null(cache.Stored(notFound, key));

        using var untagged = Get("/c");
        cache.Answer(Answer(200, body), null, untagged, key);
        Assert.Null(cache.Stored(untagged, key));

        using var tagged = Get("/d");
        cache.Answer(Answer(200, body, ("ETag", "W/\"1\"")), null, tagged, key);
        var stored = cache.Stored(tagged, key);
        Assert.NotNull(stored);
        Assert.Equal("W/\"1\"", stored.ETag);
        Assert.Equal(body, stored.Body);
        Assert.Null(cache.Stored(tagged, Key())); // another account
    }

    [Fact]
    public void TheAcceptHeaderIsPartOfTheEntry()
    {
        var cache = new HostingCache();
        var key = Key();
        using var full = Get("/a", "application/vnd.github.full+json");
        cache.Answer(Answer(200, [1], ("ETag", "W/\"1\"")), null, full, key);

        using var same = Get("/a", "application/vnd.github.full+json");
        using var diff = Get("/a", "application/vnd.github.diff");
        using var none = Get("/a");
        Assert.NotNull(cache.Stored(same, key));
        Assert.Null(cache.Stored(diff, key));
        Assert.Null(cache.Stored(none, key));
    }

    [Fact]
    public void A304IsRebuiltWithOnlyThePagingHeadersAndAnUnasked304PassesAsIs()
    {
        var cache = new HostingCache();
        var key = Key();
        using var request = Get("/a");
        cache.Answer(
            Answer(200, [7], ("ETag", "W/\"1\""), ("Link", "<x>; rel=\"next\""), ("X-Total-Pages", "3"),
                ("X-Next-Page", "2"), ("Content-Type", "application/json"), ("Set-Cookie", "s=1")),
            null, request, key);
        var stored = cache.Stored(request, key);
        Assert.NotNull(stored);

        var rebuilt = cache.Answer(Answer(304, []), stored, request, key);
        Assert.Equal(200, rebuilt.StatusCode);
        Assert.Equal(new byte[] { 7 }, rebuilt.Body);
        Assert.Equal(request.RequestUri, rebuilt.Url);
        Assert.Equal(["Link", "X-Next-Page", "X-Total-Pages"], rebuilt.Headers.Keys.Order(StringComparer.Ordinal));

        var unasked = Answer(304, []);
        Assert.Same(unasked, cache.Answer(unasked, null, request, key));
    }

    [Fact]
    public void ABodyOverTheLargestIsNotKept()
    {
        var cache = new HostingCache();
        var key = Key();
        using var large = Get("/large");
        cache.Answer(Answer(200, new byte[HostingCache.LargestBody + 1], ("ETag", "W/\"1\"")), null, large, key);
        Assert.Null(cache.Stored(large, key));

        using var largest = Get("/largest");
        cache.Answer(Answer(200, new byte[HostingCache.LargestBody], ("ETag", "W/\"1\"")), null, largest, key);
        Assert.NotNull(cache.Stored(largest, key));
    }

    [Fact]
    public void TheByteBudgetDropsTheLeastRecentlyUsedFirst()
    {
        var cache = new HostingCache();
        var key = Key();
        var body = new byte[HostingCache.LargestBody]; // one array for every entry: the store counts, never copies
        const int Fit = HostingCache.ByteBudget / HostingCache.LargestBody;
        var requests = Enumerable.Range(0, Fit + 1).Select(index => Get($"/e{index}")).ToList();
        try
        {
            // Storing one URL again replaces its bytes, never adds them.
            cache.Answer(Answer(200, body, ("ETag", "W/\"0\"")), null, requests[0], key);
            cache.Answer(Answer(200, body, ("ETag", "W/\"0b\"")), null, requests[0], key);
            for (var index = 1; index < Fit; index++)
                cache.Answer(Answer(200, body, ("ETag", "W/\"x\"")), null, requests[index], key);
            Assert.All(requests.Take(Fit), request => Assert.NotNull(cache.Stored(request, key)));

            Assert.NotNull(cache.Stored(requests[0], key)); // now the most recently used
            cache.Answer(Answer(200, body, ("ETag", "W/\"x\"")), null, requests[Fit], key);

            Assert.Null(cache.Stored(requests[1], key));
            Assert.All(requests.Skip(2), request => Assert.NotNull(cache.Stored(request, key)));
            Assert.Equal("W/\"0b\"", cache.Stored(requests[0], key)?.ETag);
        }
        finally
        {
            requests.ForEach(request => request.Dispose());
        }
    }
}

/// <summary>InFlightLoads: one running read per key, shared while it runs. Gated by TaskCompletionSource, never
/// timed.</summary>
public sealed class InFlightLoadsTests
{
    private const string Pull = "/repos/octo/hello/pulls/7";

    private sealed class Reads
    {
        private int _count;

        public List<TaskCompletionSource<string>> Gates { get; } = [];

        public int Count => Volatile.Read(ref _count);

        public Func<Task<string>> Load()
        {
            var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Gates)
                Gates.Add(gate);
            return () =>
            {
                Interlocked.Increment(ref _count);
                return gate.Task;
            };
        }
    }

    [Fact]
    public async Task CallersWhileAReadRunsShareItAndAFinishedReadIsLeft()
    {
        var loads = new InFlightLoads<string>();
        var reads = new Reads();
        var first = reads.Load();
        var a = loads.SharedAsync(Pull, first);
        var b = loads.SharedAsync(Pull, reads.Load());
        Assert.Same(a, b);

        reads.Gates[0].SetResult("v1");
        Assert.Equal("v1", await a);
        Assert.Equal("v1", await b);
        Assert.Equal(1, reads.Count);

        var c = loads.SharedAsync(Pull, reads.Load());
        Assert.NotSame(a, c);
        reads.Gates[2].SetResult("v2");
        Assert.Equal("v2", await c);
        Assert.Equal(2, reads.Count);
    }

    [Fact]
    public async Task AFailureReachesEveryCallerAndIsNotKept()
    {
        var loads = new InFlightLoads<string>();
        var reads = new Reads();
        var a = loads.SharedAsync(Pull, reads.Load());
        var b = loads.SharedAsync(Pull, reads.Load());
        reads.Gates[0].SetException(HostingError.NotFound());

        Assert.Equal(HostingError.NotFound(), await Assert.ThrowsAsync<HostingError>(() => a));
        Assert.Equal(HostingError.NotFound(), await Assert.ThrowsAsync<HostingError>(() => b));

        var c = loads.SharedAsync(Pull, reads.Load());
        reads.Gates[2].SetResult("ok");
        Assert.Equal("ok", await c);
        Assert.Equal(2, reads.Count);
    }

    [Fact]
    public async Task AnotherKeyReadsOnItsOwn()
    {
        var loads = new InFlightLoads<string>();
        var reads = new Reads();
        var seven = loads.SharedAsync(Pull, reads.Load());
        var eight = loads.SharedAsync("/repos/octo/hello/pulls/8", reads.Load());
        Assert.NotSame(seven, eight);
        reads.Gates[0].SetResult("7");
        reads.Gates[1].SetResult("8");
        Assert.Equal(["7", "8"], await Task.WhenAll(seven, eight));
        Assert.Equal(2, reads.Count);
    }

    public static TheoryData<string, string, bool> Writes => new()
    {
        { Pull, "https://api.github.com/repos/octo/hello/pulls/7", true },
        { Pull, "https://api.github.com/repos/octo/hello/pulls/7/reviews/1/comments", true },
        { Pull, "https://api.github.com/repos/octo/hello/pulls/70", false },
        { Pull, "https://api.github.com/repos/octo/hello/pulls", false },
        { Pull, "https://api.github.com/repos/octo/hello/issues/7/comments", false },
        {
            "/api/v4/projects/octo%2Fhello/merge_requests/7",
            "https://git.example.com/api/v4/projects/octo%2Fhello/merge_requests/7/notes", true
        },
        {
            "/api/v4/projects/octo%2Fhello/merge_requests/7",
            "https://git.example.com/api/v4/projects/octo%2Fother/merge_requests/7/notes", false
        },
    };

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ForgetDropsTheReadOfTheWrittenPathOrAParentOfIt(string key, string written, bool drops)
    {
        var loads = new InFlightLoads<string>();
        var reads = new Reads();
        var before = loads.SharedAsync(key, reads.Load());
        loads.Forget(new Uri(written));
        var after = loads.SharedAsync(key, reads.Load());

        Assert.Equal(drops, !ReferenceEquals(before, after));
        foreach (var gate in reads.Gates)
            gate.TrySetResult("v");
        await Task.WhenAll(before, after);
    }

    [Fact]
    public async Task AForgottenReadThatFinishesNeverRemovesItsReplacement()
    {
        var loads = new InFlightLoads<string>();
        var reads = new Reads();
        var old = loads.SharedAsync(Pull, reads.Load());
        loads.Forget(new Uri($"https://api.github.com{Pull}/comments"));
        var fresh = loads.SharedAsync(Pull, reads.Load());

        reads.Gates[0].SetResult("old");
        Assert.Equal("old", await old);
        Assert.Same(fresh, loads.SharedAsync(Pull, reads.Load())); // still joined, not left with the old read

        reads.Gates[1].SetResult("fresh");
        Assert.Equal("fresh", await fresh);
        Assert.Equal(2, reads.Count);
    }

    [Fact]
    public async Task ForgetAllDropsEveryRead()
    {
        var loads = new InFlightLoads<string>();
        var reads = new Reads();
        var seven = loads.SharedAsync(Pull, reads.Load());
        var eight = loads.SharedAsync("/repos/octo/hello/pulls/8", reads.Load());
        loads.ForgetAll();

        Assert.NotSame(seven, loads.SharedAsync(Pull, reads.Load()));
        Assert.NotSame(eight, loads.SharedAsync("/repos/octo/hello/pulls/8", reads.Load()));
        foreach (var gate in reads.Gates)
            gate.TrySetResult("v");
        await seven;
        await eight;
    }
}
