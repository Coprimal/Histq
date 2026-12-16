// The settings tools the AI chat may call: `get_settings` (the catalog's rows with their current and allowed values),
// `propose_setting_change` (one new value for one row, shown to the user as a card) and `show_setting` (a card with
// the row's Settings location). Nothing here writes a setting: a proposal changes nothing until the user clicks Apply
// on its card, and Apply decodes the saved call again against the catalog of that moment. Tool calls are untrusted
// model output: arguments are strictly decoded (a JSON object, no unknown, repeated or missing keys, strings only, no
// control characters, line breaks or bidi controls, length caps), the id must be one of the catalog's rows and the
// value one the row allows ("on"/"off" for a toggle, one of a choice's values, one short text), so only catalog ids
// and allowed values can become a proposal. A locked row (one only the user may change, e.g. a key, a binary Histq
// runs, a prompt) has no values at all: proposing it only shows its location, and its current value is never listed.
//
// The App builds the rows (`AISettingDescriptor`) and runs the request; `AIToolLoop` wraps every tool result in a data
// block, so outputs here are not wrapped. Error results are fixed app sentences that never echo model input. Ported
// from AISettingsTools.swift at ee39bcc.
//
// Windows: Swift's enums with values are closed record hierarchies; `Decode` returns the request or the refusal
// (Swift's `Result`). The arguments are read with JsonDocument, so a repeated key is refused (JSONDecoder keeps one).
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Histq.Core;

/// <summary>One allowed value of a choice row: <see cref="Value"/> is what the model passes, <see cref="Label"/> what
/// Settings shows.</summary>
public sealed record AISettingOption(string Value, string Label);

/// <summary>One row of the AI settings catalog. <see cref="Id"/> is stable snake_case (saved in chats),
/// <see cref="Path"/> the row's Settings location ("Appearance › Commit list › Row Height"). A locked row has no
/// <see cref="Kind"/>: nothing the model can set.</summary>
public sealed record AISettingDescriptor
{
    /// <summary>What a row may be set to.</summary>
    public abstract record SettingKind
    {
        private SettingKind()
        {
        }

        /// <summary>"on" or "off".</summary>
        public sealed record Toggle : SettingKind;

        public sealed record Choice(IReadOnlyList<AISettingOption> Options) : SettingKind
        {
            public bool Equals(Choice? other) => other is not null && Options.SequenceEqual(other.Options);

            public override int GetHashCode() => Options.Count;
        }

        /// <summary>One short text of at most <paramref name="MaxLength"/> characters, without line breaks; empty clears
        /// it.</summary>
        public sealed record Text(int MaxLength) : SettingKind;
    }

    /// <summary>A row the model may propose a value for.</summary>
    public AISettingDescriptor(string id, string title, string path, SettingKind kind)
        : this(id, title, path, kind, true)
    {
    }

    private AISettingDescriptor(string id, string title, string path, SettingKind? kind, bool _)
    {
        Id = id;
        Title = title;
        Path = path;
        Kind = kind;
    }

    public string Id { get; }

    public string Title { get; }

    public string Path { get; }

    public SettingKind? Kind { get; }

    public bool Locked => Kind is null;

    /// <summary>A row only the user may change in Settings: the model can only show where it is.</summary>
    public static AISettingDescriptor LockedRow(string id, string title, string path) =>
        new(id, title, path, null, true);
}

public static class AISettingsTools
{
    public static readonly IReadOnlySet<string> Names =
        new HashSet<string>(["get_settings", "propose_setting_change", "show_setting"], StringComparer.Ordinal);

    internal const int MaxIdLength = 64;

    /// <summary>Unicode scalars of any value before the row's own check (a text row's maximum is smaller).</summary>
    internal const int MaxValueLength = 256;

    /// <summary>The result of a <see cref="Request.Propose"/> shown as a card.</summary>
    public const string Proposed = "Proposed to the user as a card; nothing changes until they click Apply.";

    /// <summary>The result of a <see cref="Request.Propose"/> whose value equals the current one.</summary>
    public const string AlreadySet = "The setting already has that value; nothing was proposed.";

    /// <summary>The result of a <see cref="Request.Locked"/> (a proposal for a locked row): its location card was
    /// shown.</summary>
    public const string LockedResult =
        "This setting can only be changed by the user in Settings; a card with its location was shown.";

    /// <summary>The result of a <see cref="Request.Show"/>.</summary>
    public const string Shown =
        "The setting's location was shown to the user as a card with an Open in Settings button.";

    public static bool IsSettingsTool(string name) => Names.Contains(name);

    // MARK: - Specs

    /// <summary>The three tools; <paramref name="ids"/> (the catalog's ids) is the <c>setting</c> enum of
    /// <c>propose_setting_change</c> and <c>show_setting</c>. <c>get_settings</c> takes any id, so its schema stays
    /// short.</summary>
    public static List<AIToolSpec> Specs(IReadOnlyList<string> ids) =>
    [
        new AIToolSpec(
            "get_settings",
            "List Histq's settings you can talk about: id, title, Settings location, and for each "
            + "changeable one its current value and allowed values. Locked settings can only be changed by "
            + "the user in Settings; their value is not listed.",
            Schema(new JsonObject
            {
                ["setting"] = StringSchema("Only this setting's id (default: all).", MaxIdLength),
            }, [])),
        new AIToolSpec(
            "propose_setting_change",
            "Propose a new value for one setting. The user sees a card with Apply and Cancel; the "
            + "setting changes only when they click Apply. A locked setting is never changed: its location "
            + "is shown instead. Call get_settings first for the allowed values.",
            Schema(new JsonObject
            {
                ["setting"] = StringSchema("The setting's id.", MaxIdLength, ids),
                ["value"] = StringSchema("The new value: \"on\" or \"off\" for a switch, one of the allowed values for a "
                                         + "choice, or one short text.", MaxValueLength),
            }, ["setting", "value"])),
        new AIToolSpec(
            "show_setting",
            "Show the user where a setting is: a card with its Settings location and an Open in "
            + "Settings button. Use it for locked settings, or when the user asks where something is.",
            Schema(new JsonObject
            {
                ["setting"] = StringSchema("The setting's id.", MaxIdLength, ids),
            }, ["setting"])),
    ];

    private static JsonElement Schema(JsonObject properties, IReadOnlyList<string> required)
    {
        var schema = new JsonObject
        {
            ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false,
        };
        if (required.Count > 0)
            schema["required"] = new JsonArray(required.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray());
        return JsonSerializer.SerializeToElement(schema);
    }

    private static JsonObject StringSchema(string description, int maxLength, IReadOnlyList<string>? oneOf = null)
    {
        var schema = new JsonObject
        {
            ["type"] = "string", ["description"] = description, ["maxLength"] = maxLength,
        };
        if (oneOf is not null)
            schema["enum"] = new JsonArray(oneOf.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        return schema;
    }

    // MARK: - Decode

    /// <summary>What a valid call asks for. <see cref="Propose"/> carries a changeable row and a value it allows;
    /// <see cref="Locked"/> is a proposal for a locked row (only its location may be shown).</summary>
    public abstract record Request
    {
        private Request()
        {
        }

        public sealed record List(AISettingDescriptor? Row) : Request;

        public sealed record Propose(AISettingDescriptor Row, string Value) : Request;

        public sealed record Locked(AISettingDescriptor Row) : Request;

        public sealed record Show(AISettingDescriptor Row) : Request;
    }

    /// <summary>Why a call was refused: fixed app sentences, never the model's input.</summary>
    public enum Refusal
    {
        UnknownTool,
        BadArguments,
        UnknownArgument,
        MissingArgument,
        TooLong,
        UnknownSetting,
        InvalidValue,
    }

    extension(Refusal refusal)
    {
        public string Message => refusal switch
        {
            Refusal.UnknownTool => AIToolLoop.UnknownTool,
            Refusal.BadArguments => "The arguments are not valid for this tool.",
            Refusal.UnknownArgument => "The arguments include a name this tool does not take.",
            Refusal.MissingArgument => "A required argument is missing.",
            Refusal.TooLong => "An argument is too long.",
            Refusal.UnknownSetting => "There is no setting with that id; call get_settings for the ids.",
            _ => "That value is not allowed for this setting; call get_settings for its values.",
        };

        /// <summary>The error result answering <paramref name="call"/>.</summary>
        public AIToolResult ResultFor(AIToolCall call) => new(call.Id, refusal.Message, true);
    }

    /// <summary>Thrown inside <see cref="Decode"/> only.</summary>
    private sealed class RefusalError(Refusal refusal) : Exception
    {
        public Refusal Refusal { get; } = refusal;
    }

    /// <summary>Decodes <paramref name="call"/> against <paramref name="rows"/> (the catalog): the request, or why it
    /// was refused. Pure: Apply calls it again with the rows of that moment.</summary>
    public static (Request? Request, Refusal? Refusal) Decode(AIToolCall call, IReadOnlyList<AISettingDescriptor> rows)
    {
        try
        {
            return (RequestOf(call, rows), null);
        }
        catch (RefusalError error)
        {
            return (null, error.Refusal);
        }
    }

    private static Request RequestOf(AIToolCall call, IReadOnlyList<AISettingDescriptor> rows)
    {
        switch (call.Name)
        {
            case "get_settings":
            {
                var a = new Arguments(call.InputJSON, ["setting"]);
                return new Request.List(a.Setting(rows));
            }
            case "propose_setting_change":
            {
                var a = new Arguments(call.InputJSON, ["setting", "value"]);
                if (a.Setting(rows) is not { } row || a.String("value", MaxValueLength) is not { } value)
                    throw new RefusalError(Refusal.MissingArgument);
                if (row.Kind is not { } kind)
                    return new Request.Locked(row);
                return Allowed(kind, value) is { } allowed
                    ? new Request.Propose(row, allowed)
                    : throw new RefusalError(Refusal.InvalidValue);
            }
            case "show_setting":
            {
                var a = new Arguments(call.InputJSON, ["setting"]);
                return a.Setting(rows) is { } row
                    ? new Request.Show(row)
                    : throw new RefusalError(Refusal.MissingArgument);
            }
            default:
                throw new RefusalError(Refusal.UnknownTool);
        }
    }

    /// <summary>The value <paramref name="kind"/> allows for <paramref name="value"/>, null when it allows none: a
    /// choice gives its catalog value (compared canonically, as Swift's String <c>==</c>, so the model's own scalars
    /// never pass on). Text length counts characters, so an emoji made of several scalars (a flag, a ZWJ family) is
    /// one.</summary>
    private static string? Allowed(AISettingDescriptor.SettingKind kind, string value) => kind switch
    {
        AISettingDescriptor.SettingKind.Toggle => value is "on" or "off" ? value : null,
        AISettingDescriptor.SettingKind.Choice choice => choice.Options
            .FirstOrDefault(option => string.Equals(Composed(option.Value), Composed(value), StringComparison.Ordinal))
            ?.Value,
        AISettingDescriptor.SettingKind.Text text => AIPrompts.CharacterCount(value) <= text.MaxLength ? value : null,
        _ => null,
    };

    private static string Composed(string text)
    {
        try
        {
            return text.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return text;
        }
    }

    /// <summary>The call's arguments: a JSON object with only the allowed keys, none repeated (null counts as
    /// absent).</summary>
    private sealed class Arguments
    {
        private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

        public Arguments(string json, IReadOnlyCollection<string> allowed)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(json);
            }
            catch (JsonException)
            {
                throw new RefusalError(Refusal.BadArguments);
            }

            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new RefusalError(Refusal.BadArguments);
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!keys.Add(property.Name))
                        throw new RefusalError(Refusal.BadArguments);
                    if (!allowed.Contains(property.Name))
                        throw new RefusalError(Refusal.UnknownArgument);
                    if (property.Value.ValueKind != JsonValueKind.Null)
                        _values[property.Name] = property.Value.Clone();
                }
            }
        }

        /// <summary>A string of at most <paramref name="max"/> scalars without control characters, line breaks or bidi
        /// controls (ZWJ stays legal, for emoji); it may be empty or start with <c>-</c> (a choice's value decides, not
        /// this).</summary>
        public string? String(string key, int max)
        {
            if (!_values.TryGetValue(key, out var value))
                return null;
            string? text = null;
            try
            {
                if (value.ValueKind == JsonValueKind.String)
                    text = value.GetString();
            }
            catch (InvalidOperationException)
            {
                // A lone surrogate escape.
            }

            if (text is null || text.EnumerateRunes().Any(IsRefused))
                throw new RefusalError(Refusal.BadArguments);
            if (text.EnumerateRunes().Count() > max)
                throw new RefusalError(Refusal.TooLong);
            return text;
        }

        /// <summary>The catalog row named by <c>setting</c>; null when absent.</summary>
        public AISettingDescriptor? Setting(IReadOnlyList<AISettingDescriptor> rows)
        {
            if (String("setting", MaxIdLength) is not { } id)
                return null;
            return rows.FirstOrDefault(row => string.Equals(row.Id, id, StringComparison.Ordinal))
                   ?? throw new RefusalError(Refusal.UnknownSetting);
        }

        /// <summary>A control character, a line or paragraph separator, or a bidi control: LRM, RLM, the embeddings and
        /// overrides (LRE..RLO) and the isolates (LRI..PDI).</summary>
        private static bool IsRefused(Rune rune) =>
            Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator
            || rune.Value is 0x200E or 0x200F or >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069;
    }

    // MARK: - Output

    /// <summary><c>get_settings</c>' output: changeable rows with their current value (from <paramref name="current"/>,
    /// keyed by id) and allowed values; locked rows with their location only, never a value, even when
    /// <paramref name="current"/> has one.</summary>
    public static string ListOutput(
        IReadOnlyList<AISettingDescriptor> rows, IReadOnlyDictionary<string, string> current) =>
        string.Join("\n", rows.Select(row =>
        {
            var head = $"{row.Id}: {row.Title} ({row.Path})";
            if (row.Kind is not { } kind)
                return head + "\n  locked: change it yourself in Settings (show_setting shows the user where)";
            var now = current.TryGetValue(row.Id, out var value) ? Quoted(value) : "unknown";
            var allowed = kind switch
            {
                AISettingDescriptor.SettingKind.Toggle => "\"on\", \"off\"",
                AISettingDescriptor.SettingKind.Choice choice => string.Join(", ",
                    choice.Options.Select(option => $"{Quoted(option.Value)} ({option.Label})")),
                AISettingDescriptor.SettingKind.Text text =>
                    $"short text up to {text.MaxLength} characters (empty clears it)",
                _ => "",
            };
            return head + $"\n  current: {now}\n  allowed: {allowed}";
        }));

    private static string Quoted(string value) => $"\"{value}\"";
}
