using System.Text.Unicode;
using Histq.App.AI;
using Histq.App.Conflict;
using Histq.App.Detail;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.Core;
using Microsoft.UI.Dispatching;

namespace Histq.App.Repo;

/// <summary>
/// A loaded conflicted file (ConflictDocument in App/Conflict/ConflictEditorView.swift at d4011a0): its stages
/// (<see cref="Source"/>, kept whole for the choosers), the merge with the resolution so far (null for a binary,
/// modify/delete or too large conflict), panes A and B's rows and Output's first rows (made off the UI thread with the
/// load), the short hashes of the commits A and B come from, and the encoding the header shows. The merge is the
/// session's: ticks change it in place (<see cref="RepoTabSession.SetConflictTicked"/>), Output's region edits and undo
/// replace it (<see cref="RepoTabSession.SetConflictMerge"/>). UI thread once handed out.
/// </summary>
internal sealed class ConflictDocument(
    int loadId, FileTarget target, ConflictSource source, ThreeWayMerge? merge, ConflictPaneRows? aRows,
    ConflictPaneRows? bRows, ConflictOutputRows? output, string? aCommit, string? bCommit, string encoding, bool isUtf8,
    RepoState.Operation operation)
{
    /// <summary>New for each load: a view that showed this load only redraws for a change of it.</summary>
    internal int LoadId { get; } = loadId;

    internal FileTarget Target { get; } = target;

    /// <summary>The stages as read, the labels raw (sanitize them for display).</summary>
    internal ConflictSource Source { get; } = source;

    /// <summary>The 3-way merge of a text conflict with its ticks and edits; null for the other contents.</summary>
    internal ThreeWayMerge? Merge { get; set; } = merge;

    /// <summary>Panes A and B's rows (null without a merge). Never changed: a tick only redraws them.</summary>
    internal ConflictPaneRows? ARows { get; } = aRows;

    internal ConflictPaneRows? BRows { get; } = bRows;

    /// <summary>Output's rows of the merge as loaded (<see cref="ConflictOutputView.Prepare"/>; the view owns them once
    /// it loads them); null once the merge changed (they no longer match), or without a merge.</summary>
    internal ConflictOutputRows? PreparedOutput { get; set; } = output;

    /// <summary>The short hashes of the commits A (HEAD) and B (the merged, replayed, picked or reverted commit) come
    /// from; null when not known.</summary>
    internal string? ACommit { get; } = aCommit;

    internal string? BCommit { get; } = bCommit;

    /// <summary>"UTF-8", "Not UTF-8" (a side has bytes that are not: Output takes ticks only), or a too large file's
    /// size.</summary>
    internal string Encoding { get; } = encoding;

    internal bool IsUtf8 { get; } = isUtf8;

    /// <summary>The operation in progress as read with the stages (with <see cref="ConflictSource.Labels"/>): an AI
    /// prompt's intent and Explain Conflict's sides.</summary>
    internal RepoState.Operation Operation { get; } = operation;

    /// <summary>The conflict "conflict k of N" names (0-based): the last one a conflict box ticked, or the one the
    /// arrows moved to.</summary>
    internal int Current { get; set; }

    /// <summary>The ticks and edits were written (Save Output, Create Conflict Chunks) or dropped (the leave prompt's
    /// Don't Save): leaving no longer asks, until the status closes the editor or a load replaces this one.</summary>
    internal bool Settled { get; set; }

    /// <summary>What the worktree's <c>.aiignore</c> says of this file (the Mac's <c>isAIIgnored</c> and
    /// <c>aiIgnoreUnreadable</c>): read off the UI thread once the load is handed out
    /// (<see cref="RepoTabSession.ConflictAIIgnoreState"/>), <see cref="ConflictAIIgnore.Checking"/> until then. UI
    /// thread.</summary>
    internal ConflictAIIgnore AIIgnore { get; set; }
}

/// <summary>What the worktree's <c>.aiignore</c> says of the open conflicted file, for the conflict editor's AI
/// buttons. Anything but <see cref="Allowed"/> keeps Suggest Resolution and Suggest All off (fail closed); their prompts
/// check <c>.aiignore</c> again before anything is sent.</summary>
internal enum ConflictAIIgnore
{
    /// <summary>Not read yet (Windows: read after the load is handed out, not with the stages).</summary>
    Checking,

    /// <summary>No <c>.aiignore</c>, or it does not match the file.</summary>
    Allowed,

    /// <summary><c>.aiignore</c> matches the file.</summary>
    Excluded,

    /// <summary><c>.aiignore</c> can't be read safely (a link, not a file, over 64 KB, or git failed).</summary>
    Unreadable,

    /// <summary>Windows: git or the repo's folders are not resolved for the tab (a bare or network repo), so nothing
    /// could be read.</summary>
    RepositoryUnreadable,
}

/// <summary>The open conflict's state (RepoSession.conflict at d4011a0): its stages being read (the placeholder), read,
/// or not read (<c>Message</c> raw: the view sanitizes it).</summary>
internal abstract record ConflictState
{
    private ConflictState()
    {
    }

    internal sealed record Loading(int LoadId) : ConflictState;

    internal sealed record Loaded(ConflictDocument Document) : ConflictState;

    internal sealed record Failed(int LoadId, string Message) : ConflictState;
}

/// <summary>
/// The conflict editor's session state (ported from selectConflict, loadConflict, readConflict, shortHash,
/// updateConflict and setConflictTicked in App/Repo/RepoSession.swift at d4011a0): a conflicted WIP file
/// (<see cref="FileTarget.IsConflict"/>) selected through <see cref="SelectFile"/> is <see cref="ConflictState.Loading"/>
/// in the click's call, so the editor's placeholder shows in that frame; its stages are read off the UI thread
/// (<see cref="ConflictSource.LoadAsync"/> with <see cref="FileSizeLimit"/>, from the worktree's top folder with the
/// read environment, the labels read fresh with them), and the merge, both panes' rows and Output's rows are made there
/// too. A newer select, a drop or the session's disposal cancels the read (its git is killed); a read that lands after
/// the selection moved is dropped (the load's generation and the open file are checked on the UI thread). Ticks and
/// Output's region edits change the merge held here; the writes (Save, the save prompt's choices, the choosers, the
/// merge tool) and the leave prompt follow below.
/// </summary>
internal sealed partial class RepoTabSession
{
    /// <summary>The cancellation of the conflict's read; null when none runs. UI thread.</summary>
    private CancellationTokenSource? _conflictRead;

    /// <summary>The last conflict load handed out: a read of an older one is dropped. UI thread.</summary>
    private int _conflictLoads;

    /// <summary>The open conflict's state; null while no conflicted file is open. UI thread.</summary>
    internal ConflictState? Conflict { get; private set; }

    /// <summary>The open conflict's state changed without a select (its read landed, failed, or was started again by
    /// <see cref="ReloadConflict"/>); a select tells through <see cref="FileSelected"/>. UI thread.</summary>
    internal event Action? ConflictChanged;

    /// <summary>The open conflict has ticks or edits not written yet (isConflictDirty): its row again keeps them, and
    /// leaving it asks first.</summary>
    internal bool IsConflictDirty =>
        OpenFile is { IsConflict: true }
        && Conflict is ConflictState.Loaded { Document: { Settled: false, Merge.HasResolutions: true } };

    /// <summary>Opens the conflict editor on the conflicted working tree file <paramref name="path"/> as a click on its
    /// row in the WIP panel does (selectConflict): through <see cref="SelectFile"/>, the placeholder in this call. UI
    /// thread.</summary>
    internal void SelectConflict(string path) =>
        SelectFile(new FileTarget("", new FileChange(FileChangeKind.Conflicted, path), null, DiffSide.Unstaged));

    /// <summary>The open conflict's stages read again (its status entry changed while it stays conflicted); kept while
    /// it has ticks or edits. UI thread.</summary>
    internal void ReloadConflict()
    {
        if (OpenFile is not { IsConflict: true } target || IsConflictDirty)
            return;
        BeginConflict(target);
        ConflictChanged?.Invoke();
    }

    /// <summary>A tick box of pane A or B (setConflictTicked): a line box ticks that line, a conflict box
    /// (<see cref="ConflictTickRequest.Line"/> -1) the side's whole part of the conflict, which becomes the current
    /// one, and Space on selected rows (<see cref="ConflictTickRequest.Lines"/>) those lines. The merge changes in place; false when nothing is loaded, a write of it runs (conflictBusy: the choices it
    /// writes stay as written) or the conflict is not one. The caller applies Output's open edit box first
    /// (<see cref="ConflictOutputView.FlushEdits"/>). UI thread.</summary>
    internal bool SetConflictTicked(ConflictTickRequest request)
    {
        if (ConflictBusy is not null || Conflict is not ConflictState.Loaded { Document: { Merge: { } merge } document }
            || request.Conflict < 0 || request.Conflict >= merge.ConflictCount)
        {
            return false;
        }

        _conflictAIUndo = null;
        if (request.Lines is { } lines)
        {
            // Space on selected rows: lines outside a conflict are ignored by the merge.
            merge.SetTicked(request.Ticked, request.Side, lines);
        }
        else if (request.Line < 0)
        {
            merge.SetTicked(request.Ticked, request.Side, request.Conflict);
            document.Current = request.Conflict;
        }
        else
        {
            merge.SetTicked(request.Ticked, request.Side, [request.Line]);
        }

        document.PreparedOutput = null;
        document.Settled = false;
        return true;
    }

    /// <summary>A pane header's checkbox (setConflictTickedAll): every conflict line of <paramref name="side"/>. False
    /// when nothing is loaded or a write of it runs. UI thread.</summary>
    internal bool SetConflictTickedAll(bool ticked, ThreeWayMerge.Side side)
    {
        if (ConflictBusy is not null || Conflict is not ConflictState.Loaded { Document: { Merge: { } merge } document })
            return false;
        _conflictAIUndo = null;
        merge.SetTickedAll(ticked, side);
        document.PreparedOutput = null;
        document.Settled = false;
        return true;
    }

    /// <summary>Output changed the merge itself (a region edit applied, its Undo or Redo, an AI Apply or Undo AI shown
    /// by <see cref="ShowConflictMerge"/>): <paramref name="merge"/> (a copy Output does not keep) becomes the open
    /// conflict's, and Undo AI's snapshot goes (an AI Apply takes its own after this). False when no merge is loaded or a
    /// write of it runs. UI thread.</summary>
    internal bool SetConflictMerge(ThreeWayMerge merge)
    {
        ArgumentNullException.ThrowIfNull(merge);
        if (ConflictBusy is not null || Conflict is not ConflictState.Loaded { Document: { Merge: not null } document })
            return false;
        _conflictAIUndo = null;
        _conflictMerges++;
        document.Merge = merge;
        document.PreparedOutput = null;
        document.Settled = false;
        return true;
    }

    /// <summary>
    /// The open file became <paramref name="target"/> (<see cref="SelectFile"/>): a conflicted one starts its load
    /// (<see cref="ConflictState.Loading"/> now, so the editor's placeholder shows in the select's call), any other
    /// drops the conflict and cancels its read. The select's <see cref="FileSelected"/> tells the view. UI thread.
    /// </summary>
    private void FollowConflictSelect(FileTarget? target)
    {
        if (target is { IsConflict: true })
            BeginConflict(target);
        else
            DropConflict();
    }

    /// <summary>The conflict's read stops and its state goes (no event: the caller tells). UI thread.</summary>
    private void DropConflict()
    {
        StopConflictRead();
        _conflictLoads++;
        _conflictAIUndo = null;
        Conflict = null;
    }

    /// <summary>loadConflict: <see cref="ConflictState.Loading"/> now, the stages read and the merge, the panes' and
    /// Output's rows made off the UI thread, then handed out on the UI thread when this is still the load of the open
    /// file. UI thread.</summary>
    private void BeginConflict(FileTarget target)
    {
        StopConflictRead();
        int loadId = ++_conflictLoads;
        _conflictAIUndo = null;
        Conflict = new ConflictState.Loading(loadId);
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
        _conflictRead = cancel;
        // Taken here: a quick reselect disposes the source before the read below may start.
        CancellationToken ct = cancel.Token;
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        string root = WorktreeRoot;
        _ = Task.Run(async () =>
        {
            ConflictState result;
            try
            {
                result = new ConflictState.Loaded(await ReadConflictAsync(loadId, target, root, ct).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Another file, a drop, or the session is gone: nothing to show.
                return;
            }
            catch (Exception error)
            {
                result = new ConflictState.Failed(loadId, ConflictFailure(error));
            }

            if (ct.IsCancellationRequested)
                return;
            dispatcher?.TryEnqueue(() =>
            {
                // A user selection made meanwhile wins: only the load of the file still open is shown.
                if (_disposed || loadId != _conflictLoads || Conflict is not ConflictState.Loading
                    || !Equals(OpenFile, target))
                {
                    return;
                }

                try
                {
                    Conflict = result;
                    if (ReferenceEquals(_conflictRead, cancel))
                    {
                        _conflictRead = null;
                        cancel.Dispose();
                    }

                    if (result is ConflictState.Loaded { Document: { Merge: not null } loaded })
                        CheckConflictAIIgnore(loaded);
                    ConflictChanged?.Invoke();
                }
                catch (Exception error)
                {
                    // A dispatcher callback that throws ends the app; the editor keeps what it shows.
                    CrashLog.Recovered("RepoTabSession.BeginConflict (conflict not shown)", error);
                }
            });
        }, CancellationToken.None);
    }

    /// <summary>
    /// readConflict: the stages of <paramref name="target"/>'s path (<see cref="ConflictSource.LoadAsync"/>, a stage over
    /// <see cref="FileSizeLimit"/> not read), the pane labels of the operation in progress (<see cref="RepoState"/>,
    /// read now: the session's last snapshot keeps the labels of an earlier step) and the short hashes of the commits A
    /// and B come from; then the merge, both panes' rows and Output's rows, unless cancelled. Read from the worktree's
    /// top folder <paramref name="root"/> with the read environment. Throws <see cref="ConflictSourceError"/>,
    /// <see cref="GitError"/> and <see cref="OperationCanceledException"/>. Any thread.
    /// </summary>
    private async Task<ConflictDocument> ReadConflictAsync(int loadId, FileTarget target, string root, CancellationToken ct)
    {
        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        Dictionary<string, string> env = await ReadEnvironmentAsync(root, ct).ConfigureAwait(false);
        RepoState.Snapshot state = await RepoState.ReadAsync(runner, root, env, ct).ConfigureAwait(false);
        string? incoming = state.Operation switch
        {
            RepoState.Operation.Merge => "MERGE_HEAD",
            RepoState.Operation.Rebase => "REBASE_HEAD",
            RepoState.Operation.CherryPick => "CHERRY_PICK_HEAD",
            RepoState.Operation.Revert => "REVERT_HEAD",
            _ => null,
        };
        string path = target.File.Path;
        Task<ConflictSource> load = ConflictSource.LoadAsync(path, state.Labels, runner, root, env, FileSizeLimit, ct);
        Task<string?> aCommit = ShortHashAsync(runner, root, env, "HEAD", ct);
        Task<string?> bCommit = incoming is null ? Task.FromResult<string?>(null) : ShortHashAsync(runner, root, env, incoming, ct);
        await Task.WhenAll(load, aCommit, bCommit).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        ConflictSource source = load.Result;

        ThreeWayMerge? merge = source.Merge();
        ConflictPaneRows? aRows = null;
        ConflictPaneRows? bRows = null;
        ConflictOutputRows? output = null;
        if (merge is not null)
        {
            Language? language = LanguageTable.LanguageForPath(path);
            aRows = ConflictPaneRows.Build(merge.ALines, language, ct);
            bRows = ConflictPaneRows.Build(merge.BLines, language, ct);
            ct.ThrowIfCancellationRequested();
            output = ConflictOutputView.Prepare(merge, ct);
        }

        (string encoding, bool utf8) = EncodingOf(source.Content);
        return new ConflictDocument(
            loadId, target, source, merge, aRows, bRows, output, aCommit.Result, bCommit.Result, encoding, utf8,
            state.Operation);
    }

    /// <summary>The header's encoding: "UTF-8" when every stage read is valid UTF-8, else "Not UTF-8"; a too large
    /// file's size (no stage was read; Output is not shown).</summary>
    private static (string Text, bool Utf8) EncodingOf(ConflictContent content)
    {
        byte[]?[] sides = content switch
        {
            ConflictContent.Text text => [text.Base, text.A, text.B],
            ConflictContent.Binary binary => [binary.Base, binary.A, binary.B],
            ConflictContent.ModifyDelete deleted => [deleted.Base, deleted.A, deleted.B],
            _ => [],
        };
        if (content is ConflictContent.TooLarge large)
            return (FileListView.FormatSize(large.Size), false);
        bool utf8 = sides.All(side => side is null || Utf8.IsValid(side));
        return (utf8 ? "UTF-8" : "Not UTF-8", utf8);
    }

    /// <summary>The short hash of the commit a fixed pseudo-ref (<c>HEAD</c>, <c>MERGE_HEAD</c>) names (shortHash); null
    /// when it does not exist or git fails (the pane title then shows the label alone).</summary>
    private static async Task<string?> ShortHashAsync(
        GitRunner runner, string root, Dictionary<string, string> env, string name, CancellationToken ct)
    {
        try
        {
            GitResult result = await runner.RunAsync(
                ["rev-parse", "-q", "--short", "--verify", name + "^{commit}"], root, env, allowedExitCodes: [0, 1], ct: ct)
                .ConfigureAwait(false);
            string hash = result.Text.Trim();
            return result.ExitCode == 0 && hash.Length > 0 && hash.All(char.IsAsciiHexDigit) ? hash : null;
        }
        catch (GitError)
        {
            return null;
        }
    }

    /// <summary>Why the stages were not read (raw; the view sanitizes it): git's stderr (redacted by the runner),
    /// Histq's own words, each URL's userinfo removed.</summary>
    private static string ConflictFailure(Exception error) =>
        DisplayText.RedactUrlCredentials(error switch
        {
            GitError git => string.IsNullOrWhiteSpace(git.StderrTail) ? "git failed." : git.StderrTail,
            ConflictSourceError => error.Message,
            InvalidOperationException => "Histq is still reading this repository. Try again in a moment.",
            _ => UnexpectedConflictFailure(error),
        });

    private static string UnexpectedConflictFailure(Exception error)
    {
        CrashLog.Recovered("RepoTabSession.ReadConflictAsync (conflict not read)", error);
        return error.Message;
    }

    private void StopConflictRead()
    {
        if (_conflictRead is not { } read)
            return;
        read.Cancel();
        read.Dispose();
        _conflictRead = null;
    }

    // Writes and the leave prompt (ported from showConflict, saveConflict, saveConflictOutput, saveConflictChunks,
    // resetConflict, resolveConflict(keeping:), resolveConflict(keepingStage:), writeConflict and openMergeTool,
    // RepoSession.swift 4882-5045 at d4011a0; the mergeTool write 6502-6512; asksBeforeLeavingConflict,
    // leaveConflictSaving and leaveConflictDiscarding, 3846-3945). Every write runs through the operation runner
    // (RunAsync: the write lane, the footer's running status, the refresh, a failure's toast); the editor's buttons are
    // busy while it runs. Only Delete File passes no content: every other choice writes bytes it has.

    /// <summary>The running conflict write's label ("Saving…", "Keeping…", "Deleting…", "Merge tool running…") and the
    /// load it writes; null when none runs. UI thread.</summary>
    private (string Title, ConflictDocument Document)? _conflictWrite;

    /// <summary>The label of the write running for the open conflict's load; null when none runs (conflictBusy). UI
    /// thread.</summary>
    internal string? ConflictBusy =>
        _conflictWrite is { } write && Conflict is ConflictState.Loaded { Document: var shown }
        && ReferenceEquals(shown, write.Document)
            ? write.Title
            : null;

    /// <summary>Asks how to write the conflicts left unresolved (the layout's <see cref="ConflictDialogs.AskSaveAsync"/>);
    /// none answers Cancel. UI thread.</summary>
    internal Func<Task<ConflictSaveAnswer>>? AskConflictSave { get; set; }

    /// <summary>Asks how to leave unsaved ticks and edits, by the file's name (the layout's
    /// <see cref="ConflictDialogs.AskLeaveAsync"/>); none answers Cancel. UI thread.</summary>
    internal Func<string, Task<LeaveAnswer>>? AskConflictLeave { get; set; }

    /// <summary>Applies the conflict editor's open Output edit box (the layout's), so a way out counts its typed text
    /// as an unsaved choice before it checks for any. UI thread.</summary>
    internal Action? FlushConflictEdits { get; set; }

    /// <summary>"conflict k of N": the conflict the arrows moved to (0-based); false when it is not one. UI
    /// thread.</summary>
    internal bool ShowConflict(int k)
    {
        if (Conflict is not ConflictState.Loaded { Document: { Merge: { } merge } document } || k < 0
            || k >= merge.ConflictCount)
        {
            return false;
        }

        document.Current = k;
        return true;
    }

    /// <summary>Output's Reset: every tick and edit dropped (Output as loaded), back to conflict 1; the file is not
    /// changed. False while a write runs or without a merge. UI thread.</summary>
    internal bool ResetConflict()
    {
        if (ConflictBusy is not null || Conflict is not ConflictState.Loaded { Document: { Merge: { } merge } document })
            return false;
        _conflictAIUndo = null;
        merge.Reset();
        document.Current = 0;
        document.PreparedOutput = null;
        document.Settled = false;
        return true;
    }

    /// <summary>
    /// Save: with every conflict resolved, Output's bytes written and staged (<see cref="SaveConflictOutputAsync"/>);
    /// with conflicts left (and at least one tick or edit) the save prompt asks first: Save Output, Create Conflict
    /// Chunks or Cancel. The caller applies Output's open edit box first. True when a write went through. UI thread;
    /// returns there.
    /// </summary>
    internal async Task<bool> SaveConflictAsync()
    {
        if (ConflictBusy is not null || Conflict is not ConflictState.Loaded { Document: { Merge: { } merge } document })
            return false;
        if (merge.UnresolvedCount == 0)
            return await SaveConflictOutputAsync();
        if (!merge.HasResolutions)
            return false;
        ConflictSaveAnswer answer = AskConflictSave is { } ask ? await ask() : ConflictSaveAnswer.Cancel;
        if (_disposed || !IsShownConflict(document))
            return false;
        return answer switch
        {
            ConflictSaveAnswer.SaveOutput => await SaveConflictOutputAsync(),
            ConflictSaveAnswer.CreateChunks => await SaveConflictChunksAsync(),
            _ => false,
        };
    }

    /// <summary>Save Output: Output as shown (unresolved conflicts keep their base lines), its bytes taken now, written
    /// and staged (Core's ResolveAsync: journaled while an operation is stopped and both sides have the file). UI
    /// thread; returns there.</summary>
    internal Task<bool> SaveConflictOutputAsync() =>
        Conflict is ConflictState.Loaded { Document: { Merge: { } merge } document }
            ? ResolveConflictAsync(document, merge.OutputData, "Saving…")
            : Task.FromResult(false);

    /// <summary>Create Conflict Chunks: Output with git's conflict markers for every unresolved conflict (A labelled
    /// <c>HEAD</c>, as git labels it, B by its pane's name) written, not staged: the file stays conflicted and the
    /// editor reads its stages again, so its conflicts show unresolved again (Mac parity, checked for M11 task 10.2:
    /// saveConflictChunks reloads through writeConflict(reload: true), RepoSession.swift 5014-5020 and 5114-5117 at
    /// d4ecc67). UI thread; returns there.</summary>
    internal Task<bool> SaveConflictChunksAsync()
    {
        if (Conflict is not ConflictState.Loaded { Document: { Merge: { } merge } document })
            return Task.FromResult(false);
        byte[] content = merge.OutputDataWithConflictMarkers(new ConflictLabels("HEAD", document.Source.Labels.B));
        string path = document.Target.File.Path;
        return ConflictWriteAsync(document, WriteAction.ConflictChunks, "Saving…",
            (ops, ct) => ops.WriteConflictChunksAsync(path, content, ct), reload: true);
    }

    /// <summary>A chooser's Take A or B (a binary file) or Keep File (deleted on one side): the file resolved with
    /// <paramref name="content"/>, that side's bytes as read. UI thread; returns there.</summary>
    internal Task<bool> KeepConflictAsync(byte[] content, string title)
    {
        ArgumentNullException.ThrowIfNull(content);
        return Conflict is ConflictState.Loaded { Document: var document }
            ? ResolveConflictAsync(document, content, title)
            : Task.FromResult(false);
    }

    /// <summary>A chooser's Delete File: the file deleted, then <c>add -A</c> (never <c>git rm</c>). UI thread;
    /// returns there.</summary>
    internal Task<bool> DeleteConflictFileAsync() =>
        Conflict is ConflictState.Loaded { Document: var document }
            ? ResolveConflictAsync(document, null, "Deleting…")
            : Task.FromResult(false);

    /// <summary>
    /// A too large conflict's chooser (Take A, Take B, Keep File): stage <paramref name="stage"/> (2 A, 3 B) of the open
    /// file read off the UI thread, then the file resolved with those bytes. A read that fails shows its failure toast
    /// and resolves nothing (never a delete). UI thread; returns there.
    /// </summary>
    internal async Task<bool> KeepConflictStageAsync(int stage, string title)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(stage, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(stage, 3);
        if (_disposed || ConflictBusy is not null || Conflict is not ConflictState.Loaded { Document: var document }
            || _runner is not { } runner)
        {
            return false;
        }

        string root = WorktreeRoot;
        string path = document.Target.File.Path;
        CancellationToken ct = _cancel.Token;
        _conflictWrite = (title, document);
        _conflictAIUndo = null;
        ConflictChanged?.Invoke();
        byte[]? content = null;
        try
        {
            content = await Task.Run(async () =>
            {
                Dictionary<string, string> env = await ReadEnvironmentAsync(root, ct).ConfigureAwait(false);
                return await ConflictSource.StageAsync(stage, path, runner, root, env, ct).ConfigureAwait(false);
            }, CancellationToken.None);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The tab closed.
        }
        catch (Exception error)
        {
            if (!_disposed)
                WriteFailed?.Invoke(Failure(new RepoOperation(OperationTitle(title, path)), error));
        }
        finally
        {
            EndConflictWrite(document);
        }

        // Another file opened meanwhile: these bytes are not its.
        if (content is null || !IsShownConflict(document))
            return false;
        return await ResolveConflictAsync(document, content, title);
    }

    /// <summary>
    /// Open in external merge tool (openMergeTool): <c>git mergetool --no-prompt [--tool=&lt;setting&gt;] --
    /// &lt;path&gt;</c> (Core's RunMergeToolAsync) with <see cref="PrefKey.MergeTool"/> (read off the UI thread,
    /// trimmed; empty lets git pick its merge.tool), shown running in the footer. A setting that is not a plain tool name
    /// is refused before git runs, its toast's hint the Mac's words. Once the refresh after it is handed out, a file
    /// still conflicted is read again (unless ticks or edits were made meanwhile); a resolved one is closed by the
    /// status. UI thread; returns there.
    /// </summary>
    internal async Task<bool> OpenMergeToolAsync()
    {
        if (_disposed || ConflictBusy is not null || Conflict is not ConflictState.Loaded { Document: var document })
            return false;
        string path = document.Target.File.Path;
        string? setting = null;
        _conflictWrite = ("Merge tool running…", document);
        _conflictAIUndo = null;
        ConflictChanged?.Invoke();
        OperationResult<bool> result;
        try
        {
            result = await RunAsync(
                new RepoOperation("Merge tool for " + FileName(path))
                {
                    Busy = [new WriteKey(WriteAction.MergeTool, path)],
                    Hint = error => error is GitOperationError { Kind: GitOperationErrorKind.Unsupported }
                        && setting is { Length: > 0 }
                            ? $"The merge tool setting \"{Shown(setting)}\" is not a tool name."
                            : null,
                },
                async (ops, ct) =>
                {
                    string tool = (_preferences.Get<string>(PrefKey.MergeTool) ?? "").Trim();
                    setting = tool;
                    await ops.RunMergeToolAsync(path, tool.Length == 0 ? null : tool, ct).ConfigureAwait(false);
                    return true;
                });
        }
        finally
        {
            EndConflictWrite(document);
        }

        if (result.Done && !_disposed)
            _ = ReloadAfterMergeToolAsync(document, result.Refresh);
        return result.Done;
    }

    /// <summary>The status's close of the open conflict (its path is no longer conflicted: its Save, the merge tool, a
    /// <c>git add</c> in a terminal): the editor closes without asking, its ticks and edits dropped (the Mac's status
    /// branch, closeFile). UI thread.</summary>
    internal void CloseResolvedConflict()
    {
        if (OpenFile is not { IsConflict: true })
            return;
        OpenFile = null;
        DropConflict();
        FileSelected?.Invoke(null);
    }

    /// <summary>
    /// The leave guard of the conflict editor (asksBeforeLeavingConflict, leaveConflictSaving, leaveConflictDiscarding):
    /// true to go on. Nothing unsaved goes on at once. Else the leave prompt asks: Save runs the editor's Save (the
    /// save prompt follows when conflicts are left) and goes on once written; Don't Save drops the ticks and edits and
    /// goes on; Cancel stays. A write running, or a prompt already up, stays without asking. UI thread; returns there.
    /// </summary>
    internal async Task<bool> ConfirmLeaveConflictAsync()
    {
        if (_leaving || ConflictBusy is not null)
            return false;
        FlushConflictEdits?.Invoke();
        if (!IsConflictDirty || Conflict is not ConflictState.Loaded { Document: var document })
            return true;
        _leaving = true;
        try
        {
            LeaveAnswer answer = AskConflictLeave is { } ask
                ? await ask(FileName(document.Target.File.Path))
                : LeaveAnswer.Cancel;
            if (_disposed || answer == LeaveAnswer.Cancel)
                return false;
            // Written, dropped or read again while the prompt was up: nothing is left to lose.
            if (!IsShownConflict(document) || document.Settled)
                return true;
            if (answer == LeaveAnswer.DontSave)
            {
                document.Settled = true;
                return true;
            }

            return await SaveConflictAsync();
        }
        finally
        {
            _leaving = false;
        }
    }

    /// <summary>A way out of the conflict editor with unsaved ticks or edits: <paramref name="go"/> runs once the leave
    /// guard says go on, else <see cref="LeaveKept"/> (at once while a write of them runs or a prompt is up: the click
    /// is dropped). UI thread.</summary>
    private void LeaveConflictThen(Action go)
    {
        if (_leaving || ConflictBusy is not null)
        {
            LeaveKept?.Invoke();
            return;
        }

        PendingLeave = LeaveConflictThenAsync(go);
    }

    private async Task LeaveConflictThenAsync(Action go)
    {
        try
        {
            bool leave = await ConfirmLeaveConflictAsync();
            if (_disposed)
                return;
            if (leave)
                go();
            else
                LeaveKept?.Invoke();
        }
        catch (Exception error)
        {
            // Not awaited: an exception here would go unobserved; the editor keeps what it shows.
            CrashLog.Recovered("RepoTabSession.LeaveConflictThen (stayed)", error);
        }
    }

    /// <summary>resolveConflict(keeping:): the file of <paramref name="document"/> written with
    /// <paramref name="content"/> (null deletes it) and staged; its choices count as written once it went
    /// through.</summary>
    private Task<bool> ResolveConflictAsync(ConflictDocument document, byte[]? content, string title)
    {
        string path = document.Target.File.Path;
        return ConflictWriteAsync(document, WriteAction.Resolve, title, (ops, ct) => ops.ResolveAsync(path, content, ct),
            reload: false);
    }

    /// <summary>
    /// writeConflict: <paramref name="write"/> of <paramref name="document"/>'s path as an operation titled "Saving
    /// conflict.txt" (<paramref name="title"/> without its ellipsis, then the file's name), the editor busy with
    /// <paramref name="title"/> meanwhile. Once it went through the choices count as written, and with
    /// <paramref name="reload"/> the editor reads the file's stages again while it still shows that load. A failure is
    /// the operation's toast. Nothing starts while another conflict write runs or when the load is no longer shown. UI
    /// thread; returns there.
    /// </summary>
    private async Task<bool> ConflictWriteAsync(
        ConflictDocument document, WriteAction action, string title, Func<GitOperations, CancellationToken, Task> write,
        bool reload)
    {
        if (_disposed || ConflictBusy is not null || !IsShownConflict(document))
            return false;
        string path = document.Target.File.Path;
        _conflictWrite = (title, document);
        _conflictAIUndo = null;
        ConflictChanged?.Invoke();
        bool done = false;
        try
        {
            done = await RunAsync(
                new RepoOperation(OperationTitle(title, path)) { Busy = [new WriteKey(action, path)] }, write);
            if (done)
                document.Settled = true;
        }
        finally
        {
            EndConflictWrite(document);
        }

        if (done && reload && IsShownConflict(document))
        {
            BeginConflict(document.Target);
            ConflictChanged?.Invoke();
        }

        return done;
    }

    /// <summary>The conflict write of <paramref name="document"/> ended: the editor's buttons free again.</summary>
    private void EndConflictWrite(ConflictDocument document)
    {
        if (_conflictWrite is { } write && ReferenceEquals(write.Document, document))
            _conflictWrite = null;
        if (!_disposed)
            ConflictChanged?.Invoke();
    }

    /// <summary>After the merge tool: once the refresh that read its result is handed out, the editor reads the file's
    /// stages again while it shows <paramref name="document"/> without unsaved choices and the status still lists the
    /// file conflicted. Never throws. UI thread.</summary>
    private async Task ReloadAfterMergeToolAsync(ConflictDocument document, int refresh)
    {
        try
        {
            await ShownAfterAsync(refresh);
            string path = document.Target.File.Path;
            if (!IsShownConflict(document) || IsConflictDirty
                || ShownStatus?.Conflicted.Any(entry => string.Equals(entry.Path, path, StringComparison.Ordinal)) != true)
            {
                return;
            }

            BeginConflict(document.Target);
            ConflictChanged?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession merge tool reload (not read again)", error);
        }
    }

    /// <summary><paramref name="document"/> is the open conflict's load the editor shows.</summary>
    private bool IsShownConflict(ConflictDocument document) =>
        !_disposed && Conflict is ConflictState.Loaded { Document: var shown } && ReferenceEquals(shown, document)
        && Equals(OpenFile, document.Target);

    /// <summary>"Saving conflict.txt": the busy label without its ellipsis, then the file's name (raw: the footer and
    /// the toasts sanitize it).</summary>
    private static string OperationTitle(string title, string path) => title.TrimEnd('…') + " " + FileName(path);

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    // AI resolutions (ported from aiResolutionTarget, aiResolutionTargets, applyAIResolutions, canUndoAIResolutions,
    // undoAIResolutions and ConflictAIUndo, RepoSession.swift 1196-1205 and 5367-5438 at ee39bcc; the `.aiignore` check
    // read with the stages, 4913-4919, and the buttons' unavailableReason, ConflictEditorView.swift 448-456).
    // Windows:
    // - Output keeps its own copy of the merge and its own undo steps, so an AI Apply and Undo AI go through it
    //   (ShowConflictMerge, the layout's: the editor's ConflictOutputView.ApplyMerge): one Output undo step, the rows
    //   rebuilt for the regions that changed (their control and bidi characters drawn as stand-ins, as every row), then
    //   handed back through SetConflictMerge as an Output edit is. The model's text gets the edit box's cleaning
    //   (RegionEdit.CleanedResolution, in Core: a control, separator or bidi character becomes U+FFFD, as
    //   RegionEdit.BoxLine shows it), but in a line the region already has (base, A, B or Output), which keeps its
    //   bytes; the Mac writes the answer as it came.
    // - The `.aiignore` check runs after the load is handed out (Checking until then), with the read environment in the
    //   worktree's resolved root (never the tab's folder); an error of it keeps the buttons off (fail closed), never
    //   fails the load.
    // - Apply refuses while a write of the conflict runs (the Mac's disabled editor), with the Mac's button text.

    /// <summary>Apply's refusal when the editor no longer shows that load, that file or those conflicts (the Mac's
    /// text).</summary>
    internal const string AIResolutionChanged = "The conflict editor changed since the suggestion was asked for. Ask again.";

    /// <summary>Apply's refusal while a write of the conflict runs (the Mac's button text for it).</summary>
    internal const string AIResolutionBusy = "Wait for the save to finish";

    /// <summary>The conflict editor before the last AI Apply (Undo AI): valid only while the editor shows the same load
    /// of the same file. Any other change to the resolution (a tick, an edit, Output's own undo, Reset), a load, a
    /// write or leaving drops it. UI thread.</summary>
    private ConflictAIUndo? _conflictAIUndo;

    /// <summary>Counts <see cref="SetConflictMerge"/>'s changes: an AI Apply checks its merge was taken. UI
    /// thread.</summary>
    private int _conflictMerges;

    /// <summary>
    /// The layout's: the conflict editor's Output shows the merge given (an AI Apply's, Undo AI's) as one of its undo
    /// steps and hands it back through <see cref="SetConflictMerge"/>; false when no editor shows the open conflict's
    /// load. UI thread.
    /// </summary>
    internal Func<ThreeWayMerge, bool>? ShowConflictMerge { get; set; }

    /// <summary>The open conflict's <c>.aiignore</c> state (<see cref="ConflictAIIgnore.Checking"/> while nothing
    /// is loaded). UI thread.</summary>
    internal ConflictAIIgnore ConflictAIIgnoreState =>
        Conflict is ConflictState.Loaded { Document: var document } ? document.AIIgnore : ConflictAIIgnore.Checking;

    /// <summary>
    /// Why Suggest Resolution is off (the Mac's unavailableReason), null when it is on: an <c>.aiignore</c> that can't
    /// be read ("The .aiignore file can't be read"), one that matches the file ("This file is excluded by .aiignore"),
    /// a file that is not UTF-8 ("Output is read-only: the file is not UTF-8"), a write running ("Wait for the save to
    /// finish"); Windows: "Checking .aiignore…" until it is read, "The repository can't be read" when it can't be, and
    /// "No conflict to suggest a resolution for" without a loaded text conflict. UI thread.
    /// </summary>
    internal string? SuggestResolutionUnavailable
    {
        get
        {
            if (Conflict is not ConflictState.Loaded { Document: { Merge: { ConflictCount: > 0 } } document })
                return "No conflict to suggest a resolution for";
            if (AIIgnoreReason(document.AIIgnore) is { } reason)
                return reason;
            if (!document.IsUtf8)
                return "Output is read-only: the file is not UTF-8";
            return ConflictBusy is not null ? AIResolutionBusy : null;
        }
    }

    /// <summary>Why Suggest All is off: "No conflict is left unresolved" first, then
    /// <see cref="SuggestResolutionUnavailable"/>'s reasons; null when it is on. UI thread.</summary>
    internal string? SuggestAllUnavailable =>
        Conflict is ConflictState.Loaded { Document.Merge: { ConflictCount: > 0, UnresolvedCount: 0 } }
            ? "No conflict is left unresolved"
            : SuggestResolutionUnavailable;

    /// <summary>Why Explain Conflict is off, null when it is on: the <c>.aiignore</c> reasons of
    /// <see cref="SuggestResolutionUnavailable"/> (Windows: the phase's rule for all three AI buttons; the Mac shows an
    /// <c>.aiignore</c> match as the chat's error), then a file that is not UTF-8 ("The file is not UTF-8"). UI
    /// thread.</summary>
    internal string? ExplainConflictUnavailable
    {
        get
        {
            if (Conflict is not ConflictState.Loaded { Document: { Merge: { ConflictCount: > 0 } } document })
                return "No conflict to explain";
            return AIIgnoreReason(document.AIIgnore) ?? (document.IsUtf8 ? null : "The file is not UTF-8");
        }
    }

    /// <summary>The buttons' text for an <c>.aiignore</c> state; null for <see cref="ConflictAIIgnore.Allowed"/>.</summary>
    private static string? AIIgnoreReason(ConflictAIIgnore state) => state switch
    {
        ConflictAIIgnore.Unreadable => "The .aiignore file can't be read",
        ConflictAIIgnore.Excluded => "This file is excluded by .aiignore",
        ConflictAIIgnore.RepositoryUnreadable => "The repository can't be read",
        ConflictAIIgnore.Checking => "Checking .aiignore…",
        _ => null,
    };

    /// <summary>The open conflict's current region ("conflict k of N") for Suggest Resolution and Explain Conflict
    /// (aiResolutionTarget); null when there is none (not a text conflict, not UTF-8, so Output is read-only, or not
    /// loaded). UI thread.</summary>
    internal AIResolutionTarget? CurrentAIResolutionTarget()
    {
        if (Conflict is not ConflictState.Loaded { Document: { Merge: { ConflictCount: > 0 } merge } document })
            return null;
        return AIResolutionTargetOf(Math.Min(document.Current, merge.ConflictCount - 1), merge.LineBreak);
    }

    /// <summary>Suggest All's regions (aiResolutionTargets): every unresolved conflict of the open file, in order (none
    /// when Output is read-only). UI thread.</summary>
    internal IReadOnlyList<AIResolutionTarget> AIResolutionTargets()
    {
        if (Conflict is not ConflictState.Loaded { Document.Merge: { } merge })
            return [];
        string lineBreak = merge.LineBreak;
        var targets = new List<AIResolutionTarget>();
        for (int k = 0; k < merge.ConflictCount; k++)
        {
            if (merge.Regions[merge.ConflictRegions[k]].IsUnresolved && AIResolutionTargetOf(k, lineBreak) is { } target)
                targets.Add(target);
        }

        return targets;
    }

    /// <summary>Conflict <paramref name="k"/> (0-based) of the open file as an AI target; null when it is not a loaded
    /// UTF-8 text conflict. <paramref name="lineBreak"/> is the merge's <see cref="ThreeWayMerge.LineBreak"/> (read
    /// once by the caller: it walks every line). UI thread.</summary>
    private AIResolutionTarget? AIResolutionTargetOf(int k, string lineBreak)
    {
        if (Conflict is not ConflictState.Loaded { Document: { IsUtf8: true, Merge: { } merge } document }
            || OpenFile is not { IsConflict: true } open || k < 0 || k >= merge.ConflictCount)
        {
            return null;
        }

        int index = merge.ConflictRegions[k];
        MergeRegion region = merge.Regions[index];
        bool hasBase = document.Source.Content is ConflictContent.Text { Base: not null };
        // The operation and labels read with the stages (the session's last snapshot may keep an earlier step's).
        return new AIResolutionTarget(
            open.File.Path, document.LoadId, k, index, hasBase ? Joined(merge.BaseLines, region.Base) : null,
            Joined(merge.ALines, region.A), Joined(merge.BLines, region.B), lineBreak, merge.NeedsFinalBreak(index),
            document.Operation, document.Source.Labels);
    }

    /// <summary>Lines <paramref name="range"/> of <paramref name="lines"/> as one text (each keeps its break).</summary>
    private static string Joined(IReadOnlyList<string> lines, LineRange range)
    {
        var text = new System.Text.StringBuilder();
        for (int line = range.Start; line < range.End; line++)
            text.Append(lines[line]);
        return text.ToString();
    }

    /// <summary>
    /// Apply of suggested resolutions (applyAIResolutions: one region from the result card, the chosen ones from
    /// Suggest All): Output's open edit box applied first, then only each target region's Output is replaced, as a
    /// manual edit, with the file's line breaks (<see cref="AIPrompts.ResolutionText"/>) and the edit box's cleaning
    /// (<see cref="RegionEdit.CleanedResolution"/>), in one step that Undo AI takes back; the first target's conflict
    /// becomes the current one. Never saves or stages (Save does). Writes nothing and
    /// returns why (<see cref="AIResolutionChanged"/>) when the editor no longer shows that load of that file or one of
    /// those conflicts, or no editor shows it; <see cref="AIResolutionBusy"/> while a write of it runs. UI thread.
    /// </summary>
    internal string? ApplyAIResolutions(IReadOnlyList<(AIResolutionTarget Target, string Answer)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        string? refusal = ApplyAIResolutionsCore(items);
        QaAIResolutionsApplied([.. items.Select(item => item.Target.Region)], refusal);
        return refusal;
    }

    private string? ApplyAIResolutionsCore(IReadOnlyList<(AIResolutionTarget Target, string Answer)> items)
    {
        if (items.Count == 0)
            return null;
        if (_disposed)
            return AIResolutionChanged;
        // Typed text counts as an edit made before the Apply.
        FlushConflictEdits?.Invoke();
        if (Conflict is not ConflictState.Loaded { Document: { Merge: { } merge } document }
            || OpenFile is not { IsConflict: true } open
            || !items.All(item => item.Target.LoadId == document.LoadId
                && string.Equals(item.Target.Path, open.File.Path, StringComparison.Ordinal)
                && item.Target.Conflict >= 0 && item.Target.Conflict < merge.ConflictCount
                && merge.ConflictRegions[item.Target.Conflict] == item.Target.Region))
        {
            return AIResolutionChanged;
        }

        if (ConflictBusy is not null)
            return AIResolutionBusy;

        // A copy: ticks change the session's merge in place.
        var undo = new ConflictAIUndo(document.LoadId, open.File.Path, merge.Clone(), document.Current);
        ThreeWayMerge next = merge.Clone();
        foreach ((AIResolutionTarget target, string answer) in items)
        {
            string text = AIPrompts.ResolutionText(answer, target.LineBreak, target.NeedsFinalBreak);
            next.SetManualText(RegionEdit.CleanedResolution(text, merge, target.Region), target.Region);
        }
        if (!ShowMerge(document, next, items[0].Target.Conflict))
            return AIResolutionChanged;
        // Last: showing the merge went through SetConflictMerge, which drops the snapshot.
        _conflictAIUndo = undo;
        ConflictChanged?.Invoke();
        return null;
    }

    /// <summary>The editor still shows the load and file the last AI Apply changed (Undo AI's button). UI
    /// thread.</summary>
    internal bool CanUndoAIResolutions =>
        _conflictAIUndo is { } undo && Conflict is ConflictState.Loaded { Document: var document }
        && document.LoadId == undo.LoadId && OpenFile is { IsConflict: true } open
        && string.Equals(open.File.Path, undo.Path, StringComparison.Ordinal);

    /// <summary>
    /// Undo AI (undoAIResolutions): Output's open edit box applied first (typed text is a change that drops Undo AI),
    /// then the resolution as it was before the last AI Apply (ticks, edits, the current conflict) is shown again, as one
    /// Output undo step. Nothing while a write runs or when it is not available (<see cref="CanUndoAIResolutions"/>);
    /// returns whether it went through. UI thread.
    /// </summary>
    internal bool UndoAIResolutions()
    {
        if (_disposed || ConflictBusy is not null)
            return false;
        FlushConflictEdits?.Invoke();
        if (!CanUndoAIResolutions || _conflictAIUndo is not { } undo
            || Conflict is not ConflictState.Loaded { Document: { Merge: { } merge } document })
        {
            return false;
        }

        int before = merge.UnresolvedCount;
        if (!ShowMerge(document, undo.Merge.Clone(), undo.Current))
            return false;
        _conflictAIUndo = null;
        ConflictChanged?.Invoke();
        QaAIResolutionsUndone(before, document.Merge?.UnresolvedCount ?? -1);
        return true;
    }

    /// <summary>The editor's Output shows <paramref name="next"/> (<see cref="ShowConflictMerge"/>), which becomes the
    /// session's merge through <see cref="SetConflictMerge"/>, with <paramref name="current"/> as the current conflict;
    /// false (the current conflict as it was) when no editor shows <paramref name="document"/> or the merge was not
    /// taken.</summary>
    private bool ShowMerge(ConflictDocument document, ThreeWayMerge next, int current)
    {
        int previous = document.Current;
        int merges = _conflictMerges;
        // Before: the editor jumps to the current conflict once it shows the merge.
        document.Current = current;
        bool shown = ShowConflictMerge?.Invoke(next) == true;
        // Shown but not taken (the counter unchanged: SetConflictMerge refused it) is a fallback only: both callers
        // check ConflictBusy first, in this same UI-thread call, and Output's ApplyMerge refuses while its write lock
        // (ConflictBusy) is on. The session's merge is not shown again here: that would be a second Output undo step
        // and another trip through SetConflictMerge, which would refuse it the same way.
        if (shown && merges != _conflictMerges && IsShownConflict(document))
            return true;
        document.Current = previous;
        return false;
    }

    /// <summary>
    /// The <c>.aiignore</c> check of a load just handed out (the Mac reads it with the stages): read off the UI thread
    /// with the read environment in the worktree's resolved root (<see cref="WithAIRepoAsync"/>), then the document's
    /// <see cref="ConflictDocument.AIIgnore"/> set on the UI thread and <see cref="ConflictChanged"/> raised while it is
    /// still shown. Any failure but the tab's close keeps the buttons off (fail closed); it never fails the load. UI
    /// thread.
    /// </summary>
    private void CheckConflictAIIgnore(ConflictDocument document)
    {
        string path = document.Target.File.Path;
        CancellationToken ct = _cancel.Token;
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        _ = Task.Run(async () =>
        {
            ConflictAIIgnore state;
            try
            {
                state = await WithAIRepoAsync(
                    async (runner, root, env, token) =>
                        (await AIIgnore.LoadAsync(root, runner, env, token).ConfigureAwait(false))?.Matches(path) == true
                            ? ConflictAIIgnore.Excluded
                            : ConflictAIIgnore.Allowed,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The tab closed.
                return;
            }
            catch (AIJobError error) when (error.Reason == AIJobError.Kind.RepositoryUnreadable)
            {
                state = ConflictAIIgnore.RepositoryUnreadable;
            }
            catch (Exception)
            {
                // LoadError, git, I/O: fail closed.
                state = ConflictAIIgnore.Unreadable;
            }

            dispatcher?.TryEnqueue(() =>
            {
                if (_disposed)
                    return;
                document.AIIgnore = state;
                if (IsShownConflict(document))
                    ConflictChanged?.Invoke();
            });
        }, CancellationToken.None);
    }

    /// <summary>QA: an AI Apply of <paramref name="regions"/> (indices into <see cref="ThreeWayMerge.Regions"/>, in
    /// the order given) ended; <paramref name="refusal"/> is why it wrote nothing, null when it went through.</summary>
    partial void QaAIResolutionsApplied(IReadOnlyList<int> regions, string? refusal);

    /// <summary>QA: Undo AI went through; the unresolved count before and after.</summary>
    partial void QaAIResolutionsUndone(int unresolvedBefore, int unresolvedAfter);

    /// <summary>The conflict editor before an AI Apply: its load, file, merge (a copy) and current conflict.</summary>
    private sealed record ConflictAIUndo(int LoadId, string Path, ThreeWayMerge Merge, int Current);
}
