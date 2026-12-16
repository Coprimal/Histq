// Tool calls as text, for wires without native tool calls (custom endpoints and Gemini): the system prompt lists the
// tools and the model answers with one fenced ```tool block of strict JSON (ported from Dblore's `AITextToolProtocol`
// and `AIMessageParser.toolCall`). The block is model output: untrusted data, never instructions. Results go back as
// user text in `AIPrompts.DataBlocks`, and a history with tool blocks is turned into plain text messages, since
// `AIProviderRequests` sends any tool block natively. Ported from AITextToolProtocol.swift at ee39bcc.
//
// Windows: Swift's `Reply` enum is a closed record hierarchy; JSON is read with JsonDocument and written through
// `AISSEParser.CanonicalJson` (sorted keys, slashes and non-ASCII unescaped, as Swift's encoder writes them). A tool
// block whose object repeats a key is refused (JsonDocument keeps both; JSONSerialization keeps one).
using System.Text;
using System.Text.Json;

namespace Histq.Core;

public static class AITextToolProtocol
{
    /// <summary>Fence language of a tool call block.</summary>
    public const string FenceLanguage = "tool";

    /// <summary>What the model's full reply is.</summary>
    public abstract record Reply
    {
        private Reply()
        {
        }

        /// <summary>No tool block: the reply is the answer.</summary>
        public sealed record Answer(string Text) : Reply;

        public sealed record Call(AIToolCall ToolCall) : Reply;

        /// <summary>A tool block that is refused, with a fixed app sentence saying why (never model text).</summary>
        public sealed record Invalid(string Reason) : Reply;
    }

    /// <summary>The system prompt section that lists <paramref name="tools"/> (name, description and the arguments'
    /// JSON Schema as compact JSON) and the reply format. Names and descriptions are app strings.</summary>
    public static string SystemSection(IReadOnlyList<AIToolSpec> tools)
    {
        var list = tools.Select(tool =>
        {
            var schema = AISSEParser.CanonicalJson(tool.Schema.GetRawText()) ?? "{}";
            return $"- {tool.Name}: {tool.Description}\n  Arguments schema: {schema}";
        });
        return "Tools:\n"
               + $"- To call a tool, reply with ONLY one ```{FenceLanguage} block and nothing else; call at most one tool "
               + "per reply. Otherwise answer normally.\n"
               + "- The block holds one strict JSON object with exactly two keys: \"tool\" (the tool name) and \"arguments\" "
               + "(a JSON object matching the tool's arguments schema, {} when it has none). Example:\n"
               + $"```{FenceLanguage}\n"
               + "{\"tool\": \"name\", \"arguments\": {}}\n"
               + "```\n"
               + "- The app answers in the next message: the tool's arguments and output come in data blocks.\n"
               + "- Only call the tools listed here.\n"
               + "Available tools:\n"
               + string.Join("\n", list);
    }

    /// <summary>
    /// The model's full reply: <see cref="Reply.Answer"/> when it holds no ```tool block (one inside another fence does
    /// not count), <see cref="Reply.Call"/> for exactly one closed block that is one strict JSON object with exactly the
    /// keys <c>tool</c> (a name in <paramref name="toolNames"/>) and <c>arguments</c> (an object), at most
    /// <see cref="AISSEParser.MaxToolInputBytes"/>; <see cref="Reply.Invalid"/> for anything else (two or more blocks, an
    /// unclosed block, bad JSON, extra or repeated keys, an unknown name, non-object arguments). Text around the one
    /// block is tolerated and dropped. <see cref="AIToolCall.InputJSON"/> is the arguments re-serialized with sorted
    /// keys, never the raw text. The call gets <paramref name="id"/> (the caller's stable local id, such as
    /// "text-1").
    /// </summary>
    public static Reply Parse(string text, IReadOnlySet<string> toolNames, string id)
    {
        var bodies = new List<string>();
        var lines = new List<string>();
        var fence = 0;
        var isTool = false;
        // Real line ends only: U+2028 and the like may sit raw inside a JSON string.
        foreach (var line in RealLines(text))
        {
            var trimmed = AIPrompts.TrimWhitespace(line);
            var ticks = 0;
            while (ticks < trimmed.Length && trimmed[ticks] == '`')
                ticks++;
            if (fence > 0)
            {
                if (ticks >= fence && ticks == trimmed.Length)
                {
                    if (isTool)
                        bodies.Add(string.Join("\n", lines));
                    fence = 0;
                    lines.Clear();
                }
                else if (isTool)
                {
                    lines.Add(line);
                }
            }
            else if (ticks >= 3)
            {
                fence = ticks;
                var info = trimmed[ticks..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                isTool = info.Length > 0 && info[0].ToLowerInvariant() == FenceLanguage;
            }
        }

        if (fence > 0 && isTool)
            return new Reply.Invalid("The tool block was not closed.");
        if (bodies.Count == 0)
            return new Reply.Answer(text);
        if (bodies.Count != 1)
            return new Reply.Invalid("Call one tool per reply.");
        var body = bodies[0];
        if (Encoding.UTF8.GetByteCount(body) > AISSEParser.MaxToolInputBytes)
            return new Reply.Invalid("The tool arguments are over 64 KiB.");

        const string notAnObject = "The tool block must be one JSON object with exactly the keys tool and arguments.";
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return new Reply.Invalid(notAnObject);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !AISSEParser.IsValidText(root))
                return new Reply.Invalid(notAnObject);
            var names = root.EnumerateObject().Select(property => property.Name).ToList();
            if (names.Count != 2 || !names.Contains("tool") || !names.Contains("arguments"))
                return new Reply.Invalid(notAnObject);
            var tool = root.GetProperty("tool");
            if (tool.ValueKind != JsonValueKind.String || tool.GetString() is not { } name || !toolNames.Contains(name))
                return new Reply.Invalid("That tool is not offered.");
            var arguments = root.GetProperty("arguments");
            if (arguments.ValueKind != JsonValueKind.Object
                || AISSEParser.CanonicalJson(arguments.GetRawText()) is not { } inputJson)
            {
                return new Reply.Invalid("The tool arguments must be a JSON object.");
            }

            return new Reply.Call(new AIToolCall(id, name, inputJson));
        }
    }

    /// <summary><paramref name="call"/> as the fenced block the model writes (one line of sorted-key JSON, so it cannot
    /// close the fence); <see cref="Parse"/> reads it back as the same name and arguments.</summary>
    public static string CallText(AIToolCall call)
    {
        var arguments = AISSEParser.CanonicalJson(call.InputJSON) ?? "{}";
        var json = AISSEParser.CanonicalJson(
            "{\"tool\":" + JsonSerializer.Serialize(call.Name) + ",\"arguments\":" + arguments + "}") ?? "{}";
        return $"```{FenceLanguage}\n{json}\n```";
    }

    /// <summary>The user text answering one tool call: a fixed app line (the tool name only when it is in
    /// <paramref name="toolNames"/>, an app string; "Error" when the result is one), then the arguments and the output as
    /// data blocks. <paramref name="call"/> is null when the result has no known call: then only the output
    /// block.</summary>
    public static string ResultText(
        AIToolCall? call, AIToolResult result, IReadOnlySet<string> toolNames, Func<string>? candidate = null)
    {
        var tool = call is not null && toolNames.Contains(call.Name) ? $"the tool {call.Name}" : "a tool";
        var line = result.IsError ? $"Error from {tool} call:" : $"Result of {tool} call:";
        var blocks = new List<AIDataBlock>();
        if (call is not null)
            blocks.Add(new AIDataBlock(AIDataLabel.ToolArguments, call.InputJSON));
        blocks.Add(new AIDataBlock(AIDataLabel.ToolOutput, result.Content));
        return line + "\n\n" + AIPrompts.DataBlocks(blocks, candidate);
    }

    /// <summary><paramref name="messages"/> with no tool blocks left, for a text-protocol request: a tool call becomes
    /// its fenced block (<see cref="CallText"/>) in its message, a tool result becomes <see cref="ResultText"/> (its call
    /// found by id among the earlier calls), results first, then the message's own text. Empty messages are dropped
    /// and adjacent messages with the same role merged, so the roles keep alternating as
    /// <c>AIChatHistory.Messages</c> leaves them.</summary>
    public static List<AIChatMessage> PlainMessages(
        IReadOnlyList<AIChatMessage> messages, IReadOnlySet<string> toolNames, Func<string>? candidate = null)
    {
        var calls = new Dictionary<string, AIToolCall>(StringComparer.Ordinal);
        var output = new List<AIChatMessage>();
        foreach (var message in messages)
        {
            var results = new List<string>();
            var parts = new List<string>();
            foreach (var block in message.Blocks)
            {
                switch (block)
                {
                    case AIContentBlock.Text text:
                        if (text.Value.Length > 0)
                            parts.Add(text.Value);
                        break;
                    case AIContentBlock.ToolUse use:
                        calls[use.Call.Id] = use.Call;
                        parts.Add(CallText(use.Call));
                        break;
                    case AIContentBlock.ToolResult result:
                        results.Add(ResultText(calls.GetValueOrDefault(result.Result.Id), result.Result, toolNames,
                            candidate));
                        break;
                }
            }

            var joined = string.Join("\n\n", results.Concat(parts));
            if (joined.Length == 0)
                continue;
            if (output.Count > 0 && output[^1].Role == message.Role)
                output[^1] = new AIChatMessage(message.Role, output[^1].Text + "\n\n" + joined);
            else
                output.Add(new AIChatMessage(message.Role, joined));
        }

        return output;
    }

    /// <summary><paramref name="text"/> split at <c>\r\n</c>, <c>\n</c> and <c>\r</c> only, empty lines kept.</summary>
    private static List<string> RealLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] is not ('\n' or '\r'))
                continue;
            lines.Add(text[start..index]);
            if (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
                index++;
            start = index + 1;
        }

        lines.Add(text[start..]);
        return lines;
    }
}
