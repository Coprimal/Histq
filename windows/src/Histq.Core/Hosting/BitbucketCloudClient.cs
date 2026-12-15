// Bitbucket Cloud's API 2.0 (`https://api.bitbucket.org/2.0`), mapped into the hosted models. The HttpClient is
// injected, so tests serve inline JSON through a stub handler and never reach the network. A repository is
// `bitbucket.org/<workspace>/<repo_slug>`: a HostedRepository's `Path` is exactly those two segments.
//
// The token is a secret: the client asks its provider for it on every request (a constant for an API token, a
// refresher for OAuth), and after a 401 asks once more with the refused token and retries that request once. It only
// ever goes in the `Authorization` header (`Bearer`) of a request under `ApiBase` (its origin and `/2.0`): a `next` page
// URL outside it is refused, a redirect to another origin or outside `/2.0` is not followed (the diff's redirect to the
// repository diff is), a merge's `Location` is never requested (only its task id is read from it), no error or
// description holds it, and ToString shows only the host.
//
// This file has the client itself, its host and remote URLs, the account and repository-wide reads, the mapping shared
// by both files and the request plumbing every request goes through (headers, the 401 retry, paging);
// BitbucketCloudClient.PullRequests.cs has the pull request reads and writes, comments, merge, history entries, tasks,
// reports and merge checks.
//
// Ported from BitbucketCloudClient.swift at 76522de. Differences from the Swift struct:
// - A sealed class with init-only `MaxPages`, `MergePolls` and `MergePollDelay`; the clone picker's 60 pages go to the
//   paging loop as an argument instead of a modified copy. The memo is one object per client (Swift copies share
//   theirs). The token provider comes first in the constructor (HostingTokenProvider, shared by every client).
// - Windows-only refusal, as GitHubClient's and GitLabClient's: System.Uri folds `.` and `..` path segments where
//   Foundation sends them as they are, so a request path segment that is `.` or `..` is refused unsent
//   (ValidationFailed).
// - Request and answer types the Swift methods declare locally are nested in a holder per method.
// - Swift `async let` reads start at once as tasks; one still running when its method ends is cancelled and awaited
//   first, as Swift does at scope exit. A `try?` read skips a HostingError only (the caller's cancellation is thrown by
//   the method's own read), as GitLabClient's side reads do.
// - The shared comments read of one detail load runs without any caller's cancellation, as the Mac's unstructured
//   task does; a caller that gives up stops waiting (WaitAsync) without failing the others.
// - As on the Mac, no request goes through the account's ETag store (the Swift client passes no cache to
//   HostingHTTP.load); the account's cache key only keeps the repository-wide lists (HostingCache).
// - `files(fromDiff:)` is HostedPullRequestFile.FromDiff (ported in phase 7).
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>A Bitbucket Cloud (<c>bitbucket.org</c>, API 2.0) client for one token provider.</summary>
public sealed partial class BitbucketCloudClient : IHostingProvider
{
    /// <summary>The host of every Bitbucket Cloud repository (its web pages and remotes).</summary>
    public const string Host = "bitbucket.org";

    /// <summary><see cref="ApiBase"/> as text, without a trailing <c>/</c>.</summary>
    private const string ApiBaseText = "https://api.bitbucket.org/2.0";

    /// <summary>The characters Foundation's <c>urlPathAllowed</c> keeps but <c>/</c>, besides ASCII letters and
    /// digits: what a path segment keeps unencoded (a <c>/</c> in a branch or ref is encoded).</summary>
    private const string PathSegmentAllowed = "-._~!$&'()*+,;=:@";

    /// <summary>The characters a query item's name or value keeps unencoded, besides ASCII letters and digits:
    /// Foundation's <c>urlQueryAllowed</c> without the item separators <c>&amp;</c> and <c>=</c>, and without
    /// <c>+</c>, which the Mac sends as <c>%2B</c> so it never reads as a space.</summary>
    private const string QueryValueAllowed = "-._~!$'()*,;:@/?";

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly HostingTokenProvider _token;

    private readonly HttpClient _client;

    /// <summary>The account's entries in HostingCache (repository-wide lists); null keeps none.</summary>
    private readonly HostingCacheKey? _cacheKey;

    /// <summary>What the client remembers between calls (one per client).</summary>
    private readonly Memo _memo = new();

    /// <summary>A client of <c>api.bitbucket.org</c> through <paramref name="client"/> (default
    /// <see cref="HostingHttp.Client"/>), asking <paramref name="token"/> for the token on every request.</summary>
    public BitbucketCloudClient(HostingTokenProvider token, HttpClient? client = null, HostingCacheKey? cacheKey = null)
    {
        ArgumentNullException.ThrowIfNull(token);
        _token = token;
        _client = client ?? HostingHttp.Client;
        _cacheKey = cacheKey;
    }

    /// <summary><c>https://api.bitbucket.org/2.0</c>.</summary>
    public Uri ApiBase { get; } = new(ApiBaseText, UriKind.Absolute);

    /// <summary>The most pages one list follows (50 items each), so a huge repository cannot keep a list
    /// loading.</summary>
    public int MaxPages { get; init; } = 20;

    /// <summary>How many times a merge Bitbucket answered with 202 (queued or slow) is polled,
    /// <see cref="MergePollDelay"/> apart.</summary>
    public int MergePolls { get; init; } = 30;

    public TimeSpan MergePollDelay { get; init; } = TimeSpan.FromSeconds(2);

    public override string ToString() => $"BitbucketCloudClient({Host})";

    /// <summary>
    /// What the client remembers between calls: the token's user's uuid, the pull request of each thread it mapped (for
    /// <see cref="SetReviewThreadAsync"/>, which gets the thread only), and the token's user's permission on each
    /// repository it asked about (<c>MyPermissionAsync</c>). <c>CommentLoads</c> holds the running comments read of
    /// each pull request (its URL path), so the comments, inline threads and their states of one detail load share its
    /// pages; a write under the pull request's path drops it (<see cref="PerformAsync"/>).
    /// </summary>
    private sealed class Memo
    {
        public readonly Lock Lock = new();
        public string? UserUUID;
        public readonly Dictionary<long, (IReadOnlyList<string> Path, int Number)> PullRequestByThread = [];
        public readonly Dictionary<string, string> PermissionByRepo = new(StringComparer.Ordinal);
        public readonly InFlightLoads<IReadOnlyList<BitbucketComment>> CommentLoads = new();
    }

    // Remote URLs and ids

    /// <summary>
    /// The repository of a Bitbucket Cloud remote URL (<c>https://[user@]bitbucket.org/ws/repo[.git]</c>,
    /// <c>git@bitbucket.org:ws/repo[.git]</c>, <c>ssh://git@bitbucket.org/ws/repo[.git]</c>): host <c>bitbucket.org</c>
    /// only, exactly a workspace and a repository, each ASCII letters, digits, <c>-</c>, <c>_</c> and <c>.</c>. Anything
    /// else is null.
    /// </summary>
    public static HostedRepository? RepositoryFromRemoteUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (RemoteUrl.Parse(url) is not { } remote || remote.Host != Host || remote.Segments.Count != 2
            || !remote.Segments.All(IsSafeSegment))
        {
            return null;
        }

        return new HostedRepository(Host, [.. remote.Segments]);
    }

    private static bool IsSafeSegment(string text) =>
        text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>A user's <see cref="HostedUser.Id"/>: Bitbucket has only the uuid, hashed the same way on every call
    /// (no probing), so a user keeps one id across lists.</summary>
    internal static long UserID(string uuid) => StableID("user", uuid);

    private static long StableID(string kind, string key) => new SyntheticIds().Id(kind, key);

    /// <summary><paramref name="value"/> as a BBQL string literal: in double quotes, with <c>\</c> and <c>"</c>
    /// escaped.</summary>
    internal static string BbqlString(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    // Provider

    public HostingKind Kind => HostingKind.BitbucketCloud;

    /// <summary>No labels, assignees or issues (Bitbucket has reviewers only, and its issue tracker is out of scope),
    /// no reopen (a declined pull request stays declined), and no reactions (the public API has no like
    /// endpoint).</summary>
    public HostingCapabilities Capabilities =>
        HostingCapabilities.RequestChanges | HostingCapabilities.ResolveThreads | HostingCapabilities.Draft
        | HostingCapabilities.ReviewRequests | HostingCapabilities.Unapprove | HostingCapabilities.GeneralReplies
        | HostingCapabilities.ResolveGeneralThreads | HostingCapabilities.EditComments
        | HostingCapabilities.DeleteComments | HostingCapabilities.NewInlineComments
        | HostingCapabilities.MultiLineInlineComments | HostingCapabilities.TimelineEvents | HostingCapabilities.Tasks
        | HostingCapabilities.MergeChecks | HostingCapabilities.Reports | HostingCapabilities.EditDescription;

    /// <summary><c>merge_commit</c>, <c>squash</c> and <c>rebase_merge</c>; <see cref="MergeAsync(int,
    /// HostedRepository, HostedMergeMethod, string, CancellationToken)"/> refuses one the destination branch does not
    /// allow.</summary>
    public IReadOnlySet<HostedMergeMethod> MergeMethods { get; } =
        new HashSet<HostedMergeMethod> { HostedMergeMethod.Merge, HostedMergeMethod.Squash, HostedMergeMethod.Rebase };

    /// <summary>Close source branch (<see cref="HostedMergeOptions.DeleteSourceBranch"/>), sent only when
    /// set.</summary>
    public IReadOnlySet<HostedMergeOption> SupportedMergeOptions { get; } =
        new HashSet<HostedMergeOption> { HostedMergeOption.DeleteSourceBranch };

    /// <summary>The source branch, <c>refs/heads/&lt;branch&gt;</c> of the repository's own remote, for a pull request
    /// from the same repository (its head has an <c>owner:branch</c> label). Bitbucket keeps no pull request ref, so a
    /// fork's branch cannot be fetched from that remote.</summary>
    public HostedCheckout Checkout(HostedPullRequest pullRequest)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        if (pullRequest.Head.Label is null || pullRequest.Head.Ref.Length == 0)
            return new HostedCheckout.Unavailable("Pull requests from forks can't be checked out here");
        return new HostedCheckout.Ref($"heads/{pullRequest.Head.Ref}");
    }

    /// <summary>
    /// <c>https://bitbucket.org/&lt;ws&gt;/&lt;repo&gt;</c>, then <c>src/&lt;branch&gt;</c> (a <c>/</c> in the branch
    /// splits it into segments), <c>commits/&lt;sha&gt;</c> or <c>pull-requests/&lt;n&gt;</c>, each segment
    /// percent-encoded. Null for an issue, a repository on another host or not workspace/repo, an empty, <c>.</c> or
    /// <c>..</c> segment, or a sha that is not hex.
    /// </summary>
    public Uri? WebURL(HostedWebTarget target, HostedRepository repo)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(repo);
        if (repo.Host.ToLowerInvariant() != Host || repo.Path.Count != 2)
            return null;
        List<string> segments = [.. repo.Path];
        switch (target)
        {
            case HostedWebTarget.Repository:
                break;
            case HostedWebTarget.Branch branch:
                segments.Add("src");
                segments.AddRange(branch.Name.Split('/'));
                break;
            case HostedWebTarget.Commit commit:
                if (commit.Sha.Length == 0 || !commit.Sha.All(char.IsAsciiHexDigit))
                    return null;
                segments.AddRange(["commits", commit.Sha]);
                break;
            case HostedWebTarget.PullRequest pull:
                segments.AddRange(["pull-requests", Text(pull.Number)]);
                break;
            default:
                return null;
        }

        if (segments.Any(segment => segment is "" or "." or ".."))
            return null;
        var text = $"https://{Host}/" + string.Join("/", segments.Select(segment => Encoded(segment, PathSegmentAllowed)));
        return Uri.TryCreate(text, UriKind.Absolute, out var url) ? url : null;
    }

    public async Task<HostedUser> CurrentUserAsync(CancellationToken cancellationToken = default)
    {
        var user = await GetAsync<BitbucketAccount>(Url(["user"]), cancellationToken).ConfigureAwait(false);
        lock (_memo.Lock)
            _memo.UserUUID = user.Uuid;
        return user.Hosted;
    }

    /// <summary>
    /// The repositories of every workspace the token's user can reach (<c>GET /user/workspaces</c>, then
    /// <c>GET /repositories/&lt;ws&gt;</c> for each), sorted by full name, with their https clone link. Up to 60 pages
    /// (3000 repositories) per workspace rather than <see cref="MaxPages"/>: a clone picker must list all of them. A
    /// repository whose https link is not a <c>bitbucket.org</c> workspace/repo URL is left out.
    /// </summary>
    public async Task<IReadOnlyList<HostedCloneRepository>> UserRepositoriesAsync(
        CancellationToken cancellationToken = default)
    {
        const int pages = 60;
        var workspaces = await ListAsync<BitbucketWorkspaceAccess>(Url(["user", "workspaces"]), cancellationToken, pages)
            .ConfigureAwait(false);
        var result = new List<HostedCloneRepository>();
        foreach (var slug in workspaces.Select(access => access.Workspace?.Slug))
        {
            if (slug is null || !IsSafeSegment(slug))
                continue;
            var repos = await ListAsync<BitbucketRepository>(Url(["repositories", slug]), cancellationToken, pages)
                .ConfigureAwait(false);
            foreach (var repository in repos)
            {
                if (CloneRepository(repository) is { } clone)
                    result.Add(clone);
            }
        }

        return [.. result.OrderBy(repository => repository.FullName.ToLowerInvariant(), StringComparer.Ordinal)];
    }

    // Issues: none here

    public Task<IReadOnlyList<HostedIssue>> IssuesAsync(
        HostedRepository repo, HostedListState state, CancellationToken cancellationToken = default) =>
        Task.FromException<IReadOnlyList<HostedIssue>>(NoIssues());

    public Task<HostedIssue> IssueAsync(int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Task.FromException<HostedIssue>(NoIssues());

    public Task<IReadOnlyList<HostedIssue>> AssignedOpenIssuesAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        Task.FromException<IReadOnlyList<HostedIssue>>(NoIssues());

    private static HostingError NoIssues() => HostingError.ValidationFailed("Bitbucket issues are not supported");

    // Repository-wide reads

    public async Task<HostedRepositoryInfo> RepositoryInfoAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var repository = await HostingCache.Shared.ListAsync(
            _cacheKey, "repository", repo,
            () => GetAsync<BitbucketRepository>(Url(RepoPath(repo)), cancellationToken)).ConfigureAwait(false);
        if (repository.Mainbranch?.Name is not { } defaultBranch)
            throw HostingError.InvalidResponse("a repository without a main branch");
        return new HostedRepositoryInfo { FullName = repository.FullName, DefaultBranch = defaultBranch };
    }

    /// <summary>None: Bitbucket pull requests have no labels.</summary>
    public Task<IReadOnlyList<HostedLabel>> LabelsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<HostedLabel>>([]);

    /// <summary>None: Bitbucket pull requests have no assignees.</summary>
    public Task<IReadOnlyList<HostedUser>> AssignableUsersAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<HostedUser>>([]);

    /// <summary><c>GET /workspaces/&lt;ws&gt;/members</c>: the workspace's members, any of whom can be asked to
    /// review.</summary>
    public async Task<IReadOnlyList<HostedUser>> CollaboratorsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var members = await HostingCache.Shared.ListAsync(
            _cacheKey, "collaborators", repo,
            () => ListAsync<BitbucketMembership>(Url(["workspaces", RepoPath(repo)[1], "members"]), cancellationToken))
            .ConfigureAwait(false);
        return [.. members.Select(member => member.User?.Hosted).OfType<HostedUser>()];
    }

    public Task AddLabelsAsync(
        IReadOnlyList<string> names, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        return names.Count == 0
            ? Task.CompletedTask
            : Task.FromException(HostingError.ValidationFailed("Bitbucket pull requests have no labels"));
    }

    public Task AddAssigneesAsync(
        IReadOnlyList<HostedUser> users, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(users);
        return users.Count == 0
            ? Task.CompletedTask
            : Task.FromException(HostingError.ValidationFailed("Bitbucket pull requests have no assignees"));
    }

    // Shared mapping

    /// <summary>The token's user's uuid, asked once (<c>GET /user</c>).</summary>
    private async Task<string> MyUUIDAsync(CancellationToken cancellationToken)
    {
        lock (_memo.Lock)
        {
            if (_memo.UserUUID is { } uuid)
                return uuid;
        }

        return (await CurrentUserAsync(cancellationToken).ConfigureAwait(false)).ReviewerID
            ?? throw HostingError.InvalidResponse("a user without a uuid");
    }

    /// <summary>A repository with an https clone link that names it on <c>bitbucket.org</c>.</summary>
    private static HostedCloneRepository? CloneRepository(BitbucketRepository repository)
    {
        if (repository.Links?.CloneLinks?.FirstOrDefault(link => link.Name == "https")?.Href is not { } link
            || !link.ToLowerInvariant().StartsWith("https://", StringComparison.Ordinal)
            || RepositoryFromRemoteUrl(link) is not { } named)
        {
            return null;
        }

        var workspace = named.Path[0];
        return new HostedCloneRepository(
            StableID("repository", repository.Uuid ?? named.FullName), named.Name, named.FullName,
            new HostedUser(StableID("workspace", workspace), workspace), link, repository.IsPrivate ?? false,
            repository.Parent is null ? null : true);
    }

    /// <summary>Bitbucket's rendered HTML, else the raw markdown through MarkdownHtml.</summary>
    private static string? Html(BitbucketContent? content) =>
        content?.Html ?? (content?.Raw is { } raw ? MarkdownHtml.Html(raw) : null);

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    // Requests

    /// <summary><c>repositories/&lt;ws&gt;/&lt;repo&gt;</c> for a repository on <c>bitbucket.org</c> named by exactly
    /// two segments, none empty, <c>.</c> or <c>..</c> (each is percent-encoded as one segment by
    /// <see cref="Url"/>).</summary>
    private static string[] RepoPath(HostedRepository repo)
    {
        ArgumentNullException.ThrowIfNull(repo);
        if (repo.Host.ToLowerInvariant() != Host)
            throw HostingError.WrongHost(repo.Host);
        if (repo.Path.Count != 2 || repo.Path.Any(segment => segment is "" or "." or ".."))
            throw HostingError.ValidationFailed($"not a repository path: {string.Join("/", repo.Path)}");
        return ["repositories", .. repo.Path];
    }

    /// <summary>Swift's <c>try? repoPath(repo)</c>: the path, or null where <see cref="RepoPath"/> refuses
    /// it.</summary>
    private static string[]? TryRepoPath(HostedRepository repo)
    {
        try
        {
            return RepoPath(repo);
        }
        catch (HostingError)
        {
            return null;
        }
    }

    private static string[] PullRequestPath(int number, HostedRepository repo) =>
        [.. RepoPath(repo), "pullrequests", Text(number)];

    /// <summary>
    /// <see cref="ApiBase"/> plus <paramref name="segments"/>, each percent-encoded as one path segment, and
    /// <paramref name="query"/> in order (a name may repeat), with <c>+</c> as <c>%2B</c> so it never reads as a space.
    /// A segment that is <c>.</c> or <c>..</c> is refused: System.Uri would fold it, moving the request (and the token)
    /// elsewhere on the origin.
    /// </summary>
    private static Uri Url(IEnumerable<string> segments, IReadOnlyList<(string Name, string Value)>? query = null)
    {
        var text = new StringBuilder(ApiBaseText);
        foreach (var segment in segments)
        {
            if (segment is "." or "..")
                throw HostingError.ValidationFailed($"not a path segment: {segment}");
            text.Append('/').Append(Encoded(segment, PathSegmentAllowed));
        }

        if (query is { Count: > 0 })
        {
            text.Append('?').AppendJoin('&', query.Select(item =>
                $"{Encoded(item.Name, QueryValueAllowed)}={Encoded(item.Value, QueryValueAllowed)}"));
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

    /// <summary>Whether <paramref name="url"/> is under <see cref="ApiBase"/>: the same origin, its path <c>/2.0</c>
    /// plus whole segments, none of them <c>.</c> or <c>..</c> (percent-decoded), so <c>/2.0evil</c> or
    /// <c>/2.0/../x</c> is not.</summary>
    private bool IsUnderApiBase(Uri url) =>
        HostingHttp.IsSameOrigin(url, ApiBase) && HostingHttp.IsPath(url, ApiBase.AbsolutePath);

    private async Task<T> GetAsync<T>(Uri url, CancellationToken cancellationToken)
    {
        var answer = await PerformAsync(HttpMethod.Get, url, null, cancellationToken).ConfigureAwait(false);
        return HostingHttp.Decode<T>(answer.Body);
    }

    /// <summary><paramref name="body"/> as JSON (<c>Content-Type: application/json</c>), sent with
    /// <paramref name="method"/>; the answer read as <typeparamref name="T"/>.</summary>
    private async Task<T> SendAsync<T>(HttpMethod method, Uri url, object body, CancellationToken cancellationToken)
    {
        var answer = await PerformAsync(method, url, Json(body), cancellationToken).ConfigureAwait(false);
        return HostingHttp.Decode<T>(answer.Body);
    }

    private static byte[] Json(object body) => JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), HostingHttp.JsonOptions);

    /// <summary>Follows each page's <c>next</c> from <paramref name="first"/> (with <c>pagelen=50</c>), one after
    /// another, up to <paramref name="maxPages"/> (default <see cref="MaxPages"/>) pages. A next URL outside
    /// <see cref="ApiBase"/> throws: following it would send the token there.</summary>
    private async Task<IReadOnlyList<T>> ListAsync<T>(Uri first, CancellationToken cancellationToken, int? maxPages = null)
    {
        var cap = maxPages ?? MaxPages;
        var separator = first.Query.Length == 0 ? "?" : "&";
        Uri? next = new(first.AbsoluteUri + separator + "pagelen=50", UriKind.Absolute);
        var result = new List<T>();
        var pages = 0;
        while (next is { } url && pages < cap)
        {
            var page = await GetAsync<BitbucketPage<T>>(url, cancellationToken).ConfigureAwait(false);
            result.AddRange(page.Values ?? []);
            pages++;
            next = null;
            if (page.Next is { } text)
            {
                if (!Uri.TryCreate(text, UriKind.Absolute, out var link) || !IsUnderApiBase(link))
                    throw HostingError.InvalidResponse("a next-page link to another host");
                next = link;
            }
        }

        return result;
    }

    /// <summary>
    /// The one place a request is made and the token attached, only to a URL under <see cref="ApiBase"/>. A 401 asks the
    /// provider for a refreshed token and retries once; a second 401 is <see cref="HostingErrorKind.Unauthorized"/>. A
    /// write (any method but <c>GET</c>) drops the running comments read of the pull request it is under once it
    /// returned. A non-2xx answer throws its <see cref="HostingHttp.Error"/>.
    /// </summary>
    private async Task<HostingResponse> PerformAsync(
        HttpMethod method, Uri url, byte[]? json, CancellationToken cancellationToken, string accept = "application/json")
    {
        if (!IsUnderApiBase(url))
            throw HostingError.InvalidResponse("a URL outside the API");
        try
        {
            var token = await _token(null, cancellationToken).ConfigureAwait(false);
            var answer = await LoadAsync(method, url, json, accept, token, cancellationToken).ConfigureAwait(false);
            if (answer.StatusCode == 401)
            {
                var renewed = await _token(token, cancellationToken).ConfigureAwait(false);
                answer = await LoadAsync(method, url, json, accept, renewed, cancellationToken).ConfigureAwait(false);
            }

            return answer.StatusCode is >= 200 and < 300 ? answer : throw HostingHttp.Error(answer);
        }
        finally
        {
            if (method != HttpMethod.Get)
                _memo.CommentLoads.Forget(url);
        }
    }

    /// <summary><paramref name="method"/> to <paramref name="url"/> with Bitbucket's headers, <paramref name="token"/>
    /// in <c>Authorization</c> only, and <paramref name="json"/> as an <c>application/json</c> body when given; through
    /// <see cref="HostingHttp.LoadAsync"/>'s redirect guard (under <c>/2.0</c>), without the ETag store (as on the Mac).
    /// A token that cannot go in a header is <see cref="HostingErrorKind.InvalidToken"/>, unsent.</summary>
    private async Task<HostingResponse> LoadAsync(
        HttpMethod method, Uri url, byte[]? json, string accept, string token, CancellationToken cancellationToken)
    {
        if (!HostingHttp.IsUsableToken(token))
            throw HostingError.InvalidToken();
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        request.Headers.TryAddWithoutValidation("User-Agent", "Histq");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        if (json is not null)
        {
            request.Content = new ByteArrayContent(json);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        return await HostingHttp.LoadAsync(request, _client, ApiBase.AbsolutePath, null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The end of a read started beside the method's own (a Swift <c>async let</c> at scope exit): when it
    /// still runs, it is cancelled, then awaited, so no request outlives the method; its failure is dropped (the method
    /// already failed, or never needed its value).</summary>
    private static async Task EndSideReadAsync(Task side, CancellationTokenSource cancel)
    {
        if (!side.IsCompleted)
            await cancel.CancelAsync().ConfigureAwait(false);
        try
        {
            await side.ConfigureAwait(false);
        }
        catch (Exception error) when (error is HostingError or OperationCanceledException)
        {
        }
    }

    /// <summary>Swift's <c>try?</c> of a read: its value, or null when it fails with a
    /// <see cref="HostingError"/>.</summary>
    private static async Task<T?> TryAsync<T>(Func<Task<T>> read)
        where T : class
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (HostingError)
        {
            return null;
        }
    }

    /// <summary>The answer of <c>GET /user/workspaces/{ws}/permissions/repositories</c>: only the permissions.</summary>
    private static class PermissionJson
    {
        internal sealed record Permission([property: JsonPropertyName("permission")] string? Value = null);

        internal sealed record Page([property: JsonPropertyName("values")] IReadOnlyList<Permission>? Values = null);
    }
}
