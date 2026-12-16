// The small surface the app needs from a code host: which repository a remote URL names, its pull requests and
// issues, and the few actions Histq offers on them. The contract speaks in GitHub's models (HostedModels.cs): GitHub
// (and GitHub Enterprise) serves them as they are, the other hosts' clients map their JSON into them.
//
// Ported from HostingProvider.swift at 76522de, plus the merged pull request's Revert (0b17218) at ee39bcc.
// Differences from the Swift protocol:
// - Every request member is an async method named after the Swift one with `Async`, taking a CancellationToken last.
//   Swift overloads that differ only by argument labels keep the name when their parameter types differ
//   (`ReplyAsync` to a review thread or to a general comment); the protocol extension's defaults are default interface
//   methods with the Mac refusal texts, and its three `pending:` routes are extension methods (not overridable, as on
//   the Mac).
// - The static `repository(fromRemoteURL:)` requirement is not on the interface (a static abstract member would keep
//   IHostingProvider from being a generic argument); each client has its own static, and `HostingKind`'s
//   `repository(fromRemoteURL:basePath:)` comes with the clients that it dispatches to.
// - Swift `Int` is 64 bits: every id a host gives (or `SyntheticIds` makes) is a `long` here; pull request and issue
//   numbers, line numbers and counts are `int`.
// - Swift enums with values are closed record hierarchies (HostedItem, HostedCheckout, HostedWebTarget); a nested
//   type that would share its name with a member is a top-level enum (HostedCommentKind, HostedLineKind).
using System.Text;
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>
/// A repository on a code host: <see cref="Host"/> is lowercase and keeps an https port (<c>ghe.example.com:8443</c>);
/// <see cref="Path"/> is the full path that names it (<c>owner/repo</c> on GitHub, <c>group/sub/repo</c> with
/// subgroups), relative to the instance's root: an account's base path (a GitLab under <c>https://host/gitlab</c>) is
/// not part of it. Equal when the host and every segment are equal (ordinal).
/// </summary>
public sealed record HostedRepository
{
    [JsonConstructor]
    public HostedRepository(string host, IReadOnlyList<string> path)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(path);
        Host = host;
        Path = path;
    }

    /// <summary><see cref="Path"/> is <paramref name="owner"/> split on <c>/</c> (empty parts kept), then
    /// <paramref name="name"/> (kept whole).</summary>
    public HostedRepository(string host, string owner, string name)
        : this(host, [.. owner.Split('/'), name])
    {
    }

    [JsonPropertyName("host")]
    public string Host { get; init; }

    [JsonPropertyName("path")]
    public IReadOnlyList<string> Path { get; init; }

    /// <summary>All of <see cref="Path"/> but the last segment, joined by <c>/</c>.</summary>
    [JsonIgnore]
    public string Owner => string.Join("/", Path.Take(Math.Max(Path.Count - 1, 0)));

    /// <summary>The last segment of <see cref="Path"/>.</summary>
    [JsonIgnore]
    public string Name => Path.Count == 0 ? "" : Path[^1];

    /// <summary><c>owner/name</c>.</summary>
    [JsonIgnore]
    public string FullName => $"{Owner}/{Name}";

    public bool Equals(HostedRepository? other) =>
        other is not null && Host == other.Host && Path.SequenceEqual(other.Path);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Host);
        foreach (var segment in Path)
            hash.Add(segment);
        return hash.ToHashCode();
    }
}

/// <summary>Which pull requests or issues a list returns.</summary>
public enum HostedListState
{
    Open,
    Closed,
    All,
}

/// <summary>What a review says (<c>POST .../reviews</c> <c>event</c>).</summary>
public enum HostedReviewEvent
{
    Approve,
    RequestChanges,
    Comment,
}

/// <summary>How a pull request is merged (<c>PUT .../merge</c> <c>merge_method</c>).</summary>
public enum HostedMergeMethod
{
    Merge,
    Squash,
    Rebase,

    /// <summary>Bitbucket's own strategies, only ever in a pull request's own list
    /// (<see cref="HostedPullRequest.AllowedMergeMethods"/>), never in a client's
    /// <see cref="IHostingProvider.MergeMethods"/>: Cloud's <c>fast_forward</c>, <c>squash_fast_forward</c>,
    /// <c>rebase_fast_forward</c>, and Data Center's <c>ff</c> ("Fast-forward if possible").</summary>
    FastForward,
    SquashFastForward,
    RebaseFastForward,
    FastForwardIfPossible,
}

/// <summary>A merge option a provider may take beside the method
/// (<see cref="IHostingProvider.SupportedMergeOptions"/>).</summary>
public enum HostedMergeOption
{
    /// <summary>Deletes the source branch once merged (GitLab's <c>should_remove_source_branch</c>).</summary>
    DeleteSourceBranch,
}

/// <summary>The options of one merge, each null to leave it to the host (GitLab: the merge request's own setting).
/// Empty, a merge is the plain <c>MergeAsync</c>.</summary>
public sealed record HostedMergeOptions(bool? DeleteSourceBranch = null)
{
    public bool IsEmpty => DeleteSourceBranch is null;
}

/// <summary>The Mac raw values of the hosting enums (Swift's <c>rawValue</c> and <c>init?(rawValue:)</c>).</summary>
public static class HostedRawValues
{
    extension(HostedListState state)
    {
        /// <summary><c>open</c>, <c>closed</c> or <c>all</c>.</summary>
        public string RawValue => state switch
        {
            HostedListState.Open => "open",
            HostedListState.Closed => "closed",
            _ => "all",
        };
    }

    extension(HostedReviewEvent reviewEvent)
    {
        /// <summary><c>APPROVE</c>, <c>REQUEST_CHANGES</c> or <c>COMMENT</c>.</summary>
        public string RawValue => reviewEvent switch
        {
            HostedReviewEvent.Approve => "APPROVE",
            HostedReviewEvent.RequestChanges => "REQUEST_CHANGES",
            _ => "COMMENT",
        };
    }

    extension(HostedMergeMethod method)
    {
        /// <summary>The Swift case name: <c>merge</c>, <c>squash</c>, <c>rebase</c>, <c>fastForward</c>,
        /// <c>squashFastForward</c>, <c>rebaseFastForward</c> or <c>fastForwardIfPossible</c>.</summary>
        public string RawValue => method switch
        {
            HostedMergeMethod.Merge => "merge",
            HostedMergeMethod.Squash => "squash",
            HostedMergeMethod.Rebase => "rebase",
            HostedMergeMethod.FastForward => "fastForward",
            HostedMergeMethod.SquashFastForward => "squashFastForward",
            HostedMergeMethod.RebaseFastForward => "rebaseFastForward",
            _ => "fastForwardIfPossible",
        };
    }

    extension(HostedSquashOption option)
    {
        /// <summary><c>never</c>, <c>always</c>, <c>default_on</c> or <c>default_off</c>.</summary>
        public string RawValue => option switch
        {
            HostedSquashOption.Never => "never",
            HostedSquashOption.Always => "always",
            HostedSquashOption.DefaultOn => "default_on",
            _ => "default_off",
        };

        /// <summary>The option whose <see cref="RawValue"/> is <paramref name="raw"/> (exactly); null for none.</summary>
        public static HostedSquashOption? FromRawValue(string raw)
        {
            foreach (var value in Enum.GetValues<HostedSquashOption>())
            {
                if (value.RawValue == raw)
                    return value;
            }

            return null;
        }
    }
}

/// <summary>What each <see cref="HostingKind"/> calls things (HostingProvider.swift's <c>HostingKind</c>
/// members).</summary>
public static class HostingKinds
{
    extension(HostingKind kind)
    {
        /// <summary>What the host calls a pull request: "Pull request" on GitHub, Bitbucket and Azure DevOps, "Merge
        /// request" on GitLab.</summary>
        public string PullRequestNoun => kind == HostingKind.GitLab ? "Merge request" : "Pull request";

        /// <summary><see cref="PullRequestNoun"/>'s plural: "Pull requests", "Merge requests".</summary>
        public string PullRequestsNoun => kind.PullRequestNoun + "s";

        /// <summary>The short form: "PR" on GitHub, Bitbucket and Azure DevOps, "MR" on GitLab.</summary>
        public string ShortNoun => kind == HostingKind.GitLab ? "MR" : "PR";

        /// <summary>What goes before a pull request's number: <c>#12</c> on GitHub and Bitbucket, <c>!12</c> on GitLab
        /// and Azure DevOps (as their pages write it). Issues keep <c>#</c>.</summary>
        public string NumberPrefix => kind is HostingKind.GitLab or HostingKind.AzureDevOps ? "!" : "#";

        /// <summary>The repository a remote URL names on this kind's host: GitHub's <c>owner/repo</c>
        /// (<paramref name="basePath"/> unused), GitLab's whole path after the instance's <paramref name="basePath"/>,
        /// subgroups included, Bitbucket Cloud's <c>workspace/repo</c> on <c>bitbucket.org</c>
        /// (<paramref name="basePath"/> unused), Bitbucket Data Center's <c>PROJ/repo</c> after the context path
        /// <paramref name="basePath"/> and <c>scm</c> (https only), Azure DevOps's <c>org/project/repo</c> on
        /// <c>dev.azure.com</c> from any of its remote forms (<paramref name="basePath"/> unused); null when the URL names
        /// none.</summary>
        public HostedRepository? RepositoryFromRemoteUrl(string url, string? basePath) => kind switch
        {
            HostingKind.GitHub => GitHubClient.RepositoryFromRemoteUrl(url),
            HostingKind.GitLab => GitLabClient.RepositoryFromRemoteUrl(url, basePath),
            HostingKind.BitbucketCloud => BitbucketCloudClient.RepositoryFromRemoteUrl(url),
            HostingKind.BitbucketDataCenter => BitbucketDCClient.RepositoryFromRemoteUrl(url, basePath),
            HostingKind.AzureDevOps => AzureDevOpsClient.RepositoryFromRemoteUrl(url),
            _ => null,
        };
    }
}

/// <summary>
/// The id rule of <see cref="HostedReview"/> for values a host gives no stable numeric id: a 63-bit FNV-1a hash of the
/// kind, a 0 byte and the key (UTF-8), and on a collision with an id already taken in the same pull request the next
/// free value (linear probing, <see cref="long.MaxValue"/> wrapping to 0), so ids stay unique and the same on every load
/// of the same data (assign them in a stable order). A class, so a copy never forgets the ids taken.
/// </summary>
internal sealed class SyntheticIds
{
    private const ulong OffsetBasis = 0xcbf2_9ce4_8422_2325;
    private const ulong Prime = 0x0000_0100_0000_01b3;

    private readonly HashSet<long> _used = [];

    /// <summary>Takes an id the host gave itself, so no synthetic one lands on it.</summary>
    public void Reserve(long id) => _used.Add(id);

    public long Id(string kind, string key)
    {
        var hash = OffsetBasis;
        unchecked
        {
            foreach (var value in Encoding.UTF8.GetBytes(kind))
                hash = (hash ^ value) * Prime;
            hash *= Prime; // the 0 byte between the two
            foreach (var value in Encoding.UTF8.GetBytes(key))
                hash = (hash ^ value) * Prime;
        }

        var id = (long)(hash & long.MaxValue);
        while (!_used.Add(id))
            id = id == long.MaxValue ? 0 : id + 1;
        return id;
    }
}

/// <summary>What a provider offers beyond lists and comments; the app hides an action its provider lacks (the Mac
/// <c>OptionSet</c>, same bits).</summary>
[Flags]
public enum HostingCapabilities : long
{
    None = 0,
    Labels = 1L << 0,
    Assignees = 1L << 1,
    Issues = 1L << 2,
    RequestChanges = 1L << 3,
    ResolveThreads = 1L << 4,
    Draft = 1L << 5,
    Reopen = 1L << 6,
    ReviewRequests = 1L << 7,

    /// <summary>The token's user can revoke their own approval (<c>UnapproveAsync</c>); GitHub has no such
    /// action.</summary>
    Unapprove = 1L << 8,

    /// <summary>Replies under a general (conversation) comment (<c>ReplyAsync</c> with a
    /// <see cref="HostedCommentRef"/>).</summary>
    GeneralReplies = 1L << 9,

    /// <summary>Resolves and reopens a general thread whose root is <c>resolvable</c>
    /// (<c>SetGeneralThreadAsync</c>).</summary>
    ResolveGeneralThreads = 1L << 10,

    /// <summary>Edits and deletes a comment the token's user may (<c>ViewerCanEdit</c>, <c>ViewerCanDelete</c>).</summary>
    EditComments = 1L << 11,
    DeleteComments = 1L << 12,

    /// <summary>Adds and removes the token's user's reactions, of the provider's <c>ReactionKinds</c>.</summary>
    Reactions = 1L << 13,

    /// <summary>Writes a new inline comment on a diff line (<c>CreateInlineCommentAsync</c>), and on a range of
    /// lines.</summary>
    NewInlineComments = 1L << 14,
    MultiLineInlineComments = 1L << 15,

    /// <summary>Reads, adds and removes reactions on a pull request or an issue itself, not on its comments
    /// (<c>ItemReactionsAsync</c>, <c>AddItemReactionAsync</c>), of the provider's <c>ReactionKinds</c>.</summary>
    ItemReactions = 1L << 16,

    /// <summary>Rebases the source branch onto the target on the host (<c>RebaseSourceBranchAsync</c>).</summary>
    RebaseSourceBranch = 1L << 17,

    /// <summary>Starts a new resolvable general thread on a pull request or an issue (<c>StartThreadAsync</c>), beside
    /// a plain comment.</summary>
    StartThreads = 1L << 18,

    /// <summary>Reads the history entries of a pull request or an issue (<c>TimelineEventsAsync</c>).</summary>
    TimelineEvents = 1L << 19,

    /// <summary>The merge box's Update branch: the base merged into an out-of-date head on the host
    /// (<c>UpdateBranchAsync</c>).</summary>
    UpdateBranch = 1L << 20,

    /// <summary>The merged box's Delete branch and Restore branch (<c>HeadBranchExistsAsync</c>,
    /// <c>DeleteHeadBranchAsync</c>, <c>RestoreHeadBranchAsync</c>).</summary>
    DeleteHeadBranch = 1L << 21,

    /// <summary>The issue page's pinned comment, type, fields, projects and relationships
    /// (<c>IssueExtrasAsync</c>).</summary>
    IssueExtras = 1L << 22,

    /// <summary>The pull request page's projects and Development (the issues it closes)
    /// (<c>PullRequestExtrasAsync</c>).</summary>
    PullRequestExtras = 1L << 23,

    /// <summary>Pull request tasks: list, create, resolve or reopen, delete (<c>TasksAsync</c>, <c>CreateTaskAsync</c>,
    /// <c>SetTaskAsync</c>, <c>DeleteTaskAsync</c>).</summary>
    Tasks = 1L << 24,

    /// <summary>The merge checks of a pull request (<c>MergeChecksAsync</c>).</summary>
    MergeChecks = 1L << 25,

    /// <summary>The reports on a commit (<c>ReportsAsync</c>).</summary>
    Reports = 1L << 26,

    /// <summary>Replaces the description of a pull request (and of an issue, where the host has issues) with new raw
    /// markdown (<c>EditDescriptionAsync</c>), where the token's user may (<c>ViewerCanEditDescription</c>).</summary>
    EditDescription = 1L << 27,

    /// <summary>A pending review only the token's user sees until they submit it: its comments read back, new ones
    /// added, submitted with a review event, or discarded (<c>PendingReviewAsync</c>, <c>AddPendingCommentAsync</c>,
    /// <c>SubmitPendingReviewAsync</c>, <c>DiscardPendingReviewAsync</c>).</summary>
    PendingReviews = 1L << 28,

    /// <summary>The host renders suggested changes written in a diff comment's body (GitHub's <c>```suggestion</c>
    /// block, GitLab's <c>```suggestion:-N+M</c>), so the diff-line composer offers "Suggest a change".</summary>
    Suggestions = 1L << 29,

    /// <summary>A suggested change can be applied through the API (<c>ApplySuggestionAsync</c>, GitLab's
    /// <see cref="HostedReviewComment.Suggestions"/>).</summary>
    ApplySuggestions = 1L << 30,

    /// <summary>A comment can be hidden (minimized) on the host for everyone with a reason, and shown again
    /// (<c>HideCommentAsync</c>, <c>UnhideCommentAsync</c>), where the token's user may
    /// (<see cref="HostedComment.ViewerCanMinimize"/>, <see cref="HostedComment.ViewerCanUnminimize"/>).</summary>
    HideComments = 1L << 31,

    /// <summary>A comment of the pending review can be edited or deleted on its own before the review is sent
    /// (<c>EditPendingCommentAsync</c>, <c>DeletePendingCommentAsync</c>), through the host's own pending calls: a
    /// pending comment's id (<see cref="HostedPendingReview.IdBase"/>'s band) never goes to the published comments'
    /// endpoints.</summary>
    EditPendingComments = 1L << 32,

    /// <summary>A merged pull request's Revert: the host opens a new pull request that reverts it
    /// (<c>RevertPullRequestAsync</c>).</summary>
    RevertPullRequest = 1L << 33,
}

/// <summary>A pull request or an issue: one number space on GitHub, two on hosts where merge request !5 and issue #5
/// differ.</summary>
public abstract record HostedItem
{
    private HostedItem(int number) => Number = number;

    public int Number { get; }

    public sealed record PullRequest : HostedItem
    {
        public PullRequest(int number)
            : base(number)
        {
        }
    }

    public sealed record Issue : HostedItem
    {
        public Issue(int number)
            : base(number)
        {
        }
    }
}

/// <summary>The review thread a reply goes to: <paramref name="RootCommentID"/> is the thread's root comment,
/// <paramref name="HostKey"/> the host's own thread id where replies post to it instead (null on GitHub, which takes the
/// root comment's).</summary>
public sealed record HostedThreadRef(long RootCommentID, string? HostKey = null);

/// <summary>Which id space a <see cref="HostedCommentRef"/> is in (the Swift <c>HostedCommentRef.Kind</c>).</summary>
public enum HostedCommentKind
{
    General,
    Review,
}

/// <summary>A comment a write acts on: a general (conversation) comment or a review (inline) comment, separate id
/// spaces on some hosts; <paramref name="HostKey"/> is the comment's own (<see cref="HostedComment.HostKey"/>,
/// <see cref="HostedReviewComment.HostKey"/>).</summary>
public sealed record HostedCommentRef(HostedCommentKind Kind, long Id, string? HostKey = null);

/// <summary>What a diff line is (the Swift <c>HostedInlinePosition.LineKind</c>).</summary>
public enum HostedLineKind
{
    Added,
    Removed,
    Context,
}

/// <summary>
/// The diff line a new inline comment goes on, in the patch <paramref name="HeadSHA"/> was loaded at. An added line has
/// only <paramref name="NewLine"/>, a removed line only <paramref name="OldLine"/>, a context line both. A multi-line
/// comment ends at this line and starts at <paramref name="StartOldLine"/>/<paramref name="StartNewLine"/>, set by the
/// same rule for the first line (both null for a single line). <paramref name="HeadSHA"/> comes before the optional
/// values here (the Swift init has it last).
/// </summary>
/// <param name="OldPath">The file's path before a rename; null when it kept its path.</param>
/// <param name="HeadSHA">The pull request's head commit the shown patch was loaded at.</param>
public sealed record HostedInlinePosition(
    string Path, int? OldLine, int? NewLine, HostedLineKind LineKind, string HeadSHA, string? OldPath = null,
    int? StartOldLine = null, int? StartNewLine = null);

/// <summary>How a pull request's head is fetched locally: a ref of the base repository (<c>pull/&lt;n&gt;/head</c>,
/// fetched under <c>refs/</c>), a branch of a remote, or nothing, with the reason.</summary>
public abstract record HostedCheckout
{
    private HostedCheckout()
    {
    }

    /// <summary>The ref <paramref name="Name"/> of the base repository (the Swift case's unlabelled value).</summary>
    public sealed record Ref(string Name) : HostedCheckout;

    public sealed record Branch(string Remote, string Name) : HostedCheckout;

    public sealed record Unavailable(string Reason) : HostedCheckout;
}

/// <summary>A page of a repository on the host's website.</summary>
public abstract record HostedWebTarget
{
    private HostedWebTarget()
    {
    }

    public sealed record Repository : HostedWebTarget;

    public sealed record Branch(string Name) : HostedWebTarget;

    public sealed record Commit(string Sha) : HostedWebTarget;

    public sealed record PullRequest(int Number) : HostedWebTarget;

    public sealed record Issue(int Number) : HostedWebTarget;
}

/// <summary>A pull request to open: <paramref name="Head"/> is the branch with the changes (<c>owner:branch</c> for a
/// fork), <paramref name="Base"/> the branch it goes into.</summary>
public sealed record NewPullRequest(string Title, string Head, string Base, string? Body = null, bool Draft = false);

/// <summary>
/// Hands a client the access token. <paramref name="rejected"/> is the token a 401 just refused: a provider that can
/// renew it (an OAuth refresh) hands out a new one unless that already happened, and a constant token (a personal
/// access token) ignores it; null otherwise. Never logged: a client keeps the token out of its description, errors and
/// JSON. (The Mac <c>TokenProvider</c> of each client, one shared type here.)
/// </summary>
public delegate Task<string> HostingTokenProvider(string? rejected, CancellationToken cancellationToken);

/// <summary>A code host's client: the requests the app makes and the actions it offers (HostingProvider.swift).</summary>
public interface IHostingProvider
{
    HostingKind Kind { get; }

    HostingCapabilities Capabilities { get; }

    /// <summary>The ways a pull request can be merged.</summary>
    IReadOnlySet<HostedMergeMethod> MergeMethods { get; }

    /// <summary>The reaction kinds the token's user can add, in the order the host shows them (host names, as
    /// <see cref="HostedReaction.Kind"/>); empty without the <see cref="HostingCapabilities.Reactions"/>
    /// capability. None by default.</summary>
    IReadOnlyList<string> ReactionKinds => [];

    /// <summary>The reasons a comment can be hidden with, in the host's order (its own values, GitHub's
    /// <c>ReportedContentClassifiers</c>: <c>OUTDATED</c>, <c>OFF_TOPIC</c>...); empty without the
    /// <see cref="HostingCapabilities.HideComments"/> capability. None by default.</summary>
    IReadOnlyList<string> HideReasons => [];

    /// <summary>The merge options the provider takes (the UI shows only these); none by default.</summary>
    IReadOnlySet<HostedMergeOption> SupportedMergeOptions => new HashSet<HostedMergeOption>();

    /// <summary>While a pending review exists, the host holds back immediate inline comments, replies and reviews
    /// (GitHub's one pending review per user): they go through it instead (the <c>pending</c> overloads of
    /// <see cref="HostingProviderRoutes"/>). False by default.</summary>
    bool RoutesThroughPendingReview => false;

    /// <summary>How pull request <paramref name="pullRequest"/>'s head is fetched locally.</summary>
    HostedCheckout Checkout(HostedPullRequest pullRequest);

    /// <summary>The web page of <paramref name="target"/> in <paramref name="repo"/>; null when it has none.</summary>
    Uri? WebURL(HostedWebTarget target, HostedRepository repo);

    /// <summary>The account the token belongs to.</summary>
    Task<HostedUser> CurrentUserAsync(CancellationToken cancellationToken = default);

    /// <summary>The token's user's repositories, for a clone picker.</summary>
    Task<IReadOnlyList<HostedCloneRepository>> UserRepositoriesAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<HostedPullRequest>> PullRequestsAsync(
        HostedRepository repo, HostedListState state, CancellationToken cancellationToken = default);

    Task<HostedPullRequest> PullRequestAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>Issues only: the pull requests GitHub also lists as issues are left out.</summary>
    Task<IReadOnlyList<HostedIssue>> IssuesAsync(
        HostedRepository repo, HostedListState state, CancellationToken cancellationToken = default);

    Task<HostedIssue> IssueAsync(int number, HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>The open pull requests the token's user opened, as issue-shaped search results (no <c>head</c>/
    /// <c>base</c>; <c>draft</c> is set).</summary>
    Task<IReadOnlyList<HostedIssue>> MyOpenPullRequestsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>The open pull requests that ask the token's user (or one of their teams) for a review, as search
    /// results.</summary>
    Task<IReadOnlyList<HostedIssue>> ReviewRequestedPullRequestsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>The open issues (no pull requests) assigned to the token's user, as search results.</summary>
    Task<IReadOnlyList<HostedIssue>> AssignedOpenIssuesAsync(
        HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>The conversation comments of an issue or a pull request.</summary>
    Task<IReadOnlyList<HostedComment>> CommentsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<HostedReview>> ReviewsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>The inline comments of every review of pull request <paramref name="number"/>, roots and
    /// replies.</summary>
    Task<IReadOnlyList<HostedReviewComment>> ReviewCommentsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>Whether each review thread of pull request <paramref name="number"/> is resolved or outdated and
    /// whether the token's user may resolve it; <see cref="HostedReviewThreadState.RootCommentID"/> joins a state to
    /// its thread's root in <see cref="ReviewCommentsAsync"/>.</summary>
    Task<IReadOnlyList<HostedReviewThreadState>> ReviewThreadStatesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>A pull request's commits, oldest first (GitHub lists at most 250).</summary>
    Task<IReadOnlyList<HostedCommit>> PullRequestCommitsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>The files a pull request changes, with their patches (GitHub lists at most 3000).</summary>
    Task<IReadOnlyList<HostedPullRequestFile>> PullRequestFilesAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>The check runs of a commit (<paramref name="reference"/> is a commit id or a branch name).</summary>
    Task<IReadOnlyList<HostedCheckRun>> CheckRunsAsync(
        string reference, HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>The repository's own data (its default branch).</summary>
    Task<HostedRepositoryInfo> RepositoryInfoAsync(
        HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>The repository's labels, for a new pull request.</summary>
    Task<IReadOnlyList<HostedLabel>> LabelsAsync(HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>The users an issue or a pull request can be assigned to.</summary>
    Task<IReadOnlyList<HostedUser>> AssignableUsersAsync(
        HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>The repository's collaborators, the users a review can be requested from (403 without push
    /// access).</summary>
    Task<IReadOnlyList<HostedUser>> CollaboratorsAsync(
        HostedRepository repo, CancellationToken cancellationToken = default);

    Task<HostedPullRequest> CreatePullRequestAsync(
        NewPullRequest pullRequest, HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>Asks <paramref name="users"/> to review pull request <paramref name="number"/> (each by its
    /// <see cref="HostedUser.ReviewerID"/>, else its login).</summary>
    Task RequestReviewersAsync(
        IReadOnlyList<HostedUser> users, int number, HostedRepository repo,
        CancellationToken cancellationToken = default);

    /// <summary>Adds labels (by name) to an issue or a pull request.</summary>
    Task AddLabelsAsync(
        IReadOnlyList<string> names, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default);

    /// <summary>Assigns <paramref name="users"/> to an issue or a pull request (each by its
    /// <see cref="HostedUser.ReviewerID"/>, else its login).</summary>
    Task AddAssigneesAsync(
        IReadOnlyList<HostedUser> users, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default);

    Task<HostedComment> CommentAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default);

    /// <summary>Replies to review thread <paramref name="thread"/> on pull request <paramref name="number"/>.</summary>
    Task<HostedReviewComment> ReplyAsync(
        HostedThreadRef thread, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default);

    /// <summary>Resolves (<paramref name="resolved"/> true) or unresolves the review thread <paramref name="state"/>
    /// is of, and returns whether it is resolved as the host answers it.</summary>
    Task<bool> SetReviewThreadAsync(
        HostedReviewThreadState state, bool resolved, CancellationToken cancellationToken = default);

    Task<HostedReview> ReviewAsync(
        int number, HostedRepository repo, HostedReviewEvent reviewEvent, string? body,
        CancellationToken cancellationToken = default);

    /// <summary>Revokes the token's user's approval of pull request <paramref name="number"/> (only with the
    /// <see cref="HostingCapabilities.Unapprove"/> capability). A host without it refuses it unsent.</summary>
    Task UnapproveAsync(int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused("this host cannot revoke an approval");

    /// <summary>Merges only while the head is still <paramref name="sha"/> (409 otherwise,
    /// <see cref="HostingErrorKind.HeadChanged"/> for GitHub).</summary>
    Task MergeAsync(
        int number, HostedRepository repo, HostedMergeMethod method, string sha,
        CancellationToken cancellationToken = default);

    /// <summary>The same with <paramref name="options"/>, each one the provider lists in
    /// <see cref="SupportedMergeOptions"/>. By default (no options): an empty <paramref name="options"/> is the plain
    /// merge, any other is refused unsent.</summary>
    async Task MergeAsync(
        int number, HostedRepository repo, HostedMergeMethod method, string sha, HostedMergeOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.IsEmpty)
            throw HostingError.ValidationFailed("this host takes no merge options");
        await MergeAsync(number, repo, method, sha, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes (<paramref name="open"/> false) or reopens an issue or a pull request.</summary>
    Task SetOpenAsync(bool open, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default);

    /// <summary>Replies to the general comment <paramref name="comment"/> of <paramref name="item"/> (only with the
    /// <see cref="HostingCapabilities.GeneralReplies"/> capability; a host without it refuses it unsent).</summary>
    Task<HostedComment> ReplyAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, string body,
        CancellationToken cancellationToken = default) =>
        Refused<HostedComment>("this host cannot reply to a general comment");

    /// <summary>Resolves (<paramref name="resolved"/> true) or reopens the general thread whose root is
    /// <paramref name="root"/> (only with the <see cref="HostingCapabilities.ResolveGeneralThreads"/> capability), and
    /// returns whether it is resolved as the host answers it.</summary>
    Task<bool> SetGeneralThreadAsync(
        HostedCommentRef root, HostedItem item, HostedRepository repo, bool resolved,
        CancellationToken cancellationToken = default) =>
        Refused<bool>("this host cannot resolve a general comment");

    /// <summary>Replaces the body of <paramref name="comment"/> with <paramref name="body"/> (only with the
    /// <see cref="HostingCapabilities.EditComments"/> capability).</summary>
    Task EditCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, string body,
        CancellationToken cancellationToken = default) =>
        Refused("this host cannot edit a comment");

    /// <summary>Replaces the description of <paramref name="item"/> with <paramref name="body"/>, raw markdown (only
    /// with the <see cref="HostingCapabilities.EditDescription"/> capability).</summary>
    Task EditDescriptionAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default) =>
        Refused("this host cannot edit a description");

    /// <summary>Deletes <paramref name="comment"/> (only with the <see cref="HostingCapabilities.DeleteComments"/>
    /// capability).</summary>
    Task DeleteCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default) =>
        Refused("this host cannot delete a comment");

    /// <summary>Adds the token's user's reaction <paramref name="kind"/> (one of <see cref="ReactionKinds"/>) to
    /// <paramref name="comment"/> (only with <see cref="HostingCapabilities.Reactions"/>).</summary>
    Task AddReactionAsync(
        string kind, HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default) =>
        Refused("this host cannot add a reaction");

    /// <summary>Removes the token's user's reaction <paramref name="kind"/> from <paramref name="comment"/> (only with
    /// <see cref="HostingCapabilities.Reactions"/>).</summary>
    Task RemoveReactionAsync(
        string kind, HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default) =>
        Refused("this host cannot remove a reaction");

    /// <summary>Hides <paramref name="comment"/> for everyone with <paramref name="reason"/>, one of
    /// <see cref="HideReasons"/> (only with <see cref="HostingCapabilities.HideComments"/>).</summary>
    Task HideCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo, string reason,
        CancellationToken cancellationToken = default) =>
        Refused("this host cannot hide a comment");

    /// <summary>Shows a hidden <paramref name="comment"/> again (only with
    /// <see cref="HostingCapabilities.HideComments"/>).</summary>
    Task UnhideCommentAsync(
        HostedCommentRef comment, HostedItem item, HostedRepository repo,
        CancellationToken cancellationToken = default) =>
        Refused("this host cannot unhide a comment");

    /// <summary>Writes a new inline comment at <paramref name="position"/> on pull request <paramref name="number"/>
    /// (only with <see cref="HostingCapabilities.NewInlineComments"/>, and
    /// <see cref="HostingCapabilities.MultiLineInlineComments"/> for a start line).</summary>
    Task<HostedReviewComment> CreateInlineCommentAsync(
        HostedInlinePosition position, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default) =>
        Refused<HostedReviewComment>("this host cannot write a new inline comment");

    /// <summary>The reactions on <paramref name="item"/> itself (not on its comments), one per kind in
    /// <see cref="ReactionKinds"/> order and then any other kind given, the token's user's marked (only with
    /// <see cref="HostingCapabilities.ItemReactions"/>).</summary>
    Task<IReadOnlyList<HostedReaction>> ItemReactionsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused<IReadOnlyList<HostedReaction>>("this host cannot read the reactions of a pull request");

    /// <summary>Adds the token's user's reaction <paramref name="kind"/> to <paramref name="item"/> itself (only with
    /// <see cref="HostingCapabilities.ItemReactions"/>).</summary>
    Task AddItemReactionAsync(
        string kind, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused("this host cannot add a reaction to a pull request");

    /// <summary>Removes the token's user's reaction <paramref name="kind"/> from <paramref name="item"/> itself (only
    /// with <see cref="HostingCapabilities.ItemReactions"/>).</summary>
    Task RemoveItemReactionAsync(
        string kind, HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused("this host cannot remove a reaction from a pull request");

    /// <summary>The approval box's data of pull request <paramref name="number"/> (GitLab's approvals); a provider
    /// without one throws.</summary>
    Task<HostedApprovals> ApprovalsAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused<HostedApprovals>("this host has no approval box");

    /// <summary>Rebases pull request <paramref name="number"/>'s source branch onto its target on the host, while its
    /// head is still <paramref name="sha"/> (<see cref="HostingErrorKind.HeadChanged"/> otherwise), and returns once the
    /// host has finished it (only with <see cref="HostingCapabilities.RebaseSourceBranch"/>); the host's own failure is
    /// thrown.</summary>
    Task RebaseSourceBranchAsync(
        int number, HostedRepository repo, string sha, CancellationToken cancellationToken = default) =>
        Refused("this host cannot rebase the source branch");

    /// <summary>Starts a new resolvable general thread on <paramref name="item"/> with <paramref name="body"/> as its
    /// first note (only with <see cref="HostingCapabilities.StartThreads"/>).</summary>
    Task<HostedComment> StartThreadAsync(
        HostedItem item, HostedRepository repo, string body, CancellationToken cancellationToken = default) =>
        Refused<HostedComment>("this host cannot start a thread");

    /// <summary>The history entries of <paramref name="item"/> that are not comments (system notes, state, label and
    /// milestone changes), in any order (only with <see cref="HostingCapabilities.TimelineEvents"/>).</summary>
    Task<IReadOnlyList<HostedTimelineEvent>> TimelineEventsAsync(
        HostedItem item, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused<IReadOnlyList<HostedTimelineEvent>>("this host has no history entries");

    /// <summary>The role on the repository of each of <paramref name="userIDs"/> who is a member, by user id, in the
    /// host's words ("Owner", "Developer"), the badge GitLab's page puts on their comments; a user who is not a member
    /// is left out. A host without member roles knows none.</summary>
    Task<IReadOnlyDictionary<long, string>> MemberRolesAsync(
        IReadOnlyList<long> userIDs, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<long, string>>(new Dictionary<long, string>());

    /// <summary>Merges the base into pull request <paramref name="number"/>'s head on the host while the head is still
    /// <paramref name="expectedHeadSHA"/> (<see cref="HostingErrorKind.HeadChanged"/> otherwise); returns once the host
    /// accepted it (only with <see cref="HostingCapabilities.UpdateBranch"/>).</summary>
    Task UpdateBranchAsync(
        int number, HostedRepository repo, string expectedHeadSHA, CancellationToken cancellationToken = default) =>
        Refused("this host cannot update the branch");

    /// <summary>Whether branch <paramref name="branch"/> of <paramref name="repo"/> exists (only with
    /// <see cref="HostingCapabilities.DeleteHeadBranch"/>).</summary>
    Task<bool> HeadBranchExistsAsync(
        string branch, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused<bool>("this host cannot read branches");

    /// <summary>Deletes branch <paramref name="branch"/> of <paramref name="repo"/> (only with
    /// <see cref="HostingCapabilities.DeleteHeadBranch"/>).</summary>
    Task DeleteHeadBranchAsync(string branch, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused("this host cannot delete the branch");

    /// <summary>Makes branch <paramref name="branch"/> of <paramref name="repo"/> again at <paramref name="sha"/> (only
    /// with <see cref="HostingCapabilities.DeleteHeadBranch"/>).</summary>
    Task RestoreHeadBranchAsync(
        string branch, string sha, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused("this host cannot restore the branch");

    /// <summary>Opens a new pull request that reverts merged pull request <paramref name="number"/>, and returns its
    /// number (only with <see cref="HostingCapabilities.RevertPullRequest"/>). A host without it refuses it
    /// unsent.</summary>
    Task<int> RevertPullRequestAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused<int>("this host cannot revert a pull request");

    /// <summary>Issue <paramref name="number"/>'s pinned comment, type, fields, projects and relationships (only with
    /// <see cref="HostingCapabilities.IssueExtras"/>).</summary>
    Task<HostedIssueExtras> IssueExtrasAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused<HostedIssueExtras>("this host has no issue extras");

    /// <summary>Pull request <paramref name="number"/>'s projects and the issues it closes (only with
    /// <see cref="HostingCapabilities.PullRequestExtras"/>).</summary>
    Task<HostedPullRequestExtras> PullRequestExtrasAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused<HostedPullRequestExtras>("this host has no pull request extras");

    /// <summary>Pull request <paramref name="number"/>'s tasks, oldest first (only with
    /// <see cref="HostingCapabilities.Tasks"/>).</summary>
    Task<IReadOnlyList<HostedTask>> TasksAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused<IReadOnlyList<HostedTask>>("this host has no tasks");

    /// <summary>Adds a task with <paramref name="body"/> to pull request <paramref name="number"/> (only with
    /// <see cref="HostingCapabilities.Tasks"/>).</summary>
    Task<HostedTask> CreateTaskAsync(
        int number, HostedRepository repo, string body, CancellationToken cancellationToken = default) =>
        Refused<HostedTask>("this host has no tasks");

    /// <summary>Marks task <paramref name="id"/> done (<paramref name="resolved"/>) or not (only with
    /// <see cref="HostingCapabilities.Tasks"/>).</summary>
    Task SetTaskAsync(
        long id, bool resolved, int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused("this host has no tasks");

    /// <summary>Deletes task <paramref name="id"/> (only with <see cref="HostingCapabilities.Tasks"/>).</summary>
    Task DeleteTaskAsync(long id, int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused("this host has no tasks");

    /// <summary>Pull request <paramref name="number"/>'s merge checks (only with
    /// <see cref="HostingCapabilities.MergeChecks"/>).</summary>
    Task<IReadOnlyList<HostedMergeCheck>> MergeChecksAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused<IReadOnlyList<HostedMergeCheck>>("this host has no merge checks");

    /// <summary>The reports on commit <paramref name="sha"/> (only with
    /// <see cref="HostingCapabilities.Reports"/>).</summary>
    Task<IReadOnlyList<HostedReport>> ReportsAsync(
        string sha, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused<IReadOnlyList<HostedReport>>("this host has no reports");

    /// <summary>The token's user's pending review of pull request <paramref name="number"/>, empty when there is none
    /// (only with <see cref="HostingCapabilities.PendingReviews"/>).</summary>
    Task<HostedPendingReview> PendingReviewAsync(
        int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused<HostedPendingReview>("this host has no pending reviews");

    /// <summary>Adds a pending comment with <paramref name="body"/> at <paramref name="target"/> to
    /// <paramref name="review"/> (the one <see cref="PendingReviewAsync"/> read; empty: a new one is started) (only
    /// with <see cref="HostingCapabilities.PendingReviews"/>).</summary>
    Task AddPendingCommentAsync(
        HostedPendingTarget target, HostedPendingReview review, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default) =>
        Refused("this host has no pending reviews");

    /// <summary>Publishes every comment of <paramref name="review"/> as one review with
    /// <paramref name="reviewEvent"/> and the summary <paramref name="body"/> (only with
    /// <see cref="HostingCapabilities.PendingReviews"/>).</summary>
    Task SubmitPendingReviewAsync(
        HostedPendingReview review, int number, HostedRepository repo, HostedReviewEvent reviewEvent, string? body,
        CancellationToken cancellationToken = default) =>
        Refused("this host has no pending reviews");

    /// <summary>Deletes <paramref name="review"/> and its comments (only with
    /// <see cref="HostingCapabilities.PendingReviews"/>).</summary>
    Task DiscardPendingReviewAsync(
        HostedPendingReview review, int number, HostedRepository repo,
        CancellationToken cancellationToken = default) =>
        Refused("this host has no pending reviews");

    /// <summary>Replaces the raw markdown of pending comment <paramref name="comment"/> (a
    /// <see cref="HostedReviewComment.IsPending"/>'s: its id in <see cref="HostedPendingReview.IdBase"/>'s band, its
    /// <c>HostKey</c>) of pull request <paramref name="number"/> with <paramref name="body"/> (only with
    /// <see cref="HostingCapabilities.EditPendingComments"/>).</summary>
    Task EditPendingCommentAsync(
        HostedCommentRef comment, int number, HostedRepository repo, string body,
        CancellationToken cancellationToken = default) =>
        Refused("this host cannot edit a pending comment");

    /// <summary>Deletes pending comment <paramref name="comment"/> of pull request <paramref name="number"/>; the rest
    /// of the pending review stays (only with <see cref="HostingCapabilities.EditPendingComments"/>).</summary>
    Task DeletePendingCommentAsync(
        HostedCommentRef comment, int number, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused("this host cannot delete a pending comment");

    /// <summary>Applies suggestion <paramref name="id"/> (a <see cref="HostedSuggestion.Id"/>) as a commit on the
    /// source branch (only with <see cref="HostingCapabilities.ApplySuggestions"/>).</summary>
    Task ApplySuggestionAsync(long id, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused("this host cannot apply a suggestion");

    /// <summary>Applies suggestions <paramref name="ids"/> together as one commit on the source branch (GitLab's
    /// batch; only with <see cref="HostingCapabilities.ApplySuggestions"/>).</summary>
    Task ApplySuggestionsAsync(
        IReadOnlyList<long> ids, HostedRepository repo, CancellationToken cancellationToken = default) =>
        Refused("this host cannot apply suggestions");

    /// <summary>A refusal sent nowhere: <see cref="HostingErrorKind.ValidationFailed"/> with
    /// <paramref name="message"/>, thrown when awaited.</summary>
    private static Task Refused(string message) => Task.FromException(HostingError.ValidationFailed(message));

    private static Task<T> Refused<T>(string message) => Task.FromException<T>(HostingError.ValidationFailed(message));
}

/// <summary>The writes that go through the token's user's pending review where the host routes them there
/// (HostingProvider.swift's protocol extension: not requirements, so a provider cannot override them).</summary>
public static class HostingProviderRoutes
{
    extension(IHostingProvider provider)
    {
        /// <summary>A new inline comment: a pending comment of <paramref name="pending"/> where the host routes through
        /// it, else <see cref="IHostingProvider.CreateInlineCommentAsync"/>.</summary>
        public async Task CreateInlineCommentAsync(
            HostedInlinePosition position, int number, HostedRepository repo, string body, HostedPendingReview? pending,
            CancellationToken cancellationToken = default)
        {
            if (pending is not null && provider.Routes(pending))
            {
                await provider.AddPendingCommentAsync(
                    new HostedPendingTarget.Line(position), pending, number, repo, body, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await provider.CreateInlineCommentAsync(position, number, repo, body, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>A reply: a pending reply in <paramref name="pending"/> where the host routes through it, else
        /// <see cref="IHostingProvider.ReplyAsync(HostedThreadRef, int, HostedRepository, string, CancellationToken)"/>.</summary>
        public async Task ReplyAsync(
            HostedThreadRef thread, int number, HostedRepository repo, string body, HostedPendingReview? pending,
            CancellationToken cancellationToken = default)
        {
            if (pending is not null && provider.Routes(pending))
            {
                await provider.AddPendingCommentAsync(
                    new HostedPendingTarget.Reply(thread), pending, number, repo, body, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await provider.ReplyAsync(thread, number, repo, body, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>A review: <paramref name="pending"/> submitted with <paramref name="reviewEvent"/> where the host
        /// routes through it, else <see cref="IHostingProvider.ReviewAsync"/>.</summary>
        public async Task ReviewAsync(
            int number, HostedRepository repo, HostedReviewEvent reviewEvent, string? body,
            HostedPendingReview? pending, CancellationToken cancellationToken = default)
        {
            if (pending is not null && provider.Routes(pending))
            {
                await provider.SubmitPendingReviewAsync(pending, number, repo, reviewEvent, body, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await provider.ReviewAsync(number, repo, reviewEvent, body, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>Whether immediate writes go through <paramref name="pending"/>
        /// (<see cref="IHostingProvider.RoutesThroughPendingReview"/>, and one exists).</summary>
        private bool Routes(HostedPendingReview pending) => provider.RoutesThroughPendingReview && !pending.IsEmpty;
    }
}
