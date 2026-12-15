// The tool loop of one chat turn (ported from Dblore's `AIAssistantViewModel+Tools`): stream a step, run the tools it
// calls, send the results back and continue, at most `MaxSteps` requests. Native tool calls when the provider has them,
// else the text-tool protocol (`AITextToolProtocol`), chosen once per turn. The loop does no I/O itself: the caller
// passes the step (a request to its events), the tool runner and an event callback. Tool calls are model output and
// tool output is repository text: untrusted data, sent back in data blocks, never followed. Ported from
// AIToolLoop.swift at ee39bcc.
//
// Windows: Swift's enums with values are closed record hierarchies and the error an exception. Cancellation is the
// `CancellationToken` passed to `RunAsync`: it goes to every step and tool run, and the loop throws
// `OperationCanceledException` as soon as it sees it (a cancelled step never passes for an answer; a tool's answer
// that came back after it is never sent).

namespace Histq.Core;

/// <summary>What the loop reports while a turn runs.</summary>
public abstract record AIToolLoopEvent
{
    private AIToolLoopEvent()
    {
    }

    /// <summary>A piece of the current step's text (in the text protocol, a tool block is streamed as text
    /// too).</summary>
    public sealed record Text(string Value) : AIToolLoopEvent;

    /// <summary>A call the loop answers next (run or refused).</summary>
    public sealed record ToolCall(AIToolCall Call) : AIToolLoopEvent;

    /// <summary>The answer to <paramref name="Call"/> (the tool's own output, or a fixed app sentence when
    /// refused).</summary>
    public sealed record ToolResult(AIToolCall Call, AIToolResult Result) : AIToolLoopEvent;

    /// <summary>The turn hit the step limit; the note is app text.</summary>
    public sealed record StepLimit(string Note) : AIToolLoopEvent;

    /// <summary>The turn ended with this final text.</summary>
    public sealed record Finished(string Value) : AIToolLoopEvent;
}

/// <summary>One tool call of a turn and its answer, for saving.</summary>
public sealed record AIToolExchange(AIToolCall Call, AIToolResult Result);

/// <summary>How a turn ended.</summary>
/// <param name="Text">The last step's answer; at the step limit, its text (native only) and the step-limit note.</param>
/// <param name="Exchanges">Every call of the turn with its answer, in order.</param>
/// <param name="StepLimited">True when the turn stopped at the step limit.</param>
public sealed record AIToolLoopOutcome(string Text, IReadOnlyList<AIToolExchange> Exchanges, bool StepLimited)
{
    public bool Equals(AIToolLoopOutcome? other) =>
        other is not null && string.Equals(Text, other.Text, StringComparison.Ordinal)
        && Exchanges.SequenceEqual(other.Exchanges) && StepLimited == other.StepLimited;

    public override int GetHashCode() =>
        HashCode.Combine(StringComparer.Ordinal.GetHashCode(Text), Exchanges.Count, StepLimited);
}

/// <summary>The cases of <see cref="AIToolLoopError"/>.</summary>
public enum AIToolLoopErrorKind
{
    /// <summary>A step streamed a tool call (or was still assembling one) and ended with no stop.</summary>
    CutOff,

    /// <summary>Two tool calls of the turn have the same id.</summary>
    DuplicateCallId,
}

/// <summary>Why a turn ended without an answer. Equal when the kinds are; <see cref="Exception.Message"/> is the Mac's
/// description.</summary>
public sealed class AIToolLoopError : Exception, IEquatable<AIToolLoopError>
{
    private AIToolLoopError(AIToolLoopErrorKind kind, string message)
        : base(message)
    {
        Kind = kind;
    }

    public AIToolLoopErrorKind Kind { get; }

    public static AIToolLoopError CutOff() =>
        new(AIToolLoopErrorKind.CutOff, "The answer ended before its tool call was complete.");

    public static AIToolLoopError DuplicateCallId() =>
        new(AIToolLoopErrorKind.DuplicateCallId, "The model sent two tool calls with the same id.");

    public bool Equals(AIToolLoopError? other) => other is not null && Kind == other.Kind;

    public override bool Equals(object? obj) => Equals(obj as AIToolLoopError);

    public override int GetHashCode() => Kind.GetHashCode();

    public override string ToString() => $"AIToolLoopError.{Kind}: {Message}";
}

public sealed class AIToolLoop
{
    // The error results the model gets for a call the app does not run (fixed app sentences).
    public const string UnknownTool = "That tool is not offered.";
    public const string TooManyCalls = "Too many tool calls in one step; this one was not run. Call it again if needed.";
    public const string BudgetUsedUp = "Tool output budget used up; answer from what you have.";
    public const string StepLimited = "The step limit was reached; this call was not run.";

    public AIToolLoop(
        IReadOnlyList<AIToolSpec> tools, bool nativeTools, int maxSteps = 10, int maxCallsPerStep = 4,
        int outputBudget = 4 * AIPrompts.DiffBudget)
    {
        Tools = tools;
        NativeTools = nativeTools;
        MaxSteps = Math.Max(1, maxSteps);
        MaxCallsPerStep = maxCallsPerStep;
        OutputBudget = outputBudget;
    }

    public IReadOnlyList<AIToolSpec> Tools { get; }

    /// <summary>Native tool calls (<c>AIProvider.SupportsNativeTools</c>), else the text-tool protocol.</summary>
    public bool NativeTools { get; }

    public int MaxSteps { get; }

    public int MaxCallsPerStep { get; }

    /// <summary>Characters of tool output one turn sends back in total.</summary>
    public int OutputBudget { get; }

    /// <summary>
    /// Runs one turn from <paramref name="request"/> (its tools are replaced by this loop's). Each step streams
    /// <paramref name="step"/>'s events to <paramref name="onEvent"/> and ends on an answer without tool calls, an
    /// error, cancellation (<see cref="OperationCanceledException"/>) or the step limit: <paramref name="step"/> is
    /// called at most <see cref="MaxSteps"/> times, and the calls of the last step are not run. A step that streamed a
    /// tool call must end with a stop (<see cref="AIToolLoopErrorKind.CutOff"/>); a text-only step without one is an
    /// answer. Duplicate call ids end the turn before anything of that step runs.
    /// </summary>
    public async Task<AIToolLoopOutcome> RunAsync(
        AIChatRequest request,
        Func<AIChatRequest, CancellationToken, IAsyncEnumerable<AIStreamEvent>> step,
        Func<AIToolCall, CancellationToken, Task<AIToolResult>> runTool,
        Func<AIToolLoopEvent, Task> onEvent,
        CancellationToken ct = default)
    {
        var names = Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var current = NativeTools
            ? request with { Tools = Tools }
            : request with
            {
                Tools = [],
                System = request.System + "\n\n" + AITextToolProtocol.SystemSection(Tools),
                Messages = AITextToolProtocol.PlainMessages(request.Messages, names),
            };
        var exchanges = new List<AIToolExchange>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var used = 0;
        var budgetUsedUp = false;

        for (var number = 1; number <= MaxSteps; number++)
        {
            ct.ThrowIfCancellationRequested();
            var reply = "";
            var streamed = new List<AIToolCall>();
            AIStopReason? stop = null;
            await foreach (var streamEvent in step(current, ct).WithCancellation(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                switch (streamEvent)
                {
                    case AIStreamEvent.Text text:
                        reply += text.Value;
                        await onEvent(new AIToolLoopEvent.Text(text.Value)).ConfigureAwait(false);
                        break;
                    case AIStreamEvent.ToolCall call:
                        streamed.Add(call.Call);
                        break;
                    case AIStreamEvent.Stop end:
                        stop ??= end.Reason;
                        break;
                }
            }

            // A cancelled stream may end quietly: never take it for an answer.
            ct.ThrowIfCancellationRequested();

            // The calls of the step; `invalid` is the text protocol's refusal of a broken tool block.
            var calls = new List<AIToolCall>();
            string? invalid = null;
            if (NativeTools)
            {
                if (streamed.Count > 0 && stop is null)
                    throw AIToolLoopError.CutOff();
                calls = streamed;
            }
            else
            {
                switch (AITextToolProtocol.Parse(reply, names, $"text-{number}"))
                {
                    case AITextToolProtocol.Reply.Call call:
                        calls = [call.ToolCall];
                        break;
                    case AITextToolProtocol.Reply.Invalid refused:
                        invalid = refused.Reason;
                        break;
                }
            }

            if (calls.Count == 0 && invalid is null)
                return await FinishAsync(reply, exchanges, onEvent).ConfigureAwait(false);
            if (calls.Any(call => !seen.Add(call.Id)))
                throw AIToolLoopError.DuplicateCallId();

            if (number >= MaxSteps)
            {
                foreach (var call in calls)
                    await AnswerAsync(call, StepLimited, exchanges, onEvent).ConfigureAwait(false);
                var note = AIPrompts.ToolStepLimit(MaxSteps);
                await onEvent(new AIToolLoopEvent.StepLimit(note)).ConfigureAwait(false);
                var kept = NativeTools && !string.IsNullOrWhiteSpace(reply) ? reply + "\n\n" : "";
                return await FinishAsync(kept + note, exchanges, onEvent, stepLimited: true).ConfigureAwait(false);
            }

            // Each result as sent: the tool's output in a data block, an app sentence as it is.
            var sent = new List<AIToolResult>();
            for (var index = 0; index < calls.Count; index++)
            {
                var call = calls[index];
                var refusal = index >= MaxCallsPerStep ? TooManyCalls
                    : !names.Contains(call.Name) ? UnknownTool
                    : budgetUsedUp || used >= OutputBudget ? BudgetUsedUp
                    : null;
                if (refusal is not null)
                {
                    sent.Add(await AnswerAsync(call, refusal, exchanges, onEvent).ConfigureAwait(false));
                    continue;
                }

                await onEvent(new AIToolLoopEvent.ToolCall(call)).ConfigureAwait(false);
                var output = await runTool(call, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var size = AIPrompts.CharacterCount(output.Content);
                if (used + size > OutputBudget)
                {
                    budgetUsedUp = true;
                    sent.Add(await AnswerAsync(call, BudgetUsedUp, exchanges, onEvent, announced: true)
                        .ConfigureAwait(false));
                    continue;
                }

                used += size;
                var result = new AIToolResult(call.Id, output.Content, output.IsError);
                exchanges.Add(new AIToolExchange(call, result));
                await onEvent(new AIToolLoopEvent.ToolResult(call, result)).ConfigureAwait(false);
                sent.Add(NativeTools
                    ? new AIToolResult(call.Id, AIPrompts.ToolOutputContent(result.Content), result.IsError)
                    : result);
            }

            var messages = current.Messages.ToList();
            if (NativeTools)
            {
                var blocks = new List<AIContentBlock>();
                if (!string.IsNullOrWhiteSpace(reply))
                    blocks.Add(new AIContentBlock.Text(reply));
                blocks.AddRange(calls.Select(call => new AIContentBlock.ToolUse(call)));
                messages.Add(new AIChatMessage(AIChatRole.Assistant, blocks));
                messages.Add(new AIChatMessage(AIChatRole.User,
                    sent.Select(result => (AIContentBlock)new AIContentBlock.ToolResult(result)).ToList()));
            }
            else if (calls.Count > 0 && sent.Count > 0)
            {
                messages.Add(new AIChatMessage(AIChatRole.Assistant, AITextToolProtocol.CallText(calls[0])));
                messages.Add(new AIChatMessage(AIChatRole.User,
                    AITextToolProtocol.ResultText(calls[0], sent[0], names)));
            }
            else if (invalid is not null)
            {
                var result = new AIToolResult($"text-{number}", invalid, true);
                messages.Add(new AIChatMessage(AIChatRole.Assistant, reply));
                messages.Add(new AIChatMessage(AIChatRole.User, AITextToolProtocol.ResultText(null, result, names)));
            }

            current = current with { Messages = messages };
        }

        // Unreachable: the last step returns above.
        return await FinishAsync("", exchanges, onEvent).ConfigureAwait(false);
    }

    /// <summary>Answers <paramref name="call"/> with the error result <paramref name="error"/> without running it, and
    /// reports it.</summary>
    private static async Task<AIToolResult> AnswerAsync(
        AIToolCall call, string error, List<AIToolExchange> exchanges, Func<AIToolLoopEvent, Task> onEvent,
        bool announced = false)
    {
        if (!announced)
            await onEvent(new AIToolLoopEvent.ToolCall(call)).ConfigureAwait(false);
        var result = new AIToolResult(call.Id, error, true);
        exchanges.Add(new AIToolExchange(call, result));
        await onEvent(new AIToolLoopEvent.ToolResult(call, result)).ConfigureAwait(false);
        return result;
    }

    private static async Task<AIToolLoopOutcome> FinishAsync(
        string text, List<AIToolExchange> exchanges, Func<AIToolLoopEvent, Task> onEvent, bool stepLimited = false)
    {
        await onEvent(new AIToolLoopEvent.Finished(text)).ConfigureAwait(false);
        return new AIToolLoopOutcome(text, exchanges.ToList(), stepLimited);
    }
}
