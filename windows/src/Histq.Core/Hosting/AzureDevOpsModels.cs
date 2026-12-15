// The parts of Azure DevOps Services' REST API 7.1 JSON that AzureDevOpsClient maps into the hosted models
// (HostedModels.cs). Keys are camel case as sent, each named on its member (HostingHttp.JsonOptions matches names
// exactly); dates stay strings and are parsed by GitLabDate (ISO 8601, Azure's with seven fractional digits), so one
// odd date never makes a list fail. Every field is optional, and the enums Azure may send as a name or a number (a
// thread's `status`, a comment's `commentType`) decode as their names. Deprecated fields are never read: no
// `imageUrl`, no `uniqueName`.
//
// Ported from AzureDevOpsModels.swift at 76522de. Differences from the Swift structs:
// - Records whose non-optional Swift members are required constructor parameters (a missing `pullRequestId`, or a null
//   one, fails the value as Swift's decoder does). Swift `Int` ids are `long` here (thread, comment, status,
//   iteration, change tracking ids); the pull request id is an `int` (it is the pull request's number, as the hosted
//   models keep it), and so are a vote and a file position's line and offset (the hosted models' line numbers).
// - `forkSource` (any JSON value, only checked for being there) is a nullable JsonElement: a JSON null is not there,
//   as Swift's `decodeIfPresent`.
// - The forgiving decoders of a comment and a thread (each field read with `try?`, so a field of another shape is nil
//   instead of failing the list) are JsonConverters; the thread's `properties` bag keeps each `$value` as text (a
//   number written out, a flag as `true`/`false`, "" for any other shape).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>A list answer: <c>value</c> holds the items.</summary>
internal sealed record AzureDevOpsList<TItem>([property: JsonPropertyName("value")] IReadOnlyList<TItem>? Value = null);

/// <summary><c>GET https://app.vssps.visualstudio.com/_apis/profile/profiles/me</c>. <c>Id</c> is a GUID: the same id
/// as a pull request's <c>createdBy.id</c> and its reviewers' ids.</summary>
internal sealed record AzureDevOpsProfile(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("displayName")] string? DisplayName = null,
    [property: JsonPropertyName("emailAddress")] string? EmailAddress = null,
    [property: JsonPropertyName("publicAlias")] string? PublicAlias = null);

/// <summary>An organization of <c>GET https://app.vssps.visualstudio.com/_apis/accounts?memberId=…</c>.</summary>
internal sealed record AzureDevOpsAccount([property: JsonPropertyName("accountName")] string? AccountName = null);

/// <summary>An identity (<c>IdentityRef</c>): a user or a group (<c>IsContainer</c>), by its GUID.</summary>
internal sealed record AzureDevOpsIdentity(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("displayName")] string? DisplayName = null,
    [property: JsonPropertyName("isContainer")] bool? IsContainer = null)
{
    /// <summary><c>Id</c> a hash of the GUID (Azure has no numeric user id, and views tell users apart by it),
    /// <c>Login</c> the display name (the user name is only in a deprecated field), <c>ReviewerID</c> the GUID, which
    /// reviewer writes take. No avatar: the app draws Azure DevOps avatars itself.</summary>
    [JsonIgnore]
    public HostedUser Hosted
    {
        get
        {
            var guid = (Id ?? "").ToLowerInvariant();
            var login = DisplayName ?? guid;
            return new HostedUser(
                AzureDevOpsClient.UserID(guid.Length == 0 ? login : guid), login, Name: DisplayName, ReviewerID: Id);
        }
    }
}

/// <summary><c>Visibility</c>: <c>private</c> or <c>public</c>.</summary>
internal sealed record AzureDevOpsProject(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("visibility")] string? Visibility = null);

/// <summary><c>GET {org}/_apis/git/repositories</c> and <c>GET {R}</c>. <c>RemoteUrl</c> is the https clone URL
/// (<c>https://org@dev.azure.com/org/project/_git/repo</c>); <c>DefaultBranch</c> <c>refs/heads/main</c>, null for an
/// empty repository.</summary>
internal sealed record AzureDevOpsRepository(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("project")] AzureDevOpsProject? Project = null,
    [property: JsonPropertyName("remoteUrl")] string? RemoteUrl = null,
    [property: JsonPropertyName("defaultBranch")] string? DefaultBranch = null,
    [property: JsonPropertyName("isDisabled")] bool? IsDisabled = null,
    [property: JsonPropertyName("isFork")] bool? IsFork = null);

/// <summary>A commit a pull request points at (<c>lastMergeSourceCommit</c>, …).</summary>
internal sealed record AzureDevOpsCommitRef([property: JsonPropertyName("commitId")] string? CommitId = null);

/// <summary>A reviewer: <c>Vote</c> 10 approved, 5 approved with suggestions, 0 none, -5 waiting for the author, -10
/// rejected.</summary>
internal sealed record AzureDevOpsReviewer(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("displayName")] string? DisplayName = null,
    [property: JsonPropertyName("vote")] int? Vote = null,
    [property: JsonPropertyName("isRequired")] bool? IsRequired = null,
    [property: JsonPropertyName("hasDeclined")] bool? HasDeclined = null,
    [property: JsonPropertyName("isContainer")] bool? IsContainer = null)
{
    [JsonIgnore]
    public AzureDevOpsIdentity Identity => new(Id, DisplayName, IsContainer);
}

/// <summary>A pull request's label (a free tag): only the <c>active</c> ones show.</summary>
internal sealed record AzureDevOpsLabel(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("active")] bool? Active = null);

/// <summary>
/// <c>Status</c>: <c>active</c>, <c>abandoned</c> or <c>completed</c>. <c>MergeStatus</c>: <c>notSet</c>,
/// <c>queued</c>, <c>conflicts</c>, <c>succeeded</c>, <c>rejectedByPolicy</c> or <c>failure</c>;
/// <c>MergeFailureMessage</c> why the last completion failed. <c>Description</c> is raw markdown. Source and target
/// are <c>refs/heads/&lt;branch&gt;</c>; <c>LastMergeSourceCommit</c> the head of the source branch as the last merge
/// evaluation read it, <c>LastMergeCommit</c> a completed pull request's merge commit. <c>ForkSource</c> is set (any
/// content) for a pull request from a fork.
/// </summary>
internal sealed record AzureDevOpsPullRequest(
    [property: JsonPropertyName("pullRequestId")] int PullRequestId,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("isDraft")] bool? IsDraft = null,
    [property: JsonPropertyName("mergeStatus")] string? MergeStatus = null,
    [property: JsonPropertyName("mergeFailureMessage")] string? MergeFailureMessage = null,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("createdBy")] AzureDevOpsIdentity? CreatedBy = null,
    [property: JsonPropertyName("creationDate")] string? CreationDate = null,
    [property: JsonPropertyName("closedDate")] string? ClosedDate = null,
    [property: JsonPropertyName("sourceRefName")] string? SourceRefName = null,
    [property: JsonPropertyName("targetRefName")] string? TargetRefName = null,
    [property: JsonPropertyName("lastMergeSourceCommit")] AzureDevOpsCommitRef? LastMergeSourceCommit = null,
    [property: JsonPropertyName("lastMergeTargetCommit")] AzureDevOpsCommitRef? LastMergeTargetCommit = null,
    [property: JsonPropertyName("lastMergeCommit")] AzureDevOpsCommitRef? LastMergeCommit = null,
    [property: JsonPropertyName("forkSource")] JsonElement? ForkSource = null,
    [property: JsonPropertyName("reviewers")] IReadOnlyList<AzureDevOpsReviewer>? Reviewers = null,
    [property: JsonPropertyName("labels")] IReadOnlyList<AzureDevOpsLabel>? Labels = null,
    [property: JsonPropertyName("repository")] AzureDevOpsRepository? Repository = null);

/// <summary>A commit of <c>GET {PR}/commits</c>: <c>Comment</c> is the message (Azure may cut a long one
/// short).</summary>
internal sealed record AzureDevOpsCommit(
    [property: JsonPropertyName("commitId")] string? CommitId = null,
    [property: JsonPropertyName("author")] AzureDevOpsCommit.Signature? Author = null,
    [property: JsonPropertyName("comment")] string? Comment = null)
{
    internal sealed record Signature(
        [property: JsonPropertyName("name")] string? Name = null,
        [property: JsonPropertyName("email")] string? Email = null,
        [property: JsonPropertyName("date")] string? Date = null);
}

/// <summary>An iteration of <c>GET {PR}/iterations</c> (one per push).</summary>
internal sealed record AzureDevOpsIteration([property: JsonPropertyName("id")] long? Id = null);

/// <summary><c>GET {PR}/iterations/{n}/changes</c>: one page of the files the pull request changes, the next at
/// <c>NextSkip</c>.</summary>
internal sealed record AzureDevOpsIterationChanges(
    [property: JsonPropertyName("changeEntries")] IReadOnlyList<AzureDevOpsIterationChanges.Entry>? ChangeEntries = null,
    [property: JsonPropertyName("nextSkip")] long? NextSkip = null)
{
    /// <summary><c>ChangeType</c>: <c>add</c>, <c>edit</c>, <c>delete</c>, <c>rename</c>, or several joined by
    /// <c>, </c> (<c>edit, rename</c>); <c>OriginalPath</c> a renamed file's old path (with a leading
    /// <c>/</c>).</summary>
    internal sealed record Entry(
        [property: JsonPropertyName("changeTrackingId")] long? ChangeTrackingId = null,
        [property: JsonPropertyName("item")] Item? Item = null,
        [property: JsonPropertyName("changeType")] string? ChangeType = null,
        [property: JsonPropertyName("originalPath")] string? OriginalPath = null);

    /// <summary><c>Path</c> with a leading <c>/</c>.</summary>
    internal sealed record Item(
        [property: JsonPropertyName("path")] string? Path = null,
        [property: JsonPropertyName("isFolder")] bool? IsFolder = null);
}

/// <summary>A position in a file of a thread's <c>threadContext</c>.</summary>
internal sealed record AzureDevOpsFilePosition(
    [property: JsonPropertyName("line")] int? Line = null,
    [property: JsonPropertyName("offset")] int? Offset = null);

/// <summary>Where an inline thread is: the file (with a leading <c>/</c>) and its lines on the new (<c>right…</c>) or
/// old (<c>left…</c>) side; a new inline thread sends one (null fields left out).</summary>
internal sealed record AzureDevOpsThreadContext(
    [property: JsonPropertyName("filePath")] string? FilePath = null,
    [property: JsonPropertyName("leftFileStart")] AzureDevOpsFilePosition? LeftFileStart = null,
    [property: JsonPropertyName("leftFileEnd")] AzureDevOpsFilePosition? LeftFileEnd = null,
    [property: JsonPropertyName("rightFileStart")] AzureDevOpsFilePosition? RightFileStart = null,
    [property: JsonPropertyName("rightFileEnd")] AzureDevOpsFilePosition? RightFileEnd = null);

/// <summary>
/// A comment of a thread. <c>Id</c> is unique within its thread; <c>ParentCommentId</c> the comment this one answers (0
/// for none); <c>CommentType</c> <c>unknown</c>, <c>text</c>, <c>codeChange</c> or <c>system</c>; <c>UsersLiked</c>
/// the users who liked it (Azure's one reaction). Each field is read on its own: one of another shape is null.
/// </summary>
[JsonConverter(typeof(AzureDevOpsCommentConverter))]
internal sealed record AzureDevOpsComment(
    long? Id = null,
    long? ParentCommentId = null,
    AzureDevOpsIdentity? Author = null,
    string? Content = null,
    string? CommentType = null,
    string? PublishedDate = null,
    string? LastUpdatedDate = null,
    bool? IsDeleted = null,
    IReadOnlyList<AzureDevOpsIdentity>? UsersLiked = null);

/// <summary>
/// A comment thread. <c>Status</c>: <c>unknown</c>, <c>active</c>, <c>fixed</c>, <c>wontFix</c>, <c>closed</c>,
/// <c>byDesign</c> or <c>pending</c>; null when not sent. <c>ThreadContext</c> is null for a thread on the pull request
/// itself. <c>Properties</c>: the thread's <c>properties</c> (each a <c>{"$type", "$value"}</c> pair) by name, each
/// <c>$value</c> as text (a number or a flag written out; "" when it is neither, so every name sent is kept): a system
/// thread has <c>CodeReviewThreadType</c> (<c>VoteUpdate</c>, <c>ReviewersUpdate</c>, <c>RefUpdate</c>,
/// <c>MergeAttempt</c>…) and the fields of its kind (<c>CodeReviewVoteResult</c>, <c>CodeReviewVotedByTfId</c>…).
/// Each field is read on its own: one of another shape is null.
/// </summary>
[JsonConverter(typeof(AzureDevOpsThreadConverter))]
internal sealed record AzureDevOpsThread(
    long? Id = null,
    string? Status = null,
    AzureDevOpsThreadContext? ThreadContext = null,
    IReadOnlyList<AzureDevOpsComment>? Comments = null,
    IReadOnlyDictionary<string, string>? Properties = null,
    bool? IsDeleted = null)
{
    /// <summary><see cref="Properties"/>, empty when none were sent.</summary>
    public IReadOnlyDictionary<string, string> PropertyBag => Properties ?? EmptyProperties;

    private static readonly IReadOnlyDictionary<string, string> EmptyProperties = new Dictionary<string, string>();
}

/// <summary>A status a service posted on a pull request or a commit: <c>State</c> <c>notSet</c>, <c>pending</c>,
/// <c>succeeded</c>, <c>failed</c>, <c>error</c> or <c>notApplicable</c>, named by its <c>Context</c>
/// (<c>genre/name</c>).</summary>
internal sealed record AzureDevOpsStatus(
    [property: JsonPropertyName("id")] long? Id = null,
    [property: JsonPropertyName("state")] string? State = null,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("context")] AzureDevOpsStatus.StatusContext? Context = null,
    [property: JsonPropertyName("targetUrl")] string? TargetUrl = null,
    [property: JsonPropertyName("creationDate")] string? CreationDate = null,
    [property: JsonPropertyName("updatedDate")] string? UpdatedDate = null)
{
    internal sealed record StatusContext(
        [property: JsonPropertyName("name")] string? Name = null,
        [property: JsonPropertyName("genre")] string? Genre = null);
}

/// <summary>A branch policy's evaluation on a pull request (<c>policy/evaluations</c>, a 7.1 preview API):
/// <c>Status</c> <c>queued</c>, <c>running</c>, <c>approved</c>, <c>rejected</c>, <c>notApplicable</c> or
/// <c>broken</c>.</summary>
internal sealed record AzureDevOpsPolicyEvaluation(
    [property: JsonPropertyName("evaluationId")] string? EvaluationId = null,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("configuration")] AzureDevOpsPolicyEvaluation.Configuration? PolicyConfiguration = null,
    [property: JsonPropertyName("startedDate")] string? StartedDate = null,
    [property: JsonPropertyName("completedDate")] string? CompletedDate = null)
{
    internal sealed record Configuration(
        [property: JsonPropertyName("isEnabled")] bool? IsEnabled = null,
        [property: JsonPropertyName("isBlocking")] bool? IsBlocking = null,
        [property: JsonPropertyName("type")] PolicyType? Type = null);

    internal sealed record PolicyType([property: JsonPropertyName("displayName")] string? DisplayName = null);
}

/// <summary><c>GET /&lt;org&gt;/_apis/projects/&lt;project&gt;</c>: its id and default team.</summary>
internal sealed record AzureDevOpsTeamProject(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("defaultTeam")] AzureDevOpsTeamProject.Team? DefaultTeam = null)
{
    internal sealed record Team([property: JsonPropertyName("id")] string? Id = null);
}

/// <summary>A member of <c>GET /&lt;org&gt;/_apis/projects/&lt;projectId&gt;/teams/&lt;teamId&gt;/members</c>.</summary>
internal sealed record AzureDevOpsTeamMember([property: JsonPropertyName("identity")] AzureDevOpsIdentity? Identity = null);

/// <summary>A branch policy of <c>GET /&lt;org&gt;/&lt;project&gt;/_apis/policy/configurations</c>; only "Require a
/// merge strategy"'s settings are read.</summary>
internal sealed record AzureDevOpsPolicyConfiguration(
    [property: JsonPropertyName("isEnabled")] bool? IsEnabled = null,
    [property: JsonPropertyName("isBlocking")] bool? IsBlocking = null,
    [property: JsonPropertyName("type")] AzureDevOpsPolicyConfiguration.PolicyType? Type = null,
    [property: JsonPropertyName("settings")] AzureDevOpsPolicyConfiguration.Settings? PolicySettings = null)
{
    internal sealed record PolicyType([property: JsonPropertyName("id")] string? Id = null);

    internal sealed record Settings(
        [property: JsonPropertyName("allowNoFastForward")] bool? AllowNoFastForward = null,
        [property: JsonPropertyName("allowSquash")] bool? AllowSquash = null,
        [property: JsonPropertyName("allowRebase")] bool? AllowRebase = null,
        [property: JsonPropertyName("allowRebaseMerge")] bool? AllowRebaseMerge = null,
        [property: JsonPropertyName("scope")] IReadOnlyList<Scope>? Scope = null);

    /// <summary>Where a policy applies: a ref (<c>refs/heads/main</c>) matched <c>exact</c>ly or as a
    /// <c>prefix</c>, in one repository (null for every repository of the project).</summary>
    internal sealed record Scope(
        [property: JsonPropertyName("refName")] string? RefName = null,
        [property: JsonPropertyName("matchKind")] string? MatchKind = null,
        [property: JsonPropertyName("repositoryId")] string? RepositoryId = null);
}

/// <summary>The Swift <c>try? container.decodeIfPresent(...)</c> of one field, and <c>AzureDevOpsEnumName</c>: a
/// missing, null or other-shaped value is null.</summary>
internal static class AzureDevOpsJson
{
    internal static long? Integer(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number)
            ? number
            : null;

    internal static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static bool? Flag(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    /// <summary>The field read as <typeparamref name="T"/>; null when missing, null or of another shape.</summary>
    internal static T? Value<T>(JsonElement root, string name, JsonSerializerOptions options)
        where T : class
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        try
        {
            return value.Deserialize<T>(options);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>An enum Azure sends as its name or as its number (the index in <paramref name="names"/>); null for
    /// anything else.</summary>
    internal static string? EnumName(JsonElement root, string name, IReadOnlyList<string> names)
    {
        if (Text(root, name) is { } text)
            return text;
        return Integer(root, name) is { } number && number >= 0 && number < names.Count ? names[(int)number] : null;
    }

    /// <summary>A property's <c>$value</c> as text: a string as is, an integer written out, a flag as
    /// <c>true</c>/<c>false</c>; "" for any other shape.</summary>
    internal static string PropertyValue(JsonElement property)
    {
        if (property.ValueKind != JsonValueKind.Object || !property.TryGetProperty("$value", out var value))
            return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number when value.TryGetInt64(out var number) => number.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => "",
        };
    }
}

/// <summary>Reads a comment as the Swift <c>AzureDevOpsComment.init(from:)</c> does: an object, each field on its
/// own.</summary>
internal sealed class AzureDevOpsCommentConverter : JsonConverter<AzureDevOpsComment>
{
    private static readonly string[] CommentTypes = ["unknown", "text", "codeChange", "system"];

    public override AzureDevOpsComment Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("a comment is an object");
        return new AzureDevOpsComment(
            AzureDevOpsJson.Integer(root, "id"),
            AzureDevOpsJson.Integer(root, "parentCommentId"),
            AzureDevOpsJson.Value<AzureDevOpsIdentity>(root, "author", options),
            AzureDevOpsJson.Text(root, "content"),
            AzureDevOpsJson.EnumName(root, "commentType", CommentTypes),
            AzureDevOpsJson.Text(root, "publishedDate"),
            AzureDevOpsJson.Text(root, "lastUpdatedDate"),
            AzureDevOpsJson.Flag(root, "isDeleted"),
            AzureDevOpsJson.Value<List<AzureDevOpsIdentity>>(root, "usersLiked", options));
    }

    public override void Write(Utf8JsonWriter writer, AzureDevOpsComment value, JsonSerializerOptions options) =>
        throw new NotSupportedException("Azure DevOps comments are only read.");
}

/// <summary>Reads a thread as the Swift <c>AzureDevOpsThread.init(from:)</c> does: an object, each field on its own,
/// its <c>properties</c> bag by name.</summary>
internal sealed class AzureDevOpsThreadConverter : JsonConverter<AzureDevOpsThread>
{
    private static readonly string[] Statuses = ["unknown", "active", "fixed", "wontFix", "closed", "byDesign", "pending"];

    public override AzureDevOpsThread Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("a thread is an object");
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("properties", out var bag) && bag.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in bag.EnumerateObject())
                properties[property.Name] = AzureDevOpsJson.PropertyValue(property.Value);
        }

        return new AzureDevOpsThread(
            AzureDevOpsJson.Integer(root, "id"),
            AzureDevOpsJson.EnumName(root, "status", Statuses),
            AzureDevOpsJson.Value<AzureDevOpsThreadContext>(root, "threadContext", options),
            AzureDevOpsJson.Value<List<AzureDevOpsComment>>(root, "comments", options),
            properties,
            AzureDevOpsJson.Flag(root, "isDeleted"));
    }

    public override void Write(Utf8JsonWriter writer, AzureDevOpsThread value, JsonSerializerOptions options) =>
        throw new NotSupportedException("Azure DevOps threads are only read.");
}
