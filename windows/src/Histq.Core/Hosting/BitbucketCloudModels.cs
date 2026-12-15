// The parts of Bitbucket Cloud's API 2.0 JSON that BitbucketCloudClient maps into the hosted models (HostedModels.cs).
// Keys are snake case, each named on its member (HostingHttp.JsonOptions matches names exactly); dates stay strings and
// are parsed by GitLabDate (ISO 8601, Bitbucket's with microseconds and an offset), so one odd date never makes a list
// fail. Accounts have no numeric id and no username, only a `uuid` (`{...}`), a `nickname` and a `display_name`.
//
// Ported from BitbucketCloudModels.swift at 76522de. Differences from the Swift structs:
// - Records whose non-optional Swift members are required constructor parameters (a missing one, or a null in one,
//   fails the value as Swift's decoder does); the pull request id is an `int` (it is the pull request's number), the
//   comment and task ids `long`.
// - `BitbucketActivity.ChangeSet`' forgiving decoder is a JsonConverter that reads any value and keeps only a reviewers
//   change of the expected shape.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>A page of a list: <c>next</c> is the full URL of the next page, absent on the last one.</summary>
internal sealed record BitbucketPage<TItem>(
    [property: JsonPropertyName("values")] IReadOnlyList<TItem>? Values = null,
    [property: JsonPropertyName("next")] string? Next = null);

internal sealed record BitbucketLink(
    [property: JsonPropertyName("href")] string? Href = null,
    [property: JsonPropertyName("name")] string? Name = null);

internal sealed record BitbucketLinks(
    [property: JsonPropertyName("html")] BitbucketLink? Html = null,
    [property: JsonPropertyName("avatar")] BitbucketLink? Avatar = null,
    // A repository's clone URLs, named `https` and `ssh`.
    [property: JsonPropertyName("clone")] IReadOnlyList<BitbucketLink>? CloneLinks = null);

internal sealed record BitbucketAccount(
    [property: JsonPropertyName("uuid")] string? Uuid = null,
    [property: JsonPropertyName("display_name")] string? DisplayName = null,
    [property: JsonPropertyName("nickname")] string? Nickname = null,
    [property: JsonPropertyName("links")] BitbucketLinks? Links = null)
{
    /// <summary><c>Id</c> is a hash of the uuid (<see cref="BitbucketCloudClient.UserID"/>), <c>Login</c> the nickname
    /// (else the display name), <c>ReviewerID</c> the uuid, which reviewers and BBQL filters take.</summary>
    [JsonIgnore]
    public HostedUser Hosted =>
        new(BitbucketCloudClient.UserID(Uuid ?? ""), Nickname ?? DisplayName ?? Uuid ?? "", Links?.Avatar?.Href,
            Links?.Html?.Href, DisplayName, Uuid);
}

/// <summary><c>raw</c>, and Bitbucket's rendered <c>html</c>.</summary>
internal sealed record BitbucketContent(
    [property: JsonPropertyName("raw")] string? Raw = null,
    [property: JsonPropertyName("html")] string? Html = null);

internal sealed record BitbucketRepository(
    [property: JsonPropertyName("uuid")] string? Uuid = null,
    // `workspace/repo_slug`.
    [property: JsonPropertyName("full_name")] string? FullName = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("is_private")] bool? IsPrivate = null,
    [property: JsonPropertyName("parent")] BitbucketRepository.ParentRepository? Parent = null,
    [property: JsonPropertyName("mainbranch")] BitbucketRepository.Branch? Mainbranch = null,
    [property: JsonPropertyName("links")] BitbucketLinks? Links = null)
{
    internal sealed record ParentRepository([property: JsonPropertyName("full_name")] string? FullName = null);

    internal sealed record Branch([property: JsonPropertyName("name")] string? Name = null);
}

/// <summary><c>GET /user/workspaces</c>: one row per workspace the token's user can reach.</summary>
internal sealed record BitbucketWorkspaceAccess(
    [property: JsonPropertyName("workspace")] BitbucketWorkspaceAccess.WorkspaceRef? Workspace = null)
{
    internal sealed record WorkspaceRef([property: JsonPropertyName("slug")] string? Slug = null);
}

/// <summary><c>GET /workspaces/{ws}/members</c>.</summary>
internal sealed record BitbucketMembership([property: JsonPropertyName("user")] BitbucketAccount? User = null);

/// <summary><c>State</c>: <c>OPEN</c>, <c>MERGED</c>, <c>DECLINED</c> or <c>SUPERSEDED</c>. Only a single pull request
/// has <c>Participants</c>.</summary>
internal sealed record BitbucketPullRequest(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("draft")] bool? Draft = null,
    [property: JsonPropertyName("author")] BitbucketAccount? Author = null,
    [property: JsonPropertyName("summary")] BitbucketContent? Summary = null,
    [property: JsonPropertyName("rendered")] BitbucketPullRequest.RenderedText? Rendered = null,
    [property: JsonPropertyName("source")] BitbucketPullRequest.Endpoint? Source = null,
    [property: JsonPropertyName("destination")] BitbucketPullRequest.Endpoint? Destination = null,
    [property: JsonPropertyName("reviewers")] IReadOnlyList<BitbucketAccount>? Reviewers = null,
    [property: JsonPropertyName("participants")] IReadOnlyList<BitbucketPullRequest.Participant>? Participants = null,
    [property: JsonPropertyName("comment_count")] int? CommentCount = null,
    [property: JsonPropertyName("task_count")] int? TaskCount = null,
    [property: JsonPropertyName("close_source_branch")] bool? CloseSourceBranch = null,
    [property: JsonPropertyName("closed_by")] BitbucketAccount? ClosedBy = null,
    [property: JsonPropertyName("merge_commit")] BitbucketPullRequest.Endpoint.CommitInfo? MergeCommit = null,
    [property: JsonPropertyName("created_on")] string? CreatedOn = null,
    [property: JsonPropertyName("updated_on")] string? UpdatedOn = null,
    [property: JsonPropertyName("links")] BitbucketLinks? Links = null)
{
    internal sealed record RenderedText([property: JsonPropertyName("description")] BitbucketContent? Description = null);

    /// <summary>One end: the branch, its commit (<c>hash</c>, often abbreviated to 12 hex digits) and the repository it
    /// is in (another one than the destination's for a fork's branch, none when that fork was deleted).</summary>
    internal sealed record Endpoint(
        [property: JsonPropertyName("branch")] Endpoint.BranchInfo? Branch = null,
        [property: JsonPropertyName("commit")] Endpoint.CommitInfo? Commit = null,
        [property: JsonPropertyName("repository")] BitbucketRepository? Repository = null)
    {
        /// <summary>The strategies the destination branch allows (<c>merge_commit</c>, <c>squash</c>, ...), and its
        /// default.</summary>
        internal sealed record BranchInfo(
            [property: JsonPropertyName("name")] string? Name = null,
            [property: JsonPropertyName("merge_strategies")] IReadOnlyList<string>? MergeStrategies = null,
            [property: JsonPropertyName("default_merge_strategy")] string? DefaultMergeStrategy = null);

        internal sealed record CommitInfo([property: JsonPropertyName("hash")] string? Hash = null);
    }

    /// <summary><c>State</c> is <c>approved</c>, <c>changes_requested</c> or null; <c>Role</c> <c>PARTICIPANT</c> or
    /// <c>REVIEWER</c>.</summary>
    internal sealed record Participant(
        [property: JsonPropertyName("user")] BitbucketAccount? User = null,
        [property: JsonPropertyName("role")] string? Role = null,
        [property: JsonPropertyName("approved")] bool? Approved = null,
        [property: JsonPropertyName("state")] string? State = null,
        [property: JsonPropertyName("participated_on")] string? ParticipatedOn = null);
}

/// <summary>A comment of a pull request: global, inline (<c>Inline</c> set) or a reply (<c>Parent</c> set).
/// <c>Inline.From</c> is the old line, <c>Inline.To</c> the new line (the last line of a multi-line comment, whose first
/// is <c>start_from</c> or <c>start_to</c>). <c>Resolution</c> is set on a resolved top-level comment, <c>Pending</c> on
/// an unpublished one.</summary>
internal sealed record BitbucketComment(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("content")] BitbucketContent? Content = null,
    [property: JsonPropertyName("user")] BitbucketAccount? User = null,
    [property: JsonPropertyName("deleted")] bool? Deleted = null,
    [property: JsonPropertyName("pending")] bool? Pending = null,
    [property: JsonPropertyName("parent")] BitbucketComment.ParentRef? Parent = null,
    [property: JsonPropertyName("inline")] BitbucketComment.InlinePlace? Inline = null,
    [property: JsonPropertyName("resolution")] BitbucketComment.ResolutionInfo? Resolution = null,
    [property: JsonPropertyName("created_on")] string? CreatedOn = null,
    [property: JsonPropertyName("updated_on")] string? UpdatedOn = null,
    [property: JsonPropertyName("links")] BitbucketLinks? Links = null)
{
    internal sealed record ParentRef([property: JsonPropertyName("id")] long Id);

    internal sealed record InlinePlace(
        [property: JsonPropertyName("path")] string? Path = null,
        [property: JsonPropertyName("from")] int? From = null,
        [property: JsonPropertyName("to")] int? To = null,
        [property: JsonPropertyName("start_from")] int? StartFrom = null,
        [property: JsonPropertyName("start_to")] int? StartTo = null);

    internal sealed record ResolutionInfo([property: JsonPropertyName("created_on")] string? CreatedOn = null);
}

internal sealed record BitbucketCommit(
    [property: JsonPropertyName("hash")] string Hash,
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("date")] string? Date = null,
    [property: JsonPropertyName("author")] BitbucketCommit.AuthorInfo? Author = null,
    [property: JsonPropertyName("parents")] IReadOnlyList<BitbucketCommit.ParentRef>? Parents = null,
    [property: JsonPropertyName("links")] BitbucketLinks? Links = null)
{
    /// <summary><c>Raw</c> is <c>Name &lt;email&gt;</c>; <c>User</c> the account it maps to, when Bitbucket knows
    /// one.</summary>
    internal sealed record AuthorInfo(
        [property: JsonPropertyName("raw")] string? Raw = null,
        [property: JsonPropertyName("user")] BitbucketAccount? User = null);

    internal sealed record ParentRef([property: JsonPropertyName("hash")] string? Hash = null);
}

/// <summary>A commit status; <c>State</c> is <c>SUCCESSFUL</c>, <c>FAILED</c>, <c>INPROGRESS</c> or
/// <c>STOPPED</c>.</summary>
internal sealed record BitbucketCommitStatus(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("key")] string? Key = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("url")] string? Url = null,
    [property: JsonPropertyName("created_on")] string? CreatedOn = null,
    [property: JsonPropertyName("updated_on")] string? UpdatedOn = null);

/// <summary><c>GET .../merge/task-status/{task_id}</c>: <c>PENDING</c> or <c>SUCCESS</c>.</summary>
internal sealed record BitbucketMergeTask([property: JsonPropertyName("task_status")] string? TaskStatus = null);

/// <summary>One entry of a pull request's <c>/activity</c>: a comment (left out: the comments are read on their own),
/// an <c>update</c> (a snapshot of the pull request after it changed), an <c>approval</c> or a
/// <c>changes_requested</c>.</summary>
internal sealed record BitbucketActivity(
    [property: JsonPropertyName("update")] BitbucketActivity.UpdateInfo? Update = null,
    [property: JsonPropertyName("approval")] BitbucketActivity.ApprovalInfo? Approval = null,
    [property: JsonPropertyName("changes_requested")] BitbucketActivity.ApprovalInfo? ChangesRequested = null)
{
    internal sealed record UpdateInfo(
        [property: JsonPropertyName("state")] string? State = null,
        [property: JsonPropertyName("title")] string? Title = null,
        [property: JsonPropertyName("description")] string? Description = null,
        [property: JsonPropertyName("date")] string? Date = null,
        [property: JsonPropertyName("author")] BitbucketAccount? Author = null,
        [property: JsonPropertyName("source")] BitbucketPullRequest.Endpoint? Source = null,
        [property: JsonPropertyName("reviewers")] IReadOnlyList<BitbucketAccount>? Reviewers = null,
        // What this update changed; only its reviewers are read (`added`, `removed`), and a shape Histq does not expect
        // reads as null rather than failing the whole activity.
        [property: JsonPropertyName("changes")] ChangeSet? Changes = null);

    [JsonConverter(typeof(BitbucketChangesConverter))]
    internal sealed record ChangeSet(ChangeSet.ReviewerChange? Reviewers = null)
    {
        internal sealed record ReviewerChange(
            [property: JsonPropertyName("added")] IReadOnlyList<BitbucketAccount>? Added = null,
            [property: JsonPropertyName("removed")] IReadOnlyList<BitbucketAccount>? Removed = null);
    }

    internal sealed record ApprovalInfo(
        [property: JsonPropertyName("date")] string? Date = null,
        [property: JsonPropertyName("user")] BitbucketAccount? User = null);
}

/// <summary>Reads an update's <c>changes</c> as the Swift <c>Changes.init(from:)</c> does: any value is consumed, and only
/// an object's <c>reviewers</c> of the expected shape is kept (null otherwise); it never fails the activity.</summary>
internal sealed class BitbucketChangesConverter : JsonConverter<BitbucketActivity.ChangeSet>
{
    public override BitbucketActivity.ChangeSet Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("reviewers", out var reviewers)
            || reviewers.ValueKind == JsonValueKind.Null)
        {
            return new BitbucketActivity.ChangeSet();
        }

        try
        {
            return new BitbucketActivity.ChangeSet(
                reviewers.Deserialize<BitbucketActivity.ChangeSet.ReviewerChange>(options));
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return new BitbucketActivity.ChangeSet();
        }
    }

    public override void Write(Utf8JsonWriter writer, BitbucketActivity.ChangeSet value, JsonSerializerOptions options) =>
        throw new NotSupportedException("Bitbucket changes are only read.");
}

/// <summary>A pull request task: <c>State</c> is <c>RESOLVED</c> or <c>UNRESOLVED</c>; <c>Comment</c> the one it was
/// made on.</summary>
internal sealed record BitbucketTask(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("content")] BitbucketContent? Content = null,
    [property: JsonPropertyName("state")] string? State = null,
    [property: JsonPropertyName("creator")] BitbucketAccount? Creator = null,
    [property: JsonPropertyName("created_on")] string? CreatedOn = null,
    [property: JsonPropertyName("resolved_on")] string? ResolvedOn = null,
    [property: JsonPropertyName("resolved_by")] BitbucketAccount? ResolvedBy = null,
    [property: JsonPropertyName("comment")] BitbucketTask.CommentRef? Comment = null)
{
    internal sealed record CommentRef([property: JsonPropertyName("id")] long? Id = null);
}

/// <summary>A Code Insights report on a commit (<c>commit/{hash}/reports</c>).</summary>
internal sealed record BitbucketReport(
    [property: JsonPropertyName("uuid")] string? Uuid = null,
    [property: JsonPropertyName("external_id")] string? ExternalId = null,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("result")] string? Result = null,
    [property: JsonPropertyName("report_type")] string? ReportType = null,
    [property: JsonPropertyName("reporter")] string? Reporter = null,
    [property: JsonPropertyName("link")] string? Link = null);

/// <summary>One merge check (<c>mergeability/checks</c>): <c>type</c>, <c>status</c>, <c>required</c>,
/// <c>blocking</c>; a <c>name</c> when Bitbucket gives one (not in the spec).</summary>
internal sealed record BitbucketMergeCheck(
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("required")] bool? Required = null,
    [property: JsonPropertyName("blocking")] bool? Blocking = null);
