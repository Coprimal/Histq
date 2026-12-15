// Bitbucket Data Center (a server of its own, REST API 1.0). A repository is `<project key>/<repo slug>`, or
// `~<user>/<repo slug>` for a personal one: a HostedRepository's `Path` is exactly those two segments. The instance may
// live under a context path (`https://host/bitbucket`), kept as the account's base path, never in `Path`.
//
// The HttpClient is injected, so tests serve inline JSON through a stub handler and never reach the network. The token
// (a personal HTTP access token) is a secret: the client asks its provider for it on every request, and after a 401
// asks once more with the refused token and retries that request once. It only ever goes in the
// `Authorization: Bearer` header of a request under `ApiBase` (`https://host[/ctx]/rest/api/latest`),
// `BuildStatusBase` (`.../rest/build-status/latest`) or `BranchUtilsBase` (`.../rest/branch-utils/latest`): a redirect
// to another origin or outside the request's base is not followed, no error or description holds it, and ToString
// shows only the host and base path.
//
// This file has the client itself, its hosts and remote URLs, the repository-wide reads, the refusals of what Data
// Center lacks, the diff prefixes and the request plumbing every request goes through (headers, the 401 retry,
// paging); BitbucketDCClient.PullRequests.cs has the pull request reads and writes, comments, threads, history entries,
// tasks and merge checks.
//
// Ported from BitbucketDCClient.swift at 76522de. Differences from the Swift struct:
// - A sealed class with an init-only `MaxPages`; the clone picker's 60 pages go to the paging loop as an argument
//   instead of a modified copy. The memo is one object per client (Swift copies share theirs).
// - Windows-only refusal, as GitLabClient's: System.Uri folds `.` and `..` path segments where Foundation sends them as
//   they are, so a request path segment that is `.` or `..` (a participant slug or a branch's project key the server
//   gave included) is refused unsent (ValidationFailed).
// - The shared reads of one detail load (the pull request, its activities) run without any caller's cancellation, as
//   the Mac's unstructured tasks do; a caller that gives up stops waiting (WaitAsync) without failing the others.
// - A Swift `try?` (the strategies read, the re-read after a refused merge, the branch delete after a merge) skips a
//   HostingError only; the caller's cancellation is still thrown.
// - Request bodies the Swift methods declare locally are records nested in a holder per method; they are
//   semantically (not byte) equal to Swift's JSONEncoder output.
// - A Data Center timestamp outside DateTimeOffset's range reads as no date (Swift's Date takes any value).
// - `basePathSegments` is GitLabClient.BasePathSegments (DeviceFlow's); `files(fromDiff:)` is
//   HostedPullRequestFile.FromDiff.
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Histq.Core;

/// <summary>A Bitbucket Data Center client for one host, base path (context path) and token provider.</summary>
public sealed partial class BitbucketDCClient : IHostingProvider
{
    /// <summary>The characters Foundation's <c>urlPathAllowed</c> keeps but <c>/</c>, besides ASCII letters and
    /// digits: what a path segment keeps unencoded (a <c>/</c> in a segment is encoded).</summary>
    private const string PathSegmentAllowed = "-._~!$&'()*+,;=:@";

    /// <summary>The characters a request's query name or value keeps unencoded, besides ASCII letters and digits:
    /// Foundation's <c>urlQueryAllowed</c> without the item separators <c>&amp;</c> and <c>=</c>, and without <c>+</c>,
    /// which the Mac sends as <c>%2B</c> so it never reads as a space.</summary>
    private const string QueryAllowed = "-._~!$'()*,;:@/?";

    /// <summary>A web query value's characters, besides ASCII letters and digits: <c>-</c>, <c>.</c>, <c>_</c> and
    /// <c>~</c> (so <c>/</c> is <c>%2F</c>).</summary>
    private const string WebQueryValueAllowed = "-._~";

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly HostingTokenProvider _token;

    private readonly HttpClient _client;

    /// <summary>The account's entries in HostingCache (repository-wide lists); null keeps none. Never an ETag store:
    /// the Mac's Data Center reads are always fresh.</summary>
    private readonly HostingCacheKey? _cacheKey;

    /// <summary><see cref="ApiBase"/> as text, without a trailing <c>/</c>.</summary>
    private readonly string _apiBaseText;

    private readonly string _buildStatusBaseText;
    private readonly string _branchUtilsBaseText;

    /// <summary>What the client remembers between calls (one per client).</summary>
    private readonly Memo _memo = new();

    /// <summary>
    /// A client of <paramref name="host"/> (with an optional port) under <paramref name="basePath"/> (the context path:
    /// <c>bitbucket</c> for <c>https://example.com/bitbucket</c>, null or empty at the root), through
    /// <paramref name="client"/> (default <see cref="HostingHttp.Client"/>), asking <paramref name="token"/> for the
    /// token on every request. Throws <see cref="HostingError"/> <see cref="HostingErrorKind.InvalidHost"/> for a host
    /// or base path that is not plain.
    /// </summary>
    public BitbucketDCClient(
        HostingTokenProvider token, string host, string? basePath = null, HttpClient? client = null,
        HostingCacheKey? cacheKey = null)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(host);
        if (HostingHttp.ValidatedHost(host) is not { } validated
            || GitLabClient.BasePathSegments(basePath) is not { } segments)
        {
            throw HostingError.InvalidHost(host);
        }

        var root = $"https://{validated}" + string.Concat(segments.Select(segment => "/" + segment));
        if (!Uri.TryCreate(root + "/rest/api/latest", UriKind.Absolute, out var apiBase)
            || !Uri.TryCreate(root + "/rest/build-status/latest", UriKind.Absolute, out var buildStatusBase)
            || !Uri.TryCreate(root + "/rest/branch-utils/latest", UriKind.Absolute, out var branchUtilsBase))
        {
            throw HostingError.InvalidHost(host);
        }

        Host = validated;
        BasePath = segments;
        ApiBase = apiBase;
        BuildStatusBase = buildStatusBase;
        BranchUtilsBase = branchUtilsBase;
        _apiBaseText = root + "/rest/api/latest";
        _buildStatusBaseText = root + "/rest/build-status/latest";
        _branchUtilsBaseText = root + "/rest/branch-utils/latest";
        _token = token;
        _client = client ?? HostingHttp.Client;
        _cacheKey = cacheKey;
    }

    /// <summary>The lowercase host the client talks to, with an optional port.</summary>
    public string Host { get; }

    /// <summary>The context path Bitbucket lives under on <see cref="Host"/>, as segments; empty at the root.</summary>
    public IReadOnlyList<string> BasePath { get; }

    /// <summary><c>https://&lt;host&gt;[/&lt;basePath&gt;]/rest/api/latest</c>.</summary>
    public Uri ApiBase { get; }

    /// <summary><c>https://&lt;host&gt;[/&lt;basePath&gt;]/rest/build-status/latest</c>: the builds' summary of a
    /// commit.</summary>
    public Uri BuildStatusBase { get; }

    /// <summary><c>https://&lt;host&gt;[/&lt;basePath&gt;]/rest/branch-utils/latest</c>: deleting the source branch
    /// after a merge.</summary>
    public Uri BranchUtilsBase { get; }

    /// <summary>The most pages one list follows (100 items each), so a huge instance cannot keep a list
    /// loading.</summary>
    public int MaxPages { get; init; } = 10;

    public override string ToString() => $"BitbucketDCClient({string.Join("/", BasePath.Prepend(Host))})";

    /// <summary>
    /// What the client remembers between calls: the instance's version (read by <see cref="CurrentUserAsync"/>, it
    /// gates <see cref="HostingCapabilities.Draft"/>), the token's user's slug (participant writes take it), and the
    /// pull request of each thread it mapped (for <see cref="SetReviewThreadAsync"/>, which gets the thread only).
    /// <c>ActivityLoads</c> and <c>PullRequestLoads</c> hold the running activities and pull request reads of each pull
    /// request (its percent-encoded URL path), so the reads of one detail load share them (the activities' pages once
    /// for its comments, threads and history; the pull request once for itself and its reviews); a write under the
    /// pull request drops them (<see cref="PerformAsync"/>).
    /// </summary>
    private sealed class Memo
    {
        public readonly Lock Lock = new();
        public string? Version;
        public string? UserSlug;
        public readonly Dictionary<long, (string[] Path, int Number)> PullRequestByThread = [];
        public readonly InFlightLoads<IReadOnlyList<BitbucketDCActivity>> ActivityLoads = new();
        public readonly InFlightLoads<BitbucketDCPullRequest> PullRequestLoads = new();
    }

    // Remote URLs and ids

    /// <summary>The repository of a Bitbucket Data Center remote URL on an instance at the host's root.</summary>
    public static HostedRepository? RepositoryFromRemoteUrl(string url) => RepositoryFromRemoteUrl(url, null);

    /// <summary>
    /// The repository of a Bitbucket Data Center remote URL:
    /// <c>https://[user@]host[:port][/&lt;basePath&gt;]/scm/PROJ/repo[.git]</c> (the instance's
    /// <paramref name="basePath"/> is stripped, then <c>scm</c>), or <c>ssh://git@host[:port]/PROJ/repo[.git]</c> and
    /// the scp-like form, which carry neither. Exactly a project key (or <c>~user</c>) and a repository, each ASCII
    /// letters, digits, <c>-</c>, <c>_</c> and <c>.</c>, case kept. A remote with a password, another prefix or more
    /// segments is null.
    /// </summary>
    public static HostedRepository? RepositoryFromRemoteUrl(string url, string? basePath)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (RemoteUrl.Parse(url) is not { HasPassword: false } remote
            || GitLabClient.BasePathSegments(basePath) is not { } basis)
        {
            return null;
        }

        IReadOnlyList<string> path = remote.Segments;
        if (url.ToLowerInvariant().StartsWith("https://", StringComparison.Ordinal))
        {
            string[] prefix = [.. basis, "scm"];
            if (path.Count < prefix.Length || !path.Take(prefix.Length).SequenceEqual(prefix, StringComparer.Ordinal))
                return null;
            path = [.. path.Skip(prefix.Length)];
        }

        if (path.Count != 2 || !IsSafeSegment(path[0].StartsWith('~') ? path[0][1..] : path[0])
            || !IsSafeSegment(path[1]))
        {
            return null;
        }

        return new HostedRepository(remote.Host, path);
    }

    private static bool IsSafeSegment(string text) =>
        text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>The same synthetic id for the same key on every call (no probing), for values without a numeric
    /// id.</summary>
    internal static long StableID(string kind, string key) => new SyntheticIds().Id(kind, key);

    /// <summary>A Data Center timestamp (milliseconds since 1970) as a date; null without one, or outside the dates
    /// DateTimeOffset holds.</summary>
    internal static DateTimeOffset? Date(double? milliseconds)
    {
        const double Min = -62_135_596_800_000; // 0001-01-01
        const double Max = 253_402_300_799_999; // 9999-12-31
        if (milliseconds is not { } value || double.IsNaN(value) || value < Min || value > Max)
            return null;
        return DateTimeOffset.UnixEpoch.AddTicks((long)Math.Round(value * TimeSpan.TicksPerMillisecond));
    }

    /// <summary>Whether <paramref name="version"/> (<c>8.19.1</c>) is 8.18 or later, where pull requests can be drafts;
    /// false when unknown or not a version.</summary>
    internal static bool SupportsDraft(string? version)
    {
        if (version is null)
            return false;
        var parts = version.Split('.');
        if (parts.Length < 2 || LeadingNumber(parts[0]) is not { } major || LeadingNumber(parts[1]) is not { } minor)
            return false;
        return major > 8 || (major == 8 && minor >= 18);
    }

    /// <summary>Swift's <c>Int(text.prefix { $0.isASCII &amp;&amp; $0.isNumber })</c>: the leading ASCII digits as a
    /// number; null when there are none or they overflow.</summary>
    private static long? LeadingNumber(string text)
    {
        var digits = text.TakeWhile(char.IsAsciiDigit).Count();
        return long.TryParse(text.AsSpan(0, digits), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    // Provider

    public HostingKind Kind => HostingKind.BitbucketDataCenter;

    /// <summary>No labels, assignees or issues (Data Center has reviewers only and no issue tracker), no reactions (no
    /// public read of them), a new inline comment on one line only, and no merged box's Delete branch (the app offers it
    /// only with GitHub's push right). <see cref="HostingCapabilities.Draft"/> only once
    /// <see cref="CurrentUserAsync"/> read a version of 8.18 or later.</summary>
    public HostingCapabilities Capabilities
    {
        get
        {
            var capabilities = HostingCapabilities.RequestChanges | HostingCapabilities.ResolveThreads
                | HostingCapabilities.Reopen | HostingCapabilities.ReviewRequests | HostingCapabilities.GeneralReplies
                | HostingCapabilities.ResolveGeneralThreads | HostingCapabilities.EditComments
                | HostingCapabilities.DeleteComments | HostingCapabilities.NewInlineComments
                | HostingCapabilities.TimelineEvents | HostingCapabilities.Tasks | HostingCapabilities.MergeChecks
                | HostingCapabilities.EditDescription;
            string? version;
            lock (_memo.Lock)
                version = _memo.Version;
            return SupportsDraft(version) ? capabilities | HostingCapabilities.Draft : capabilities;
        }
    }

    /// <summary><c>no-ff</c>, <c>squash</c> and <c>rebase-no-ff</c>, where the repository's strategies cannot be read (a
    /// pull request's own <c>AllowedMergeMethods</c> lists them otherwise).</summary>
    public IReadOnlySet<HostedMergeMethod> MergeMethods { get; } =
        new HashSet<HostedMergeMethod> { HostedMergeMethod.Merge, HostedMergeMethod.Squash, HostedMergeMethod.Rebase };

    /// <summary>Delete source branch (<c>deleteSourceBranch</c>), a call of its own after the merge.</summary>
    public IReadOnlySet<HostedMergeOption> SupportedMergeOptions { get; } =
        new HashSet<HostedMergeOption> { HostedMergeOption.DeleteSourceBranch };

    /// <summary>The source branch, <c>refs/heads/&lt;branch&gt;</c> of the repository's own remote, for a pull request
    /// from the same repository (its head has an <c>owner:branch</c> label). The pull request refs Data Center keeps are
    /// not documented, so a fork's branch cannot be fetched from that remote.</summary>
    public HostedCheckout Checkout(HostedPullRequest pullRequest)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        if (pullRequest.Head.Label is null || pullRequest.Head.Ref.Length == 0)
            return new HostedCheckout.Unavailable("Pull requests from forks can't be checked out here");
        return new HostedCheckout.Ref("heads/" + pullRequest.Head.Ref);
    }

    /// <summary>
    /// <c>https://&lt;host&gt;[/&lt;basePath&gt;]/projects/&lt;P&gt;/repos/&lt;r&gt;</c>
    /// (<c>users/&lt;user&gt;/repos/&lt;r&gt;</c> for a <c>~user</c> key), then <c>browse</c>,
    /// <c>browse?at=refs%2Fheads%2F&lt;branch&gt;</c>, <c>commits/&lt;sha&gt;</c> or <c>pull-requests/&lt;n&gt;</c>, each
    /// segment percent-encoded. Null for an issue, a repository on another host or not key/repo, an empty, <c>.</c> or
    /// <c>..</c> segment, or a sha that is not hex.
    /// </summary>
    public Uri? WebURL(HostedWebTarget target, HostedRepository repo)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(repo);
        if (repo.Host.ToLowerInvariant() != Host || repo.Path.Count != 2)
            return null;
        var key = repo.Path[0];
        List<string> segments = key.StartsWith('~')
            ? ["users", key[1..], "repos", repo.Path[1]]
            : ["projects", key, "repos", repo.Path[1]];
        var query = "";
        switch (target)
        {
            case HostedWebTarget.Repository:
                segments.Add("browse");
                break;
            case HostedWebTarget.Branch branch:
                if (branch.Name.Length == 0)
                    return null;
                segments.Add("browse");
                query = "?at=" + Encoded("refs/heads/" + branch.Name, WebQueryValueAllowed);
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

        segments.InsertRange(0, BasePath);
        if (segments.Any(segment => segment is "" or "." or ".."))
            return null;
        var text = $"https://{Host}/"
            + string.Join("/", segments.Select(segment => Encoded(segment, PathSegmentAllowed))) + query;
        return Uri.TryCreate(text, UriKind.Absolute, out var url) ? url : null;
    }

    /// <summary>
    /// <c>GET /application-properties</c> (with the token): its <c>X-AUSERNAME</c> header is the token's user, and its
    /// <c>version</c> is remembered (it gates <see cref="HostingCapabilities.Draft"/>). A 200 without the header means
    /// the token was not accepted: <see cref="HostingErrorKind.Unauthorized"/>. The user is then the entry of
    /// <c>GET /users?filter=&lt;name&gt;</c> whose <c>name</c> is exactly the header's (raw or percent-decoded): a user
    /// slug may differ from the username.
    /// </summary>
    public async Task<HostedUser> CurrentUserAsync(CancellationToken cancellationToken = default)
    {
        var answer = await PerformAsync(HttpMethod.Get, Url(["application-properties"]), null, cancellationToken)
            .ConfigureAwait(false);
        BitbucketDCApplicationProperties? properties;
        try
        {
            properties = HostingHttp.Decode<BitbucketDCApplicationProperties>(answer.Body);
        }
        catch (HostingError)
        {
            properties = null;
        }

        lock (_memo.Lock)
            _memo.Version = properties?.Version;
        var header = answer.Header("X-AUSERNAME") ?? "";
        if (header.Length == 0)
            throw HostingError.Unauthorized();
        var decoded = PercentDecoded(header) ?? header;
        var users = await ListAsync<BitbucketDCUser>(Url(["users"], [("filter", decoded)]), cancellationToken)
            .ConfigureAwait(false);
        var user = users.FirstOrDefault(entry => entry.Name == header || entry.Name == decoded)
            ?? throw HostingError.InvalidResponse("could not read the signed-in user");
        lock (_memo.Lock)
            _memo.UserSlug = user.Slug ?? user.Name;
        return user.Hosted;
    }

    /// <summary><c>GET /repos?permission=REPO_READ</c>: every repository the token's user can read, sorted by full name,
    /// with its https clone link. Up to 60 pages (6000 repositories) rather than <see cref="MaxPages"/>: a clone picker
    /// must list all of them. A repository without an https <c>http</c> clone link naming it on this instance is left
    /// out.</summary>
    public async Task<IReadOnlyList<HostedCloneRepository>> UserRepositoriesAsync(
        CancellationToken cancellationToken = default)
    {
        var repos = await ListAsync<BitbucketDCRepository>(
            Url(["repos"], [("permission", "REPO_READ")]), cancellationToken, maxPages: 60).ConfigureAwait(false);
        return
        [
            .. repos.Select(CloneRepository).OfType<HostedCloneRepository>()
                .OrderBy(repository => repository.FullName.ToLowerInvariant(), StringComparer.Ordinal),
        ];
    }

    /// <summary>A repository with an https <c>http</c> clone link that names it on this instance.</summary>
    private HostedCloneRepository? CloneRepository(BitbucketDCRepository repository)
    {
        if (repository.Links?.Clones?.FirstOrDefault(link => link.Name == "http")?.Href is not { } link
            || !link.ToLowerInvariant().StartsWith("https://", StringComparison.Ordinal)
            || RepositoryFromRemoteUrl(link, string.Join("/", BasePath)) is not { } named || named.Host != Host)
        {
            return null;
        }

        var key = named.Path[0];
        return new HostedCloneRepository(
            repository.Id ?? StableID("repository", named.FullName), named.Name, named.FullName,
            new HostedUser(StableID("project", key), key), link, !(repository.Public ?? false),
            repository.Origin is null ? null : true);
    }

    // What Data Center lacks

    public Task<IReadOnlyList<HostedIssue>> IssuesAsync(
        HostedRepository repo, HostedListState state, CancellationToken cancellationToken = default) =>
        Task.FromException<IReadOnlyList<HostedIssue>>(NoIssues());

    public Task<HostedIssue> IssueAsync(int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Task.FromException<HostedIssue>(NoIssues());

    public Task<IReadOnlyList<HostedIssue>> AssignedOpenIssuesAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        Task.FromException<IReadOnlyList<HostedIssue>>(NoIssues());

    /// <summary>None: Data Center pull requests have no labels.</summary>
    public Task<IReadOnlyList<HostedLabel>> LabelsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<HostedLabel>>([]);

    /// <summary>None: Data Center pull requests have no assignees.</summary>
    public Task<IReadOnlyList<HostedUser>> AssignableUsersAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<HostedUser>>([]);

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

    private static HostingError NoIssues() => HostingError.ValidationFailed("Bitbucket issues are not supported");

    // Repository-wide reads

    /// <summary><c>GET {R}/default-branch</c>.</summary>
    public async Task<HostedRepositoryInfo> RepositoryInfoAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var branch = await HostingCache.Shared.ListAsync(
            _cacheKey, "repository", repo,
            () => GetAsync<BitbucketDCBranch>(Url([.. RepoPath(repo), "default-branch"]), cancellationToken))
            .ConfigureAwait(false);
        if (BranchName(branch.Id, branch.DisplayId) is not { Length: > 0 } name)
            throw HostingError.InvalidResponse("a repository without a default branch");
        return new HostedRepositoryInfo { FullName = repo.FullName, DefaultBranch = name };
    }

    /// <summary><c>GET /users?permission.1=REPO_READ&amp;permission.1.projectKey=…&amp;permission.1.repositorySlug=…</c>:
    /// the users who can read the repository, any of whom can be asked to review.</summary>
    public async Task<IReadOnlyList<HostedUser>> CollaboratorsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var path = RepoPath(repo);
        var users = await HostingCache.Shared.ListAsync(
            _cacheKey, "collaborators", repo,
            () => ListAsync<BitbucketDCUser>(
                Url(["users"],
                [
                    ("permission.1", "REPO_READ"), ("permission.1.projectKey", path[1]),
                    ("permission.1.repositorySlug", path[3]),
                ]),
                cancellationToken)).ConfigureAwait(false);
        return [.. users.Select(user => user.Hosted)];
    }

    // Diffs

    /// <summary>
    /// <paramref name="diff"/> with Data Center's <c>src://</c> and <c>dst://</c> path prefixes as git's <c>a/</c> and
    /// <c>b/</c> (which DiffReader reads), only on a file's header lines (<c>diff --git</c>, <c>---</c>, <c>+++</c> before
    /// its first <c>@@</c>), quoted names too. A diff with git's prefixes is unchanged.
    /// </summary>
    internal static byte[] GitPrefixes(byte[] diff)
    {
        ArgumentNullException.ThrowIfNull(diff);
        var inHeader = false;
        var result = new List<byte>(diff.Length);
        var first = true;
        foreach (var range in SplitLines(diff))
        {
            var line = diff[range];
            if (line.AsSpan().StartsWith("diff --git "u8))
            {
                inHeader = true;
                line = Swapping(line, 11, "src://"u8, "a/"u8);
                foreach (var marker in new[] { " \"dst://", " dst://" })
                {
                    var at = line.AsSpan().LastIndexOf(Encoding.ASCII.GetBytes(marker));
                    if (at < 0)
                        continue;
                    var end = at + marker.Length;
                    line = [.. line.AsSpan(0, end - 6), .. "b/"u8, .. line.AsSpan(end)];
                    break;
                }
            }
            else if (line.AsSpan().StartsWith("@@"u8))
            {
                inHeader = false;
            }
            else if (inHeader && line.AsSpan().StartsWith("--- "u8))
            {
                line = Swapping(line, 4, "src://"u8, "a/"u8);
            }
            else if (inHeader && line.AsSpan().StartsWith("+++ "u8))
            {
                line = Swapping(line, 4, "dst://"u8, "b/"u8);
            }

            if (!first)
                result.Add((byte)'\n');
            first = false;
            result.AddRange(line);
        }

        return [.. result];
    }

    /// <summary>The ranges of <paramref name="data"/>'s lines split on LF, empty ones kept (Swift's
    /// <c>split(separator:omittingEmptySubsequences: false)</c>).</summary>
    private static IEnumerable<Range> SplitLines(byte[] data)
    {
        var start = 0;
        for (var index = 0; index < data.Length; index++)
        {
            if (data[index] != (byte)'\n')
                continue;
            yield return start..index;
            start = index + 1;
        }

        yield return start..data.Length;
    }

    /// <summary><paramref name="line"/> with <paramref name="old"/> as <paramref name="replacement"/> where
    /// <paramref name="old"/> (or <c>"</c> and then <paramref name="old"/>) starts at byte <paramref name="offset"/>;
    /// else unchanged.</summary>
    private static byte[] Swapping(byte[] line, int offset, ReadOnlySpan<byte> old, ReadOnlySpan<byte> replacement)
    {
        var start = offset;
        if (start < line.Length && line[start] == (byte)'"')
            start++;
        if (start > line.Length || !line.AsSpan(start).StartsWith(old))
            return line;
        return [.. line.AsSpan(0, start), .. replacement, .. line.AsSpan(start + old.Length)];
    }

    // Shared mapping

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>A comment's or description's markdown as HTML (no mention links: Data Center's pages are not
    /// linked).</summary>
    private static string MarkdownHTML(string text) => MarkdownHtml.Html(text);

    /// <summary>The branch of a ref: <paramref name="id"/> without <c>refs/heads/</c>, else
    /// <paramref name="display"/>.</summary>
    private static string? BranchName(string? id, string? display) =>
        id is not null && id.StartsWith("refs/heads/", StringComparison.Ordinal) ? id["refs/heads/".Length..] : display;

    // Requests

    /// <summary><c>projects/&lt;key&gt;/repos/&lt;slug&gt;</c> for a repository on this instance named by exactly two
    /// segments, none empty, <c>.</c> or <c>..</c> (each is percent-encoded as one segment by <see cref="Url"/>; a
    /// <c>~user</c> key is used as given).</summary>
    private string[] RepoPath(HostedRepository repo)
    {
        ArgumentNullException.ThrowIfNull(repo);
        if (repo.Host.ToLowerInvariant() != Host)
            throw HostingError.WrongHost(repo.Host);
        if (repo.Path.Count != 2 || repo.Path.Any(segment => segment is "" or "." or ".."))
            throw HostingError.ValidationFailed($"not a repository path: {string.Join("/", repo.Path)}");
        return ["projects", repo.Path[0], "repos", repo.Path[1]];
    }

    /// <summary>Swift's <c>try? repoPath(repo)</c>: null where <see cref="RepoPath"/> refuses it.</summary>
    private string[]? TryRepoPath(HostedRepository repo)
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

    private string[] PullRequestPath(int number, HostedRepository repo) =>
        [.. RepoPath(repo), "pull-requests", Text(number)];

    /// <summary>Which base a URL is built under.</summary>
    private enum Base
    {
        Api,
        BuildStatus,
        BranchUtils,
    }

    /// <summary>
    /// <paramref name="under"/> (<see cref="ApiBase"/> by default) plus <paramref name="segments"/>, each
    /// percent-encoded as one path segment, and <paramref name="query"/> in its order, with <c>+</c> as <c>%2B</c> so it
    /// never reads as a space. A segment that is empty, <c>.</c> or <c>..</c> is refused (as <see cref="RepoPath"/>
    /// does): System.Uri would fold a dot segment, moving the request (and the token) elsewhere on the origin, and an
    /// empty one names another endpoint.
    /// </summary>
    private Uri Url(
        IEnumerable<string> segments, IReadOnlyList<(string Name, string Value)>? query = null, Base under = Base.Api)
    {
        var text = new StringBuilder(under switch
        {
            Base.BuildStatus => _buildStatusBaseText,
            Base.BranchUtils => _branchUtilsBaseText,
            _ => _apiBaseText,
        });
        foreach (var segment in segments)
        {
            if (segment is "" or "." or "..")
                throw HostingError.ValidationFailed($"not a path segment: {segment}");
            text.Append('/').Append(Encoded(segment, PathSegmentAllowed));
        }

        if (query is { Count: > 0 })
        {
            text.Append('?').AppendJoin('&', query.Select(item =>
                $"{Encoded(item.Name, QueryAllowed)}={Encoded(item.Value, QueryAllowed)}"));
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

    /// <summary>Foundation's <c>removingPercentEncoding</c>: every <c>%XX</c> becomes its byte and the bytes must be
    /// UTF-8; null for a <c>%</c> without two hex digits, bytes that are not UTF-8 or a lone surrogate.</summary>
    private static string? PercentDecoded(string text)
    {
        if (!text.Contains('%', StringComparison.Ordinal))
            return text;
        var bytes = new List<byte>(text.Length);
        Span<byte> encoded = stackalloc byte[4];
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '%')
            {
                if (i + 2 >= text.Length || !char.IsAsciiHexDigit(text[i + 1]) || !char.IsAsciiHexDigit(text[i + 2]))
                    return null;
                bytes.Add(Convert.FromHexString(text.AsSpan(i + 1, 2))[0]);
                i += 2;
                continue;
            }

            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed) != OperationStatus.Done)
                return null;
            bytes.AddRange(encoded[..rune.EncodeToUtf8(encoded)]);
            i += consumed - 1;
        }

        try
        {
            return new UTF8Encoding(false, true).GetString([.. bytes]);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>The percent-encoded path of the base <paramref name="url"/> is under (<see cref="ApiBase"/>,
    /// <see cref="BuildStatusBase"/> or <see cref="BranchUtilsBase"/>: the same origin, and that path plus whole
    /// segments, none <c>.</c> or <c>..</c>); null when it is under none.</summary>
    private string? BasePrefix(Uri url) =>
        new[] { ApiBase, BuildStatusBase, BranchUtilsBase }
            .FirstOrDefault(basis => HostingHttp.IsSameOrigin(url, basis) && HostingHttp.IsPath(url, basis.AbsolutePath))
            ?.AbsolutePath;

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

    private static byte[] Json(object body) =>
        JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), HostingHttp.JsonOptions);

    /// <summary>Reads <paramref name="first"/> page by page (<c>limit=100</c>, then <c>start</c> at each page's
    /// <c>nextPageStart</c>) until the last page, a <c>nextPageStart</c> that does not move forward, or
    /// <paramref name="maxPages"/> (default <see cref="MaxPages"/>) pages.</summary>
    private async Task<IReadOnlyList<T>> ListAsync<T>(
        Uri first, CancellationToken cancellationToken, int? maxPages = null)
    {
        var result = new List<T>();
        var separator = first.Query.Length == 0 ? "?" : "&";
        long start = 0;
        for (var pages = 0; pages < (maxPages ?? MaxPages); pages++)
        {
            var url = new Uri($"{first.AbsoluteUri}{separator}limit=100&start={Text(start)}", UriKind.Absolute);
            var page = await GetAsync<BitbucketDCPage<T>>(url, cancellationToken).ConfigureAwait(false);
            result.AddRange(page.Values ?? []);
            if (page.IsLastPage != false || page.NextPageStart is not { } next || next <= start)
                break;
            start = next;
        }

        return result;
    }

    /// <summary>
    /// The one place a request is made and the token attached, only to a URL under one of the three bases. A 401 asks
    /// the provider for the token again and retries once; a second 401 is <see cref="HostingErrorKind.Unauthorized"/>.
    /// A write (any method but <c>GET</c>) drops the running activities and pull request reads of the pull request it is
    /// under once it returned. A non-2xx answer throws its <see cref="HostingHttp.Error"/>.
    /// </summary>
    private async Task<HostingResponse> PerformAsync(
        HttpMethod method, Uri url, byte[]? json, CancellationToken cancellationToken, string accept = "application/json")
    {
        if (BasePrefix(url) is not { } prefix)
            throw HostingError.InvalidResponse("a URL outside the API");
        try
        {
            var token = await _token(null, cancellationToken).ConfigureAwait(false);
            var answer = await LoadAsync(method, url, json, accept, token, prefix, cancellationToken)
                .ConfigureAwait(false);
            if (answer.StatusCode == 401)
            {
                var renewed = await _token(token, cancellationToken).ConfigureAwait(false);
                answer = await LoadAsync(method, url, json, accept, renewed, prefix, cancellationToken)
                    .ConfigureAwait(false);
            }

            return answer.StatusCode is >= 200 and < 300 ? answer : throw HostingHttp.Error(answer);
        }
        finally
        {
            if (method != HttpMethod.Get)
            {
                _memo.ActivityLoads.Forget(url);
                _memo.PullRequestLoads.Forget(url);
            }
        }
    }

    /// <summary><paramref name="method"/> to <paramref name="url"/> with Data Center's headers, <paramref name="token"/>
    /// in <c>Authorization</c> only, and <paramref name="json"/> as an <c>application/json</c> body when given; a
    /// redirect is followed only on the same origin and under <paramref name="prefix"/>, the request's own base. No
    /// ETag store, as on the Mac. A token that cannot go in a header is <see cref="HostingErrorKind.InvalidToken"/>,
    /// unsent.</summary>
    private async Task<HostingResponse> LoadAsync(
        HttpMethod method, Uri url, byte[]? json, string accept, string token, string prefix,
        CancellationToken cancellationToken)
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

        return await HostingHttp.LoadAsync(request, _client, prefix, cacheKey: null, cancellationToken)
            .ConfigureAwait(false);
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
}
