// What the decoders of the hosting clients read, written down before the core reads in their place, and the models as the
// core sends them: core/histq-core/tests/fixtures/hosting/golden.json, which CoreHostingModelTests.swift and
// hosting_models.rs read too.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core.Tests;

public sealed class CoreHostingModelTests
{
    /// <param name="Decoders">By reader: the JSON of a value, what the Mac makes of it, and what Windows does when that is
    /// something else.</param>
    /// <param name="Models">By name, two of each as the core sends them.</param>
    private sealed record Golden(
        [property: JsonPropertyName("decoders")] Dictionary<string, string[][]> Decoders,
        [property: JsonPropertyName("squash_options")] string[] SquashOptions,
        [property: JsonPropertyName("models")] Dictionary<string, JsonElement[]> Models);

    private static Golden Read() =>
        JsonSerializer.Deserialize<Golden>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "HostingFixtures", "golden.json")))!;

    private sealed record Timestamp([property: JsonPropertyName("at")] double? At = null);

    /// <summary>In microseconds since 1970.</summary>
    private static string Shown(DateTimeOffset? date) =>
        date is { } value
            ? Math.Round((value - DateTimeOffset.UnixEpoch).Ticks / 10.0, MidpointRounding.AwayFromZero)
                .ToString("F0", CultureInfo.InvariantCulture)
            : "none";

    private static string Read<T>(string json, Func<T, string> shown)
    {
        try
        {
            return shown(HostingHttp.Decode<T>(Encoding.UTF8.GetBytes(json)));
        }
        catch (HostingError)
        {
            return "refused";
        }
    }

    private static string? TextOf(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Read(string reader, string text) => reader switch
    {
        "github_date" => Read<HostedCommit.Signature>($$"""{"date":{{text}}}""", value => Shown(value.Date)),
        "gitlab_date" => Shown(GitLabDate.Parse(TextOf(text))),
        "milliseconds" => Read<Timestamp>($$"""{"at":{{text}}}""", value => Shown(BitbucketDCClient.Date(value.At))),
        "id" => Read<HostedUser>($$"""{"login":"a","id":{{text}}}""", value => $"{value.Id}"),
        "count" => Read<HostedPullRequestFile>(
            $$"""{"filename":"a","status":"b","deletions":0,"additions":{{text}}}""", value => $"{value.Additions}"),
        "flag" => Read<HostedCloneRepository>(
            $$"""{"id":1,"name":"a","full_name":"a","clone_url":"a","owner":{"id":1,"login":"a"},"private":{{text}}}""",
            value => value.IsPrivate ? "true" : "false"),
        "text" => Read<HostedLabel>(
            $$"""{"name":{{text}}}""",
            value => "text " + string.Join(
                " ", value.Name.EnumerateRunes().Select(rune => rune.Value.ToString("x", CultureInfo.InvariantCulture)))),
        "list" => Read<List<HostedLabel>>(
            text, value => "[" + string.Join(",", value.Select(label => label is null ? "<null>" : label.Name)) + "]"),
        _ => null,
    };

    // Dates, numbers, texts and lists are read as written down.
    [Fact]
    public void DecodersReadWhatIsWrittenDown()
    {
        foreach (var (reader, rows) in Read().Decoders)
        {
            Assert.NotEmpty(rows);
            foreach (var row in rows)
                Assert.True(Read(reader, row[0]) == row[^1], $"{reader}: {row[0]}: {Read(reader, row[0])}");
        }
    }

    private static readonly Dictionary<string, Type> Models = new()
    {
        ["user"] = typeof(HostedUser),
        ["repository_info"] = typeof(HostedRepositoryInfo),
        ["clone_repository"] = typeof(HostedCloneRepository),
        ["label"] = typeof(HostedLabel),
        ["pull_request"] = typeof(HostedPullRequest),
        ["issue"] = typeof(HostedIssue),
        ["comment"] = typeof(HostedComment),
        ["review"] = typeof(HostedReview),
        ["review_comment"] = typeof(HostedReviewComment),
        ["commit"] = typeof(HostedCommit),
        ["pull_request_file"] = typeof(HostedPullRequestFile),
        ["check_run"] = typeof(HostedCheckRun),
        ["approvals"] = typeof(HostedApprovals),
        ["timeline_event"] = typeof(HostedTimelineEvent),
        ["review_thread_state"] = typeof(HostedReviewThreadState),
        ["pending_review"] = typeof(HostedPendingReview),
        ["issue_extras"] = typeof(HostedIssueExtras),
        ["pull_request_extras"] = typeof(HostedPullRequestExtras),
        ["task"] = typeof(HostedTask),
        ["report"] = typeof(HostedReport),
        ["merge_check"] = typeof(HostedMergeCheck),
    };

    /// <summary>How the core names a member that has another name here.</summary>
    private static string CoreName(string name) => name switch
    {
        "nodeid" => "hostkey",
        "private" => "isprivate",
        _ => name,
    };

    /// <summary>A line for each field of a model of the core that is not null, as <see cref="LinesOf(object, string)"/> gives
    /// it.</summary>
    private static IEnumerable<string> LinesOf(JsonElement value, string path) => value.ValueKind switch
    {
        JsonValueKind.Null => [],
        JsonValueKind.Object => value.EnumerateObject().SelectMany(field => LinesOf(
            field.Value,
            field.Name == "extra"
                ? path
                : $"{path}.{CoreName(field.Name.Replace("_", "", StringComparison.Ordinal))}")),
        JsonValueKind.Array =>
            [$"{path}: {value.GetArrayLength()}", .. value.EnumerateArray().SelectMany((item, at) => LinesOf(item, $"{path}[{at}]"))],
        JsonValueKind.String => [$"{path}: {value.GetString()!.Replace("_", "", StringComparison.Ordinal)}"],
        _ => [$"{path}: {value.GetRawText()}"],
    };

    /// <summary>The same for a model of the app, by its members that can be set.</summary>
    private static IEnumerable<string> LinesOf(object? value, string path)
    {
        static string Text(string text) => text.Replace("_", "", StringComparison.Ordinal);
        switch (value)
        {
            case null:
                return [];
            case string or Uri:
                return [$"{path}: {Text(value.ToString()!)}"];
            case bool flag:
                return [$"{path}: {(flag ? "true" : "false")}"];
            case int or long:
                return [string.Create(CultureInfo.InvariantCulture, $"{path}: {value}")];
            case Enum:
                var name = value.ToString()!;
                return [$"{path}: {(value is HostedSquashOption ? name.ToLowerInvariant() : JsonNamingPolicy.CamelCase.ConvertName(name))}"];
            case DateTimeOffset date:
                var utc = date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
                return [$"{path}: {utc}Z"];
            case System.Collections.IEnumerable list:
                var items = list.Cast<object?>().ToArray();
                return [$"{path}: {items.Length}", .. items.SelectMany((item, at) => LinesOf(item, $"{path}[{at}]"))];
            default:
                return value.GetType().GetProperties().Where(member => member.CanWrite)
                    .SelectMany(member => LinesOf(member.GetValue(value), $"{path}.{member.Name.ToLowerInvariant()}"));
        }
    }

    // A model of the core comes with every field, also those of a user in it.
    [Fact]
    public void AModelOfTheCoreComesWithEveryField()
    {
        var models = Read().Models;
        Assert.Equal(Models.Keys.Order(), models.Keys.Order());
        foreach (var (name, type) in Models)
        {
            Assert.Equal(2, models[name].Length);
            foreach (var model in models[name])
            {
                var value = model.Deserialize(type, CoreHosting.ModelOptions);
                Assert.Equal(LinesOf(model, name).Order(), LinesOf(value, name).Order());
            }
        }
    }

    [Fact]
    public void EachSquashOptionOfTheCoreIsRead()
    {
        var read = Read().SquashOptions.Select(option => JsonSerializer.Deserialize<HostedRepositoryInfo>(
            $$$"""{"full_name":null,"default_branch":"","extra":{"merge_commit":null,"squash_option":"{{{option}}}"}}""",
            CoreHosting.ModelOptions)!.SquashOption!.Value);
        Assert.Equal(Enum.GetValues<HostedSquashOption>().Order(), read.Order());
    }

    // So that it becomes the typed error, as any other JSON that is not the model.
    [Theory]
    [InlineData("""{"id":1,"login":"a"}""")]
    [InlineData("""{"id":1,"login":"a","extra":{}}""")]
    [InlineData("""{"id":1,"login":"a","extra":null}""")]
    [InlineData("""{"id":1,"login":"a","extra":[]}""")]
    public void AModelWithoutItsExtraIsAJsonError(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<HostedUser>(json, CoreHosting.ModelOptions));

    // What a code host calls "extra" is not read.
    [Fact]
    public void TheExtraOfACodeHostIsNotRead()
    {
        var user = HostingHttp.Decode<HostedUser>("""{"id":1,"login":"a","extra":{"reviewer_id":"x"}}"""u8.ToArray());
        Assert.Null(user.ReviewerID);
    }
}
