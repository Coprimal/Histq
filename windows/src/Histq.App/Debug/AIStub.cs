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
// `key not saved: <why>`) are run by QaAIRun; the result card's hooks (M9 task 9.6, Mac 21-49) `generate` (the commit
// box's Generate Message; `generate,amend` turns Amend on first and clicks once HEAD's message is in), `improve-message`
// (a reword row's Improve, with `-HistqRewordRow <n>`; its prompt is a commit message's, so it gets the same answer),
// `squash-message` (the squash's Generate, with `-HistqOpenSquash`; a commit message's answer too) and `pr-describe`
// (Create Pull Request's Generate, with `-HistqOpenCreatePR <branch>` and `-HistqGitHubStub YES`; a title line, a blank
// line and a short Markdown body) are clicked by their buttons' seam (AIHookButton) and driven by the card run
// (QaAICardRun in QaAIRun.cs) with `apply`, `cancel` (once the first words show), `regenerate` (once, on the first
// finish: `regenerate`), `close-tab` and `close-window` (as the card shows, before the send); the conflict editor's hooks
// (M9 task 10.4, Mac 21-40) `resolve` (Suggest Resolution: the result card; its answer is side A's text then side B's
// with LF breaks, after the reason block the prompt asks for), `resolve-all` (Suggest All: `batch finished ok=<n>
// failed=<m>` once every region ended; with `apply` Apply N and `apply-batch regions [...] error ...`, with `undo` then
// Undo AI and `unresolved <a>-><b>`) and `explain-conflict` (the tab's chat), each with `close-tab` / `close-window`
// (as the card shows, before the send) and Windows-only `excluded`, on the conflict `-HistqConflictRun <path>:state`
// opens, are clicked by their buttons' seam once the file's `.aiignore` check landed and driven by the conflict run
// (QaAIConflictRun in QaAIRun.cs); Catch Up's hooks (M9 task 11.4, Mac 38-40) `catch-up-selection` (the selection
// panel's Catch Up, 2+ selected commits; its seam) and `catch-up` (Summarize, or Send Anyway, pressed once it can send,
// after logging `catch-up commits=<n> bytes=<context UTF-8 bytes> tokens=<estimate>`) and Windows-only `ask-ai` (a
// failure toast's Ask AI, the first one whose button is shown and enabled; its seam) are driven by the chat hook run
// (QaAIChatHookRun in QaAIRun.cs), which opens Catch Up From Here itself (the Mac's sheet is opened by a click), selects
// the two rows, or commits from the commit box into the fixture's failing pre-commit hook (`ask-ai,typed`: with text
// typed into the box meanwhile, so the message goes with Ask AI); the other hooks come with the phases that port their
// buttons. Evidence goes to `<stateDir>\ai.log` (never a key).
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
// - The chat seams (Mac 135-163, AIChatModel.swift 495-530): every chat a stub run makes (`AIChatModel.Created`) logs
//   each turn's end, `chat finished ai <logName> chars <n>` (UTF-16 units), `chat failed ai <logName>: <error>` or,
//   Windows-only, `chat stopped ai <logName> chars <n>`; `-HistqAIChatSend <text>` is sent as a follow-up once the first
//   answer finishes (`chat-send "<text>"`). `-HistqAIChatAsk <text>` is taken by the chat run (QaAIChatRun in
//   QaAIRun.cs), which clicks the first tab's bubble and asks once the AI is ready (`chat-ask "<text>"`).
// - The setting card seams (M9 task 12.4, Mac 49-55 and 164-178, AIChatModel.swift 457-473): every settings entry a stub
//   run's chat adds (`AIChatModel.SettingEntryAdded`, raised as the turn inserts it) logs `setting proposed <id>
//   <value>` while it is a proposal, and Apply, Cancel and Open / Show in Settings log `setting applied <id>
//   <old>-><new>` (raw tool values), `setting apply refused <id>`, `setting cancelled <id>` and `setting reveal <path>`
//   (the catalog's ids, values and paths only, never the model's text). `-HistqAIChatCard apply|cancel|show` acts once
//   per launch on the first entry it can take (a proposal takes any action, another entry only `show`), on the next
//   dispatcher turn (the entry is added mid-drain), as the card's buttons do. Windows-only: `apply` also takes a
//   locked row's proposal (saved as `shown`, its card has no Apply), so the refusal path is logged. With
//   `-HistqAIChatAsk`, the setting card run (QaAISettingCardRun in QaAIRun.cs) records it.
// - The Explain hooks `explain` and `explain-wip` (Mac 21-49) are clicked by their buttons' seam (AIHookButton) once
//   shown and enabled; the explain run (QaAIExplainRun in QaAIRun.cs) selects HEAD or the WIP row so they show, and
//   does `cancel` (once the answer's first words show), `close-tab` and `close-window` (as on the Mac: right after the
//   click, before anything is sent). Windows additions: `close-tab-streaming` and `close-window-streaming` close once the
//   answer's first words show (stop on close mid-stream), and the hook `explain-unstaged` (no button: the explain run
//   does the WIP row's AI › Explain Unstaged itself).
// - Every line and capture queued is written before the process exits (at most 2 s), so a run that closes its window
//   keeps all of its bodies.
// - `-HistqAIStubTool` takes a `;`-separated list of `<name> <json>` calls (Windows addition, so one run tries every
//   path variant; a call's JSON holds no `;`): a chat request that offers tools and already holds n tool results gets
//   the list's call n + 1 (`stub tool-call <name> <n + 1>/<count>`), and once the list is used up the answer. The chat's
//   tool loop runs at most 9 calls in a turn (10 steps, the last step's calls are not run), so a list holds at most 9
//   calls for every one to run. One call alone behaves as on the Mac.
// - `-HistqAIStubAnswer <file.json>` is read once, on the first reply that needs it, only while the stub is on (a
//   state-dir run), and only a file of at most 256 KiB whose answer has at most 100,000 UTF-16 units; anything else is
//   ignored (`stub answer ignored: <why>`). Windows-only optional pacing, as strings (the Mac's string-to-string
//   object): `"chunkMs"` (1-1000, default 80) and `"eventsPerChunk"` (1-1000, default 1); either one cuts an answer's
//   stream on SSE event boundaries, that many events per chunk, one chunk per that many ms (the long answer of
//   `qa-data.sh ai-fixture` streams for about 20 s, faster than the chat's 50 ms throttle). Tool calls and answers
//   without pacing keep the Mac's 12 chunks at 80 ms.
// - Every chunk write is stamped (Stopwatch.GetTimestamp, the probes' clock): each stream's first and last write, its
//   chunks sent of its total and when it was stopped (StreamRecord, Streams()), and the last write of any stream
//   (LastChunkAt), for the chat probe's first words and Stop timings.
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Histq.App.AI.Chat;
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

    /// <summary>The answered streams, in call order (under <see cref="LogGate"/>; at most <see cref="MaxStreams"/>).</summary>
    private static readonly List<StreamRecord> s_streams = [];
    private static long s_lastChunkAt;
    private static string? s_chatAsk;
    private static string? s_chatSend;
    private static string? s_chatCard;

    private const int MaxStreams = 256;

    /// <summary>How long the process's exit waits for ai.log and the captures (<see cref="FlushAtExit"/>).</summary>
    private static readonly TimeSpan ExitFlushLimit = TimeSpan.FromSeconds(2);

    /// <summary>The <c>-HistqAIStubAnswer</c> file's limits.</summary>
    private const long MaxAnswerFileBytes = 256 * 1024;

    private const int MaxAnswerChars = 100_000;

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

    /// <summary>The HostingHttp requests since <see cref="Install"/> (counted whenever <c>-HistqAI</c>,
    /// <c>-HistqAIChatAsk</c> or the stub is given).</summary>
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
        if (QaAIFlags.HookGiven || QaAIFlags.StubGiven || QaAIFlags.ChatAskGiven)
        {
            Action<string, Uri, long, long, int>? inner = HostingHttp.RequestObserver;
            HostingHttp.RequestObserver = (method, url, start, end, status) =>
            {
                Interlocked.Increment(ref s_hosting);
                inner?.Invoke(method, url, start, end, status);
            };
        }

        if (IsEnabled)
        {
            AIHttp.Client = Client;
            s_chatAsk = QaAIFlags.ChatAsk;
            s_chatSend = QaAIFlags.ChatSend;
            s_chatCard = QaAIFlags.ChatCard;
            // Before any window: every chat of the run logs its turns (the layouts make the chats).
            AIChatModel.Created += OnChatCreated;
            AIChatModel.SettingEntryAdded += OnSettingEntryAdded;
            AIChatModel.SettingApplied += (id, old, value) => Log($"setting applied {id} {old}->{value}");
            AIChatModel.SettingApplyRefused += (id, _) => Log($"setting apply refused {id}");
            AIChatModel.SettingCancelled += id => Log($"setting cancelled {id}");
            AIChatModel.SettingRevealRequested += path => Log($"setting reveal {path}");
        }

        // Before the runs' own exit handlers (they register later): every line and capture is written first.
        if (paths.IsStateDirMode)
            AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushAtExit();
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

    /// <summary>The <c>-HistqAI</c> hook's button was clicked (<see cref="TakeSeam"/>). UI thread.</summary>
    internal static bool SeamTaken => s_seamTaken;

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

    // Chat seams.

    /// <summary>The <c>-HistqAIChatAsk</c> text (stub runs only; "" only expands the chat), once per launch. UI
    /// thread.</summary>
    internal static string? TakeChatAsk()
    {
        string? text = s_chatAsk;
        s_chatAsk = null;
        return text;
    }

    /// <summary>The <c>-HistqAIChatSend</c> text (stub runs only), once per launch. UI thread.</summary>
    internal static string? TakeChatSend()
    {
        string? text = s_chatSend;
        s_chatSend = null;
        return text;
    }

    /// <summary>What <c>-HistqAIChatCard</c> was taken for: the action and its entry; null until then. UI
    /// thread.</summary>
    internal static (string Action, Guid Entry)? ChatCardTaken { get; private set; }

    /// <summary>The <c>-HistqAIChatCard</c> action, once per launch, for a settings entry: a <paramref name="proposal"/>
    /// takes any action, another entry only <c>show</c>; Windows-only, a <paramref name="lockedProposal"/> (a locked
    /// row's proposal, saved as shown) <c>show</c> or <c>apply</c>. UI thread.</summary>
    internal static string? TakeChatCard(bool proposal, bool lockedProposal)
    {
        if (s_chatCard is not { } action
            || !(proposal || action == "show" || (lockedProposal && action == "apply")))
        {
            return null;
        }

        s_chatCard = null;
        return action;
    }

    /// <summary>A settings entry was added (UI thread, mid-drain): its <c>setting proposed</c> line while it waits for
    /// Apply, then the <c>-HistqAIChatCard</c> action on the next dispatcher turn, through the card's own model
    /// calls.</summary>
    private static void OnSettingEntryAdded(AIChatModel model, AIChatEntry entry, string id, string value)
    {
        bool proposal = entry.SettingState == AIChatSettingState.Proposed;
        if (proposal)
            Log($"setting proposed {id} {value}");
        bool lockedProposal = !proposal && !entry.IsError
            && string.Equals(entry.ToolCall?.Name, "propose_setting_change", StringComparison.Ordinal)
            && AISettingsCatalog.RowOf(id) is { Descriptor.Locked: true };
        if (TakeChatCard(proposal, lockedProposal) is not { } action)
            return;
        Guid entryId = entry.Id;
        ChatCardTaken = (action, entryId);
        bool queued = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()?.TryEnqueue(() =>
        {
            switch (action)
            {
                case "apply":
                    model.ApplySetting(entryId);
                    break;
                case "cancel":
                    model.CancelSetting(entryId);
                    break;
                default:
                    model.RevealSetting(entryId);
                    break;
            }
        }) == true;
        if (!queued)
            Log($"chat card {action} not queued");
    }

    private static void OnChatCreated(AIChatModel model) => model.TurnEnded += end => OnChatTurnEnded(model, end);

    /// <summary>A chat turn ended (UI thread): its <c>ai.log</c> line, then the <c>-HistqAIChatSend</c> follow-up after
    /// the first finished answer, sent as the composer sends it.</summary>
    private static void OnChatTurnEnded(AIChatModel model, AIChatTurnEnd end)
    {
        string detail = "ai " + end.LogName;
        string chars = end.ReplyLength.ToString(CultureInfo.InvariantCulture);
        switch (end.Outcome)
        {
            case AIChatTurnOutcome.Finished:
                Log($"chat finished {detail} chars {chars}");
                if (TakeChatSend() is { } text)
                {
                    Log($"chat-send {Quoted(text)}");
                    model.Draft = text;
                    model.Send();
                }

                break;
            case AIChatTurnOutcome.Failed:
                // The chat's own error text: a Core AI error's message (redacted) or AISetup.Describe, never a key.
                Log($"chat failed {detail}: {DisplayText.Sanitize(end.Error, 300)}");
                break;
            default:
                Log($"chat stopped {detail} chars {chars}");
                break;
        }
    }

    // Streams (Windows).

    /// <summary>The answered streams so far, oldest first. Any thread.</summary>
    internal static IReadOnlyList<StreamRecord> Streams()
    {
        lock (LogGate)
            return [.. s_streams];
    }

    /// <summary>The last chunk write of any stream (<see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>); 0 before
    /// the first.</summary>
    internal static long LastChunkAt => Interlocked.Read(ref s_lastChunkAt);

    private static StreamRecord AddStream(string kind, bool chat, AIWire wire, int total, int chunkMs)
    {
        lock (LogGate)
        {
            var record = new StreamRecord(s_streams.Count + 1, kind, chat, wire, total, chunkMs);
            if (s_streams.Count < MaxStreams)
                s_streams.Add(record);
            return record;
        }
    }

    /// <summary>One answered SSE stream: its kind (<c>tool-call</c> or <c>answer</c>), whether it answered a chat
    /// request, its chunks and the Stopwatch stamps of its first and last chunk write and of its stop (0: none). Written
    /// by the stream's reader, read by the probes; each field on its own.</summary>
    internal sealed class StreamRecord(int number, string kind, bool chat, AIWire wire, int total, int chunkMs)
    {
        private int _sent;
        private long _firstChunkAt;
        private long _lastChunkAt;
        private long _stoppedAt;

        internal int Number { get; } = number;

        internal string Kind { get; } = kind;

        internal bool Chat { get; } = chat;

        internal AIWire Wire { get; } = wire;

        internal int Total { get; } = total;

        internal int ChunkMs { get; } = chunkMs;

        internal int Sent => Volatile.Read(ref _sent);

        internal long FirstChunkAt => Interlocked.Read(ref _firstChunkAt);

        internal long LastChunkAt => Interlocked.Read(ref _lastChunkAt);

        internal long StoppedAt => Interlocked.Read(ref _stoppedAt);

        /// <summary>A chunk's first bytes went out at <paramref name="stamp"/>.</summary>
        internal void Wrote(long stamp)
        {
            Interlocked.CompareExchange(ref _firstChunkAt, stamp, 0);
            Interlocked.Exchange(ref _lastChunkAt, stamp);
            Interlocked.Exchange(ref s_lastChunkAt, stamp);
            Interlocked.Increment(ref _sent);
        }

        /// <summary>The reader dropped the stream before its end (a cancel) at <paramref name="stamp"/>.</summary>
        internal void Stopped(long stamp) => Interlocked.CompareExchange(ref _stoppedAt, stamp, 0);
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

    /// <summary>The process ends: waits (at most <see cref="ExitFlushLimit"/>) until every line logged and every
    /// request body captured is written, again while those writes queue more (a capture that failed logs its line), so
    /// no capture queued before the exit is lost. Any thread.</summary>
    private static void FlushAtExit()
    {
        long deadline = Environment.TickCount64 + (long)ExitFlushLimit.TotalMilliseconds;
        Task tail = FlushLogAsync();
        while (true)
        {
            long left = deadline - Environment.TickCount64;
            if (left <= 0)
                return;
            try
            {
                if (!tail.Wait(TimeSpan.FromMilliseconds(left)))
                    return;
            }
            catch (AggregateException)
            {
                // A write's own failures are traced or logged; the chain goes on.
            }

            Task next = FlushLogAsync();
            if (ReferenceEquals(next, tail))
                return;
            tail = next;
        }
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

    /// <summary><c>-HistqAIStubAnswer &lt;file.json&gt;</c> (<c>{"answer": "…", "reason": "…"}</c>, reason optional;
    /// Windows: <c>"chunkMs"</c> and <c>"eventsPerChunk"</c> optional): the text every chat request gets instead of the
    /// canned one, for screenshots without stub wording and the chat probe's long answer. Read on first use, only while
    /// the stub is on (a state-dir run).</summary>
    private static CustomAnswerFile? CustomAnswer => IsEnabled ? CustomAnswerRead.Value : null;

    private static readonly Lazy<CustomAnswerFile?> CustomAnswerRead = new(ReadCustomAnswer, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The <c>-HistqAIStubAnswer</c> file: its answer and reason, and its pacing (null: the Mac's 12 chunks at
    /// 80 ms).</summary>
    private sealed record CustomAnswerFile(string Answer, string? Reason, int? ChunkMs, int? EventsPerChunk);

    private static CustomAnswerFile? ReadCustomAnswer()
    {
        if (QaAIFlags.StubAnswer is not { } path)
            return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxAnswerFileBytes)
                return Ignored(info.Exists ? $"over {MaxAnswerFileBytes} bytes" : "no such file");
            // A string-to-string object only, as the Mac's cast.
            if (JsonNode.Parse(File.ReadAllBytes(path)) is not JsonObject json
                || json.Any(pair => pair.Value is not JsonValue value || !value.TryGetValue(out string? _))
                || Str(json, "answer") is not { } answer)
            {
                return Ignored("not a string-to-string object with an answer");
            }

            if (answer.Length > MaxAnswerChars)
                return Ignored($"the answer is over {MaxAnswerChars} characters");
            int? chunkMs = Pacing(json, "chunkMs");
            int? eventsPerChunk = Pacing(json, "eventsPerChunk");
            if (chunkMs == 0 || eventsPerChunk == 0)
                return Ignored("chunkMs and eventsPerChunk must be whole numbers from 1 to 1000");
            Log(string.Create(
                CultureInfo.InvariantCulture,
                $"stub answer {answer.Length} chars chunkMs {chunkMs?.ToString(CultureInfo.InvariantCulture) ?? "default"} eventsPerChunk {eventsPerChunk?.ToString(CultureInfo.InvariantCulture) ?? "default"}"));
            return new CustomAnswerFile(answer, Str(json, "reason"), chunkMs, eventsPerChunk);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or ArgumentException or NotSupportedException)
        {
            return Ignored(error.GetType().Name);
        }

        static CustomAnswerFile? Ignored(string why)
        {
            Log($"stub answer ignored: {why}");
            return null;
        }
    }

    /// <summary>A pacing key: null when absent, 0 when not a whole number from 1 to 1000.</summary>
    private static int? Pacing(JsonObject json, string key)
    {
        if (Str(json, key) is not { } text)
            return null;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value is >= 1 and <= 1000
            ? value
            : 0;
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

    /// <summary><c>-HistqAIStubTool '&lt;name&gt; &lt;json&gt;[;&lt;name&gt; &lt;json&gt;...]'</c>: the calls the stub
    /// makes instead of <c>git_log</c>, in order (arguments <c>{}</c> when none); empty without the flag.</summary>
    private static readonly IReadOnlyList<(string Name, string Arguments)> ScriptedTools = ReadScriptedTools();

    /// <summary>A <c>repeat-id</c> entry in the <c>-HistqAIStubTool</c> list (M14 probe): every native call of the list
    /// carries the same id, as a model may send, so the chat's tool rows are tried with a repeated id.</summary>
    private const string RepeatIdOption = "repeat-id";

    private static readonly bool RepeatId = QaAIFlags.StubTool?.Split(';').Any(entry => entry.Trim() == RepeatIdOption) == true;

    private static List<(string Name, string Arguments)> ReadScriptedTools()
    {
        if (QaAIFlags.StubTool is not { } value)
            return [];
        var calls = new List<(string Name, string Arguments)>();
        foreach (string entry in value.Split(';'))
        {
            if (entry.Trim() == RepeatIdOption)
                continue;
            string[] parts = entry.Trim(' ').Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0)
                calls.Add((parts[0], parts.Length > 1 ? parts[1] : "{}"));
        }

        return calls;
    }

    /// <summary>The tool call the stub answers a chat request with: the scripted list's next one (by the tool results
    /// the request already holds; <c>Index</c> counts from 1, 0 for <c>git_log</c>), else <c>git_log</c> when the
    /// request offers it and holds no tool result yet; null when it offers no tools, the list is used up, or it offers
    /// neither.</summary>
    internal static (string Name, string Arguments, bool Native, int Index)? ToolCall(byte[] body)
    {
        if (ToolState(body) is not { } state)
            return null;
        if (ScriptedTools.Count > 0)
        {
            if (state.Results >= ScriptedTools.Count)
                return null;
            (string name, string arguments) = ScriptedTools[state.Results];
            return (name, arguments, state.Native, state.Results + 1);
        }

        if (state.Results > 0 || !Offers("git_log", body))
            return null;
        return ("git_log", """{"max_count":3}""", state.Native, 0);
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

    /// <summary>A chat request that offers tools: true for native tools, false for the text protocol, and the tool
    /// results it already holds (native: <c>tool</c> messages and <c>tool_result</c> blocks; text: messages holding a
    /// result's or an error's line). Null for any other request. The Mac's <c>toolOffer</c> is this with no result
    /// yet.</summary>
    private static (bool Native, int Results)? ToolState(byte[] body)
    {
        if (Object(body) is not { } json || Prompt(body)?.System is not { } system
            || !system.StartsWith(ChatOpening, StringComparison.Ordinal))
        {
            return null;
        }

        List<JsonObject> messages = Messages(json);
        if (json["tools"] is JsonArray tools && tools.Count > 0)
        {
            int results = messages.Sum(message =>
                Str(message, "role") == "tool"
                    ? 1
                    : message["content"] is JsonArray content
                        ? content.OfType<JsonObject>().Count(block => Str(block, "type") == "tool_result")
                        : 0);
            return (true, results);
        }

        if (!system.Contains(TextToolMarker, StringComparison.Ordinal))
            return null;
        // Windows: counted per line that opens a result, as merged messages may hold several.
        int textResults = messages.Sum(message => Str(message, "content") is { } content
            ? content.Split('\n').Count(line => TextResultLines.Any(start => line.StartsWith(start, StringComparison.Ordinal)))
            : 0);
        return (false, textResults);
    }

    /// <summary>How a text-protocol tool result's line starts (AITextToolProtocol.ResultText).</summary>
    private static readonly string[] TextResultLines =
        ["Result of the tool ", "Error from the tool ", "Result of a tool call:", "Error from a tool call:"];

    /// <summary>One streamed call of <paramref name="name"/> with <paramref name="arguments"/> (JSON) as an SSE body of
    /// <paramref name="wire"/>: native pieces, or the text protocol's fenced block. Windows: a native call's id ends in
    /// <paramref name="number"/> (a list's call number; the Mac's 1 otherwise), so the calls of a turn differ.</summary>
    internal static string ToolCallSse(string name, string arguments, bool native, AIWire wire, int number = 1)
    {
        if (!native)
            return Sse(AITextToolProtocol.CallText(new AIToolCall("stub", name, arguments)), wire);
        if (RepeatId)
            number = 1;
        List<string> elements = Pieces(arguments, 1);
        string[] pieces = [string.Concat(elements.Take(8)), string.Concat(elements.Skip(8))];
        var events = new List<(string? Name, string Data)>();
        switch (wire)
        {
            case AIWire.ChatCompletions:
                var first = new JsonObject
                {
                    ["index"] = 0,
                    ["id"] = "call_stub_" + number.ToString(CultureInfo.InvariantCulture),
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
                    ["id"] = "toolu_stub_" + number.ToString(CultureInfo.InvariantCulture),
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

    /// <summary>The request is a chat's: its system prompt opens as the chat system prompt does.</summary>
    private static bool IsChat(byte[] body) => Prompt(body)?.System.StartsWith(ChatOpening, StringComparison.Ordinal) == true;

    /// <summary><paramref name="sse"/> as UTF-8 chunks of <paramref name="perChunk"/> whole events each (an event ends
    /// with a blank line).</summary>
    private static List<byte[]> EventChunks(string sse, int perChunk)
    {
        var chunks = new List<byte[]>();
        int start = 0, events = 0, at = 0;
        while ((at = sse.IndexOf("\n\n", at, StringComparison.Ordinal)) >= 0)
        {
            at += 2;
            if (++events < perChunk)
                continue;
            chunks.Add(Encoding.UTF8.GetBytes(sse[start..at]));
            start = at;
            events = 0;
        }

        if (start < sse.Length)
            chunks.Add(Encoding.UTF8.GetBytes(sse[start..]));
        return chunks;
    }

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
            string kind;
            if (ToolCall(body) is { } call)
            {
                Log(call.Index == 0 || ScriptedTools.Count <= 1
                    ? $"stub tool-call {call.Name}"
                    : string.Create(CultureInfo.InvariantCulture, $"stub tool-call {call.Name} {call.Index}/{ScriptedTools.Count}"));
                sse = ToolCallSse(call.Name, call.Arguments, call.Native, wire, Math.Max(1, call.Index));
                kind = "tool-call";
            }
            else
            {
                sse = Sse(ReplyText(body), wire);
                kind = "answer";
            }

            List<byte[]> chunks;
            int chunkMs = ChunkMs;
            if (kind == "answer" && CustomAnswer is { } paced && (paced.ChunkMs is not null || paced.EventsPerChunk is not null))
            {
                // Windows: the paced answer, cut on event boundaries so its first chunk already holds words.
                chunks = EventChunks(sse, paced.EventsPerChunk ?? 1);
                chunkMs = paced.ChunkMs ?? ChunkMs;
            }
            else
            {
                byte[] stream = Encoding.UTF8.GetBytes(sse);
                // Cut anywhere, events included: the client's parser must join them.
                int size = Math.Max(1, (stream.Length / 12) + 1);
                chunks = [];
                for (int start = 0; start < stream.Length; start += size)
                    chunks.Add(stream[start..Math.Min(start + size, stream.Length)]);
            }

            StreamRecord record = AddStream(kind, IsChat(body), wire, chunks.Count, chunkMs);
            var content = new StreamContent(new StubSseStream(chunks, chunkMs, record));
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
    /// A stream body handed out one chunk per read, each after <paramref name="chunkMs"/> (the Mac's run loop timer,
    /// <see cref="ChunkMs"/>, unless the answer is paced) on the read's own cancellation; a read gets at most the rest
    /// of its chunk. Each chunk's first bytes going out are stamped on <paramref name="record"/>. Logs <c>stub finished
    /// n chunks</c> as the last chunk goes out, and <c>stub stopLoading after a/n chunks</c> when it is disposed before
    /// that (a cancel; stamped as the stream's stop).
    /// </summary>
    private sealed class StubSseStream(List<byte[]> chunks, int chunkMs, StreamRecord record) : Stream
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
                await Task.Delay(chunkMs, cancellationToken).ConfigureAwait(false);
            }

            byte[] chunk = chunks[_sent];
            if (_offset == 0)
                record.Wrote(System.Diagnostics.Stopwatch.GetTimestamp());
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
                record.Stopped(System.Diagnostics.Stopwatch.GetTimestamp());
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
