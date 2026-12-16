// The GitHub (and GitHub Enterprise Server) client: REST v3 on `https://api.github.com` or `https://<host>/api/v3`,
// with the token only in the `Authorization` header of requests to that API origin. This file has the client itself,
// its hosts and remote URLs, the repository reads, and the request plumbing every request goes through (headers,
// redirect guard, paging); GitHubClient.Pulls.cs has the pull request reads and writes.
//
// Ported from GitHubClient.swift at 76522de, plus the merged pull request's Revert and the push-right fallback
// (0b17218) at ee39bcc. Differences from the Swift struct:
// - A sealed class with a constant token, as the Swift one; `maxPages` is init-only, and the clone picker's 30 pages
//   go to the paging loop as an argument instead of a modified copy.
// - Windows-only refusals: System.Uri folds `.` and `..` path segments (and their `%2E` forms) where Foundation sends
//   them as they are, so a request path segment that is `.` or `..` is refused unsent (ValidationFailed); and a next
//   page link, or the `rel="last"` link that tells the page count, must be under the redirect guard's path prefix
//   (`/api` on Enterprise) as well as on the API origin.
// - Request and answer types the Swift methods declare locally are nested in a holder per method, so a decode error
//   names them as the Mac does ("unexpected JSON for Page").
// - The members of IHostingProvider are spread over GitHubClient.Pulls.cs (pull requests), GitHubClient.Reviews.cs
//   (reviews, review threads, comment writes, the pending review) and GitHubClient.Issues.cs (issues, labels and
//   assignees, extras, item reactions, history entries).
// - GraphQL query texts are sent with `\n` line ends whatever the source file's, as the Swift literals are.
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>A GitHub or GitHub Enterprise Server client for one host and one token (or none: public data
/// only).</summary>
public sealed partial class GitHubClient : IHostingProvider
{
    /// <summary>The characters Foundation's <c>urlPathAllowed</c> keeps but <c>/</c>, besides ASCII letters and
    /// digits: what a path segment keeps unencoded.</summary>
    private const string PathSegmentAllowed = "-._~!$&'()*+,;=:@";

    /// <summary>The characters a query item's name or value keeps unencoded, besides ASCII letters and digits
    /// (Foundation's <c>urlQueryAllowed</c> without the item separators <c>&amp;</c> and <c>=</c>).</summary>
    private const string QueryValueAllowed = "-._~!$'()*+,;:@/?";

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly string? _token;

    private readonly HttpClient _client;

    /// <summary>The account's entries in HostingCache (ETags, repository-wide lists); null keeps none.</summary>
    private readonly HostingCacheKey? _cacheKey;

    /// <summary><see cref="ApiBase"/> as text, without a trailing <c>/</c>.</summary>
    private readonly string _apiBaseText;

    /// <summary>Where a redirect, a next page link and a last page link must stay on the API origin: <c>/api</c> on
    /// Enterprise, which serves its web pages on the API's origin; null on github.com (its API has an origin of its
    /// own).</summary>
    private readonly string? _pathPrefix;

    /// <summary>
    /// A client of <paramref name="host"/> (<c>github.com</c> or an Enterprise host, with an optional port) through
    /// <paramref name="client"/> (default <see cref="HostingHttp.Client"/>); a null <paramref name="token"/> reads
    /// public data only. Throws <see cref="HostingError"/> <see cref="HostingErrorKind.InvalidHost"/> or
    /// <see cref="HostingErrorKind.InvalidToken"/>.
    /// </summary>
    public GitHubClient(string host, string? token, HttpClient? client = null, HostingCacheKey? cacheKey = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (HostingHttp.ValidatedHost(host) is not { } validated || ApiBaseText(validated) is not { } apiBase)
            throw HostingError.InvalidHost(host);
        if (token is not null && !HostingHttp.IsUsableToken(token))
            throw HostingError.InvalidToken();
        Host = validated;
        _apiBaseText = apiBase;
        ApiBase = new Uri(apiBase, UriKind.Absolute);
        _pathPrefix = ApiBase.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal) ? "/api" : null;
        _token = token;
        _client = client ?? HostingHttp.Client;
        _cacheKey = cacheKey;
    }

    /// <summary>The lowercase host the client talks to (<c>github.com</c> or an Enterprise host, with an optional
    /// port).</summary>
    public string Host { get; }

    /// <summary><c>https://api.github.com</c> or <c>https://&lt;host&gt;/api/v3</c>.</summary>
    public Uri ApiBase { get; }

    /// <summary>The most pages one list follows (100 items each), so a huge repository cannot keep a list
    /// loading.</summary>
    public int MaxPages { get; init; } = 10;

    public override string ToString() => $"GitHubClient({Host}, token: {(_token is null ? "none" : "set")})";

    // Hosts and remote URLs

    /// <summary>The REST base of <paramref name="host"/> (already validated), without a trailing <c>/</c>; null when
    /// it makes no URL.</summary>
    private static string? ApiBaseText(string host)
    {
        var text = host == "github.com" ? "https://api.github.com" : $"https://{host}/api/v3";
        return Uri.TryCreate(text, UriKind.Absolute, out _) ? text : null;
    }

    /// <summary>
    /// The repository of a GitHub remote URL on any host (the forms of <see cref="RemoteUrl"/>): its path must be
    /// exactly <c>owner/repo</c>, with ASCII letters, digits, <c>-</c> and <c>_</c> (and <c>.</c> in the name).
    /// Anything else is null: other schemes, local paths, and other paths.
    /// </summary>
    public static HostedRepository? RepositoryFromRemoteUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (RemoteUrl.Parse(url) is not { Segments.Count: 2 } remote)
            return null;
        var owner = remote.Segments[0];
        var name = remote.Segments[1];
        if (!IsSafeSegment(owner, "-_") || !IsSafeSegment(name, "-_."))
            return null;
        return new HostedRepository(remote.Host, owner, name);
    }

    private static bool IsSafeSegment(string text, string extra) =>
        text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || extra.Contains(c, StringComparison.Ordinal));

    // Provider

    public HostingKind Kind => HostingKind.GitHub;

    public HostingCapabilities Capabilities =>
        HostingCapabilities.Labels | HostingCapabilities.Assignees | HostingCapabilities.Issues
        | HostingCapabilities.RequestChanges | HostingCapabilities.ResolveThreads | HostingCapabilities.Draft
        | HostingCapabilities.Reopen | HostingCapabilities.ReviewRequests | HostingCapabilities.EditComments
        | HostingCapabilities.DeleteComments | HostingCapabilities.Reactions | HostingCapabilities.NewInlineComments
        | HostingCapabilities.MultiLineInlineComments | HostingCapabilities.ItemReactions
        | HostingCapabilities.TimelineEvents | HostingCapabilities.UpdateBranch | HostingCapabilities.DeleteHeadBranch
        | HostingCapabilities.IssueExtras | HostingCapabilities.PullRequestExtras | HostingCapabilities.EditDescription
        | HostingCapabilities.PendingReviews | HostingCapabilities.Suggestions | HostingCapabilities.HideComments
        | HostingCapabilities.EditPendingComments | HostingCapabilities.RevertPullRequest;

    /// <summary>GitHub's <c>ReportedContentClassifiers</c>: github.com has all seven, Enterprise Server (3.19, 3.22)
    /// only four.</summary>
    public IReadOnlyList<string> HideReasons =>
        Host == "github.com"
            ? ["ABUSE", "DUPLICATE", "LOW_QUALITY", "OFF_TOPIC", "OUTDATED", "RESOLVED", "SPAM"]
            : ["DUPLICATE", "OFF_TOPIC", "OUTDATED", "RESOLVED"];

    public IReadOnlySet<HostedMergeMethod> MergeMethods { get; } =
        new HashSet<HostedMergeMethod> { HostedMergeMethod.Merge, HostedMergeMethod.Squash, HostedMergeMethod.Rebase };

    /// <summary>REST <c>content</c> names, in the order GitHub's reaction picker shows them.</summary>
    public IReadOnlyList<string> ReactionKinds => [.. ReactionContents.Select(content => content.RestName)];

    /// <summary>Each reaction's REST <c>content</c> name and GraphQL <c>ReactionContent</c> value.</summary>
    internal static IReadOnlyList<(string RestName, string GraphQLName)> ReactionContents { get; } =
    [
        ("+1", "THUMBS_UP"), ("-1", "THUMBS_DOWN"), ("laugh", "LAUGH"), ("hooray", "HOORAY"),
        ("confused", "CONFUSED"), ("heart", "HEART"), ("rocket", "ROCKET"), ("eyes", "EYES"),
    ];

    /// <summary><c>pull/&lt;n&gt;/head</c>, the ref GitHub keeps for every pull request in the base repository, forks'
    /// too.</summary>
    public HostedCheckout Checkout(HostedPullRequest pullRequest)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        return new HostedCheckout.Ref(string.Create(CultureInfo.InvariantCulture, $"pull/{pullRequest.Number}/head"));
    }

    /// <summary>
    /// <c>https://&lt;host&gt;/&lt;owner&gt;/&lt;name&gt;</c>, then <c>tree/&lt;branch&gt;</c> (a <c>/</c> in the
    /// branch splits it into segments, as on GitHub), <c>commit/&lt;sha&gt;</c>, <c>pull/&lt;n&gt;</c> or
    /// <c>issues/&lt;n&gt;</c>, each segment percent-encoded. Null for a repository on another host than the client's,
    /// an empty, <c>.</c> or <c>..</c> segment, or a sha that is not hex.
    /// </summary>
    public Uri? WebURL(HostedWebTarget target, HostedRepository repo)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(repo);
        if (repo.Host.ToLowerInvariant() != Host)
            return null;
        List<string> segments = [repo.Owner, repo.Name];
        switch (target)
        {
            case HostedWebTarget.Repository:
                break;
            case HostedWebTarget.Branch branch:
                segments.Add("tree");
                segments.AddRange(branch.Name.Split('/'));
                break;
            case HostedWebTarget.Commit commit:
                if (commit.Sha.Length == 0 || !commit.Sha.All(char.IsAsciiHexDigit))
                    return null;
                segments.AddRange(["commit", commit.Sha]);
                break;
            case HostedWebTarget.PullRequest pull:
                segments.AddRange(["pull", pull.Number.ToString(CultureInfo.InvariantCulture)]);
                break;
            case HostedWebTarget.Issue issue:
                segments.AddRange(["issues", issue.Number.ToString(CultureInfo.InvariantCulture)]);
                break;
        }

        if (repo.Path.Concat(segments).Any(segment => segment is "" or "." or ".."))
            return null;
        var text = $"https://{Host}/" + string.Join("/", segments.Select(segment => Encoded(segment, PathSegmentAllowed)));
        return Uri.TryCreate(text, UriKind.Absolute, out var url) ? url : null;
    }

    // Repositories

    public Task<HostedUser> CurrentUserAsync(CancellationToken cancellationToken = default) =>
        GetAsync<HostedUser>(Url(["user"]), cancellationToken);

    /// <summary>
    /// <c>GET /user/repos?sort=full_name</c>: the token's user's repositories by name. GitHub's defaults
    /// (<c>affiliation=owner,collaborator,organization_member</c>, <c>visibility=all</c>) already include personal,
    /// collaborator and organization repositories. Up to 30 pages (3000 repositories) rather than
    /// <see cref="MaxPages"/>: a clone picker must list all of an account's repositories.
    /// </summary>
    public Task<IReadOnlyList<HostedCloneRepository>> UserRepositoriesAsync(
        CancellationToken cancellationToken = default) =>
        ListAsync<HostedCloneRepository>(
            Url(["user", "repos"], new Dictionary<string, string> { ["sort"] = "full_name" }), cancellationToken,
            maxPages: 30);

    public async Task<HostedRepositoryInfo> RepositoryInfoAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        return await HostingCache.Shared.ListAsync(
            _cacheKey, "repository", repo,
            () => GetAsync<HostedRepositoryInfo>(Url(RepoPath(repo)), cancellationToken)).ConfigureAwait(false);
    }

    // Requests

    private string[] RepoPath(HostedRepository repo)
    {
        ArgumentNullException.ThrowIfNull(repo);
        if (repo.Host.ToLowerInvariant() != Host)
            throw HostingError.WrongHost(repo.Host);
        return ["repos", repo.Owner, repo.Name];
    }

    /// <summary>
    /// <c>GET /search/issues?q=repo:&lt;owner&gt;/&lt;name&gt; &lt;qualifiers&gt;</c>, most recently updated first,
    /// every page up to <see cref="MaxPages"/>. <c>@me</c> is the token's user. The owner and name go into the query
    /// text, so they must be plain segments (as <see cref="RepositoryFromRemoteUrl"/> makes them): a space or a quote
    /// would add qualifiers of its own.
    /// </summary>
    private async Task<IReadOnlyList<HostedIssue>> SearchAsync(
        string[] qualifiers, HostedRepository repo, CancellationToken cancellationToken)
    {
        _ = RepoPath(repo);
        if (!IsSafeSegment(repo.Owner, "-_") || !IsSafeSegment(repo.Name, "-_."))
            throw HostingError.ValidationFailed($"not a repository name: {repo.FullName}");
        var query = string.Join(" ", qualifiers.Prepend($"repo:{repo.Owner}/{repo.Name}"));
        var first = Url(
            ["search", "issues"],
            new Dictionary<string, string> { ["q"] = query, ["sort"] = "updated", ["order"] = "desc" });
        return await PaginatedAsync<Search.Page, HostedIssue>(first, page => page.Items, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="ApiBase"/> plus <paramref name="segments"/>, each percent-encoded as one path segment (a <c>/</c> in
    /// a branch name stays inside its segment), and <paramref name="query"/> sorted by name. A segment that is
    /// <c>.</c> or <c>..</c> is refused: System.Uri would fold it, moving the request (and the token) elsewhere on the
    /// origin.
    /// </summary>
    private Uri Url(IEnumerable<string> segments, IReadOnlyDictionary<string, string>? query = null)
    {
        var text = new StringBuilder(_apiBaseText);
        foreach (var segment in segments)
        {
            if (segment is "." or "..")
                throw HostingError.ValidationFailed($"not a path segment: {segment}");
            text.Append('/').Append(Encoded(segment, PathSegmentAllowed));
        }

        if (query is { Count: > 0 })
        {
            text.Append('?').AppendJoin('&', query.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item =>
                $"{Encoded(item.Key, QueryValueAllowed)}={Encoded(item.Value, QueryValueAllowed)}"));
        }

        return new Uri(text.ToString(), UriKind.Absolute);
    }

    /// <summary>Foundation's <c>addingPercentEncoding</c>: every UTF-8 byte but ASCII letters, digits and
    /// <paramref name="allowed"/> as <c>%XX</c> (uppercase hex).</summary>
    private static string Encoded(string text, string allowed)
    {
        var result = new StringBuilder(text.Length);
        foreach (var value in Encoding.UTF8.GetBytes(text))
        {
            var c = (char)value;
            if (value < 0x80 && (char.IsAsciiLetterOrDigit(c) || allowed.Contains(c, StringComparison.Ordinal)))
                result.Append(c);
            else
                result.Append('%').Append(value.ToString("X2", CultureInfo.InvariantCulture));
        }

        return result.ToString();
    }

    private async Task<T> GetAsync<T>(Uri url, CancellationToken cancellationToken)
    {
        var answer = await PerformAsync(HttpMethod.Get, url, null, cancellationToken).ConfigureAwait(false);
        return HostingHttp.Decode<T>(answer.Body);
    }

    /// <summary><paramref name="body"/> as JSON (<c>Content-Type: application/json</c>), sent with
    /// <paramref name="method"/>; the answer read as <typeparamref name="T"/>.</summary>
    private async Task<T> SendAsync<T>(HttpMethod method, Uri url, object body, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), HostingHttp.JsonOptions);
        var answer = await PerformAsync(method, url, json, cancellationToken).ConfigureAwait(false);
        return HostingHttp.Decode<T>(answer.Body);
    }

    /// <summary>Every page of a list endpoint that answers a JSON array.</summary>
    private Task<IReadOnlyList<T>> ListAsync<T>(Uri first, CancellationToken cancellationToken, int? maxPages = null) =>
        PaginatedAsync<IReadOnlyList<T>, T>(first, page => page, cancellationToken, maxPages);

    /// <summary>
    /// Follows <c>Link: rel="next"</c> from <paramref name="first"/> (with <c>per_page=100</c>), up to
    /// <paramref name="maxPages"/> (default <see cref="MaxPages"/>) pages. A next URL off <see cref="ApiBase"/>'s
    /// origin, or outside the path prefix on Enterprise, throws: following it would send the token there. When page
    /// 1's <c>rel="last"</c> (on the same origin and prefix) tells the page count, pages 2... come at most 4 at a time
    /// (<see cref="HostingHttp.LaterPagesAsync"/>) through the page cap, then any <c>next</c> one after another.
    /// </summary>
    private async Task<IReadOnlyList<TItem>> PaginatedAsync<TPage, TItem>(
        Uri first, Func<TPage, IEnumerable<TItem>> items, CancellationToken cancellationToken, int? maxPages = null)
    {
        var cap = maxPages ?? MaxPages;
        var separator = first.Query.Length == 0 ? "?" : "&";
        Uri? next = new(first.AbsoluteUri + separator + "per_page=100", UriKind.Absolute);
        var result = new List<TItem>();
        var pages = 0;

        void Add(HostingResponse answer)
        {
            result.AddRange(items(HostingHttp.Decode<TPage>(answer.Body)));
            pages++;
            next = HostingHttp.NextLink(answer.Header("Link"));
            if (next is not null && (!HostingHttp.IsSameOrigin(next, ApiBase)
                || (_pathPrefix is not null && !HostingHttp.IsPath(next, _pathPrefix))))
            {
                throw HostingError.InvalidResponse("a next-page link to another host");
            }
        }

        while (next is { } url && pages < cap)
        {
            var answer = await PerformAsync(HttpMethod.Get, url, null, cancellationToken).ConfigureAwait(false);
            Add(answer);
            if (pages != 1 || next is null
                || HostingHttp.LastPage(answer.Header("Link"), ApiBase, _pathPrefix) is not { } last)
            {
                continue;
            }

            var later = await HostingHttp.LaterPagesAsync(
                url, Math.Min(last, cap), (page, token) => PerformAsync(HttpMethod.Get, page, null, token),
                cancellationToken).ConfigureAwait(false);
            foreach (var page in later)
                Add(page);
        }

        return result;
    }

    /// <summary>
    /// The one way a request goes out: <paramref name="method"/> to <paramref name="url"/> with GitHub's headers, the
    /// token in <c>Authorization</c> only, and <paramref name="json"/> as an <c>application/json</c> body when given;
    /// through <see cref="HostingHttp.LoadAsync"/>'s redirect guard (under <c>/api</c> on Enterprise) and the account's
    /// ETag store. A non-2xx answer throws its <see cref="HostingHttp.Error"/>.
    /// </summary>
    private async Task<HostingResponse> PerformAsync(
        HttpMethod method, Uri url, byte[]? json, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        // `full+json` adds `body_html` (GitHub's sanitized HTML) next to the markdown `body`.
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github.full+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.TryAddWithoutValidation("User-Agent", "Histq");
        if (_token is not null)
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_token}");
        if (json is not null)
        {
            request.Content = new ByteArrayContent(json);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        var answer = await HostingHttp.LoadAsync(request, _client, _pathPrefix, _cacheKey, cancellationToken)
            .ConfigureAwait(false);
        return answer.StatusCode is >= 200 and < 300 ? answer : throw HostingHttp.Error(answer);
    }

    /// <summary>GitHub's GraphQL endpoint on <see cref="ApiBase"/>'s origin: <c>https://api.github.com/graphql</c>, or
    /// <c>https://&lt;host&gt;/api/graphql</c> on Enterprise (whose REST base is <c>/api/v3</c>). Only the validated
    /// host goes in, so the token travels nowhere <see cref="ApiBase"/> does not.</summary>
    private Uri GraphQLUrl => new(ApiBase, Host == "github.com" ? "/graphql" : "/api/graphql");

    /// <summary>
    /// POSTs a GraphQL operation through <see cref="PerformAsync"/>, so it carries the token, headers and redirect
    /// guard of every REST call. Values only go in <paramref name="variables"/>, never into the
    /// <paramref name="query"/> text, where a quote would change the operation. GitHub answers a failed operation with
    /// 200, an <c>errors</c> array and a partial or null <c>data</c>: the errors are read first, and the first one is
    /// thrown (<see cref="HostingErrorKind.GraphQL"/>, redacted, at most 500 characters). With
    /// <paramref name="allowingNotFound"/>, <c>NOT_FOUND</c> errors (a node of a <c>nodes(ids:)</c> lookup gone since,
    /// answered as null) are skipped, so the rest of <c>data</c> is used.
    /// </summary>
    private async Task<T> GraphQLAsync<T>(
        string query, object variables, CancellationToken cancellationToken, bool allowingNotFound = false)
        where T : class
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(
            new GraphQLJson.Request(query.ReplaceLineEndings("\n"), variables), HostingHttp.JsonOptions);
        var answer = await PerformAsync(HttpMethod.Post, GraphQLUrl, json, cancellationToken).ConfigureAwait(false);
        var failure = HostingHttp.Decode<GraphQLJson.GraphQLErrors>(answer.Body);
        var first = (failure.Errors ?? []).FirstOrDefault(error => !(allowingNotFound && error.Type == "NOT_FOUND"));
        if (first is not null)
            throw HostingError.GraphQL(DisplayText.Capped(DisplayText.RedactSecrets(first.Text), 500));
        return HostingHttp.Decode<GraphQLJson.GraphQLAnswer<T>>(answer.Body).Data
            ?? throw HostingError.InvalidResponse("a GraphQL answer without data");
    }

    /// <summary>Swift's <c>try? decode(T.self)</c> of one JSON value: <paramref name="element"/> read as
    /// <typeparamref name="T"/>, or null when it is missing, null or of another shape (so one odd field leaves only
    /// itself out).</summary>
    private static T? Lenient<T>(JsonElement? element)
    {
        if (element is not { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } value)
            return default;
        try
        {
            return value.Deserialize<T>(HostingHttp.JsonOptions);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return default;
        }
    }

    /// <summary>The answer of <c>GET /search/issues</c> (the Swift method's local <c>Page</c>).</summary>
    private static class Search
    {
        internal sealed record Page([property: JsonPropertyName("items")] IReadOnlyList<HostedIssue> Items);
    }

    /// <summary>A GraphQL request and the two reads of its answer (the Swift <c>GraphQLRequest</c>,
    /// <c>GraphQLErrors</c> and <c>GraphQLAnswer</c>).</summary>
    private static class GraphQLJson
    {
        internal sealed record Request(
            [property: JsonPropertyName("query")] string Query,
            [property: JsonPropertyName("variables")] object Variables);

        internal sealed record GraphQLErrors(
            [property: JsonPropertyName("errors")] IReadOnlyList<ErrorMessage>? Errors = null);

        internal sealed record ErrorMessage(
            [property: JsonPropertyName("message")] string Text,
            [property: JsonPropertyName("type")] string? Type = null);

        internal sealed record GraphQLAnswer<T>([property: JsonPropertyName("data")] T? Data = null)
            where T : class;
    }
}
