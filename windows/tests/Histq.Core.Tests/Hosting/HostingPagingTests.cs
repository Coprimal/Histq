// Page-numbered lists: when page 1 tells the page count (GitHub `Link` `rel="last"`, GitLab `X-Total-Pages`), pages 2...
// load at most 4 at a time, in page order, within `maxPages`; without it they load one after another; a next link off
// the API host is refused, so the token never goes there. Ported from HostingPagingTests.swift at 76522de, with the
// pagination rows of GitHubClientTests.swift at 76522de. Served by StubHandler in held waves: each request's level is
// logical (step by step, no timing, no network).
//
// The Windows clients come in phase 4, so the lists here are read by ListReader, the Mac clients' `paginated` loop
// (GitHubClient.swift and GitLabClient.swift at 76522de) over HostingHttp; the client rows run again on the clients.
namespace Histq.Core.Tests;

/// <summary>
/// The list loop of the Mac GitHub and GitLab clients (<c>paginated(_:items:)</c>) over HostingHttp: follows
/// <c>Link: rel="next"</c> (GitLab: else <c>X-Next-Page</c>) up to <c>maxPages</c> pages, refuses a next URL off the
/// API base, and when page 1 tells the page count (GitHub <c>rel="last"</c>, GitLab <c>X-Total-Pages</c>) loads pages
/// 2... through <see cref="HostingHttp.LaterPagesAsync"/>. A non-2xx answer throws its <see cref="HostingHttp.Error"/>.
/// </summary>
internal static class ListReader
{
    internal enum Style
    {
        GitHub,
        GitLab,
    }

    internal static async Task<IReadOnlyList<HostingResponse>> ReadAsync(
        HttpClient client, Uri first, Uri apiBase, Style style, int maxPages = 10, string? token = null,
        IHostingAnswerCache? cache = null, CancellationToken cancellationToken = default)
    {
        var result = new List<HostingResponse>();
        Uri? next = first;
        var pages = 0;

        async Task<HostingResponse> LoadAsync(Uri url, CancellationToken token2)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (token is not null)
                request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
            var answer = await HostingHttp.LoadAsync(request, client, null, cache, token2);
            return answer.StatusCode is >= 200 and < 300 ? answer : throw HostingHttp.Error(answer);
        }

        void Add(HostingResponse answer, Uri url)
        {
            result.Add(answer);
            pages++;
            next = HostingHttp.NextLink(answer.Header("Link"))
                ?? (style == Style.GitLab ? NextPage(answer.Header("X-Next-Page"), url) : null);
            var onBase = next is null || (HostingHttp.IsSameOrigin(next, apiBase)
                && (style == Style.GitHub || HostingHttp.IsPath(next, apiBase.AbsolutePath)));
            if (!onBase)
                throw HostingError.InvalidResponse("a next-page link to another host");
        }

        while (next is { } url && pages < maxPages)
        {
            Add(await LoadAsync(url, cancellationToken), url);
            var answer = result[^1];
            if (pages != 1 || next is null)
                continue;
            var last = style == Style.GitHub
                ? HostingHttp.LastPage(answer.Header("Link"), apiBase)
                : int.TryParse(answer.Header("X-Total-Pages"), out var total) ? total : null;
            if (last is not { } count)
                continue;
            foreach (var later in await HostingHttp.LaterPagesAsync(url, Math.Min(count, maxPages), LoadAsync, cancellationToken))
                Add(later, url);
        }

        return result;
    }

    /// <summary><paramref name="url"/> with <c>page</c> set to <paramref name="header"/> when it is a page number
    /// (GitLab's <c>nextPage(_:of:)</c>).</summary>
    private static Uri? NextPage(string? header, Uri url) =>
        int.TryParse(header, out var page) && page > 0 ? HostingHttp.PageUrl(url, page) : null;
}

public sealed class HostingPagingTests
{
    private const string Token = "ghp_HistqFakeToken0123456789";

    /// <summary>A host's labels list: where it is, and the paging headers of page <c>page</c> of <c>count</c>.</summary>
    internal sealed record Host(string Name, string Url, string ApiBase, ListReader.Style Style)
    {
        public override string ToString() => Name;

        public IReadOnlyDictionary<string, string> Headers(StubRequest request, int page, int count, bool told)
        {
            if (Style == ListReader.Style.GitHub)
            {
                var links = new List<string>();
                if (page < count)
                    links.Add($"<{request.Link(page + 1)}>; rel=\"next\"");
                if (told)
                    links.Add($"<{request.Link(count)}>; rel=\"last\"");
                return new Dictionary<string, string> { ["Link"] = string.Join(", ", links) };
            }

            var headers = new Dictionary<string, string> { ["X-Next-Page"] = page < count ? $"{page + 1}" : "" };
            if (told)
                headers["X-Total-Pages"] = $"{count}";
            return headers;
        }
    }

    internal static readonly Host GitHub = new(
        "github", "https://api.github.com/repos/octo/hello/labels", "https://api.github.com/", ListReader.Style.GitHub);

    internal static readonly Host GitLab = new(
        "gitlab", "https://git.example.com/api/v4/projects/octo%2Fhello/labels", "https://git.example.com/api/v4",
        ListReader.Style.GitLab);

    public static TheoryData<string> Hosts => new() { "github", "gitlab" };

    private static Host Named(string name) => name == "github" ? GitHub : GitLab;

    /// <summary>The page a request asks for (1 without <c>page</c>).</summary>
    private static int PageOf(StubRequest request) => int.TryParse(request.Query("page"), out var page) ? page : 1;

    /// <summary>
    /// The labels read from a 6-page list (one label a page), and each request's page and level. The stub holds every
    /// request; <paramref name="waves"/> is how many requests must be in flight together before each wave is let go,
    /// so a wider wave than the reader may send would wait for a request that never comes and fail.
    /// </summary>
    private static async Task<(string[] Labels, int[] Pages, int[] Levels)> Read(
        Host host, bool told, int[] waves, int maxPages = 10)
    {
        const int Count = 6;
        using var stub = new StubHandler(
            request =>
            {
                if (request.Method != "GET" || request.Path != new Uri(host.Url).AbsolutePath)
                    return null;
                var page = PageOf(request);
                return StubReply.Json(
                    $$"""[{"name": "l{{page}}", "color": "ffffff"}]""", headers: host.Headers(request, page, Count, told));
            },
            hold: true);

        var reading = ListReader.ReadAsync(
            stub.Client, new Uri(host.Url), new Uri(host.ApiBase), host.Style, maxPages, Token,
            cancellationToken: TestContext.Current.CancellationToken);
        foreach (var wave in waves)
        {
            await stub.WaitForHeldAsync(wave);
            Assert.Equal(wave, stub.Held.Count);
            stub.Release();
        }

        var answers = await reading.WaitAsync(StubHandler.Patience, TestContext.Current.CancellationToken);
        Assert.Empty(stub.Unmatched);
        Assert.Empty(stub.Held);
        Assert.All(stub.Requests, request => Assert.Equal($"Bearer {Token}", request.Header("Authorization")));
        var labels = answers.SelectMany(answer => HostingHttp.Decode<List<HostedLabel>>(answer.Body)).Select(label => label.Name);
        var levels = stub.Requests.Zip(stub.Levels()).OrderBy(pair => PageOf(pair.First)).ToArray();
        return ([.. labels], [.. levels.Select(pair => PageOf(pair.First))], [.. levels.Select(pair => pair.Second)]);
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task APageNumberedListLoadsLaterPagesFourAtATimeInPageOrder(string name)
    {
        var host = Named(name);
        string[] all = ["l1", "l2", "l3", "l4", "l5", "l6"];

        var parallel = await Read(host, told: true, waves: [1, 4, 1]);
        Assert.Equal(all, parallel.Labels);
        Assert.Equal([1, 2, 3, 4, 5, 6], parallel.Pages);
        Assert.Equal([1, 2, 2, 2, 2, 3], parallel.Levels); // page 1, then pages 2-5 together, then page 6

        var capped = await Read(host, told: true, waves: [1, 2], maxPages: 3);
        Assert.Equal(["l1", "l2", "l3"], capped.Labels);
        Assert.Equal([1, 2, 3], capped.Pages);
        Assert.Equal([1, 2, 2], capped.Levels);

        var serial = await Read(host, told: false, waves: [1, 1, 1, 1, 1, 1]);
        Assert.Equal(all, serial.Labels);
        Assert.Equal([1, 2, 3, 4, 5, 6], serial.Pages);
        Assert.Equal([1, 2, 3, 4, 5, 6], serial.Levels);
    }

    // Without rel="last" (which would make page 2 a page number on the first URL), the next link itself is followed.
    [Fact]
    public async Task AListFollowsTheNextLinkWithTheTokenOnlyInTheAuthorizationHeader()
    {
        const string Page2 = "https://api.github.com/repositories/1/pulls?state=open&per_page=100&page=2";
        using var stub = new StubHandler(request => request.Query("page") == "2"
            ? StubReply.Json("""[{"name": "b"}]""")
            : StubReply.Json(
                """[{"name": "a"}]""",
                headers: new Dictionary<string, string> { ["Link"] = $"<{Page2}>; rel=\"next\"" }));

        var answers = await ListReader.ReadAsync(
            stub.Client, new Uri("https://api.github.com/repos/octo/hello/pulls?state=open&per_page=100"),
            new Uri("https://api.github.com/"), ListReader.Style.GitHub, token: Token,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, answers.Count);
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal("/repos/octo/hello/pulls", stub.Requests[0].Path);
        Assert.Equal("/repositories/1/pulls", stub.Requests[1].Path);
        Assert.Equal("2", stub.Requests[1].Query("page"));
        Assert.All(stub.Requests, request =>
        {
            Assert.Equal("api.github.com", request.Url.Host);
            Assert.Equal($"Bearer {Token}", request.Header("Authorization"));
            Assert.DoesNotContain(Token, request.Url.AbsoluteUri, StringComparison.Ordinal);
        });
    }

    public static TheoryData<string, string> OtherHostLinks => new()
    {
        { "github", "<https://evil.example/repos/octo/hello/pulls?page=2>; rel=\"next\"" },
        { "github", "<http://api.github.com/repos/octo/hello/pulls?page=2>; rel=\"next\"" },
        { "github", "<https://api.github.com:8443/repos/octo/hello/pulls?page=2>; rel=\"next\"" },
        { "github", "</repos/octo/hello/pulls?page=2>; rel=\"next\"" },
        { "gitlab", "<https://evil.example/api/v4/projects/octo%2Fhello/labels?page=2>; rel=\"next\"" },
        { "gitlab", "<https://git.example.com/login?page=2>; rel=\"next\"" },
    };

    [Theory]
    [MemberData(nameof(OtherHostLinks))]
    public async Task ANextLinkToAnotherHostIsRefusedSoTheTokenNeverGoesThere(string name, string link)
    {
        var host = Named(name);
        using var stub = new StubHandler(_ => StubReply.Json(
            """[{"name": "a"}]""", headers: new Dictionary<string, string> { ["Link"] = link }));

        var error = await Assert.ThrowsAsync<HostingError>(() => ListReader.ReadAsync(
            stub.Client, new Uri(host.Url), new Uri(host.ApiBase), host.Style, token: Token,
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(HostingError.InvalidResponse("a next-page link to another host"), error);
        var only = Assert.Single(stub.Requests);
        Assert.Equal(new Uri(host.Url), only.Url);
    }

    [Fact]
    public void ALastLinkOffTheOriginTellsNoPageCount()
    {
        var origin = new Uri("https://api.github.com/");
        Assert.Null(HostingHttp.LastPage("<https://evil.example/x?page=6>; rel=\"last\"", origin));
        Assert.Null(HostingHttp.LastPage("<http://api.github.com/x?page=6>; rel=\"last\"", origin));
        Assert.Null(HostingHttp.LastPage("<https://api.github.com:8443/x?page=6>; rel=\"last\"", origin));
        Assert.Null(HostingHttp.LastPage("</x?page=6>; rel=\"last\"", origin));
        Assert.Equal(6, HostingHttp.LastPage("<https://api.github.com/x?page=6>; rel=\"last\"", origin));
    }

    public static TheoryData<string?, string?> NextLinks => new()
    {
        { "<https://api.github.com/x?page=2>; rel=\"next\", <https://api.github.com/x?page=9>; rel=\"last\"", "https://api.github.com/x?page=2" },
        { "<https://api.github.com/x?page=9>; rel=\"last\", <https://api.github.com/x?page=2>; rel=\"next\"", "https://api.github.com/x?page=2" },
        { "<https://api.github.com/x?page=2>; rel=next", "https://api.github.com/x?page=2" },
        { "<https://api.github.com/x?page=2>; REL=\"prev next\"", "https://api.github.com/x?page=2" },
        { "<https://api.github.com/x?page=9>; rel=\"last\"", null },
        { "<https://api.github.com/x?page=2>; rel=\"nextpage\"", null },
        { "https://api.github.com/x?page=2; rel=\"next\"", null },
        { "", null },
        { null, null },
    };

    [Theory]
    [MemberData(nameof(NextLinks))]
    public void NextLinkReadsTheRelNextUrl(string? header, string? expected) =>
        Assert.Equal(expected, HostingHttp.NextLink(header)?.OriginalString);

    public static TheoryData<string, int?> LastPages => new()
    {
        { "<https://api.github.com/x?per_page=100&page=6>; rel=\"last\"", 6 },
        { "<https://api.github.com/x?page=0>; rel=\"last\"", null },
        { "<https://api.github.com/x?page=-2>; rel=\"last\"", null },
        { "<https://api.github.com/x?page=six>; rel=\"last\"", null },
        { "<https://api.github.com/x?per_page=100>; rel=\"last\"", null },
        { "<https://api.github.com/x?page=2>; rel=\"next\"", null },
    };

    [Theory]
    [MemberData(nameof(LastPages))]
    public void LastPageReadsThePageOfTheRelLastUrl(string header, int? expected) =>
        Assert.Equal(expected, HostingHttp.LastPage(header, new Uri("https://api.github.com/")));

    public static TheoryData<string, int, string> PageUrls => new()
    {
        { "https://api.github.com/x", 2, "https://api.github.com/x?page=2" },
        { "https://api.github.com/x?state=open&page=1&per_page=100", 3, "https://api.github.com/x?state=open&per_page=100&page=3" },
        { "https://api.github.com/x?page=1&page=4&q=a%26b%3Dc", 5, "https://api.github.com/x?q=a%26b%3Dc&page=5" },
        { "https://git.example.com/api/v4/projects/octo%2Fhello/labels?pages=1", 2, "https://git.example.com/api/v4/projects/octo%2Fhello/labels?pages=1&page=2" },
    };

    [Theory]
    [MemberData(nameof(PageUrls))]
    public void PageUrlSetsOnlyThePageQuery(string url, int page, string expected) =>
        Assert.Equal(expected, HostingHttp.PageUrl(new Uri(url), page)!.AbsoluteUri);

    [Fact]
    public void PageUrlOfARelativeUrlIsNull() =>
        Assert.Null(HostingHttp.PageUrl(new Uri("/x?page=1", UriKind.Relative), 2));

    // HostingHttp.LaterPagesAsync on its own.

    private static readonly Uri First = new("https://api.github.com/repos/octo/hello/labels?per_page=100");

    private static Func<Uri, CancellationToken, Task<HostingResponse>> Loader(StubHandler stub) =>
        async (url, token) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            var answer = await HostingHttp.LoadAsync(request, stub.Client, cancellationToken: token);
            return answer.StatusCode == 200 ? answer : throw HostingHttp.Error(answer);
        };

    [Fact]
    public async Task LaterPagesComeBackInPageOrderWhateverOrderTheyFinishIn()
    {
        using var stub = new StubHandler(request => StubReply.Json($"[{PageOf(request)}]"), hold: true);
        var loading = HostingHttp.LaterPagesAsync(First, 6, Loader(stub), TestContext.Current.CancellationToken);

        await stub.WaitForHeldAsync(4);
        Assert.Equal([2, 3, 4, 5], stub.Held.Select(PageOf).Order());
        stub.Release(request => PageOf(request) == 5); // the last of the four ends first
        await stub.WaitForHeldAsync(4);
        Assert.Equal([2, 3, 4, 6], stub.Held.Select(PageOf).Order()); // page 6 took its place, never a fifth
        foreach (var page in new[] { 6, 4, 3, 2 })
            stub.Release(request => PageOf(request) == page);

        var answers = await loading.WaitAsync(StubHandler.Patience, TestContext.Current.CancellationToken);
        Assert.Equal(["[2]", "[3]", "[4]", "[5]", "[6]"], answers.Select(answer => System.Text.Encoding.UTF8.GetString(answer.Body)));
        Assert.All(stub.Requests, request => Assert.Equal(
            HostingHttp.PageUrl(First, PageOf(request))!.AbsoluteUri, request.Url.AbsoluteUri));
    }

    [Fact]
    public async Task TheFirstFailureCancelsTheOtherPagesAndIsThrown()
    {
        using var stub = new StubHandler(
            request => PageOf(request) == 3 ? StubReply.Json("""{"message": "boom"}""", 500) : StubReply.Json("[]"),
            hold: true);
        var loading = HostingHttp.LaterPagesAsync(First, 6, Loader(stub), TestContext.Current.CancellationToken);

        await stub.WaitForHeldAsync(4);
        stub.Release(request => PageOf(request) == 3);

        var error = await Assert.ThrowsAsync<HostingError>(
            () => loading.WaitAsync(StubHandler.Patience, TestContext.Current.CancellationToken));
        Assert.Equal(HostingError.Http(500, "boom"), error);
        Assert.Equal([2, 3, 4, 5], stub.Requests.Select(PageOf).Order()); // page 6 never asked
        Assert.Empty(stub.Held); // the others were cancelled, not left waiting
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task NoLaterPagesBelowTwo(int last)
    {
        using var stub = new StubHandler(_ => StubReply.Json("[]"));
        Assert.Empty(await HostingHttp.LaterPagesAsync(First, last, Loader(stub), TestContext.Current.CancellationToken));
        Assert.Empty(stub.Requests);
    }
}
