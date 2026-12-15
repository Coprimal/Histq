#if HISTQ_QA
// QA builds `-HistqAIStub YES|error` (state-dir runs only): the AI flows without a provider. AIHttp.Client is replaced
// at startup (Install, from WindowManager before any window opens) by a client whose only handler is AIStubHandler,
// and AISetup.MakeClientAsync hands that client to every AIChatClient, so every AI request is answered in process and
// never passed on to the network: a canned SSE stream in the request's wire format (Anthropic Messages for
// `/messages`, chat completions otherwise), sent in small chunks over about a second so the preview streams and Cancel
// can stop it. The answer carries the prompt's own boundary token (read from the request's system prompt): a commit
// message, a pull request, or for a resolution side A's text then side B's with LF line breaks, after a reason block
// when the prompt asks for one; a chat request (the chat system prompt, no boundary) gets a short Markdown answer
// without markers (a heading, a list and a fenced code block); any other request without one (Test connection) gets
// "OK".
// A chat request that offers `git_log` (in its `tools` array, or in the text-tool section of its system prompt) and
// holds no tool result yet gets one `git_log` call (`{"max_count":3}`) instead, on its wire (chat-completions
// `tool_calls`, Anthropic `tool_use`, or a fenced ```tool block), and logs `stub tool-call git_log`; the next request
// gets the answer. `-HistqAIStubTool '<name> <json>'` makes that call `<name>` with the JSON arguments instead, to any
// chat request that offers tools (`stub tool-call <name>`).
// A `GET …/models` (Load models) gets two model ids, `stub-model-a` and `models/stub-model-b` (AIModelList reads the
// second as `stub-model-b`). `error` answers HTTP 401 instead. Each chat request logs its prompt's language rule
// (`language <name|default>`) and its data blocks' labels (`blocks [<label>, ...]`, never their content).
// With `-HistqKeychain memory`, every built-in provider gets a fake key in the in-memory AI key store, so the AI
// buttons are enabled.
//
// `-HistqAI <hook>[,options]` (stub runs only): the Settings › AI hooks `test` (Test Connection), `load-models` (Load
// models) and `save-key` (`-HistqKeychain memory` only: removes the key, then saves the fake one; logs `key saved` or
// `key not saved: <why>`) are run by QaAIRun; the other hooks come with the phases that port their buttons. Evidence
// goes to `<stateDir>\ai.log` (never a key).
//
// Ported from AIStub.swift at ee39bcc (header 1-55, mode 57-90, seams 91-188 without the chat seams, log 189-213,
// replies 214-337, tool call 338-443, AIStubProtocol 444-547). Windows:
// - The stub is an HttpMessageHandler, not a URLProtocol; the shared AIHttp.Client itself is replaced, so nothing in the
//   app can reach a provider while the stub is on. Its chunks go out as the reader pulls them (StubSseStream), each
//   after 80 ms on the read's own cancellation, so a cancelled read stops the stream (`stub stopLoading after n/m
//   chunks` when it is disposed early).
// - Request counters (Answered, with AIHttp.RequestCount giving the non-stub requests) and a HostingHttp request
//   counter (HostingRequests, chained before any observer already set) for the probes' "zero non-stub requests".
// - Every request's body is captured to `<stateDir>\ai-bodies\NNNN.json` with its method, host and path and two
//   booleans (an auth header was sent; it held the fake key). Header values are never stored.
// - Swift's JSONSerialization reads are System.Text.Json reads; Swift's Character counts are text elements.
// - The chat seams (`-HistqAIChatSend`, `-HistqAIChatAsk`, `-HistqAIChatCard`, the chat options) come with the chat
//   phases.
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Histq.App.Support;
using Histq.Core;

namespace Histq.App;

internal static partial class AIStub
{
    /// <summary>Never a real key: nothing leaves the stub.</summary>
    internal const string FakeKey = "histq_ai_stub_fake_key";

    /// <summary>The ms between two chunks of a stream (the Mac's timer interval).</summary>
    private const int ChunkMs = 80;

    private static readonly Lock LogGate = new();
    private static Task s_logTail = Task.CompletedTask;
    private static StatePaths? s_paths;
    private static int s_installed;
    private static Task? s_seed;
    private static long s_answered;
    private static long s_hosting;
    private static int s_bodies;
    private static bool s_seamTaken;
    private static bool s_regenerateTaken;
    private static readonly HashSet<string> UnavailableLogged = new(StringComparer.Ordinal);

    /// <summary>"YES" or "error" in a state-dir run with the flag; null when the stub is off. Set by
    /// <see cref="Install"/>.</summary>
    internal static string? Mode { get; private set; }

    internal static bool IsEnabled => Mode is not null;

    /// <summary>The stub's client: its only handler answers in process. Handed to every AIChatClient while the stub is
    /// on (<c>AISetup.MakeClientAsync</c>) and set as <see cref="AIHttp.Client"/>.</summary>
    internal static HttpClient Client { get; } = new(new AIStubHandler(), disposeHandler: true)
    {
        Timeout = TimeSpan.FromSeconds(60),
    };

    /// <summary>The requests the stub answered since launch.</summary>
    internal static long Answered => Interlocked.Read(ref s_answered);

    /// <summary>The AI requests sent through any other client (AIHttp counts every request, whatever its
    /// client).</summary>
    internal static long NonStub => Math.Max(0, AIHttp.RequestCount - Answered);

    /// <summary>The HostingHttp requests since <see cref="Install"/> (counted whenever <c>-HistqAI</c> or the stub is
    /// given).</summary>
    internal static long HostingRequests => Interlocked.Read(ref s_hosting);

    /// <summary>
    /// Turns the stub on for a state-dir run with <c>-HistqAIStub YES|error</c>: AIHttp.Client becomes the stub's
    /// client. With <c>-HistqAI</c> or the stub flag, HostingHttp's requests are counted too (chained before an
    /// observer already set, the hosting stub's). Call once at startup, before any window opens. UI thread.
    /// </summary>
    internal static void Install(StatePaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (Interlocked.Exchange(ref s_installed, 1) == 1)
            return;
        s_paths = paths;
        Mode = paths.IsStateDirMode && QaAIFlags.Stub is "YES" or "error" ? QaAIFlags.Stub : null;
        if (QaAIFlags.HookGiven || QaAIFlags.StubGiven)
        {
            Action<string, Uri, long, long, int>? inner = HostingHttp.RequestObserver;
            HostingHttp.RequestObserver = (method, url, start, end, status) =>
            {
                Interlocked.Increment(ref s_hosting);
                inner?.Invoke(method, url, start, end, status);
            };
        }

        if (IsEnabled)
            AIHttp.Client = Client;
    }

    /// <summary>Saves the fake key for every built-in provider, once, only in the in-memory key store of a state-dir
    /// stub run. Every caller awaits the same seeding, so no key read can pass it.</summary>
    internal static Task SeedKeysIfNeededAsync()
    {
        if (!IsEnabled || !AIKeys.IsInMemory || s_paths is not { IsStateDirMode: true })
            return Task.CompletedTask;
        lock (LogGate)
            return s_seed ??= SeedAsync();
    }

    private static async Task SeedAsync()
    {
        foreach (AIProvider provider in AIProviders.All.Where(provider => provider.RequiresApiKey))
        {
            try
            {
                await AIKeys.SaveAsync(FakeKey, provider).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Log($"seed of {provider.RawValue} failed: {AIKeys.Describe(error)}");
            }
        }

        Log("seeded fake keys (memory keychain)");
    }

    // Seams.

    private static string[] SeamParts => IsEnabled && QaAIFlags.Hook is { } hook ? [hook, .. QaAIFlags.Options] : [];

    /// <summary>The options after the hook.</summary>
    internal static IReadOnlySet<string> SeamOptions => IsEnabled ? QaAIFlags.Options : new HashSet<string>();

    /// <summary>The hook <c>-HistqAI</c> names; null without one or without the stub.</summary>
    internal static string? SeamHook => SeamParts.FirstOrDefault();

    /// <summary>True once, for the hook <c>-HistqAI</c> names (logs <c>click &lt;hook&gt;</c>). UI thread.</summary>
    internal static bool TakeSeam(string hook)
    {
        if (s_seamTaken || !string.Equals(SeamHook, hook, StringComparison.Ordinal))
            return false;
        s_seamTaken = true;
        Log($"click {hook}");
        return true;
    }

    /// <summary>The hook <c>-HistqAI</c> names is disabled for a reason of its own: logged once per distinct reason.
    /// UI thread.</summary>
    internal static void LogUnavailable(string hook, string reason)
    {
        if (!string.Equals(SeamHook, hook, StringComparison.Ordinal) || !UnavailableLogged.Add(reason))
            return;
        Log($"unavailable {hook}: {reason}");
    }

    /// <summary><c>-HistqAI &lt;hook&gt;,regenerate</c>: true once per launch, on the first finish. UI thread.</summary>
    internal static bool TakeRegenerate()
    {
        if (s_regenerateTaken || !SeamOptions.Contains("regenerate"))
            return false;
        s_regenerateTaken = true;
        Log("regenerate");
        return true;
    }

    // Log.

    /// <summary>Appends a line to <c>&lt;stateDir&gt;\ai.log</c> on a worker, in call order. Callers never pass a
    /// key. Any thread.</summary>
    internal static void Log(string line)
    {
        if (s_paths is not { IsStateDirMode: true } paths)
            return;
        string file = Path.Combine(paths.Root, "ai.log");
        string stamped = string.Create(
            CultureInfo.InvariantCulture, $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() % 100_000_000} {line}\n");
        lock (LogGate)
        {
            s_logTail = s_logTail.ContinueWith(_ =>
            {
                try
                {
                    File.AppendAllText(file, stamped, new UTF8Encoding(false));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.WriteLine($"Histq: ai.log not written: {error.GetType().Name}");
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>Ends once every line logged and every request body captured so far is written.</summary>
    internal static Task FlushLogAsync()
    {
        lock (LogGate)
            return s_logTail;
    }

    /// <summary><paramref name="text"/> on one line, its line breaks escaped, in quotes.</summary>
    internal static string Quoted(string text) =>
        "\"" + text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal) + "\"";

    // Request capture (Windows).

    /// <summary>Writes one request's evidence to <c>&lt;stateDir&gt;\ai-bodies\NNNN.json</c>: its method, host and path,
    /// whether an auth header was sent and whether it held the fake key, and its body as text. Never a header value.
    /// Numbered in call order, then written on a worker after the log lines before it, as <see cref="Log"/> writes
    /// (<see cref="FlushLogAsync"/> waits for it too). Any thread.</summary>
    private static void Capture(string method, Uri url, byte[] body, bool keyHeader, bool heldFakeKey)
    {
        if (s_paths is not { IsStateDirMode: true } paths)
            return;
        lock (LogGate)
        {
            int number = ++s_bodies;
            s_logTail = s_logTail.ContinueWith(_ =>
            {
                var record = new JsonObject
                {
                    ["n"] = number,
                    ["method"] = method,
                    ["host"] = url.Host,
                    ["path"] = url.AbsolutePath,
                    ["keyHeader"] = keyHeader,
                    ["authHeldFakeKey"] = heldFakeKey,
                    ["bodyBytes"] = body.Length,
                    ["body"] = Encoding.UTF8.GetString(body),
                };
                try
                {
                    string folder = Path.Combine(paths.Root, "ai-bodies");
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(
                        Path.Combine(folder, number.ToString("D4", CultureInfo.InvariantCulture) + ".json"),
                        record.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Log($"body {number} not captured: {error.GetType().Name}");
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    // Replies.

    /// <summary>A chat request body's system prompt (Anthropic's <c>system</c>, else the first system message) and last
    /// user message; null when the body is not a JSON object.</summary>
    private static (string System, string User)? Prompt(byte[] body)
    {
        if (Object(body) is not { } json)
            return null;
        List<JsonObject> messages = Messages(json);
        string system = Str(json, "system")
            ?? (messages.FirstOrDefault(message => Str(message, "role") == "system") is { } first ? Str(first, "content") : null)
            ?? "";
        string user = (messages.LastOrDefault(message => Str(message, "role") == "user") is { } last ? Str(last, "content") : null)
            ?? "";
        return (system, user);
    }

    /// <summary>The language the system prompt's closing rule names ("… in &lt;name&gt;."), or "default" when it has
    /// none.</summary>
    internal static string LanguageName(byte[] body)
    {
        if (Prompt(body) is not { } parts)
            return "default";
        return Enum.GetValues<AIResponseLanguage>()
            .Where(language => language != AIResponseLanguage.English)
            .Select(language => language.DisplayName)
            .FirstOrDefault(name => parts.System.EndsWith($" in {name}.", StringComparison.Ordinal)) ?? "default";
    }

    /// <summary>The whole reply text for a request body.</summary>
    internal static string ReplyText(byte[] body)
    {
        if (Prompt(body) is not { } parts)
            return "OK";
        (string system, string user) = parts;
        int userBytes = Encoding.UTF8.GetByteCount(user);
        if (Boundary(system) is not { } token)
        {
            if (!system.StartsWith(ChatOpening, StringComparison.Ordinal))
                return "OK";
            return CustomAnswer?.Answer ?? "# DEBUG AI stub\n\nThis chat answer was written by the **DEBUG AI stub** "
                + "(-HistqAIStub).\n\n- No provider was called.\n- The last message held "
                + userBytes.ToString(CultureInfo.InvariantCulture) + " bytes.\n\n"
                + "```sh\ngit log --oneline -3\n```\n";
        }

        string answer;
        if (system.Contains("Write a git commit message", StringComparison.Ordinal))
        {
            answer = "Add a canned change from the AI stub\n\nWritten by the DEBUG AI stub (-HistqAIStub); no "
                + "provider was called.\n";
        }
        else if (system.Contains("Write a pull request title", StringComparison.Ordinal))
        {
            answer = "Add a canned pull request from the AI stub\n\n## Summary\n\nWritten by the **DEBUG AI stub** "
                + "(-HistqAIStub); no provider was called.\n\n- The prompt held "
                + userBytes.ToString(CultureInfo.InvariantCulture) + " bytes.\n";
        }
        else
        {
            // A resolution, the only other marker prompt ("Resolve one git merge conflict"). LF only, as models usually
            // answer: Apply must convert it to a CRLF file's line breaks.
            answer = (Terminated(Block(user, token, "A: ours")) + Terminated(Block(user, token, "B: theirs")))
                .Replace("\r\n", "\n", StringComparison.Ordinal);
        }

        string reasonText = "The stub keeps side A, then side B.";
        if (CustomAnswer is { } custom)
        {
            answer = custom.Answer;
            reasonText = custom.Reason ?? reasonText;
        }

        string reason = system.Contains("BEGIN REASON", StringComparison.Ordinal)
            ? $"BEGIN REASON {token}\n{reasonText}\nEND REASON {token}\n"
            : "";
        return $"Here is the answer.\n{reason}BEGIN ANSWER {token}\n{Terminated(answer)}END ANSWER {token}\n";
    }

    /// <summary>The chat system prompt's fixed first line: it never depends on the language or the instructions.</summary>
    private static readonly string ChatOpening = AIPrompts.ChatSystem().Split('\n')[0];

    /// <summary><c>-HistqAIStubAnswer &lt;file.json&gt;</c> (<c>{"answer": "…", "reason": "…"}</c>, reason optional):
    /// the text every chat request gets instead of the canned one, for screenshots without stub wording.</summary>
    private static readonly (string Answer, string? Reason)? CustomAnswer = ReadCustomAnswer();

    private static (string Answer, string? Reason)? ReadCustomAnswer()
    {
        if (QaAIFlags.StubAnswer is not { } path)
            return null;
        try
        {
            // A string-to-string object only, as the Mac's cast; read before any request, so the stub flag is not known
            // yet: AnswerFor only uses it while the stub is on.
            if (JsonNode.Parse(File.ReadAllBytes(path)) is not JsonObject json
                || json.Any(pair => pair.Value is not JsonValue value || !value.TryGetValue(out string? _))
                || Str(json, "answer") is not { } answer)
            {
                return null;
            }

            return (answer, Str(json, "reason"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The prompt's boundary token, from its system prompt's answer rule.</summary>
    private static string? Boundary(string system) =>
        BoundaryPattern().Match(system) is { Success: true } match ? match.Value["BEGIN ANSWER ".Length..] : null;

    [GeneratedRegex("BEGIN ANSWER histq-[0-9a-f]+", RegexOptions.CultureInvariant)]
    private static partial Regex BoundaryPattern();

    /// <summary>The labels of a request's data blocks, in order: only lines that open a block with the prompt's own
    /// boundary, so a look-alike line inside a diff is never logged.</summary>
    internal static IReadOnlyList<string> BlockLabels(byte[] body)
    {
        if (Prompt(body) is not { } parts || Boundary(parts.System) is not { } token)
            return [];
        string opening = $"BEGIN DATA {token} (";
        return parts.User.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith(opening, StringComparison.Ordinal) && line.EndsWith(')'))
            .Select(line => line[opening.Length..^1])
            .ToList();
    }

    private static string Terminated(string text) => text.Length == 0 || text.EndsWith('\n') ? text : text + "\n";

    /// <summary>The content of the data block whose label starts with <paramref name="label"/>.</summary>
    private static string Block(string user, string token, string label)
    {
        int header = user.IndexOf($"BEGIN DATA {token} ({label}", StringComparison.Ordinal);
        if (header < 0)
            return "";
        int lineEnd = user.IndexOf('\n', header);
        if (lineEnd < 0)
            return "";
        int end = user.IndexOf($"END DATA {token}", lineEnd, StringComparison.Ordinal);
        return end < 0 ? "" : user[(lineEnd + 1)..end];
    }

    /// <summary><paramref name="text"/> as an SSE body of <paramref name="wire"/>, in pieces of 12 characters.</summary>
    internal static string Sse(string text, AIWire wire)
    {
        var body = new StringBuilder();
        foreach (string piece in Pieces(text, 12))
        {
            switch (wire)
            {
                case AIWire.ChatCompletions:
                    body.Append("data: ").Append(Json(new JsonObject
                    {
                        ["choices"] = new JsonArray(new JsonObject
                        {
                            ["index"] = 0,
                            ["delta"] = new JsonObject { ["content"] = piece },
                        }),
                    })).Append("\n\n");
                    break;
                case AIWire.AnthropicMessages:
                    body.Append("event: content_block_delta\ndata: ").Append(Json(new JsonObject
                    {
                        ["type"] = "content_block_delta",
                        ["index"] = 0,
                        ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = piece },
                    })).Append("\n\n");
                    break;
            }
        }

        body.Append(wire == AIWire.ChatCompletions
            ? "data: [DONE]\n\n"
            : "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
        return body.ToString();
    }

    /// <summary><paramref name="text"/> cut every <paramref name="size"/> characters (text elements, as Swift's
    /// Characters).</summary>
    private static List<string> Pieces(string text, int size)
    {
        var pieces = new List<string>();
        var piece = new StringBuilder();
        int count = 0;
        TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            piece.Append(elements.GetTextElement());
            if (++count == size)
            {
                pieces.Add(piece.ToString());
                piece.Clear();
                count = 0;
            }
        }

        if (piece.Length > 0)
            pieces.Add(piece.ToString());
        return pieces;
    }

    // Tool call.

    /// <summary>The text-tool section's call rule, present only when the chat offers tools as text.</summary>
    private static readonly string TextToolMarker = $"reply with ONLY one ```{AITextToolProtocol.FenceLanguage} block";

    /// <summary><c>-HistqAIStubTool '&lt;name&gt; &lt;json&gt;'</c>: the call the stub makes instead of
    /// <c>git_log</c> (arguments <c>{}</c> when none).</summary>
    private static readonly (string Name, string Arguments)? ScriptedTool = ReadScriptedTool();

    private static (string Name, string Arguments)? ReadScriptedTool()
    {
        if (QaAIFlags.StubTool is not { } value)
            return null;
        string[] parts = value.Trim(' ').Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? null : (parts[0], parts.Length > 1 ? parts[1] : "{}");
    }

    /// <summary>The tool call the stub answers a chat request with: the scripted one, else <c>git_log</c> when the
    /// request offers it; null when it offers no tools, already holds a tool result, or offers neither.</summary>
    internal static (string Name, string Arguments, bool Native)? ToolCall(byte[] body)
    {
        if (ToolOffer(body) is not { } native)
            return null;
        if (ScriptedTool is { } scripted)
            return (scripted.Name, scripted.Arguments, native);
        if (!Offers("git_log", body))
            return null;
        return ("git_log", """{"max_count":3}""", native);
    }

    /// <summary>The request offers the tool <paramref name="name"/>: in its <c>tools</c> array (Anthropic
    /// <c>name</c>, chat completions <c>function.name</c>), or as a line of the text-tool section's list.</summary>
    private static bool Offers(string name, byte[] body)
    {
        if (Object(body) is not { } json)
            return false;
        if (json["tools"] is JsonArray tools && tools.Count > 0)
        {
            return tools.OfType<JsonObject>().Any(tool =>
                Str(tool, "name") == name || Str(tool["function"] as JsonObject, "name") == name);
        }

        return Prompt(body)?.System.Contains($"\n- {name}: ", StringComparison.Ordinal) == true;
    }

    /// <summary>A chat request that offers tools and holds no tool result yet: true for native tools, false for the
    /// text protocol. Null for any other request.</summary>
    internal static bool? ToolOffer(byte[] body)
    {
        if (Object(body) is not { } json || Prompt(body)?.System is not { } system
            || !system.StartsWith(ChatOpening, StringComparison.Ordinal))
        {
            return null;
        }

        List<JsonObject> messages = Messages(json);
        if (json["tools"] is JsonArray tools && tools.Count > 0)
        {
            bool answered = messages.Any(message =>
                Str(message, "role") == "tool"
                || (message["content"] is JsonArray content
                    && content.OfType<JsonObject>().Any(block => Str(block, "type") == "tool_result")));
            return answered ? null : true;
        }

        if (!system.Contains(TextToolMarker, StringComparison.Ordinal))
            return null;
        bool textAnswered = messages.Any(message => Str(message, "content") is { } content
            && (content.Contains("Result of the tool ", StringComparison.Ordinal)
                || content.Contains("Error from the tool ", StringComparison.Ordinal)
                || content.Contains("Result of a tool call:", StringComparison.Ordinal)
                || content.Contains("Error from a tool call:", StringComparison.Ordinal)));
        return textAnswered ? null : false;
    }

    /// <summary>One streamed call of <paramref name="name"/> with <paramref name="arguments"/> (JSON) as an SSE body of
    /// <paramref name="wire"/>: native pieces, or the text protocol's fenced block.</summary>
    internal static string ToolCallSse(string name, string arguments, bool native, AIWire wire)
    {
        if (!native)
            return Sse(AITextToolProtocol.CallText(new AIToolCall("stub", name, arguments)), wire);
        List<string> elements = Pieces(arguments, 1);
        string[] pieces = [string.Concat(elements.Take(8)), string.Concat(elements.Skip(8))];
        var events = new List<(string? Name, string Data)>();
        switch (wire)
        {
            case AIWire.ChatCompletions:
                var first = new JsonObject
                {
                    ["index"] = 0,
                    ["id"] = "call_stub_1",
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = name, ["arguments"] = "" },
                };
                events.Add((null, Json(Choice(new JsonObject { ["role"] = "assistant", ["tool_calls"] = new JsonArray(first) }))));
                foreach (string piece in pieces)
                {
                    var fragment = new JsonObject { ["index"] = 0, ["function"] = new JsonObject { ["arguments"] = piece } };
                    events.Add((null, Json(Choice(new JsonObject { ["tool_calls"] = new JsonArray(fragment) }))));
                }

                events.Add((null, Json(Choice(new JsonObject(), "tool_calls"))));
                events.Add((null, "[DONE]"));
                break;
            case AIWire.AnthropicMessages:
                var block = new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = "toolu_stub_1",
                    ["name"] = name,
                    ["input"] = new JsonObject(),
                };
                events.Add(("content_block_start", Json(new JsonObject
                {
                    ["type"] = "content_block_start",
                    ["index"] = 0,
                    ["content_block"] = block,
                })));
                foreach (string piece in pieces)
                {
                    events.Add(("content_block_delta", Json(new JsonObject
                    {
                        ["type"] = "content_block_delta",
                        ["index"] = 0,
                        ["delta"] = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = piece },
                    })));
                }

                events.Add(("content_block_stop", Json(new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 })));
                events.Add(("message_delta", Json(new JsonObject
                {
                    ["type"] = "message_delta",
                    ["delta"] = new JsonObject { ["stop_reason"] = "tool_use" },
                })));
                events.Add(("message_stop", Json(new JsonObject { ["type"] = "message_stop" })));
                break;
        }

        return string.Concat(events.Select(each => (each.Name is { } eventName ? $"event: {eventName}\n" : "") + $"data: {each.Data}\n\n"));
    }

    /// <summary>A chat-completions chunk with one choice of <paramref name="delta"/>.</summary>
    private static JsonObject Choice(JsonObject delta, string? finishReason = null)
    {
        var choice = new JsonObject { ["index"] = 0, ["delta"] = delta };
        if (finishReason is not null)
            choice["finish_reason"] = finishReason;
        return new JsonObject { ["choices"] = new JsonArray(choice) };
    }

    private static string Json(JsonNode node) => node.ToJsonString();

    // JSON reads (the Mac's JSONSerialization casts).

    private static JsonObject? Object(byte[] body)
    {
        if (body.Length == 0)
            return null;
        try
        {
            return JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<JsonObject> Messages(JsonObject json) =>
        json["messages"] is JsonArray messages ? [.. messages.OfType<JsonObject>()] : [];

    private static string? Str(JsonObject? json, string key) =>
        json?[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    // The handler.

    /// <summary>
    /// Answers every request of the stub's client itself, never passing one on (AIStubProtocol): the model list, the
    /// 401 of <c>error</c> mode, or an SSE stream pulled chunk by chunk (<see cref="StubSseStream"/>). Counts and
    /// captures each request first.
    /// </summary>
    private sealed class AIStubHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref s_answered);
            Uri url = request.RequestUri ?? throw new HttpRequestException(HttpRequestError.Unknown, "no URL");
            string method = request.Method.Method;
            byte[] body = request.Content is null
                ? []
                : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            bool keyHeader = request.Headers.Contains("Authorization") || request.Headers.Contains("x-api-key");
            bool heldFakeKey = HeaderIs(request, "Authorization", "Bearer " + FakeKey) || HeaderIs(request, "x-api-key", FakeKey);
            Capture(method, url, body, keyHeader, heldFakeKey);
            Log($"stub request {method} {url.Host}{url.AbsolutePath} key-header {(keyHeader ? "present" : "none")} "
                + $"body-bytes {body.Length.ToString(CultureInfo.InvariantCulture)}");
            bool isModelList = method == "GET" && url.AbsolutePath.EndsWith("/models", StringComparison.Ordinal);
            if (isModelList)
            {
                Log($"list models {url.Host}");
            }
            else
            {
                Log($"language {LanguageName(body)}");
                Log($"blocks [{string.Join(", ", BlockLabels(body))}]");
            }

            if (Mode == "error")
                return Answer(request, HttpStatusCode.Unauthorized, """{"error": {"message": "Incorrect API key provided (stub)."}}""");
            if (isModelList)
                return Answer(request, HttpStatusCode.OK, """{"data":[{"id":"stub-model-a"},{"id":"models/stub-model-b"}]}""");

            AIWire wire = url.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal) ? AIWire.AnthropicMessages : AIWire.ChatCompletions;
            string sse;
            if (ToolCall(body) is { } call)
            {
                Log($"stub tool-call {call.Name}");
                sse = ToolCallSse(call.Name, call.Arguments, call.Native, wire);
            }
            else
            {
                sse = Sse(ReplyText(body), wire);
            }

            byte[] stream = Encoding.UTF8.GetBytes(sse);
            // Cut anywhere, events included: the client's parser must join them.
            int size = Math.Max(1, (stream.Length / 12) + 1);
            var chunks = new List<byte[]>();
            for (int start = 0; start < stream.Length; start += size)
                chunks.Add(stream[start..Math.Min(start + size, stream.Length)]);
            var content = new StreamContent(new StubSseStream(chunks));
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request };
        }

        private static bool HeaderIs(HttpRequestMessage request, string name, string expected) =>
            request.Headers.TryGetValues(name, out IEnumerable<string>? values)
            && values.Any(value => string.Equals(value, expected, StringComparison.Ordinal));

        private static HttpResponseMessage Answer(HttpRequestMessage request, HttpStatusCode status, string json)
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return new HttpResponseMessage(status) { Content = content, RequestMessage = request };
        }
    }

    /// <summary>
    /// A stream body handed out one chunk per read, each after <see cref="ChunkMs"/> on the read's own cancellation
    /// (the Mac's run loop timer); a read gets at most the rest of its chunk. Logs <c>stub finished n chunks</c> as the
    /// last chunk goes out, and <c>stub stopLoading after a/n chunks</c> when it is disposed before that (a cancel).
    /// </summary>
    private sealed class StubSseStream(List<byte[]> chunks) : Stream
    {
        private int _sent;
        private int _offset;
        private int _disposed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty)
                return 0;
            if (_offset == 0)
            {
                if (_sent >= chunks.Count)
                    return 0;
                await Task.Delay(ChunkMs, cancellationToken).ConfigureAwait(false);
            }

            byte[] chunk = chunks[_sent];
            int count = Math.Min(buffer.Length, chunk.Length - _offset);
            chunk.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            if (_offset == chunk.Length)
            {
                _offset = 0;
                _sent++;
                if (_sent == chunks.Count)
                    Log($"stub finished {chunks.Count.ToString(CultureInfo.InvariantCulture)} chunks");
            }

            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0 && _sent < chunks.Count)
            {
                Log(string.Create(CultureInfo.InvariantCulture, $"stub stopLoading after {_sent}/{chunks.Count} chunks"));
            }

            base.Dispose(disposing);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
#endif
