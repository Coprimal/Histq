// Ported from AIToolLoopTests.swift at ee39bcc. Key and security tests for the chat tool loop: it stops at the step
// limit, stops running tools once the turn's output budget is used up, never runs a tool that was not offered, and
// takes a text-only step without a stop for an answer. Fake steps serve events from arrays, so no test reaches a
// provider. Also the text-tool protocol path (gemini and custom endpoints), and the tool-turn request bodies of both
// wires (served by StubHandler): the only automated guard of that contract, since the app's AI stub ignores request
// bodies.
//
// Windows rows: cancelling the turn's token stops a running step and a running tool, and a tool's answer that comes
// back after the cancel is never sent; every tool result goes back inside a data block on both protocols.
using System.Text;
using System.Text.Json;

namespace Histq.Core.Tests;

public sealed class AIToolLoopTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly IReadOnlyList<AIToolSpec> Tools =
    [
        new("read_file", "Reads a file.", JsonSerializer.SerializeToElement(new
        {
            type = "object", properties = new { path = new { type = "string" } },
        })),
    ];

    private static readonly IReadOnlySet<string> Names = Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);

    private static readonly AIChatRequest Request =
        new("m-1", "Be brief.", [new AIChatMessage(AIChatRole.User, "Why?")]);

    private static AIToolCall Call(string id, string name = "read_file") => new(id, name, "{\"path\":\"a.swift\"}");

    private static AIStreamEvent Text(string text) => new AIStreamEvent.Text(text);

    private static AIStreamEvent ToolCall(AIToolCall call) => new AIStreamEvent.ToolCall(call);

    private static AIStreamEvent Stop(AIStopReason reason) => new AIStreamEvent.Stop(reason);

    private static readonly AIStopReason ToolUse = new AIStopReason.ToolUse();
    private static readonly AIStopReason EndTurn = new AIStopReason.EndTurn();

    /// <summary>Records what the loop hands its delegates.</summary>
    private sealed class Probe
    {
        private readonly Lock _lock = new();
        private readonly List<AIChatRequest> _requests = [];
        private readonly List<AIToolCall> _toolRuns = [];
        private readonly List<AIToolLoopEvent> _events = [];

        public List<AIChatRequest> Requests
        {
            get
            {
                lock (_lock)
                    return _requests.ToList();
            }
        }

        public List<AIToolCall> ToolRuns
        {
            get
            {
                lock (_lock)
                    return _toolRuns.ToList();
            }
        }

        public List<AIToolLoopEvent> Events
        {
            get
            {
                lock (_lock)
                    return _events.ToList();
            }
        }

        /// <summary>Runs <paramref name="loop"/> on <paramref name="request"/>; step N streams
        /// <paramref name="replies"/>(N), and a tool run answers <paramref name="output"/>(call).</summary>
        public Task<AIToolLoopOutcome> RunAsync(
            AIToolLoop loop, Func<int, IReadOnlyList<AIStreamEvent>> replies, Func<AIToolCall, string>? output = null,
            AIChatRequest? request = null)
        {
            output ??= _ => "file text";
            return loop.RunAsync(
                request ?? Request,
                (next, _) =>
                {
                    int number;
                    lock (_lock)
                    {
                        _requests.Add(next);
                        number = _requests.Count;
                    }

                    return replies(number).ToAsyncEnumerable();
                },
                (call, _) =>
                {
                    lock (_lock)
                        _toolRuns.Add(call);
                    return Task.FromResult(new AIToolResult(call.Id, output(call), false));
                },
                loopEvent =>
                {
                    lock (_lock)
                        _events.Add(loopEvent);
                    return Task.CompletedTask;
                },
                Ct);
        }
    }

    // MARK: - Native loop

    [Fact]
    public async Task StopsAtTheStepLimit()
    {
        var probe = new Probe();
        var loop = new AIToolLoop(Tools, nativeTools: true, maxSteps: 3);
        var outcome = await probe.RunAsync(loop, step => [Text("Looking."), ToolCall(Call($"call-{step}")), Stop(ToolUse)]);

        var note = AIPrompts.ToolStepLimit(3);
        Assert.Equal(3, probe.Requests.Count);
        Assert.Equal(["call-1", "call-2"], probe.ToolRuns.Select(call => call.Id));
        Assert.True(outcome.StepLimited);
        Assert.Equal("Looking.\n\n" + note, outcome.Text);
        Assert.Equal(["call-1", "call-2", "call-3"], outcome.Exchanges.Select(exchange => exchange.Call.Id));
        Assert.Equal(new AIToolResult("call-3", AIToolLoop.StepLimited, true), outcome.Exchanges[^1].Result);
        Assert.Contains(new AIToolLoopEvent.StepLimit(note), probe.Events);
        Assert.Equal(new AIToolLoopEvent.Finished(outcome.Text), probe.Events[^1]);
        // Each step after the first carries the earlier calls and their results.
        Assert.Equal([1, 3, 5], probe.Requests.Select(request => request.Messages.Count));
        Assert.All(probe.Requests, request => Assert.True(request.Tools.SequenceEqual(Tools)));
        // Windows: each result goes back inside a data block.
        var results = probe.Requests[^1].Messages.SelectMany(message => message.Blocks)
            .OfType<AIContentBlock.ToolResult>().ToList();
        Assert.Equal(2, results.Count);
        Assert.All(results, result =>
            Assert.Contains("BEGIN DATA ", result.Result.Content, StringComparison.Ordinal));
    }

    [Fact]
    public async Task StopsRunningToolsOnceTheBudgetIsUsedUp()
    {
        var probe = new Probe();
        var loop = new AIToolLoop(Tools, nativeTools: true, outputBudget: 10);
        var outputs = new Dictionary<string, string>
        {
            ["a1"] = "aaaaaa", ["a2"] = "bbbbbb", ["a3"] = "cccccc", ["b1"] = "dddddd",
        };
        var outcome = await probe.RunAsync(loop, step => step switch
        {
            1 => [ToolCall(Call("a1")), ToolCall(Call("a2")), ToolCall(Call("a3")), Stop(ToolUse)],
            2 => [ToolCall(Call("b1")), Stop(ToolUse)],
            _ => [Text("Done."), Stop(EndTurn)],
        }, call => outputs.GetValueOrDefault(call.Id, ""));

        // a1 fits (6 of 10); a2 runs but would overflow (12), so its output is replaced; a3 and b1 never run.
        Assert.Equal(["a1", "a2"], probe.ToolRuns.Select(call => call.Id));
        Assert.Equal("Done.", outcome.Text);
        Assert.False(outcome.StepLimited);
        Assert.Equal(["aaaaaa", AIToolLoop.BudgetUsedUp, AIToolLoop.BudgetUsedUp, AIToolLoop.BudgetUsedUp],
            outcome.Exchanges.Select(exchange => exchange.Result.Content));
        Assert.Equal([false, true, true, true], outcome.Exchanges.Select(exchange => exchange.Result.IsError));

        Assert.Equal(3, probe.Requests.Count);
        var results = probe.Requests[1].Messages[^1].Blocks.OfType<AIContentBlock.ToolResult>()
            .Select(block => block.Result).ToList();
        Assert.Equal(["a1", "a2", "a3"], results.Select(result => result.Id));
        Assert.Contains("BEGIN DATA ", results[0].Content, StringComparison.Ordinal);
        Assert.Contains("aaaaaa\nEND DATA ", results[0].Content, StringComparison.Ordinal);
        Assert.All(results.Skip(1), result =>
        {
            Assert.Equal(AIToolLoop.BudgetUsedUp, result.Content);
            Assert.True(result.IsError);
        });
        foreach (var request in probe.Requests)
        {
            var sent = string.Join("\n", request.Messages.SelectMany(message => message.Blocks).Select(Describe));
            Assert.DoesNotContain("bbbbbb", sent, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RefusesAnUnknownTool()
    {
        var probe = new Probe();
        var loop = new AIToolLoop(Tools, nativeTools: true);
        var unknown = Call("x1", "delete_branch");
        var outcome = await probe.RunAsync(loop, step =>
            step == 1 ? [ToolCall(unknown), Stop(ToolUse)] : [Text("Sorry."), Stop(EndTurn)]);

        var refusal = new AIToolResult("x1", AIToolLoop.UnknownTool, true);
        Assert.Empty(probe.ToolRuns);
        Assert.Equal([new AIToolExchange(unknown, refusal)], outcome.Exchanges);
        Assert.Equal(2, probe.Requests.Count);
        Assert.Equal(new AIChatMessage(AIChatRole.User, [new AIContentBlock.ToolResult(refusal)]),
            probe.Requests[1].Messages[^1]);
        Assert.Equal("Sorry.", outcome.Text);
    }

    [Fact]
    public async Task TextOnlyStepWithoutStopIsAnAnswer()
    {
        var probe = new Probe();
        var loop = new AIToolLoop(Tools, nativeTools: true);
        var outcome = await probe.RunAsync(loop, _ => [Text("Hel"), Text("lo")]);

        Assert.Equal(new AIToolLoopOutcome("Hello", [], false), outcome);
        Assert.Single(probe.Requests);
        Assert.Equal(
        [
            new AIToolLoopEvent.Text("Hel"), new AIToolLoopEvent.Text("lo"), new AIToolLoopEvent.Finished("Hello"),
        ], probe.Events);
    }

    /// <summary>An Anthropic body with one complete tool_use block to <paramref name="name"/>, then nothing: no
    /// <c>message_delta</c>, no <c>message_stop</c>.</summary>
    private static string AnthropicToolBlock(string name) =>
        "event: content_block_start\n"
        + "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"call_1\","
        + $"\"name\":\"{name}\",\"input\":{{}}}}}}\n\n"
        + "event: content_block_delta\n"
        + "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"input_json_delta\","
        + "\"partial_json\":\"{\\\"path\\\":\\\"a.swift\\\"}\"}}\n\n"
        + "event: content_block_stop\n"
        + "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n\n";

    private static StubReply EventStream(string body) => new()
    {
        Body = Encoding.UTF8.GetBytes(body),
        Headers = new Dictionary<string, string> { ["Content-Type"] = "text/event-stream" },
    };

    [Fact]
    public async Task NativeStepWithoutStopIsCutOff()
    {
        using var stub = new StubHandler(_ => EventStream(AnthropicToolBlock("read_file")));
        var client = new AIChatClient(AIProvider.Anthropic, "sk-test", client: stub.Client);
        var runs = 0;
        var loop = new AIToolLoop(Tools, nativeTools: true);
        var error = await Assert.ThrowsAsync<AIToolLoopError>(() => loop.RunAsync(
            Request,
            (request, token) => client.Events(request, token),
            (call, _) =>
            {
                Interlocked.Increment(ref runs);
                return Task.FromResult(new AIToolResult(call.Id, "file text", false));
            },
            _ => Task.CompletedTask,
            Ct));
        Assert.Equal(AIToolLoopError.CutOff(), error);
        Assert.Equal(0, runs);
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task ClientRefusesAnUnofferedTool()
    {
        using var stub = new StubHandler(_ => EventStream(AnthropicToolBlock("delete_branch")));
        var client = new AIChatClient(AIProvider.Anthropic, "sk-test", client: stub.Client);
        var request = Request with { Tools = Tools };
        var error = await Assert.ThrowsAsync<AIClientError>(async () =>
        {
            await foreach (var _ in client.Events(request, Ct))
            {
            }
        });
        Assert.Equal(AIClientError.InvalidResponse("The model called a tool that was not offered."), error);
    }

    // MARK: - Text-tool protocol

    [Fact]
    public void TextProtocolParse()
    {
        Assert.Equal(new AITextToolProtocol.Reply.Answer("Plain answer."),
            AITextToolProtocol.Parse("Plain answer.", Names, "t"));
        const string valid = "Sure.\n```tool\n{\"arguments\": {\"b\": 1, \"a\": \"x\"}, \"tool\": \"read_file\"}\n```";
        Assert.Equal(new AITextToolProtocol.Reply.Call(new AIToolCall("t", "read_file", "{\"a\":\"x\",\"b\":1}")),
            AITextToolProtocol.Parse(valid, Names, "t"));
        const string unknown = "```tool\n{\"tool\": \"delete_branch\", \"arguments\": {}}\n```";
        Assert.Equal(new AITextToolProtocol.Reply.Invalid("That tool is not offered."),
            AITextToolProtocol.Parse(unknown, Names, "t"));
        const string two = "```tool\n{\"tool\": \"read_file\", \"arguments\": {}}\n```\n"
                           + "```tool\n{\"tool\": \"read_file\", \"arguments\": {}}\n```";
        Assert.Equal(new AITextToolProtocol.Reply.Invalid("Call one tool per reply."),
            AITextToolProtocol.Parse(two, Names, "t"));
        // Windows: a repeated key is refused, never read as either value.
        const string repeated = "```tool\n{\"tool\": \"read_file\", \"tool\": \"read_file\", \"arguments\": {}}\n```";
        Assert.IsType<AITextToolProtocol.Reply.Invalid>(AITextToolProtocol.Parse(repeated, Names, "t"));
    }

    [Fact]
    public async Task TextProtocolLoop()
    {
        var probe = new Probe();
        var loop = new AIToolLoop(Tools, nativeTools: false);
        var outcome = await probe.RunAsync(loop, step => step == 1
            ? [Text("```tool\n{\"tool\": \"read_file\", "), Text("\"arguments\": {\"path\": \"a.swift\"}}\n```")]
            : [Text("It reads a.")]);

        var call = new AIToolCall("text-1", "read_file", "{\"path\":\"a.swift\"}");
        Assert.Equal([call], probe.ToolRuns);
        Assert.Equal("It reads a.", outcome.Text);
        Assert.Equal([new AIToolExchange(call, new AIToolResult("text-1", "file text", false))], outcome.Exchanges);

        var requests = probe.Requests;
        Assert.Equal(2, requests.Count);
        Assert.All(requests, request => Assert.Empty(request.Tools));
        Assert.All(requests, request =>
            Assert.Contains(AITextToolProtocol.SystemSection(Tools), request.System, StringComparison.Ordinal));
        var messages = requests[^1].Messages;
        Assert.All(messages, message => Assert.All(message.Blocks, block => Assert.IsType<AIContentBlock.Text>(block)));
        Assert.Equal([AIChatRole.User, AIChatRole.Assistant, AIChatRole.User], messages.Select(message => message.Role));
        Assert.Equal(AITextToolProtocol.CallText(call), messages[1].Text);
        var result = messages[2].Text;
        Assert.StartsWith("Result of the tool read_file call:", result, StringComparison.Ordinal);
        Assert.Contains("BEGIN DATA ", result, StringComparison.Ordinal);
        Assert.Contains("file text\nEND DATA ", result, StringComparison.Ordinal);
    }

    // MARK: - Cancellation (Windows)

    [Fact]
    public async Task CancellingStopsAStepAndAToolAndNothingIsSentAfter()
    {
        // A step that waits for the token: the cancel ends it, and the loop never takes it for an answer.
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var loop = new AIToolLoop(Tools, nativeTools: true);
            var started = new TaskCompletionSource();
            var run = loop.RunAsync(Request, (_, token) => Waiting(started, token),
                (call, _) => Task.FromResult(new AIToolResult(call.Id, "x", false)), _ => Task.CompletedTask,
                cancel.Token);
            await started.Task.WaitAsync(Ct);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }

        // A tool that runs until the cancel: its late answer is never sent, and no further step starts.
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var loop = new AIToolLoop(Tools, nativeTools: true);
            var steps = 0;
            var toolStarted = new TaskCompletionSource();
            var events = new List<AIToolLoopEvent>();
            var run = loop.RunAsync(
                Request,
                (_, _) =>
                {
                    Interlocked.Increment(ref steps);
                    IReadOnlyList<AIStreamEvent> reply = [ToolCall(Call("c1")), Stop(ToolUse)];
                    return reply.ToAsyncEnumerable();
                },
                async (call, token) =>
                {
                    toolStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, token);
                    }
                    catch (OperationCanceledException)
                    {
                        // A tool answers even when cancelled (AIGitTools does); the loop must not send it.
                    }

                    return new AIToolResult(call.Id, "late answer", false);
                },
                loopEvent =>
                {
                    lock (events)
                        events.Add(loopEvent);
                    return Task.CompletedTask;
                },
                cancel.Token);
            await toolStarted.Task.WaitAsync(Ct);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.Equal(1, steps);
            lock (events)
            {
                Assert.DoesNotContain(events, loopEvent =>
                    loopEvent is AIToolLoopEvent.ToolResult result && result.Result.Content == "late answer");
                Assert.DoesNotContain(events, loopEvent => loopEvent is AIToolLoopEvent.Finished);
            }
        }
    }

    private static async IAsyncEnumerable<AIStreamEvent> Waiting(
        TaskCompletionSource started, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        yield return Text("Look");
        started.TrySetResult();
        await Task.Delay(Timeout.Infinite, token);
        yield return Stop(EndTurn);
    }

    // MARK: - Request bodies (provider contract)

    /// <summary>A tool turn: the assistant called a tool, and the user message holds text before the result, so the
    /// Anthropic body must move the result first.</summary>
    private static readonly AIChatRequest ToolTurn = new(
        "m-1", "Be brief.",
        [
            new AIChatMessage(AIChatRole.User, "Why?"),
            new AIChatMessage(AIChatRole.Assistant,
                [new AIContentBlock.Text("Let me look."), new AIContentBlock.ToolUse(Call("call_1"))]),
            new AIChatMessage(AIChatRole.User,
            [
                new AIContentBlock.Text("Also check b."),
                new AIContentBlock.ToolResult(new AIToolResult("call_1", "file text", true)),
            ]),
        ],
        tools: Tools);

    [Theory]
    [InlineData(AIProvider.OpenAI)]
    [InlineData(AIProvider.Anthropic)]
    public async Task ToolTurnRequestBody(AIProvider provider)
    {
        // A text-only answer with no finish_reason / stop_reason, ended by [DONE] / message_stop.
        var sse = provider == AIProvider.Anthropic
            ? "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":"
              + "\"text_delta\",\"text\":\"Hello\"}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n"
            : "data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}\n\ndata: [DONE]\n\n";
        using var stub = new StubHandler(_ => EventStream(sse));
        var client = new AIChatClient(provider, "sk-test", client: stub.Client);

        var events = new List<AIStreamEvent>();
        await foreach (var streamEvent in client.Events(ToolTurn, Ct))
            events.Add(streamEvent);
        Assert.Equal([Text("Hello"), Stop(EndTurn)], events);

        using var body = JsonDocument.Parse(Assert.Single(stub.Requests).BodyText!);
        var root = body.RootElement;
        var messages = root.GetProperty("messages").EnumerateArray().ToList();
        var tool = root.GetProperty("tools")[0];

        if (provider == AIProvider.Anthropic)
        {
            Assert.Equal("Be brief.", root.GetProperty("system").GetString());
            Assert.Equal("read_file", tool.GetProperty("name").GetString());
            Assert.Equal(JsonValueKind.Object, tool.GetProperty("input_schema").ValueKind);
            Assert.Equal(3, messages.Count);
            var assistant = messages[1].GetProperty("content").EnumerateArray().ToList();
            Assert.Equal(["text", "tool_use"], assistant.Select(block => block.GetProperty("type").GetString()));
            Assert.Equal("call_1", assistant[1].GetProperty("id").GetString());
            Assert.Equal("read_file", assistant[1].GetProperty("name").GetString());
            Assert.Equal("{\"path\":\"a.swift\"}", assistant[1].GetProperty("input").GetRawText());
            Assert.Equal("user", messages[2].GetProperty("role").GetString());
            var user = messages[2].GetProperty("content").EnumerateArray().ToList();
            Assert.Equal(["tool_result", "text"], user.Select(block => block.GetProperty("type").GetString()));
            Assert.Equal("call_1", user[0].GetProperty("tool_use_id").GetString());
            Assert.Equal("file text", user[0].GetProperty("content").GetString());
            Assert.True(user[0].GetProperty("is_error").GetBoolean());
            Assert.Equal("Also check b.", user[1].GetProperty("text").GetString());
        }
        else
        {
            Assert.Equal("function", tool.GetProperty("type").GetString());
            var function = tool.GetProperty("function");
            Assert.Equal("read_file", function.GetProperty("name").GetString());
            Assert.Equal(JsonValueKind.Object, function.GetProperty("parameters").ValueKind);
            Assert.Equal(["system", "user", "assistant", "tool", "user"],
                messages.Select(message => message.GetProperty("role").GetString()));
            Assert.Equal("Let me look.", messages[2].GetProperty("content").GetString());
            var calls = messages[2].GetProperty("tool_calls").EnumerateArray().ToList();
            Assert.Single(calls);
            Assert.Equal("call_1", calls[0].GetProperty("id").GetString());
            Assert.Equal("function", calls[0].GetProperty("type").GetString());
            var called = calls[0].GetProperty("function");
            Assert.Equal("read_file", called.GetProperty("name").GetString());
            // The arguments go as a JSON string.
            Assert.Equal("{\"path\":\"a.swift\"}", called.GetProperty("arguments").GetString());
            Assert.Equal("call_1", messages[3].GetProperty("tool_call_id").GetString());
            Assert.Equal("file text", messages[3].GetProperty("content").GetString());
            Assert.Equal("Also check b.", messages[4].GetProperty("content").GetString());
        }
    }

    private static string Describe(AIContentBlock block) => block switch
    {
        AIContentBlock.Text text => text.Value,
        AIContentBlock.ToolUse use => use.Call.InputJSON,
        AIContentBlock.ToolResult result => result.Result.Content,
        _ => "",
    };
}
