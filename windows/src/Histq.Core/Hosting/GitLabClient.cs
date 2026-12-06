// GitLab's REST v4 API for gitlab.com and GitLab Self-Managed (`https://<host>[/<basePath>]/api/v4`), mapped into the
// hosted models. The HttpClient is injected, so tests serve inline JSON through a stub handler and never reach the
// network. A project is named by its URL-encoded full path (`group%2Fsub%2Fproject`); a HostedRepository's `Path` is
// that full path, relative to the instance's root (an account's base path is not part of it).
//
// The token is a secret: the client asks its provider for it on every request (a constant for a personal access
// token, a refresher for OAuth), and after a 401 asks once more with the refused token and retries that request once.
// It only ever goes in the `Authorization` header of a request under `ApiBase` (its origin and base path), or to
// `GraphQLUrl` exactly (requesting changes, note rights and awards, award and issue-thread mutations, which REST
// lacks): a next-page URL outside `ApiBase` is refused, a redirect to another origin or outside the base path is not
// followed, no error or description holds it, and ToString shows only the host and base path.
//
// This file has the client itself, its hosts and remote URLs, the project-wide reads, the issues, the shared mapping
// and the request plumbing every request goes through (headers, the 401 retry, paging); GitLabClient.MergeRequests.cs
// has the merge request reads and writes, GitLabClient.Discussions.cs the notes, threads, draft notes, awards and
// history entries.
//
// Ported from GitLabClient.swift at 76522de. Differences from the Swift struct:
// - A sealed class with an init-only `MaxPages` and `RebasePollDelays`; the clone picker's 30 pages go to the paging
//   loop as an argument instead of a modified copy. The memo is one object per client (Swift copies share theirs).
// - Windows-only refusal, as GitHubClient's: System.Uri folds `.` and `..` path segments where Foundation sends them as
//   they are, so a request path segment that is `.` or `..` is refused unsent (ValidationFailed).
// - Request and answer types the Swift methods declare locally are nested in a holder per method, so a decode error
//   names them as the Mac does ("unexpected JSON for Updated").
// - Swift `async let` reads start at once as tasks; one still running when its method ends is cancelled and awaited
//   first, as Swift does at scope exit. A `try?` read skips a HostingError only (the caller's cancellation is thrown by
//   the method's own read), as GitHubClient's side reads do.
// - The shared reads of one detail load (the merge request, its discussions, its approvals) run without any caller's
//   cancellation, as the Mac's unstructured tasks do; a caller that gives up stops waiting (WaitAsync) without failing
//   the others.
// - A GraphQL or merge error the host words is redacted, then cut to 500 text elements (DisplayText.Capped), as
//   GitHubClient's GraphQL errors.
// - `basePathSegments` is DeviceFlow.BasePathSegments (shared with the GitLab device flow); `hunk` is PrThreads.Hunk.
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>A GitLab (gitlab.com or Self-Managed) client for one host, base path and token provider.</summary>
public sealed partial class GitLabClient : IHostingProvider
{
    /// <summary>The characters Foundation's <c>urlPathAllowed</c> keeps but <c>/</c>, besides ASCII letters and
    /// digits: what a path segment keeps unencoded (a <c>/</c> in a project path or branch is encoded).</summary>
    private const string PathSegmentAllowed = "-._~!$&'()*+,;=:@";

    /// <summary>The characters a query item's name or value keeps unencoded, besides ASCII letters and digits:
    /// Foundation's <c>urlQueryAllowed</c> without the item separators <c>&amp;</c> and <c>=</c>, and without
    /// <c>+</c>, which the Mac sends as <c>%2B</c> (GitLab reads a bare <c>+</c> in a query as a space).</summary>
    private const string QueryValueAllowed = "-._~!$'()*,;:@/?";

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly HostingTokenProvider _token;

    private readonly HttpClient _client;

    /// <summary>The account's entries in HostingCache (ETags, repository-wide lists); null keeps none.</summary>
    private readonly HostingCacheKey? _cacheKey;

    /// <summary><see cref="ApiBase"/> as text, without a trailing <c>/</c>.</summary>
    private readonly string _apiBaseText;

    /// <summary>What the client remembers between calls (one per client).</summary>
    private readonly Memo _memo = new();

    /// <summary>
    /// A client of <paramref name="host"/> (<c>gitlab.com</c> or a Self-Managed host, with an optional port) under
    /// <paramref name="basePath"/> (the relative URL root: <c>gitlab</c> for <c>https://example.com/gitlab</c>, null or
    /// empty at the root), through <paramref name="client"/> (default <see cref="HostingHttp.Client"/>), asking
    /// <paramref name="token"/> for the token on every request. Throws <see cref="HostingError"/>
    /// <see cref="HostingErrorKind.InvalidHost"/> for a host or base path that is not plain.
    /// </summary>
    public GitLabClient(
        HostingTokenProvider token, string host = "gitlab.com", string? basePath = null, HttpClient? client = null,
        HostingCacheKey? cacheKey = null)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(host);
        if (HostingHttp.ValidatedHost(host) is not { } validated || BasePathSegments(basePath) is not { } segments)
            throw HostingError.InvalidHost(host);
        var root = $"https://{validated}" + string.Concat(segments.Select(segment => "/" + segment));
        if (!Uri.TryCreate(root + "/api/v4", UriKind.Absolute, out var apiBase)
            || !Uri.TryCreate(root + "/api/graphql", UriKind.Absolute, out var graphQLUrl))
        {
            throw HostingError.InvalidHost(host);
        }

        Host = validated;
        BasePath = segments;
        _apiBaseText = root + "/api/v4";
        ApiBase = apiBase;
        GraphQLUrl = graphQLUrl;
        _token = token;
        _client = client ?? HostingHttp.Client;
        _cacheKey = cacheKey;
    }

    /// <summary>The lowercase host the client talks to, with an optional port.</summary>
    public string Host { get; }

    /// <summary>The path GitLab lives under on <see cref="Host"/> (a relative URL root), as segments; empty at the
    /// root.</summary>
    public IReadOnlyList<string> BasePath { get; }

    /// <summary><c>https://&lt;host&gt;[/&lt;basePath&gt;]/api/v4</c>.</summary>
    public Uri ApiBase { get; }

    /// <summary><c>https://&lt;host&gt;[/&lt;basePath&gt;]/api/graphql</c>: the one URL outside <see cref="ApiBase"/>
    /// the token goes to, this exact path only.</summary>
    public Uri GraphQLUrl { get; }

    /// <summary>The most pages one list follows (100 items each), so a huge project cannot keep a list
    /// loading.</summary>
    public int MaxPages { get; init; } = 10;

    /// <summary>The waits between the reads of a merge request while GitLab rebases its source branch
    /// (<see cref="RebaseSourceBranchAsync"/>): short first, longer later, about a minute in all; past the last one the
    /// rebase is reported as still running.</summary>
    public IReadOnlyList<TimeSpan> RebasePollDelays { get; init; } =
    [
        TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(15),
    ];

    public override string ToString() => $"GitLabClient({string.Join("/", BasePath.Prepend(Host))})";

    /// <summary>
    /// What the client remembers between calls: the token's user id, the merge request of each head sha it mapped (for
    /// <see cref="CheckRunsAsync"/>, which gets a sha only), the last head of each merge request (for approving), the
    /// merge request of each thread it mapped (for <see cref="SetReviewThreadAsync"/>, which gets the thread only), and
    /// the discussion of each diff note it mapped (for a reply without a <c>HostKey</c>). <c>ThreadLoads</c> holds the
    /// running discussions load of each item (its item key), so the reads of one detail load share it: removed when it
    /// finishes and by a write on the item. <c>GlobalIDs</c> keeps the GraphQL global id of each note and discussion a
    /// load read (item key + <c>note</c>/<c>discussion</c> + REST id), which the award and issue resolve mutations take,
    /// and <c>ResolvableDiscussions</c> the general threads a load found resolvable. <c>ApprovalLoads</c> holds the
    /// running approvals read of each merge request, so the reviews and the approval box of one detail load share one
    /// <c>GET .../approvals</c>. <c>MergeRequestLoads</c> holds the running read of each merge request (its path), so
    /// the pull request, its threads' heads and the checks of one detail load share one
    /// <c>GET .../merge_requests/:iid</c>: dropped when it finishes and by a write under its path.
    /// </summary>
    private sealed class Memo
    {
        public readonly Lock Lock = new();
        public long? UserID;
        public readonly Dictionary<string, int> MergeRequestByHead = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> HeadByMergeRequest = new(StringComparer.Ordinal);
        public readonly Dictionary<string, (string ProjectID, int Iid)> MergeRequestByDiscussion = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> DiscussionByNote = new(StringComparer.Ordinal);
        public readonly KeyedLoads<GitLabThreads> ThreadLoads = new();
        public readonly Dictionary<string, string> GlobalIDs = new(StringComparer.Ordinal);
        public readonly HashSet<string> ResolvableDiscussions = new(StringComparer.Ordinal);
        public readonly KeyedLoads<GitLabApprovals> ApprovalLoads = new();
        public readonly InFlightLoads<GitLabMergeRequest> MergeRequestLoads = new();
    }

    /// <summary>
    /// The running read of each key (the Mac memo's <c>threadLoads</c> and <c>approvalLoads</c>): a read still running
    /// for the key is joined, else a new one starts (outside every caller's context, no caller's cancellation), and it
    /// leaves when it finishes (only itself, never a newer read that replaced it after a write).
    /// <see cref="Forget"/> drops a key's read, so the next caller reads again.
    /// </summary>
    private sealed class KeyedLoads<TValue>
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, (object Token, Task<TValue> Task)> _loads = new(StringComparer.Ordinal);

        public Task<TValue> SharedAsync(string key, Func<Task<TValue>> load)
        {
            lock (_lock)
            {
                if (_loads.TryGetValue(key, out var running))
                    return running.Task;
                var token = new object();
                var task = Task.Run(async () =>
                {
                    try
                    {
                        return await load().ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (_lock)
                        {
                            if (_loads.TryGetValue(key, out var entry) && entry.Token == token)
                                _loads.Remove(key);
                        }
                    }
                });
                _loads[key] = (token, task);
                return task;
            }
        }

        public void Forget(string key)
        {
            lock (_lock)
            {
                _loads.Remove(key);
            }
        }
    }

    // Hosts and remote URLs

    /// <summary>A base path's segments (outer <c>/</c> trimmed): letters, digits, <c>-</c>, <c>_</c>, <c>.</c> and
    /// <c>~</c>, never empty, <c>.</c> or <c>..</c>; null for anything else, empty for null or an empty path
    /// (<see cref="DeviceFlow.BasePathSegments"/>, shared with the device flow).</summary>
    internal static IReadOnlyList<string>? BasePathSegments(string? basePath) => DeviceFlow.BasePathSegments(basePath);

    /// <summary>The project of a GitLab remote URL on an instance at the host's root.</summary>
    public static HostedRepository? RepositoryFromRemoteUrl(string url) => RepositoryFromRemoteUrl(url, null);

    /// <summary>
    /// The project of a GitLab remote URL (the forms of <see cref="RemoteUrl"/>): its whole path, subgroups included,
    /// at least a namespace and a project, each segment ASCII letters, digits, <c>-</c>, <c>_</c> and <c>.</c>. An https
    /// URL must start with the instance's <paramref name="basePath"/>, which is stripped; an ssh one never carries it.
    /// Anything else is null.
    /// </summary>
    public static HostedRepository? RepositoryFromRemoteUrl(string url, string? basePath)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (RemoteUrl.Parse(url) is not { } remote || BasePathSegments(basePath) is not { } basis)
            return null;
        IReadOnlyList<string> path = remote.Segments;
        if (url.ToLowerInvariant().StartsWith("https://", StringComparison.Ordinal))
        {
            if (path.Count < basis.Count || !path.Take(basis.Count).SequenceEqual(basis, StringComparer.Ordinal))
                return null;
            path = [.. path.Skip(basis.Count)];
        }

        if (path.Count < 2 || !path.All(segment => IsSafeSegment(segment, "-_.")))
            return null;
        return new HostedRepository(remote.Host, path);
    }

    private static bool IsSafeSegment(string text, string extra) =>
        text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || extra.Contains(c, StringComparison.Ordinal));

    // Provider

    public HostingKind Kind => HostingKind.GitLab;

    /// <summary>All of them: requesting changes through GraphQL (REST has it only through draft notes), and revoking an
    /// approval, which GitHub lacks.</summary>
    public HostingCapabilities Capabilities =>
        HostingCapabilities.Labels | HostingCapabilities.Assignees | HostingCapabilities.Issues
        | HostingCapabilities.RequestChanges | HostingCapabilities.ResolveThreads | HostingCapabilities.Draft
        | HostingCapabilities.Reopen | HostingCapabilities.ReviewRequests | HostingCapabilities.Unapprove
        | HostingCapabilities.GeneralReplies | HostingCapabilities.ResolveGeneralThreads
        | HostingCapabilities.EditComments | HostingCapabilities.DeleteComments | HostingCapabilities.Reactions
        | HostingCapabilities.NewInlineComments | HostingCapabilities.MultiLineInlineComments
        | HostingCapabilities.ItemReactions | HostingCapabilities.RebaseSourceBranch | HostingCapabilities.StartThreads
        | HostingCapabilities.TimelineEvents | HostingCapabilities.EditDescription | HostingCapabilities.PendingReviews
        | HostingCapabilities.Suggestions | HostingCapabilities.ApplySuggestions
        | HostingCapabilities.EditPendingComments;

    /// <summary>Deleting the source branch once merged (<c>should_remove_source_branch</c>).</summary>
    public IReadOnlySet<HostedMergeOption> SupportedMergeOptions { get; } =
        new HashSet<HostedMergeOption> { HostedMergeOption.DeleteSourceBranch };

    /// <summary>What <c>PUT .../merge</c> does: a merge (commit or fast-forward, as the project is set up) or a squash.
    /// A rebase is its own endpoint, not a merge method.</summary>
    public IReadOnlySet<HostedMergeMethod> MergeMethods { get; } =
        new HashSet<HostedMergeMethod> { HostedMergeMethod.Merge, HostedMergeMethod.Squash };

    /// <summary>GitLab's default emoji reactions, as its picker shows them first. Any other emoji name a note already
    /// has still shows in its <c>Reactions</c>.</summary>
    public IReadOnlyList<string> ReactionKinds { get; } =
        ["thumbsup", "thumbsdown", "laughing", "tada", "confused", "heart", "rocket", "eyes"];

    /// <summary><c>merge-requests/&lt;iid&gt;/head</c>, the ref GitLab keeps for every merge request in the target
    /// project, forks' too.</summary>
    public HostedCheckout Checkout(HostedPullRequest pullRequest)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        return new HostedCheckout.Ref($"merge-requests/{Text(pullRequest.Number)}/head");
    }

    /// <summary>
    /// <c>https://&lt;host&gt;[/&lt;basePath&gt;]/&lt;path&gt;</c>, then <c>-/tree/&lt;branch&gt;</c> (a <c>/</c> in the
    /// branch splits it into segments), <c>-/commit/&lt;sha&gt;</c>, <c>-/merge_requests/&lt;iid&gt;</c> or
    /// <c>-/issues/&lt;iid&gt;</c>, each segment percent-encoded. Null for a project on another host than the client's,
    /// a path shorter than namespace/project, an empty, <c>.</c> or <c>..</c> segment, or a sha that is not hex.
    /// </summary>
    public Uri? WebURL(HostedWebTarget target, HostedRepository repo)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(repo);
        if (repo.Host.ToLowerInvariant() != Host || repo.Path.Count < 2)
            return null;
        List<string> segments = [.. repo.Path];
        switch (target)
        {
            case HostedWebTarget.Repository:
                break;
            case HostedWebTarget.Branch branch:
                segments.AddRange(["-", "tree"]);
                segments.AddRange(branch.Name.Split('/'));
                break;
            case HostedWebTarget.Commit commit:
                if (commit.Sha.Length == 0 || !commit.Sha.All(char.IsAsciiHexDigit))
                    return null;
                segments.AddRange(["-", "commit", commit.Sha]);
                break;
            case HostedWebTarget.PullRequest pull:
                segments.AddRange(["-", "merge_requests", Text(pull.Number)]);
                break;
            case HostedWebTarget.Issue issue:
                segments.AddRange(["-", "issues", Text(issue.Number)]);
                break;
        }

        segments.InsertRange(0, BasePath);
        if (segments.Any(segment => segment is "" or "." or ".."))
            return null;
        var text = $"https://{Host}/" + string.Join("/", segments.Select(segment => Encoded(segment, PathSegmentAllowed)));
        return Uri.TryCreate(text, UriKind.Absolute, out var url) ? url : null;
    }

    public async Task<HostedUser> CurrentUserAsync(CancellationToken cancellationToken = default)
    {
        var user = await GetAsync<GitLabUser>(Url(["user"]), cancellationToken).ConfigureAwait(false);
        lock (_memo.Lock)
            _memo.UserID = user.Id;
        return user.Hosted;
    }

    /// <summary>
    /// <c>GET /projects?membership=true&amp;simple=true</c>: the projects the token's user is a member of, sorted by full
    /// path. Up to 30 pages (3000 projects) rather than <see cref="MaxPages"/>: a clone picker must list all of them.
    /// The simple list may leave out <c>visibility</c>; such a project shows as not private.
    /// </summary>
    public async Task<IReadOnlyList<HostedCloneRepository>> UserRepositoriesAsync(
        CancellationToken cancellationToken = default)
    {
        var projects = await ListAsync<GitLabProject>(
            Url(["projects"], new Dictionary<string, string> { ["membership"] = "true", ["simple"] = "true" }),
            cancellationToken, maxPages: 30).ConfigureAwait(false);
        var result = new List<HostedCloneRepository>();
        foreach (var project in projects)
        {
            if (project.HttpUrlToRepo is not { } cloneURL)
                continue;
            var path = project.PathWithNamespace.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var owner = project.Namespace is { } space
                ? new HostedUser(space.Id, space.FullPath, space.AvatarUrl, space.WebUrl)
                : new HostedUser(0, string.Join("/", path.SkipLast(1)));
            result.Add(new HostedCloneRepository(
                project.Id, path.Length > 0 ? path[^1] : project.Name, project.PathWithNamespace, owner, cloneURL,
                project.Visibility is { } visibility && visibility != "public",
                project.ForkedFromProject is null ? null : true));
        }

        return [.. result.OrderBy(repository => repository.FullName.ToLowerInvariant(), StringComparer.Ordinal)];
    }

    // Issues

    public async Task<IReadOnlyList<HostedIssue>> IssuesAsync(
        HostedRepository repo, HostedListState state, CancellationToken cancellationToken = default)
    {
        var value = state == HostedListState.Open ? "opened" : state.RawValue;
        var issues = await ListAsync<GitLabIssue>(
            Url([.. ProjectPath(repo), "issues"],
                new Dictionary<string, string> { ["state"] = value, ["with_labels_details"] = "true" }),
            cancellationToken).ConfigureAwait(false);
        return [.. issues.Select(Issue)];
    }

    public async Task<HostedIssue> IssueAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Issue(await GetAsync<GitLabIssue>(Url([.. ProjectPath(repo), "issues", Text(number)]), cancellationToken)
            .ConfigureAwait(false));

    /// <summary>The project's open issues assigned to the token's user (<c>assignee_id</c>).</summary>
    public async Task<IReadOnlyList<HostedIssue>> AssignedOpenIssuesAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        var query = new Dictionary<string, string>
        {
            ["assignee_id"] = (await MyIDAsync(cancellationToken).ConfigureAwait(false)).ToString(CultureInfo.InvariantCulture),
            ["state"] = "opened",
            ["with_labels_details"] = "true",
        };
        var issues = await ListAsync<GitLabIssue>(Url([.. ProjectPath(repo), "issues"], query), cancellationToken)
            .ConfigureAwait(false);
        return [.. issues.Select(Issue)];
    }

    private HostedIssue Issue(GitLabIssue issue) => new()
    {
        Id = issue.Id,
        Number = issue.Iid,
        Title = issue.Title,
        State = IsOpen(issue.State) ? "open" : "closed",
        User = issue.Author?.Hosted,
        Body = issue.Description,
        BodyHTML = issue.Description is { } description ? MarkdownHTML(description) : null,
        HtmlURL = issue.WebUrl,
        Labels = issue.Labels?.Select(label => label.Hosted).ToList(),
        Assignees = issue.Assignees?.Select(user => user.Hosted).ToList(),
        Comments = issue.UserNotesCount,
        CreatedAt = GitLabDate.Parse(issue.CreatedAt),
        UpdatedAt = GitLabDate.Parse(issue.UpdatedAt),
        ClosedAt = GitLabDate.Parse(issue.ClosedAt),
        Milestone = issue.Milestone?.Hosted,
        TimeStats = issue.TimeStats?.Hosted,
        ViewerCanEditDescription = true,
    };

    // Project-wide reads

    /// <summary>With the project's merge rules: <c>merge_method</c> <c>merge</c> and <c>rebase_merge</c> add a merge
    /// commit, <c>ff</c> does not; <c>squash_option</c> as sent (an unknown value is null).</summary>
    public async Task<HostedRepositoryInfo> RepositoryInfoAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var project = await HostingCache.Shared.ListAsync(
            _cacheKey, "repository", repo,
            () => GetAsync<GitLabProject>(Url(ProjectPath(repo)), cancellationToken)).ConfigureAwait(false);
        if (project.DefaultBranch is not { } defaultBranch)
            throw HostingError.InvalidResponse("a project without a default branch");
        bool? mergeCommit = project.MergeMethod switch
        {
            "merge" or "rebase_merge" => true,
            "ff" => false,
            _ => null,
        };
        return new HostedRepositoryInfo
        {
            FullName = project.PathWithNamespace,
            DefaultBranch = defaultBranch,
            MergeCommit = mergeCommit,
            SquashOption = project.SquashOption is { } option ? HostedSquashOption.FromRawValue(option) : null,
        };
    }

    public async Task<IReadOnlyList<HostedLabel>> LabelsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var labels = await HostingCache.Shared.ListAsync(
            _cacheKey, "labels", repo,
            () => ListAsync<GitLabLabel>(Url([.. ProjectPath(repo), "labels"]), cancellationToken)).ConfigureAwait(false);
        return [.. labels.Select(label => label.Hosted)];
    }

    /// <summary><c>GET /projects/:id/users</c>: the users of the project, its groups' included.</summary>
    public async Task<IReadOnlyList<HostedUser>> AssignableUsersAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var users = await HostingCache.Shared.ListAsync(
            _cacheKey, "assignableUsers", repo,
            () => ListAsync<GitLabUser>(Url([.. ProjectPath(repo), "users"]), cancellationToken)).ConfigureAwait(false);
        return [.. users.Select(user => user.Hosted)];
    }

    /// <summary>
    /// <c>GET /projects/:id/members/all?user_ids[]=…</c>: the role of each of <paramref name="userIDs"/> on the project,
    /// its groups' members included (GitLab returns a user's highest access), by user id, in GitLab's words; at most
    /// 100 ids a request. A user who is not a member, or has an access level Histq does not know, is left out.
    /// </summary>
    public async Task<IReadOnlyDictionary<long, string>> MemberRolesAsync(
        IReadOnlyList<long> userIDs, HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userIDs);
        var ids = userIDs.Where(id => id > 0).Distinct().Order().ToList();
        var roles = new Dictionary<long, string>();
        if (ids.Count == 0)
            return roles;
        var path = Url([.. ProjectPath(repo), "members", "all"]).AbsoluteUri;
        for (var start = 0; start < ids.Count; start += 100)
        {
            var query = string.Join("&", ids.Skip(start).Take(100)
                .Select(id => "user_ids%5B%5D=" + id.ToString(CultureInfo.InvariantCulture)));
            var members = await ListAsync<GitLabMember>(new Uri(path + "?" + query, UriKind.Absolute), cancellationToken)
                .ConfigureAwait(false);
            foreach (var member in members)
            {
                if (RoleNames.TryGetValue(member.AccessLevel, out var role))
                    roles[member.Id] = role;
            }
        }

        return roles;
    }

    /// <summary>GitLab's access levels by name, as its page badges them.</summary>
    private static readonly Dictionary<int, string> RoleNames = new()
    {
        [10] = "Guest", [15] = "Planner", [20] = "Reporter", [25] = "Security Manager", [30] = "Developer",
        [40] = "Maintainer", [50] = "Owner",
    };

    /// <summary>The same users as <see cref="AssignableUsersAsync"/>: any of them can be asked to review.</summary>
    public Task<IReadOnlyList<HostedUser>> CollaboratorsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        AssignableUsersAsync(repo, cancellationToken);

    // Shared mapping

    /// <summary>The token's user's id, asked once (<c>GET /user</c>).</summary>
    private async Task<long> MyIDAsync(CancellationToken cancellationToken)
    {
        lock (_memo.Lock)
        {
            if (_memo.UserID is { } id)
                return id;
        }

        return (await CurrentUserAsync(cancellationToken).ConfigureAwait(false)).Id;
    }

    /// <summary><c>opened</c>, and <c>locked</c> (a merge request being merged), are open; <c>closed</c> and
    /// <c>merged</c> are not.</summary>
    private static bool IsOpen(string state) => state is "opened" or "locked";

    /// <summary>A note's or description's markdown as HTML, its <c>@username</c> mentions linked to their pages on this
    /// GitLab, as GitLab's page links them.</summary>
    private string MarkdownHTML(string text) => MarkdownHtml.Html(text, WebRoot);

    /// <summary><see cref="MarkdownHTML(string)"/>, each suggestion block with the lines it replaces
    /// (<paramref name="suggestionsFrom"/>, GitLab's <c>from_content</c> of each in the body's order) as its old
    /// lines.</summary>
    private string MarkdownHTML(string text, IReadOnlyList<string?> suggestionsFrom) =>
        MarkdownHtml.Html(text, WebRoot, suggestionsFrom: suggestionsFrom);

    /// <summary>A system note's markdown as HTML, its root-relative links (GitLab's "Compare with previous version",
    /// which carries the relative URL root) joined to the host. Only system notes: a comment's attachment link
    /// (<c>/uploads/&lt;secret&gt;/file</c>) is project-relative on GitLab's page, so it stays text there.</summary>
    private string SystemNoteHTML(string text) => MarkdownHtml.Html(text, WebRoot, $"https://{Host}");

    /// <summary><c>https://&lt;host&gt;[/&lt;basePath&gt;]</c>: the root of GitLab's pages.</summary>
    private string WebRoot => $"https://{Host}" + string.Concat(BasePath.Select(segment => "/" + segment));

    private static string? NoteURL(Uri? page, long id) =>
        page is null ? null : page.AbsoluteUri + "#note_" + id.ToString(CultureInfo.InvariantCulture);

    /// <summary>A plain note as a comment, with HTML from MarkdownHtml (REST notes have none).</summary>
    private HostedComment Comment(GitLabNote note, Uri? page) => new()
    {
        Id = note.Id,
        User = note.Author?.Hosted,
        Body = note.Body,
        BodyHTML = note.Body is { } body ? MarkdownHTML(body) : null,
        HtmlURL = NoteURL(page, note.Id),
        CreatedAt = GitLabDate.Parse(note.CreatedAt),
    };

    private static HostedWebTarget WebTarget(HostedItem item) => item switch
    {
        HostedItem.PullRequest pull => new HostedWebTarget.PullRequest(pull.Number),
        _ => new HostedWebTarget.Issue(item.Number),
    };

    /// <summary>The memo key of an item: the project's path, the item's kind and its iid.</summary>
    private string ItemKey(HostedItem item, HostedRepository repo) =>
        ProjectID(repo) + "\0" + (IsMergeRequest(item) ? "merge_requests" : "issues") + "\0" + Text(item.Number);

    private static bool IsMergeRequest(HostedItem item) => item is HostedItem.PullRequest;

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Swift's <c>String(text.prefix(500))</c> of a host's words, redacted first (as every hosting error
    /// text is).</summary>
    private static string HostWords(string text) => DisplayText.Capped(DisplayText.RedactSecrets(text), 500);

    // Requests

    /// <summary>The project's full path, the id GitLab's project endpoints take (URL-encoded as one segment by
    /// <see cref="Url"/>).</summary>
    private string ProjectID(HostedRepository repo)
    {
        ArgumentNullException.ThrowIfNull(repo);
        if (repo.Host.ToLowerInvariant() != Host)
            throw HostingError.WrongHost(repo.Host);
        if (repo.Path.Count < 2 || repo.Path.Any(segment => segment is "" or "." or ".."))
            throw HostingError.ValidationFailed($"not a project path: {string.Join("/", repo.Path)}");
        return string.Join("/", repo.Path);
    }

    /// <summary>Swift's <c>try? projectID(repo)</c>: the project's full path, or null where
    /// <see cref="ProjectID"/> refuses it.</summary>
    private string? TryProjectID(HostedRepository repo)
    {
        try
        {
            return ProjectID(repo);
        }
        catch (HostingError)
        {
            return null;
        }
    }

    private string[] ProjectPath(HostedRepository repo) => ["projects", ProjectID(repo)];

    /// <summary><c>projects/:id/merge_requests/:iid</c> or <c>projects/:id/issues/:iid</c>.</summary>
    private string[] ItemPath(HostedItem item, HostedRepository repo) =>
        [.. ProjectPath(repo), IsMergeRequest(item) ? "merge_requests" : "issues", Text(item.Number)];

    /// <summary>
    /// <see cref="ApiBase"/> plus <paramref name="segments"/>, each percent-encoded as one path segment, and
    /// <paramref name="query"/> sorted by name, with <c>+</c> as <c>%2B</c> (GitLab reads a bare <c>+</c> in a query as a
    /// space). A segment that is <c>.</c> or <c>..</c> is refused: System.Uri would fold it, moving the request (and the
    /// token) elsewhere on the origin.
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

    /// <summary>Whether <paramref name="url"/> is under <see cref="ApiBase"/>: the same origin, its path
    /// <see cref="ApiBase"/>'s plus whole segments, none of them <c>.</c> or <c>..</c> (percent-decoded), so
    /// <c>/api/v4evil</c> or <c>/api/v4/../x</c> is not.</summary>
    private bool IsUnderApiBase(Uri url) =>
        HostingHttp.IsSameOrigin(url, ApiBase) && HostingHttp.IsPath(url, ApiBase.AbsolutePath);

    /// <summary>Whether <paramref name="url"/> is <see cref="GraphQLUrl"/> itself: the same origin and exactly its path,
    /// no query, so <c>/api/graphqlx</c>, <c>/api/graphql/x</c> or anything else under <c>/api</c> is not.</summary>
    private bool IsGraphQLUrl(Uri url) =>
        HostingHttp.IsSameOrigin(url, GraphQLUrl) && url.AbsolutePath == GraphQLUrl.AbsolutePath && url.Query.Length == 0;

    /// <summary>
    /// POSTs a GraphQL operation to <see cref="GraphQLUrl"/> through <see cref="PerformAsync"/>, so it carries the
    /// token, headers, 401 refresh and redirect guard of every REST call. Values only go in
    /// <paramref name="variables"/>, never into the <paramref name="query"/> text. GitLab answers a failed operation
    /// with 200, an <c>errors</c> array and a partial or null <c>data</c>: the errors are read first, and the first one
    /// is thrown as <see cref="HostingErrorKind.GraphQL"/> (redacted, at most 500 characters).
    /// </summary>
    private async Task<T> GraphQLAsync<T>(string query, object variables, CancellationToken cancellationToken)
        where T : class
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(
            new GraphQLJson.GraphQLRequest(query.ReplaceLineEndings("\n"), variables), HostingHttp.JsonOptions);
        var answer = await PerformAsync(HttpMethod.Post, GraphQLUrl, json, cancellationToken).ConfigureAwait(false);
        var failure = HostingHttp.Decode<GraphQLJson.GraphQLErrors>(answer.Body);
        if (failure.Errors is { Count: > 0 } errors)
            throw HostingError.GraphQL(HostWords(errors[0].Text));
        return HostingHttp.Decode<GraphQLJson.GraphQLAnswer<T>>(answer.Body).Data
            ?? throw HostingError.InvalidResponse("a GraphQL answer without data");
    }

    /// <summary>A GraphQL mutation payload's <c>errors</c> (GitLab answers 200 with them), the first 500 characters,
    /// as <see cref="HostingErrorKind.GraphQL"/>.</summary>
    private static void ThrowMutationErrors(IReadOnlyList<string>? errors)
    {
        if (errors is { Count: > 0 })
            throw HostingError.GraphQL(HostWords(string.Join("; ", errors)));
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
    /// Follows <c>Link: rel="next"</c> from <paramref name="first"/> (with <c>per_page=100</c>), else
    /// <c>X-Next-Page</c>, up to <paramref name="maxPages"/> (default <see cref="MaxPages"/>) pages. A next URL outside
    /// <see cref="ApiBase"/> throws: following it would send the token there. When page 1's <c>X-Total-Pages</c> tells
    /// the page count (GitLab leaves it out above 10,000 items), pages 2… come at most 4 at a time
    /// (<see cref="HostingHttp.LaterPagesAsync"/>), then any next page one after another.
    /// </summary>
    private async Task<IReadOnlyList<TItem>> PaginatedAsync<TPage, TItem>(
        Uri first, Func<TPage, IEnumerable<TItem>> items, CancellationToken cancellationToken, int? maxPages = null)
    {
        var cap = maxPages ?? MaxPages;
        var separator = first.Query.Length == 0 ? "?" : "&";
        Uri? next = new(first.AbsoluteUri + separator + "per_page=100", UriKind.Absolute);
        var result = new List<TItem>();
        var pages = 0;

        // `url` is any page of the list: they differ only in `page`, which `X-Next-Page` sets.
        void Add(HostingResponse answer, Uri url)
        {
            result.AddRange(items(HostingHttp.Decode<TPage>(answer.Body)));
            pages++;
            next = HostingHttp.NextLink(answer.Header("Link")) ?? NextPage(answer.Header("X-Next-Page"), url);
            if (next is not null && !IsUnderApiBase(next))
                throw HostingError.InvalidResponse("a next-page link to another host");
        }

        while (next is { } url && pages < cap)
        {
            var answer = await PerformAsync(HttpMethod.Get, url, null, cancellationToken).ConfigureAwait(false);
            Add(answer, url);
            if (pages != 1 || next is null
                || !int.TryParse(answer.Header("X-Total-Pages"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var last))
            {
                continue;
            }

            var later = await HostingHttp.LaterPagesAsync(
                url, Math.Min(last, cap), (page, token) => PerformAsync(HttpMethod.Get, page, null, token),
                cancellationToken).ConfigureAwait(false);
            foreach (var page in later)
                Add(page, url);
        }

        return result;
    }

    /// <summary><paramref name="url"/> with <c>page</c> set to <paramref name="header"/> when it is a page number, its
    /// other query values kept as encoded.</summary>
    private static Uri? NextPage(string? header, Uri url) =>
        int.TryParse(header, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var page) && page > 0
            ? HostingHttp.PageUrl(url, page)
            : null;

    /// <summary>
    /// The one place a request is made and the token attached, only to a URL under <see cref="ApiBase"/> or to
    /// <see cref="GraphQLUrl"/>. A 401 asks the provider for a refreshed token and retries once; a second 401 is
    /// <see cref="HostingErrorKind.Unauthorized"/>. A write (any method but <c>GET</c>) under a merge request's path
    /// drops its running read once it returned (a GraphQL mutation, or a suggestion applied, drops it where it is
    /// made). A non-2xx answer throws its <see cref="HostingHttp.Error"/>.
    /// </summary>
    private async Task<HostingResponse> PerformAsync(
        HttpMethod method, Uri url, byte[]? json, CancellationToken cancellationToken)
    {
        if (!IsUnderApiBase(url) && !IsGraphQLUrl(url))
            throw HostingError.InvalidResponse("a URL outside the API");
        try
        {
            var token = await _token(null, cancellationToken).ConfigureAwait(false);
            var answer = await LoadAsync(method, url, json, token, cancellationToken).ConfigureAwait(false);
            if (answer.StatusCode == 401)
            {
                var renewed = await _token(token, cancellationToken).ConfigureAwait(false);
                answer = await LoadAsync(method, url, json, renewed, cancellationToken).ConfigureAwait(false);
            }

            return answer.StatusCode is >= 200 and < 300 ? answer : throw HostingHttp.Error(answer);
        }
        finally
        {
            if (method != HttpMethod.Get)
                _memo.MergeRequestLoads.Forget(url);
        }
    }

    /// <summary><paramref name="method"/> to <paramref name="url"/> with GitLab's headers, <paramref name="token"/> in
    /// <c>Authorization</c> only, and <paramref name="json"/> as an <c>application/json</c> body when given; through
    /// <see cref="HostingHttp.LoadAsync"/>'s redirect guard (under <see cref="ApiBase"/>'s path) and the account's ETag
    /// store. A token that cannot go in a header is <see cref="HostingErrorKind.InvalidToken"/>, unsent.</summary>
    private async Task<HostingResponse> LoadAsync(
        HttpMethod method, Uri url, byte[]? json, string token, CancellationToken cancellationToken)
    {
        if (!HostingHttp.IsUsableToken(token))
            throw HostingError.InvalidToken();
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", "Histq");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        if (json is not null)
        {
            request.Content = new ByteArrayContent(json);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        return await HostingHttp.LoadAsync(request, _client, ApiBase.AbsolutePath, _cacheKey, cancellationToken)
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

    /// <summary>A GraphQL request and the two reads of its answer (the Swift <c>GraphQLRequest</c>,
    /// <c>GraphQLErrors</c> and <c>GraphQLAnswer</c>).</summary>
    private static class GraphQLJson
    {
        internal sealed record GraphQLRequest(
            [property: JsonPropertyName("query")] string Query,
            [property: JsonPropertyName("variables")] object Variables);

        internal sealed record GraphQLErrors(
            [property: JsonPropertyName("errors")] IReadOnlyList<Message>? Errors = null);

        internal sealed record Message([property: JsonPropertyName("message")] string Text);

        internal sealed record GraphQLAnswer<T>([property: JsonPropertyName("data")] T? Data = null)
            where T : class;
    }

    /// <summary>The answer of an update: only its <c>iid</c> is read.</summary>
    private sealed record Updated([property: JsonPropertyName("iid")] int Iid);
}
