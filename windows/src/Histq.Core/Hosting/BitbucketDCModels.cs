// The parts of Bitbucket Data Center's REST API 1.0 JSON that BitbucketDCClient maps into the hosted models
// (HostedModels.cs). Keys are camel case as sent, each named on its member (HostingHttp.JsonOptions matches names
// exactly); dates are milliseconds since 1970 (read as `double`, so a fractional value never makes a list fail). The
// 10.4 spec leaves `links`, a pull request's `properties` and an activity's comment fields untyped or out of its
// schema: every field here is optional, and the untyped ones decode leniently (a shape Histq does not expect reads as
// null rather than failing the whole response).
//
// Ported from BitbucketDCModels.swift at 76522de. Differences from the Swift structs:
// - Records whose non-optional Swift members are required constructor parameters (a missing one, or a null in one,
//   fails the value as Swift's decoder does): only a pull request's `id` and a commit's `id`. Swift `Int` ids are
//   `long`, except a pull request's id, which is its number (`int`).
// - The lenient Swift `init(from:)`s (`BitbucketDCLinks`, `BitbucketDCPullRequest.Properties`, `BitbucketDCActivity`)
//   are JSON converters that read each field on its own and take a field that does not decode as null; a value that is
//   not an object (null included) reads as one without fields, as Swift's `try? decoder.container(...)`.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>A page of a list: the next page starts at <see cref="NextPageStart"/>, unless
/// <see cref="IsLastPage"/>.</summary>
internal sealed record BitbucketDCPage<TItem>(
    [property: JsonPropertyName("values")] IReadOnlyList<TItem>? Values = null,
    [property: JsonPropertyName("isLastPage")] bool? IsLastPage = null,
    [property: JsonPropertyName("nextPageStart")] long? NextPageStart = null);

/// <summary><c>GET /application-properties</c>: the instance's version (<c>8.19.1</c>).</summary>
internal sealed record BitbucketDCApplicationProperties(
    [property: JsonPropertyName("version")] string? Version = null);

internal sealed record BitbucketDCUser(
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("slug")] string? Slug = null,
    [property: JsonPropertyName("displayName")] string? DisplayName = null,
    [property: JsonPropertyName("emailAddress")] string? EmailAddress = null,
    [property: JsonPropertyName("id")] long? Id = null)
{
    /// <summary><c>Id</c> the numeric id (else a hash of the username), <c>Login</c> the username (what
    /// <c>X-AUSERNAME</c> says), <c>ReviewerID</c> the slug, which participant writes take (it may differ from the
    /// username). No avatar: the app draws Data Center avatars itself.</summary>
    [JsonIgnore]
    public HostedUser Hosted
    {
        get
        {
            var login = Name ?? Slug ?? "";
            return new HostedUser(
                Id ?? BitbucketDCClient.StableID("user", login), login, Name: DisplayName, ReviewerID: Slug ?? Name);
        }
    }
}

/// <summary>A <c>links</c> object: only a repository's <c>clone</c> URLs (<c>name</c> <c>http</c> or <c>ssh</c>) are
/// read, leniently (as <c>Clones</c>: a record cannot have a member named <c>Clone</c>).</summary>
[JsonConverter(typeof(BitbucketDCLinksConverter))]
internal sealed record BitbucketDCLinks(IReadOnlyList<BitbucketDCLinks.Link>? Clones = null)
{
    internal sealed record Link(
        [property: JsonPropertyName("href")] string? Href = null,
        [property: JsonPropertyName("name")] string? Name = null);
}

internal sealed record BitbucketDCRepository(
    [property: JsonPropertyName("id")] long? Id = null,
    [property: JsonPropertyName("slug")] string? Slug = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("project")] BitbucketDCRepository.ProjectRef? Project = null,
    [property: JsonPropertyName("public")] bool? Public = null,
    [property: JsonPropertyName("origin")] BitbucketDCRepository.OriginRef? Origin = null,
    [property: JsonPropertyName("links")] BitbucketDCLinks? Links = null)
{
    /// <summary><c>Key</c> is <c>PROJ</c>, or <c>~USER</c> for a personal repository.</summary>
    internal sealed record ProjectRef([property: JsonPropertyName("key")] string? Key = null);

    /// <summary>The repository this one was forked from.</summary>
    internal sealed record OriginRef([property: JsonPropertyName("slug")] string? Slug = null);
}

/// <summary>One end of a pull request: <c>Id</c> is the full ref (<c>refs/heads/x</c>), <c>DisplayId</c> the branch,
/// <c>LatestCommit</c> its sha.</summary>
internal sealed record BitbucketDCRef(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("displayId")] string? DisplayId = null,
    [property: JsonPropertyName("latestCommit")] string? LatestCommit = null,
    [property: JsonPropertyName("repository")] BitbucketDCRepository? Repository = null);

/// <summary>An author, reviewer or participant: <c>Status</c> is <c>UNAPPROVED</c>, <c>NEEDS_WORK</c> or
/// <c>APPROVED</c>; <c>Role</c> <c>AUTHOR</c>, <c>REVIEWER</c> or <c>PARTICIPANT</c>.</summary>
internal sealed record BitbucketDCParticipant(
    [property: JsonPropertyName("user")] BitbucketDCUser? User = null,
    [property: JsonPropertyName("role")] string? Role = null,
    [property: JsonPropertyName("approved")] bool? Approved = null,
    [property: JsonPropertyName("status")] string? Status = null);

/// <summary>A pull request. <c>Version</c> is what every write on it must send (a stale one is refused with 409);
/// <c>Description</c> raw markdown; <c>State</c> <c>OPEN</c>, <c>MERGED</c> or <c>DECLINED</c>; <c>Draft</c> from
/// Data Center 8.18.</summary>
internal sealed record BitbucketDCPullRequest(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("version")] int? Version = null,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("state")] string? State = null,
    [property: JsonPropertyName("draft")] bool? Draft = null,
    [property: JsonPropertyName("createdDate")] double? CreatedDate = null,
    [property: JsonPropertyName("updatedDate")] double? UpdatedDate = null,
    [property: JsonPropertyName("closedDate")] double? ClosedDate = null,
    [property: JsonPropertyName("fromRef")] BitbucketDCRef? FromRef = null,
    [property: JsonPropertyName("toRef")] BitbucketDCRef? ToRef = null,
    [property: JsonPropertyName("author")] BitbucketDCParticipant? Author = null,
    [property: JsonPropertyName("reviewers")] IReadOnlyList<BitbucketDCParticipant>? Reviewers = null,
    [property: JsonPropertyName("participants")] IReadOnlyList<BitbucketDCParticipant>? Participants = null,
    [property: JsonPropertyName("properties")] BitbucketDCPullRequest.PropertiesBag? Properties = null)
{
    /// <summary>Untyped in the spec: only <c>commentCount</c> is read, leniently.</summary>
    [JsonConverter(typeof(BitbucketDCPropertiesConverter))]
    internal sealed record PropertiesBag(int? CommentCount = null);
}

/// <summary>A commit of a pull request: <c>Author</c> is a user when its email belongs to one (with <c>id</c> and
/// <c>slug</c>), else only the git author's <c>name</c> and <c>emailAddress</c>.</summary>
internal sealed record BitbucketDCCommit(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("author")] BitbucketDCUser? Author = null,
    [property: JsonPropertyName("authorTimestamp")] double? AuthorTimestamp = null);

/// <summary><c>GET {R}/default-branch</c>.</summary>
internal sealed record BitbucketDCBranch(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("displayId")] string? DisplayId = null);

/// <summary><c>GET /rest/build-status/latest/commits/stats/{commitId}</c>: how many builds of the commit are in each
/// state.</summary>
internal sealed record BitbucketDCBuildStats(
    [property: JsonPropertyName("successful")] int? Successful = null,
    [property: JsonPropertyName("failed")] int? Failed = null,
    [property: JsonPropertyName("inProgress")] int? InProgress = null,
    [property: JsonPropertyName("cancelled")] int? Cancelled = null,
    [property: JsonPropertyName("unknown")] int? Unknown = null);

/// <summary>Where an inline comment sits: <c>FileType</c> <c>FROM</c> (the old file) or <c>TO</c> (the new one),
/// <c>LineType</c> <c>ADDED</c>, <c>REMOVED</c> or <c>CONTEXT</c>; <c>Path</c> the new path, <c>SrcPath</c> the old
/// one; <c>Orphaned</c> once the diff no longer has the line.</summary>
internal sealed record BitbucketDCAnchor(
    [property: JsonPropertyName("line")] int? Line = null,
    [property: JsonPropertyName("lineType")] string? LineType = null,
    [property: JsonPropertyName("fileType")] string? FileType = null,
    [property: JsonPropertyName("path")] string? Path = null,
    [property: JsonPropertyName("srcPath")] string? SrcPath = null,
    [property: JsonPropertyName("orphaned")] bool? Orphaned = null);

/// <summary>A comment, with its replies nested in <c>Comments</c> (to any depth). <c>Severity</c> <c>BLOCKER</c> is a
/// task; <c>State</c> <c>PENDING</c> an unpublished comment only its author sees; <c>ThreadResolved</c> set on a
/// thread's root. <c>Parent</c> is the comment a reply answers (a task made on a comment); <c>ResolvedDate</c> and
/// <c>Resolver</c> when and by whom a task (<c>BLOCKER</c>, <c>State</c> <c>RESOLVED</c>) was resolved.</summary>
internal sealed record BitbucketDCComment(
    [property: JsonPropertyName("id")] long? Id = null,
    [property: JsonPropertyName("version")] int? Version = null,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("author")] BitbucketDCUser? Author = null,
    [property: JsonPropertyName("createdDate")] double? CreatedDate = null,
    [property: JsonPropertyName("updatedDate")] double? UpdatedDate = null,
    [property: JsonPropertyName("comments")] IReadOnlyList<BitbucketDCComment>? Comments = null,
    [property: JsonPropertyName("anchor")] BitbucketDCAnchor? Anchor = null,
    [property: JsonPropertyName("severity")] string? Severity = null,
    [property: JsonPropertyName("state")] string? State = null,
    [property: JsonPropertyName("threadResolved")] bool? ThreadResolved = null,
    [property: JsonPropertyName("threadResolvedDate")] double? ThreadResolvedDate = null,
    [property: JsonPropertyName("threadResolver")] BitbucketDCUser? ThreadResolver = null,
    [property: JsonPropertyName("permittedOperations")] BitbucketDCComment.Permissions? PermittedOperations = null,
    [property: JsonPropertyName("parent")] BitbucketDCComment.ParentRef? Parent = null,
    [property: JsonPropertyName("resolvedDate")] double? ResolvedDate = null,
    [property: JsonPropertyName("resolver")] BitbucketDCUser? Resolver = null)
{
    internal sealed record ParentRef([property: JsonPropertyName("id")] long? Id = null);

    internal sealed record Permissions(
        [property: JsonPropertyName("editable")] bool? Editable = null,
        [property: JsonPropertyName("deletable")] bool? Deletable = null,
        [property: JsonPropertyName("transitionable")] bool? Transitionable = null);
}

/// <summary>
/// One entry of <c>GET {PR}/activities</c>: a <c>COMMENTED</c> entry's <c>Comment</c>, as of now, and its
/// <c>CommentAnchor</c> (<c>CommentAction</c> <c>ADDED</c>, <c>REPLIED</c>, <c>EDITED</c> or <c>DELETED</c>); a
/// <c>RESCOPED</c> entry's commits <c>Added</c> and <c>Removed</c> and its source heads. The spec's schema has only
/// <c>id</c>, <c>action</c>, <c>createdDate</c> and <c>user</c>, so each field decodes on its own and one odd entry never
/// fails the page.
/// </summary>
[JsonConverter(typeof(BitbucketDCActivityConverter))]
internal sealed record BitbucketDCActivity(
    long? Id = null, string? Action = null, double? CreatedDate = null, BitbucketDCUser? User = null,
    string? CommentAction = null, BitbucketDCComment? Comment = null, BitbucketDCAnchor? CommentAnchor = null,
    BitbucketDCActivity.Commits? Added = null, BitbucketDCActivity.Commits? Removed = null, string? FromHash = null,
    string? PreviousFromHash = null)
{
    /// <summary>The commits a rescope added or removed: <c>Total</c> may be more than <c>List</c> lists.</summary>
    internal sealed record Commits(
        [property: JsonPropertyName("commits")] IReadOnlyList<Commit>? List = null,
        [property: JsonPropertyName("total")] int? Total = null);

    internal sealed record Commit(
        [property: JsonPropertyName("id")] string? Id = null,
        [property: JsonPropertyName("displayId")] string? DisplayId = null,
        [property: JsonPropertyName("message")] string? Message = null);
}

/// <summary><c>GET {PR}/merge</c>: whether the pull request has conflicts, and the merge checks that veto it now.
/// <c>Outcome</c> is <c>CLEAN</c>, <c>CONFLICTED</c> or <c>UNKNOWN</c>.</summary>
internal sealed record BitbucketDCMergeStatus(
    [property: JsonPropertyName("conflicted")] bool? Conflicted = null,
    [property: JsonPropertyName("outcome")] string? Outcome = null,
    [property: JsonPropertyName("vetoes")] IReadOnlyList<BitbucketDCMergeStatus.Veto>? Vetoes = null)
{
    internal sealed record Veto(
        [property: JsonPropertyName("summaryMessage")] string? SummaryMessage = null,
        [property: JsonPropertyName("detailedMessage")] string? DetailedMessage = null);
}

/// <summary><c>GET {R}/settings/pull-requests</c>: the repository's merge strategies (<c>no-ff</c>,
/// <c>squash</c>...), each enabled or not, and its default.</summary>
internal sealed record BitbucketDCPullRequestSettings(
    [property: JsonPropertyName("mergeConfig")] BitbucketDCPullRequestSettings.MergeConfigValue? MergeConfig = null)
{
    internal sealed record MergeConfigValue(
        [property: JsonPropertyName("defaultStrategy")] Strategy? DefaultStrategy = null,
        [property: JsonPropertyName("strategies")] IReadOnlyList<Strategy>? Strategies = null);

    internal sealed record Strategy(
        [property: JsonPropertyName("id")] string? Id = null,
        [property: JsonPropertyName("enabled")] bool? Enabled = null);
}

/// <summary>Swift's <c>try? container?.decodeIfPresent(T.self, forKey:)</c> over a JSON object's members: a member that
/// is missing, null or does not decode as <c>T</c> reads as null.</summary>
internal static class BitbucketDCLenient
{
    /// <summary>The object at the reader (skipped and null when the value is not an object).</summary>
    internal static JsonElement? Object(ref Utf8JsonReader reader)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
    }

    internal static T? Field<T>(JsonElement? body, string name, JsonSerializerOptions options)
        where T : class
    {
        if (body is not { } value || !value.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null)
            return null;
        try
        {
            return field.Deserialize<T>(options);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static T? Value<T>(JsonElement? body, string name, JsonSerializerOptions options)
        where T : struct
    {
        if (body is not { } value || !value.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null)
            return null;
        try
        {
            return field.Deserialize<T>(options);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }
}

internal sealed class BitbucketDCLinksConverter : JsonConverter<BitbucketDCLinks>
{
    public override bool HandleNull => false;

    public override BitbucketDCLinks Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var body = BitbucketDCLenient.Object(ref reader);
        return new BitbucketDCLinks(BitbucketDCLenient.Field<IReadOnlyList<BitbucketDCLinks.Link>>(body, "clone", options));
    }

    public override void Write(Utf8JsonWriter writer, BitbucketDCLinks value, JsonSerializerOptions options) =>
        throw new NotSupportedException("Bitbucket Data Center links are only read.");
}

internal sealed class BitbucketDCPropertiesConverter : JsonConverter<BitbucketDCPullRequest.PropertiesBag>
{
    public override bool HandleNull => false;

    public override BitbucketDCPullRequest.PropertiesBag Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var body = BitbucketDCLenient.Object(ref reader);
        return new BitbucketDCPullRequest.PropertiesBag(BitbucketDCLenient.Value<int>(body, "commentCount", options));
    }

    public override void Write(
        Utf8JsonWriter writer, BitbucketDCPullRequest.PropertiesBag value, JsonSerializerOptions options) =>
        throw new NotSupportedException("Bitbucket Data Center properties are only read.");
}

/// <summary>Reads an activity field by field; a list entry that is null or not an object reads as an activity without
/// fields (which every mapping skips), as Swift's lenient init does.</summary>
internal sealed class BitbucketDCActivityConverter : JsonConverter<BitbucketDCActivity>
{
    public override bool HandleNull => true;

    public override BitbucketDCActivity Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var body = BitbucketDCLenient.Object(ref reader);
        return new BitbucketDCActivity(
            BitbucketDCLenient.Value<long>(body, "id", options),
            BitbucketDCLenient.Field<string>(body, "action", options),
            BitbucketDCLenient.Value<double>(body, "createdDate", options),
            BitbucketDCLenient.Field<BitbucketDCUser>(body, "user", options),
            BitbucketDCLenient.Field<string>(body, "commentAction", options),
            BitbucketDCLenient.Field<BitbucketDCComment>(body, "comment", options),
            BitbucketDCLenient.Field<BitbucketDCAnchor>(body, "commentAnchor", options),
            BitbucketDCLenient.Field<BitbucketDCActivity.Commits>(body, "added", options),
            BitbucketDCLenient.Field<BitbucketDCActivity.Commits>(body, "removed", options),
            BitbucketDCLenient.Field<string>(body, "fromHash", options),
            BitbucketDCLenient.Field<string>(body, "previousFromHash", options));
    }

    public override void Write(Utf8JsonWriter writer, BitbucketDCActivity value, JsonSerializerOptions options) =>
        throw new NotSupportedException("Bitbucket Data Center activities are only read.");
}
