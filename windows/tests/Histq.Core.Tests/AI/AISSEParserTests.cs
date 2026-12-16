// Ported from AISSEParserTests.swift at ee39bcc. Key feature tests for the SSE parser: the answer text is assembled the
// same however the network cuts the stream into chunks (inside an event, a line, a CRLF or a UTF-8 character), for both
// wire formats, with CRLF line endings, keepalive comments and the end-of-stream event; and tool calls are assembled the
// same way, with their caps, offered names and JSON object check. Swift's `StreamCase` is a (wire, CRLF) pair whose
// payload is the wire's stream.
using System.Text;
using System.Text.Json;

namespace Histq.Core.Tests;

public sealed class AISSEParserTests
{
    private const string ChatStream = """
        : keepalive

        data: {"choices":[{"index":0,"delta":{"role":"assistant","content":""}}]}

        data: {"choices":[{"index":0,"delta":{"content":"Fix the "}}]}

        data: {"choices":[{"index":0,"delta":{"content":"café ✓"}}]}

        data: {"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

        data: {"choices":[],"usage":{"total_tokens":5}}

        data: [DONE]


        """;

    private const string AnthropicStream = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_1","role":"assistant","content":[]}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: ping
        data: {"type": "ping"}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Fix the "}}

        : keepalive

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"café ✓"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"}}

        event: message_stop
        data: {"type":"message_stop"}


        """;

    /// <summary>One tool call after some text, its arguments in three pieces with unsorted keys and a multi-byte
    /// character; a later chat fragment's null id and name must not overwrite the first ones.</summary>
    private const string ChatToolStream = """
        data: {"choices":[{"index":0,"delta":{"role":"assistant","content":"Let me look."}}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"read_file","arguments":""}}]}}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":null,"function":{"arguments":"{\"pa"}}]}}]}

        : keepalive

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"name":null,"arguments":"th\":\"café.swift\","}}]}}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"line\":3}"}}]}}]}

        data: {"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}

        data: [DONE]


        """;

    private const string AnthropicToolStream = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_1","role":"assistant","content":[]}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Let me look."}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: content_block_start
        data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"call_1","name":"read_file","input":{}}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"pa"}}

        : keepalive

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"th\":\"café.swift\","}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"\"line\":3}"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":1}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":20}}

        event: message_stop
        data: {"type":"message_stop"}


        """;

    private static readonly string[] ToolNames = ["read_file"];

    public static TheoryData<AIWire, bool> Cases => new()
    {
        { AIWire.ChatCompletions, false },
        { AIWire.ChatCompletions, true },
        { AIWire.AnthropicMessages, false },
        { AIWire.AnthropicMessages, true },
    };

    public static TheoryData<AIWire> Wires => new() { AIWire.ChatCompletions, AIWire.AnthropicMessages };

    /// <summary>The payload's UTF-8 bytes, its line ends CRLF when <paramref name="crlf"/>. The raw strings' line ends
    /// are the source file's, so they are made LF first.</summary>
    private static byte[] Bytes(string payload, bool crlf)
    {
        var lf = payload.ReplaceLineEndings("\n");
        return Encoding.UTF8.GetBytes(crlf ? lf.Replace("\n", "\r\n", StringComparison.Ordinal) : lf);
    }

    /// <summary>Feeds <paramref name="bytes"/> cut at <paramref name="cuts"/> (sorted offsets), then ends the body;
    /// returns the joined text and the deltas. <paramref name="toolNames"/> turns on tool call assembly.</summary>
    private static (string Text, List<AIStreamDelta> Deltas) Parse(
        byte[] bytes, AIWire wire, IEnumerable<int> cuts, IEnumerable<string>? toolNames = null)
    {
        var parser = new AISSEParser(wire, toolNames);
        var deltas = new List<AIStreamDelta>();
        var start = 0;
        foreach (var cut in cuts.Append(bytes.Length))
        {
            deltas.AddRange(parser.Consume(bytes.AsSpan(start, cut - start)));
            start = cut;
        }

        deltas.AddRange(parser.Finish());
        var text = string.Concat(deltas.OfType<AIStreamDelta.Text>().Select(piece => piece.Value));
        return (text, deltas);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheTextIsAssembledTheSameWhenTheStreamIsCutAtAnyByteForBothWires(AIWire wire, bool crlf)
    {
        var bytes = Bytes(wire == AIWire.ChatCompletions ? ChatStream : AnthropicStream, crlf);
        var whole = Parse(bytes, wire, []);
        Assert.Equal("Fix the café ✓", whole.Text);
        Assert.Equal(new AIStreamDelta.Done(), whole.Deltas[^1]);
        Assert.Single(whole.Deltas, delta => delta is AIStreamDelta.Done);

        for (var cut = 1; cut < bytes.Length; cut++)
            Assert.True(whole.Deltas.SequenceEqual(Parse(bytes, wire, [cut]).Deltas), $"cut at byte {cut}");
        var byteByByte = Parse(bytes, wire, Enumerable.Range(1, bytes.Length - 1));
        Assert.Equal(whole.Deltas, byteByByte.Deltas);
    }

    [Fact]
    public void DoneEndsTheStreamRightWhereItComesAndAnUnterminatedLastEventIsStillDispatched()
    {
        var done = Parse(
            Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"a\"}}]}\n\ndata: [DONE]\n\n"),
            AIWire.ChatCompletions, []);
        Assert.Equal([new AIStreamDelta.Text("a"), new AIStreamDelta.Done()], done.Deltas);

        var cutOff = Parse(
            Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"b\"}}]}"), AIWire.ChatCompletions, []);
        Assert.Equal([new AIStreamDelta.Text("b")], cutOff.Deltas);
    }

    public static TheoryData<AIWire, string> ErrorEvents => new()
    {
        { AIWire.ChatCompletions, """data: {"error":{"message":"overloaded"}}""" },
        {
            AIWire.AnthropicMessages,
            "event: error\n" + """data: {"type":"error","error":{"type":"overloaded_error","message":"overloaded"}}"""
        },
    };

    [Theory]
    [MemberData(nameof(ErrorEvents))]
    public void AnErrorEventInTheStreamBecomesAProviderErrorOnBothWires(AIWire wire, string payload)
    {
        var error = Assert.Throws<AIStreamError>(() => Parse(Encoding.UTF8.GetBytes(payload + "\n\n"), wire, []));
        Assert.Equal(AIStreamError.Provider("overloaded"), error);
    }

    // Tool calls

    [Theory]
    [MemberData(nameof(Cases))]
    public void OneToolCallAssemblesTheSameWhenTheStreamIsCutAtAnyByteForBothWires(AIWire wire, bool crlf)
    {
        var bytes = Bytes(wire == AIWire.ChatCompletions ? ChatToolStream : AnthropicToolStream, crlf);
        var whole = Parse(bytes, wire, [], ToolNames);
        // Sorted keys, re-serialized from the parsed object: never the raw model text.
        var call = new AIToolCall("call_1", "read_file", """{"line":3,"path":"café.swift"}""");
        Assert.Equal(
            [
                new AIStreamDelta.Text("Let me look."), new AIStreamDelta.ToolCall(call),
                new AIStreamDelta.Stop(new AIStopReason.ToolUse()), new AIStreamDelta.Done(),
            ],
            whole.Deltas);

        for (var cut = 1; cut < bytes.Length; cut++)
            Assert.True(whole.Deltas.SequenceEqual(Parse(bytes, wire, [cut], ToolNames).Deltas), $"cut at byte {cut}");
        var byteByByte = Parse(bytes, wire, Enumerable.Range(1, bytes.Length - 1), ToolNames);
        Assert.Equal(whole.Deltas, byteByByte.Deltas);
    }

    /// <summary>One SSE event (with its blank line) whose data is <paramref name="value"/> as JSON.</summary>
    private static byte[] Event(object value, string? name = null) =>
        Encoding.UTF8.GetBytes((name is null ? "" : $"event: {name}\n") + $"data: {JsonSerializer.Serialize(value)}\n\n");

    /// <summary>A tool call to <paramref name="name"/> with <paramref name="input"/> as its whole arguments: the start
    /// (with the arguments) and the end.</summary>
    private static (byte[] Start, byte[] End) ToolCallEvents(AIWire wire, string input, string name = "read_file")
    {
        if (wire == AIWire.ChatCompletions)
        {
            var fragment = new Dictionary<string, object>
            {
                ["index"] = 0, ["id"] = "call_1", ["type"] = "function",
                ["function"] = new Dictionary<string, object> { ["name"] = name, ["arguments"] = input },
            };
            return (
                Event(new { choices = new[] { new { index = 0, delta = new { tool_calls = new[] { fragment } } } } }),
                Event(new { choices = new[] { new { index = 0, delta = new { }, finish_reason = "tool_calls" } } }));
        }

        var block = new { type = "tool_use", id = "call_1", name, input = new { } };
        var delta = new { type = "input_json_delta", partial_json = input };
        return (
            [
                .. Event(new { type = "content_block_start", index = 1, content_block = block }),
                .. Event(new { type = "content_block_delta", index = 1, delta }),
            ],
            Event(new { type = "content_block_stop", index = 1 }));
    }

    [Theory]
    [MemberData(nameof(Wires))]
    public void ToolArgumentsOver64KiBAreRefusedAsTheyArriveAndArgumentsAtTheCapAreAccepted(AIWire wire)
    {
        // `{"p":"…"}`: 8 bytes around the filler.
        var filler = AISSEParser.MaxToolInputBytes - 8;
        var atCap = "{\"p\":\"" + new string('x', filler) + "\"}";
        Assert.Equal(AISSEParser.MaxToolInputBytes, Encoding.UTF8.GetByteCount(atCap));
        var accepted = ToolCallEvents(wire, atCap);
        var whole = Parse([.. accepted.Start, .. accepted.End], wire, [], ToolNames);
        // Positive control: a call at the cap assembles.
        Assert.Equal(new AIStreamDelta.ToolCall(new AIToolCall("call_1", "read_file", atCap)), whole.Deltas[0]);

        var over = "{\"p\":\"" + new string('x', filler + 1) + "\"}";
        var refused = ToolCallEvents(wire, over);
        var parser = new AISSEParser(wire, ToolNames);
        // Refused while the arguments stream in, before the call ends.
        var error = Assert.Throws<AIStreamError>(() => parser.Consume(refused.Start));
        Assert.Equal(AIStreamError.InvalidToolCall("The model sent tool arguments over 64 KiB."), error);
    }

    [Theory]
    [MemberData(nameof(Wires))]
    public void ACallToAToolThatWasNotOfferedIsRefusedAtItsFirstFragmentForBothWires(AIWire wire)
    {
        var events = ToolCallEvents(wire, "{}", name: "delete_branch");
        var parser = new AISSEParser(wire, ToolNames);
        var error = Assert.Throws<AIStreamError>(() => parser.Consume(events.Start));
        Assert.Equal(AIStreamError.InvalidToolCall("The model called a tool that was not offered."), error);
    }

    [Theory]
    [MemberData(nameof(Wires))]
    public void AnEventWhoseDataLinesPassTheCapWithoutABlankLineIsRefusedAsTheyArrive(AIWire wire)
    {
        // Windows row (the Mac has no event cap). A 1024-byte data line counts 1024 (1023 + its line break), an empty
        // one counts 1: 1023 long lines and 1024 empty ones fill the cap exactly.
        var longLine = Encoding.UTF8.GetBytes("data: " + new string('x', 1023) + "\n");
        var emptyLine = "data:\n"u8.ToArray();
        var full = new List<byte>();
        for (var line = 0; line < AISSEParser.MaxEventBytes / 1024 - 1; line++)
            full.AddRange(longLine);
        for (var line = 0; line < 1024; line++)
            full.AddRange(emptyLine);

        var parser = new AISSEParser(wire);
        // Positive control: an event at the cap is buffered, and its blank line resets the count.
        Assert.Empty(parser.Consume([.. full]));
        Assert.Empty(parser.Consume("\n"u8));
        Assert.Empty(parser.Consume([.. full]));
        // One more empty data line, still no blank line: refused before it is buffered.
        var error = Assert.Throws<AIStreamError>(() => parser.Consume(emptyLine));
        Assert.Equal(AIStreamError.LineTooLong(), error);
    }

    public static TheoryData<AIWire, string> NonObjectInputs => new()
    {
        { AIWire.ChatCompletions, "[1]" },
        { AIWire.ChatCompletions, "\"x\"" },
        { AIWire.AnthropicMessages, "[1]" },
        { AIWire.AnthropicMessages, "\"x\"" },
        // A lone surrogate escape, which JSONSerialization refuses, in a value and in a key.
        { AIWire.ChatCompletions, """{"p":"\ud83d"}""" },
        { AIWire.AnthropicMessages, """{"\udc00":1}""" },
    };

    [Theory]
    [MemberData(nameof(NonObjectInputs))]
    public void ToolArgumentsThatAreNotAJsonObjectAreRefusedWhenTheCallEndsForBothWires(AIWire wire, string input)
    {
        var events = ToolCallEvents(wire, input);
        var parser = new AISSEParser(wire, ToolNames);
        Assert.Empty(parser.Consume(events.Start));
        var error = Assert.Throws<AIStreamError>(() => parser.Consume(events.End));
        Assert.Equal(
            AIStreamError.InvalidToolCall("The model sent tool arguments that are not a JSON object."), error);
    }

    public static TheoryData<AIWire, string> LoneSurrogateStreams => new()
    {
        // A valid tool fragment before the bad one: no part of the event may be applied.
        {
            AIWire.ChatCompletions,
            """
            data: {"choices":[{"index":0,"delta":{"content":"no","tool_calls":[{"index":0,"id":"call_1","function":{"name":"read_file","arguments":"{"}},{"index":1,"id":"\ud83d","function":{"name":"read_file"}}]}}]}

            data: {"\udc00":1,"choices":[{"index":0,"delta":{"content":"no"}}]}

            data: {"choices":[{"index":0,"delta":{"content":"ok"}}]}

            data: [DONE]


            """
        },
        {
            AIWire.AnthropicMessages,
            """
            event: content_block_start
            data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"\ud83d","name":"read_file"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"no\udc00"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}

            event: message_stop
            data: {"type":"message_stop"}


            """
        },
    };

    /// <summary>JSONSerialization refuses a lone surrogate escape anywhere in an event, so the Mac ignores the whole
    /// event; JsonDocument parses it but throws when such a string or key is read.</summary>
    [Theory]
    [MemberData(nameof(LoneSurrogateStreams))]
    public void AnEventWithALoneSurrogateEscapeIsIgnoredWholeAndLeavesNoPendingToolCall(AIWire wire, string stream)
    {
        var parsed = Parse(Bytes(stream, crlf: false), wire, [], ToolNames);
        Assert.Equal(
            [
                new AIStreamDelta.Text("ok"), new AIStreamDelta.Stop(new AIStopReason.EndTurn()),
                new AIStreamDelta.Done(),
            ],
            parsed.Deltas);
    }

    [Fact]
    public void WithToolsOfferedATextOnlyChatCompletionsStreamEndingWithDoneAndNoFinishReasonIsAnAnswer()
    {
        const string stream = """
            data: {"choices":[{"index":0,"delta":{"content":"Hel"}}]}

            data: {"choices":[{"index":0,"delta":{"content":"lo"}}]}

            data: [DONE]


            """;
        var parsed = Parse(Bytes(stream, crlf: false), AIWire.ChatCompletions, [], ToolNames);
        Assert.Equal(
            [
                new AIStreamDelta.Text("Hel"), new AIStreamDelta.Text("lo"),
                new AIStreamDelta.Stop(new AIStopReason.EndTurn()), new AIStreamDelta.Done(),
            ],
            parsed.Deltas);
    }
}
