// The streaming chat requests of the two wires (ported from Dblore's `OpenAICompatibleClient` and `AnthropicClient`,
// with native tools), and their model list requests. OpenAI, Gemini (through its OpenAI-compatible endpoint), xAI and
// custom servers speak chat-completions; Anthropic speaks Messages. The key goes in a header only, never in the URL or
// the body. Ported from AIProviderClients.swift at ee39bcc.
//
// Windows: a request is an AIHttpRequest (AIChatClient.cs), which AIHttp sends once per hop. The body is written with
// Utf8JsonWriter in a fixed key order (JSONSerialization's dictionary order is unspecified), compact, with the relaxed
// encoder: most text is written as it is, as Swift writes it, but a character above U+FFFF (an emoji) is a \uXXXX
// surrogate pair, where Swift writes it raw. Both read back the same.
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Histq.Core;

internal static class AIProviderRequests
{
    /// <summary>Required by the Messages API (docs.anthropic.com, verified in Dblore 2026-09).</summary>
    internal const string AnthropicVersion = "2023-06-01";

    /// <summary>The longest a model list request waits.</summary>
    internal static readonly TimeSpan ModelListTimeout = TimeSpan.FromSeconds(15);

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static AIHttpRequest Make(AIChatRequest request, AIProvider provider, Uri baseUrl, string apiKey) =>
        provider.Wire == AIWire.ChatCompletions
            ? ChatCompletions(request, provider, baseUrl, apiKey)
            : AnthropicMessages(request, baseUrl, apiKey);

    /// <summary><c>POST &lt;base&gt;/chat/completions</c> with <c>Authorization: Bearer &lt;key&gt;</c> (no header when
    /// a custom server takes no key).</summary>
    internal static AIHttpRequest ChatCompletions(
        AIChatRequest request, AIProvider provider, Uri baseUrl, string apiKey)
    {
        var headers = new List<KeyValuePair<string, string>>();
        if (apiKey.Length > 0)
            headers.Add(new("Authorization", $"Bearer {apiKey}"));
        var body = Json(writer =>
        {
            writer.WriteString("model", request.Model);
            writer.WriteStartArray("messages");
            if (request.System.Length > 0)
            {
                writer.WriteStartObject();
                writer.WriteString("role", "system");
                writer.WriteString("content", request.System);
                writer.WriteEndObject();
            }

            foreach (var message in request.Messages)
                WriteChatMessages(writer, message);
            writer.WriteEndArray();
            writer.WriteBoolean("stream", true);
            // The hosted providers get no cap: api.openai.com rejects `max_tokens` on o-series and GPT-5+ models, and
            // its replacement, like Gemini's and xAI's output caps, also counts hidden reasoning tokens, so a small cap
            // could be spent on reasoning and return no answer (the model's own limit applies instead). A custom server
            // still gets `max_tokens`, since some local servers default to a very short answer without it.
            if (provider == AIProvider.Custom)
                writer.WriteNumber("max_tokens", request.MaxTokens);
            if (request.Tools.Count > 0)
            {
                writer.WriteStartArray("tools");
                foreach (var tool in request.Tools)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "function");
                    writer.WriteStartObject("function");
                    writer.WriteString("name", tool.Name);
                    writer.WriteString("description", tool.Description);
                    writer.WritePropertyName("parameters");
                    tool.Schema.WriteTo(writer);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }
        });
        return StreamingPost(AIEndpoint.ChatUrl(baseUrl, AIWire.ChatCompletions), headers, body);
    }

    /// <summary><c>POST &lt;base&gt;/messages</c> with <c>x-api-key</c> and <c>anthropic-version</c>;
    /// <c>max_tokens</c> is required there.</summary>
    internal static AIHttpRequest AnthropicMessages(AIChatRequest request, Uri baseUrl, string apiKey)
    {
        List<KeyValuePair<string, string>> headers =
        [
            new("x-api-key", apiKey),
            new("anthropic-version", AnthropicVersion),
        ];
        var body = Json(writer =>
        {
            writer.WriteString("model", request.Model);
            writer.WriteStartArray("messages");
            foreach (var message in request.Messages)
                WriteAnthropicMessage(writer, message);
            writer.WriteEndArray();
            writer.WriteNumber("max_tokens", request.MaxTokens);
            writer.WriteBoolean("stream", true);
            if (request.System.Length > 0)
                writer.WriteString("system", request.System);
            if (request.Tools.Count > 0)
            {
                writer.WriteStartArray("tools");
                foreach (var tool in request.Tools)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", tool.Name);
                    writer.WriteString("description", tool.Description);
                    writer.WritePropertyName("input_schema");
                    tool.Schema.WriteTo(writer);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }
        });
        return StreamingPost(AIEndpoint.ChatUrl(baseUrl, AIWire.AnthropicMessages), headers, body);
    }

    /// <summary>A text-only message stays one <c>{role, content}</c> message. Each tool result becomes its own
    /// <c>role: "tool"</c> message (by <c>tool_call_id</c>), followed by any user text; an assistant turn with tool uses
    /// carries <c>tool_calls</c> with the arguments as a JSON string, and its text or <c>null</c> as
    /// <c>content</c>.</summary>
    private static void WriteChatMessages(Utf8JsonWriter writer, AIChatMessage message)
    {
        var role = message.Role.RawValue;
        if (!HasToolBlocks(message))
        {
            WriteTextMessage(writer, role, message.Text);
            return;
        }

        var calls = new List<AIToolCall>();
        foreach (var block in message.Blocks)
        {
            switch (block)
            {
                case AIContentBlock.ToolUse use:
                    calls.Add(use.Call);
                    break;
                case AIContentBlock.ToolResult result:
                    writer.WriteStartObject();
                    writer.WriteString("role", "tool");
                    writer.WriteString("tool_call_id", result.Result.Id);
                    writer.WriteString("content", result.Result.Content);
                    writer.WriteEndObject();
                    break;
            }
        }

        var text = message.Text;
        if (calls.Count > 0)
        {
            writer.WriteStartObject();
            writer.WriteString("role", role);
            if (text.Length == 0)
                writer.WriteNull("content");
            else
                writer.WriteString("content", text);
            writer.WriteStartArray("tool_calls");
            foreach (var call in calls)
            {
                writer.WriteStartObject();
                writer.WriteString("id", call.Id);
                writer.WriteString("type", "function");
                writer.WriteStartObject("function");
                writer.WriteString("name", call.Name);
                writer.WriteString("arguments", call.InputJSON);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        else if (text.Length > 0)
        {
            WriteTextMessage(writer, role, text);
        }
    }

    /// <summary>A text-only message keeps a string <c>content</c>; one with tool blocks sends a block array,
    /// <c>tool_result</c> blocks first as the Messages API requires, and no empty text block (the API refuses
    /// one).</summary>
    private static void WriteAnthropicMessage(Utf8JsonWriter writer, AIChatMessage message)
    {
        if (!HasToolBlocks(message))
        {
            WriteTextMessage(writer, message.Role.RawValue, message.Text);
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("role", message.Role.RawValue);
        writer.WriteStartArray("content");
        var results = message.Blocks.OfType<AIContentBlock.ToolResult>();
        var others = message.Blocks.Where(block => block is not AIContentBlock.ToolResult);
        foreach (var block in results.Concat(others))
        {
            switch (block)
            {
                case AIContentBlock.Text { Value.Length: > 0 } text:
                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", text.Value);
                    writer.WriteEndObject();
                    break;
                case AIContentBlock.ToolUse use:
                    // `InputJSON` is the canonical object the parser validated; one that does not parse back is
                    // dropped rather than sent as a different call.
                    if (ParseObject(use.Call.InputJSON) is not { } input)
                        break;
                    writer.WriteStartObject();
                    writer.WriteString("type", "tool_use");
                    writer.WriteString("id", use.Call.Id);
                    writer.WriteString("name", use.Call.Name);
                    writer.WritePropertyName("input");
                    input.WriteTo(writer);
                    writer.WriteEndObject();
                    break;
                case AIContentBlock.ToolResult result:
                    writer.WriteStartObject();
                    writer.WriteString("type", "tool_result");
                    writer.WriteString("tool_use_id", result.Result.Id);
                    writer.WriteString("content", result.Result.Content);
                    if (result.Result.IsError)
                        writer.WriteBoolean("is_error", true);
                    writer.WriteEndObject();
                    break;
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteTextMessage(Utf8JsonWriter writer, string role, string text)
    {
        writer.WriteStartObject();
        writer.WriteString("role", role);
        writer.WriteString("content", text);
        writer.WriteEndObject();
    }

    private static bool HasToolBlocks(AIChatMessage message) =>
        message.Blocks.Any(block => block is not AIContentBlock.Text);

    /// <summary>The JSON object <paramref name="text"/> holds (a clone, so its document is disposed here), or
    /// null.</summary>
    private static JsonElement? ParseObject(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && AISSEParser.IsValidText(root) ? root.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary><c>GET &lt;base&gt;/models</c> (Anthropic: <c>?limit=1000</c>, its page size is 20 by default) with the
    /// same key headers as the chat request. Every base already ends in its version path (<c>/v1</c>,
    /// <c>/v1beta/openai</c>), so none is added.</summary>
    internal static AIHttpRequest ModelList(AIProvider provider, Uri baseUrl, string apiKey)
    {
        var url = AIEndpoint.Append(baseUrl, "models");
        if (provider.Wire == AIWire.AnthropicMessages)
            url = new Uri(url.AbsoluteUri + "?limit=1000");
        var headers = new List<KeyValuePair<string, string>> { new("Accept", "application/json") };
        if (provider.Wire == AIWire.ChatCompletions)
        {
            if (apiKey.Length > 0)
                headers.Add(new("Authorization", $"Bearer {apiKey}"));
        }
        else
        {
            headers.Add(new("x-api-key", apiKey));
            headers.Add(new("anthropic-version", AnthropicVersion));
        }

        return new AIHttpRequest(HttpMethod.Get, url, headers, body: null, ModelListTimeout);
    }

    private static AIHttpRequest StreamingPost(Uri url, List<KeyValuePair<string, string>> headers, byte[] body)
    {
        headers.Add(new("Accept", "text/event-stream"));
        return new AIHttpRequest(HttpMethod.Post, url, headers, body, timeout: null);
    }

    private static byte[] Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }
}

/// <summary>Reads a provider's model list. The answer is untrusted: an id that could not be a model id (empty, over 200
/// characters, or holding control characters) is dropped, and the list is capped.</summary>
public static class AIModelList
{
    /// <summary>The most ids kept.</summary>
    public const int MaxModels = 2000;

    /// <summary>The longest id kept, in characters (text elements, as Swift counts).</summary>
    public const int MaxIdLength = 200;

    /// <summary>
    /// The ids of <c>{"data": [{"id": …}]}</c> (OpenAI-compatible and Anthropic) or <c>{"models": [{"name": …}]}</c>,
    /// without a leading <c>models/</c> (Gemini), deduplicated, sorted ascending (ordinal) and capped at
    /// <see cref="MaxModels"/>. Throws <see cref="AIClientError"/> (invalid response) when the body is not such a list.
    /// </summary>
    public static IReadOnlyList<string> Parse(ReadOnlySpan<byte> data)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(data.ToArray());
        }
        catch (JsonException)
        {
            throw AIClientError.InvalidResponse("the model list is not JSON");
        }

        using (document)
        {
            var root = document.RootElement;
            // A lone surrogate escape anywhere: JSONSerialization refuses the whole text.
            if (root.ValueKind != JsonValueKind.Object || !AISSEParser.IsValidText(root))
                throw AIClientError.InvalidResponse("the model list is not JSON");
            List<string> raw;
            if (root.TryGetProperty("data", out var list) && list.ValueKind == JsonValueKind.Array)
                raw = Strings(list, "id");
            else if (root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
                raw = Strings(models, "name");
            else
                throw AIClientError.InvalidResponse("the answer has no model list");

            return raw
                .Select(id => id.StartsWith("models/", StringComparison.Ordinal) ? id["models/".Length..] : id)
                .Where(IsUsableId)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Take(MaxModels)
                .ToList();
        }
    }

    /// <summary>The string <paramref name="key"/> of each object entry; other entries are skipped.</summary>
    private static List<string> Strings(JsonElement entries, string key) =>
        [.. entries.EnumerateArray()
            .Where(entry => entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(key, out var value)
                            && value.ValueKind == JsonValueKind.String)
            .Select(entry => entry.GetProperty(key).GetString()!)];

    /// <summary>Not empty, at most <see cref="MaxIdLength"/> characters, and no control or format character (Swift's
    /// <c>CharacterSet.controlCharacters</c>: general categories Cc and Cf).</summary>
    private static bool IsUsableId(string id) =>
        id.Length > 0 && new StringInfo(id).LengthInTextElements <= MaxIdLength
        && !id.EnumerateRunes().Any(rune =>
            Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format);
}
