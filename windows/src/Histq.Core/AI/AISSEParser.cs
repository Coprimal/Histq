// Incremental Server-Sent Events parser for the chat-completions and Anthropic Messages streams (ported from Dblore's
// `AISSEParser`, without the Responses wire and native Gemini). It takes the raw bytes as they arrive, so an event split
// across network chunks, a CRLF split between two chunks and a UTF-8 character split in the middle are all reassembled
// here, where tests can reach them without a network. Tool calls are model output: untrusted data, checked here
// (offered name, JSON object arguments, size caps) before they leave the parser. Ported from AISSEParser.swift at
// ee39bcc.
//
// How the Swift code maps: the mutating struct is a class (one per stream); `throws(AIStreamError)` throws the
// AIStreamError exception; `[String: Any]` casts are JsonElement kind checks, so a null is never a string or a number,
// and `as? Int` is a JSON number that is a whole Int64. The canonical tool input is written here with sorted keys (Swift
// scalar order), the last of a repeated key kept and no `/` escaped, as JSONSerialization with `.sortedKeys` and
// `.withoutEscapingSlashes` does; a number keeps its written form (Swift rewrites `1.0` as `1`), a character above
// U+FFFF is a \uXXXX surrogate pair (Swift writes it raw), and a non-finite number (`-1e999`) is refused as on the Mac.
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Histq.Core;

/// <summary>What one parsed event yields: Swift's <c>AIStreamDelta</c> enum.</summary>
public abstract record AIStreamDelta
{
    private AIStreamDelta()
    {
    }

    /// <summary>A piece of the model's answer text.</summary>
    public sealed record Text(string Value) : AIStreamDelta;

    /// <summary>A complete, validated tool call (offered tool, JSON object arguments within the caps).</summary>
    public sealed record ToolCall(AIToolCall Call) : AIStreamDelta;

    /// <summary>Why the model ended its turn; at most one per stream.</summary>
    public sealed record Stop(AIStopReason Reason) : AIStreamDelta;

    /// <summary>The provider ended the stream (<c>data: [DONE]</c> or Anthropic's <c>message_stop</c>).</summary>
    public sealed record Done : AIStreamDelta;
}

/// <summary>The cases of <see cref="AIStreamError"/>.</summary>
public enum AIStreamErrorKind
{
    /// <summary>An error event the provider sent in the stream; the text is the provider's message.</summary>
    Provider,

    /// <summary>One line went past <see cref="AISSEParser.MaxLineBytes"/> without a line break, or (Windows) one event's
    /// data past <see cref="AISSEParser.MaxEventBytes"/> without a blank line.</summary>
    LineTooLong,

    /// <summary>A tool call that is refused (not offered, malformed, over a cap or cut off); the text never holds model
    /// or repository text.</summary>
    InvalidToolCall,
}

/// <summary>A stream the parser refused. Equal when the kind and text are; <see cref="Exception.Message"/> is the Mac's
/// description. The provider's text is not scrubbed here: the client scrubs it before it shows it.</summary>
public sealed class AIStreamError : Exception, IEquatable<AIStreamError>
{
    private AIStreamError(AIStreamErrorKind kind, string text)
        : base(text)
    {
        Kind = kind;
        Text = text;
    }

    public AIStreamErrorKind Kind { get; }

    public string Text { get; }

    public static AIStreamError Provider(string message) => new(AIStreamErrorKind.Provider, message);

    public static AIStreamError LineTooLong() =>
        new(AIStreamErrorKind.LineTooLong, "The provider sent an oversized stream line.");

    public static AIStreamError InvalidToolCall(string message) => new(AIStreamErrorKind.InvalidToolCall, message);

    public bool Equals(AIStreamError? other) =>
        other is not null && Kind == other.Kind && string.Equals(Text, other.Text, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as AIStreamError);

    public override int GetHashCode() => HashCode.Combine(Kind, StringComparer.Ordinal.GetHashCode(Text));

    public override string ToString() => $"AIStreamError.{Kind}: {Message}";
}

/// <summary>
/// Feed the response bytes with <see cref="Consume"/> and call <see cref="Finish"/> at the end of the body. Lines end
/// with LF, CRLF or a lone CR (the SSE spec allows all three); a blank line dispatches the buffered event; <c>:</c> lines
/// are comments (keepalives) and are skipped.
///
/// Without tool names the parser reads text only (tool calls are ignored, as <c>AIChatClient.Stream</c> wants). With a
/// set (maybe empty) it also assembles tool calls to those names: Anthropic <c>content_block_start</c> (tool_use) →
/// <c>input_json_delta</c> pieces → <c>content_block_stop</c>; chat-completions <c>delta.tool_calls</c> fragments joined
/// by <c>index</c> and completed at <c>finish_reason</c>. It then also ends a terminated stream (<c>[DONE]</c>,
/// <c>message_stop</c>) with exactly one stop: the provider's reason, or end-turn when none arrived. A body that ends
/// without a terminator yields no synthesized stop. Throws <see cref="AIStreamError"/>.
/// </summary>
public sealed class AISSEParser
{
    /// <summary>The longest line buffered. A real event line is a few KB; this bounds the memory a broken or hostile
    /// server can make the client hold by never sending a line break.</summary>
    public const int MaxLineBytes = 1 << 20;

    /// <summary>The most data one event buffers before its blank line: its data lines' UTF-8 bytes plus one per line,
    /// so empty lines count too. Windows: the Mac has no such cap (only the line one), so a server that never sends a
    /// blank line could make it hold every data line; here that event is refused as an oversized line.</summary>
    public const int MaxEventBytes = 1 << 20;

    /// <summary>Max bytes of one tool call's streamed arguments.</summary>
    public const int MaxToolInputBytes = 64 * 1024;

    /// <summary>Max tool calls assembled at once.</summary>
    public const int MaxPendingToolCalls = 32;

    /// <summary>Max bytes of one tool call id.</summary>
    public const int MaxToolIdBytes = 256;

    private static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    private readonly AIWire _wire;

    /// <summary>The offered tool names; null reads text only.</summary>
    private readonly IReadOnlySet<string>? _toolNames;

    private readonly MemoryStream _line = new();

    /// <summary>Tool calls being assembled, keyed by Anthropic block index or chat-completions call index.</summary>
    private readonly Dictionary<long, PendingToolCall> _pendingTools = [];

    private readonly List<string> _dataLines = [];

    /// <summary>The bytes of <see cref="_dataLines"/> as <see cref="MaxEventBytes"/> counts them.</summary>
    private int _dataBytes;

    /// <summary>The last byte was a CR, so an LF right after it (maybe in the next chunk) ends no second line.</summary>
    private bool _afterCR;

    private string? _eventName;

    /// <summary>A stop was emitted, so no second one is.</summary>
    private bool _stopped;

    public AISSEParser(AIWire wire, IEnumerable<string>? toolNames = null)
    {
        _wire = wire;
        _toolNames = toolNames is null ? null : new HashSet<string>(toolNames, StringComparer.Ordinal);
    }

    /// <summary>Consumes the next bytes of the body and returns the deltas of every event they complete.</summary>
    public IReadOnlyList<AIStreamDelta> Consume(ReadOnlySpan<byte> chunk)
    {
        var output = new List<AIStreamDelta>();
        foreach (var value in chunk)
        {
            switch (value)
            {
                case 0x0A:
                    if (_afterCR)
                    {
                        _afterCR = false;
                        continue;
                    }

                    output.AddRange(EndLine());
                    break;
                case 0x0D:
                    _afterCR = true;
                    output.AddRange(EndLine());
                    break;
                default:
                    _afterCR = false;
                    if (_line.Length >= MaxLineBytes)
                        throw AIStreamError.LineTooLong();
                    _line.WriteByte(value);
                    break;
            }
        }

        return output;
    }

    /// <summary>The body ended: an unterminated last line and an event without its blank line are still dispatched. A
    /// tool call still being assembled was cut off and is refused.</summary>
    public IReadOnlyList<AIStreamDelta> Finish()
    {
        var output = new List<AIStreamDelta>();
        if (_line.Length > 0)
            output.AddRange(EndLine());
        output.AddRange(Dispatch());
        CheckNoPendingTools();
        return output;
    }

    /// <summary>Decodes the buffered line only once it is whole, so a multi-byte character split across chunks is
    /// intact (an invalid sequence becomes U+FFFD, as Swift's <c>String(decoding:)</c>).</summary>
    private List<AIStreamDelta> EndLine()
    {
        var text = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length);
        _line.SetLength(0);
        return ConsumeLine(text);
    }

    private List<AIStreamDelta> ConsumeLine(string line)
    {
        if (line.Length == 0)
            return Dispatch();
        if (line.StartsWith(':'))
            return [];

        string name;
        var value = "";
        var colon = line.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0)
        {
            name = line[..colon];
            value = line[(colon + 1)..];
            if (value.StartsWith(' '))
                value = value[1..];
        }
        else
        {
            name = line;
        }

        if (name == "event")
            _eventName = value;
        else if (name == "data")
            AppendData(value);
        return [];
    }

    private void AppendData(string value)
    {
        var bytes = Encoding.UTF8.GetByteCount(value) + 1;
        if (_dataBytes + bytes > MaxEventBytes)
            throw AIStreamError.LineTooLong();
        _dataLines.Add(value);
        _dataBytes += bytes;
    }

    private List<AIStreamDelta> Dispatch()
    {
        try
        {
            if (_dataLines.Count == 0)
                return [];
            var data = string.Join("\n", _dataLines);
            if (data.Trim(' ', '\t') == "[DONE]")
                return EndStream();
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(data);
            }
            catch (JsonException)
            {
                return [];
            }

            using (document)
            {
                // JSONSerialization refuses the whole event, so nothing of it is applied.
                if (document.RootElement.ValueKind != JsonValueKind.Object || !IsValidText(document.RootElement))
                    return [];
                return _wire == AIWire.ChatCompletions
                    ? ChatDeltas(document.RootElement)
                    : AnthropicDeltas(document.RootElement);
            }
        }
        finally
        {
            _eventName = null;
            _dataLines.Clear();
            _dataBytes = 0;
        }
    }

    /// <summary>Only the first choice is read. A <c>choices: []</c> chunk (the usage chunk of
    /// <c>stream_options.include_usage</c>) and reasoning deltas yield nothing. Tool call fragments join by
    /// <c>index</c>; a later fragment's absent or null id or name never overwrites the first one. A non-empty
    /// <c>finish_reason</c> completes every pending call, then stops.</summary>
    private List<AIStreamDelta> ChatDeltas(JsonElement json)
    {
        if (ErrorMessage(json) is { } message)
            throw AIStreamError.Provider(message);
        if (AsObjects(Member(json, "choices")) is not [var choice, ..])
            return [];
        var output = new List<AIStreamDelta>();
        var delta = AsObject(Member(choice, "delta"));
        if (AsString(Member(delta, "content")) is { Length: > 0 } content)
            output.Add(new AIStreamDelta.Text(content));
        if (_toolNames is not null)
        {
            var fragments = AsObjects(Member(delta, "tool_calls")) ?? [];
            for (var position = 0; position < fragments.Count; position++)
            {
                var fragment = fragments[position];
                var function = AsObject(Member(fragment, "function"));
                AppendTool(
                    AsInt(Member(fragment, "index")) ?? position, AsString(Member(fragment, "id")),
                    AsString(Member(function, "name")), AsString(Member(function, "arguments")) ?? "");
            }
        }

        if (AsString(Member(choice, "finish_reason")) is { Length: > 0 } reason)
        {
            foreach (var index in _pendingTools.Keys.Order().ToList())
                output.Add(FinishTool(index));
            output.AddRange(StopWith(ChatStopReason(reason)));
        }

        return output;
    }

    /// <summary><c>text_delta</c> pieces are text; a tool_use block is assembled from its <c>input_json_delta</c>
    /// pieces and completed at its <c>content_block_stop</c>; <c>message_delta</c> carries the stop reason. Thinking
    /// deltas, pings and the other block events yield nothing.</summary>
    private List<AIStreamDelta> AnthropicDeltas(JsonElement json)
    {
        switch (AsString(Member(json, "type")) ?? _eventName)
        {
            case "error":
                throw AIStreamError.Provider(ErrorMessage(json) ?? "The provider returned an error.");
            case "message_stop":
                return EndStream();
            case "content_block_start":
            {
                if (_toolNames is null || AsInt(Member(json, "index")) is not { } index
                    || AsObject(Member(json, "content_block")) is not { } block
                    || AsString(Member(block, "type")) != "tool_use")
                {
                    return [];
                }

                if (AsString(Member(block, "id")) is not { } id || AsString(Member(block, "name")) is not { } name)
                    throw AIStreamError.InvalidToolCall("The model sent a tool call without an id or a name.");
                AppendTool(index, id, name, "");
                return [];
            }

            case "content_block_delta":
            {
                if (AsObject(Member(json, "delta")) is not { } delta)
                    return [];
                switch (AsString(Member(delta, "type")))
                {
                    case "text_delta":
                        return AsString(Member(delta, "text")) is { Length: > 0 } text ? [new AIStreamDelta.Text(text)] : [];
                    case "input_json_delta":
                        if (AsInt(Member(json, "index")) is not { } index || !_pendingTools.ContainsKey(index)
                            || AsString(Member(delta, "partial_json")) is not { } piece)
                        {
                            return [];
                        }

                        AppendTool(index, null, null, piece);
                        return [];
                    default:
                        return [];
                }
            }

            case "content_block_stop":
                return AsInt(Member(json, "index")) is { } stopped && _pendingTools.ContainsKey(stopped)
                    ? [FinishTool(stopped)]
                    : [];
            case "message_delta":
                return AsObject(Member(json, "delta")) is { } messageDelta
                       && AsString(Member(messageDelta, "stop_reason")) is { Length: > 0 } reason
                    ? StopWith(AnthropicStopReason(reason))
                    : [];
            default:
                return [];
        }
    }

    /// <summary>Adds one streamed piece to a pending tool call, refusing a call over the count cap, an oversized id, a
    /// name that was not offered or arguments over the cap before they are buffered.</summary>
    private void AppendTool(long index, string? id, string? name, string input)
    {
        if (!_pendingTools.TryGetValue(index, out var call))
        {
            if (_pendingTools.Count >= MaxPendingToolCalls)
                throw AIStreamError.InvalidToolCall("The model sent too many tool calls.");
            call = new PendingToolCall();
        }

        if (id is not null && call.Id is null)
        {
            if (Encoding.UTF8.GetByteCount(id) > MaxToolIdBytes)
                throw AIStreamError.InvalidToolCall("The model sent an oversized tool call id.");
            call.Id = id;
        }

        if (name is not null && call.Name is null)
        {
            if (_toolNames?.Contains(name) != true)
                throw AIStreamError.InvalidToolCall("The model called a tool that was not offered.");
            call.Name = name;
        }

        var bytes = Encoding.UTF8.GetByteCount(input);
        if (call.InputBytes + bytes > MaxToolInputBytes)
            throw AIStreamError.InvalidToolCall("The model sent tool arguments over 64 KiB.");
        call.Input.Append(input);
        call.InputBytes += bytes;
        _pendingTools[index] = call;
    }

    /// <summary>Completes a pending tool call: an id, an offered name and a JSON object (empty means <c>{}</c>).
    /// <see cref="AIToolCall.InputJSON"/> is the parsed object re-serialized with sorted keys, never the raw text, so the
    /// call run and the call sent back are the one validated here.</summary>
    private AIStreamDelta FinishTool(long index)
    {
        _pendingTools.Remove(index, out var call);
        if (call?.Id is not { Length: > 0 } id || call.Name is not { } name)
            throw AIStreamError.InvalidToolCall("The model sent a tool call without an id or a name.");
        var input = call.Input.Length == 0 ? "{}" : call.Input.ToString();
        return CanonicalJson(input) is { } inputJson
            ? new AIStreamDelta.ToolCall(new AIToolCall(id, name, inputJson))
            : throw AIStreamError.InvalidToolCall("The model sent tool arguments that are not a JSON object.");
    }

    /// <summary>The JSON object <paramref name="text"/> re-serialized with sorted keys; null when it is not a JSON
    /// object, holds a lone surrogate escape (see <see cref="IsValidText"/>) or a value JSON cannot encode (a
    /// non-finite number: <c>-1e999</c>).</summary>
    internal static string? CanonicalJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !IsValidText(document.RootElement))
                return null;
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = Encoder }))
            {
                if (!WriteCanonical(writer, document.RootElement))
                    return null;
            }

            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Every string and property name of <paramref name="element"/> reads as text. JsonDocument parses a lone
    /// surrogate escape (<c>"\ud83d"</c>) and only throws when it is read; JSONSerialization refuses the whole text, so
    /// such a document is treated as not JSON.</summary>
    internal static bool IsValidText(JsonElement element)
    {
        try
        {
            ReadAllText(element);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void ReadAllText(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    _ = property.Name;
                    ReadAllText(property.Value);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    ReadAllText(item);
                break;
            case JsonValueKind.String:
                _ = element.GetString();
                break;
        }
    }

    private static bool WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                    members[property.Name] = property.Value;
                writer.WriteStartObject();
                foreach (var key in members.Keys.Order(Comparer<string>.Create(SwiftJson.CompareScalars)))
                {
                    writer.WritePropertyName(key);
                    if (!WriteCanonical(writer, members[key]))
                        return false;
                }

                writer.WriteEndObject();
                return true;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    if (!WriteCanonical(writer, item))
                        return false;
                }

                writer.WriteEndArray();
                return true;
            case JsonValueKind.Number:
                if (!double.TryParse(
                        element.GetRawText(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var number)
                    || !double.IsFinite(number))
                {
                    return false;
                }

                element.WriteTo(writer);
                return true;
            default:
                element.WriteTo(writer);
                return true;
        }
    }

    /// <summary>The first stop of the stream; later ones are dropped.</summary>
    private List<AIStreamDelta> StopWith(AIStopReason reason)
    {
        if (_stopped)
            return [];
        _stopped = true;
        return [new AIStreamDelta.Stop(reason)];
    }

    /// <summary><c>[DONE]</c> or <c>message_stop</c>: a pending tool call was cut off; with tools, a stop when none
    /// arrived yet.</summary>
    private List<AIStreamDelta> EndStream()
    {
        CheckNoPendingTools();
        List<AIStreamDelta> output = _toolNames is null ? [] : StopWith(new AIStopReason.EndTurn());
        output.Add(new AIStreamDelta.Done());
        return output;
    }

    private void CheckNoPendingTools()
    {
        if (_pendingTools.Count > 0)
            throw AIStreamError.InvalidToolCall("The model's tool call was cut off.");
    }

    private static AIStopReason AnthropicStopReason(string reason) => reason switch
    {
        "end_turn" => new AIStopReason.EndTurn(),
        "tool_use" => new AIStopReason.ToolUse(),
        "max_tokens" => new AIStopReason.MaxTokens(),
        _ => new AIStopReason.Other(reason),
    };

    private static AIStopReason ChatStopReason(string reason) => reason switch
    {
        "stop" => new AIStopReason.EndTurn(),
        "tool_calls" => new AIStopReason.ToolUse(),
        "length" => new AIStopReason.MaxTokens(),
        _ => new AIStopReason.Other(reason),
    };

    /// <summary>The whole message: the client scrubs the key from it before shortening it, so a cut never leaves part
    /// of a key behind.</summary>
    private static string? ErrorMessage(JsonElement json)
    {
        var error = Member(json, "error");
        if (AsString(error) is { Length: > 0 } text)
            return text;
        return AsString(Member(AsObject(error), "message"));
    }

    // Swift's `[String: Any]` casts.

    private static JsonElement? Member(JsonElement? json, string name) =>
        json is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var member) ? member : null;

    private static JsonElement? AsObject(JsonElement? json) => json is { ValueKind: JsonValueKind.Object } ? json : null;

    private static string? AsString(JsonElement? json) =>
        json is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static long? AsInt(JsonElement? json) =>
        json is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;

    /// <summary>An array whose every element is an object (Swift's <c>as? [[String: Any]]</c>), else null.</summary>
    private static List<JsonElement>? AsObjects(JsonElement? json)
    {
        if (json is not { ValueKind: JsonValueKind.Array } array)
            return null;
        var items = array.EnumerateArray().ToList();
        return items.All(item => item.ValueKind == JsonValueKind.Object) ? items : null;
    }

    private sealed class PendingToolCall
    {
        public string? Id { get; set; }

        public string? Name { get; set; }

        public StringBuilder Input { get; } = new();

        public int InputBytes { get; set; }
    }
}
