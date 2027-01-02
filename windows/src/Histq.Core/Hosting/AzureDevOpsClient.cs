// Azure DevOps Services (`dev.azure.com`). A repository is `<organization>/<project>/<repo>`: a HostedRepository's
// `Path` is exactly those three segments (owner `org/project`), names decoded (projects and repos may hold spaces), and
// its host is always `dev.azure.com`, the host its accounts are on, whichever host the remote reaches (the legacy
// `org.visualstudio.com` and the ssh hosts): git keeps using the remote URL itself.
//
// The HttpClient is injected, so tests serve inline JSON through a stub handler and never reach the network. The token
// (a Microsoft Entra access token, opaque: never decoded or logged) is a secret: the client asks its provider for it on
// every request, and after a 401 asks once more with the refused token (so an expired one is refreshed) and retries
// that request once. It only ever goes in the `Authorization: Bearer` header of an https request to
// `https://dev.azure.com/<org>/…` or `https://app.vssps.visualstudio.com/_apis/…`: a redirect to another origin, or out
// of the request's organization (`/_apis` on the profile host), is not followed, every next page is built by the client
// (never taken from an answer), no error or description holds the token, and ToString shows only the host. Every
// request carries `api-version=7.1` (7.1-preview.1 for the policy evaluations, the one preview API, read best-effort).
// Writes go through the same guard; a merge reads the pull request again first and sends nothing when its head moved.
//
// This file has the client itself, its host and remote URLs, the ids, the account and repository-wide reads, the
// mapping shared by the three files and the request plumbing every request goes through (headers, the 401 retry,
// paging); AzureDevOpsClient.PullRequests.cs has the pull request reads and writes, checks, merge and merge checks,
// AzureDevOpsClient.Threads.cs the comment threads, their interactions and the history entries.
//
// Ported from AzureDevOpsClient.swift at 76522de. Differences from the Swift struct:
// - A sealed class with init-only `MaxPages`, `MaxOrganizations`, `MergePolls` and `MergePollDelay`. The memo is one
//   object per client (Swift copies share theirs). The token provider comes first in the constructor
//   (HostingTokenProvider, shared by every client).
// - Windows-only refusal, as the other clients': System.Uri folds `.` and `..` path segments where Foundation sends them
//   as they are, so a request path segment that is empty, `.` or `..` is refused unsent (ValidationFailed); every
//   segment the client builds a request from is checked (names, GUIDs and ids an answer gave).
// - Request types the Swift methods declare locally are nested in a holder per method.
// - Swift `try?` and a bare `catch` (the best-effort reads: policies, evaluations, the viewer's id, the reviewers list)
//   skip a HostingError only: the caller's cancellation is thrown, as the other clients' side reads do.
// - The shared pull request and threads reads of one detail load run without any caller's cancellation, as the Mac's
//   unstructured tasks do; a caller that gives up stops waiting (WaitAsync) without failing the others.
// - A host's words that reach an error without HostingHttp.Error (a merge's `mergeFailureMessage`) are redacted, then
//   cut to 500 text elements, as the other clients' are.
// - As on the Mac, no request goes through the account's ETag store (the Swift client passes no cache to
//   HostingHTTP.load); the account's cache key only keeps the repository-wide lists (HostingCache).
// - Swift's String comparisons by Character (`hasPrefix`, `count` of a name) are ordinal UTF-16 comparisons here.
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Histq.Core;

/// <summary>An Azure DevOps Services (<c>dev.azure.com</c>, REST 7.1) client for one token provider.</summary>
public sealed partial class AzureDevOpsClient : IHostingProvider
{
    /// <summary>The host of every Azure DevOps Services account and of its API.</summary>
    public const string Host = "dev.azure.com";

    /// <summary>The REST version every request asks for.</summary>
    internal const string ApiVersion = "7.1";

    /// <summary><see cref="ApiOrigin"/> as text.</summary>
    private const string ApiOriginText = "https://dev.azure.com";

    /// <summary><see cref="ProfileOrigin"/> as text.</summary>
    private const string ProfileOriginText = "https://app.vssps.visualstudio.com";

    /// <summary>The characters Foundation's <c>urlPathAllowed</c> keeps but <c>/</c>, besides ASCII letters and
    /// digits: what a path segment keeps unencoded (a <c>/</c> inside a segment is encoded).</summary>
    private const string PathSegmentAllowed = "-._~!$&'()*+,;=:@";

    /// <summary>The characters a query item's name or value keeps unencoded, besides ASCII letters and digits:
    /// Foundation's <c>urlQueryAllowed</c> without the item separators <c>&amp;</c> and <c>=</c>, and without
    /// <c>+</c>, which the Mac sends as <c>%2B</c> so it never reads as a space.</summary>
    private const string QueryItemAllowed = "-._~!$'()*,;:@/?";

    /// <summary>The Swift <c>queryValueAllowed</c>: a web query value's and a thread key name's characters, besides
    /// ASCII letters and digits (so <c>/</c> is <c>%2F</c>).</summary>
    private const string WebValueAllowed = "-._~";

    /// <summary>The longest description Azure DevOps takes (in UTF-16 units, the safe reading of its limit).</summary>
    internal const int MaxDescriptionLength = 4000;

    /// <summary>A like, Azure's one reaction on a comment, under the thumbs-up's name.</summary>
    internal const string Like = "+1";

    /// <summary>"Require a merge strategy"'s policy type id.</summary>
    internal const string MergeStrategyPolicyType = "fa4e907d-c16b-4a4c-9dfa-4916e5d171ab";

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly HostingTokenProvider _token;

    private readonly HttpClient _client;

    /// <summary>The account's entries in HostingCache (repository-wide lists); null keeps none.</summary>
    private readonly HostingCacheKey? _cacheKey;

    /// <summary>What the client remembers between calls (one per client).</summary>
    private readonly Memo _memo = new();

    /// <summary>A client of <c>dev.azure.com</c> (and <c>app.vssps.visualstudio.com</c> for the token's user's profile
    /// and organizations) through <paramref name="client"/> (default <see cref="HostingHttp.Client"/>), asking
    /// <paramref name="token"/> for the token on every request.</summary>
    public AzureDevOpsClient(HostingTokenProvider token, HttpClient? client = null, HostingCacheKey? cacheKey = null)
    {
        ArgumentNullException.ThrowIfNull(token);
        _token = token;
        _client = client ?? HostingHttp.Client;
        _cacheKey = cacheKey;
    }

    /// <summary><c>https://dev.azure.com</c>: every organization's API (<c>/&lt;org&gt;[/&lt;project&gt;]/_apis/…</c>).</summary>
    public static Uri ApiOrigin { get; } = new(ApiOriginText, UriKind.Absolute);

    /// <summary><c>https://app.vssps.visualstudio.com</c>: the token's user's profile and organizations
    /// (<c>/_apis/…</c> only).</summary>
    public static Uri ProfileOrigin { get; } = new(ProfileOriginText, UriKind.Absolute);

    /// <summary>The most pages one list follows (100 items each, 2000 for a pull request's files), so a huge repository
    /// cannot keep a list loading.</summary>
    public int MaxPages { get; init; } = 10;

    /// <summary>The most organizations the clone list reads.</summary>
    public int MaxOrganizations { get; init; } = 20;

    /// <summary>How many times a merge Azure has not completed yet is read again, <see cref="MergePollDelay"/>
    /// apart.</summary>
    public int MergePolls { get; init; } = 30;

    public TimeSpan MergePollDelay { get; init; } = TimeSpan.FromSeconds(2);

    public override string ToString() => $"AzureDevOpsClient({Host})";

    /// <summary>
    /// What the client remembers between calls: the token's user's profile id (the PR lists, the vote and the comments'
    /// edit rights take it), and for each pull request it read, by repository and head commit, its number and project
    /// id (<see cref="CheckRunsAsync"/> gets a commit only, but a pull request's statuses and policies are read by
    /// number). <c>ThreadLoads</c> and <c>PullRequestLoads</c> hold the running threads and pull request reads of each
    /// pull request (its URL path), so the reads of one detail load share them (the threads once for its comments,
    /// inline threads, their states and the history; the pull request once for itself, its reviews, history and merge
    /// checks); a write under the pull request's path drops them (<see cref="PerformAsync"/>).
    /// </summary>
    private sealed class Memo
    {
        public readonly Lock Lock = new();
        public string? ProfileID;
        public readonly Dictionary<string, (int Number, string? ProjectID)> PullRequestByHead = new(StringComparer.Ordinal);
        public readonly InFlightLoads<IReadOnlyList<AzureDevOpsThread>> ThreadLoads = new();
        public readonly InFlightLoads<AzureDevOpsPullRequest> PullRequestLoads = new();
    }

    // Remote URLs

    /// <summary>
    /// The repository of an Azure DevOps remote URL: <c>https://[org@]dev.azure.com/org/project/_git/repo</c>,
    /// <c>https://org.visualstudio.com[/DefaultCollection]/project/_git/repo</c>,
    /// <c>git@ssh.dev.azure.com:v3/org/project/repo</c> (also <c>ssh://</c>) and
    /// <c>org@vs-ssh.visualstudio.com:v3/org/project/repo</c>, a trailing <c>.git</c> dropped. Each form only on its own
    /// scheme and host; a user name only, never a password. The organization is ASCII letters, digits and <c>-</c>
    /// (from the host it is lowercase); the project and repository pass <see cref="IsSafeName"/>. Null otherwise; the
    /// repository's host is always <c>dev.azure.com</c>.
    /// </summary>
    public static HostedRepository? RepositoryFromRemoteUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (RemoteUrl.Parse(url) is not { } remote || remote.HasPassword)
            return null;
        var https = url.ToLowerInvariant().StartsWith("https://", StringComparison.Ordinal);
        var path = remote.Segments.ToList();
        string organization;
        switch (remote.Host)
        {
            case Host when https:
                if (path.Count != 4 || path[2].ToLowerInvariant() != "_git")
                    return null;
                organization = path[0];
                path = [path[1], path[3]];
                break;
            case "ssh.dev.azure.com" or "vs-ssh.visualstudio.com":
                if (https || path.Count != 4 || path[0].ToLowerInvariant() != "v3")
                    return null;
                organization = path[1];
                path = [path[2], path[3]];
                break;
            default:
                var labels = remote.Host.Split('.');
                if (!https || labels.Length != 3 || labels[1] != "visualstudio" || labels[2] != "com" || labels[0] == "vs-ssh")
                    return null;
                if (path.Count == 4 && path[0].ToLowerInvariant() == "defaultcollection")
                    path.RemoveAt(0);
                // `DefaultCollection/_git/repo` (a project named as its repo, in the short form) is not read as a
                // project.
                if (path.Count != 3 || path[0].ToLowerInvariant() == "defaultcollection" || path[1].ToLowerInvariant() != "_git")
                    return null;
                organization = labels[0];
                path = [path[0], path[2]];
                break;
        }

        if (!IsSafeOrganization(organization) || !path.All(IsSafeName))
            return null;
        return new HostedRepository(Host, [organization, .. path]);
    }

    private static bool IsSafeOrganization(string text) =>
        text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    /// <summary>
    /// A project or repository name by a conservative reading of Azure DevOps' naming rules (not checked against its
    /// docs): no control character (Unicode categories Cc and Cf, Foundation's <c>controlCharacters</c>), none of the
    /// reserved characters below (which also keeps a query, a fragment or a second encoding out), not starting with
    /// <c>_</c> or <c>.</c>, not ending with <c>.</c>. A lone surrogate is refused.
    /// </summary>
    private static bool IsSafeName(string text)
    {
        if (text.Length == 0 || text[0] is '_' or '.' || text[^1] == '.')
            return false;
        var rest = text.AsSpan();
        while (rest.Length > 0)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out var consumed) != OperationStatus.Done)
                return false;
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format
                || (rune.IsAscii && ReservedCharacters.Contains((char)rune.Value, StringComparison.Ordinal)))
            {
                return false;
            }

            rest = rest[consumed..];
        }

        return true;
    }

    private const string ReservedCharacters = "/:\\~&%;@'\"?<>|#$*{},+=[]";

    // Ids

    /// <summary>A user's id: a hash of their GUID (or of their name when Azure sends none), the same on every
    /// call.</summary>
    internal static long UserID(string key) => StableID("user", key);

    /// <summary>The same synthetic id for the same key on every call (no probing), for values without a numeric
    /// id.</summary>
    internal static long StableID(string kind, string key) => new SyntheticIds().Id(kind, key);

    /// <summary>A comment's id: <c>threadID &lt;&lt; 20 | commentID</c> (a comment id is unique only within its
    /// thread). Null when either is not positive, the comment id needs more than 20 bits, or the shift would
    /// overflow.</summary>
    internal static long? CommentID(long thread, long comment)
    {
        if (thread <= 0 || comment <= 0 || comment >= 1L << 20 || thread > long.MaxValue >> 20)
            return null;
        return (thread << 20) | comment;
    }

    /// <summary>The thread and comment ids of a combined id (<see cref="CommentID"/>); null when it does not split back
    /// into the same id.</summary>
    internal static (long Thread, long Comment)? Split(long id)
    {
        var parts = (Thread: id >> 20, Comment: id & ((1L << 20) - 1));
        return CommentID(parts.Thread, parts.Comment) == id ? parts : null;
    }

    /// <summary>An inline thread's state id: <c>&lt;org&gt;/&lt;project&gt;/&lt;repo&gt;#&lt;number&gt;/&lt;thread&gt;</c>,
    /// each name percent-encoded down to ASCII letters, digits, <c>-</c>, <c>.</c>, <c>_</c> and <c>~</c> (so a
    /// <c>/</c> or <c>#</c> in a name never splits it), as <see cref="SetReviewThreadAsync"/> gets the state only, and a
    /// thread id is unique only within its pull request.</summary>
    internal static string ThreadKey(HostedRepository repo, int number, long thread)
    {
        ArgumentNullException.ThrowIfNull(repo);
        return string.Join("/", repo.Path.Select(name => Encoded(name, WebValueAllowed)))
            + "#" + Text(number) + "/" + Text(thread);
    }

    /// <summary>The repository, pull request and thread of a <see cref="ThreadKey"/>; null when it is not one (three
    /// non-empty names, a positive number and thread id).</summary>
    internal static (HostedRepository Repo, int Number, long Thread)? ThreadTarget(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var halves = key.Split('#');
        if (halves.Length != 2)
            return null;
        var rawNames = halves[0].Split('/');
        var rawIDs = halves[1].Split('/');
        if (rawNames.Length != 3 || rawIDs.Length != 2)
            return null;
        var names = rawNames.Select(PercentDecoded).OfType<string>().ToList();
        if (names.Count != 3 || names.Any(name => name.Length == 0)
            || SwiftInt(rawIDs[0]) is not { } number || SwiftInt(rawIDs[1]) is not { } thread
            || number <= 0 || thread <= 0 || number > int.MaxValue)
        {
            return null;
        }

        return (new HostedRepository(Host, names), (int)number, thread);
    }

    // Provider

    public HostingKind Kind => HostingKind.AzureDevOps;

    /// <summary>Labels, request changes (a vote of -5), resolvable threads, drafts, reopening (reactivating an abandoned
    /// pull request), reviewers, taking a vote back (a vote of 0), and the comment interactions: replies and resolving
    /// on general threads, editing and deleting one's own comments, likes (the one reaction) and new inline comments,
    /// on a range of lines too; the history entries (system threads) and the merge checks (policies and conflicts). No
    /// assignees, no issues (Azure Boards work items are not issues), and no reactions on the pull request itself
    /// (Azure has none).</summary>
    public HostingCapabilities Capabilities =>
        HostingCapabilities.Labels | HostingCapabilities.RequestChanges | HostingCapabilities.ResolveThreads
        | HostingCapabilities.Draft | HostingCapabilities.Reopen | HostingCapabilities.ReviewRequests
        | HostingCapabilities.Unapprove | HostingCapabilities.GeneralReplies | HostingCapabilities.ResolveGeneralThreads
        | HostingCapabilities.EditComments | HostingCapabilities.DeleteComments | HostingCapabilities.Reactions
        | HostingCapabilities.NewInlineComments | HostingCapabilities.MultiLineInlineComments
        | HostingCapabilities.TimelineEvents | HostingCapabilities.MergeChecks | HostingCapabilities.EditDescription;

    /// <summary>A like, Azure's one reaction on a comment, under the thumbs-up's name.</summary>
    public IReadOnlyList<string> ReactionKinds { get; } = [Like];

    /// <summary>No fast-forward merge, squash and rebase, where no merge strategy policy applies (a pull request's own
    /// <see cref="HostedPullRequest.AllowedMergeMethods"/> lists them otherwise).</summary>
    public IReadOnlySet<HostedMergeMethod> MergeMethods { get; } =
        new HashSet<HostedMergeMethod> { HostedMergeMethod.Merge, HostedMergeMethod.Squash, HostedMergeMethod.Rebase };

    /// <summary>The source branch, <c>refs/heads/&lt;branch&gt;</c> of the repository's own remote, for a pull request
    /// from the same repository (its head has an <c>owner:branch</c> label): the client cannot know the local remote's
    /// name, and Azure documents no pull request ref to fetch a fork's head from.</summary>
    public HostedCheckout Checkout(HostedPullRequest pullRequest)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        if (pullRequest.Head.Label is null || pullRequest.Head.Ref.Length == 0)
            return new HostedCheckout.Unavailable("Pull requests from forks can't be checked out here");
        return new HostedCheckout.Ref($"heads/{pullRequest.Head.Ref}");
    }

    /// <summary>
    /// <c>https://dev.azure.com/&lt;org&gt;/&lt;project&gt;/_git/&lt;repo&gt;</c>, then <c>?version=GB&lt;branch&gt;</c>,
    /// <c>/commit/&lt;sha&gt;</c> or <c>/pullrequest/&lt;n&gt;</c>, each segment (and the branch) percent-encoded. Null
    /// for an issue, a repository on another host or not org/project/repo, an empty, <c>.</c> or <c>..</c> segment, or a
    /// sha that is not hex.
    /// </summary>
    public Uri? WebURL(HostedWebTarget target, HostedRepository repo)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(repo);
        if (repo.Host.ToLowerInvariant() != Host || repo.Path.Count != 3)
            return null;
        List<string> segments = [repo.Path[0], repo.Path[1], "_git", repo.Path[2]];
        var query = "";
        switch (target)
        {
            case HostedWebTarget.Repository:
                break;
            case HostedWebTarget.Branch branch:
                if (branch.Name.Length == 0)
                    return null;
                query = "?version=GB" + Encoded(branch.Name, WebValueAllowed);
                break;
            case HostedWebTarget.Commit commit:
                if (commit.Sha.Length == 0 || !commit.Sha.All(char.IsAsciiHexDigit))
                    return null;
                segments.AddRange(["commit", commit.Sha]);
                break;
            case HostedWebTarget.PullRequest pull:
                segments.AddRange(["pullrequest", Text(pull.Number)]);
                break;
            case HostedWebTarget.Issue:
                return null;
        }

        if (segments.Any(segment => segment is "" or "." or ".."))
            return null;
        var text = $"https://{Host}/" + string.Join("/", segments.Select(segment => Encoded(segment, PathSegmentAllowed)))
            + query;
        return Uri.TryCreate(text, UriKind.Absolute, out var url) ? url : null;
    }

    /// <summary><c>GET https://app.vssps.visualstudio.com/_apis/profile/profiles/me</c>: <c>Login</c> is the email
    /// address (else the display name), <c>ReviewerID</c> the profile's GUID, which is remembered (the PR lists take
    /// it).</summary>
    public async Task<HostedUser> CurrentUserAsync(CancellationToken cancellationToken = default)
    {
        var profile = await GetAsync<AzureDevOpsProfile>(
            Url(["_apis", "profile", "profiles", "me"], origin: ProfileOriginText), cancellationToken).ConfigureAwait(false);
        if (profile.Id is not { Length: > 0 } id)
            throw HostingError.InvalidResponse("could not read the signed-in user");
        lock (_memo.Lock)
            _memo.ProfileID = id;
        var login = new[] { profile.EmailAddress, profile.DisplayName, profile.PublicAlias }
            .FirstOrDefault(text => !string.IsNullOrEmpty(text)) ?? id;
        return new HostedUser(UserID(id.ToLowerInvariant()), login, Name: profile.DisplayName, ReviewerID: id);
    }

    /// <summary>The names of the organizations the token's user is a member of
    /// (<c>GET https://app.vssps.visualstudio.com/_apis/accounts?memberId=&lt;id&gt;</c>, at most
    /// <see cref="MaxOrganizations"/>), in Azure's order, without duplicates or names that are not plain.</summary>
    public async Task<IReadOnlyList<string>> OrganizationsAsync(CancellationToken cancellationToken = default)
    {
        var me = await MyIDAsync(cancellationToken).ConfigureAwait(false);
        var accounts = await GetAsync<AzureDevOpsList<AzureDevOpsAccount>>(
            Url(["_apis", "accounts"], [("memberId", me)], ProfileOriginText), cancellationToken).ConfigureAwait(false);
        var organizations = new List<string>();
        foreach (var name in (accounts.Value ?? []).Select(account => account.AccountName).OfType<string>())
        {
            if (IsSafeOrganization(name)
                && !organizations.Any(known => known.ToLowerInvariant() == name.ToLowerInvariant()))
            {
                organizations.Add(name);
            }
        }

        return [.. organizations.Take(MaxOrganizations)];
    }

    /// <summary>
    /// The repositories of every organization of <see cref="OrganizationsAsync"/>, each organization's
    /// <c>GET /&lt;org&gt;/_apis/git/repositories</c> (one answer, no pages), sorted by full name, with the https
    /// <c>remoteUrl</c> as the clone URL. Disabled repositories, and those without an https remote URL naming them in
    /// their organization, are left out. An organization that cannot be read is skipped; the list fails only when
    /// every one fails, or on a 401.
    /// </summary>
    public async Task<IReadOnlyList<HostedCloneRepository>> UserRepositoriesAsync(
        CancellationToken cancellationToken = default)
    {
        var organizations = await OrganizationsAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<HostedCloneRepository>();
        HostingError? lastError = null;
        var failures = 0;
        foreach (var organization in organizations)
        {
            try
            {
                var repos = await GetAsync<AzureDevOpsList<AzureDevOpsRepository>>(
                    Url([organization, "_apis", "git", "repositories"]), cancellationToken).ConfigureAwait(false);
                result.AddRange((repos.Value ?? []).Select(repository => CloneRepository(repository, organization))
                    .OfType<HostedCloneRepository>());
            }
            catch (HostingError error) when (error.Kind != HostingErrorKind.Unauthorized)
            {
                failures++;
                lastError = error;
            }
        }

        if (lastError is not null && failures == organizations.Count)
            throw lastError;
        return [.. result.OrderBy(repository => repository.FullName.ToLowerInvariant(), StringComparer.Ordinal)];
    }

    /// <summary><c>GET {R}</c>: its <c>defaultBranch</c> without <c>refs/heads/</c>.</summary>
    public async Task<HostedRepositoryInfo> RepositoryInfoAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var repository = await HostingCache.Shared.ListAsync(
            _cacheKey, "repository", repo,
            () => GetAsync<AzureDevOpsRepository>(Url(RepoPath(repo)), cancellationToken)).ConfigureAwait(false);
        if (BranchName(repository.DefaultBranch) is not { Length: > 0 } name)
            throw HostingError.InvalidResponse("a repository without a default branch");
        return new HostedRepositoryInfo { FullName = repo.FullName, DefaultBranch = name };
    }

    /// <summary>None: Azure DevOps labels are free tags, with no repository list of them.</summary>
    public Task<IReadOnlyList<HostedLabel>> LabelsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<HostedLabel>>([]);

    /// <summary><see cref="CollaboratorsAsync"/>: Azure DevOps pull requests have no assignees (no
    /// <see cref="HostingCapabilities.Assignees"/>), but the pull request page's reviewer menu reads this list.</summary>
    public Task<IReadOnlyList<HostedUser>> AssignableUsersAsync(
        HostedRepository repo, CancellationToken cancellationToken = default) =>
        CollaboratorsAsync(repo, cancellationToken);

    /// <summary>
    /// The members of the project's default team, any of whom can be asked to review:
    /// <c>GET /&lt;org&gt;/_apis/projects/&lt;project&gt;</c> for its id and <c>defaultTeam</c>, then
    /// <c>GET /&lt;org&gt;/_apis/projects/&lt;projectId&gt;/teams/&lt;teamId&gt;/members</c> (<c>$top</c>/<c>$skip</c>,
    /// at most <see cref="MaxPages"/> pages), each identity once. Any HostingError is no one (and not kept in
    /// HostingCache).
    /// </summary>
    public async Task<IReadOnlyList<HostedUser>> CollaboratorsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        try
        {
            return await HostingCache.Shared.ListAsync(_cacheKey, "collaborators", repo, async () =>
            {
                var path = RepoPath(repo);
                var project = await GetAsync<AzureDevOpsTeamProject>(
                    Url([path[0], "_apis", "projects", path[1]]), cancellationToken).ConfigureAwait(false);
                if (project.Id is not { Length: > 0 } projectID || project.DefaultTeam?.Id is not { Length: > 0 } teamID)
                    return (IReadOnlyList<HostedUser>)[];
                var members = await PagedListAsync<AzureDevOpsTeamMember>(
                    [path[0], "_apis", "projects", projectID, "teams", teamID, "members"], [], cancellationToken)
                    .ConfigureAwait(false);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var users = new List<HostedUser>();
                foreach (var member in members)
                {
                    if (member.Identity is { } identity && identity.Id?.ToLowerInvariant() is { Length: > 0 } id
                        && seen.Add(id))
                    {
                        users.Add(identity.Hosted);
                    }
                }

                return (IReadOnlyList<HostedUser>)users;
            }).ConfigureAwait(false);
        }
        catch (HostingError)
        {
            return [];
        }
    }

    // Shared mapping

    /// <summary>The token's user's profile id, asked once (<see cref="CurrentUserAsync"/>).</summary>
    private async Task<string> MyIDAsync(CancellationToken cancellationToken)
    {
        lock (_memo.Lock)
        {
            if (_memo.ProfileID is { } id)
                return id;
        }

        if ((await CurrentUserAsync(cancellationToken).ConfigureAwait(false)).ReviewerID is not { Length: > 0 } me)
            throw HostingError.InvalidResponse("a user without an id");
        return me;
    }

    /// <summary>Swift's <c>try? await myID()</c>: the token's user's profile id, or null when it cannot be read.</summary>
    private async Task<string?> ViewerAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await MyIDAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HostingError)
        {
            return null;
        }
    }

    /// <summary>A repository that is not disabled, with an https <c>remoteUrl</c> naming it in
    /// <paramref name="organization"/> (else, without one that parses, named from its project and name when those are
    /// safe and the remote URL is still an Azure DevOps link, <see cref="IsAzureLink"/>: the clone URL is the remote
    /// URL).</summary>
    internal static HostedCloneRepository? CloneRepository(AzureDevOpsRepository repository, string organization)
    {
        if (repository.IsDisabled == true || repository.RemoteUrl is not { } link
            || !link.ToLowerInvariant().StartsWith("https://", StringComparison.Ordinal))
        {
            return null;
        }

        var named = RepositoryFromRemoteUrl(link);
        if (named is null && repository.Project?.Name is { } project && repository.Name is { } name
            && IsSafeName(project) && IsSafeName(name) && IsAzureLink(link))
        {
            named = new HostedRepository(Host, [organization, project, name]);
        }

        if (named is null || named.Path[0].ToLowerInvariant() != organization.ToLowerInvariant())
            return null;
        return new HostedCloneRepository(
            StableID("repository", repository.Id ?? named.FullName), named.Name, named.FullName,
            new HostedUser(StableID("project", named.Owner), named.Owner), link,
            repository.Project?.Visibility != "public", repository.IsFork);
    }

    /// <summary>Windows-only (the Mac clones any https remote URL): an https link on <c>dev.azure.com</c> or a plain
    /// <c>&lt;org&gt;.visualstudio.com</c>, without a password.</summary>
    private static bool IsAzureLink(string link)
    {
        if (RemoteUrl.Parse(link) is not { HasPassword: false } remote)
            return false;
        var labels = remote.Host.Split('.');
        return remote.Host == Host
            || (labels.Length == 3 && IsSafeOrganization(labels[0]) && labels[0] != "vs-ssh"
                && labels[1] == "visualstudio" && labels[2] == "com");
    }

    /// <summary>The branch of a ref: without <c>refs/heads/</c>, else as given.</summary>
    private static string? BranchName(string? reference) =>
        reference is null
            ? null
            : reference.StartsWith("refs/heads/", StringComparison.Ordinal) ? reference["refs/heads/".Length..] : reference;

    /// <summary>A repository path without its leading <c>/</c>; null when empty.</summary>
    internal static string? FilePath(string? path)
    {
        if (path is null)
            return null;
        var trimmed = path.StartsWith('/') ? path[1..] : path;
        return trimmed.Length == 0 ? null : trimmed;
    }

    /// <summary>A link that is https; null otherwise.</summary>
    private static string? HttpsLink(string? link) =>
        link is not null && link.ToLowerInvariant().StartsWith("https://", StringComparison.Ordinal)
        && Uri.TryCreate(link, UriKind.Absolute, out _)
            ? link
            : null;

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Swift's <c>Int(text)</c>: an optional sign then ASCII digits only, within 64 bits; null
    /// otherwise.</summary>
    internal static long? SwiftInt(string text)
    {
        var digits = text.StartsWith('+') || text.StartsWith('-') ? text[1..] : text;
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit))
            return null;
        return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    /// <summary>Swift's <c>String(text.prefix(500))</c> of a host's words, redacted first (as every hosting error text
    /// is).</summary>
    private static string HostWords(string text) => DisplayText.Capped(DisplayText.RedactSecrets(text), 500);

    // Requests

    /// <summary><c>&lt;org&gt;/&lt;project&gt;/_apis/git/repositories/&lt;repo&gt;</c> for a repository on
    /// <c>dev.azure.com</c> named by exactly three segments, none empty, <c>.</c> or <c>..</c>, the organization a safe
    /// one (each is percent-encoded as one segment by <see cref="Url"/>).</summary>
    private static string[] RepoPath(HostedRepository repo)
    {
        ArgumentNullException.ThrowIfNull(repo);
        if (repo.Host.ToLowerInvariant() != Host)
            throw HostingError.WrongHost(repo.Host);
        if (repo.Path.Count != 3 || !IsSafeOrganization(repo.Path[0])
            || repo.Path.Any(segment => segment is "" or "." or ".."))
        {
            throw HostingError.ValidationFailed($"not a repository path: {string.Join("/", repo.Path)}");
        }

        return [repo.Path[0], repo.Path[1], "_apis", "git", "repositories", repo.Path[2]];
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
    /// <paramref name="origin"/> (<see cref="ApiOrigin"/> unless given) plus <paramref name="segments"/>, each
    /// percent-encoded as one path segment, then <paramref name="query"/> in order and <c>api-version</c>, with
    /// <c>+</c> as <c>%2B</c> so it never reads as a space. A segment that is empty, <c>.</c> or <c>..</c> is refused:
    /// System.Uri would fold it, moving the request (and the token) elsewhere on the origin.
    /// </summary>
    private static Uri Url(
        IEnumerable<string> segments, IEnumerable<(string Name, string Value)>? query = null,
        string origin = ApiOriginText, string apiVersion = ApiVersion)
    {
        var text = new StringBuilder(origin);
        foreach (var segment in segments)
        {
            if (segment is "" or "." or "..")
                throw HostingError.ValidationFailed($"not a path segment: {segment}");
            text.Append('/').Append(Encoded(segment, PathSegmentAllowed));
        }

        text.Append('?').AppendJoin('&', (query ?? []).Append(("api-version", apiVersion))
            .Select(item => $"{Encoded(item.Item1, QueryItemAllowed)}={Encoded(item.Item2, QueryItemAllowed)}"));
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

    /// <summary>
    /// The percent-encoded path a request to <paramref name="url"/> and its redirects must stay under: its first
    /// segment (the organization) on <c>https://dev.azure.com</c>, <c>/_apis</c> on
    /// <c>https://app.vssps.visualstudio.com</c>; null for any other URL (another origin, not https, an empty,
    /// <c>.</c> or <c>..</c> organization, or one that cannot be decoded).
    /// </summary>
    internal static string? AllowedPrefix(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (HostingHttp.IsSameOrigin(url, ApiOrigin))
        {
            if (url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is not { } first)
                return null;
            var decoded = PercentDecoded(first);
            if (decoded is null or "" or "." or ".." || decoded.Contains('/', StringComparison.Ordinal))
                return null;
            var prefix = "/" + first;
            return HostingHttp.IsPath(url, prefix) ? prefix : null;
        }

        if (HostingHttp.IsSameOrigin(url, ProfileOrigin) && HostingHttp.IsPath(url, "/_apis"))
            return "/_apis";
        return null;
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
        var answer = await PerformAsync(method, url, Json(body), cancellationToken).ConfigureAwait(false);
        return HostingHttp.Decode<T>(answer.Body);
    }

    private static byte[] Json(object body) =>
        JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), HostingHttp.JsonOptions);

    /// <summary>Reads <paramref name="segments"/> page by page (<c>$top=100</c>, then <c>$skip</c> by 100) until a
    /// short page or <see cref="MaxPages"/> pages.</summary>
    private async Task<IReadOnlyList<T>> PagedListAsync<T>(
        IReadOnlyList<string> segments, IReadOnlyList<(string, string)> query, CancellationToken cancellationToken)
    {
        var result = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var list = await GetAsync<AzureDevOpsList<T>>(
                Url(segments, [.. query, ("$top", "100"), ("$skip", Text(page * 100))]), cancellationToken)
                .ConfigureAwait(false);
            var values = list.Value ?? [];
            result.AddRange(values);
            if (values.Count < 100)
                break;
        }

        return result;
    }

    /// <summary>
    /// The one place a request is made and the token attached, only to an https URL <see cref="AllowedPrefix"/>
    /// accepts. A 401 asks the provider for a refreshed token and retries once; a second 401 is
    /// <see cref="HostingErrorKind.Unauthorized"/>. A write (any method but <c>GET</c>) drops the running threads and
    /// pull request reads of the pull request it is under once it returned. A non-2xx answer throws its
    /// <see cref="HostingHttp.Error"/>.
    /// </summary>
    private async Task<HostingResponse> PerformAsync(
        HttpMethod method, Uri url, byte[]? json, CancellationToken cancellationToken)
    {
        if (AllowedPrefix(url) is not { } prefix)
            throw HostingError.InvalidResponse("a URL outside the API");
        try
        {
            var token = await _token(null, cancellationToken).ConfigureAwait(false);
            var answer = await LoadAsync(method, url, json, token, prefix, cancellationToken).ConfigureAwait(false);
            if (answer.StatusCode == 401)
            {
                var renewed = await _token(token, cancellationToken).ConfigureAwait(false);
                answer = await LoadAsync(method, url, json, renewed, prefix, cancellationToken).ConfigureAwait(false);
            }

            return answer.StatusCode is >= 200 and < 300 ? answer : throw HostingHttp.Error(answer);
        }
        finally
        {
            if (method != HttpMethod.Get)
            {
                _memo.ThreadLoads.Forget(url);
                _memo.PullRequestLoads.Forget(url);
            }
        }
    }

    /// <summary><paramref name="method"/> to <paramref name="url"/> with Azure's headers, <paramref name="token"/> in
    /// <c>Authorization</c> only, and <paramref name="json"/> as an <c>application/json</c> body when given; through
    /// <see cref="HostingHttp.LoadAsync"/>'s redirect guard (same origin, under <paramref name="prefix"/>), without the
    /// account's ETag store. A token that cannot go in a header is <see cref="HostingErrorKind.InvalidToken"/>,
    /// unsent.</summary>
    private async Task<HostingResponse> LoadAsync(
        HttpMethod method, Uri url, byte[]? json, string token, string prefix, CancellationToken cancellationToken)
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

        return await HostingHttp.LoadAsync(request, _client, prefix, null, cancellationToken).ConfigureAwait(false);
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
