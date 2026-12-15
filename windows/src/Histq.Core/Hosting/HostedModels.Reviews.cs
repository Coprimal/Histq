// The review models: reviews, inline comments and their threads, suggested changes, thread states and the pending
// review. Ported from HostedModels.swift at 76522de (HostedReview to HostedPendingTarget) and GitHubReviewThreads.swift
// at 76522de (the HostedReviewThread model; its grouping comes with the GitHub client). The mapping rules are in
// HostedModels.cs.
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>
/// A submitted (or pending) review of a pull request.
///
/// The id rule, for this, <see cref="HostedCheckRun"/>, <see cref="HostedComment"/> and
/// <see cref="HostedReviewComment"/>: every value a host maps has an <c>Id</c> unique within its pull request, since
/// views key on it. A host without stable numeric ids uses a synthetic id from a stable key (<see cref="SyntheticIds"/>:
/// a 63-bit FNV-1a hash of the kind and the key, a collision resolved by probing), and each host's mapping test asserts
/// that the ids are unique.
/// </summary>
public sealed record HostedReview
{
    [JsonPropertyName("id")]
    public required long Id { get; init; }

    [JsonPropertyName("user")]
    public HostedUser? User { get; init; }

    /// <summary><c>APPROVED</c>, <c>CHANGES_REQUESTED</c>, <c>COMMENTED</c>, <c>DISMISSED</c> or <c>PENDING</c>: the
    /// app tells all five apart, and other hosts map into them.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("body")]
    public string? Body { get; init; }

    [JsonPropertyName("body_html")]
    public string? BodyHTML { get; init; }

    [JsonPropertyName("html_url")]
    public string? HtmlURL { get; init; }

    [JsonPropertyName("submitted_at")]
    public DateTimeOffset? SubmittedAt { get; init; }

    /// <summary>As in <see cref="HostedComment"/>.</summary>
    [JsonPropertyName("author_association")]
    public string? AuthorAssociation { get; init; }

    /// <summary>The reviewer's own vote where the host has more than the state (Azure DevOps' 10 approved, 5 approved
    /// with suggestions, 0 no vote, -5 waiting for the author, -10 rejected), and whether they must review; null
    /// elsewhere. Not part of the JSON.</summary>
    [JsonIgnore]
    public int? Vote { get; init; }

    [JsonIgnore]
    public bool? IsRequired { get; init; }
}

/// <summary>
/// An inline comment of a pull request review, on a file and a line (<c>GET .../pulls/&lt;n&gt;/comments</c>). A reply
/// has <see cref="InReplyToID"/> set to its thread's root comment; the root's <see cref="PullRequestReviewID"/> is the
/// review the thread belongs to. Only <see cref="Id"/> and <see cref="Path"/> are required: GitHub may leave out or
/// null the rest, and one missing field must not make every thread of the pull request fail to decode. Its
/// <see cref="Id"/> follows the id rule of <see cref="HostedReview"/>.
/// </summary>
public sealed record HostedReviewComment
{
    [JsonPropertyName("id")]
    public required long Id { get; init; }

    [JsonPropertyName("pull_request_review_id")]
    public long? PullRequestReviewID { get; init; }

    /// <summary>The root comment of the thread this reply belongs to; null for a root comment.</summary>
    [JsonPropertyName("in_reply_to_id")]
    public long? InReplyToID { get; init; }

    [JsonPropertyName("path")]
    public required string Path { get; init; }

    /// <summary>The line in the current diff, or the last line of a multi-line comment. It may be null (an outdated
    /// comment), where <see cref="OriginalLine"/>, the line in the diff the comment was written on, takes
    /// over.</summary>
    [JsonPropertyName("line")]
    public int? Line { get; init; }

    [JsonPropertyName("original_line")]
    public int? OriginalLine { get; init; }

    /// <summary>The first line of a multi-line comment; null for a single line.</summary>
    [JsonPropertyName("start_line")]
    public int? StartLine { get; init; }

    [JsonPropertyName("original_start_line")]
    public int? OriginalStartLine { get; init; }

    /// <summary><c>LEFT</c> (the old file) or <c>RIGHT</c> (the new file).</summary>
    [JsonPropertyName("side")]
    public string? Side { get; init; }

    /// <summary>The diff hunk the comment was written on, ending at the commented line.</summary>
    [JsonPropertyName("diff_hunk")]
    public string? DiffHunk { get; init; }

    /// <summary>The host's raw markdown, what Edit starts from.</summary>
    [JsonPropertyName("body")]
    public string? Body { get; init; }

    [JsonPropertyName("body_html")]
    public string? BodyHTML { get; init; }

    [JsonPropertyName("user")]
    public HostedUser? User { get; init; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonPropertyName("html_url")]
    public string? HtmlURL { get; init; }

    /// <summary>As in <see cref="HostedComment"/>: the host's own key for writes (GitHub's <c>node_id</c>).</summary>
    [JsonPropertyName("node_id")]
    public string? HostKey { get; init; }

    /// <summary>As in <see cref="HostedComment"/>.</summary>
    [JsonPropertyName("author_association")]
    public string? AuthorAssociation { get; init; }

    /// <summary>As in <see cref="HostedComment"/>: not part of the JSON, the host's mapping sets these.</summary>
    [JsonIgnore]
    public bool ViewerCanEdit { get; init; }

    [JsonIgnore]
    public bool ViewerCanDelete { get; init; }

    [JsonIgnore]
    public IReadOnlyList<HostedReaction> Reactions { get; init; } = [];

    /// <summary>As in <see cref="HostedComment"/>: a resolved thread's resolver and when, on its root
    /// (GitLab).</summary>
    [JsonIgnore]
    public HostedUser? ResolvedBy { get; init; }

    [JsonIgnore]
    public DateTimeOffset? ResolvedAt { get; init; }

    /// <summary>A comment of the token's user's pending review (<see cref="HostedPendingReview"/>), not published yet:
    /// its <see cref="Id"/> is in <see cref="HostedPendingReview.IdBase"/>'s band. Not part of the JSON.</summary>
    [JsonIgnore]
    public bool IsPending { get; init; }

    /// <summary>Whether the token's user may react to it, where the host says (GitHub's <c>viewerCanReact</c> on a
    /// pending comment; false on GitLab's draft notes, which have no award emoji); null: the host's reactions rule
    /// alone (any published comment). Not part of the JSON.</summary>
    [JsonIgnore]
    public bool? ViewerCanReact { get; init; }

    /// <summary>The suggested changes of the comment's body as the host knows them (GitLab's), in the body's order;
    /// empty elsewhere. Not part of the JSON.</summary>
    [JsonIgnore]
    public IReadOnlyList<HostedSuggestion> Suggestions { get; init; } = [];

    /// <summary>As in <see cref="HostedComment"/>: hidden on the host, why, and the token's user's rights; not part of
    /// the JSON.</summary>
    [JsonIgnore]
    public bool IsMinimized { get; init; }

    [JsonIgnore]
    public string? MinimizedReason { get; init; }

    [JsonIgnore]
    public bool ViewerCanMinimize { get; init; }

    [JsonIgnore]
    public bool ViewerCanUnminimize { get; init; }

    public bool Equals(HostedReviewComment? other) =>
        other is not null && Id == other.Id && PullRequestReviewID == other.PullRequestReviewID
        && InReplyToID == other.InReplyToID && Path == other.Path && Line == other.Line
        && OriginalLine == other.OriginalLine && StartLine == other.StartLine
        && OriginalStartLine == other.OriginalStartLine && Side == other.Side && DiffHunk == other.DiffHunk
        && Body == other.Body && BodyHTML == other.BodyHTML && Equals(User, other.User)
        && CreatedAt == other.CreatedAt && HtmlURL == other.HtmlURL && HostKey == other.HostKey
        && AuthorAssociation == other.AuthorAssociation && ViewerCanEdit == other.ViewerCanEdit
        && ViewerCanDelete == other.ViewerCanDelete && Reactions.SequenceEqual(other.Reactions)
        && Equals(ResolvedBy, other.ResolvedBy) && ResolvedAt == other.ResolvedAt && IsPending == other.IsPending
        && ViewerCanReact == other.ViewerCanReact && Suggestions.SequenceEqual(other.Suggestions)
        && IsMinimized == other.IsMinimized && MinimizedReason == other.MinimizedReason
        && ViewerCanMinimize == other.ViewerCanMinimize && ViewerCanUnminimize == other.ViewerCanUnminimize;

    public override int GetHashCode() => HashCode.Combine(Id, Path, Line, Body, IsPending);
}

/// <summary>A suggested change in a diff comment, as GitLab's discussions list it (<c>notes[].suggestions[]</c>): the
/// new-side lines <paramref name="FromLine"/>...<paramref name="ToLine"/> it replaces, their text then
/// (<paramref name="FromContent"/>) and its replacement (<paramref name="ToContent"/>), whether the token's user may
/// apply it now (<paramref name="Appliable"/>) and whether it was applied. (The Swift init has the two lines before
/// <c>appliable</c>.)</summary>
public sealed record HostedSuggestion(
    long Id, bool Appliable, bool Applied, int? FromLine = null, int? ToLine = null, string? FromContent = null,
    string? ToContent = null);

/// <summary>
/// The state of a pull request's review thread, from GitHub's GraphQL API: REST has a thread's comments but not
/// whether it is resolved. <paramref name="RootCommentID"/> joins it to the thread's root
/// <see cref="HostedReviewComment"/>.
/// </summary>
/// <param name="Id">The thread's GraphQL node id, which resolving and unresolving take.</param>
/// <param name="IsOutdated">The diff changed under the thread since it was written.</param>
/// <param name="ViewerCanResolve">Whether the token's user may resolve or unresolve it (GitHub allows it to writers and
/// the author).</param>
/// <param name="RootCommentID">The REST id of the thread's first comment (GraphQL's <c>fullDatabaseId</c>, else
/// <c>databaseId</c>); null when GitHub leaves both out.</param>
/// <param name="Status">As <see cref="HostedComment.ThreadStatus"/>: the host's own status next to
/// <paramref name="IsResolved"/> (Azure DevOps); null elsewhere.</param>
public sealed record HostedReviewThreadState(
    string Id, bool IsResolved, bool IsOutdated, bool ViewerCanResolve, bool ViewerCanUnresolve,
    long? RootCommentID = null, string? Status = null);

/// <summary>The token's user's pending review of a pull request (<c>PendingReviewAsync</c>): comments only they see
/// until they submit it. Empty (<see cref="IsEmpty"/>) when there is none.</summary>
public sealed record HostedPendingReview
{
    /// <summary>The first id of the pending comments' band: digits only (the app's slot ids take them as they are),
    /// below the app's optimistic ids (<c>1 &lt;&lt; 62</c>) and above any id a host gives a comment, so a draft's id
    /// never meets a note's.</summary>
    public const long IdBase = 1L << 61;

    /// <summary>The review's own key (GitHub's <c>PullRequestReview</c> node id); null when there is none, and on hosts
    /// whose drafts belong to no review (GitLab's draft notes).</summary>
    public string? HostKey { get; init; }

    /// <summary>The review's REST id (GitHub's), so a published list that also returns its comments leaves them
    /// out.</summary>
    public long? ReviewID { get; init; }

    /// <summary>The pull request's own key a new review is made on (GitHub's node id); null when unknown.</summary>
    public string? PullRequestKey { get; init; }

    /// <summary>Its comments on diff lines and replies to threads, each <see cref="HostedReviewComment.IsPending"/>,
    /// ids in the <see cref="IdBase"/> band.</summary>
    public IReadOnlyList<HostedReviewComment> Comments { get; init; } = [];

    /// <summary>No review and no comment: nothing is pending.</summary>
    public bool IsEmpty => HostKey is null && Comments.Count == 0;

    /// <summary>The id of the pending comment the host numbers <paramref name="hostID"/>.</summary>
    public static long Id(long hostID) => IdBase + (hostID & (IdBase - 1));

    /// <summary>Whether <paramref name="id"/> is a pending comment's (<see cref="Id"/>'s band, <see cref="IdBase"/> up
    /// to the app's optimistic ids).</summary>
    public static bool IsPending(long id) => id >= IdBase && id < IdBase << 1;

    /// <summary>The host's own number of the pending comment <paramref name="id"/> (a GitLab draft note's id), null for
    /// an id outside the band: a published comment's id never goes to a pending comment's endpoint, nor a draft's to a
    /// published one's.</summary>
    public static long? HostID(long id) => IsPending(id) ? id - IdBase : null;

    /// <summary>
    /// <paramref name="published"/> (the host's review comments) without any comment of this review (a host that lists
    /// them there too), then this review's comments, a reply the host names by its thread's key only (no <c>Path</c>,
    /// no <c>InReplyToID</c>; the key in <c>HostKey</c>, GitLab's <c>discussion_id</c>) joined to that thread's root,
    /// whose path it takes. A reply whose thread is not in <paramref name="published"/> is left out: it has no line to
    /// show on.
    /// </summary>
    public IReadOnlyList<HostedReviewComment> Merged(IReadOnlyList<HostedReviewComment> published)
    {
        ArgumentNullException.ThrowIfNull(published);
        var pendingIDs = Comments.Select(comment => unchecked(comment.Id - IdBase)).ToHashSet();
        var kept = published
            .Where(comment => !pendingIDs.Contains(comment.Id)
                && (ReviewID is null || comment.PullRequestReviewID != ReviewID))
            .ToList();
        var roots = new Dictionary<string, HostedReviewComment>(StringComparer.Ordinal);
        foreach (var comment in kept)
        {
            if (comment.InReplyToID is null && comment.HostKey is { } key)
                roots.TryAdd(key, comment);
        }

        foreach (var comment in Comments)
        {
            if (comment.InReplyToID is not null || comment.Path.Length > 0)
                kept.Add(comment);
            else if (comment.HostKey is { } key && roots.TryGetValue(key, out var root))
                kept.Add(comment with { InReplyToID = root.Id, Path = root.Path });
        }

        return kept;
    }

    public bool Equals(HostedPendingReview? other) =>
        other is not null && HostKey == other.HostKey && ReviewID == other.ReviewID
        && PullRequestKey == other.PullRequestKey && Comments.SequenceEqual(other.Comments);

    public override int GetHashCode() => HashCode.Combine(HostKey, ReviewID, PullRequestKey, Comments.Count);
}

/// <summary>Where a pending comment goes: a diff line (a new thread) or a reply to a thread,
/// <see cref="HostedThreadRef.HostKey"/> the thread's own key (GitHub's thread node id, GitLab's discussion
/// id).</summary>
public abstract record HostedPendingTarget
{
    private HostedPendingTarget()
    {
    }

    public sealed record Line(HostedInlinePosition Position) : HostedPendingTarget;

    public sealed record Reply(HostedThreadRef Thread) : HostedPendingTarget;
}

/// <summary>A review thread: a comment on a file's lines and the replies to it, shown under the review it was written
/// in. (GitHubReviewThreads.swift: the grouping of comments into threads comes with the GitHub client.)</summary>
public sealed partial record HostedReviewThread
{
    /// <summary>The root comment's id, even when GitHub did not return the root: replies post to it (GitHub refuses a
    /// reply to a reply).</summary>
    public required long Id { get; init; }

    /// <summary>The review the root comment was written in; null when GitHub gave the root none (an
    /// <c>unattached</c> thread).</summary>
    public long? ReviewID { get; init; }

    public required string Path { get; init; }

    /// <summary>The commented lines in the current diff, or in the diff the comment was written on when it is
    /// outdated. Both come from the same diff, so a range never mixes the two; <see cref="StartLine"/> is null for a
    /// single line.</summary>
    public int? StartLine { get; init; }

    public int? Line { get; init; }

    /// <summary><c>LEFT</c> (the old file) or <c>RIGHT</c> (the new file).</summary>
    public string? Side { get; init; }

    /// <summary>The diff changed under the thread since it was written: from the state, else from the root having no
    /// line in the current diff.</summary>
    public required bool IsOutdated { get; init; }

    /// <summary>The root's diff hunk, ending at the commented line.</summary>
    public string? DiffHunk { get; init; }

    /// <summary>The root first, then the replies oldest first.</summary>
    public required IReadOnlyList<HostedReviewComment> Comments { get; init; }

    /// <summary>Null when the GraphQL load failed or has no thread for this root: resolving is unavailable
    /// then.</summary>
    public HostedReviewThreadState? State { get; init; }

    public bool Equals(HostedReviewThread? other) =>
        other is not null && Id == other.Id && ReviewID == other.ReviewID && Path == other.Path
        && StartLine == other.StartLine && Line == other.Line && Side == other.Side
        && IsOutdated == other.IsOutdated && DiffHunk == other.DiffHunk && Comments.SequenceEqual(other.Comments)
        && Equals(State, other.State);

    public override int GetHashCode() => HashCode.Combine(Id, ReviewID, Path, Line, Comments.Count);
}
