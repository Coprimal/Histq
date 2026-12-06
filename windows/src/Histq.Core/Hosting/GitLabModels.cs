// The parts of GitLab's REST v4 JSON that GitLabClient maps into the hosted models (HostedModels.cs). Keys are snake
// case, each named on its member (HostingHttp.JsonOptions matches names exactly); dates stay strings and are parsed by
// GitLabDate, so one odd date never makes a whole list fail. Only fields that are not deprecated are read:
// `detailed_merge_status`, not `merge_status` or `has_conflicts`; `draft`, not `work_in_progress`; `assignees`, not
// `assignee`.
//
// Ported from GitLabModels.swift at 76522de. Differences from the Swift structs:
// - Records whose non-optional Swift members are required constructor parameters (a missing one, or a null in one,
//   fails the value as Swift's decoder does); Swift `Int` ids are `long`, iids, line numbers and counts `int`.
// - The awards of a note state are (Name, UserID) tuples, as the Swift ones.
// - GitLabDate reads what Swift's ISO8601FormatStyle reads (with fractional seconds, then without): a date, `T`, a time
//   with optional fractional seconds, then `Z` or an offset (`+03:00`, `+0300`); anything else is null.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Histq.Core;

/// <summary>GitLab's ISO 8601 dates, with or without fractional seconds, in UTC (<c>Z</c>) or with an offset
/// (<c>+03:00</c>).</summary>
internal static partial class GitLabDate
{
    /// <summary><paramref name="text"/> as a date; null for null or any other form.</summary>
    internal static DateTimeOffset? Parse(string? text)
    {
        if (text is null || Iso8601().Match(text) is not { Success: true } match)
            return null;
        var fraction = match.Groups["fraction"].Value;
        var zone = match.Groups["zone"].Value;
        var normalized = match.Groups["date"].Value
            + (fraction.Length == 0 ? "" : "." + fraction[..Math.Min(fraction.Length, 7)].PadRight(7, '0'))
            + (zone == "Z" ? "+00:00" : zone.Length == 5 ? $"{zone[..3]}:{zone[3..]}" : zone);
        var format = fraction.Length == 0 ? "yyyy-MM-dd'T'HH:mm:sszzz" : "yyyy-MM-dd'T'HH:mm:ss.fffffffzzz";
        return DateTimeOffset.TryParseExact(
            normalized, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
    }

    [GeneratedRegex(
        @"^(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})(?:\.(?<fraction>[0-9]+))?(?<zone>Z|[+-][0-9]{2}:?[0-9]{2})\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Iso8601();
}

internal sealed record GitLabUser(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl = null,
    [property: JsonPropertyName("web_url")] string? WebUrl = null)
{
    /// <summary><c>ReviewerID</c> is the numeric id, which GitLab's <c>assignee_ids</c> and <c>reviewer_ids</c>
    /// take.</summary>
    [JsonIgnore]
    public HostedUser Hosted =>
        new(Id, Username, AvatarUrl, WebUrl, Name, Id.ToString(CultureInfo.InvariantCulture));
}

/// <summary>A project member (<c>GET /projects/:id/members/all</c>): only what the role badge needs.</summary>
internal sealed record GitLabMember(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("access_level")] int AccessLevel);

internal sealed record GitLabNamespace(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("full_path")] string FullPath,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl = null,
    [property: JsonPropertyName("web_url")] string? WebUrl = null);

/// <summary>A project as <c>GET /projects?simple=true</c> and <c>GET /projects/:id</c> return it.
/// <c>Visibility</c>: <c>public</c>, <c>internal</c> or <c>private</c> (the simple list may leave it out).
/// <c>MergeMethod</c>: <c>merge</c>, <c>rebase_merge</c> or <c>ff</c>; <c>SquashOption</c>: <c>never</c>,
/// <c>always</c>, <c>default_on</c> or <c>default_off</c> (a single project only).</summary>
internal sealed record GitLabProject(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("path_with_namespace")] string PathWithNamespace,
    [property: JsonPropertyName("http_url_to_repo")] string? HttpUrlToRepo = null,
    [property: JsonPropertyName("default_branch")] string? DefaultBranch = null,
    [property: JsonPropertyName("visibility")] string? Visibility = null,
    [property: JsonPropertyName("namespace")] GitLabNamespace? Namespace = null,
    [property: JsonPropertyName("forked_from_project")] GitLabProject.Forked? ForkedFromProject = null,
    [property: JsonPropertyName("merge_method")] string? MergeMethod = null,
    [property: JsonPropertyName("squash_option")] string? SquashOption = null)
{
    internal sealed record Forked([property: JsonPropertyName("id")] long Id);
}

/// <summary>A label of an item: its name alone, or the details (<c>with_labels_details=true</c>, and
/// <c>GET /projects/:id/labels</c>).</summary>
[JsonConverter(typeof(GitLabLabelConverter))]
internal sealed record GitLabLabel(string Name, string? Color = null, string? Description = null)
{
    /// <summary>The color as <c>RRGGBB</c> (GitLab sends <c>#RRGGBB</c>); null for any other form.</summary>
    [JsonIgnore]
    public HostedLabel Hosted
    {
        get
        {
            var hex = Color is null ? null : Color.StartsWith('#') ? Color[1..] : Color;
            var valid = hex is { Length: 6 } && hex.All(char.IsAsciiHexDigit) ? hex : null;
            return new HostedLabel { Name = Name, Color = valid, Description = Description };
        }
    }
}

/// <summary>Reads a label written as a string (its name) or as an object with a required <c>name</c> and optional
/// <c>color</c> and <c>description</c>; anything else fails the value.</summary>
internal sealed class GitLabLabelConverter : JsonConverter<GitLabLabel>
{
    public override GitLabLabel Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return new GitLabLabel(reader.GetString()!);
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("not a label");
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (!root.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
            throw new JsonException("a label without its name");
        return new GitLabLabel(name.GetString()!, OptionalString(root, "color"), OptionalString(root, "description"));
    }

    public override void Write(Utf8JsonWriter writer, GitLabLabel value, JsonSerializerOptions options) =>
        throw new NotSupportedException();

    /// <summary>Swift's <c>decodeIfPresent(String.self)</c>: missing or null is null, another type fails.</summary>
    private static string? OptionalString(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw new JsonException("not a string");
    }
}

internal sealed record GitLabPipeline(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("ref")] string? Ref = null,
    [property: JsonPropertyName("sha")] string? Sha = null,
    [property: JsonPropertyName("web_url")] string? WebUrl = null,
    [property: JsonPropertyName("created_at")] string? CreatedAt = null,
    [property: JsonPropertyName("started_at")] string? StartedAt = null,
    [property: JsonPropertyName("finished_at")] string? FinishedAt = null);

/// <summary>
/// A merge request. <c>DescriptionHtml</c> only with <c>render_html=true</c> (a single merge request); <c>State</c>
/// <c>opened</c>, <c>closed</c>, <c>locked</c> (being merged) or <c>merged</c>; <c>SourceProjectId</c> another one than
/// <c>TargetProjectId</c> for a fork's branch; <c>ChangesCount</c> a number as a string, <c>1000+</c> past GitLab's
/// limit, or null; <c>HeadPipeline</c> only on a single merge request, for a user who can see pipelines. Only a single
/// merge request: with <c>include_diverged_commits_count=true</c>, how many commits the source branch is behind the
/// target; with <c>include_rebase_in_progress=true</c>, whether a rebase runs; the token's user's <c>can_merge</c>; the
/// merge's branch deletion and squash; the last merge or rebase error. The milestone and time tracking come with the
/// list and the single merge request.
/// </summary>
internal sealed record GitLabMergeRequest(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("iid")] int Iid,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("web_url")] string WebUrl,
    [property: JsonPropertyName("source_branch")] string SourceBranch,
    [property: JsonPropertyName("target_branch")] string TargetBranch,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("description_html")] string? DescriptionHtml = null,
    [property: JsonPropertyName("draft")] bool? Draft = null,
    [property: JsonPropertyName("author")] GitLabUser? Author = null,
    [property: JsonPropertyName("assignees")] IReadOnlyList<GitLabUser>? Assignees = null,
    [property: JsonPropertyName("reviewers")] IReadOnlyList<GitLabUser>? Reviewers = null,
    [property: JsonPropertyName("labels")] IReadOnlyList<GitLabLabel>? Labels = null,
    [property: JsonPropertyName("source_project_id")] long? SourceProjectId = null,
    [property: JsonPropertyName("target_project_id")] long? TargetProjectId = null,
    [property: JsonPropertyName("sha")] string? Sha = null,
    [property: JsonPropertyName("diff_refs")] GitLabMergeRequest.DiffRefs? DiffRefsValue = null,
    [property: JsonPropertyName("merged_at")] string? MergedAt = null,
    [property: JsonPropertyName("created_at")] string? CreatedAt = null,
    [property: JsonPropertyName("updated_at")] string? UpdatedAt = null,
    [property: JsonPropertyName("detailed_merge_status")] string? DetailedMergeStatus = null,
    [property: JsonPropertyName("changes_count")] string? ChangesCount = null,
    [property: JsonPropertyName("user_notes_count")] int? UserNotesCount = null,
    [property: JsonPropertyName("head_pipeline")] GitLabPipeline? HeadPipeline = null,
    [property: JsonPropertyName("diverged_commits_count")] int? DivergedCommitsCount = null,
    [property: JsonPropertyName("rebase_in_progress")] bool? RebaseInProgress = null,
    [property: JsonPropertyName("user")] GitLabMergeRequest.Rights? User = null,
    [property: JsonPropertyName("should_remove_source_branch")] bool? ShouldRemoveSourceBranch = null,
    [property: JsonPropertyName("force_remove_source_branch")] bool? ForceRemoveSourceBranch = null,
    [property: JsonPropertyName("squash_on_merge")] bool? SquashOnMerge = null,
    [property: JsonPropertyName("merge_error")] string? MergeError = null,
    [property: JsonPropertyName("milestone")] GitLabMilestone? Milestone = null,
    [property: JsonPropertyName("time_stats")] GitLabTimeStats? TimeStats = null)
{
    internal sealed record Rights([property: JsonPropertyName("can_merge")] bool? CanMerge = null);

    internal sealed record DiffRefs(
        [property: JsonPropertyName("base_sha")] string? BaseSha = null,
        [property: JsonPropertyName("head_sha")] string? HeadSha = null,
        [property: JsonPropertyName("start_sha")] string? StartSha = null);
}

/// <summary>An issue; <c>State</c> is <c>opened</c> or <c>closed</c>.</summary>
internal sealed record GitLabIssue(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("iid")] int Iid,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("web_url")] string WebUrl,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("author")] GitLabUser? Author = null,
    [property: JsonPropertyName("assignees")] IReadOnlyList<GitLabUser>? Assignees = null,
    [property: JsonPropertyName("labels")] IReadOnlyList<GitLabLabel>? Labels = null,
    [property: JsonPropertyName("user_notes_count")] int? UserNotesCount = null,
    [property: JsonPropertyName("created_at")] string? CreatedAt = null,
    [property: JsonPropertyName("updated_at")] string? UpdatedAt = null,
    [property: JsonPropertyName("closed_at")] string? ClosedAt = null,
    [property: JsonPropertyName("milestone")] GitLabMilestone? Milestone = null,
    [property: JsonPropertyName("time_stats")] GitLabTimeStats? TimeStats = null);

/// <summary>A merge request's or issue's <c>milestone</c>.</summary>
internal sealed record GitLabMilestone(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("due_date")] string? DueDate = null)
{
    [JsonIgnore]
    public HostedMilestone Hosted => new(Title, DueDate);
}

/// <summary>A merge request's or issue's <c>time_stats</c>: seconds, and GitLab's words for them (null when not
/// set).</summary>
internal sealed record GitLabTimeStats(
    [property: JsonPropertyName("time_estimate")] int? TimeEstimate = null,
    [property: JsonPropertyName("total_time_spent")] int? TotalTimeSpent = null,
    [property: JsonPropertyName("human_time_estimate")] string? HumanTimeEstimate = null,
    [property: JsonPropertyName("human_total_time_spent")] string? HumanTotalTimeSpent = null)
{
    [JsonIgnore]
    public HostedTimeStats Hosted => new(TimeEstimate ?? 0, TotalTimeSpent ?? 0, HumanTimeEstimate, HumanTotalTimeSpent);
}

/// <summary>A note (a comment), from <c>/notes</c> or inside a discussion. <c>Type</c> is <c>DiffNote</c> for a comment
/// on a diff line, <c>DiscussionNote</c> in a thread, and null for a plain comment. Only a merge request's notes say
/// who resolved the note's thread and when; a diff note's suggested changes come with the discussions list only, in its
/// body's order.</summary>
internal sealed record GitLabNote(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("body")] string? Body = null,
    [property: JsonPropertyName("author")] GitLabUser? Author = null,
    [property: JsonPropertyName("created_at")] string? CreatedAt = null,
    [property: JsonPropertyName("system")] bool? IsSystem = null,
    [property: JsonPropertyName("resolvable")] bool? Resolvable = null,
    [property: JsonPropertyName("resolved")] bool? Resolved = null,
    [property: JsonPropertyName("resolved_by")] GitLabUser? ResolvedBy = null,
    [property: JsonPropertyName("resolved_at")] string? ResolvedAt = null,
    [property: JsonPropertyName("position")] GitLabNote.Position? PositionValue = null,
    [property: JsonPropertyName("suggestions")] IReadOnlyList<GitLabNote.Suggestion>? Suggestions = null)
{
    [JsonIgnore]
    public bool IsDiffNote => Type == "DiffNote" || PositionValue is not null;

    internal sealed record Suggestion(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("from_line")] int? FromLine = null,
        [property: JsonPropertyName("to_line")] int? ToLine = null,
        [property: JsonPropertyName("appliable")] bool? Appliable = null,
        [property: JsonPropertyName("applied")] bool? Applied = null,
        [property: JsonPropertyName("from_content")] string? FromContent = null,
        [property: JsonPropertyName("to_content")] string? ToContent = null)
    {
        [JsonIgnore]
        public HostedSuggestion Hosted =>
            new(Id, Appliable ?? false, Applied ?? false, FromLine, ToLine, FromContent, ToContent);
    }

    /// <summary>Where a diff note sits: an added line has only <c>NewLine</c>, a removed one only <c>OldLine</c>, an
    /// unchanged one both. <c>HeadSha</c> is the head of the diff it sits on.</summary>
    internal sealed record Position(
        [property: JsonPropertyName("head_sha")] string? HeadSha = null,
        [property: JsonPropertyName("old_path")] string? OldPath = null,
        [property: JsonPropertyName("new_path")] string? NewPath = null,
        [property: JsonPropertyName("old_line")] int? OldLine = null,
        [property: JsonPropertyName("new_line")] int? NewLine = null,
        [property: JsonPropertyName("line_range")] LineRange? LineRangeValue = null);

    internal sealed record LineRange(
        [property: JsonPropertyName("start")] Point? Start = null,
        [property: JsonPropertyName("end")] Point? End = null);

    internal sealed record Point(
        [property: JsonPropertyName("old_line")] int? OldLine = null,
        [property: JsonPropertyName("new_line")] int? NewLine = null);
}

/// <summary>A draft note of a merge request (<c>GET .../draft_notes</c>, GitLab 15.11+): the token's user's,
/// unpublished. It has no author or date; a reply names its thread (<c>DiscussionId</c>), a diff note has a
/// <c>Position</c>, a general one neither.</summary>
internal sealed record GitLabDraftNote(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("note")] string? Note = null,
    [property: JsonPropertyName("discussion_id")] string? DiscussionId = null,
    [property: JsonPropertyName("position")] GitLabNote.Position? Position = null);

/// <summary>A thread: <c>Id</c> is a hex string, which replying and resolving take.</summary>
internal sealed record GitLabDiscussion(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("notes")] IReadOnlyList<GitLabNote> Notes);

/// <summary>What GitLab's GraphQL adds to a note that REST lacks: the token's user's rights (<c>adminNote</c>, which
/// covers editing and deleting; <c>resolveNote</c>) and the note's awards, each with its emoji name and the user's
/// numeric id (the trailing number of the user's global id); a system note's kind
/// (<c>systemNoteMetadata.action</c>) and icon name (<c>systemNoteIconName</c>), null when GitLab gives none.</summary>
internal sealed record GitLabNoteState(
    bool CanAdmin, bool? CanResolve, IReadOnlyList<(string Name, long? UserID)> Awards, string? SystemAction = null,
    string? SystemIcon = null);

/// <summary>A discussion's resolver and when (GraphQL <c>resolvedBy</c>, <c>resolvedAt</c>), which issues have only
/// there.</summary>
internal sealed record GitLabResolution(HostedUser? User, DateTimeOffset? At);

/// <summary>A resource event of a merge request or an issue (<c>resource_state_events</c>,
/// <c>resource_label_events</c>, <c>resource_milestone_events</c>): who and when, and the event's own fields
/// (<c>state</c>; <c>label</c> or <c>milestone</c> with <c>action</c> <c>add</c>/<c>remove</c>). A deleted label or
/// milestone is null.</summary>
internal sealed record GitLabResourceEvent(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("user")] GitLabUser? User = null,
    [property: JsonPropertyName("created_at")] string? CreatedAt = null,
    [property: JsonPropertyName("state")] string? State = null,
    [property: JsonPropertyName("action")] string? Action = null,
    [property: JsonPropertyName("label")] GitLabLabel? Label = null,
    [property: JsonPropertyName("milestone")] GitLabResourceEvent.Milestone? MilestoneValue = null,
    [property: JsonPropertyName("source_commit")] string? SourceCommit = null,
    [property: JsonPropertyName("source_merge_request")] GitLabResourceEvent.Reference? SourceMergeRequest = null)
{
    internal sealed record Milestone([property: JsonPropertyName("title")] string Title);

    internal sealed record Reference([property: JsonPropertyName("iid")] int? Iid = null);
}

/// <summary>One load of an item's discussions: the REST threads, the GraphQL note states by REST note id, each
/// discussion's <c>resolved</c> and resolver by REST discussion id and the item's own awards (all null when the GraphQL
/// read failed), and the token's user's id (null when unknown).</summary>
internal sealed record GitLabThreads(
    IReadOnlyList<GitLabDiscussion> Discussions, IReadOnlyDictionary<long, GitLabNoteState>? NoteStates,
    IReadOnlyDictionary<string, bool>? DiscussionResolved,
    IReadOnlyDictionary<string, GitLabResolution>? DiscussionResolution,
    IReadOnlyList<(string Name, long? UserID)>? ItemAwards, long? ViewerID);

internal sealed record GitLabCommit(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("author_name")] string? AuthorName = null,
    [property: JsonPropertyName("author_email")] string? AuthorEmail = null,
    [property: JsonPropertyName("authored_date")] string? AuthoredDate = null,
    [property: JsonPropertyName("web_url")] string? WebUrl = null);

/// <summary>A file of <c>GET .../merge_requests/:iid/diffs</c>: <c>Diff</c> is the file's hunks without a header,
/// empty for a binary file, and left out (<c>Collapsed</c>, <c>TooLarge</c>) past GitLab's diff limits.</summary>
internal sealed record GitLabDiff(
    [property: JsonPropertyName("old_path")] string OldPath,
    [property: JsonPropertyName("new_path")] string NewPath,
    [property: JsonPropertyName("diff")] string? Diff = null,
    [property: JsonPropertyName("new_file")] bool? NewFile = null,
    [property: JsonPropertyName("renamed_file")] bool? RenamedFile = null,
    [property: JsonPropertyName("deleted_file")] bool? DeletedFile = null,
    [property: JsonPropertyName("too_large")] bool? TooLarge = null,
    [property: JsonPropertyName("collapsed")] bool? Collapsed = null);

/// <summary><c>GET .../approvals</c>: on every tier <c>approved_by</c> lists the users who approved, and
/// <c>user_can_approve</c> and <c>user_has_approved</c> say what the token's user may do; <c>approvals_required</c>
/// and <c>approvals_left</c> only on Enterprise Edition (GitLab.com included).</summary>
internal sealed record GitLabApprovals(
    [property: JsonPropertyName("approved_by")] IReadOnlyList<GitLabApprovals.Approver>? ApprovedBy = null,
    [property: JsonPropertyName("approvals_required")] int? ApprovalsRequired = null,
    [property: JsonPropertyName("approvals_left")] int? ApprovalsLeft = null,
    [property: JsonPropertyName("user_can_approve")] bool? UserCanApprove = null,
    [property: JsonPropertyName("user_has_approved")] bool? UserHasApproved = null)
{
    internal sealed record Approver(
        [property: JsonPropertyName("user")] GitLabUser User,
        [property: JsonPropertyName("approved_at")] string? ApprovedAt = null);
}

/// <summary><c>GET .../reviewers</c>: <c>State</c> is <c>unreviewed</c>, <c>review_started</c>, <c>reviewed</c>,
/// <c>requested_changes</c>, <c>approved</c> or <c>unapproved</c>.</summary>
internal sealed record GitLabReviewer(
    [property: JsonPropertyName("user")] GitLabUser User,
    [property: JsonPropertyName("state")] string? State = null,
    [property: JsonPropertyName("created_at")] string? CreatedAt = null);

/// <summary>A commit status: a CI job of the commit's pipelines or a status an outside service posted.</summary>
internal sealed record GitLabCommitStatus(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("allow_failure")] bool? AllowFailure = null,
    [property: JsonPropertyName("target_url")] string? TargetUrl = null,
    [property: JsonPropertyName("started_at")] string? StartedAt = null,
    [property: JsonPropertyName("finished_at")] string? FinishedAt = null);
