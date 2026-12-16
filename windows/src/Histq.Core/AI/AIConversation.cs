// The saved chats of one repo (structure from Dblore's `AIConversationStore`) and the history sent to the model on
// each turn. A chat's visible text is UI only: it may hold paths and names, so the model gets `ModelText` (a fixed app
// sentence) in its place when one is set, and the hidden context (the data blocks the app built) before it. Ported from
// AIConversation.swift at ee39bcc.
//
// The file is a contract: a JSON array of conversations, each with a `version`. Later builds only add optional keys,
// which older files decode as null, and decoding is lenient per conversation and per entry, so a kind a build does not
// know drops that one item, never the whole file. A file that cannot be read or decoded is never taken as empty: the
// next save moves it aside first, so saved chats are never silently overwritten. Every read and write goes through one
// shared gate, so two tabs on one repo never interleave their read-merge-write.
//
// Windows: a file larger than 64 MiB counts as unreadable (moved aside), so a save drops the oldest chats (never the one
// being saved, which loses its oldest entries only when it alone is over) to stay under it, and each replayed message
// body but the newest user message is cut to 64 KB; the Mac has none of these caps.
//
// A settings tool entry (`AISettingsTools`) keeps its card's state in `SettingState`, decoded leniently (an unknown
// state reads as null). It replays with a fixed state sentence and its call as a data block, never omitted for the
// `.aiignore` digest: it holds no repository content. Its saved output is not trusted (a saved or imported entry may
// carry any text): it replays only when it is one of the tools' fixed results, and a `get_settings` output never.
//
// Windows: the JSON is Swift's JSONEncoder output with `SwiftJson.Options` (ids as upper-case UUID strings, dates as
// seconds since 2001-01-01), written by hand-made converters that mirror the Mac's lenient `init(from:)`. The Mac actor
// is one `SemaphoreSlim` for all chat files; every read and write runs on the thread pool, off the UI thread.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>Who wrote a chat entry (Swift's <c>AIChatEntry.Role</c>; raw values <c>user</c>, <c>assistant</c>,
/// <c>tool</c>).</summary>
public enum AIChatEntryRole
{
    User,
    Assistant,
    Tool,
}

/// <summary>Where a settings tool entry's card stands: a proposal waiting, applied or cancelled, or a location shown
/// (Swift's <c>AIChatEntry.SettingState</c>; raw values are the lower-case names).</summary>
public enum AIChatSettingState
{
    Proposed,
    Applied,
    Cancelled,
    Shown,
}

/// <summary>One line of a chat as the user sees it, with what the model gets for it.</summary>
[JsonConverter(typeof(AIChatEntryJsonConverter))]
public sealed record AIChatEntry
{
    /// <summary>UTF-8 bytes of tool output a tool entry keeps.</summary>
    public const int ToolOutputLimit = 4 * 1024;

    internal const string ToolOutputCutNote = "[Histq: the rest of this output was not saved]";

    public AIChatEntry(
        AIChatEntryRole role, string text, string? modelText = null, string? hiddenContext = null,
        string? ignoreDigest = null, IReadOnlyList<AIChatReference>? references = null, AIToolCall? toolCall = null,
        string? toolOutput = null, bool isError = false, AIChatSettingState? settingState = null,
        int? contextBudget = null, Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Role = role;
        Text = text;
        ModelText = modelText;
        HiddenContext = hiddenContext;
        IgnoreDigest = ignoreDigest;
        References = references;
        ToolCall = toolCall;
        ToolOutput = toolOutput;
        IsError = isError;
        SettingState = settingState;
        ContextBudget = contextBudget;
    }

    public Guid Id { get; init; }

    public AIChatEntryRole Role { get; init; }

    /// <summary>What the chat shows (UI only; may hold paths, branch names and other repository text).</summary>
    public string Text { get; init; }

    /// <summary>The fixed app sentence sent to the model in place of <see cref="Text"/>; null when the text is what the
    /// user typed.</summary>
    public string? ModelText { get; init; }

    /// <summary>The data blocks sent before the text (a diff, a reference), never shown.</summary>
    public string? HiddenContext { get; init; }

    /// <summary><see cref="AIIgnore.Digest"/> of the <c>.aiignore</c> the hidden context was filtered with. A context is
    /// replayed only while it matches the worktree's current one; null (unknown) never does.</summary>
    public string? IgnoreDigest { get; init; }

    /// <summary>What the user attached to this message (chips; the hidden context holds what they resolved to at
    /// send).</summary>
    public IReadOnlyList<AIChatReference>? References { get; init; }

    /// <summary>A tool entry's call (model-chosen name and arguments: untrusted data). Replayed as a data block while
    /// <see cref="IgnoreDigest"/> matches (a settings call always), never re-run (<see cref="AIChatHistory"/>).</summary>
    public AIToolCall? ToolCall { get; init; }

    /// <summary>A tool entry's output as saved (cut to <see cref="ToolOutputLimit"/>); untrusted on reload (a settings
    /// call's output replays only when it is a fixed result).</summary>
    public string? ToolOutput { get; init; }

    public bool IsError { get; init; }

    /// <summary>A settings tool entry's card state (the app updates it on Apply and Cancel); null on every other
    /// entry.</summary>
    public AIChatSettingState? SettingState { get; init; }

    /// <summary>Set only on a catch-up user entry: the request budget is raised so its large hidden context fits
    /// (<see cref="AIChatHistory.Budget"/>), and <see cref="AIChatHistory"/> omits other contexts before it. Null on every
    /// other entry.</summary>
    public int? ContextBudget { get; init; }

    /// <summary>
    /// The entry of one tool call: <paramref name="text"/> is the chat's row (UI only), the model gets
    /// <see cref="AIChatHistory.ToolRunSentence"/> (a settings call: its state sentence, so no model text) and the call and
    /// output as data blocks; <paramref name="output"/> is cut to <see cref="ToolOutputLimit"/> bytes with a note.
    /// <paramref name="ignoreDigest"/> is the digest of the <c>.aiignore</c> the call was filtered with. A failed call
    /// (<paramref name="isError"/>) is shown, never replayed.
    /// </summary>
    public static AIChatEntry Tool(
        AIToolCall call, string output, string text, string? ignoreDigest, bool isError,
        AIChatSettingState? settingState = null)
    {
        var saved = output;
        if (AIPrompts.Utf8(output) > ToolOutputLimit)
        {
            saved = AIChatHistory.Prefix(output, ToolOutputLimit - AIPrompts.Utf8(ToolOutputCutNote) - 1);
            if (!saved.EndsWith('\n'))
                saved += "\n";
            saved += ToolOutputCutNote;
        }

        return new AIChatEntry(
            AIChatEntryRole.Tool, text,
            modelText: AISettingsTools.IsSettingsTool(call.Name) ? null : AIChatHistory.ToolRunSentence,
            ignoreDigest: ignoreDigest, toolCall: call, toolOutput: saved, isError: isError,
            settingState: settingState);
    }

    public bool Equals(AIChatEntry? other) =>
        other is not null && Id == other.Id && Role == other.Role
        && string.Equals(Text, other.Text, StringComparison.Ordinal)
        && string.Equals(ModelText, other.ModelText, StringComparison.Ordinal)
        && string.Equals(HiddenContext, other.HiddenContext, StringComparison.Ordinal)
        && string.Equals(IgnoreDigest, other.IgnoreDigest, StringComparison.Ordinal)
        && (References is null ? other.References is null
            : other.References is not null && References.SequenceEqual(other.References))
        && Equals(ToolCall, other.ToolCall)
        && string.Equals(ToolOutput, other.ToolOutput, StringComparison.Ordinal)
        && IsError == other.IsError && SettingState == other.SettingState && ContextBudget == other.ContextBudget;

    public override int GetHashCode() => HashCode.Combine(Id, Role, StringComparer.Ordinal.GetHashCode(Text));
}

/// <summary>One saved chat.</summary>
[JsonConverter(typeof(AIConversationJsonConverter))]
public sealed record AIConversation
{
    /// <summary>The format version this build writes.</summary>
    public const int CurrentVersion = 1;

    public const int TitleLength = 80;

    /// <summary>A chat titled from its first user entry (see <see cref="TitleOf"/>).</summary>
    public AIConversation(IReadOnlyList<AIChatEntry> entries, DateTimeOffset? updatedAt = null, Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Version = CurrentVersion;
        Title = TitleOf(entries);
        UpdatedAt = updatedAt ?? DateTimeOffset.UtcNow;
        Entries = entries;
    }

    public Guid Id { get; init; }

    public int Version { get; init; }

    public string Title { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public IReadOnlyList<AIChatEntry> Entries { get; init; }

    /// <summary>The first user entry's text with whitespace collapsed, cut to <see cref="TitleLength"/> characters; empty
    /// when there is no user entry (Swift's <c>title(from:)</c>).</summary>
    public static string TitleOf(IReadOnlyList<AIChatEntry> entries)
    {
        if (entries.FirstOrDefault(entry => entry.Role == AIChatEntryRole.User) is not { } first)
            return "";
        var collapsed = string.Join(" ", first.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return AIPrompts.CharacterPrefix(collapsed, TitleLength);
    }

    public bool Equals(AIConversation? other) =>
        other is not null && Id == other.Id && Version == other.Version
        && string.Equals(Title, other.Title, StringComparison.Ordinal) && UpdatedAt == other.UpdatedAt
        && Entries.SequenceEqual(other.Entries);

    public override int GetHashCode() => HashCode.Combine(Id, Version, UpdatedAt, Entries.Count);
}

/// <summary>Reads and writes an <see cref="AIChatEntry"/> as the Mac's synthesized Codable does (keys in declaration
/// order, a null optional left out, <c>isError</c> always written), reading as leniently as its
/// <c>init(from:)</c>: unknown reference kinds are dropped, and a call, output, state or budget that does not decode
/// reads as null. A missing or wrong id, role or text, or a wrong <c>isError</c>, <c>modelText</c>,
/// <c>hiddenContext</c> or <c>ignoreDigest</c>, throws, so the caller drops that one entry.</summary>
internal sealed class AIChatEntryJsonConverter : JsonConverter<AIChatEntry>
{
    public override AIChatEntry Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Decode(JsonElement.ParseValue(ref reader), options);

    internal static AIChatEntry Decode(JsonElement json, JsonSerializerOptions options)
    {
        if (json.ValueKind != JsonValueKind.Object)
            throw new JsonException("A chat entry is an object.");
        var role = SwiftJsonFields.RequiredString(json, "role") switch
        {
            "user" => AIChatEntryRole.User,
            "assistant" => AIChatEntryRole.Assistant,
            "tool" => AIChatEntryRole.Tool,
            var other => throw new JsonException($"Unknown chat entry role: {other}"),
        };
        return new AIChatEntry(
            role, SwiftJsonFields.RequiredString(json, "text"),
            modelText: SwiftJsonFields.OptionalString(json, "modelText"),
            hiddenContext: SwiftJsonFields.OptionalString(json, "hiddenContext"),
            ignoreDigest: SwiftJsonFields.OptionalString(json, "ignoreDigest"),
            references: References(json, options),
            toolCall: SwiftJsonFields.TryDecode<AIToolCall>(json, "toolCall", options),
            toolOutput: SwiftJsonFields.TryOptionalString(json, "toolOutput"),
            isError: SwiftJsonFields.Present(json, "isError") is { } isError
                ? isError.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => throw new JsonException("A chat entry's isError is not a Bool."),
                }
                : false,
            settingState: SwiftJsonFields.TryOptionalString(json, "settingState") switch
            {
                "proposed" => AIChatSettingState.Proposed,
                "applied" => AIChatSettingState.Applied,
                "cancelled" => AIChatSettingState.Cancelled,
                "shown" => AIChatSettingState.Shown,
                _ => null,
            },
            contextBudget: SwiftJsonFields.Present(json, "contextBudget") is { ValueKind: JsonValueKind.Number } budget
                           && budget.TryGetInt64(out var value)
                ? (int)Math.Clamp(value, int.MinValue, int.MaxValue)
                : null,
            id: SwiftJsonFields.RequiredValue<Guid>(json, "id", options));
    }

    /// <summary>Lenient: a reference kind this build does not know drops that reference, never the entry or its text;
    /// a value that is not a list reads as null.</summary>
    private static List<AIChatReference>? References(JsonElement json, JsonSerializerOptions options)
    {
        if (SwiftJsonFields.Present(json, "references") is not { ValueKind: JsonValueKind.Array } array)
            return null;
        var references = new List<AIChatReference>();
        foreach (var item in array.EnumerateArray())
        {
            try
            {
                references.Add(item.Deserialize<AIChatReference>(options)
                               ?? throw new JsonException("A chat reference is null."));
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
            }
        }

        return references;
    }

    public override void Write(Utf8JsonWriter writer, AIChatEntry value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("id");
        JsonSerializer.Serialize(writer, value.Id, options);
        writer.WriteString("role", value.Role switch
        {
            AIChatEntryRole.User => "user",
            AIChatEntryRole.Assistant => "assistant",
            _ => "tool",
        });
        writer.WriteString("text", value.Text);
        WriteIfPresent(writer, "modelText", value.ModelText);
        WriteIfPresent(writer, "hiddenContext", value.HiddenContext);
        WriteIfPresent(writer, "ignoreDigest", value.IgnoreDigest);
        if (value.References is { } references)
        {
            writer.WritePropertyName("references");
            JsonSerializer.Serialize(writer, references, options);
        }

        if (value.ToolCall is { } call)
        {
            writer.WritePropertyName("toolCall");
            JsonSerializer.Serialize(writer, call, options);
        }

        WriteIfPresent(writer, "toolOutput", value.ToolOutput);
        writer.WriteBoolean("isError", value.IsError);
        if (value.SettingState is { } state)
        {
            writer.WriteString("settingState", state switch
            {
                AIChatSettingState.Proposed => "proposed",
                AIChatSettingState.Applied => "applied",
                AIChatSettingState.Cancelled => "cancelled",
                _ => "shown",
            });
        }

        if (value.ContextBudget is { } budget)
            writer.WriteNumber("contextBudget", budget);
        writer.WriteEndObject();
    }

    private static void WriteIfPresent(Utf8JsonWriter writer, string key, string? value)
    {
        if (value is not null)
            writer.WriteString(key, value);
    }
}

/// <summary>Reads and writes an <see cref="AIConversation"/> as the Mac does: <c>id</c>, <c>version</c>, <c>title</c>,
/// <c>updatedAt</c>, <c>entries</c>. A missing version reads as <see cref="AIConversation.CurrentVersion"/>, a missing
/// title is made from the entries, and an entry that does not decode is dropped; a missing or wrong id, date or entry
/// list throws, so the caller drops that one chat.</summary>
internal sealed class AIConversationJsonConverter : JsonConverter<AIConversation>
{
    public override AIConversation Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Decode(JsonElement.ParseValue(ref reader), options);

    internal static AIConversation Decode(JsonElement json, JsonSerializerOptions options)
    {
        if (json.ValueKind != JsonValueKind.Object)
            throw new JsonException("A chat is an object.");
        var id = SwiftJsonFields.RequiredValue<Guid>(json, "id", options);
        var version = SwiftJsonFields.Present(json, "version") is { } number
            ? number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var value)
                ? value
                : throw new JsonException("A chat's version is not an Int.")
            : AIConversation.CurrentVersion;
        var updatedAt = SwiftJsonFields.RequiredValue<DateTimeOffset>(json, "updatedAt", options);
        if (SwiftJsonFields.Present(json, "entries") is not { ValueKind: JsonValueKind.Array } list)
            throw new JsonException("A chat's entries are not an Array.");
        var entries = SwiftJsonFields.Lenient(list, item => AIChatEntryJsonConverter.Decode(item, options));
        var title = SwiftJsonFields.OptionalString(json, "title") ?? AIConversation.TitleOf(entries);
        return new AIConversation(entries, updatedAt, id) { Version = version, Title = title };
    }

    public override void Write(Utf8JsonWriter writer, AIConversation value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("id");
        JsonSerializer.Serialize(writer, value.Id, options);
        writer.WriteNumber("version", value.Version);
        writer.WriteString("title", value.Title);
        writer.WritePropertyName("updatedAt");
        JsonSerializer.Serialize(writer, value.UpdatedAt, options);
        writer.WritePropertyName("entries");
        writer.WriteStartArray();
        foreach (var entry in value.Entries)
            JsonSerializer.Serialize(writer, entry, options);
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}

/// <summary>Swift's keyed decoding rules on a <see cref="JsonElement"/> object, for the chat converters.</summary>
internal static class SwiftJsonFields
{
    /// <summary>The value at <paramref name="key"/>; null when it is missing or JSON null (Swift's
    /// <c>decodeIfPresent</c> reads both as nil).</summary>
    public static JsonElement? Present(JsonElement json, string key) =>
        json.TryGetProperty(key, out var field) && field.ValueKind != JsonValueKind.Null ? field : null;

    public static string RequiredString(JsonElement json, string key) =>
        Present(json, key) is { ValueKind: JsonValueKind.String } field
            ? field.GetString()!
            : throw new JsonException($"The {key} is missing or not a String.");

    /// <summary><c>decodeIfPresent(String.self)</c>: null when absent, the text when a string, else an error.</summary>
    public static string? OptionalString(JsonElement json, string key) =>
        Present(json, key) is not { } field ? null
        : field.ValueKind == JsonValueKind.String ? field.GetString()!
        : throw new JsonException($"The {key} is not a String.");

    /// <summary><c>try? decodeIfPresent(String.self)</c>: null when absent or not a string.</summary>
    public static string? TryOptionalString(JsonElement json, string key)
    {
        try
        {
            return Present(json, key) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static T RequiredValue<T>(JsonElement json, string key, JsonSerializerOptions options)
        where T : struct =>
        Present(json, key) is { } field
            ? field.Deserialize<T>(options)
            : throw new JsonException($"The {key} is missing.");

    /// <summary><c>try? decodeIfPresent(T.self)</c>: null when absent or when it does not decode.</summary>
    public static T? TryDecode<T>(JsonElement json, string key, JsonSerializerOptions options)
        where T : class
    {
        if (Present(json, key) is not { } field)
            return null;
        try
        {
            return field.Deserialize<T>(options);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The elements of <paramref name="array"/> that <paramref name="decode"/> reads; one that throws is
    /// skipped (the Mac's <c>Lenient</c> wrapper).</summary>
    public static List<T> Lenient<T>(JsonElement array, Func<JsonElement, T> decode)
    {
        var items = new List<T>();
        foreach (var item in array.EnumerateArray())
        {
            try
            {
                items.Add(decode(item));
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
            {
            }
        }

        return items;
    }
}

// MARK: - Store

/// <summary>The saved chats of one repo, in one JSON file (the app passes its path, under the user's state root). Newest
/// first, at most <see cref="Limit"/>.</summary>
public sealed class AIConversationStore(string path)
{
    public const int Limit = 100;

    public string Path { get; } = path;

    /// <summary>Windows: the largest file read and written, in bytes (<see cref="AIConversationFiles.FileSizeLimit"/>;
    /// tests lower it).</summary>
    internal long SizeLimit { get; init; } = AIConversationFiles.FileSizeLimit;

    /// <summary>The saved chats, newest first; empty only when the file does not exist. Throws when it cannot be read or
    /// decoded, or (Windows) is larger than 64 MiB.</summary>
    public Task<IReadOnlyList<AIConversation>> LoadAsync(CancellationToken ct = default) =>
        AIConversationFiles.LoadAsync(Path, SizeLimit, ct);

    /// <summary>Re-reads the file, replaces the chat with <paramref name="conversation"/>'s id (or adds it), keeps the
    /// <see cref="Limit"/> newest (Windows: and only as many as fit in 64 MiB) and writes the file. Returns the saved
    /// list, newest first.</summary>
    public Task<IReadOnlyList<AIConversation>> UpsertAsync(AIConversation conversation, CancellationToken ct = default) =>
        AIConversationFiles.UpdateAsync(Path, conversation.Id, SizeLimit, conversations =>
        {
            conversations.RemoveAll(each => each.Id == conversation.Id);
            conversations.Add(conversation);
        }, ct);

    /// <summary>Re-reads the file, removes the chat with <paramref name="id"/> and writes the file. Returns the saved list,
    /// newest first.</summary>
    public Task<IReadOnlyList<AIConversation>> DeleteAsync(Guid id, CancellationToken ct = default) =>
        AIConversationFiles.UpdateAsync(
            Path, null, SizeLimit, conversations => conversations.RemoveAll(each => each.Id == id), ct);
}

/// <summary>Every chat file's reads and writes, one at a time (the Mac's one actor for all files), on the thread
/// pool.</summary>
internal static class AIConversationFiles
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static Task<IReadOnlyList<AIConversation>> LoadAsync(string path, long limit, CancellationToken ct) =>
        Locked(() => (IReadOnlyList<AIConversation>)Load(path, limit), ct);

    public static Task<IReadOnlyList<AIConversation>> UpdateAsync(
        string path, Guid? saved, long limit, Action<List<AIConversation>> change, CancellationToken ct) =>
        Locked(() => Update(path, saved, limit, change), ct);

    private static async Task<T> Locked<T>(Func<T> body, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(body, ct).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Windows: the largest chats file read and written, in bytes. A larger one is unreadable (moved aside by
    /// the next save, like a file that does not decode), so a stray or planted file can never make a load run out of
    /// memory, and a save keeps its file under it (<see cref="FitToLimit"/>). The Mac reads and writes any size.</summary>
    internal const long FileSizeLimit = 64L * 1024 * 1024;

    private static List<AIConversation> Load(string path, long limit)
    {
        byte[] data;
        try
        {
            data = ReadCapped(path, limit);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }

        using var document = JsonDocument.Parse(data);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException("The chats file is not a JSON array.");
        var conversations = SwiftJsonFields.Lenient(
            document.RootElement, item => AIConversationJsonConverter.Decode(item, SwiftJson.Options));
        // Nothing decodable in a non-empty file is a format this build does not read, not an empty list.
        if (conversations.Count == 0 && document.RootElement.GetArrayLength() > 0)
            throw new InvalidDataException("The chats file holds no chat this build can read.");
        return [.. conversations.OrderByDescending(conversation => conversation.UpdatedAt)];
    }

    /// <summary>Windows: the bytes of <paramref name="path"/>, its size checked on the handle it is read from (so a link
    /// is measured at its target and a file that grows after the check is never read past it); throws
    /// <see cref="InvalidDataException"/> past <paramref name="limit"/>, the handle closed first, and
    /// <see cref="IOException"/> (a passing state, never moved aside) when it grew while read.</summary>
    private static byte[] ReadCapped(string path, long limit)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > limit)
            throw new InvalidDataException("The chats file is larger than this build reads.");
        var data = new byte[stream.Length];
        var used = 0;
        int read;
        while (used < data.Length && (read = stream.Read(data, used, data.Length - used)) > 0)
            used += read;
        // Grown since the check: one more byte means it is over what was measured.
        if (used == data.Length && stream.ReadByte() >= 0)
            throw new IOException("The chats file grew while it was read.");
        return used == data.Length ? data : data[..used];
    }

    /// <summary>Re-reads <paramref name="path"/> (an undecodable or, Windows, oversized file is moved aside first, then
    /// counts as empty), applies <paramref name="change"/>, keeps the <see cref="AIConversationStore.Limit"/> newest
    /// (Windows: then <see cref="FitToLimit"/>, <paramref name="saved"/> being the chat saved, null on a delete) and writes
    /// the file. Windows: a file that could not be opened or read (a sharing violation while a scanner holds it, a denied
    /// ACL) throws instead of being moved aside, so a good file is never set aside for a passing lock.</summary>
    private static IReadOnlyList<AIConversation> Update(
        string path, Guid? saved, long limit, Action<List<AIConversation>> change)
    {
        List<AIConversation> conversations;
        try
        {
            conversations = Load(path, limit);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            MoveAside(path, error);
            conversations = [];
        }

        change(conversations);
        List<AIConversation> kept =
        [
            .. conversations.OrderByDescending(conversation => conversation.UpdatedAt).Take(AIConversationStore.Limit),
        ];
        var data = SwiftJson.Serialize(kept, SwiftJsonFormatting.None);
        if (data.Length > limit)
        {
            FitToLimit(kept, saved, limit);
            data = SwiftJson.Serialize(kept, SwiftJsonFormatting.None);
        }

        // Windows: FitToLimit measures the compact array exactly; only a saved chat whose fields alone pass the limit (a
        // planted ~64 MiB title) can still be over it. Then nothing is written, so the file on disk stays readable.
        if (data.Length > limit)
            throw new InvalidDataException("The chat is too large to save.");
        // Written atomically (a temp file in the same folder, then a rename over it), mode 600 off Windows: chats hold
        // repository content. The folder is created if missing.
        AtomicFile.Write(path, data);
        return kept;
    }

    /// <summary>Windows: drops the oldest chats of <paramref name="kept"/> (newest first), never
    /// <paramref name="saved"/>, until the compact JSON array is at most <paramref name="limit"/> bytes, so this build
    /// never writes a file its own <see cref="Load"/> refuses; when the saved chat alone is still over, it loses its oldest
    /// entries (its newest kept, none when its newest alone is over). The Mac writes any size. Each chat and entry is
    /// serialized once: a compact array is <c>[</c>, its items joined by <c>,</c>, then <c>]</c>.</summary>
    private static void FitToLimit(List<AIConversation> kept, Guid? saved, long limit)
    {
        var sizes = kept.Select(conversation => (long)SwiftJson.Serialize(conversation, SwiftJsonFormatting.None).Length)
            .ToList();
        long Total() => ArraySize(sizes);
        for (var index = kept.Count - 1; index >= 0 && Total() > limit; index--)
        {
            if (kept[index].Id == saved)
                continue;
            kept.RemoveAt(index);
            sizes.RemoveAt(index);
        }

        if (Total() <= limit || kept.Count != 1)
            return;
        var chat = kept[0];
        var bare = SwiftJson.Serialize(chat with { Entries = [] }, SwiftJsonFormatting.None).Length;
        var entrySizes = chat.Entries
            .Select(entry => (long)SwiftJson.Serialize(entry, SwiftJsonFormatting.None).Length).ToList();
        // The file is "[" chat "]", and the chat is the bare chat with its "[]" replaced by the entries' array, so the
        // file is the bare chat's bytes plus that array's (2 + the entries + their commas).
        var first = 0;
        var rest = entrySizes.Sum();
        while (first < entrySizes.Count && bare + 2 + rest + (entrySizes.Count - first - 1) > limit)
            rest -= entrySizes[first++];
        kept[0] = chat with { Entries = [.. chat.Entries.Skip(first)] };
    }

    /// <summary>The bytes of a compact JSON array of items of <paramref name="sizes"/> bytes.</summary>
    private static long ArraySize(List<long> sizes) => 2 + sizes.Sum() + Math.Max(0, sizes.Count - 1);

    /// <summary>Renames an unreadable file to <c>&lt;name&gt;.unreadable-&lt;milliseconds&gt;</c>; never replaces a file
    /// already there.</summary>
    private static void MoveAside(string path, Exception error)
    {
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var aside = path + ".unreadable-" + stamp;
        File.Move(path, aside, overwrite: false);
        Debug.WriteLine($"Chats file could not be read ({error.GetType().Name}), moved to {System.IO.Path.GetFileName(aside)}");
    }
}

// MARK: - History

/// <summary>The messages sent for a chat's next turn.</summary>
public static class AIChatHistory
{
    public const int EntryLimit = 20;

    public const string OmittedContext = "(earlier context omitted)";

    /// <summary>What the model gets for a saved git tool entry, before its call and output in data blocks.</summary>
    public const string ToolRunSentence = "Earlier in this chat a read-only git tool was run.";

    /// <summary>What the model gets for a saved settings tool entry (by <see cref="AIChatEntry.SettingState"/>), before
    /// its call and output.</summary>
    public const string SettingProposedSentence =
        "A settings change was proposed to the user as a card; they have not answered yet.";

    public const string SettingAppliedSentence = "A settings change was proposed and the user applied it.";

    public const string SettingCancelledSentence = "A settings change was proposed and the user cancelled it.";

    public const string SettingShownSentence = "A setting's location was shown to the user.";

    /// <summary>A <c>get_settings</c> entry's sentence (it lists rows; no card has a state).</summary>
    public const string SettingsListedSentence = "Earlier in this chat Histq's settings were listed.";

    internal const string RestOmitted = "(rest of the context omitted)";

    internal const string BlockCutNote = "[Histq: the rest of this data was left out to fit the size budget]\n";

    /// <summary>The settings tools' results a saved entry's output may replay as.</summary>
    private static readonly HashSet<string> SettingFixedResults = new(StringComparer.Ordinal)
    {
        AISettingsTools.Proposed, AISettingsTools.AlreadySet, AISettingsTools.LockedResult, AISettingsTools.Shown,
    };

    /// <summary>The request budget for <paramref name="entries"/> in UTF-8 bytes: the largest
    /// <see cref="AIChatEntry.ContextBudget"/> (each clamped to <see cref="AIPrompts.CatchUpCeiling"/>, so a hand-edited
    /// file can't raise it further) plus <c>2 * DiffBudget</c> when an entry has one, else <c>4 * DiffBudget</c>. Never
    /// below <c>4 * DiffBudget</c>, so a small catch-up never leaves less room than an ordinary chat.</summary>
    public static int Budget(IReadOnlyList<AIChatEntry> entries)
    {
        const int normal = 4 * AIPrompts.DiffBudget;
        var budgets = entries.Where(entry => entry.ContextBudget is not null)
            .Select(entry => Math.Min(entry.ContextBudget!.Value, AIPrompts.CatchUpCeiling)).ToList();
        return budgets.Count == 0 ? normal : Math.Max(normal, budgets.Max() + 2 * AIPrompts.DiffBudget);
    }

    /// <summary>
    /// The model's view of <paramref name="entries"/>: the last <see cref="EntryLimit"/> that count (errors, empty entries
    /// and a leading assistant message are skipped). A user or tool entry becomes a user message of its hidden context,
    /// then <c>ModelText ?? Text</c> (Windows: cut to <see cref="BodyLimit"/>, but for the newest user entry, the message
    /// being sent, whole as on the Mac); a tool entry with a call becomes
    /// <see cref="ToolRunSentence"/> (a settings call: its state sentence), then its call (name and arguments) and output
    /// as data blocks, which count as its hidden context.
    /// A hidden context whose digest is not <paramref name="ignoreDigest"/> (the worktree's current <c>.aiignore</c>,
    /// null when it could not be read) is replaced by <see cref="OmittedContext"/>, so a context filtered with older rules
    /// is never sent again; a settings call's blocks hold no repository content and are exempt (its output is replayed
    /// only when it is one of <see cref="AISettingsTools"/>' fixed results, a <c>get_settings</c> output never).
    /// <paramref name="budget"/> is in UTF-8 bytes: past it, the oldest hidden contexts are replaced by
    /// <see cref="OmittedContext"/> (those of entries with a context budget last), and when the newest message is still
    /// over it, its own context is cut (whole data blocks first, then one block's text, the block still closed). Adjacent
    /// messages with the same role are then merged, so the list alternates and starts and ends with a user message.
    /// </summary>
    public static IReadOnlyList<AIChatMessage> Messages(
        IReadOnlyList<AIChatEntry> entries, int budget, string? ignoreDigest)
    {
        var newestUser = -1;
        for (var index = entries.Count - 1; index >= 0 && newestUser < 0; index--)
        {
            if (entries[index] is { Role: AIChatEntryRole.User, IsError: false })
                newestUser = index;
        }

        var turns = entries.Select((entry, index) => TurnFor(entry, ignoreDigest, capBody: index != newestUser))
            .OfType<Turn>().TakeLast(EntryLimit).ToList();
        while (turns.Count > 0 && turns[0].Role == AIChatRole.Assistant)
            turns.RemoveAt(0);
        while (turns.Count > 0 && turns[^1].Role == AIChatRole.Assistant)
            turns.RemoveAt(turns.Count - 1);
        Fit(turns, budget);

        var messages = new List<AIChatMessage>();
        foreach (var turn in turns)
        {
            if (messages.Count > 0 && messages[^1].Role == turn.Role)
                messages[^1] = new AIChatMessage(turn.Role, messages[^1].Text + "\n\n" + turn.Text);
            else
                messages.Add(new AIChatMessage(turn.Role, turn.Text));
        }

        return messages;
    }

    private sealed class Turn(AIChatRole role, string? context, string body, bool contextLast = false,
        bool keepsContext = false)
    {
        public AIChatRole Role { get; } = role;

        public string? Context { get; set; } = context;

        public string Body { get; } = body;

        /// <summary>The body comes first (a tool entry's sentence before its blocks).</summary>
        public bool ContextLast { get; } = contextLast;

        /// <summary>From an entry with a context budget: <see cref="Fit"/> omits every other context first.</summary>
        public bool KeepsContext { get; } = keepsContext;

        public string Text
        {
            get
            {
                if (string.IsNullOrEmpty(Context))
                    return Body;
                if (ContextLast)
                    return Body + "\n\n" + Context;
                return Context + (Context.EndsWith('\n') ? "\n" : "\n\n") + Body;
            }
        }
    }

    // Replaying the saved model text, text and hidden context as plain turns is Mac parity: the chat file lives in the
    // user's own state root, written by one process per state root. A future chat import must clear `ignoreDigest`,
    // `hiddenContext` and `modelText` of every imported entry, so nothing from another file replays as the app's own.
    private static Turn? TurnFor(AIChatEntry entry, string? ignoreDigest, bool capBody)
    {
        if (entry.IsError)
            return null;
        var body = capBody ? CapBody(entry.ModelText ?? entry.Text) : entry.ModelText ?? entry.Text;
        if (entry.Role == AIChatEntryRole.Assistant)
            return AIPrompts.IsBlank(body) ? null : new Turn(AIChatRole.Assistant, null, body);
        // Saved tool calls and outputs replay as user text (never as native tool blocks, never re-run).
        var call = entry.Role == AIChatEntryRole.Tool ? entry.ToolCall : null;
        var context = call is not null ? ToolContext(call, entry.ToolOutput ?? "") : entry.HiddenContext;
        if (call is null && AIPrompts.IsBlank(body) && AIPrompts.IsBlank(context ?? ""))
            return null;
        if (call is not null && AISettingsTools.IsSettingsTool(call.Name))
        {
            // No repository content: replayed whatever the digest. The saved output is untrusted, so only a fixed result
            // replays (never a `get_settings` list, which the sentence stands for).
            var output = entry.ToolOutput is { } saved && SettingFixedResults.Contains(saved) ? saved : null;
            return new Turn(
                AIChatRole.User, ToolContext(call, call.Name == "get_settings" ? null : output),
                SettingSentence(entry.SettingState, call.Name), contextLast: true);
        }

        // Two nulls never match: an unknown digest or an unreadable `.aiignore` omits the context.
        if (context is not null && !AIPrompts.IsBlank(context)
                                && (ignoreDigest is null
                                    || !string.Equals(entry.IgnoreDigest, ignoreDigest, StringComparison.Ordinal)))
        {
            context = OmittedContext;
        }

        return new Turn(
            AIChatRole.User, context, call is null ? body : ToolRunSentence, contextLast: call is not null,
            keepsContext: entry.ContextBudget is not null);
    }

    /// <summary>A settings entry's sentence: <c>get_settings</c> is always listed; otherwise its state, and with no state
    /// (an older or unset entry) a <c>propose_setting_change</c> counts as proposed, anything else as shown.</summary>
    private static string SettingSentence(AIChatSettingState? state, string name)
    {
        if (name == "get_settings")
            return SettingsListedSentence;
        return (state ?? (name == "propose_setting_change" ? AIChatSettingState.Proposed : AIChatSettingState.Shown))
            switch
            {
                AIChatSettingState.Proposed => SettingProposedSentence,
                AIChatSettingState.Applied => SettingAppliedSentence,
                AIChatSettingState.Cancelled => SettingCancelledSentence,
                _ => SettingShownSentence,
            };
    }

    /// <summary>Windows: the UTF-8 bytes one replayed message body keeps (<see cref="Fit"/> cuts only contexts); the
    /// newest user entry's body (the message being sent) is never cut. The Mac replays every body whole.</summary>
    internal const int BodyLimit = 64 * 1024;

    /// <summary><paramref name="body"/> cut to <see cref="BodyLimit"/> bytes (at a line end when it has one) with
    /// <see cref="BlockCutNote"/> after it; unchanged when it fits.</summary>
    private static string CapBody(string body)
    {
        if (AIPrompts.Utf8(body) <= BodyLimit)
            return body;
        var kept = Prefix(body, BodyLimit - AIPrompts.Utf8(BlockCutNote) - 1);
        if (kept.Length > 0 && !kept.EndsWith('\n'))
            kept += "\n";
        return kept + BlockCutNote[..^1];
    }

    /// <summary>A saved call's name and model-chosen arguments (one JSON object, as the text-tool protocol writes it) and
    /// its output (null: no output block), as data blocks: nothing the model chose sits outside a block.</summary>
    private static string ToolContext(AIToolCall call, string? output)
    {
        var arguments = AISSEParser.CanonicalJson(call.InputJSON) ?? "{}";
        var json = AISSEParser.CanonicalJson(
            "{\"tool\":" + JsonSerializer.Serialize(call.Name) + ",\"arguments\":" + arguments + "}") ?? "{}";
        List<AIDataBlock> blocks = [new(AIDataLabel.ToolArguments, json)];
        if (output is not null)
            blocks.Add(new AIDataBlock(AIDataLabel.ToolOutput, output));
        return AIPrompts.DataBlocks(blocks);
    }

    /// <summary>The bytes <paramref name="turns"/> take once merged (a two-byte separator counted between every pair,
    /// which is never less).</summary>
    private static int Size(List<Turn> turns) =>
        turns.Sum(turn => AIPrompts.Utf8(turn.Text)) + 2 * Math.Max(0, turns.Count - 1);

    private static void Fit(List<Turn> turns, int budget)
    {
        var total = Size(turns);
        if (total <= budget || turns.Count == 0)
            return;
        var newest = turns.Count - 1;
        // Every other context first (oldest first), then those of entries with a context budget.
        foreach (var keeps in new[] { false, true })
        {
            for (var index = 0; index < turns.Count; index++)
            {
                if (index == newest || turns[index].KeepsContext != keeps || total <= budget)
                    continue;
                if (turns[index].Context is not { Length: > 0 } context || context == OmittedContext)
                    continue;
                var before = AIPrompts.Utf8(turns[index].Text);
                turns[index].Context = OmittedContext;
                total += AIPrompts.Utf8(turns[index].Text) - before;
            }
        }

        if (total <= budget || turns[newest].Context is not { Length: > 0 } last)
            return;
        // The room left for the newest context, its separator before the body taken off.
        var room = budget - (total - AIPrompts.Utf8(turns[newest].Text)) - AIPrompts.Utf8(turns[newest].Body) - 2;
        var cut = Cut(last, room);
        turns[newest].Context = cut.Length == 0 ? null : cut;
    }

    // MARK: Cutting a context

    /// <summary>A piece of a context: text, or a closed data block.</summary>
    private abstract record Part
    {
        private Part()
        {
        }

        public sealed record Text(string Value) : Part;

        /// <summary>The app line naming the token and the BEGIN line; the data; the END line.</summary>
        public sealed record Block(string Header, string Inner, string End) : Part;

        public string Rendered => this switch
        {
            Text text => text.Value,
            Block block => block.Header + block.Inner + block.End,
            _ => "",
        };
    }

    /// <summary><paramref name="context"/> cut to at most <paramref name="limit"/> UTF-8 bytes: its parts in order while
    /// they fit whole; then the first data block that does not fit keeps the start of its text (at a line end when there
    /// is one) and a note, and its END line; then a closing note. Text outside a closed block is kept whole or not at
    /// all, so the result never opens a block it does not close.</summary>
    internal static string Cut(string context, int limit)
    {
        if (AIPrompts.Utf8(context) <= limit)
            return context;
        // One byte more for the line end the kept text may need before the closing note.
        var budget = limit - AIPrompts.Utf8(RestOmitted) - 1;
        if (budget < 0)
            return "";
        var output = new StringBuilder();
        var used = 0;
        foreach (var part in Parts(context))
        {
            var whole = part.Rendered;
            var size = AIPrompts.Utf8(whole);
            if (used + size <= budget)
            {
                output.Append(whole);
                used += size;
                continue;
            }

            if (part is Part.Block block)
            {
                // One byte more for the line end the cut text may need before the note.
                var room = budget - used - AIPrompts.Utf8(block.Header) - AIPrompts.Utf8(block.End)
                           - AIPrompts.Utf8(BlockCutNote) - 1;
                if (room > 0)
                {
                    var kept = Prefix(block.Inner, room);
                    if (kept.Length > 0 && !kept.EndsWith('\n'))
                        kept += "\n";
                    output.Append(block.Header).Append(kept).Append(BlockCutNote).Append(block.End);
                }
            }

            break;
        }

        if (output.Length > 0 && output[^1] != '\n')
            output.Append('\n');
        return output.Append(RestOmitted).ToString();
    }

    /// <summary>The start of <paramref name="text"/> in at most <paramref name="bytes"/> UTF-8 bytes, cut after its last
    /// line end when it has one.</summary>
    internal static string Prefix(string text, int bytes)
    {
        var used = 0;
        var end = 0;
        while (end < text.Length)
        {
            var length = System.Globalization.StringInfo.GetNextTextElementLength(text, end);
            var size = Encoding.UTF8.GetByteCount(text.AsSpan(end, length));
            if (used + size > bytes)
                break;
            used += size;
            end += length;
        }

        var newline = text.AsSpan(0, end).LastIndexOf('\n');
        return newline >= 0 ? text[..(newline + 1)] : text[..end];
    }

    /// <summary><paramref name="context"/> split into text and closed data blocks. A block starts at a
    /// "BEGIN DATA &lt;token&gt;" line and ends at the first line that is exactly "END DATA &lt;token&gt;" with the same
    /// token, so a forged line inside the data changes nothing; the app line right before the BEGIN line that names the
    /// token belongs to the block. A BEGIN line with no matching END stays text.</summary>
    private static List<Part> Parts(string context)
    {
        var lines = AIPrompts.LinesKeepingBreaks(context);
        var parts = new List<Part>();
        var pending = new List<string>();
        var index = 0;
        while (index < lines.Count)
        {
            var line = Content(lines[index]);
            var endIndex = -1;
            string token = "";
            if (line.StartsWith("BEGIN DATA ", StringComparison.Ordinal))
            {
                token = line["BEGIN DATA ".Length..];
                if (token.Length > 0)
                {
                    var end = "END DATA " + token;
                    endIndex = lines.FindIndex(index + 1, candidate => string.Equals(Content(candidate), end,
                        StringComparison.Ordinal));
                }
            }

            if (endIndex < 0)
            {
                pending.Add(lines[index]);
                index++;
                continue;
            }

            var header = "";
            if (pending.Count > 0 && pending[^1].Contains("BEGIN DATA " + token, StringComparison.Ordinal))
            {
                header = pending[^1];
                pending.RemoveAt(pending.Count - 1);
            }

            if (pending.Count > 0)
                parts.Add(new Part.Text(string.Concat(pending)));
            pending.Clear();
            header += lines[index];
            parts.Add(new Part.Block(
                header, string.Concat(lines.Skip(index + 1).Take(endIndex - index - 1)), lines[endIndex]));
            index = endIndex + 1;
        }

        if (pending.Count > 0)
            parts.Add(new Part.Text(string.Concat(pending)));
        return parts;
    }

    /// <summary>A line without its line end ("\n" or "\r\n").</summary>
    private static string Content(string line)
    {
        if (!line.EndsWith('\n'))
            return line;
        return line.EndsWith("\r\n", StringComparison.Ordinal) ? line[..^2] : line[..^1];
    }
}
