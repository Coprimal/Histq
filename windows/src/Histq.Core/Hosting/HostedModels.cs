// The parts of GitHub's REST v3 JSON that Histq shows. Requests ask for `application/vnd.github.full+json`, so bodies
// come as markdown (`body`) and as GitHub's sanitized HTML (`body_html`). States stay strings: GitHub adds values over
// time, and an unknown one must not make a whole list fail to decode. Dates are ISO 8601.
//
// Ported from HostedModels.swift at 76522de (the review models are in HostedModels.Reviews.cs, HostedPullRequestFile
// in its own file). How the Swift types map:
// - JSON: each Swift `CodingKeys` name is a JsonPropertyName; every member outside them is [JsonIgnore], so it is
//   neither read nor written. A non-optional Swift field is `required` (or a constructor parameter without a default)
//   and non-nullable: HostingHttp.Decode<T> then refuses JSON that leaves it out or sends null for it, as Swift's
//   decoder does.
// - Swift `Int` ids are `long` (see HostingProvider.cs); numbers, lines and counts are `int`. `Date` is
//   DateTimeOffset, `URL` is Uri.
// - Equality is the Swift `Equatable`: every member, lists element by element (a record with a list has its own
//   Equals). A nested Swift type that would share its name with a member is renamed (HostedIssueExtras.PinnedComment
//   and ParentIssue for `Pin` and `Parent`). A Swift init whose defaulted parameters come before required ones takes
//   them last here, by name.
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>A code host account. <paramref name="Name"/> only comes from <c>GET /user</c> and single-user requests;
/// <paramref name="ReviewerID"/> is what requesting a review from this user or assigning them sends, when a host takes
/// something else than the login (null means the login, GitHub): not part of the JSON, the host's mapping sets
/// it.</summary>
public sealed record HostedUser(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("login")] string Login,
    [property: JsonPropertyName("avatar_url")] string? AvatarURL = null,
    [property: JsonPropertyName("html_url")] string? HtmlURL = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonIgnore] string? ReviewerID = null);

/// <summary>A repository as <c>GET /repos/&lt;owner&gt;/&lt;name&gt;</c> returns it: only what a new pull request
/// needs.</summary>
public sealed record HostedRepositoryInfo
{
    [JsonPropertyName("full_name")]
    public string? FullName { get; init; }

    [JsonPropertyName("default_branch")]
    public required string DefaultBranch { get; init; }

    /// <summary>Not part of GitHub's JSON: where a host says it (GitLab's project <c>merge_method</c>), whether a merge
    /// adds a merge commit (<c>merge</c>, <c>rebase_merge</c>) or not (<c>ff</c>); null when unknown.</summary>
    [JsonIgnore]
    public bool? MergeCommit { get; init; }

    /// <summary>Not part of GitHub's JSON: the project's squash rule where a host has one (GitLab's
    /// <c>squash_option</c>).</summary>
    [JsonIgnore]
    public HostedSquashOption? SquashOption { get; init; }
}

/// <summary>Whether a merge squashes, as a project rules it (GitLab's <c>squash_option</c>): never, always, or the
/// user's choice starting checked (<see cref="DefaultOn"/>) or not (<see cref="DefaultOff"/>). Raw values in
/// <see cref="HostedRawValues"/>.</summary>
public enum HostedSquashOption
{
    Never,
    Always,
    DefaultOn,
    DefaultOff,
}

/// <summary>
/// What a host's approval box shows (GitLab's <c>GET .../approvals</c>): <see cref="Required"/> null or 0 means
/// approval is optional (GitLab Community Edition sends no <c>approvals_required</c>); <see cref="Left"/> how many are
/// still missing; who approved; and whether the token's user may approve and already has (null when the host does not
/// say).
/// </summary>
public sealed record HostedApprovals
{
    public int? Required { get; init; }

    public int? Left { get; init; }

    public IReadOnlyList<HostedUser> ApprovedBy { get; init; } = [];

    public bool? ViewerCanApprove { get; init; }

    public bool? ViewerHasApproved { get; init; }

    /// <summary>No approval is required.</summary>
    public bool IsOptional => (Required ?? 0) <= 0;

    public bool Equals(HostedApprovals? other) =>
        other is not null && Required == other.Required && Left == other.Left
        && ApprovedBy.SequenceEqual(other.ApprovedBy) && ViewerCanApprove == other.ViewerCanApprove
        && ViewerHasApproved == other.ViewerHasApproved;

    public override int GetHashCode() => HashCode.Combine(Required, Left, ApprovedBy.Count, ViewerCanApprove, ViewerHasApproved);
}

/// <summary>
/// What a host's merge box shows beyond <c>Mergeable</c>/<c>MergeableState</c>, from the single pull request where the
/// host gives it (GitLab's merge request): <paramref name="Status"/> is the host's own word for why it merges or not
/// (GitLab's <c>detailed_merge_status</c>, kept as sent: the app words the known values and treats any other as
/// blocked); <paramref name="CommitsBehind"/> how far the source branch is behind the target; whether the token's user
/// may merge; whether the merge deletes the source branch as it stands (<paramref name="DeletesSourceBranch"/>) and
/// squashes (<paramref name="SquashOnMerge"/>); the last merge or rebase error; and whether a rebase runs now.
/// </summary>
public sealed record HostedMergeDetails(
    string? Status = null, int? CommitsBehind = null, bool? ViewerCanMerge = null, bool? DeletesSourceBranch = null,
    bool? SquashOnMerge = null, string? MergeError = null, bool RebaseInProgress = false);

/// <summary>A repository as <c>GET /user/repos</c> lists it: what the Welcome page's clone picker needs.
/// <paramref name="FullName"/> is <c>owner/name</c>; <paramref name="CloneURL"/> the https URL <c>git clone</c>
/// takes.</summary>
public sealed record HostedCloneRepository(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("owner")] HostedUser Owner,
    [property: JsonPropertyName("clone_url")] string CloneURL,
    [property: JsonPropertyName("private")] bool IsPrivate,
    [property: JsonPropertyName("fork")] bool? Fork = null);

public sealed record HostedLabel
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary><c>RRGGBB</c> without <c>#</c>.</summary>
    [JsonPropertyName("color")]
    public string? Color { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }
}

/// <summary>A pull request's or issue's milestone where the host has milestones (GitLab's <c>milestone</c>): its
/// title, and its due date as the host wrote it (<c>YYYY-MM-DD</c>).</summary>
public sealed record HostedMilestone(string Title, string? DueDate = null);

/// <summary>A pull request's or issue's time tracking where the host has it (GitLab's <c>time_stats</c>): the estimate
/// and the time spent in seconds, and the host's own words for them ("1h 30m"), null when not set.</summary>
public sealed record HostedTimeStats(int Estimate = 0, int Spent = 0, string? HumanEstimate = null, string? HumanSpent = null)
{
    /// <summary>Neither an estimate nor time spent (GitLab's "No estimate or time spent").</summary>
    public bool IsEmpty => Estimate <= 0 && Spent <= 0;
}

/// <summary>One end of a pull request: the branch and the commit it points at.</summary>
public sealed record HostedBranchRef
{
    /// <summary><c>owner:branch</c>.</summary>
    [JsonPropertyName("label")]
    public string? Label { get; init; }

    [JsonPropertyName("ref")]
    public required string Ref { get; init; }

    [JsonPropertyName("sha")]
    public required string Sha { get; init; }
}

public sealed record HostedPullRequest
{
    [JsonPropertyName("id")]
    public required long Id { get; init; }

    [JsonPropertyName("number")]
    public required int Number { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    /// <summary><c>open</c> or <c>closed</c> (a merged pull request is <c>closed</c> with <see cref="MergedAt"/>
    /// set).</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("draft")]
    public bool? Draft { get; init; }

    [JsonPropertyName("user")]
    public HostedUser? User { get; init; }

    [JsonPropertyName("body")]
    public string? Body { get; init; }

    [JsonPropertyName("body_html")]
    public string? BodyHTML { get; init; }

    [JsonPropertyName("html_url")]
    public required string HtmlURL { get; init; }

    [JsonPropertyName("head")]
    public required HostedBranchRef Head { get; init; }

    [JsonPropertyName("base")]
    public required HostedBranchRef Base { get; init; }

    [JsonPropertyName("labels")]
    public IReadOnlyList<HostedLabel>? Labels { get; init; }

    [JsonPropertyName("assignees")]
    public IReadOnlyList<HostedUser>? Assignees { get; init; }

    [JsonPropertyName("requested_reviewers")]
    public IReadOnlyList<HostedUser>? RequestedReviewers { get; init; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; init; }

    [JsonPropertyName("merged_at")]
    public DateTimeOffset? MergedAt { get; init; }

    /// <summary>Only a single pull request (<c>GET .../pulls/&lt;n&gt;</c>) has this and the next ones.</summary>
    [JsonPropertyName("merged")]
    public bool? Merged { get; init; }

    [JsonPropertyName("mergeable")]
    public bool? Mergeable { get; init; }

    /// <summary>
    /// Why it merges or not: <c>clean</c>, <c>unstable</c> (failing checks that are not required), <c>has_hooks</c>,
    /// <c>blocked</c> (required reviews or checks), <c>behind</c> (out of date with the base), <c>dirty</c>
    /// (conflicts), <c>draft</c>, or <c>unknown</c> while GitHub still computes it. The app tells apart only
    /// <c>dirty</c>, <c>blocked</c> and <c>behind</c>, which other hosts map into; any other value or null is no
    /// obstacle, and the branch shows as mergeable only with <see cref="Mergeable"/> true. A draft is read from
    /// <see cref="Draft"/>, not from here.
    /// </summary>
    [JsonPropertyName("mergeable_state")]
    public string? MergeableState { get; init; }

    [JsonPropertyName("commits")]
    public int? Commits { get; init; }

    [JsonPropertyName("additions")]
    public int? Additions { get; init; }

    [JsonPropertyName("deletions")]
    public int? Deletions { get; init; }

    [JsonPropertyName("changed_files")]
    public int? ChangedFiles { get; init; }

    /// <summary>The reactions on the pull request itself (not on its comments), where the host has
    /// <see cref="HostingCapabilities.ItemReactions"/>: not part of the JSON (GitHub's <c>reactions</c> rollup is
    /// another shape); the app sets it from <c>ItemReactionsAsync</c>.</summary>
    [JsonIgnore]
    public IReadOnlyList<HostedReaction> Reactions { get; init; } = [];

    /// <summary>The merge box's details where the host gives them (GitLab); not part of the JSON: the host's mapping
    /// sets it.</summary>
    [JsonIgnore]
    public HostedMergeDetails? MergeDetails { get; init; }

    /// <summary>The sidebar's milestone and time tracking where the host gives them (GitLab); not part of the JSON:
    /// the host's mapping sets them.</summary>
    [JsonIgnore]
    public HostedMilestone? Milestone { get; init; }

    [JsonIgnore]
    public HostedTimeStats? TimeStats { get; init; }

    /// <summary>The merged box's "&lt;mergedBy&gt; merged commit &lt;mergeCommitSHA&gt;", and whether the token's user
    /// may push to the base repository (Delete branch), where the host gives them (GitHub); not part of the JSON: the
    /// host's mapping sets them.</summary>
    [JsonIgnore]
    public HostedUser? MergedBy { get; init; }

    [JsonIgnore]
    public string? MergeCommitSHA { get; init; }

    [JsonIgnore]
    public bool? ViewerCanPush { get; init; }

    /// <summary>The merge methods this pull request may use and the one it starts at, where the host sets them per
    /// pull request (Bitbucket: the destination branch's strategies); null falls back to the client's
    /// <c>MergeMethods</c>. Not part of the JSON: the host's mapping sets them.</summary>
    [JsonIgnore]
    public IReadOnlyList<HostedMergeMethod>? AllowedMergeMethods { get; init; }

    [JsonIgnore]
    public HostedMergeMethod? DefaultMergeMethod { get; init; }

    /// <summary>Whether merging closes (deletes) the source branch, as the pull request was created (Bitbucket's
    /// <c>close_source_branch</c>); null where the host has no such setting. Not part of the JSON.</summary>
    [JsonIgnore]
    public bool? ClosesSourceBranch { get; init; }

    /// <summary>How many of its tasks are open (Bitbucket's <c>task_count</c>); null where the host has none. Not part
    /// of the JSON.</summary>
    [JsonIgnore]
    public int? OpenTaskCount { get; init; }

    /// <summary>Whether the token's user may edit the description (<see cref="HostingCapabilities.EditDescription"/>),
    /// where the host's mapping knows it; null leaves it to the author (the app compares the viewer with
    /// <see cref="User"/>). Not part of the JSON.</summary>
    [JsonIgnore]
    public bool? ViewerCanEditDescription { get; init; }

    public bool Equals(HostedPullRequest? other) =>
        other is not null && Id == other.Id && Number == other.Number && Title == other.Title && State == other.State
        && Draft == other.Draft && Equals(User, other.User) && Body == other.Body && BodyHTML == other.BodyHTML
        && HtmlURL == other.HtmlURL && Head.Equals(other.Head) && Base.Equals(other.Base)
        && SequenceEquality.Equal(Labels, other.Labels) && SequenceEquality.Equal(Assignees, other.Assignees)
        && SequenceEquality.Equal(RequestedReviewers, other.RequestedReviewers) && CreatedAt == other.CreatedAt
        && UpdatedAt == other.UpdatedAt && MergedAt == other.MergedAt && Merged == other.Merged
        && Mergeable == other.Mergeable && MergeableState == other.MergeableState && Commits == other.Commits
        && Additions == other.Additions && Deletions == other.Deletions && ChangedFiles == other.ChangedFiles
        && Reactions.SequenceEqual(other.Reactions) && Equals(MergeDetails, other.MergeDetails)
        && Equals(Milestone, other.Milestone) && Equals(TimeStats, other.TimeStats)
        && Equals(MergedBy, other.MergedBy) && MergeCommitSHA == other.MergeCommitSHA
        && ViewerCanPush == other.ViewerCanPush
        && SequenceEquality.Equal(AllowedMergeMethods, other.AllowedMergeMethods)
        && DefaultMergeMethod == other.DefaultMergeMethod && ClosesSourceBranch == other.ClosesSourceBranch
        && OpenTaskCount == other.OpenTaskCount && ViewerCanEditDescription == other.ViewerCanEditDescription;

    public override int GetHashCode() => HashCode.Combine(Id, Number, Title, State, UpdatedAt);
}

public sealed record HostedIssue
{
    [JsonPropertyName("id")]
    public required long Id { get; init; }

    [JsonPropertyName("number")]
    public required int Number { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    /// <summary><c>open</c> or <c>closed</c>.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("user")]
    public HostedUser? User { get; init; }

    [JsonPropertyName("body")]
    public string? Body { get; init; }

    [JsonPropertyName("body_html")]
    public string? BodyHTML { get; init; }

    [JsonPropertyName("html_url")]
    public required string HtmlURL { get; init; }

    [JsonPropertyName("labels")]
    public IReadOnlyList<HostedLabel>? Labels { get; init; }

    [JsonPropertyName("assignees")]
    public IReadOnlyList<HostedUser>? Assignees { get; init; }

    /// <summary>The number of comments.</summary>
    [JsonPropertyName("comments")]
    public int? Comments { get; init; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; init; }

    [JsonPropertyName("closed_at")]
    public DateTimeOffset? ClosedAt { get; init; }

    /// <summary>Set when this "issue" is a pull request (GitHub's issue lists include them).</summary>
    [JsonPropertyName("pull_request")]
    public PullRequestLink? PullRequest { get; init; }

    /// <summary>Only a pull request's search result has it (<c>GET /search/issues</c>).</summary>
    [JsonPropertyName("draft")]
    public bool? Draft { get; init; }

    /// <summary>The reactions on the issue itself, as <see cref="HostedPullRequest.Reactions"/>.</summary>
    [JsonIgnore]
    public IReadOnlyList<HostedReaction> Reactions { get; init; } = [];

    /// <summary>The sidebar's milestone and time tracking, as <see cref="HostedPullRequest.Milestone"/> and
    /// <see cref="HostedPullRequest.TimeStats"/>.</summary>
    [JsonIgnore]
    public HostedMilestone? Milestone { get; init; }

    [JsonIgnore]
    public HostedTimeStats? TimeStats { get; init; }

    /// <summary>As <see cref="HostedPullRequest.ViewerCanEditDescription"/>.</summary>
    [JsonIgnore]
    public bool? ViewerCanEditDescription { get; init; }

    [JsonIgnore]
    public bool IsPullRequest => PullRequest is not null;

    public sealed record PullRequestLink
    {
        [JsonPropertyName("url")]
        public string? Url { get; init; }
    }

    public bool Equals(HostedIssue? other) =>
        other is not null && Id == other.Id && Number == other.Number && Title == other.Title && State == other.State
        && Equals(User, other.User) && Body == other.Body && BodyHTML == other.BodyHTML && HtmlURL == other.HtmlURL
        && SequenceEquality.Equal(Labels, other.Labels) && SequenceEquality.Equal(Assignees, other.Assignees)
        && Comments == other.Comments && CreatedAt == other.CreatedAt && UpdatedAt == other.UpdatedAt
        && ClosedAt == other.ClosedAt && Equals(PullRequest, other.PullRequest) && Draft == other.Draft
        && Reactions.SequenceEqual(other.Reactions) && Equals(Milestone, other.Milestone)
        && Equals(TimeStats, other.TimeStats) && ViewerCanEditDescription == other.ViewerCanEditDescription;

    public override int GetHashCode() => HashCode.Combine(Id, Number, Title, State, UpdatedAt);
}

/// <summary>One reaction kind on a comment: <paramref name="Kind"/> is the host's own name (GitHub's <c>content</c>,
/// GitLab's emoji name), so a host may show kinds beyond its <c>ReactionKinds</c>. <paramref name="ViewerReacted"/>:
/// whether the token's user is one of the <paramref name="Count"/>.</summary>
public sealed record HostedReaction(string Kind, int Count, bool ViewerReacted = false);

/// <summary>A conversation comment of an issue or a pull request. Its <see cref="Id"/> follows the id rule of
/// <see cref="HostedReview"/>. <see cref="Body"/> is the host's raw markdown on every host (what Edit starts from);
/// <see cref="BodyHTML"/> is only for showing it.</summary>
public sealed record HostedComment
{
    [JsonPropertyName("id")]
    public required long Id { get; init; }

    [JsonPropertyName("user")]
    public HostedUser? User { get; init; }

    [JsonPropertyName("body")]
    public string? Body { get; init; }

    [JsonPropertyName("body_html")]
    public string? BodyHTML { get; init; }

    [JsonPropertyName("html_url")]
    public string? HtmlURL { get; init; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>The comment this one answers directly (a reply to a reply keeps its own parent); null for a root. Not
    /// part of the JSON.</summary>
    [JsonIgnore]
    public long? ParentID { get; init; }

    /// <summary>A root's thread state where the host has one: null when it cannot be resolved. Not part of the
    /// JSON.</summary>
    [JsonIgnore]
    public bool? Resolvable { get; init; }

    [JsonIgnore]
    public bool? Resolved { get; init; }

    /// <summary>The host's own key that writes on the comment take, where its id is not enough: GitLab's discussion
    /// id, Bitbucket Data Center's comment version, Azure DevOps' thread id, GitHub's <c>node_id</c> (JSON
    /// <c>node_id</c>).</summary>
    [JsonPropertyName("node_id")]
    public string? HostKey { get; init; }

    /// <summary>The author's relation to the repository where the host gives it (GitHub's <c>author_association</c>:
    /// <c>OWNER</c>, <c>MEMBER</c>, <c>COLLABORATOR</c>, <c>CONTRIBUTOR</c>, <c>FIRST_TIME_CONTRIBUTOR</c>,
    /// <c>FIRST_TIMER</c>, <c>NONE</c>...), for the comment's badge; null elsewhere.</summary>
    [JsonPropertyName("author_association")]
    public string? AuthorAssociation { get; init; }

    /// <summary>Not part of the JSON (GitHub's <c>reactions</c> rollup is another shape): the host's mapping sets
    /// these.</summary>
    [JsonIgnore]
    public bool ViewerCanEdit { get; init; }

    [JsonIgnore]
    public bool ViewerCanDelete { get; init; }

    [JsonIgnore]
    public IReadOnlyList<HostedReaction> Reactions { get; init; } = [];

    /// <summary>A resolved root's resolver and when, where the host says (GitLab); not part of the JSON.</summary>
    [JsonIgnore]
    public HostedUser? ResolvedBy { get; init; }

    [JsonIgnore]
    public DateTimeOffset? ResolvedAt { get; init; }

    /// <summary>A root's thread status in the host's own words, where it has more than resolved or not (Azure DevOps'
    /// <c>active</c>, <c>pending</c>, <c>fixed</c>, <c>wontFix</c>, <c>closed</c>, <c>byDesign</c>); null elsewhere.
    /// Not part of the JSON.</summary>
    [JsonIgnore]
    public string? ThreadStatus { get; init; }

    /// <summary>Hidden (minimized) on the host for everyone, and why in the host's words (GitHub's
    /// <c>minimizedReason</c>: <c>outdated</c>, <c>off-topic</c>, <c>low-quality</c>...), and whether the token's user
    /// may hide or unhide it; false and null elsewhere. Not part of the JSON (GitHub's GraphQL read sets
    /// them).</summary>
    [JsonIgnore]
    public bool IsMinimized { get; init; }

    [JsonIgnore]
    public string? MinimizedReason { get; init; }

    [JsonIgnore]
    public bool ViewerCanMinimize { get; init; }

    [JsonIgnore]
    public bool ViewerCanUnminimize { get; init; }

    public bool Equals(HostedComment? other) =>
        other is not null && Id == other.Id && Equals(User, other.User) && Body == other.Body
        && BodyHTML == other.BodyHTML && HtmlURL == other.HtmlURL && CreatedAt == other.CreatedAt
        && UpdatedAt == other.UpdatedAt && ParentID == other.ParentID && Resolvable == other.Resolvable
        && Resolved == other.Resolved && HostKey == other.HostKey && AuthorAssociation == other.AuthorAssociation
        && ViewerCanEdit == other.ViewerCanEdit && ViewerCanDelete == other.ViewerCanDelete
        && Reactions.SequenceEqual(other.Reactions) && Equals(ResolvedBy, other.ResolvedBy)
        && ResolvedAt == other.ResolvedAt && ThreadStatus == other.ThreadStatus && IsMinimized == other.IsMinimized
        && MinimizedReason == other.MinimizedReason && ViewerCanMinimize == other.ViewerCanMinimize
        && ViewerCanUnminimize == other.ViewerCanUnminimize;

    public override int GetHashCode() => HashCode.Combine(Id, Body, UpdatedAt, Resolved);
}

/// <summary>
/// A history entry of a pull request's or an issue's timeline that is not a comment: a host's system note ("added 2
/// commits", "resolved all threads") or a state, label or milestone change. Its shape is open, so a host adds kinds
/// without a change here or in the app: <paramref name="Text"/> is the wording (a system note's Markdown body as the
/// host sent it, or Histq's plain words built from an event's fields), <paramref name="TextHTML"/> its HTML (the note
/// through MarkdownHTML, Histq's words escaped), <paramref name="Action"/> the host's own kind (GitLab's
/// <c>systemNoteMetadata.action</c>, or <c>state</c>, <c>label</c>, <c>milestone</c> for a resource event) and
/// <paramref name="Icon"/> its icon name (GitLab's <c>systemNoteIconName</c>), both null when unknown. Never a
/// comment: no reply, edit or reaction. <paramref name="Id"/> is unique within its item (<c>note-&lt;id&gt;</c>,
/// <c>state-&lt;id&gt;</c>...).
/// </summary>
/// <param name="DetailHTML">Sanitized HTML under the entry's line (Bitbucket's task text or the reviewers added), or
/// null.</param>
public sealed record HostedTimelineEvent(
    string Id, HostedUser? Actor, DateTimeOffset? CreatedAt, string Text, string? TextHTML = null,
    string? Action = null, string? Icon = null, string? DetailHTML = null);

/// <summary>A commit of a pull request (<c>GET .../pulls/&lt;n&gt;/commits</c>).</summary>
public sealed record HostedCommit
{
    [JsonPropertyName("sha")]
    public required string Sha { get; init; }

    [JsonPropertyName("html_url")]
    public string? HtmlURL { get; init; }

    [JsonPropertyName("commit")]
    public required Details Commit { get; init; }

    /// <summary>The GitHub account of the commit's author; null when its email belongs to no account.</summary>
    [JsonPropertyName("author")]
    public HostedUser? Author { get; init; }

    [JsonIgnore]
    public string Id => Sha;

    public sealed record Details
    {
        [JsonPropertyName("message")]
        public required string Message { get; init; }

        [JsonPropertyName("author")]
        public Signature? Author { get; init; }
    }

    public sealed record Signature
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("email")]
        public string? Email { get; init; }

        [JsonPropertyName("date")]
        public DateTimeOffset? Date { get; init; }
    }
}

/// <summary>A check run on a pull request's head commit. Its <see cref="Id"/> follows the id rule of
/// <see cref="HostedReview"/>.</summary>
public sealed record HostedCheckRun
{
    [JsonPropertyName("id")]
    public required long Id { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary><c>queued</c>, <c>in_progress</c> or <c>completed</c> (and a few newer waiting states). The app tells
    /// apart only <c>completed</c> from the rest, and shows any other value as it is (underscores as spaces), so other
    /// hosts map into <c>queued</c>, <c>in_progress</c> or <c>completed</c>.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    /// <summary>Set once completed: <c>success</c>, <c>failure</c>, <c>neutral</c>, <c>cancelled</c>, <c>skipped</c>,
    /// <c>timed_out</c>, <c>action_required</c>, <c>startup_failure</c>... The app counts <c>failure</c>,
    /// <c>timed_out</c>, <c>cancelled</c>, <c>action_required</c> and <c>startup_failure</c> as failed and
    /// <c>success</c> as passed; any other value is neutral and shown as it is. Other hosts map into these.</summary>
    [JsonPropertyName("conclusion")]
    public string? Conclusion { get; init; }

    [JsonPropertyName("html_url")]
    public string? HtmlURL { get; init; }

    [JsonPropertyName("started_at")]
    public DateTimeOffset? StartedAt { get; init; }

    [JsonPropertyName("completed_at")]
    public DateTimeOffset? CompletedAt { get; init; }
}

/// <summary>What GitHub's issue page shows beside the issue's JSON (<c>IssueExtrasAsync</c>): the pinned comment, the
/// issue type, the custom fields, the projects and the relationships.</summary>
public sealed record HostedIssueExtras
{
    public PinnedComment? Pin { get; init; }

    /// <summary>The issue type's name ("Bug"); null without one.</summary>
    public string? Type { get; init; }

    public IReadOnlyList<Field> Fields { get; init; } = [];

    /// <summary>The projects' titles; null when the token may not read them (GitHub's <c>read:project</c> scope),
    /// <see cref="ProjectCount"/> then says how many there are (null when that could not be read either).</summary>
    public IReadOnlyList<string>? Projects { get; init; } = [];

    public int? ProjectCount { get; init; } = 0;

    /// <summary>The parent issue.</summary>
    public ParentIssue? Parent { get; init; }

    public int SubIssues { get; init; }

    public int SubIssuesCompleted { get; init; }

    public int BlockedBy { get; init; }

    public int Blocking { get; init; }

    /// <summary>Whether the token's user may edit the issue (its description: <c>EditDescriptionAsync</c>); null when
    /// not read.</summary>
    public bool? ViewerCanUpdate { get; init; }

    /// <summary>The comment pinned on top of the issue: its REST id (<see cref="HostedComment.Id"/>), who pinned it
    /// and when (the Swift <c>HostedIssueExtras.Pin</c>).</summary>
    public sealed record PinnedComment(long CommentID, HostedUser? PinnedBy = null, DateTimeOffset? PinnedAt = null);

    /// <summary>A custom field shown on the issue: the repository's pinned ones, then any other with a value;
    /// <paramref name="Value"/> null when not set.</summary>
    public sealed record Field(string Name, string? Value = null);

    /// <summary>The Swift <c>HostedIssueExtras.Parent</c>.</summary>
    public sealed record ParentIssue(int Number, string Title);

    public bool Equals(HostedIssueExtras? other) =>
        other is not null && Equals(Pin, other.Pin) && Type == other.Type && Fields.SequenceEqual(other.Fields)
        && SequenceEquality.Equal(Projects, other.Projects) && ProjectCount == other.ProjectCount
        && Equals(Parent, other.Parent) && SubIssues == other.SubIssues
        && SubIssuesCompleted == other.SubIssuesCompleted && BlockedBy == other.BlockedBy
        && Blocking == other.Blocking && ViewerCanUpdate == other.ViewerCanUpdate;

    public override int GetHashCode() => HashCode.Combine(Pin, Type, Fields.Count, ProjectCount, Parent, SubIssues);
}

/// <summary>What GitHub's pull request sidebar shows beside the pull request's JSON (<c>PullRequestExtrasAsync</c>):
/// its projects and the issues it closes (Development).</summary>
public sealed record HostedPullRequestExtras
{
    /// <summary>As <see cref="HostedIssueExtras.Projects"/> and <see cref="HostedIssueExtras.ProjectCount"/>.</summary>
    public IReadOnlyList<string>? Projects { get; init; } = [];

    public int? ProjectCount { get; init; } = 0;

    /// <summary>Null when they could not be read (the projects may still have been).</summary>
    public IReadOnlyList<ClosingIssue>? ClosingIssues { get; init; } = [];

    /// <summary>An issue the pull request closes when merged, maybe of another repository
    /// (<paramref name="Repository"/> is "owner/name").</summary>
    public sealed record ClosingIssue(int Number, string Title, bool IsOpen, string Repository, string? Url = null);

    public bool Equals(HostedPullRequestExtras? other) =>
        other is not null && SequenceEquality.Equal(Projects, other.Projects) && ProjectCount == other.ProjectCount
        && SequenceEquality.Equal(ClosingIssues, other.ClosingIssues);

    public override int GetHashCode() => HashCode.Combine(Projects?.Count, ProjectCount, ClosingIssues?.Count);
}

/// <summary>A pull request task (Bitbucket's): its text, whether it is done, who made it, and the comment it hangs
/// on.</summary>
/// <param name="CommentID">The comment it was made on; null for one of the pull request itself.</param>
/// <param name="ResolvedAt">When it was last marked done (null while open), and by whom
/// (<paramref name="ResolvedBy"/>).</param>
public sealed record HostedTask(
    long Id, string Body, bool IsResolved, HostedUser? Creator = null, DateTimeOffset? CreatedAt = null,
    long? CommentID = null, DateTimeOffset? ResolvedAt = null, HostedUser? ResolvedBy = null);

/// <summary>A report on a commit (Bitbucket's Code Insights): its title, <paramref name="Result"/> (<c>PASSED</c>,
/// <c>FAILED</c>, <c>PENDING</c>, or null when the reporter gave none), its type (<c>SECURITY</c>, <c>COVERAGE</c>,
/// <c>TEST</c>, <c>BUG</c>), who reported it and its page.</summary>
public sealed record HostedReport(
    string Id, string Title, string? Result = null, string? ReportType = null, string? Reporter = null,
    Uri? Link = null);

/// <summary>One of a pull request's merge checks (Bitbucket's <c>mergeability/checks</c>): what it checks (the host's
/// words, or its type when the host names none), whether it passed (<c>PASSED</c>, <c>FAILED</c>, <c>PENDING</c>,
/// <c>SKIPPED</c>, <c>UNKNOWN</c>), whether it must pass, and whether it blocks the merge now.</summary>
public sealed record HostedMergeCheck(string Name, string Status, bool Required = false, bool Blocking = false);
