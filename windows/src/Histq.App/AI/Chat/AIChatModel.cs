// One repo tab's AI chat: the conversation shown, the draft, the turn being streamed and the saved chats for the
// history list. A click (Send) appends its entries in its own frame; the turn then reads the worktree's `.aiignore`
// digest off the UI thread and runs `AIToolLoop` on a background task, and its answer streams into the assistant
// entry. Every turn has its own token: Stop, New Chat, opening or deleting a chat cancel it, so an old stream's text
// never lands anywhere and its running tool is cancelled. Switching while a turn runs stops it first and saves its
// partial answer in its own conversation. The store is called one call after another, in call order, off the UI
// thread, and its errors are logged, never shown in the chat.
//
// A turn may always call the settings tools (`AISettingsTools`: list the settings, propose a change, show where one is),
// and the read-only git tools (`AIGitTools`) while Settings › AI's "Let the chat read the repository" is on; each call
// becomes a tool entry before the answer ("Ran git_log · 3 commits", drawn as "Ran git log -n 3 · 3 commits" by
// `ToolRowTitle`), saved with its output cut to 4 KB and replayed on later turns as data blocks (`AIChatHistory`), never
// re-run. Only the last step's text is the answer: a tool call clears what its step wrote. The git tools run with the
// read environment only (`RunGitToolAsync`), never a profile's write identity. A proposal changes nothing: its entry
// waits in `SettingState` Proposed until the user clicks Apply (`ApplySetting`, which decodes it again against the
// catalog) or Cancel, even while a turn streams. Ported from AIChatModel.swift at ee39bcc (structure from Dblore's
// `AIAssistantViewModel`; the setting cards 154-202 and 456-483).
//
// Windows:
// - Changes are told by events on the UI thread (`Changed`, `TextUpdated`, `TurnEnded`) where the Mac observes the
//   model; each turn is a `Turn` object with its own CancellationTokenSource where the Mac bumps a generation counter.
// - The loop's events never hop to the UI thread one by one: the worker queues them on the turn (text pieces merged,
//   tool calls and results kept in order) and at most one drain is queued at a time, at once for the first words (and
//   any tool row), then at most every 50 ms, so a fast stream cannot flood the dispatcher. Stop and the turn's end
//   drain what is left first.
// - The settings tools run against `AISettingsCatalog` off the UI thread (its snapshot), never through the tab's
//   `runTool`, so they never wait for git. Catch Up comes with its task of M9 (`StartExplain` already takes its
//   budget). Continue in Chat seeds a new chat (`Seed`) from the result card (AIResultSheet.cs).
// - A refused Apply is kept for the session (`IsSettingFailed`), as the Mac's `failedSettings`; Open in Settings goes
//   through `AISettingsCatalog.Reveal` with the row's location of now.
// - Attached references (chips) are kept until a send, an Explain or a quick action resolves them off the UI thread
//   (the `resolve` delegate); the user entry keeps them, and their resolved text as its hidden context. An Explain's
//   and a reference's user line holds repository text (a subject, a path, a branch name): it is made safe to show
//   (`DisplayText.Sanitize`) when the entry is made; the Mac keeps it raw.
// - `AIJobError` (the Mac's, AIResultSheet.swift 91-110 at ee39bcc) is the result card's (AIResultSheet.cs); an
//   `.aiignore` that can't be read fails a turn with its Mac text.
// - The chat file's path (`ai-chat\<stateKey>.json` under the state root) is worked out on the store's worker, as the
//   state key reads the disk. A store failure is written to the trace with its type only.
// - The store calls are chained on the thread pool (never through the UI thread), and every chain still running is
//   counted app-wide, so quitting waits for them (`WaitForStores`, from WindowManager.FlushWrites): a turn stopped by
//   the last window's close or File › Exit keeps its question and partial answer.
// - A failed turn's entry is a Core AI error's own message (redacted again), or `AISetup.Describe` for anything else
//   (a Credential Manager code, the error's type), never an exception's text that could hold a path or a key.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Histq.Core;
using Microsoft.UI.Dispatching;

namespace Histq.App.AI.Chat;

/// <summary>A saved chat as the history list shows it.</summary>
internal sealed record AIChatSummary(Guid Id, string Title, DateTimeOffset UpdatedAt);

/// <summary>A turn's hidden context and the <see cref="AIIgnore.Digest"/> of the <c>.aiignore</c> it was filtered
/// with.</summary>
internal readonly record struct AIChatContext(string Text, string IgnoreDigest);

/// <summary>A tool call's answer, its tool row count (<see cref="AIGitToolOutput.Summary"/>; null for a settings tool)
/// and the <see cref="AIIgnore.Digest"/> of the <c>.aiignore</c> it was filtered with (null when none was
/// read).</summary>
internal readonly record struct AIChatToolRun(AIToolResult Result, string? Summary, string? IgnoreDigest);

/// <summary>How a turn ended.</summary>
internal enum AIChatTurnOutcome
{
    /// <summary>The answer came (or the turn's context builder gave up quietly).</summary>
    Finished,

    /// <summary>An error entry follows the partial answer.</summary>
    Failed,

    /// <summary>Stop, New Chat, opening or deleting a chat, or the tab closing ended it; its partial answer
    /// stays.</summary>
    Stopped,
}

/// <summary>A turn that ended: its timing name (<c>chat-send</c>), how, the answer's length in UTF-16 units and, when
/// it failed, the error text the chat shows.</summary>
internal sealed record AIChatTurnEnd(string LogName, AIChatTurnOutcome Outcome, int ReplyLength, string? Error);

/// <summary>One tab's AI chat. UI thread, but for the delegates the turn and the store call on their workers.</summary>
internal sealed class AIChatModel : IDisposable
{
    /// <summary>The error result of a tool call when the repository can't be read (no runner, no read
    /// environment).</summary>
    internal const string ToolUnreadable = "The repository can't be read; nothing was read.";

    /// <summary>The error result of a tool call when the worktree's <c>.aiignore</c> can't be read: git never
    /// runs.</summary>
    internal const string IgnoreUnreadable = "The .aiignore file can't be read; nothing was read.";

    /// <summary>The streamed answer is written into its entry at most this often (after the first words, at
    /// once).</summary>
    private static readonly TimeSpan Throttle = TimeSpan.FromMilliseconds(50);

    private readonly DispatcherQueue _dispatcher;
    private readonly Preferences _preferences;
    private readonly string? _stateRoot;
    private readonly string _worktree;
    private readonly Func<string> _system;
    private readonly Func<CancellationToken, Task<string?>> _ignoreDigest;
    private readonly Func<IReadOnlyList<AIChatReference>, CancellationToken, Task<AIChatContext>> _resolve;
    private readonly Func<AIToolCall, CancellationToken, Task<AIChatToolRun>> _runTool;
    private readonly List<AIChatEntry> _entries = [];

    /// <summary>The references attached to the next message (chips above the composer); nothing is read until it is
    /// sent.</summary>
    private readonly List<AIChatReference> _attachments = [];

    /// <summary>The saved chats by id, so opening one needs no read.</summary>
    private Dictionary<Guid, AIConversation> _saved = [];

    /// <summary>The running turn; null while none runs.</summary>
    private Turn? _turn;

    /// <summary>The running turn's whole reply as drained so far (the entry shows it).</summary>
    private readonly StringBuilder _reply = new();

    /// <summary>The last store call as the UI sees it (its list shown): each new one waits for it, so the lists are
    /// shown in call order. Finishes on the UI thread.</summary>
    private Task _storeTask = Task.CompletedTask;

    /// <summary>The last store call's work on the pool (never faulting): each new one runs after it, so saves and
    /// deletes land in call order without the UI thread.</summary>
    private Task _storeWork = Task.CompletedTask;

    /// <summary>The store work of every chat not done yet, app-wide (<see cref="WaitForStores"/>).</summary>
    private static readonly HashSet<Task> s_storeWork = [];
    private static readonly Lock s_storeGate = new();

    /// <summary>Made on the store's first call (its path reads the disk), then reused; only the store chain touches
    /// it.</summary>
    private AIConversationStore? _store;

    /// <summary>The proposals whose Apply was refused (the catalog no longer allows them): their cards can't be applied
    /// any more.</summary>
    private readonly HashSet<Guid> _failedSettings = [];

    private bool _isExpanded;
    private bool _disposed;

    /// <param name="preferences">The app's preferences ("Let the chat read the repository" is read at each send, off
    /// the UI thread: a write holds them while it saves the file).</param>
    /// <param name="stateRoot">The state root; the chats live in <c>ai-chat\&lt;stateKey&gt;.json</c> there
    /// (<see cref="FileFor"/>). Null: nothing is saved, and the history list is empty.</param>
    /// <param name="worktree">The tab's worktree, whose state key names the chat file.</param>
    /// <param name="system">The system prompt of a turn, read as it starts, off the UI thread (Settings › AI's
    /// language and instructions as they are then).</param>
    /// <param name="ignoreDigest">The worktree's current <see cref="AIIgnore.Digest"/>, read at each send off the UI
    /// thread (<see cref="IgnoreDigestAsync"/>): throws when <c>.aiignore</c> can't be read, so the turn fails and
    /// sends nothing; null without a repository. A saved hidden context filtered with other rules is never sent
    /// again.</param>
    /// <param name="resolve">The hidden context of attached references (data blocks, <see cref="AIChatReference"/>
    /// resolved with the read environment and the worktree's <c>.aiignore</c>), with the digest of that
    /// <c>.aiignore</c>; called at send, off the UI thread. Throws when nothing may be sent.</param>
    /// <param name="runTool">Runs one tool call off the UI thread (<see cref="RunGitToolAsync"/> with the read
    /// environment); the token is the turn's, cancelled by Stop.</param>
    internal AIChatModel(
        Preferences preferences, string? stateRoot, string worktree, Func<string> system,
        Func<CancellationToken, Task<string?>> ignoreDigest,
        Func<IReadOnlyList<AIChatReference>, CancellationToken, Task<AIChatContext>> resolve,
        Func<AIToolCall, CancellationToken, Task<AIChatToolRun>> runTool)
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _preferences = preferences;
        _stateRoot = stateRoot;
        _worktree = worktree;
        _system = system;
        _ignoreDigest = ignoreDigest;
        _resolve = resolve;
        _runTool = runTool;
#if HISTQ_QA
        Created?.Invoke(this);
#endif
    }

#if HISTQ_QA
    /// <summary>QA: a tab's chat was made (on the UI thread, at the end of its constructor). The chat hooks and the
    /// chat probe attach to its events here.</summary>
    internal static event Action<AIChatModel>? Created;

    /// <summary>QA (task 12.4): a settings tool entry with a card was added (UI thread, as it is inserted): the chat,
    /// the entry, and for a proposal its catalog id and allowed value (<see cref="QaProposal"/>; "?" for anything the
    /// catalog does not know). <c>-HistqAIChatCard apply|cancel|show</c> acts on it through
    /// <see cref="ApplySetting"/>, <see cref="CancelSetting"/> or <see cref="RevealSetting"/>.</summary>
    internal static event Action<AIChatModel, AIChatEntry, string, string>? SettingEntryAdded;

    /// <summary>QA: Apply wrote a proposal: its catalog id and the tool values before and after.</summary>
    internal static event Action<string, string, string>? SettingApplied;

    /// <summary>QA: Apply refused a proposal: its catalog id ("?" for an unknown one) and why (<c>locked</c>,
    /// <c>not-allowed</c>).</summary>
    internal static event Action<string, string>? SettingApplyRefused;

    /// <summary>QA: Cancel on a proposal: its catalog id ("?" for an unknown one).</summary>
    internal static event Action<string>? SettingCancelled;

    /// <summary>QA: Open / Show in Settings on a card: the row's Settings path (catalog text).</summary>
    internal static event Action<string>? SettingRevealRequested;
#endif

    /// <summary>Anything but the streamed text changed: the entries (added, removed, a tool row, a conversation
    /// opened), the attachments, <see cref="IsGenerating"/>, <see cref="IsExpanded"/> or the saved chats. UI
    /// thread.</summary>
    internal event Action? Changed;

    /// <summary>The streamed answer of the entry with this id was written (the first words at once, then at most every
    /// 50 ms, and once more when the turn ends): only that entry needs drawing again. UI thread.</summary>
    internal event Action<Guid>? TextUpdated;

    /// <summary>A turn ended (after <see cref="IsGenerating"/> turned false and the chat was queued for saving). UI
    /// thread.</summary>
    internal event Action<AIChatTurnEnd>? TurnEnded;

    /// <summary>The conversation shown, oldest first.</summary>
    internal IReadOnlyList<AIChatEntry> Entries => _entries;

    /// <summary>The composer's text.</summary>
    internal string Draft { get; set; } = "";

    /// <summary>The references attached to the next message (the composer's chips), in the order added.</summary>
    internal IReadOnlyList<AIChatReference> Attachments => _attachments;

    /// <summary>The quick actions the attachments offer (none without one).</summary>
    internal IReadOnlyList<AIQuickAction> QuickActions => AIQuickAction.Actions(_attachments);

    internal bool IsGenerating { get; private set; }

    /// <summary>The card is open. Opening it shows a hidden bubble (also when it was open already).</summary>
    internal bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (value)
                AISetup.Shared.SetChatBubbleHidden(false);
            if (_isExpanded == value)
                return;
            _isExpanded = value;
            RaiseChanged();
        }
    }

    /// <summary>The saved chats, newest first (loaded by <see cref="LoadConversations"/>, refreshed by each save or
    /// delete).</summary>
    internal IReadOnlyList<AIChatSummary> Conversations { get; private set; } = [];

    /// <summary>The first load of <see cref="Conversations"/> finished (the history list shows a placeholder until
    /// then).</summary>
    internal bool ConversationsLoaded { get; private set; }

    internal Guid ConversationId { get; private set; } = Guid.NewGuid();

    /// <summary>The store calls queued so far, done when the last one is (it never faults). It finishes on the UI
    /// thread: await it there, never block on it.</summary>
    internal Task PendingStore => _storeTask;

    /// <summary>Quitting: waits, at most <paramref name="timeout"/>, for every chat's store calls queued so far (a
    /// stopped turn's save among them); false when some still run. They run on the pool only, so the UI thread may
    /// block here.</summary>
    internal static bool WaitForStores(TimeSpan timeout)
    {
        Task[] pending;
        lock (s_storeGate)
            pending = [.. s_storeWork];
        return pending.Length == 0 || Task.WaitAll(pending, timeout);
    }

    /// <summary>The chat file of <paramref name="worktree"/>: <c>&lt;stateRoot&gt;\ai-chat\&lt;stateKey&gt;.json</c>
    /// (<see cref="RepoKeys.StateKey"/>, which reads the disk: never on the UI thread).</summary>
    internal static string FileFor(string stateRoot, string worktree) =>
        Path.Combine(stateRoot, "ai-chat", RepoKeys.StateKey(worktree) + ".json");

    /// <summary>The tools a turn offers: the settings tools read no repository, so always; the read-only git tools only
    /// while "Let the chat read the repository" is on. Also counted by Catch Up's estimate. Off the UI thread (the
    /// preference read may wait for a write).</summary>
    internal static IReadOnlyList<AIToolSpec> OfferedTools(Preferences preferences) =>
    [
        .. AISettingsTools.Specs(AISettingsCatalog.Ids),
        .. preferences.Get<bool>(PrefKey.AiChatReadsRepository) ? AIGitTools.Specs : [],
    ];

    // MARK: Actions

    /// <summary>Sends the draft as a follow-up in the current conversation, with the attachments (resolved off the UI
    /// thread).</summary>
    internal void Send()
    {
        var text = Draft.Trim();
        if (_disposed || IsGenerating || text.Length == 0)
            return;
        Draft = "";
        List<AIChatReference> references = [.. _attachments];
        _attachments.Clear();
        SendText(text, references);
    }

    /// <summary>Sends <paramref name="text"/> (a suggestion chip) as a follow-up in the current conversation; the draft
    /// and the attachments stay.</summary>
    internal void Ask(string text)
    {
        text = text.Trim();
        if (_disposed || IsGenerating || text.Length == 0)
            return;
        SendText(text, []);
    }

    /// <summary>Add to AI Chat: <paramref name="references"/> become chips of the next message (each once); nothing is
    /// read or sent.</summary>
    internal void Attach(IReadOnlyList<AIChatReference> references)
    {
        var added = false;
        foreach (var reference in references)
        {
            if (_attachments.Contains(reference))
                continue;
            _attachments.Add(reference);
            added = true;
        }

        if (added)
            RaiseChanged();
    }

    /// <summary>A chip's x: <paramref name="reference"/> is no longer attached.</summary>
    internal void Detach(AIChatReference reference)
    {
        if (_attachments.RemoveAll(each => each.Equals(reference)) > 0)
            RaiseChanged();
    }

    /// <summary>Explain on references: a new conversation that sends at once, the Explain rules before the resolved
    /// blocks.</summary>
    internal void Explain(IReadOnlyList<AIChatReference> references)
    {
        if (references.Count == 0)
            return;
        List<AIChatReference> kept = [.. references];
        var resolve = _resolve;
        StartExplain(
            ExplainLabel(kept), "Explain the changes in the data blocks.", "explain-refs", kept,
            async ct =>
            {
                var resolved = await resolve(kept, ct).ConfigureAwait(false);
                return resolved with { Text = AIPrompts.ChatExplainReferencesContext(resolved.Text) };
            });
    }

    /// <summary>A quick action chip: a new conversation that sends at once with the action's label as the user's line,
    /// its fixed instruction for the model and the attachments (which it uses up) as the hidden context.</summary>
    internal void RunQuickAction(AIQuickAction action)
    {
        if (_disposed || _attachments.Count == 0)
            return;
        List<AIChatReference> references = [.. _attachments];
        _attachments.Clear();
        var resolve = _resolve;
        StartExplain(
            action.Label, action.Instruction, "quick-" + action.RawValue, references,
            ct => resolve(references, ct));
    }

    /// <summary>The user's line of an Explain on references (UI only), made safe to show.</summary>
    private static string ExplainLabel(IReadOnlyList<AIChatReference> references)
    {
        if (references.Count != 1)
            return $"Explain these {references.Count} references";
        var reference = references[0];
        var label = reference switch
        {
            AIChatReference.Commits { Hashes.Count: > 1 } commits => $"Explain these {commits.Hashes.Count} commits",
            AIChatReference.Commits commits => "Explain commit " + ShortHash(commits.Hashes.FirstOrDefault() ?? ""),
            AIChatReference.Wip wip => wip.Staged ? "Explain staged changes" : "Explain unstaged changes",
            _ => "Explain " + reference.Label,
        };
        return DisplayText.Sanitize(label);
    }

    /// <summary>The first 7 characters of an object id (the Mac's <c>prefix(7)</c>).</summary>
    internal static string ShortHash(string hash) => hash.Length > 7 ? hash[..7] : hash;

    /// <summary>
    /// An Explain (or any action that starts its own chat): a new conversation with <paramref name="label"/> shown as
    /// the user's line and the empty answer, in this call. <paramref name="modelText"/> is the fixed sentence the model
    /// gets in place of the label; <paramref name="context"/> builds the hidden context (data blocks) off the UI thread,
    /// with the digest of the <c>.aiignore</c> it was filtered with, and throws when nothing may be sent;
    /// <paramref name="references"/> are kept on the user entry. <paramref name="logName"/> names the turn
    /// (<c>ai &lt;logName&gt;</c>). <paramref name="budget"/> (Catch Up only) is the user entry's
    /// <see cref="AIChatEntry.ContextBudget"/>. <paramref name="label"/> is shown as given: the caller makes it safe to
    /// show. Nothing happens once the tab closed.
    /// </summary>
    internal void StartExplain(
        string label, string modelText, string logName, IReadOnlyList<AIChatReference>? references,
        Func<CancellationToken, Task<AIChatContext>> context, int? budget = null)
    {
        if (_disposed)
            return;
        LeaveConversation();
        ConversationId = Guid.NewGuid();
        var user = new AIChatEntry(
            AIChatEntryRole.User, label, modelText: modelText, references: references, contextBudget: budget);
        var assistant = new AIChatEntry(AIChatEntryRole.Assistant, "");
        _entries.Clear();
        _entries.Add(user);
        _entries.Add(assistant);
        StartTurn(user.Id, assistant.Id, logName, context);
    }

    /// <summary>
    /// Continue in Chat (the result card): a new conversation with <paramref name="label"/> as the user's line,
    /// <paramref name="modelText"/> (a fixed sentence) for the model, <paramref name="context"/> (the job's data blocks,
    /// <see cref="AIPrompts.ChatSeedContext(IReadOnlyList{AIDataBlock}, Func{string}?)"/>) as its hidden context
    /// stamped with <paramref name="ignoreDigest"/> (the <c>.aiignore</c> they were filtered with; null: omitted from
    /// every request) and <paramref name="answer"/> as the assistant's entry. Nothing is sent until the user follows up;
    /// the chat is saved. Nothing happens once the tab closed. Ported from AIChatModel.swift at ee39bcc (seed, 281-288).
    /// </summary>
    internal void Seed(string label, string modelText, string context, string answer, string? ignoreDigest)
    {
        if (_disposed)
            return;
        LeaveConversation();
        ConversationId = Guid.NewGuid();
        var user = new AIChatEntry(
            AIChatEntryRole.User, label, modelText: modelText, hiddenContext: context, ignoreDigest: ignoreDigest);
        _entries.Clear();
        _entries.Add(user);
        _entries.Add(new AIChatEntry(AIChatEntryRole.Assistant, answer));
        Save();
        RaiseChanged();
    }

    /// <summary>Stops the turn (its partial answer stays) and saves the conversation.</summary>
    internal void Stop()
    {
        if (_turn is not { } turn)
            return;
        EndTurn(turn);
        Save();
        TurnEnded?.Invoke(new AIChatTurnEnd(turn.LogName, AIChatTurnOutcome.Stopped, _reply.Length, null));
    }

    /// <summary>An empty conversation; the current one is already saved (or saved here when a turn was
    /// running).</summary>
    internal void NewChat()
    {
        LeaveConversation();
        _entries.Clear();
        ConversationId = Guid.NewGuid();
        RaiseChanged();
    }

    /// <summary>Shows the saved chat <paramref name="id"/> (from <see cref="Conversations"/>).</summary>
    internal void Open(Guid id)
    {
        if (id == ConversationId || !_saved.TryGetValue(id, out var conversation))
            return;
        LeaveConversation();
        _entries.Clear();
        _entries.AddRange(conversation.Entries);
        ConversationId = id;
        RaiseChanged();
    }

    /// <summary>Deletes the saved chat <paramref name="id"/>; the current one is replaced by an empty
    /// conversation.</summary>
    internal void Delete(Guid id)
    {
        if (id == ConversationId)
        {
            // Its partial answer is not saved: the chat is deleted anyway.
            if (_turn is { } turn)
            {
                EndTurn(turn);
                TurnEnded?.Invoke(new AIChatTurnEnd(turn.LogName, AIChatTurnOutcome.Stopped, _reply.Length, null));
            }

            _entries.Clear();
            ConversationId = Guid.NewGuid();
        }

        Conversations = [.. Conversations.Where(summary => summary.Id != id)];
        _saved.Remove(id);
        Enqueue(loads: false, store => store.DeleteAsync(id));
        RaiseChanged();
    }

    /// <summary>Reads the saved chats (the history list opened).</summary>
    internal void LoadConversations() => Enqueue(loads: true, store => store.LoadAsync());

    /// <summary>The tab closed: the running turn stops (its partial answer is saved) and nothing more is
    /// sent.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
    }

    private void SendText(string text, List<AIChatReference> references)
    {
        var user = new AIChatEntry(
            AIChatEntryRole.User, text, references: references.Count == 0 ? null : references);
        var assistant = new AIChatEntry(AIChatEntryRole.Assistant, "");
        _entries.Add(user);
        _entries.Add(assistant);
        Func<CancellationToken, Task<AIChatContext>>? context = null;
        if (references.Count > 0)
        {
            var resolve = _resolve;
            context = ct => resolve(references, ct);
        }

        StartTurn(user.Id, assistant.Id, "chat-send", context);
    }

    /// <summary>Before a new or another conversation: a running turn stops and is saved in its own
    /// conversation.</summary>
    private void LeaveConversation() => Stop();

    // MARK: Setting cards (UI thread)

    /// <summary>Apply on the proposal card <paramref name="entryId"/>: its saved call is decoded again against the
    /// catalog of now and written (<see cref="AISettingsCatalog.Apply"/>), in this call. A call the catalog no longer
    /// allows writes nothing: the entry stays proposed and its card can't be applied any more. Windows: a proposal for
    /// a locked row (its card shows Open in Settings, no Apply) is refused here too, writing nothing, so the QA seam
    /// that applies it logs the refusal.</summary>
    internal void ApplySetting(Guid entryId)
    {
        if (ProposalIndex(entryId) is not (var index and >= 0))
        {
            RefuseLocked(entryId);
            return;
        }

        var proposal = Proposal(_entries[index].ToolCall);
        (AISettingsCatalog.Change? change, AISettingsCatalog.Refusal? refusal) = proposal is { } p
            ? AISettingsCatalog.Apply(p.Id, p.Value)
            : (null, AISettingsCatalog.Refusal.NotAllowed);
        if (change is null)
        {
#if HISTQ_QA
            SettingApplyRefused?.Invoke(
                CatalogId(proposal?.Id), refusal == AISettingsCatalog.Refusal.Locked ? "locked" : "not-allowed");
#endif
            _failedSettings.Add(entryId);
            RaiseChanged();
            return;
        }

#if HISTQ_QA
        SettingApplied?.Invoke(CatalogId(proposal?.Id), change.Old, change.New);
#endif
        _failedSettings.Remove(entryId);
        _entries[index] = _entries[index] with { SettingState = AIChatSettingState.Applied };
        Save();
        RaiseChanged();
    }

    /// <summary>Apply on a card that is not a pending proposal: nothing is written; for a locked row's proposal the QA
    /// refusal is told.</summary>
    private void RefuseLocked(Guid entryId)
    {
#if HISTQ_QA
        var entry = _entries.Find(each => each.Id == entryId
            && string.Equals(each.ToolCall?.Name, "propose_setting_change", StringComparison.Ordinal));
        if (entry is { IsError: false }
            && AISettingsCatalog.RowOf(SettingId(entry.ToolCall)) is { Descriptor.Locked: true } row)
            SettingApplyRefused?.Invoke(row.Id, "locked");
#else
        _ = entryId;
#endif
    }

    /// <summary>Cancel on the proposal card <paramref name="entryId"/>: nothing is written.</summary>
    internal void CancelSetting(Guid entryId)
    {
        if (ProposalIndex(entryId) is not (var index and >= 0))
            return;
#if HISTQ_QA
        SettingCancelled?.Invoke(CatalogId(Proposal(_entries[index].ToolCall)?.Id));
#endif
        _failedSettings.Remove(entryId);
        _entries[index] = _entries[index] with { SettingState = AIChatSettingState.Cancelled };
        Save();
        RaiseChanged();
    }

    /// <summary>Open / Show in Settings on the card <paramref name="entryId"/>: the Settings window on its row's
    /// location of now (the provider rows follow the active provider), in the click's frame. Nothing for a row the
    /// catalog does not have.</summary>
    internal void RevealSetting(Guid entryId)
    {
        var entry = _entries.Find(each => each.Id == entryId);
        if (AISettingsCatalog.LocationOf(SettingId(entry?.ToolCall)) is not { } location)
            return;
#if HISTQ_QA
        SettingRevealRequested?.Invoke(location.Path);
#endif
        AISettingsCatalog.Reveal(location);
    }

    /// <summary>Apply was refused for the proposal <paramref name="entryId"/>.</summary>
    internal bool IsSettingFailed(Guid entryId) => _failedSettings.Contains(entryId);

    /// <summary>The index of <paramref name="entryId"/> while it is a <c>propose_setting_change</c> entry waiting for
    /// Apply or Cancel; -1 otherwise.</summary>
    private int ProposalIndex(Guid entryId) => _entries.FindIndex(entry =>
        entry.Id == entryId && entry.SettingState == AIChatSettingState.Proposed
        && string.Equals(entry.ToolCall?.Name, "propose_setting_change", StringComparison.Ordinal));

    /// <summary>The <c>setting</c> and <c>value</c> strings of a saved call's arguments (model output: only used to look
    /// up the catalog row and check the value, never shown); null unless both are strings.</summary>
    internal static (string Id, string Value)? Proposal(AIToolCall? call) =>
        Argument(call, "setting") is { } id && Argument(call, "value") is { } value ? (id, value) : null;

    /// <summary>The <c>setting</c> string of a saved call's arguments; null when there is none.</summary>
    internal static string? SettingId(AIToolCall? call) => Argument(call, "setting");

    /// <summary>A string argument of a saved call (its <c>inputJSON</c> an object); null otherwise, never
    /// throws.</summary>
    private static string? Argument(AIToolCall? call, string key)
    {
        if (call is null)
            return null;
        try
        {
            using var document = JsonDocument.Parse(call.InputJSON);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(key, out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

#if HISTQ_QA
    /// <summary>QA: <paramref name="id"/> when it is a catalog id, else "?": a chat file's or the model's text never
    /// reaches a log line.</summary>
    private static string CatalogId(string? id) => AISettingsCatalog.RowOf(id)?.Id ?? "?";

    /// <summary>QA: a settings entry's catalog id and, for a proposal, the value Apply would write ("?" for anything the
    /// catalog does not know or allow).</summary>
    internal static (string Id, string Value) QaProposal(AIChatEntry entry)
    {
        var id = CatalogId(SettingId(entry.ToolCall));
        var value = Proposal(entry.ToolCall) is { } proposal && id != "?"
            ? AISettingsCatalog.Check(id, proposal.Value) ?? "?"
            : "?";
        return (id, value);
    }
#endif

    // MARK: Turn

    /// <summary>Starts the turn answering the user entry <paramref name="userId"/> into the empty assistant entry
    /// <paramref name="assistantId"/>, in the click's frame: the provider and model are read now, the system prompt
    /// and the tools on the turn's first hop off the UI thread. <paramref name="context"/> builds the user entry's
    /// hidden context off the UI thread (null: none).</summary>
    private void StartTurn(
        Guid userId, Guid assistantId, string logName, Func<CancellationToken, Task<AIChatContext>>? context)
    {
        var setup = AISetup.Shared;
        var provider = setup.Provider;
        var model = setup.Model(provider);
        var turn = new Turn(assistantId, logName);
        _turn = turn;
        _reply.Clear();
        IsGenerating = true;
        RaiseChanged();
        _ = RunTurnAsync(turn, userId, provider, model, context);
    }

    /// <summary>The turn's body. Starts and resumes on the UI thread; the context, the digest, the history and the loop
    /// run on workers.</summary>
    private async Task RunTurnAsync(
        Turn turn, Guid userId, AIProvider provider, string model,
        Func<CancellationToken, Task<AIChatContext>>? context)
    {
        var ct = turn.Cancel.Token;
        try
        {
            var (system, tools) = await Task.Run(() => (_system(), OfferedTools(_preferences)), ct);
            var loop = new AIToolLoop(tools, nativeTools: provider.SupportsNativeTools);
            AIChatContext? hidden = context is null ? null : await Task.Run(() => context(ct), ct);
            // Read after the context, so a `.aiignore` changed meanwhile omits that context too.
            var digest = await Task.Run(() => _ignoreDigest(ct), ct);
            ct.ThrowIfCancellationRequested();
            if (_turn != turn)
                return;
            var entries = KeepContext(userId, hidden);
            var request = await Task.Run(() => Request(entries, digest, model, system), ct);
            var client = await AISetup.Shared.MakeClientAsync(provider);
            // The last point before anything leaves the machine: a turn stopped meanwhile sends nothing.
            ct.ThrowIfCancellationRequested();
            if (_turn != turn)
                return;
            var steps = 0;
            var outcome = await Task.Run(
                () => loop.RunAsync(
                    request,
                    (stepRequest, stepCt) =>
                    {
                        // A new step: what the previous one wrote is not the answer.
                        if (Interlocked.Increment(ref steps) > 1)
                            Push(turn, Pending.Clear.Instance);
                        return client.Events(stepRequest, stepCt);
                    },
                    async (call, toolCt) =>
                    {
                        var run = AISettingsTools.IsSettingsTool(call.Name)
                            ? new AIChatToolRun(
                                await AISettingsCatalog.RunToolAsync(call, toolCt).ConfigureAwait(false), null, null)
                            : await _runTool(call, toolCt).ConfigureAwait(false);
                        lock (turn.Gate)
                        {
                            // The counter OnLoopEvent gave this call when it was first seen (none: a run with no
                            // call event, kept under a fresh one so it never overwrites another).
                            var key = turn.RunKeys.TryGetValue(call.Id, out var keys) && keys.Count > 0
                                ? keys.Peek()
                                : -(++turn.RunCounter);
                            turn.ToolRuns[key] = run;
                        }
                        return run.Result;
                    },
                    loopEvent =>
                    {
                        OnLoopEvent(turn, loopEvent);
                        return Task.CompletedTask;
                    },
                    ct),
                ct);
            FinishTurn(turn, outcome.Text);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped (or the UI thread's queue shut down): the stop already ended the turn.
        }
        catch (OperationCanceledException)
        {
            // A context builder that gave up (its tab gone) ends the turn without an error entry.
            FinishTurn(turn, answer: null);
        }
        catch (Exception error)
        {
            FailTurn(turn, error);
        }
    }

    /// <summary>The hidden context and its digest are kept on the user entry (saved and replayed); returns the entries
    /// as they are now, for the request.</summary>
    private List<AIChatEntry> KeepContext(Guid userId, AIChatContext? hidden)
    {
        if (hidden is { } context && _entries.FindIndex(entry => entry.Id == userId) is var index and >= 0)
        {
            _entries[index] = _entries[index] with
            {
                HiddenContext = context.Text, IgnoreDigest = context.IgnoreDigest,
            };
        }

        return [.. _entries];
    }

    /// <summary>The turn's request from <paramref name="entries"/> (the empty answer is never in it), every context
    /// whose digest is not <paramref name="ignoreDigest"/> omitted. The budget is that of the last
    /// <see cref="AIChatHistory.EntryLimit"/> entries, so a catch-up's raised budget ends once it leaves the window.
    /// Off the UI thread.</summary>
    private static AIChatRequest Request(
        List<AIChatEntry> entries, string? ignoreDigest, string model, string system)
    {
        var budget = AIChatHistory.Budget(entries[Math.Max(0, entries.Count - AIChatHistory.EntryLimit)..]);
        return new AIChatRequest(model, system, AIChatHistory.Messages(entries, budget, ignoreDigest));
    }

    // MARK: Loop events (worker)

    /// <summary>A loop event on the worker: queued on the turn for the UI thread. A tool call clears the step's text
    /// (in the text protocol it holds the ```tool block); a result becomes a tool row with its count.</summary>
    private void OnLoopEvent(Turn turn, AIToolLoopEvent loopEvent)
    {
        switch (loopEvent)
        {
            case AIToolLoopEvent.Text text:
                Push(turn, new Pending.Text(new StringBuilder(text.Value)));
                break;
            case AIToolLoopEvent.ToolCall toolCall:
                // The model's call id is not unique (two calls may share one, or have none): each call gets an
                // internal counter, and the result is paired through the id's queue of counters.
                lock (turn.Gate)
                {
                    if (!turn.RunKeys.TryGetValue(toolCall.Call.Id, out var keys))
                        turn.RunKeys[toolCall.Call.Id] = keys = new Queue<int>();
                    keys.Enqueue(++turn.RunCounter);
                }

                Push(turn, Pending.Clear.Instance);
                break;
            case AIToolLoopEvent.ToolResult result:
                AIChatToolRun? run;
                lock (turn.Gate)
                {
                    run = null;
                    if (turn.RunKeys.TryGetValue(result.Call.Id, out var keys) && keys.TryDequeue(out var key)
                        && turn.ToolRuns.Remove(key, out var kept))
                    {
                        run = kept;
                    }

                    if (keys is { Count: 0 })
                        turn.RunKeys.Remove(result.Call.Id);
                }

                Push(turn, new Pending.Tool(result.Call, result.Result, run));
                break;
        }
    }

    /// <summary>Queues <paramref name="item"/> on <paramref name="turn"/> and, unless a drain is queued already, queues
    /// one: at once for a tool row or while the answer shows nothing, else once 50 ms have passed since the text was
    /// last written. Any thread.</summary>
    private void Push(Turn turn, Pending item)
    {
        TimeSpan delay;
        lock (turn.Gate)
        {
            if (turn.Cancel.IsCancellationRequested)
                return;
            if (item is Pending.Text text && turn.Queue.Count > 0 && turn.Queue[^1] is Pending.Text last)
                last.Value.Append(text.Value);
            else
                turn.Queue.Add(item);
            if (item is Pending.Clear)
                turn.TextShown = false;
            if (turn.DrainQueued)
                return;
            turn.DrainQueued = true;
            delay = DrainDelay(turn);
        }

        ScheduleDrain(turn, delay);
    }

    /// <summary>How long the next drain waits: nothing for a tool row or while the answer shows nothing, else the rest
    /// of the 50 ms since the text was last written. Under the turn's gate.</summary>
    private static TimeSpan DrainDelay(Turn turn) =>
        turn.TextShown && turn.Queue.TrueForAll(item => item is Pending.Text)
            ? Throttle - Stopwatch.GetElapsedTime(turn.ShownAt)
            : TimeSpan.Zero;

    private void ScheduleDrain(Turn turn, TimeSpan delay)
    {
        if (delay > TimeSpan.Zero)
            _ = DrainLaterAsync(turn, delay);
        else
            QueueDrain(turn);
    }

    private async Task DrainLaterAsync(Turn turn, TimeSpan delay)
    {
        await Task.Delay(delay).ConfigureAwait(false);
        QueueDrain(turn);
    }

    /// <summary>Queues the drain of <paramref name="turn"/> on the UI thread; a queue that is shut down (the app
    /// closed) cancels the turn.</summary>
    private void QueueDrain(Turn turn)
    {
        if (!_dispatcher.TryEnqueue(() => Drain(turn)))
            turn.Cancel.Cancel();
    }

    // MARK: Drain (UI thread)

    /// <summary>Writes what <paramref name="turn"/> queued into the chat, if it is still the running turn.</summary>
    private void Drain(Turn turn)
    {
        var items = Take(turn);
        if (_turn != turn)
            return;
        var (textChanged, rowsAdded) = Apply(turn, items);
        if (textChanged)
            WriteReply(turn);
        Release(turn, textChanged);
        if (rowsAdded)
            RaiseChanged();
        if (textChanged)
            TextUpdated?.Invoke(turn.ReplyId);
    }

    /// <summary>What <paramref name="turn"/> queued; its drain stays marked queued until <see cref="Release"/>, so
    /// nothing queued meanwhile skips the throttle.</summary>
    private static List<Pending> Take(Turn turn)
    {
        lock (turn.Gate)
        {
            List<Pending> items = [.. turn.Queue];
            turn.Queue.Clear();
            return items;
        }
    }

    /// <summary>A drain is done: when it wrote text, the throttle restarts from now; what was queued meanwhile gets
    /// the next drain.</summary>
    private void Release(Turn turn, bool textWritten)
    {
        TimeSpan delay;
        lock (turn.Gate)
        {
            if (textWritten)
            {
                turn.TextShown = _reply.Length > 0;
                turn.ShownAt = Stopwatch.GetTimestamp();
            }

            turn.DrainQueued = turn.Queue.Count > 0 && !turn.Cancel.IsCancellationRequested;
            if (!turn.DrainQueued)
                return;
            delay = DrainDelay(turn);
        }

        ScheduleDrain(turn, delay);
    }

    /// <summary>Applies <paramref name="items"/>: text to the reply, a clear empties it, a tool result becomes a tool
    /// row before the answer.</summary>
    private (bool TextChanged, bool RowsAdded) Apply(Turn turn, List<Pending> items)
    {
        bool textChanged = false, rowsAdded = false;
        foreach (var item in items)
        {
            switch (item)
            {
                case Pending.Text text:
                    _reply.Append(text.Value);
                    textChanged = true;
                    break;
                case Pending.Clear:
                    _reply.Clear();
                    textChanged = true;
                    break;
                case Pending.Tool tool:
                    InsertToolRow(turn, tool);
                    rowsAdded = true;
                    break;
            }
        }

        return (textChanged, rowsAdded);
    }

    private void InsertToolRow(Turn turn, Pending.Tool tool)
    {
        var (call, result, run) = (tool.Call, tool.Result, tool.Run);
        var summary = result.IsError ? null : run?.Summary;
        var row = result.IsError
            ? $"{call.Name} failed"
            : $"Ran {call.Name}" + (summary is null ? "" : $" · {summary}");
        var entry = AIChatEntry.Tool(
            call, result.Content, row, run?.IgnoreDigest, result.IsError, SettingState(call, result));
        var index = _entries.FindIndex(each => each.Id == turn.ReplyId);
        _entries.Insert(index < 0 ? _entries.Count : index, entry);
#if HISTQ_QA
        if (entry.SettingState is not null)
        {
            var (id, value) = QaProposal(entry);
            SettingEntryAdded?.Invoke(this, entry, id, value);
        }
#endif
    }

    /// <summary>A settings tool entry's card: a real proposal waits for Apply; a shown location, a locked row or a
    /// value already set has no pending card (shown). <c>get_settings</c>, git tools and failed calls have
    /// none.</summary>
    private static AIChatSettingState? SettingState(AIToolCall call, AIToolResult result)
    {
        if (!AISettingsTools.IsSettingsTool(call.Name) || call.Name == "get_settings" || result.IsError)
            return null;
        return string.Equals(result.Content, AISettingsTools.Proposed, StringComparison.Ordinal)
            ? AIChatSettingState.Proposed
            : AIChatSettingState.Shown;
    }

    /// <summary>The reply as drained so far goes into its entry.</summary>
    private void WriteReply(Turn turn)
    {
        var index = _entries.FindIndex(entry => entry.Id == turn.ReplyId);
        if (index >= 0)
            _entries[index] = _entries[index] with { Text = _reply.ToString() };
    }

    // MARK: Turn end

    /// <summary>The loop's answer (the last step's text, or the step-limit note) replaces what streamed; null keeps
    /// it.</summary>
    private void FinishTurn(Turn turn, string? answer)
    {
        if (_turn != turn)
            return;
        EndTurn(turn, answer);
        Save();
        TurnEnded?.Invoke(new AIChatTurnEnd(turn.LogName, AIChatTurnOutcome.Finished, _reply.Length, null));
    }

    /// <summary>The partial answer stays; the error shows in its own entry after it (an answer still empty is
    /// removed).</summary>
    private void FailTurn(Turn turn, Exception error)
    {
        if (_turn != turn)
            return;
        EndTurn(turn);
        var text = ErrorText(error);
        _entries.Add(new AIChatEntry(AIChatEntryRole.Assistant, text, isError: true));
        RaiseChanged();
        Save();
        TurnEnded?.Invoke(new AIChatTurnEnd(turn.LogName, AIChatTurnOutcome.Failed, _reply.Length, text));
    }

    /// <summary>Cancels the turn (its stream and any running tool), writes what it queued (or
    /// <paramref name="answer"/> in its place) and drops an answer still empty.</summary>
    private void EndTurn(Turn turn, string? answer = null)
    {
        var items = Take(turn);
        // At once, but its callbacks (a stream's abort, a git process killed) run on the pool, not in the click.
        _ = turn.Cancel.CancelAsync();
        var (textChanged, _) = Apply(turn, items);
        if (answer is not null)
        {
            _reply.Clear().Append(answer);
            textChanged = true;
        }

        if (textChanged)
            WriteReply(turn);
        _turn = null;
        IsGenerating = false;
        _entries.RemoveAll(entry =>
            entry is { Role: AIChatEntryRole.Assistant, IsError: false } && string.IsNullOrWhiteSpace(entry.Text));
        if (textChanged && _reply.Length > 0)
            TextUpdated?.Invoke(turn.ReplyId);
        RaiseChanged();
    }

    /// <summary>A failed turn's text: a job's Mac text (<see cref="AIJobError"/>; an <c>.aiignore</c> that can't be
    /// read is the Mac's <c>aiIgnoreUnreadable</c>), a Core AI error's own message (made without the key; redacted again
    /// here), else <see cref="AISetup.Describe"/> (a Credential Manager code or the error's type).</summary>
    internal static string ErrorText(Exception error) => error switch
    {
        // The Mac's text for an `.aiignore` that can't be read safely (its `aiIgnoreUnreadable`).
        AIIgnore.LoadError => AIJobError.Describe(AIJobError.Kind.AIIgnoreUnreadable),
        AIJobError => error.Message,
        AIClientError or AIToolLoopError or AIStreamError or AIEndpointError
            or AIChatReferenceError or AIAnswerError => DisplayText.RedactSecrets(error.Message),
        _ => AISetup.Describe(error),
    };

    // MARK: Store

    /// <summary>Saves the conversation as it is now (nothing without a user entry).</summary>
    private void Save()
    {
        if (!_entries.Exists(entry => entry.Role == AIChatEntryRole.User))
            return;
        var conversation = new AIConversation([.. _entries], id: ConversationId);
        Enqueue(loads: false, store => store.UpsertAsync(conversation));
    }

    /// <summary>Runs <paramref name="work"/> on the pool after the previous store call (started in this call, so a
    /// quit right after it waits for it), then shows the list it returns on the UI thread. Failures are logged;
    /// <paramref name="loads"/> marks the list loaded even then (so the placeholder never stays).</summary>
    private void Enqueue(bool loads, Func<AIConversationStore, Task<IReadOnlyList<AIConversation>>> work)
    {
        var previousWork = _storeWork;
        var stateRoot = _stateRoot;
        var run = Task.Run(async () =>
        {
            await previousWork.ConfigureAwait(false);
            return stateRoot is not { } root
                ? []
                : await work(_store ??= new AIConversationStore(FileFor(root, _worktree))).ConfigureAwait(false);
        });
        var done = run.ContinueWith(
            static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _storeWork = done;
        lock (s_storeGate)
            s_storeWork.Add(done);
        _ = done.ContinueWith(
            static finished =>
            {
                lock (s_storeGate)
                    s_storeWork.Remove(finished);
            },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _storeTask = RunStoreAsync(_storeTask, loads, run);
    }

    private async Task RunStoreAsync(Task previous, bool loads, Task<IReadOnlyList<AIConversation>> run)
    {
        await previous;
        IReadOnlyList<AIConversation> list;
        try
        {
            list = await run;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: chats {(loads ? "load" : "save")} failed: {error.GetType().Name}");
            if (loads && !ConversationsLoaded)
            {
                ConversationsLoaded = true;
                RaiseChanged();
            }

            return;
        }

        Conversations = [.. list.Select(each => new AIChatSummary(each.Id, each.Title, each.UpdatedAt))];
        _saved = [];
        foreach (var conversation in list)
            _saved.TryAdd(conversation.Id, conversation);
        ConversationsLoaded = true;
        RaiseChanged();
    }

    private void RaiseChanged() => Changed?.Invoke();

    // MARK: Repository reads (workers)

    /// <summary>One git tool call of the chat (<see cref="AIGitTools.RunAsync"/>), with the read environment
    /// <paramref name="env"/> (never a profile) and the worktree's <c>.aiignore</c> loaded for this call, whose digest
    /// stamps the tool entry. An unreadable <c>.aiignore</c> gives <see cref="IgnoreUnreadable"/> and git never runs.
    /// Off the UI thread.</summary>
    internal static async Task<AIChatToolRun> RunGitToolAsync(
        AIToolCall call, GitRunner runner, string cwd, string worktree, IReadOnlyDictionary<string, string> env,
        CancellationToken ct)
    {
        AIIgnore? ignore;
        try
        {
            ignore = await AIIgnore.LoadAsync(worktree, runner, env, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new AIChatToolRun(new AIToolResult(call.Id, IgnoreUnreadable, true), null, null);
        }

        var output = await AIGitTools.RunAsync(call, runner, cwd, env, ignore, ct).ConfigureAwait(false);
        return new AIChatToolRun(output.Result, output.Summary, AIIgnore.Digest(ignore));
    }

    /// <summary>The worktree's current <see cref="AIIgnore.Digest"/> with the read environment; throws
    /// <see cref="AIIgnore.LoadError"/> when <c>.aiignore</c> can't be read, so the turn records that error and sends
    /// nothing. Off the UI thread.</summary>
    internal static async Task<string> IgnoreDigestAsync(
        string worktree, GitRunner runner, IReadOnlyDictionary<string, string> env, CancellationToken ct) =>
        AIIgnore.Digest(await AIIgnore.LoadAsync(worktree, runner, env, ct).ConfigureAwait(false));

    // MARK: Tool rows

    /// <summary>A tool entry's row as the chat shows it, one line: "Ran git log -S foo · 3 commits"; a failed call:
    /// "git_blame failed: " and the first line of its error; <c>get_settings</c>: "Read settings". The call's arguments
    /// are model output: plain text, without control or bidi characters, capped (<see cref="DisplayText.Sanitize"/>).
    /// Ported from AIChatMessageView.swift at ee39bcc (<c>AIChatToolRow.title</c>).</summary>
    internal static string ToolRowTitle(AIChatEntry entry)
    {
        string title;
        if (entry.ToolCall is not { } call)
        {
            title = entry.Text;
        }
        else if (entry.IsError)
        {
            var reason = (entry.ToolOutput ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault() ?? "";
            title = reason.Length == 0 ? entry.Text : entry.Text + ": " + reason;
        }
        else if (call.Name == "get_settings")
        {
            title = "Read settings";
        }
        else
        {
            var at = entry.Text.IndexOf(" · ", StringComparison.Ordinal);
            var summary = at < 0 ? "" : entry.Text[at..];
            title = string.Join(' ', ["Ran", DisplayName(call.Name), .. ToolArguments(call)]) + summary;
        }

        return DisplayText.Sanitize(title);
    }

    private static string DisplayName(string name) =>
        name == "read_file" ? "read file" : name.Replace("git_", "git ", StringComparison.Ordinal);

    /// <summary>The call's key arguments, git-style: <c>-S foo</c>, a revision, <c>from..to</c>, a path,
    /// <c>-L 3,9</c>.</summary>
    private static List<string> ToolArguments(AIToolCall call)
    {
        Dictionary<string, JsonElement>? input;
        try
        {
            input = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(call.InputJSON);
        }
        catch (JsonException)
        {
            return [];
        }

        if (input is null)
            return [];

        string? Value(string key)
        {
            if (!input.TryGetValue(key, out var value))
                return null;
            return value.ValueKind switch
            {
                JsonValueKind.String when value.GetString() is { } text => text.Contains(' ', StringComparison.Ordinal)
                    ? $"\"{text}\""
                    : text,
                JsonValueKind.Number when value.TryGetInt64(out var number) =>
                    number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => null,
            };
        }

        string? Flag(string name, string key) => Value(key) is { } value ? $"{name} {value}" : null;
        var lines = Value("start_line") is null && Value("end_line") is null
            ? null
            : $"-L {Value("start_line") ?? ""},{Value("end_line") ?? ""}";
        string?[] parts = call.Name switch
        {
            "git_log" => [Flag("-S", "search"), Flag("-G", "regex"), Flag("-n", "max_count"), Value("revision"),
                Value("path")],
            "git_diff" => [Value("from") is { } from ? (Value("to") is { } to ? $"{from}..{to}" : from) : null,
                Value("path")],
            "git_blame" or "read_file" => [lines, Value("revision"), Value("path")],
            "git_grep" =>
            [
                input.TryGetValue("fixed_strings", out var fixedStrings) && fixedStrings.ValueKind == JsonValueKind.True
                    ? "-F"
                    : null,
                Value("pattern"), Value("revision"), Value("path"),
            ],
            _ => [Value("revision"), Value("path")],
        };
        return [.. parts.OfType<string>()];
    }

    // MARK: Turn state

    /// <summary>One turn: its token, the answer's entry, and what the worker queued for the UI thread (under
    /// <see cref="Gate"/>).</summary>
    private sealed class Turn(Guid replyId, string logName)
    {
        /// <summary>Cancelled by Stop and every other end of the turn; never disposed, as the worker may still read
        /// it.</summary>
        public CancellationTokenSource Cancel { get; } = new();

        public Guid ReplyId { get; } = replyId;

        public string LogName { get; } = logName;

        public Lock Gate { get; } = new();

        public List<Pending> Queue { get; } = [];

        /// <summary>A drain is queued (or waiting for the throttle): more items join it.</summary>
        public bool DrainQueued { get; set; }

        /// <summary>The answer's entry shows text: the next text waits for the throttle.</summary>
        public bool TextShown { get; set; }

        /// <summary>When the text was last written (<see cref="Stopwatch.GetTimestamp"/>).</summary>
        public long ShownAt { get; set; }

        /// <summary>The tool rows' counts and digests by internal run counter, from the tool run until the loop reports
        /// the result. Under <see cref="Gate"/>.</summary>
        public Dictionary<int, AIChatToolRun> ToolRuns { get; } = [];

        /// <summary>The counters of the calls announced and not yet answered, by the model's call id (which may repeat
        /// or be empty), oldest first. Under <see cref="Gate"/>.</summary>
        public Dictionary<string, Queue<int>> RunKeys { get; } = new(StringComparer.Ordinal);

        /// <summary>The last internal run counter given. Under <see cref="Gate"/>.</summary>
        public int RunCounter;
    }

    /// <summary>What a turn's worker queued for the UI thread.</summary>
    private abstract record Pending
    {
        private Pending()
        {
        }

        /// <summary>Streamed text; adjacent pieces are merged.</summary>
        public sealed record Text(StringBuilder Value) : Pending;

        /// <summary>A tool call or a new step: what the step wrote is dropped from the answer.</summary>
        public sealed record Clear : Pending
        {
            public static Clear Instance { get; } = new();
        }

        /// <summary>A tool call's result, with its run's count and digest (null when it was refused).</summary>
        public sealed record Tool(AIToolCall Call, AIToolResult Result, AIChatToolRun? Run) : Pending;
    }
}
