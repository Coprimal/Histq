// Ported from RepoSession.swift at 52c12c9: UndoStatus (490), historyAvailability, undo and redo (5361-5394), the
// write runner's mapping of a write to its operation (perform and run, 6104 and 6249), lastNotUndoable (1121); the
// success toast from ToastHost.swift at 52c12c9 (46); the failure hints from FailureHints.hint (RepoActionBar.swift
// 328-413 at 52c12c9; the sign-in, host key, token and per-remote fetch ones at 24127bc, 346-397 and 419-425) and the
// failure toast's title, hint and message (OperationToast.failure, ToastHost.swift 96-114 at 888c259); the running
// operations the footer shows (RunningOperation and running, RepoSession.swift 534 and 1052 at 888c259); the push
// failure hint (FailureHints.hint, RepoActionBar.swift 398-400 at 888c259) and its Pull action (FailureHints.Action and
// perform, RepoActionBar.swift 298-320, 398-401 and 451-452 at 76522de), and the failure an offer answers instead of
// a toast (offerForcePush and offerCheckoutPull in run, RepoActionBar.swift 87-161 at 888c259). The writes after which
// the submodules follow the commits HEAD records (movesSubmodules, the gitlinks read before them and the auto-update
// after them in run, RepoSession.swift 6572-6574, 6640-6645 and 6671-6684 at 888c259; RepoTabSession.Submodules.cs).
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.Core;
using Microsoft.UI.Xaml;

namespace Histq.App.Repo;

/// <summary>
/// The undo journal's next entries as Undo and Redo see them (UndoStatus at 52c12c9; <c>UndoJournal.LoadAsync</c>: the
/// stage and unstage entries the index moved on from left out), read with each status the tab hands out and after each
/// write. The titles (<c>Commit "Fix login"</c>) are raw: the journal file is untrusted, so they are sanitized where they
/// are shown (<see cref="HistoryAvailability.ToolTip"/>, the toasts).
/// </summary>
internal sealed record UndoStatus
{
    /// <summary>Nothing read yet: nothing to undo or redo.</summary>
    public static readonly UndoStatus Empty = new();

    public string? Undo { get; init; }

    public string? Redo { get; init; }

    /// <summary>What Undo and Redo would step while an operation is stopped: its resolved files.</summary>
    public string? ResolveUndo { get; init; }

    public string? ResolveRedo { get; init; }

    /// <summary>A merge, rebase, cherry-pick, revert or patch apply is in progress.</summary>
    public bool OperationInProgress { get; init; }

    /// <summary>Why the journal gives nothing: <see cref="UndoErrorKind.UnreadableJournal"/> (the Mac's
    /// <c>isUnreadable</c>), or <see cref="UndoErrorKind.NoJournal"/> (no state folder); null when it was read.</summary>
    public UndoErrorKind? Unavailable { get; init; }
}

/// <summary>Whether Undo (or Redo) can run now (<paramref name="IsEnabled"/>), and its tooltip: <c>Undo Commit "Fix
/// login"</c> (sanitized), else why not ("Nothing to undo", "Undo: close the open dialog first"). The command bar, the
/// Edit menu and the shortcuts show the same.</summary>
internal readonly record struct HistoryAvailability(bool IsEnabled, string ToolTip);

/// <summary>
/// One user operation for <see cref="RepoTabSession.RunAsync{T}"/>: its <paramref name="Title"/> (raw: the toasts
/// sanitize it) names it in a failure's toast and, with <see cref="ShowsSuccess"/>, in the success toast.
/// </summary>
internal sealed record RepoOperation(string Title)
{
    /// <summary>The WIP controls drawn busy while it runs.</summary>
    public IReadOnlyList<WriteKey> Busy { get; init; } = [];

    /// <summary>Files drawn in Staged (<see cref="ToStaged"/>) or Unstaged from the click until a refresh that read the
    /// result has been handed out.</summary>
    public IReadOnlyList<FileChange>? Moving { get; init; }

    public bool ToStaged { get; init; }

    /// <summary>A stopped pull's changes that git kept in a stash meanwhile are a warning, and the operation counts as
    /// done (a commit that concluded the pull is made, or a stash that ended it is saved). Also a
    /// stash that git saved without taking all its changes out of the worktree.</summary>
    public bool AutostashIsDone { get; init; }

    /// <summary>Once it went through, a success toast titled <see cref="RepoOperation.Title"/>, with no detail (the
    /// Mac's says "Done").</summary>
    public bool ShowsSuccess { get; init; }

    /// <summary>What the journal cannot take back about it (a push, a fetch: from M5): the greyed Undo's tooltip until a
    /// later operation goes through. Null for a local write, which clears it.</summary>
    public string? NotUndoable { get; init; }

    /// <summary>It may change the stashes or the status (a stash push, apply, pop or drop, an undo or a redo):
    /// <see cref="RepoTabSession.StashesStale"/> from its start until a refresh that read its result was handed
    /// out.</summary>
    public bool ChangesStashes { get; init; }

    /// <summary>Its own hint for a failure (raw: the toast sanitizes it), else null: a refused <c>branch -d</c> says the
    /// branch has commits no other branch has. Asked before the error's own hint.</summary>
    public Func<Exception, string?>? Hint { get; init; }

    /// <summary>The action of its hint for a failure (FailureHints.Action, RepoActionBar.swift 298-320 at 76522de): the
    /// failure toast's button, such as a rejected push's Pull (<see cref="RepoTabSession.PushFailureAction"/>); null
    /// for none.</summary>
    public Func<Exception, ToastAction?>? HintAction { get; init; }

    /// <summary>It makes commits or writes to a remote (the Mac's <c>Write.needsProfile</c>): a workspace tab whose
    /// profile this machine does not have refuses it (<see cref="ProfileMissingError"/>), so it never acts with the
    /// user's own identity instead.</summary>
    public bool NeedsProfile { get; init; }

    /// <summary>It talks to a remote (the Mac's <c>Write.isNetwork</c>): its operations get the profile's account
    /// tokens, read for it off the UI thread. Local writes never get them.</summary>
    public bool IsNetwork { get; init; }

    /// <summary>A network write's own remote (a user fetch, a push, a pull; null: the upstream's) and how it runs again: a
    /// failure on an unknown host key then also raises <see cref="RepoTabSession.HostKeyUntrusted"/> (the Mac's
    /// checkHostKey for any write with a remote). Null for every other operation.</summary>
    public FetchRetry? Retry { get; init; }

    /// <summary>Asked with a failure on the UI thread before its toast: true when the operation's own flow answers it
    /// with an offer instead (a rejected push's Force Push, a pull of a branch that is not checked out's Checkout &amp;
    /// Pull: offerForcePush and offerCheckoutPull, RepoActionBar.swift 87-161 at 888c259), and no failure toast is shown.
    /// Null: every failure is a toast.</summary>
    public Func<Exception, bool>? OffersInstead { get; init; }

    /// <summary>It may move HEAD or the working tree to other commits (the Mac's movesSubmodules): HEAD's gitlinks are
    /// read before it, and once it went through (no operation in progress, no conflict) the submodules still on their
    /// old commit follow, when <see cref="PrefKey.AutoUpdateSubmodules"/> is on.</summary>
    public bool MovesSubmodules { get; init; }

    /// <summary>Asked with a failure on the UI thread before its toast (a stop on conflicts too): the commit box's
    /// message when it could not put it back (the box changed meanwhile), with its Put Back Message; null when it was
    /// put back. The failure is then one card (WIPPanel.swift 1004-1032 at d4ecc67): git's message, then that message
    /// after "Commit message:", Put Back Message as its button and, but on conflicts, Ask AI sending both. Null: none.
    /// </summary>
    public Func<LostMessage?>? LostMessage { get; init; }
}

/// <summary>A failed commit's message the commit box could not put back (<see cref="RepoOperation.LostMessage"/>): its
/// <paramref name="Text"/> as sent (raw) and <paramref name="PutBack"/>, which puts the box's draft back as it was when
/// Commit was pressed (the Mac's <c>session.commitDraft = draft</c>). UI thread.</summary>
internal sealed record LostMessage(string Text, Action PutBack);

/// <summary>What <see cref="RepoTabSession.RunAsync{T}"/> did: whether the operation went through, and its value then
/// (a stash apply's <c>StashApplyOutcome</c>); default after a failure. <paramref name="Refresh"/> is the serial its
/// refresh needs: data handed out with that serial or a later one was read after the write (0: none was asked).</summary>
internal readonly record struct OperationResult<T>(bool Done, T? Value, int Refresh = 0);

/// <summary>
/// The tab's operation runner and its Undo/Redo.
/// <para>
/// <see cref="RunAsync{T}"/> runs every user write (the WIP panel's, Edit Message, Undo and Redo, and each M4 write from
/// here on) on the session's runner (its write lane), off the UI thread, between the watcher's own-change marks; then
/// asks for the refresh of the status and the refs (held while the tab is hidden) and reads the journal's next titles
/// again before Undo turns on: it never names an entry already stepped. A failure is one <see cref="WriteFailed"/>
/// toast (UndoError's refusals in their own words; <see cref="Failure"/>: "&lt;title&gt; failed", the Mac's hint, git's
/// whole message);
/// a success with <see cref="RepoOperation.ShowsSuccess"/> one <see cref="OperationSucceeded"/>.
/// </para>
/// <para>
/// API for the History controls (the command bar's capsule, the Edit menu, Ctrl+Z / Ctrl+Shift+Z, phase 10.2): on the UI
/// thread, ask <see cref="Availability"/> for the enabled state and the tooltip; listen to <see cref="HistoryChanged"/>
/// (a write started or ended, the titles changed) and to <see cref="DialogGate.Changed"/> (a dialog came up or left in
/// the window), then ask again; run <see cref="UndoAsync"/> / <see cref="RedoAsync"/>, which check the same again. Both
/// take the window's root: Undo and Redo are off while a dialog is up in it (the Mac's <c>hasModal</c>). No
/// confirmation: an undo or a redo only moves between recorded states and can itself be taken back.
/// </para>
/// </summary>
internal sealed partial class RepoTabSession
{
    // UI thread: the writes running, the journal's last titles, the last operation the journal could not take back.
    private int _runningWrites;
    private UndoStatus _undoStatus = UndoStatus.Empty;
    private string? _lastNotUndoable;

    /// <summary>UI thread: the move-write numbers of the writes with <see cref="RepoOperation.ChangesStashes"/> whose
    /// refresh's stashes have not been handed out yet (<see cref="StashesStale"/>), each with the serial that refresh
    /// needs (<see cref="int.MaxValue"/> while the write runs).</summary>
    private readonly Dictionary<int, int> _stashWrites = [];

    // UI thread: the history reads' numbers (a read started earlier never replaces a later one's titles), and the
    // reads asked for by status hand-outs (one at a time; one asked meanwhile runs after it).
    private int _historyReads;
    private int _historyShown;
    private bool _historyReading;
    private bool _historyAgain;

    /// <summary>Undo's and Redo's state changed: a write started or ended, or the journal's titles were read again. Ask
    /// <see cref="Availability"/>. UI thread.</summary>
    internal event Action? HistoryChanged;

    /// <summary>An operation with <see cref="RepoOperation.ShowsSuccess"/> went through, or a push or a pull did
    /// (RepoTabSession.Remote.cs): its raw title and what it changed (raw; null: none, the toast has no detail), for a
    /// success toast in this tab's window. UI thread.</summary>
    internal event Action<string, string?>? OperationSucceeded;

    /// <summary>UI thread: the operations running, oldest first (the Mac's <c>running</c>); one object per operation, so
    /// two of the same title end apart.</summary>
    private readonly List<RunningOperation> _running = [];

    /// <summary><see cref="RunningTitle"/> may have changed: an operation started or ended. UI thread.</summary>
    internal event Action? RunningChanged;

    /// <summary>The newest operation still running (raw: the footer sanitizes it), whatever started it; null when none.
    /// Set in the click's frame (<see cref="RunAsync{T}"/> adds it before its first await). UI thread.</summary>
    internal string? RunningTitle => _running.Count > 0 ? _running[^1].Title : null;

    /// <summary>The journal's next entries as last read. UI thread.</summary>
    internal UndoStatus History => _undoStatus;

    /// <summary>A write of this tab runs, or its end's read of the journal's titles (Undo and Redo are off): a probe
    /// that steps Undo twice waits for it to clear (or for <see cref="HistoryChanged"/>). UI thread.</summary>
    internal bool IsWriting => _runningWrites > 0;

    /// <summary>
    /// Whether Undo (<paramref name="redo"/> false) or Redo can run now, and its tooltip (historyAvailability at
    /// 52c12c9): off while a write of this tab runs, while a dialog is up in <paramref name="root"/>'s window (null: no
    /// window, a QA probe), while an operation is in progress unless the next step is a file resolved during it, or when
    /// the journal cannot be read. UI thread.
    /// </summary>
    internal HistoryAvailability Availability(bool redo, XamlRoot? root)
    {
        string verb = redo ? "Redo" : "Undo";
        if (_runningWrites > 0)
            return new(false, verb + ": running…");
        // The toolbar stays live above a dialog: an undo there would change the state a confirmation or form describes.
        if (root is not null && DialogGate.IsShowing(root))
            return new(false, verb + ": close the open dialog first");
        UndoStatus status = _undoStatus;
        if (status.OperationInProgress)
        {
            // Only a file resolved during this operation can be taken back (UndoJournal.StepAsync checks it is the same).
            return NextTitle(redo) is { } resolve
                ? new(true, verb + " " + DisplayText.Sanitize(resolve))
                : new(false, new UndoError(UndoErrorKind.OperationInProgress).Message);
        }

        if (status.Unavailable is { } kind)
            return new(false, new UndoError(kind).Message);
        if ((redo ? status.Redo : status.Undo) is { } title)
            return new(true, verb + " " + DisplayText.Sanitize(title));
        if (!redo && _lastNotUndoable is { } reason)
            return new(false, reason);
        return new(false, redo ? "Nothing to redo" : "Nothing to undo");
    }

    /// <summary>Takes back the journal's next entry when <see cref="Availability"/> allows it now (nothing otherwise).
    /// Its success toast is titled <c>Undo &lt;title&gt;</c>; a refusal (the repository moved on, objects pruned) is a
    /// failure toast with UndoError's message, and nothing changed then. True when it went through. UI thread; returns
    /// there.</summary>
    internal Task<bool> UndoAsync(XamlRoot? root) => StepAsync(redo: false, root);

    /// <summary>Replays the last undone entry; as <see cref="UndoAsync"/>.</summary>
    internal Task<bool> RedoAsync(XamlRoot? root) => StepAsync(redo: true, root);

    /// <summary>The title of what Undo (<paramref name="redo"/> false) or Redo steps next: while an operation is in
    /// progress, a file resolved during it, else the main history's entry. UI thread.</summary>
    private string? NextTitle(bool redo) => _undoStatus.OperationInProgress
        ? redo ? _undoStatus.ResolveRedo : _undoStatus.ResolveUndo
        : redo ? _undoStatus.Redo : _undoStatus.Undo;

    private async Task<bool> StepAsync(bool redo, XamlRoot? root)
    {
        if (_disposed || !Availability(redo, root).IsEnabled || NextTitle(redo) is not { } title)
            return false;
        var operation = new RepoOperation((redo ? "Redo " : "Undo ") + title)
        {
            ShowsSuccess = true, ChangesStashes = true, MovesSubmodules = true,
        };
        OperationResult<UndoJournal.Entry> result = await RunAsync(
            operation, (ops, ct) => redo ? ops.RedoAsync(ct) : ops.UndoAsync(ct));
        return result.Done;
    }

    /// <summary><see cref="RunAsync{T}"/> for an operation without a value: true when it went through.</summary>
    internal async Task<bool> RunAsync(RepoOperation operation, Func<GitOperations, CancellationToken, Task> write) =>
        (await RunAsync(operation, async (ops, ct) =>
        {
            await write(ops, ct).ConfigureAwait(false);
            return true;
        })).Done;

    /// <summary>
    /// Runs <paramref name="write"/> as <paramref name="operation"/> (it gets the tab's operations and the session's
    /// token, which it passes to every operation: a write still waiting in the lane when the tab closes is cancelled
    /// then): its controls busy and its files moved from now,
    /// <see cref="HistoryChanged"/> at once (Undo and Redo turn off in the click's frame), the write off the UI thread
    /// in the write lane between the own-change marks, then the refresh (also after a failure: it may have done part of
    /// its work). A failure raises <see cref="WriteFailed"/> (none for a cancelled session), just after
    /// <see cref="HostKeyUntrusted"/> for a fetch's unknown host key (<see cref="RepoOperation.Retry"/>); a success sets the last
    /// not-undoable reason, then <paramref name="warning"/> may turn its value into a warning toast (a stash apply that
    /// cannot be undone: <see cref="WriteFailed"/> with that detail), else, with
    /// <see cref="RepoOperation.ShowsSuccess"/>, it raises <see cref="OperationSucceeded"/>.
    /// The task ends with the write; <see cref="IsWriting"/> stays true (Undo and Redo off) until the journal's titles
    /// are read again, then <see cref="HistoryChanged"/>. A write still waiting in the lane when the tab closes is
    /// cancelled; one that runs is never cancelled or killed. UI thread; returns there.
    /// </summary>
    internal async Task<OperationResult<T>> RunAsync<T>(
        RepoOperation operation, Func<GitOperations, CancellationToken, Task<T>> write, Func<T, string?>? warning = null)
    {
        if (_disposed)
            return default;
        foreach (WriteKey key in operation.Busy)
            _busy[key] = _busy.GetValueOrDefault(key) + 1;
        int moveWrite = 0;
        if (operation.Moving is { Count: > 0 } || operation.ChangesStashes)
            moveWrite = ++_moveWrites;
        if (operation.Moving is { Count: > 0 } moving)
        {
            foreach (FileChange file in moving)
                _moves[file.Path] = new WipMove(file, operation.ToStaged, moveWrite);
        }

        // Released (ReleaseMoves) once data read by a pass that took this write's refresh was handed out.
        if (operation.ChangesStashes)
            _stashWrites[moveWrite] = int.MaxValue;

        _runningWrites++;
        RunningOperation running = BeginRunning(operation.Title);
        WritesChanged?.Invoke();
        RaiseHistoryChanged();
        var refresh = new StrongBox<int>();
        var submodules = new StrongBox<IReadOnlyDictionary<string, string>?>();
        bool done = false;
        bool kept = false;
        T? value = default;
        try
        {
            try
            {
                value = await RunWriteAsync(operation, write, refresh, submodules);
                done = true;
            }
            catch (GitError error) when (operation.AutostashIsDone && error.Kind == GitErrorKind.AutostashKept)
            {
                done = kept = true;
                if (!_disposed)
                    WriteFailed?.Invoke(Warning(operation.Title, error.Message));
            }
            catch (Exception error)
            {
#if HISTQ_QA
                QaOperationFailed?.Invoke(operation.Title, error);
#endif
                if (!_disposed && error is not OperationCanceledException && operation.OffersInstead?.Invoke(error) != true)
                {
                    // Just before its failure: the window's toast for it then offers Trust Host….
                    OfferHostKeyTrust(operation, error);
                    WriteFailed?.Invoke(Failure(operation, error));
                }
            }
            finally
            {
                // Also when a failure's handler throws: the footer's running status ends with the write (its
                // handlers' failures are logged), no control stays busy, no move stays drawn.
                EndRunning(running);
                foreach (WriteKey key in operation.Busy)
                {
                    int count = _busy.GetValueOrDefault(key) - 1;
                    if (count > 0)
                        _busy[key] = count;
                    else
                        _busy.Remove(key);
                }

                if (moveWrite != 0)
                    AwaitRelease(moveWrite, refresh.Value);
            }

            if (!_disposed)
                WritesChanged?.Invoke();
            if (done && !_disposed)
            {
                _lastNotUndoable = operation.NotUndoable;
                // Kept changes already had their warning, and there is no value to look at.
                if (!kept && warning is not null && warning(value!) is { } detail)
                    WriteFailed?.Invoke(Warning(operation.Title, detail));
                else if (!kept && operation.ShowsSuccess)
                    OperationSucceeded?.Invoke(operation.Title, null);
                // Not after changes kept in a stash: the write stopped short (the Mac's catch of autostashKept).
                if (!kept && submodules.Value is { } before)
                    _ = AutoUpdateSubmodulesAfterAsync(before);
            }
        }
        finally
        {
            // Also when a handler throws: Undo never stays off.
            _ = EndWriteAsync();
        }

        return new(done, value, refresh.Value);
    }

    /// <summary>The most lines of a warning toast's detail (the Mac's card shows the first 6 of a message); the rest are
    /// counted on one more line. A failure's message is capped by the card (ToastHost), whole behind its Copy.</summary>
    private const int FailureLines = 6;

    /// <summary>The most text elements of one of those lines.</summary>
    private const int FailureLineLength = 200;

    /// <summary>The most text elements of the hint: a sign-in hint with its no-account note, or the hints of several
    /// failed remotes joined, run past one line's cap. The toast's own cap of a detail line (ToastHost's DetailLimit).</summary>
    private const int FailureHintLength = 300;

    /// <summary>The most text elements of a host, remote group or config key named in a hint.</summary>
    private const int HintNameLength = 100;

    /// <summary>A failed operation's toast (OperationToast.failure, ToastHost.swift 96-114 at 888c259): titled
    /// "&lt;title&gt; failed", or "&lt;title&gt; stopped on conflicts" for a stop on conflicts; its hint, when the
    /// failure is a known case (<see cref="RepoOperation.Hint"/>, else <see cref="FailureHint"/>; at most
    /// <see cref="FailureHintLength"/> text elements, sanitized), as its detail; the whole message (git's stderr as it
    /// wrote it, redacted, or Histq's words, <see cref="WriteText"/>) for the card's first lines and its Copy button;
    /// the hint's action (<see cref="RepoOperation.HintAction"/>) as its button; and, but for a stop on conflicts
    /// (Explain Conflict covers it), what its Ask AI sends (<see cref="WriteProblem.AskAI"/>: the operation's title and
    /// that whole message, RepoSession.report at ee39bcc). A commit whose message the box could not put back
    /// (<see cref="RepoOperation.LostMessage"/>, asked here) is the one card of WIPPanel.swift 1014-1032 at d4ecc67:
    /// that message after git's ("Commit message:"), Put Back Message in place of the hint's action, and Ask AI sending
    /// git's message and the commit's message apart.</summary>
    private static WriteProblem Failure(RepoOperation operation, Exception error)
    {
        bool conflict = error is GitError { Kind: GitErrorKind.Conflict };
        string title = conflict ? operation.Title + " stopped on conflicts" : operation.Title + " failed";
        string? hint = (operation.Hint?.Invoke(error) ?? FailureHint(error)) is { } text
            ? DisplayText.Sanitize(text, FailureHintLength)
            : null;
        string message = WriteText(error);
        LostMessage? lost = operation.LostMessage?.Invoke();
        AIFailure? askAI = conflict ? null : new AIFailure(operation.Title, message, lost?.Text);
        if (lost is null)
        {
            return new WriteProblem(ToastKind.Failure, title, hint, message, operation.HintAction?.Invoke(error))
            {
                AskAI = askAI,
            };
        }

        // Set after the failure's own, as the Mac's (a conflict's card has no action of its own): the card stays until
        // the message is put back or it is closed.
        var putBack = new ToastAction("Put Back Message", () =>
        {
            lost.PutBack();
            return true;
        });
        return new WriteProblem(ToastKind.Failure, title, hint, message + "\n\nCommit message:\n" + lost.Text, putBack)
        {
            AskAI = askAI,
        };
    }

    /// <summary>A warning's toast (OperationToast.warning): <paramref name="title"/> as is, and
    /// <paramref name="detail"/> at most <see cref="FailureLines"/> lines of <see cref="FailureLineLength"/> text
    /// elements, each sanitized.</summary>
    private static WriteProblem Warning(string title, string detail) =>
        new(ToastKind.Warning, title, CappedLines(detail, FailureLines, FailureLineLength));

    /// <summary>
    /// The Mac's hint for a failure of a known kind (FailureHints.hint, RepoActionBar.swift 382-413 at 52c12c9 and
    /// 346-397 at 24127bc): a fetch of several remotes (<see cref="FetchFailureHint"/>), a sign-in after the token was
    /// kept back (<see cref="WithheldHint"/>), a missing histq-askpass.exe (Windows only), a rolled-back Stash &amp;
    /// Rebase (its message names the files), a sign-in git was refused, an unknown or a changed host key (the unknown
    /// one is what <see cref="IsUnknownHostKey"/> offers to trust), a branch that cannot be fast-forwarded (not a
    /// push's), a git that took too long; a stop on conflicts gets the detail of the Mac's "stopped on conflicts" toast
    /// (OperationToast.failure, ToastHost.swift 101-104), as its banner takes over. None for another git's index.lock
    /// (<see cref="WriteText"/> already says it all) or for changes kept in a stash (the Mac's runner shows only
    /// "Changes kept in stash abc1234.", RepoSession.swift 6398-6400). Names in it are sanitized; the toast sanitizes
    /// the whole hint again.
    /// </summary>
    private static string? FailureHint(Exception error) => error switch
    {
        RemoteFetchFailure fetch => FetchFailureHint(fetch),
        NetworkTokenWithheld withheld => WithheldHint(withheld.Reason),
        AskPassMissingError => "Reinstall Histq to put it back.",
        GitOperationError { Kind: GitOperationErrorKind.RebaseWouldConflict } =>
            "Commit or stash your changes, then rebase again to resolve the conflicts.",
        GitError { Kind: GitErrorKind.Auth } => AuthHint,
        GitError { Kind: GitErrorKind.HostKey } git => HostKeyTrust.IsKeyChanged(git)
            ? "The host's SSH key has changed since the last connection. Someone may be intercepting it. Histq will not "
                + "trust the new key: check it with the host, then fix %USERPROFILE%\\.ssh\\known_hosts yourself."
            : "This host's SSH key is not trusted yet. Compare its fingerprints before trusting it.",
        GitError { Kind: GitErrorKind.Conflict } => "Resolve the conflicted files to continue.",
        GitError { Kind: GitErrorKind.NonFastForward } =>
            "The branches have diverged: this cannot be done as a fast-forward.",
        GitError { Kind: GitErrorKind.Timeout } => "Git took too long and was stopped.",
        _ => null,
    };

    /// <summary>A push's own hint (<see cref="RepoOperation.Hint"/>; FailureHints.hint, RepoActionBar.swift 398-400 at
    /// 888c259): a push the remote refused as not a fast-forward (its branch has commits this one lacks, or a lease that
    /// no longer holds). Null otherwise: <see cref="FailureHint"/> then maps the rest (sign-in, host key, timeout).
    /// A pull has no hint of its own on the Mac: its diverged branch, conflicts, sign-in, host key and timeout are
    /// <see cref="FailureHint"/>'s.</summary>
    internal static string? PushFailureHint(Exception error) =>
        error is GitError { Kind: GitErrorKind.NonFastForward }
            ? "The remote has commits this branch does not have. Pull first, then push again."
            : null;

    /// <summary>The action of <see cref="PushFailureHint"/>'s hint (FailureHints.hint and perform, RepoActionBar.swift
    /// 398-401 and 451-452 at 76522de): Pull, which runs the toolbar's Pull (<see cref="PullAsync"/>: the checked-out
    /// branch, in the preferred mode), its running status in the click's turn and git off the UI thread; the card then
    /// closes. Null for any other failure.</summary>
    internal ToastAction? PushFailureAction(Exception error) =>
        error is GitError { Kind: GitErrorKind.NonFastForward }
            ? new ToastAction("Pull", () =>
            {
                _ = PullAsync();
                return true;
            })
            : null;

#if HISTQ_QA
    /// <summary>The hint line a failed operation's toast shows for <paramref name="error"/>: <see cref="FailureHint"/>
    /// sanitized and capped as <see cref="Failure"/> does; null when it has none. For the QA op-run, whose fetch
    /// steps do not go through the operation runner.</summary>
    internal static string? QaFailureHint(Exception error) =>
        FailureHint(error) is { } hint ? DisplayText.Sanitize(hint, FailureHintLength) : null;
#endif

    /// <summary>A refused sign-in (authText, RepoActionBar.swift 419-420 at 24127bc).</summary>
    private const string AuthHint = "Git could not sign in to the remote. Check that your SSH key is loaded (ssh-add) or "
        + "that a credential helper knows this host.";

    /// <summary>Added to <see cref="AuthHint"/> for an https remote on a host the tab's profile has no account for
    /// (noAccountText, RepoActionBar.swift 423-425 at 76522de): Settings › Integrations is where an account is
    /// added. Text only, as on the Mac.</summary>
    private static string NoAccountHint(string host) =>
        $"{Shown(host)} has no account in this tab's profile: add one in Settings › Integrations, or use SSH.";

    /// <summary>Why the token gate kept the account token back (RepoActionBar.swift 366-382 at 24127bc).</summary>
    private static string WithheldHint(NetworkTokenWithheld.WithheldReason reason) => reason switch
    {
        NetworkTokenWithheld.WithheldReason.RepoNetworkConfig config =>
            $"This repository's config has settings that could expose your account token ({ShownKeys(config.Keys)}), "
            + "so Histq did not send it. Remove them, or sign in with a credential helper of your own.",
        NetworkTokenWithheld.WithheldReason.SubmoduleRecursion recursion =>
            $"Submodule recursion is on ({ShownKeys(recursion.Keys)}), so Histq did not send your account token. Turn "
            + "it off, or sign in with a credential helper of your own.",
        NetworkTokenWithheld.WithheldReason.NoAccount account => AuthHint + " " + NoAccountHint(account.Host),
        NetworkTokenWithheld.WithheldReason.RemoteGroup group =>
            $"A remote group has the name {Shown(group.Name)} (remotes.{Shown(group.Name)} in your git config), so git "
            + "fetches the group's remotes and Histq did not send your account token. Rename or remove the group, or "
            + "sign in with a credential helper of your own.",
        _ => AuthHint,
    };

    /// <summary>
    /// A fetch in which remotes failed (RepoActionBar.swift 346-365 at 24127bc): one failed remote gets its own cause's
    /// hint; several get the sign-in hint once, then each other hint once, then each host without an account. The
    /// message under the hint names each failed remote with git's words.
    /// </summary>
    private static string? FetchFailureHint(RemoteFetchFailure fetch)
    {
        if (fetch.Failures.Count == 1)
            return FailureHint(fetch.Failures[0].Error);
        var texts = new List<string>();
        var notes = new List<string>();
        foreach (RemoteFetchFailure.Failure failure in fetch.Failures)
        {
            if (failure.Error is NetworkTokenWithheld { Reason: NetworkTokenWithheld.WithheldReason.NoAccount account })
            {
                texts.Add(AuthHint);
                notes.Add(NoAccountHint(account.Host));
            }
            else if (FailureHint(failure.Error) is { } text)
            {
                texts.Add(text);
            }
        }

        List<string> unique = [.. texts.Concat(notes).Distinct(StringComparer.Ordinal)];
        return unique.Count == 0 ? null : string.Join(" ", unique);
    }

    private static string Shown(string name) => DisplayText.Sanitize(name, HintNameLength);

    private static string ShownKeys(IReadOnlyList<string> keys) => string.Join(", ", keys.Select(Shown));

    /// <summary>
    /// Whether <paramref name="error"/> is ssh refusing a host whose key known_hosts does not have yet: a
    /// <see cref="GitErrorKind.HostKey"/> <see cref="GitError"/>, or a <see cref="RemoteFetchFailure"/> of one remote
    /// whose cause is one (what the Mac's checkHostKey looks at, RepoSession.swift 6964-6967 at 24127bc). Never for a
    /// changed key (<see cref="HostKeyTrust.IsKeyChanged"/>: it is refused, not trusted) or for several failed remotes.
    /// <paramref name="host"/> is the host ssh named (<see cref="HostKeyTrust.HostFromGitError"/>), null when it named
    /// none (only "Host key verification failed."): the caller then takes it from a remote's URL
    /// (<see cref="HostKeyTrust.HostFromRemoteUrl"/>) as the Mac's remoteHost does (6969, 7008-7023): the failed
    /// <paramref name="remote"/>, else the operation's own remote, the current branch's upstream's, else the first remote
    /// with an ssh URL. <paramref name="remote"/> is the failed remote of a <see cref="RemoteFetchFailure"/> (raw: a name
    /// <c>git remote</c> listed), the one a retry fetches; null for a plain <see cref="GitError"/>.
    /// </summary>
    internal static bool IsUnknownHostKey(Exception error, out HostKeyTrust.Host? host, out string? remote)
    {
        RemoteFetchFailure.Failure? single = error is RemoteFetchFailure { Failures.Count: 1 } fetch ? fetch.Failures[0] : null;
        remote = single?.Remote;
        if ((single?.Error ?? error) is GitError { Kind: GitErrorKind.HostKey } git && !HostKeyTrust.IsKeyChanged(git))
        {
            host = HostKeyTrust.HostFromGitError(git);
            return true;
        }

        host = null;
        remote = null;
        return false;
    }

    /// <summary>A write ended: the journal's titles are read again, and only then does it stop counting as running,
    /// so Undo never names the entry this write stepped or added. The caller already has its result (a line staged from
    /// a diff reads its diff again at once). Never throws. UI thread.</summary>
    private async Task EndWriteAsync()
    {
        try
        {
            await ReadHistoryAsync();
        }
        finally
        {
            _runningWrites--;
        }

        if (!_disposed)
            RaiseHistoryChanged();
    }

    /// <summary>
    /// Off the UI thread: once the tab's profile is resolved (<see cref="ProfileResolved"/>), <paramref name="write"/>
    /// with the operations of <paramref name="operation"/> (<see cref="WriteOperationsAsync"/>: refused there when it
    /// needs a missing profile) between the watcher's own-change marks, then (also after a failure) the refresh of the
    /// status and the refs (a load, so a pass always hands out data) through <see cref="Request"/>, held while hidden;
    /// <paramref name="refresh"/> gets the serial a pass must take. A write that <see cref="RepoOperation.MovesSubmodules"/>
    /// first reads HEAD's gitlinks into <paramref name="submodules"/> (null: no auto-update after it). A cancelled
    /// session runs nothing.
    /// </summary>
    private Task<T> RunWriteAsync<T>(
        RepoOperation operation, Func<GitOperations, CancellationToken, Task<T>> write, StrongBox<int> refresh,
        StrongBox<IReadOnlyDictionary<string, string>?> submodules) =>
        Task.Run(async () =>
    {
        _cancel.Token.ThrowIfCancellationRequested();
        // Here, before the write lane: a wait inside it would hold the lane while the library is read.
        await ProfileResolved.WaitAsync(_cancel.Token).ConfigureAwait(false);
        RepoWatcher? watcher;
        lock (_gate)
            watcher = _watcher;
        watcher?.BeginOwnChange();
        try
        {
            GitOperations ops = await WriteOperationsAsync(operation).ConfigureAwait(false);
            if (operation.MovesSubmodules)
                submodules.Value = await RecordedSubmodulesAsync(ops.Runner, ops.Cwd, _cancel.Token).ConfigureAwait(false);
            return await write(ops, _cancel.Token).ConfigureAwait(false);
        }
        finally
        {
            watcher?.EndOwnChange();
            refresh.Value = Request(load: true, worktrees: true, status: true, holdWhileHidden: true);
        }
    }, CancellationToken.None);

    /// <summary>A status was handed out: the journal's titles are read again (with each status read, as on the Mac: a
    /// terminal <c>git add</c> leaves a stage entry stale). Not while a write runs: its end reads them. UI thread.</summary>
    private void RequestHistory()
    {
        if (_disposed || _runningWrites > 0)
            return;
        if (_historyReading)
        {
            _historyAgain = true;
            return;
        }

        _ = HistoryLoopAsync();
    }

    private async Task HistoryLoopAsync()
    {
        _historyReading = true;
        try
        {
            do
            {
                _historyAgain = false;
                if (await ReadHistoryAsync() && !_disposed)
                    RaiseHistoryChanged();
            }
            while (_historyAgain && !_disposed && _runningWrites == 0);
        }
        finally
        {
            _historyReading = false;
        }
    }

    /// <summary>Reads the journal's titles off the UI thread and keeps them unless a read started later already gave
    /// its own; true when they changed. Never throws. UI thread; returns there.</summary>
    private async Task<bool> ReadHistoryAsync()
    {
        int read = ++_historyReads;
        CancellationToken ct = _cancel.Token;
        UndoStatus? status = await Task.Run(() => LoadHistoryAsync(ct), CancellationToken.None);
        if (_disposed || status is null || read < _historyShown)
            return false;
        _historyShown = read;
        if (status == _undoStatus)
            return false;
        _undoStatus = status;
        return true;
    }

    /// <summary>
    /// The journal's next entries and whether an operation is in progress (the read environment), off the UI thread;
    /// null when they cannot be read now (git not resolved, the worktree's top folder not known yet, git failed, the tab
    /// closed): the last ones stay. A journal that cannot be read is <see cref="UndoErrorKind.UnreadableJournal"/>, as
    /// on the Mac.
    /// </summary>
    private async Task<UndoStatus?> LoadHistoryAsync(CancellationToken ct)
    {
        try
        {
            // The journal is keyed by the top folder: before it is known, Operations() would read another file.
            if (ct.IsCancellationRequested || _runner is null || _directories?.Worktree is null)
                return null;
            GitOperations ops = Operations();
            if (ops.Journal is not { } journal)
                return new UndoStatus { Unavailable = UndoErrorKind.NoJournal };
            Dictionary<string, string> env = await ReadEnvironmentAsync(ops.Cwd, ct).ConfigureAwait(false);
            bool inProgress = await RepoState.ReadOperationAsync(ops.Runner, ops.Cwd, env, ct).ConfigureAwait(false)
                != RepoState.Operation.None;
            // This read runs by itself, so not with the write environment of ops.
            var reader = new GitOperations(ops.Runner, ops.Cwd, env);
            UndoJournal.State state;
            try
            {
                // In the write lane: Windows cannot replace the journal file (a write's save) while this read holds
                // it open, and a write's titles are read only once it is done.
                state = await ops.Runner.MutateAsync(_ => journal.LoadAsync(reader), ct).ConfigureAwait(false);
            }
            catch (UndoError error)
            {
                // Not for a git that failed or was cancelled: that says nothing about the journal.
                Debug.WriteLine($"RepoTabSession: the undo journal is not read: {error.Message}");
                return new UndoStatus { OperationInProgress = inProgress, Unavailable = UndoErrorKind.UnreadableJournal };
            }

            return new UndoStatus
            {
                Undo = state.NextUndo?.Title,
                Redo = state.NextRedo?.Title,
                ResolveUndo = state.NextResolveUndo?.Title,
                ResolveRedo = state.NextResolveRedo?.Title,
                OperationInProgress = inProgress,
            };
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException)
                Debug.WriteLine($"RepoTabSession: undo history not read: {error.Message}");
            return null;
        }
    }

    /// <summary>The newest stash of the last data handed out (<see cref="Loaded"/>), the one Pop applies (newestStash at
    /// 52c12c9); null without one or before the first data. UI thread.</summary>
    internal Stash? NewestStash { get; private set; }

    /// <summary>
    /// The stashes and the status handed out may be older than a stash write (a push, apply, pop or drop, an undo or a
    /// redo) that ran or runs: from its start until data read by a pass that took its refresh was handed out (a failed
    /// refresh is asked again). The stash buttons and every stash action are off meanwhile (a Pop would apply the stash
    /// before the one just pushed, or retry the one just popped), and the stash methods below do nothing.
    /// <see cref="WritesChanged"/> tells when it changes. UI thread.
    /// </summary>
    internal bool StashesStale => _stashWrites.Count > 0;

    /// <summary>The command bar's Stash and the WIP row's Stash All Changes: every change, untracked files too (stashAll,
    /// RepoActionBar.swift 237 at 52c12c9; RepoMenus.wip at 52c12c9), with its success toast. False while
    /// <see cref="StashesStale"/>. UI thread; returns there.</summary>
    internal Task<bool> StashAllAsync() =>
        StashesStale
            ? Task.FromResult(false)
            : RunAsync(
                new RepoOperation("Stash")
                {
                    Busy = [new WriteKey(WriteAction.Stash)], ShowsSuccess = true, ChangesStashes = true, NeedsProfile = true,
                    AutostashIsDone = true,
                },
                (ops, ct) => ops.StashPushAsync(null, null, ct));

    /// <summary>A WIP file's or folder's "Stash Changes in &lt;name&gt;" (RepoMenus.wipExtras at 52c12c9): only
    /// <paramref name="path"/>'s changes (untracked files too) leave the working tree; titled "Stash &lt;name&gt;"
    /// (<paramref name="name"/> raw). False while <see cref="StashesStale"/>. UI thread; returns there.</summary>
    internal Task<bool> StashPathAsync(string path, string name) =>
        StashesStale
            ? Task.FromResult(false)
            : RunAsync(
                new RepoOperation("Stash " + name)
                {
                    Busy = [new WriteKey(WriteAction.Stash)], ShowsSuccess = true, ChangesStashes = true, NeedsProfile = true,
                    AutostashIsDone = true,
                },
                (ops, ct) => ops.StashPushAsync(null, [path], ct));

    /// <summary>A stash row's Apply Stash (RepoMenus.stash at 52c12c9): the stash of commit <paramref name="hash"/>,
    /// titled "Apply &lt;selector&gt;" (<paramref name="selector"/> null: "Apply stash"), kept.</summary>
    internal Task<bool> ApplyStashAsync(string hash, string? selector) => ApplyStashAsync(hash, selector, pop: false, []);

    /// <summary>A stash row's Pop Stash: as <see cref="ApplyStashAsync(string, string?)"/>, then dropped when it applied
    /// cleanly (a conflicting pop keeps it).</summary>
    internal Task<bool> PopStashAsync(string hash, string? selector) => ApplyStashAsync(hash, selector, pop: true, []);

    /// <summary>The command bar's Pop: the newest stash as last handed out (popNewestStash, RepoActionBar.swift 242 at
    /// 52c12c9). False when there is none.</summary>
    internal Task<bool> PopNewestStashAsync() =>
        NewestStash is { } stash
            ? ApplyStashAsync(stash.Hash, stash.Selector, pop: true, [new WriteKey(WriteAction.Pop)])
            : Task.FromResult(false);

    /// <summary>
    /// A stash apply or pop of the stash of commit <paramref name="hash"/>, matched by its hash in the lane (gone by
    /// then: a failure toast), with its success toast. One the journal cannot take back (a conflicting one leaves its
    /// files in the WIP's Conflicted card after the refresh) is a warning toast titled with the stash's selector, in the
    /// Mac's words (RepoSession.swift 6346-6350 at 52c12c9): a conflicting pop adds "The stash is kept." False while
    /// <see cref="StashesStale"/> or when it failed. UI thread; returns there.
    /// </summary>
    private async Task<bool> ApplyStashAsync(string hash, string? selector, bool pop, IReadOnlyList<WriteKey> busy)
    {
        if (StashesStale)
            return false;
        OperationResult<GitOperations.StashApplyOutcome> result = await RunAsync(
            new RepoOperation((pop ? "Pop " : "Apply ") + (selector ?? "stash"))
            {
                Busy = busy,
                ShowsSuccess = true,
                ChangesStashes = true,
            },
            (ops, ct) => pop ? ops.StashPopAsync(hash, ct) : ops.StashApplyAsync(hash, ct),
            outcome => outcome.Undoable
                ? null
                : outcome.Applied
                    ? "Applied, but this apply cannot be undone."
                    : "Applied with conflicts: this apply cannot be undone." + (pop ? " The stash is kept." : ""));
        return result.Done;
    }

    /// <summary>A stash row's Drop Stash…, once confirmed: the stash of commit <paramref name="hash"/>, titled "Drop
    /// &lt;selector&gt;" (null: "Drop stash"). False while <see cref="StashesStale"/> or when it failed. UI thread;
    /// returns there.</summary>
    internal Task<bool> DropStashAsync(string hash, string? selector) =>
        StashesStale
            ? Task.FromResult(false)
            : RunAsync(
                new RepoOperation("Drop " + (selector ?? "stash")) { ShowsSuccess = true, ChangesStashes = true },
                (ops, ct) => ops.StashDropAsync(hash, ct));

    /// <summary>A stash file's Apply This File (RepoMenus.stashFile at 52c12c9), once confirmed when the file has local
    /// changes: <paramref name="file"/> as the stash of commit <paramref name="hash"/> has it written to the working tree
    /// (an untracked one from its untracked-files commit, <c>^3</c>); the index stays. Titled "Apply &lt;name&gt; from
    /// stash". Not journaled (as on the Mac, nothing to undo). False while <see cref="StashesStale"/> (the status that
    /// decided the confirmation may be old) or when it failed. UI thread; returns there.</summary>
    internal Task<bool> ApplyStashFileAsync(string hash, FileChange file) =>
        StashesStale
            ? Task.FromResult(false)
            : RunAsync(
                new RepoOperation($"Apply {file.Name} from stash") { ShowsSuccess = true },
                (ops, ct) => ops.StashRestoreFileAsync(hash, file.Path, file.Kind == FileChangeKind.Untracked, ct));

    /// <summary>A commit's file's Checkout File from This Commit and a file history entry's Checkout This Version
    /// (ported from RepoSession.swift checkoutVersion at 888c259), once confirmed as the caller decides:
    /// <paramref name="path"/> as <paramref name="revision"/> has it written to the index and the working tree
    /// (<see cref="GitOperations.CheckoutFilesAsync"/>), titled "Checkout &lt;name&gt; from &lt;short&gt;". Not journaled.
    /// False when it failed. UI thread; returns there.</summary>
    internal Task<bool> CheckoutVersionAsync(string path, string revision) =>
        RunAsync(
            new RepoOperation($"Checkout {path[(path.LastIndexOf('/') + 1)..]} from {ShortHash(revision)}")
            {
                ShowsSuccess = true,
            },
            (ops, ct) => ops.CheckoutFilesAsync([path], revision, ct));

    // Checkout, branches, tags, reset (the writes of RepoMenus and OperationDialogView.finish at 52c12c9, titled as
    // there). Each takes what to do as it is: the checkout flow (RefMenus.cs: CheckoutFlow) asks first, a QA probe
    // passes its own answers. Names are raw (the toasts sanitize the titles); the Core checks them.

    /// <summary>UI thread: the checkouts shown in <see cref="CheckingOut"/>, in their start order.</summary>
    private readonly List<RunningCheckout> _checkouts = [];

    /// <summary>The longest a checkout's target stays shown after its write ended, waiting for its refs.</summary>
    private static readonly TimeSpan CheckoutHold = TimeSpan.FromSeconds(10);

    /// <summary>What the newest checkout checks out (a branch's name, a short hash, a tag), from its click until the
    /// refs read after it are handed out (at most <see cref="CheckoutHold"/> after it ended, failed too: the Mac's
    /// running operation ends after its refresh); null when none. The branch capsule's "Checking out X…";
    /// <see cref="WritesChanged"/> tells when it changes. UI thread.</summary>
    internal string? CheckingOut => _checkouts.Count > 0 ? _checkouts[^1].Target : null;

    /// <summary>Checks out the local branch <paramref name="name"/>, the local changes as <paramref name="mode"/>
    /// says (<see cref="GitOperations.AutostashMode.Stash"/> or <see cref="GitOperations.AutostashMode.Carry"/>: the
    /// App never passes None, which runs the same checkout without listing the changed files for the link check, and
    /// the status handed out can lag the tree, after this tab's own reset or an editor save); titled "Checkout
    /// &lt;name&gt;". UI thread; returns there.</summary>
    internal Task<bool> CheckoutBranchAsync(string name, GitOperations.AutostashMode mode) =>
        CheckoutAsync(name, mode, (ops, ct) => ops.CheckoutAsync(name, mode, ct));

    /// <summary>Creates <paramref name="localName"/> tracking the remote branch <paramref name="remoteBranch"/>
    /// (<c>origin/x</c>) and checks it out, the local changes as <paramref name="mode"/> says (Stash or Carry, as for
    /// <see cref="CheckoutBranchAsync"/>); titled "Checkout
    /// &lt;localName&gt;". UI thread; returns there.</summary>
    internal Task<bool> CheckoutTrackingAsync(string remoteBranch, string localName, GitOperations.AutostashMode mode) =>
        CheckoutAsync(localName, mode, (ops, ct) => ops.CheckoutTrackingAsync(remoteBranch, localName, mode, ct));

    /// <summary>Detaches HEAD at <paramref name="revision"/> (the changes carried), titled "Checkout
    /// &lt;label&gt;" (a tag's name or the short hash). UI thread; returns there.</summary>
    internal Task<bool> CheckoutCommitAsync(string revision, string label) =>
        CheckoutAsync(label, GitOperations.AutostashMode.Carry, (ops, ct) => ops.CheckoutCommitAsync(revision, ct));

    /// <summary>A checkout titled "Checkout &lt;target&gt;" (or <paramref name="title"/>: a merge that checks its
    /// branch out first), busy as <see cref="WriteAction.Checkout"/> with its target in <see cref="CheckingOut"/>; a
    /// stashing one changes the stashes. Changes kept in a stash are its failure toast ("Changes kept in stash
    /// abc1234.", as on the Mac).</summary>
    private async Task<bool> CheckoutAsync(
        string target, GitOperations.AutostashMode mode, Func<GitOperations, CancellationToken, Task> write,
        string? title = null)
    {
        var checkout = new RunningCheckout(target);
        _checkouts.Add(checkout);
        int refresh = 0;
        try
        {
            OperationResult<bool> result = await RunAsync(
                new RepoOperation(title ?? "Checkout " + target)
                {
                    Busy = [new WriteKey(WriteAction.Checkout)],
                    ShowsSuccess = true,
                    ChangesStashes = mode == GitOperations.AutostashMode.Stash,
                    // A title: a merge that checks its branch out first, which commits.
                    NeedsProfile = title is not null,
                    MovesSubmodules = true,
                },
                async (ops, ct) =>
                {
                    await write(ops, ct).ConfigureAwait(false);
                    return true;
                });
            refresh = result.Refresh;
            return result.Done;
        }
        finally
        {
            _ = ReleaseCheckoutAsync(checkout, refresh);
        }
    }

    /// <summary>A checkout shown in <see cref="CheckingOut"/>: its target (one object per checkout, so two of the same
    /// target end apart).</summary>
    private sealed class RunningCheckout(string target)
    {
        public string Target { get; } = target;
    }

    /// <summary>Takes <paramref name="checkout"/> out of <see cref="CheckingOut"/> once data with refs read by a pass
    /// that took the write's refresh (<paramref name="refresh"/>, the serial <see cref="_shownSerial"/> reaches then)
    /// is handed out, a failed write's too, or after <see cref="CheckoutHold"/>: the capsule never shows the old branch
    /// in between, and an older pass's data does not end it. Then <see cref="WritesChanged"/>. The caller already has the
    /// write's result. Never throws. UI thread.</summary>
    private async Task ReleaseCheckoutAsync(RunningCheckout checkout, int refresh)
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLoaded(Graph.GraphData data)
        {
            // Drain sets _shownSerial before it raises Loaded.
            if (data.Refs is not null && _shownSerial >= refresh)
                shown.TrySetResult();
        }

        Loaded += OnLoaded;
        try
        {
            // The refresh's data may have been handed out before the write's end came back here.
            if (!_disposed && _shownSerial < refresh)
                await Task.WhenAny(shown.Task, Task.Delay(CheckoutHold));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession checkout release", error);
        }
        finally
        {
            Loaded -= OnLoaded;
            _checkouts.Remove(checkout);
            if (!_disposed)
            {
                try
                {
                    WritesChanged?.Invoke();
                }
                catch (Exception error)
                {
                    CrashLog.Recovered("RepoTabSession.WritesChanged", error);
                }
            }
        }
    }

    /// <summary>Fast-forwards the local <paramref name="branch"/> to <paramref name="source"/> (a full ref, named
    /// <paramref name="sourceName"/>: <c>origin/x</c>); the checked-out branch moves its files too. Titled "Fast-forward
    /// &lt;branch&gt; to &lt;sourceName&gt;"; not journaled. UI thread; returns there.</summary>
    internal Task<bool> FastForwardAsync(string branch, string source, string sourceName) =>
        RunAsync(
            new RepoOperation($"Fast-forward {branch} to {sourceName}")
            {
                ShowsSuccess = true,
                // Only the checked-out branch moves its files.
                MovesSubmodules = ShownRefs?.Head is Head.Branch head && string.Equals(head.Name, branch, StringComparison.Ordinal),
            },
            (ops, ct) => ops.FastForwardAsync(branch, source, ct));

    // Merge, rebase onto, cherry-pick and revert (RepoSession.Write merge, rebase, cherryPick and revert, run at
    // RepoSession.swift 6196-6219 at 52c12c9; titled as RepoMenus.integrate, checkout(_:catchingUpTo:_:) and commit at
    // GraphMenus.swift 357-361, 718-745 and 1392-1400). Each is journaled by the Core; one that stops on conflicts is its
    // failure toast (git's words) and leaves the operation in progress, which the banner shows once its refresh is
    // handed out. No prompt here: the menus and the checkout flow ask first, a QA probe passes its answers.

    /// <summary>
    /// Merges <paramref name="revision"/> (a full ref or a commit, named <paramref name="name"/>: <c>origin/x</c>) into
    /// <paramref name="into"/> as <paramref name="mode"/> says (null: git's config decides); titled "Merge &lt;name&gt;
    /// into &lt;into&gt;". <paramref name="checkoutFirst"/> null merges into the checked-out branch (which must be
    /// <paramref name="into"/>); else <paramref name="into"/> is checked out first with the local changes as it says
    /// (Stash or Carry; never None), shown in the branch capsule as a checkout, and a fast-forward-only merge into it
    /// that has diverged from <paramref name="revision"/> is refused before the checkout
    /// (<see cref="GitErrorKind.NonFastForward"/>, the Mac's words), so the user stays on their branch. UI thread;
    /// returns there.
    /// </summary>
    internal Task<bool> MergeAsync(
        string revision, string name, string into, GitOperations.MergeMode? mode,
        GitOperations.AutostashMode? checkoutFirst = null)
    {
        string title = $"Merge {name} into {into}";
        if (checkoutFirst is not { } checkoutMode)
        {
            return RunAsync(new RepoOperation(title) { ShowsSuccess = true, NeedsProfile = true, MovesSubmodules = true },
                (ops, ct) => ops.MergeAsync(revision, mode, ct));
        }

        return CheckoutAsync(into, checkoutMode, async (ops, ct) =>
        {
            // A branch that already contains `revision` goes on: git's `--ff-only` reports it up to date.
            string target = "refs/heads/" + into;
            if (mode == GitOperations.MergeMode.FastForwardOnly
                && !await ops.IsAncestorAsync(target, revision, ct).ConfigureAwait(false)
                && !await ops.IsAncestorAsync(revision, target, ct).ConfigureAwait(false))
            {
                throw GitError.NonFastForward(1,
                    $"{into} has commits that {name} does not have, so it cannot be fast-forwarded to {name}.");
            }

            await ops.CheckoutAsync(into, checkoutMode, ct).ConfigureAwait(false);
            await ops.MergeAsync(revision, mode, ct).ConfigureAwait(false);
        }, title);
    }

    /// <summary>A "Merge &lt;name&gt; into &lt;into&gt;" chosen in a menu or a prompt for the checked-out branch
    /// <paramref name="into"/>: <see cref="MergeAsync"/> into it, unless the refs handed out no longer have it checked
    /// out (HEAD moved while the menu or the prompt was up) or a checkout runs (HEAD is moving): then a failure toast
    /// with the Core's HeadMoved words, and nothing is changed. <paramref name="title"/> names it otherwise (a drop's
    /// "Fast-forward &lt;into&gt; to &lt;name&gt;", a journaled fast-forward-only merge). UI thread; returns there.</summary>
    internal Task<bool> MergeIntoCurrentAsync(
        string revision, string name, string into, GitOperations.MergeMode? mode, string? title = null)
    {
        title ??= $"Merge {name} into {into}";
        if (CheckingOut is null && ShownRefs?.Head is Head.Branch head
            && string.Equals(head.Name, into, StringComparison.Ordinal))
        {
            // Checked again in the write lane: a write queued ahead (an undo, a reset) can still move HEAD.
            return RunAsync(
                new RepoOperation(title)
                {
                    ShowsSuccess = true, NeedsProfile = true, MovesSubmodules = true,
                },
                (ops, ct) => ops.MergeAsync(revision, mode, "refs/heads/" + into, ct));
        }

        if (!_disposed)
        {
            string moved = new GitOperationError(GitOperationErrorKind.HeadMoved).Message;
            // As the Mac's report: Ask AI too.
            WriteFailed?.Invoke(new WriteProblem(ToastKind.Failure, $"{title} failed", null, moved)
            {
                AskAI = new AIFailure(title, moved),
            });
        }

        return Task.FromResult(false);
    }

    /// <summary>
    /// Rebases the checked-out branch onto <paramref name="upstream"/> (a full ref), titled <paramref name="title"/>
    /// ("Rebase &lt;current&gt; onto &lt;name&gt;"). <paramref name="autostash"/> (Stash &amp; Rebase): the tracked
    /// local changes are stashed and put back, and nothing changes when the rebase or the changes would conflict (the
    /// Core's RebaseWouldConflict, its message naming the files); changes that still do not come back are a warning
    /// ("Changes kept in stash abc1234."). Without it git refuses a dirty tree, and a conflict stops the rebase. UI
    /// thread; returns there.
    /// </summary>
    internal Task<bool> RebaseAsync(string upstream, string title, bool autostash) =>
        RunAsync(
            new RepoOperation(title)
            {
                ShowsSuccess = true, ChangesStashes = autostash, AutostashIsDone = autostash, NeedsProfile = true,
                MovesSubmodules = true,
            },
            (ops, ct) => ops.RebaseAsync(upstream, autostash, ct));

    /// <summary>
    /// Checks out the local <paramref name="branch"/> (the changes carried, as the Mac's plain checkout), then rebases it
    /// onto <paramref name="upstream"/> (a full ref), titled <paramref name="title"/> ("Rebase &lt;branch&gt; onto
    /// &lt;name&gt;"): a branch dropped on another that is not checked out (RepoSession.Write.rebase with checkoutFirst,
    /// RepoSession.swift 6572-6574 at d4ecc67). Shown as a checkout in the branch capsule; git refuses the rebase over
    /// local changes (no auto-stash, as on the Mac), leaving <paramref name="branch"/> checked out. UI thread; returns
    /// there.
    /// </summary>
    internal Task<bool> RebaseCheckingOutAsync(string branch, string upstream, string title) =>
        CheckoutAsync(branch, GitOperations.AutostashMode.Carry, async (ops, ct) =>
        {
            await ops.CheckoutAsync(branch, GitOperations.AutostashMode.Carry, ct).ConfigureAwait(false);
            await ops.RebaseAsync(upstream, false, ct).ConfigureAwait(false);
        }, title);

    /// <summary>Cherry-picks <paramref name="commit"/> onto the checked-out branch; a merge relative to its parent
    /// <paramref name="mainline"/> (1-based; null for a commit with one parent). Titled "Cherry-pick &lt;short
    /// hash&gt;". UI thread; returns there.</summary>
    internal Task<bool> CherryPickAsync(string commit, int? mainline) =>
        RunAsync(
            new RepoOperation("Cherry-pick " + ShortHash(commit))
            {
                ShowsSuccess = true, NeedsProfile = true, MovesSubmodules = true,
            },
            (ops, ct) => ops.CherryPickAsync([commit], mainline, ct));

    /// <summary>Reverts <paramref name="commit"/> on the checked-out branch; a merge keeps its parent
    /// <paramref name="mainline"/>'s side (1-based; null for a commit with one parent). Titled "Revert &lt;short
    /// hash&gt;". UI thread; returns there.</summary>
    internal Task<bool> RevertAsync(string commit, int? mainline) =>
        RunAsync(
            new RepoOperation("Revert " + ShortHash(commit)) { ShowsSuccess = true, NeedsProfile = true, MovesSubmodules = true },
            (ops, ct) => ops.RevertAsync(commit, mainline, ct));

    private static string ShortHash(string hash) => hash[..Math.Min(7, hash.Length)];

    /// <summary>Create Branch: <paramref name="name"/> at <paramref name="from"/>, checked out (the changes carried)
    /// when <paramref name="checkout"/>; titled "Create branch &lt;name&gt;". UI thread; returns there.</summary>
    internal Task<bool> CreateBranchAsync(string name, string from, bool checkout) =>
        RunAsync(new RepoOperation("Create branch " + name) { ShowsSuccess = true },
            (ops, ct) => ops.CreateBranchAsync(name, from, checkout, ct));

    /// <summary>Rename: the local branch <paramref name="name"/> to <paramref name="newName"/>; titled "Rename
    /// &lt;name&gt; to &lt;newName&gt;". UI thread; returns there.</summary>
    internal Task<bool> RenameBranchAsync(string name, string newName) =>
        RunAsync(new RepoOperation($"Rename {name} to {newName}") { ShowsSuccess = true },
            (ops, ct) => ops.RenameBranchAsync(name, newName, ct));

    /// <summary>What <see cref="DeleteBranchAsync"/> did.</summary>
    internal enum DeleteBranchOutcome
    {
        Deleted,

        /// <summary>git refused <c>-d</c>: the branch has commits no other branch has (its failure toast shown).
        /// Delete Anyway runs it again with force.</summary>
        NotMerged,

        Failed,
    }

    /// <summary>Deletes the local branch <paramref name="name"/> (<c>-d</c>; <c>-D</c> with <paramref name="force"/>),
    /// titled "Delete branch &lt;name&gt;". A refused <c>-d</c> ("not fully merged", FailureHints at 52c12c9) is
    /// <see cref="DeleteBranchOutcome.NotMerged"/>, its toast led by the Mac's hint ("&lt;name&gt; has commits that no
    /// other branch has.", RepoActionBar.swift 328-329 at 52c12c9; Delete Anyway is the dialog after it). UI thread;
    /// returns there.</summary>
    internal async Task<DeleteBranchOutcome> DeleteBranchAsync(string name, bool force)
    {
        bool notMerged = false;
        var operation = new RepoOperation("Delete branch " + name)
        {
            ShowsSuccess = true,
            // Set by the refusal below before the runner's catch asks.
            Hint = _ => notMerged ? name + " has commits that no other branch has." : null,
        };
        bool done = await RunAsync(operation, async (ops, ct) =>
        {
            try
            {
                await ops.DeleteBranchAsync(name, force, ct).ConfigureAwait(false);
            }
            catch (GitError error) when (!force && error.StderrTail.Contains("not fully merged", StringComparison.Ordinal))
            {
                notMerged = true;
                throw;
            }
        });
        return done ? DeleteBranchOutcome.Deleted : notMerged ? DeleteBranchOutcome.NotMerged : DeleteBranchOutcome.Failed;
    }

    /// <summary>Create Tag: <paramref name="name"/> at <paramref name="at"/>, annotated with
    /// <paramref name="message"/> (null: lightweight); titled "Create tag &lt;name&gt;". UI thread; returns
    /// there.</summary>
    internal Task<bool> CreateTagAsync(string name, string at, string? message) =>
        RunAsync(new RepoOperation("Create tag " + name) { ShowsSuccess = true, NeedsProfile = true },
            (ops, ct) => ops.CreateTagAsync(name, at, message, ct));

    /// <summary>Deletes the tag <paramref name="name"/>, titled "Delete tag &lt;name&gt;". UI thread; returns
    /// there.</summary>
    internal Task<bool> DeleteTagAsync(string name) =>
        RunAsync(new RepoOperation("Delete tag " + name) { ShowsSuccess = true },
            (ops, ct) => ops.DeleteTagAsync(name, ct));

    /// <summary>Resets the current branch to <paramref name="revision"/> with <paramref name="mode"/>, titled "Reset
    /// &lt;branch&gt; to &lt;label&gt; (soft)" (<paramref name="branch"/> null: "HEAD"). Once the write lane is
    /// taken, HEAD must still be <paramref name="branch"/> (the one the form named; null: detached): when it moved
    /// meanwhile (a checkout ahead of it) nothing is reset and the failure toast says so
    /// (<see cref="GitOperationErrorKind.HeadMoved"/>). UI thread; returns there.</summary>
    internal Task<bool> ResetAsync(string revision, GitOperations.ResetMode mode, string label, string? branch) =>
        RunAsync(
            new RepoOperation($"Reset {branch ?? "HEAD"} to {label} ({mode.ToString().ToLowerInvariant()})")
            {
                ShowsSuccess = true,
                MovesSubmodules = mode == GitOperations.ResetMode.Hard,
            },
            (ops, ct) => ops.ResetAsync(revision, mode, branch is null ? "HEAD" : "refs/heads/" + branch, ct));

    // Apply Patch (ported from RepoSession.swift at 888c259: the writes applyPatchToWorkingTree and applyPatchCommits
    // 6369-6370, their toasts 6595-6610 and 6626-6627, needsProfile 853, movesSubmodules 6676; the reasons of
    // ApplyPatchModal.swift 121-149 and GraphMenus.swift 1146 at 888c259). The Apply Patch dialog
    // (Shell/Dialogs/ApplyPatchDialog.cs) asks them; a series that stops on conflicts is its failure toast ("… stopped on
    // conflicts", the Mac's OperationToast.failure) and the operation banner takes over once its refresh is handed out.
    // An apply to the working tree that leaves conflicts opens the first conflicted file in the conflict editor
    // (RepoSession.swift 6630 at d4011a0), unless the user selected something meanwhile.

    /// <summary>A graph row, a compare, a tool or a file was selected (counted for "a selection made meanwhile wins"):
    /// the layout tells each one. UI thread.</summary>
    private int _selectionTurns;

    /// <summary>An apply to the working tree left conflicts and nothing was selected since it started: the WIP row
    /// should be selected and the first conflicted file opened (raw path; <see cref="SelectConflict"/>). Raised once the
    /// refresh that read the apply's result was handed out. UI thread.</summary>
    internal event Action<string>? PatchConflictsLeft;

    /// <summary>A user selection happened (the graph's row, a compare, a tool, a file): a pending open of the first
    /// conflict after a patch apply gives way to it. UI thread.</summary>
    internal void NoteSelection() => _selectionTurns++;

    /// <summary>The title of an apply to the working tree (the Mac's run title).</summary>
    internal const string ApplyPatchTitle = "Apply Patch";

    /// <summary>Why the Repository menu's Apply Patch… and Apply Patch from Clipboard are off (GraphMenus.swift 1146 at
    /// 888c259): an operation in progress; null when they are on. UI thread.</summary>
    internal string? ApplyPatchMenuReason =>
        OperationState is { IsOperationInProgress: true } ? new UndoError(UndoErrorKind.OperationInProgress).Message : null;

    /// <summary>Why a patch cannot be applied now (ApplyPatchModal.sharedReason and commitsReason at 888c259): an
    /// operation in progress, conflicted files, and for <paramref name="asCommits"/> staged changes; null when it can.
    /// From the status and the operation state handed out. UI thread.</summary>
    internal string? ApplyPatchReason(bool asCommits)
    {
        if (ApplyPatchMenuReason is { } reason)
            return reason;
        if (ShownStatus is { Conflicted.Count: > 0 } || OperationState is { ConflictedPaths.Count: > 0 })
            return "Resolve the conflicted files first.";
        if (asCommits && ShownStatus is { Staged.Count: > 0 })
            return "Commit or unstage the staged changes first.";
        return null;
    }

    /// <summary>
    /// Apply to Working Tree (applyPatchToWorkingTree): <paramref name="patch"/> (as <see cref="PatchFile.Validate"/>
    /// returned it) applied to the working tree, not journaled, titled <see cref="ApplyPatchTitle"/>; its success toast
    /// says how ("Applied to the working tree (unstaged). …", "Applied with a 3-way merge; the changes are staged."),
    /// a 3-way apply that left conflicts is a warning ("Applied with conflicts"). True when it went through. UI thread;
    /// returns there.
    /// </summary>
    internal async Task<bool> ApplyPatchToWorkingTreeAsync(byte[] patch)
    {
        int turn = _selectionTurns;
        FileTarget? open = OpenFile;
        OperationResult<GitOperations.PatchApplyOutcome> result = await RunAsync(
            new RepoOperation(ApplyPatchTitle),
            (ops, ct) => ops.ApplyPatchToWorkingTreeAsync(patch, ct),
            outcome => outcome == GitOperations.PatchApplyOutcome.Conflicts ? "Applied with conflicts" : null);
        if (result.Done && !_disposed && result.Value != GitOperations.PatchApplyOutcome.Conflicts)
        {
            OperationSucceeded?.Invoke(ApplyPatchTitle, result.Value == GitOperations.PatchApplyOutcome.Merged
                ? "Applied with a 3-way merge; the changes are staged."
                : "Applied to the working tree (unstaged). Discard the changes to take it back.");
        }

        if (result.Done && !_disposed && result.Value == GitOperations.PatchApplyOutcome.Conflicts)
            _ = OpenFirstConflictAsync(result.Refresh, turn, open);
        return result.Done;
    }

    /// <summary>After an apply that left conflicts: once the refresh that read its result is handed out, the first
    /// conflicted path of that status (<see cref="PatchConflictsLeft"/>) when no selection was made since
    /// <paramref name="turn"/> and the open file is still <paramref name="open"/>. Never throws. UI thread.</summary>
    private async Task OpenFirstConflictAsync(int refresh, int turn, FileTarget? open)
    {
        try
        {
            await ShownAfterAsync(refresh);
            if (_disposed || _selectionTurns != turn || !Equals(OpenFile, open)
                || ShownStatus?.Conflicted is not [var first, ..])
            {
                return;
            }

            PatchConflictsLeft?.Invoke(first.Path);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession apply patch (first conflict not opened)", error);
        }
    }

    /// <summary>
    /// Apply as Commits (applyPatchCommits): the mail series <paramref name="patch"/> of <paramref name="count"/>
    /// patches applied as commits with <c>git am</c>, journaled (Undo and Redo step the whole series), titled as its
    /// journal entry ("Apply patch", "Apply 3 patches"); its success toast says "Applied 3 commits.". A stop on
    /// conflicts leaves the am in progress for the operation banner. It makes commits (the tab's profile) and may move
    /// the submodules' gitlinks. True when it went through. UI thread; returns there.
    /// </summary>
    internal async Task<bool> ApplyPatchCommitsAsync(byte[] patch, int count)
    {
        string title = ApplyCommitsTitle(count);
        bool done = await RunAsync(
            new RepoOperation(title) { NeedsProfile = true, MovesSubmodules = true },
            (ops, ct) => ops.ApplyMailboxAsync(patch, count, ct));
        if (done && !_disposed)
            OperationSucceeded?.Invoke(title, count == 1 ? "Applied 1 commit." : $"Applied {count} commits.");
        return done;
    }

    /// <summary>"Apply patch", "Apply 3 patches": the title of Apply as Commits, as Core titles its journal
    /// entry.</summary>
    internal static string ApplyCommitsTitle(int count) => count == 1 ? "Apply patch" : $"Apply {count} patches";

    /// <summary>Where a stopped <c>git am</c> is: the patch it stopped at (<paramref name="Next"/>) of
    /// <paramref name="Last"/> (amLabel, RepoState.swift 111-120 at 888c259, without the patch's subject).</summary>
    internal readonly record struct AmProgress(int Next, int Last);

    /// <summary>The most bytes read of <c>rebase-apply/next</c> or <c>last</c>: a number.</summary>
    private const int AmCounterBytes = 32;

    /// <summary>
    /// The <c>rebase-apply/next</c> and <c>last</c> counters of a stopped <c>git am</c> in the tab's git dir, read off
    /// the UI thread (a few bytes each, digits only); null when they cannot be read (no am, a folder or file that is a
    /// link, anything that is not a number from 1 to <c>last</c>) or the tab closed. Never throws. UI thread; returns
    /// there.
    /// </summary>
    internal async Task<AmProgress?> ReadAmProgressAsync()
    {
        if (_disposed || _runner is null)
            return null;
        CancellationToken token = _cancel.Token;
        try
        {
            return await Task.Run(async () =>
            {
                Dictionary<string, string> env = await ReadEnvironmentAsync(_path, token).ConfigureAwait(false);
                if (await DirectoriesAsync(env, token).ConfigureAwait(false) is not { } directories)
                    return (AmProgress?)null;
                string folder = Path.Combine(directories.GitDir, "rebase-apply");
                int? next = ReadAmCounter(folder, "next");
                int? last = ReadAmCounter(folder, "last");
                return next is { } n && last is { } l && n >= 1 && n <= l ? new AmProgress(n, l) : null;
            }, token);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"RepoTabSession: the am progress not read: {error.GetType().Name}");
            return null;
        }
    }

    /// <summary>The number in <paramref name="folder"/>'s file <paramref name="name"/> (its first line, digits only);
    /// null when the folder or the file is a link (never followed), missing, or holds anything else. Off the UI
    /// thread.</summary>
    private static int? ReadAmCounter(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        try
        {
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0
                || (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                return null;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[AmCounterBytes];
            int read = stream.Read(buffer, 0, buffer.Length);
            string text = System.Text.Encoding.ASCII.GetString(buffer, 0, read).Split('\n')[0].Trim();
            return text.Length is > 0 and <= 9 && text.All(char.IsAsciiDigit)
                ? int.Parse(text, System.Globalization.CultureInfo.InvariantCulture)
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The operation in progress (a stopped merge, rebase, cherry-pick, revert or git am) and the banner's Continue,
    // Abort and Skip (RepoSession.swift 5469-5540 at 888c259: OperationStep, title(of:), isOperationStepRunning,
    // canContinueOperation, continueOperation, abortOperation, skipOperation). The confirmations are the banner's
    // (OperationBanner.cs); a QA probe passes its own answers.

    /// <summary>A step of the operation banner.</summary>
    internal enum OperationStep
    {
        Continue,
        Abort,
        Skip,
    }

    /// <summary>The operation in progress and its conflicted paths (top-level relative, raw), as read in the pump after
    /// the status (<see cref="RepoState.ReadAsync"/>) and handed out in the same drain as that status's data; null
    /// before the first read. <see cref="OperationStateChanged"/> tells when it changes. UI thread.</summary>
    internal RepoState.Snapshot? OperationState { get; private set; }

    /// <summary>The banner's step that runs, from its click until a pass read after it was handed out
    /// (<see cref="ShownAfterAsync"/>; at most <see cref="CheckoutHold"/> after it ended, failed too); null when none.
    /// Its buttons wait meanwhile, so a second click cannot start another step against an operation that already ended.
    /// UI thread.</summary>
    internal OperationStep? RunningOperationStep { get; private set; }

    /// <summary><see cref="OperationState"/> changed (another operation, or another set of conflicted paths) or a step
    /// started or ended (<see cref="RunningOperationStep"/>). UI thread.</summary>
    internal event Action? OperationStateChanged;

    /// <summary>Continue can run: an operation is in progress, no file is left with a conflict (git refuses
    /// otherwise) and no step runs. UI thread.</summary>
    internal bool CanContinueOperation =>
        !_disposed && RunningOperationStep is null
        && OperationState is { IsOperationInProgress: true, ConflictedPaths.Count: 0 };

    /// <summary>The operation's name in the step titles: Merge, Rebase, Cherry-pick, Revert, Patch Apply.</summary>
    internal static string OperationName(RepoState.Operation operation) => operation switch
    {
        RepoState.Operation.Merge => "Merge",
        RepoState.Operation.Rebase => "Rebase",
        RepoState.Operation.CherryPick => "Cherry-pick",
        RepoState.Operation.Revert => "Revert",
        RepoState.Operation.Am => "Patch Apply",
        _ => "Operation",
    };

    /// <summary>A step's title (its button in a confirmation, its toasts): "Continue Merge", "Abort Rebase", "Skip
    /// Commit" ("Skip Patch" in a git am).</summary>
    internal static string StepTitle(OperationStep step, RepoState.Operation operation) => step switch
    {
        OperationStep.Continue => "Continue " + OperationName(operation),
        OperationStep.Abort => "Abort " + OperationName(operation),
        _ => operation == RepoState.Operation.Am ? "Skip Patch" : "Skip Commit",
    };

    /// <summary>The banner's Continue (no confirmation): commits the resolution of a merge, cherry-pick or revert, or
    /// goes on with the next commit of a rebase, which may stop on new conflicts; journaled. Runs only while
    /// <see cref="CanContinueOperation"/> and the operation in progress is still <paramref name="operation"/> (the one
    /// the banner showed). The Core refuses a git am begun with apply options (its failure toast). True when it went
    /// through. UI thread; returns there.</summary>
    internal Task<bool> ContinueOperationAsync(RepoState.Operation operation) =>
        CanContinueOperation
            ? RunOperationStepAsync(OperationStep.Continue, operation, (ops, ct) => ops.ContinueOperationAsync(operation, ct))
            : Task.FromResult(false);

    /// <summary>The banner's Abort, once confirmed: the branch, the index and the files go back to before the
    /// operation, and the resolutions made so far are lost; not journaled. The Core's refusals (a git am without
    /// ORIG_HEAD, a file below a link) are its failure toast. True when it went through. UI thread; returns
    /// there.</summary>
    internal Task<bool> AbortOperationAsync(RepoState.Operation operation) =>
        RunOperationStepAsync(OperationStep.Abort, operation, (ops, ct) => ops.AbortOperationAsync(operation, ct));

    /// <summary>The banner's Skip in a rebase or a git am, once confirmed: the commit being replayed, or the patch
    /// being applied, is left out of the branch; journaled. Nothing for another operation. True when it went through.
    /// UI thread; returns there.</summary>
    internal Task<bool> SkipOperationAsync(RepoState.Operation operation) =>
        operation is RepoState.Operation.Rebase or RepoState.Operation.Am
            ? RunOperationStepAsync(OperationStep.Skip, operation, (ops, ct) => ops.SkipOperationAsync(operation, ct))
            : Task.FromResult(false);

    /// <summary>
    /// Runs <paramref name="step"/> of <paramref name="operation"/> through <see cref="RunAsync{T}"/> (titled
    /// <see cref="StepTitle"/>, with its success toast; it may put back a stopped pull's auto-stash, so the stashes are
    /// stale until its refresh, and kept changes are a warning on a completed continue or skip) when that operation is
    /// still the one in progress and no step runs. <see cref="RunningOperationStep"/> is set in the click's frame and
    /// stays until data read after the write was handed out. UI thread; returns there.
    /// </summary>
    private async Task<bool> RunOperationStepAsync(
        OperationStep step, RepoState.Operation operation, Func<GitOperations, CancellationToken, Task> write)
    {
        if (_disposed || RunningOperationStep is not null || operation == RepoState.Operation.None
            || OperationState?.Operation != operation)
        {
            return false;
        }

        RunningOperationStep = step;
        RaiseOperationStateChanged();
        int refresh = 0;
        bool done = false;
        try
        {
            OperationResult<bool> result = await RunAsync(
                new RepoOperation(StepTitle(step, operation))
                {
                    ShowsSuccess = true,
                    ChangesStashes = true,
                    AutostashIsDone = step != OperationStep.Abort,
                    // Continue and Skip commit; Abort only goes back.
                    NeedsProfile = step != OperationStep.Abort,
                    MovesSubmodules = step != OperationStep.Abort,
                },
                async (ops, ct) =>
                {
                    await write(ops, ct).ConfigureAwait(false);
                    return true;
                });
            (done, refresh) = (result.Done, result.Refresh);
        }
        finally
        {
            await ShownAfterAsync(refresh);
            RunningOperationStep = null;
            if (!_disposed)
                RaiseOperationStateChanged();
        }

        return done;
    }

    /// <summary>Ends once data read by a pass that took the refresh with serial <paramref name="refresh"/> was handed
    /// out, or a drain handed out such a pass's end with the operation state it read (one that posted no data: only
    /// the operation changed, or the pass failed); at once for 0 (a write that never ran). A step changes the
    /// stashes, so its write's moves (<see cref="AwaitRelease"/>) queue a drain when that pass ends. Else after
    /// <see cref="CheckoutHold"/> (a hidden tab holds its refresh), or when the tab closed. Never throws. UI
    /// thread.</summary>
    private async Task ShownAfterAsync(int refresh)
    {
        if (_disposed || _shownSerial >= refresh || _drainedDone >= refresh)
            return;
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLoaded(Graph.GraphData data)
        {
            // Drain sets _shownSerial (and the operation read beside the data) before it raises Loaded.
            if (_shownSerial >= refresh)
                shown.TrySetResult();
        }

        void OnHandedOut()
        {
            // Drain sets the operation state before it raises PassesHandedOut.
            if (_drainedDone >= refresh)
                shown.TrySetResult();
        }

        Loaded += OnLoaded;
        PassesHandedOut += OnHandedOut;
        try
        {
            // The session's token ends the wait when the tab closes (WhenAny never throws for a cancelled delay).
            await Task.WhenAny(shown.Task, Task.Delay(CheckoutHold, _cancel.Token));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession operation step release", error);
        }
        finally
        {
            Loaded -= OnLoaded;
            PassesHandedOut -= OnHandedOut;
        }
    }

    /// <summary>Takes <paramref name="read"/> as <see cref="OperationState"/> when its operation, its conflicted paths
    /// or its labels differ (the snapshot's record equality compares the list by reference); true when it changed. A
    /// read without a rebase in progress removes the tab's rebase folder (RepoSession.swift 2504 at d4011a0). UI
    /// thread.</summary>
    private bool SetOperationState(RepoState.Snapshot read)
    {
        if (SameOperation(read, OperationState))
            return false;
        OperationState = read;
        RemoveRebaseFilesIfDone();
        return true;
    }

    /// <summary>Tells <see cref="OperationStateChanged"/>; a handler's failure is logged, never thrown into a drain or
    /// a step's end.</summary>
    private void RaiseOperationStateChanged()
    {
        try
        {
            OperationStateChanged?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.OperationStateChanged", error);
        }
    }

    /// <summary>The status handed out lists <paramref name="path"/> (a staged, unstaged, untracked or conflicted
    /// change). UI thread.</summary>
    internal bool HasLocalChange(string path) => EntryOf(path) is not null;

    /// <summary>
    /// <paramref name="path"/> has a local change now: the status handed out lists it, else the worktree's status read
    /// again (one <c>git status</c> with the read environment, off the UI thread), so an edit the watcher has not
    /// handed out yet is seen too (Checkout File from This Commit asks before it overwrites one; M6 follow-up). The
    /// footer shows <paramref name="title"/> as running from the call while the status is read. True when the read
    /// fails or git is not resolved yet (the caller asks then). Never throws. UI thread; returns there.
    /// </summary>
    internal async Task<bool> HasLocalChangeNowAsync(string path, string title)
    {
        if (HasLocalChange(path))
            return true;
        if (_disposed || _runner is not { } runner)
            return true;
        string root = WorktreeRoot;
        CancellationToken ct = _cancel.Token;
        // In the click's frame, as a pull's AutoStash read shows (PullAsync).
        RunningOperation reading = BeginRunning(title);
        try
        {
            return await Task.Run(async () =>
            {
                Dictionary<string, string> env = await ReadEnvironmentAsync(root, ct).ConfigureAwait(false);
                WorkingStatus status = await StatusReader.ReadAsync(runner, root, env, ct).ConfigureAwait(false);
                return status.Entries.Any(entry => string.Equals(entry.Path, path, StringComparison.Ordinal)
                    || string.Equals(entry.OriginalPath, path, StringComparison.Ordinal));
            }, ct);
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException)
                CrashLog.Recovered("RepoTabSession.HasLocalChangeNowAsync (asks)", error);
            return true;
        }
        finally
        {
            EndRunning(reading);
        }
    }

    /// <summary>The status handed out stages <paramref name="path"/>'s deletion (a staged deletion, a staged rename's
    /// old path): git cannot stash it alone (it saves the stash, then fails), so it has no Stash Changes item
    /// (RepoMenus.wipExtras at 52c12c9). UI thread.</summary>
    internal bool IsDeletedInIndex(string path) => EntryOf(path) is { Index: StatusEntryChange.Deleted };

    /// <summary>Tells <see cref="HistoryChanged"/>; a handler's failure is logged, never thrown into a write's end or a
    /// drain.</summary>
    private void RaiseHistoryChanged()
    {
        try
        {
            HistoryChanged?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.HistoryChanged", error);
        }
    }

    /// <summary>An operation in <see cref="RunningTitle"/>: its title (one object per operation).</summary>
    private sealed class RunningOperation(string title)
    {
        public string Title { get; } = title;
    }

    /// <summary>Puts <paramref name="title"/> in <see cref="RunningTitle"/> now, the newest, then
    /// <see cref="RunningChanged"/>; <see cref="EndRunning"/> takes it out. UI thread.</summary>
    private RunningOperation BeginRunning(string title)
    {
        var operation = new RunningOperation(title);
        _running.Add(operation);
        RaiseRunningChanged();
        return operation;
    }

    /// <summary>Takes <paramref name="operation"/> out of <see cref="RunningTitle"/> (also for a closed tab), then
    /// <see cref="RunningChanged"/>. UI thread.</summary>
    private void EndRunning(RunningOperation operation)
    {
        _running.Remove(operation);
        RaiseRunningChanged();
    }

    /// <summary>Tells <see cref="RunningChanged"/> unless the tab closed; a handler's failure is logged, never thrown
    /// into a write's start or end.</summary>
    private void RaiseRunningChanged()
    {
        if (_disposed)
            return;
        try
        {
            RunningChanged?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.RunningChanged", error);
        }
    }
}
