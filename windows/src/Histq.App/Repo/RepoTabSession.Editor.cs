using System.Runtime.InteropServices;
using Histq.App.Detail;
using Histq.App.Editor;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Windows.ApplicationModel.DataTransfer;

namespace Histq.App.Repo;

/// <summary>Why a file can't open in the editor: Core's <see cref="EditableFileRefusalKind"/>, then the Windows
/// gate's own (an image, a conflict, a commit's or a stash's file, line breaks the RichEditBox would not give
/// back).</summary>
internal enum EditorRefusal
{
    UnsafePath,
    Missing,
    Symlink,
    NotRegular,
    TooLarge,
    Binary,
    NotUtf8,
    Unreadable,
    Image,
    Conflicted,
    NotWorkingTree,
    MixedEndings,
}

/// <summary>What the editor loaded (EditorContent in App/Repo/RepoSession+Editor.swift at 52c12c9).</summary>
internal abstract record EditorContent
{
    /// <summary>The read runs: the placeholder, in the click's frame.</summary>
    internal sealed record Loading : EditorContent;

    /// <summary>The file read (EditorFile): its bytes as loaded or last saved (the base a save and the disk check
    /// compare with), its codec and the text it loaded.</summary>
    internal sealed record Text(byte[] Data, EditableText Codec) : EditorContent;

    /// <summary>The file can't be edited: a notice with Back to Diff (<c>Message</c> is raw).</summary>
    internal sealed record Refused(EditorRefusal Kind, string Message) : EditorContent;
}

/// <summary>The file changed on disk since the editor loaded or saved it while its text is unsaved (Reload / Keep
/// Mine), or it is gone (Copy Text / Close: a save never makes it again). FileEditor.DiskChange at 52c12c9.</summary>
internal enum EditorDiskChange
{
    Modified,
    Deleted,
}

/// <summary>The file editor of one WIP file (FileEditor at 52c12c9): its path, what it loaded (<c>LoadId</c> new for
/// each load and reload), and whether the Edit tab shows (false while Diff, Split or Full file shows over the kept
/// text).</summary>
internal sealed record FileEditor(string Path, EditorContent Content, int LoadId, bool ShowsEditor = true)
{
    /// <summary>The text differs from the base: set on every edit at once, cleared by a byte compare once typing
    /// pauses (or a save).</summary>
    internal bool Dirty { get; init; }

    /// <summary>A save runs: Save, Reload and Keep Mine are disabled, the disk check waits.</summary>
    internal bool Saving { get; init; }

    /// <summary>The disk notice's change; null for none.</summary>
    internal EditorDiskChange? DiskChange { get; init; }
}

/// <summary>
/// The file editor's state in a tab (ported from canEdit, openEditor, beginEditing, showDiff, dropEditor,
/// loadEditor/applyEditorRead, editorDidChange/recheckEditorDirty, saveEditor/keepMine/startEditorSave and
/// checkEditorDisk/noteDiskRead in App/Repo/RepoSession+Editor.swift and wipFileTarget in App/Repo/RepoSession.swift at
/// 52c12c9): which WIP files can be edited, opening one (its placeholder in the click's call, its bytes read off the UI
/// thread through <see cref="EditableFile.Read"/>, a newer load or the session's disposal dropping an older read), the
/// Edit tab over a kept text, and the refusals. The view (<see cref="Diff.DiffView"/>) holds the text control and hands
/// it over (<see cref="AttachEditorView"/>).
/// <para>
/// Dirty: an edit marks the text unsaved at once; 300 ms after edits stop, the text encoded with the loaded codec is
/// compared with the base bytes off the UI thread, and an equal one clears it. Save (Ctrl+S, the Save button) writes
/// through <see cref="EditableFile.Write"/> off the UI thread between the watcher's own-change marks (a file write, not
/// the git lane), never stages, and makes the written bytes the base; a file changed or gone on disk shows the disk
/// notice instead, any other refusal a toast. After each status read the open file is read again off the UI thread:
/// other bytes than the base reload a clean text in place (a new load, the view kept) and mark an unsaved one changed;
/// a missing file marks it deleted.
/// </para>
/// </summary>
internal sealed partial class RepoTabSession
{
    /// <summary>The refusal of a file whose line breaks the RichEditBox would not give back (user, 2026-11-30).</summary>
    internal const string MixedEndingsMessage = "Histq can't edit files with mixed line endings on Windows.";

    /// <summary>How long after the last edit the text is compared with the base (recheckEditorDirty).</summary>
    private static readonly TimeSpan DirtyCheckDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>The editor's text control and the load it holds (<see cref="FileEditor.LoadId"/>); null for none. UI
    /// thread.</summary>
    private FileEditorView? _editorView;
    private int _editorViewLoad;

    /// <summary>User edits so far: a dirty compare, a save or a disk check that saw another count is stale. UI
    /// thread.</summary>
    private int _editorEdits;

    /// <summary>Disk checks and saves started: only the latest check counts. UI thread.</summary>
    private int _editorChecks;

    /// <summary>The dirty compare's delay; made at the first edit. UI thread.</summary>
    private DispatcherQueueTimer? _dirtyCheck;

    /// <summary>The cancellation of the editor's read; null when none runs. UI thread.</summary>
    private CancellationTokenSource? _editorRead;

    /// <summary>The last <see cref="FileEditor.LoadId"/> handed out. UI thread.</summary>
    private int _editorLoads;

    /// <summary>The status of the last data handed out (<see cref="Loaded"/>); null before. UI thread.</summary>
    internal WorkingStatus? ShownStatus { get; private set; }

    /// <summary>The open file editor; null for none. UI thread.</summary>
    internal FileEditor? Editor { get; private set; }

    /// <summary>The editor opened, loaded, was edited, switched tabs or was dropped. UI thread, in the call that changed
    /// it (the placeholder shows in the click's frame).</summary>
    internal event Action? EditorChanged;

    /// <summary>Whether <paramref name="target"/> can open in the editor (canEdit): a working tree file that is not
    /// conflicted, deleted, a submodule, an image or an untracked folder (by its target and its status entry).</summary>
    internal bool CanEdit(FileTarget target) => WhyNotEditable(target) is null;

    /// <summary><paramref name="target"/> is the edited file: the working tree's file at the editor's path, on either
    /// side.</summary>
    internal bool IsEditedFile(FileTarget target) =>
        target.Wip is not null && Editor is { } editor && string.Equals(editor.Path, target.File.Path, StringComparison.Ordinal);

    /// <summary>The Edit tab: the open working tree file in the editor (its kept text when it is the edited one).</summary>
    internal void OpenEditor()
    {
        if (OpenFile is { Wip: not null } open)
            OpenEditorFor(open.File.Path);
    }

    /// <summary>
    /// Opens <paramref name="path"/> of the working tree in the editor (openEditor; Edit File, the QA probe): the open
    /// file's row when it is that path's, else the row the WIP panel would open (<see cref="WipFileTarget"/>: a clean
    /// file too). The placeholder shows in this call and the text is read off the UI thread; the edited file shows its
    /// kept text again. A file that can't be edited shows why (a notice with Back to Diff). UI thread.
    /// </summary>
    internal void OpenEditorFor(string path)
    {
        // Another file's editor drops this one: its unsaved text is asked about first (as the open conflict's unsaved
        // choices are, text typed in its Output box among them).
        FlushConflictEdits?.Invoke();
        if (LeaveAsks && !string.Equals(Editor?.Path, path, StringComparison.Ordinal))
        {
            LeaveThen(() => OpenEditorFor(path));
            return;
        }

        FileTarget target = OpenFile is { Wip: not null } open && string.Equals(open.File.Path, path, StringComparison.Ordinal)
            ? open
            : WipFileTarget(path);
        BeginEditing(target);
        // The edited file stays the editor's (SelectFile keeps it) and opens with the editor showing.
        if (!Equals(OpenFile, target))
            SelectFile(target);
    }

    /// <summary>A diff tab over the kept text (showDiff): the editor stays, the diff is read again by the view.</summary>
    internal void ShowDiffUnderEditor()
    {
        if (Editor is not { ShowsEditor: true } editor)
            return;
        Editor = editor with { ShowsEditor = false };
        EditorChanged?.Invoke();
    }

    /// <summary><paramref name="view"/> holds load <paramref name="loadId"/>'s text: Save, the dirty compare and Copy
    /// Text read it there. UI thread.</summary>
    internal void AttachEditorView(FileEditorView view, int loadId)
    {
        _editorView = view;
        _editorViewLoad = loadId;
    }

    /// <summary><paramref name="view"/> is released: its text is read no more. UI thread.</summary>
    internal void DetachEditorView(FileEditorView view)
    {
        if (ReferenceEquals(_editorView, view))
            _editorView = null;
    }

    /// <summary>A user edit of the text (editorDidChange): unsaved at once (the Edit tab's dot, Save), compared with
    /// the base 300 ms after edits stop. UI thread.</summary>
    internal void MarkEditorEdited()
    {
        if (Editor is not { Content: EditorContent.Text } editor)
            return;
        _editorEdits++;
        RestartDirtyCheck();
        if (editor.Dirty)
            return;
        Editor = editor with { Dirty = true };
        EditorChanged?.Invoke();
    }

    /// <summary>Ctrl+S: saves the editor while its Edit tab shows. UI thread.</summary>
    internal void SaveShownEditor()
    {
        if (Editor is { ShowsEditor: true })
            _ = SaveEditorAsync();
    }

    /// <summary>
    /// Save (the button, Ctrl+S): writes the text if the file is still the base bytes; a change on disk shows the disk
    /// notice instead (Reload / Keep Mine), a deleted file Copy Text / Close. The text, its caret and its undo stay.
    /// False when it did not write: nothing unsaved, a save running, the file deleted on disk, or the write refused or
    /// failed. UI thread; returns there.
    /// </summary>
    internal Task<bool> SaveEditorAsync() => SaveAsync(keepMine: false);

    /// <summary>The notice's Keep Mine: saves the text over the change on disk.</summary>
    internal Task<bool> KeepMineAsync() =>
        Editor is { DiskChange: EditorDiskChange.Modified } ? SaveAsync(keepMine: true) : Task.FromResult(false);

    /// <summary>The notice's Reload: drops the text (unsaved too) and reads the file again, placeholder first.</summary>
    internal void ReloadEditor()
    {
        if (Editor is { Saving: false } editor)
            LoadEditor(WipFileTarget(editor.Path));
    }

    /// <summary>The notice's Copy Text (a file deleted on disk): the editor's text to the clipboard; a busy clipboard
    /// shows a toast.</summary>
    internal void CopyEditorText()
    {
        if (Editor is not { } editor || ViewOf(editor) is not { } view)
            return;
        try
        {
            var data = new DataPackage();
            data.SetText(view.GetLfText());
            Clipboard.SetContent(data);
            Clipboard.Flush();
        }
        catch (Exception)
        {
            // Expected (another app holds the clipboard): a toast, not a crash.log entry.
            WriteFailed?.Invoke(
                new WriteProblem(ToastKind.Warning, "Copy Text", "The clipboard is in use by another app. Try again."));
        }
    }

    /// <summary>The text control did not give load <paramref name="loadId"/>'s bytes back: the file is refused as
    /// <paramref name="kind"/> (the view drops its text).</summary>
    internal void RefuseEditor(int loadId, EditorRefusal kind)
    {
        if (Editor is not { } editor || editor.LoadId != loadId)
            return;
        Editor = editor with { Content = new EditorContent.Refused(kind, EditorMessage(kind)) };
        EditorChanged?.Invoke();
    }

    /// <summary>Asks how to leave the editor's unsaved text (the layout's <see cref="LeaveDialog"/>, by the file's
    /// name); none answers Cancel. UI thread.</summary>
    internal Func<string, Task<LeaveAnswer>>? AskLeave { get; set; }

    /// <summary>The last way out that waited for the leave prompt (<see cref="LeaveThen"/>); the QA probe awaits it. UI
    /// thread.</summary>
    internal Task PendingLeave { get; private set; } = Task.CompletedTask;

    /// <summary>A way out that waited for the leave prompt did not leave (Cancel, a refused or failed save, a prompt or
    /// a save already running): the files cards draw the edited file's row selected again. UI thread.</summary>
    internal event Action? LeaveKept;

    /// <summary>A leave prompt is up, or its Save runs: another way out is dropped. UI thread.</summary>
    private bool _leaving;

    /// <summary>A leave prompt is up, or its Save runs: a way out asked for now is dropped (its <see cref="LeaveKept"/>
    /// comes at once), and the pending one's own outcome comes later. UI thread.</summary>
    internal bool LeavePending => _leaving;

    /// <summary>Leaving the edited file asks first (asksBeforeLeavingConflict): its text is unsaved, or being
    /// saved; or the conflict editor's ticks and edits are unsaved (<see cref="IsConflictDirty"/>, also while a write
    /// of them runs), as the Mac's hasUnsavedEdits (isConflictDirty || isEditorDirty) for closing a tab, a window or a
    /// workspace. <see cref="ConfirmLeaveEditorAsync"/> asks about whichever it is.</summary>
    internal bool LeaveAsks => Editor is { Dirty: true } or { Saving: true } || IsConflictDirty;

    /// <summary>
    /// The leave guard (asksBeforeLeavingConflict, leaveConflictSaving, leaveConflictDiscarding at 52c12c9): true to go
    /// on. No editor, or no unsaved text, goes on at once. Else the prompt asks: Save writes the text and goes on only
    /// once written (refused, the disk notice shows on the Edit tab; failed, a toast; either way it stays); Don't Save
    /// drops the editor and goes on; Cancel stays. A save running, or a prompt already up, stays without asking. The
    /// caller's way out must check again for text typed during the save. Unsaved conflict choices ask the conflict
    /// editor's leave prompt instead (<see cref="ConfirmLeaveConflictAsync"/>). UI thread; returns there.
    /// </summary>
    internal async Task<bool> ConfirmLeaveEditorAsync()
    {
        if (Editor is { Saving: true } || _leaving)
            return false;
        FlushConflictEdits?.Invoke();
        if (IsConflictDirty)
            return await ConfirmLeaveConflictAsync();
        if (Editor is not { Dirty: true } editor)
            return true;
        _leaving = true;
        try
        {
            LeaveAnswer answer = AskLeave is { } ask
                ? await ask(editor.Path[(editor.Path.LastIndexOf('/') + 1)..])
                : LeaveAnswer.Cancel;
            if (_disposed || answer == LeaveAnswer.Cancel)
                return false;
            if (answer == LeaveAnswer.DontSave)
            {
                DropEditor();
                return true;
            }

            // Compared back to the saved text (or dropped) while the prompt was up: nothing to write.
            if (Editor is not { Dirty: true })
                return true;
            if (await SaveEditorAsync())
                return true;
            // The disk notice or the text shows where it can be acted on.
            if (!_disposed && Editor is { ShowsEditor: false } kept)
            {
                Editor = kept with { ShowsEditor = true };
                EditorChanged?.Invoke();
            }

            return false;
        }
        finally
        {
            _leaving = false;
        }
    }

    /// <summary>A way out of the edited file with unsaved text: <paramref name="go"/> runs once the leave guard says go
    /// on (it asks again when text was typed during the save), else <see cref="LeaveKept"/>. UI thread.</summary>
    private void LeaveThen(Action go) => PendingLeave = LeaveThenAsync(go);

    private async Task LeaveThenAsync(Action go)
    {
        try
        {
            bool leave = await ConfirmLeaveEditorAsync();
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
            CrashLog.Recovered("RepoTabSession.LeaveThen (stayed)", error);
        }
    }

    /// <summary>Drops the editor with its text and its read (leaving the file). UI thread.</summary>
    internal void DropEditor()
    {
        StopEditorRead();
        _dirtyCheck?.Stop();
        _editorChecks++;
        if (Editor is null)
            return;
        Editor = null;
        EditorChanged?.Invoke();
    }

    /// <summary>
    /// The working tree file at <paramref name="path"/> as its WIP row stands for it (wipFileTarget): untracked,
    /// conflicted, its unstaged row, else its staged row; a clean tracked file is a modified one on the unstaged side
    /// (its diff says there are no changes).
    /// </summary>
    internal FileTarget WipFileTarget(string path)
    {
        StatusEntry? entry = EntryOf(path);
        return entry switch
        {
            { Kind: StatusEntryKind.Untracked } =>
                new FileTarget("", new FileChange(FileChangeKind.Untracked, path), null, DiffSide.Untracked),
            { Kind: StatusEntryKind.Unmerged } => new FileTarget(
                "", new FileChange(FileChangeKind.Conflicted, path, IsSubmodule: entry.IsSubmodule), null, DiffSide.Unstaged),
            { IsUnstaged: true } => new FileTarget(
                "", FileChange.FromLetter((char)entry.Worktree, path, isSubmodule: entry.IsSubmodule), null, DiffSide.Unstaged),
            not null => new FileTarget(
                "", FileChange.FromLetter((char)entry.Index, path, entry.OriginalPath, entry.IsSubmodule), null, DiffSide.Staged),
            null => new FileTarget("", new FileChange(FileChangeKind.Modified, path), null, DiffSide.Unstaged),
        };
    }

    /// <summary>The notice text of <paramref name="kind"/> (FileEditorView.message at 52c12c9, the Windows gate's own
    /// after it); <paramref name="size"/> for a too large file, <paramref name="code"/> (an HResult) for an unreadable
    /// one. Raw: the view sanitizes it.</summary>
    internal static string EditorMessage(EditorRefusal kind, long size = 0, int code = 0) => kind switch
    {
        EditorRefusal.UnsafePath => "Histq can't edit a file at this path.",
        EditorRefusal.Missing => "This file is not in the working tree.",
        EditorRefusal.Symlink => "This file is a symbolic link. Histq does not edit through links.",
        EditorRefusal.NotRegular => "This is not a regular file.",
        EditorRefusal.TooLarge => "This file is " + FileListView.FormatSize(size) + ", over the "
            + FileListView.FormatLimit(FileSizeLimit) + " Histq edits.",
        EditorRefusal.Binary => "Histq does not edit binary files.",
        EditorRefusal.NotUtf8 => "This file is not UTF-8 text. Histq edits UTF-8 files only.",
        EditorRefusal.Unreadable => "Histq could not read this file: " + ErrorText(code) + ".",
        EditorRefusal.Image => "Histq does not edit images.",
        EditorRefusal.Conflicted => "This file has conflicts. Histq does not edit a conflicted file.",
        EditorRefusal.NotWorkingTree => "Histq edits working tree files only.",
        _ => MixedEndingsMessage,
    };

    /// <summary>Why <paramref name="target"/> can't open in the editor; null when it can.</summary>
    private EditorRefusal? WhyNotEditable(FileTarget target)
    {
        FileChange file = target.File;
        if (target.Wip is null)
            return EditorRefusal.NotWorkingTree;
        StatusEntry? entry = EntryOf(file.Path);
        if (file.Kind == FileChangeKind.Conflicted || entry?.Kind == StatusEntryKind.Unmerged)
            return EditorRefusal.Conflicted;
        if (file.Kind == FileChangeKind.Deleted || entry?.Worktree == StatusEntryChange.Deleted)
            return EditorRefusal.Missing;
        if (file.IsSubmodule || entry?.IsSubmodule == true || file.Path.EndsWith('/'))
            return EditorRefusal.NotRegular;
        return ImageSniff.IsImagePath(file.Path) ? EditorRefusal.Image : null;
    }

    private StatusEntry? EntryOf(string path) =>
        ShownStatus?.Entries.FirstOrDefault(entry => string.Equals(entry.Path, path, StringComparison.Ordinal));

    /// <summary>beginEditing: the edited file's kept text shows again (a refusal is read again); any other file drops
    /// the editor and makes a new one, its placeholder now and its read off the UI thread (or its refusal now).</summary>
    private void BeginEditing(FileTarget target)
    {
        string path = target.File.Path;
        if (Editor is { } editor && string.Equals(editor.Path, path, StringComparison.Ordinal))
        {
            if (editor.Content is EditorContent.Refused)
            {
                LoadEditor(target);
            }
            else if (!editor.ShowsEditor)
            {
                Editor = editor with { ShowsEditor = true };
                EditorChanged?.Invoke();
            }

            return;
        }

        DropEditor();
        LoadEditor(target);
    }

    /// <summary>A new load of <paramref name="target"/>'s editor (<see cref="FileEditor.LoadId"/> + 1, the Edit tab
    /// showing): its refusal now, or the placeholder now and the read off the UI thread, taken only while it is the
    /// editor's current load.</summary>
    private void LoadEditor(FileTarget target)
    {
        StopEditorRead();
        string path = target.File.Path;
        int loadId = ++_editorLoads;
        if (WhyNotEditable(target) is { } refusal)
        {
            Editor = new FileEditor(path, new EditorContent.Refused(refusal, EditorMessage(refusal)), loadId);
            EditorChanged?.Invoke();
            return;
        }

        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
        _editorRead = cancel;
        // Taken here: a quick reopen disposes the source before the read below may start.
        CancellationToken ct = cancel.Token;
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        string root = WorktreeRoot;
        Editor = new FileEditor(path, new EditorContent.Loading(), loadId);
        EditorChanged?.Invoke();
        _ = Task.Run(() =>
        {
            if (ct.IsCancellationRequested)
                return;
            EditorContent content = ReadEditable(root, path);
            if (ct.IsCancellationRequested)
                return;
            dispatcher?.TryEnqueue(() =>
            {
                if (_disposed || Editor is not { } editor || editor.LoadId != loadId)
                    return;
                try
                {
                    Editor = editor with { Content = content };
                    EditorChanged?.Invoke();
                }
                catch (Exception error)
                {
                    // A dispatcher callback that throws ends the app; the editor keeps what it shows.
                    CrashLog.Recovered("RepoTabSession.LoadEditor (text not shown)", error);
                }
            });
        }, CancellationToken.None);
    }

    /// <summary>Reads <paramref name="path"/> for editing (readEditableFile): its bytes and text, or why it can't be
    /// edited; a file whose line breaks the RichEditBox would not give back is refused too. Any thread.</summary>
    private static EditorContent ReadEditable(string root, string path)
    {
        try
        {
            (byte[] data, EditableText text) = EditableFile.Read(root, path, FileSizeLimit);
            return EditableText.EndingsKeepable(data)
                ? new EditorContent.Text(data, text)
                : new EditorContent.Refused(EditorRefusal.MixedEndings, MixedEndingsMessage);
        }
        catch (EditableFileRefusal refusal)
        {
            EditorRefusal kind = refusal.Kind switch
            {
                EditableFileRefusalKind.UnsafePath => EditorRefusal.UnsafePath,
                EditableFileRefusalKind.Missing => EditorRefusal.Missing,
                EditableFileRefusalKind.Symlink => EditorRefusal.Symlink,
                EditableFileRefusalKind.NotRegular => EditorRefusal.NotRegular,
                EditableFileRefusalKind.TooLarge => EditorRefusal.TooLarge,
                EditableFileRefusalKind.Binary => EditorRefusal.Binary,
                EditableFileRefusalKind.NotUtf8 => EditorRefusal.NotUtf8,
                _ => EditorRefusal.Unreadable,
            };
            return new EditorContent.Refused(kind, EditorMessage(kind, refusal.Size, refusal.Code));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.ReadEditable (file not read)", error);
            return new EditorContent.Refused(EditorRefusal.Unreadable, EditorMessage(EditorRefusal.Unreadable, code: error.HResult));
        }
    }

    /// <summary>The view of <paramref name="editor"/>'s load; null when none holds it.</summary>
    private FileEditorView? ViewOf(FileEditor editor) =>
        _editorView is { } view && _editorViewLoad == editor.LoadId ? view : null;

    private void RestartDirtyCheck()
    {
        if (_dirtyCheck is null)
        {
            _dirtyCheck = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _dirtyCheck.Interval = DirtyCheckDelay;
            _dirtyCheck.IsRepeating = false;
            _dirtyCheck.Tick += (_, _) => _ = RecheckEditorDirtyAsync();
        }

        _dirtyCheck.Stop();
        _dirtyCheck.Start();
    }

    /// <summary>recheckEditorDirty: clears <see cref="FileEditor.Dirty"/> when the text, read now, encodes to the base
    /// (encoded and compared off the UI thread); counts only if no edit, load or save came meanwhile. Skipped while an
    /// input method composes (the text stays unsaved).</summary>
    private async Task RecheckEditorDirtyAsync()
    {
        try
        {
            if (_disposed || Editor is not { Dirty: true, Saving: false, Content: EditorContent.Text text } editor
                || ViewOf(editor) is not { IsComposing: false } view)
            {
                return;
            }

            view.FlushEdits();
            string lf = view.CurrentText;
            int edits = _editorEdits, loadId = editor.LoadId;
            byte[] @base = text.Data;
            EditableText codec = text.Codec;
            bool saved = await Task.Run(() => codec.Encode(lf).AsSpan().SequenceEqual(@base));
            if (!saved || _disposed || edits != _editorEdits
                || Editor is not { Dirty: true, Saving: false, Content: EditorContent.Text now } current
                || current.LoadId != loadId || !ReferenceEquals(now.Data, @base))
            {
                return;
            }

            Editor = current with { Dirty = false };
            EditorChanged?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.RecheckEditorDirty (kept unsaved)", error);
        }
    }

    /// <summary>startEditorSave: the text read now, written off the UI thread with the base (none for Keep Mine); its
    /// end applies only to the same load.</summary>
    private async Task<bool> SaveAsync(bool keepMine)
    {
        if (_disposed || Editor is not { Saving: false, Content: EditorContent.Text text } editor
            || !(editor.Dirty || keepMine) || editor.DiskChange == EditorDiskChange.Deleted
            || ViewOf(editor) is not { } view)
        {
            return false;
        }

        string lf = view.GetLfText();
        string path = editor.Path, root = WorktreeRoot;
        int loadId = editor.LoadId, edits = _editorEdits;
        byte[]? @base = keepMine ? null : text.Data;
        EditableText codec = text.Codec;
        // A disk check in flight compares with the old base.
        _editorChecks++;
        Editor = editor with { Saving = true };
        EditorChanged?.Invoke();
        RunningOperation running = BeginRunning("Saving " + path[(path.LastIndexOf('/') + 1)..]);
        try
        {
            byte[]? written = null;
            EditableText? savedCodec = null;
            EditorDiskChange? change = null;
            string? failure = null;
            try
            {
                // The codec of the bytes written too: the base and its text stay one load (a new view of it reads
                // back).
                (written, savedCodec) = await Task.Run(() =>
                {
                    byte[] data = WriteEditedFile(root, path, lf, codec, @base);
                    return (data, EditableText.Decode(data));
                });
            }
            catch (EditableFileRefusal refusal) when (refusal.Kind == EditableFileRefusalKind.Modified)
            {
                change = EditorDiskChange.Modified;
            }
            catch (EditableFileRefusal refusal) when (refusal.Kind == EditableFileRefusalKind.Deleted)
            {
                change = EditorDiskChange.Deleted;
            }
            catch (EditableFileRefusal refusal)
            {
                failure = SaveMessage(refusal);
            }
            catch (OperationCanceledException)
            {
                // The tab closed before the write ran: nothing was written.
            }
            catch (Exception error)
            {
                // Whole (redacted): the toast shows its first lines and copies it all.
                failure = WriteText(error);
            }

            if (_disposed)
                return written is not null;
            try
            {
                _editorChecks++;
                if (Editor is { Content: EditorContent.Text now } current && current.LoadId == loadId)
                {
                    // Typed during the write: still unsaved (compared again once typing pauses).
                    bool dirty = written is not null ? _editorEdits != edits : current.Dirty;
                    Editor = written is not null
                        ? current with
                        {
                            Saving = false, Dirty = dirty, DiskChange = null,
                            Content = new EditorContent.Text(written, savedCodec ?? now.Codec),
                        }
                        : current with { Saving = false, DiskChange = change ?? current.DiskChange };
                    if (written is not null && dirty)
                        RestartDirtyCheck();
                    EditorChanged?.Invoke();
                }

                if (failure is not null)
                {
                    WriteFailed?.Invoke(new WriteProblem(ToastKind.Failure,
                        "Save " + DisplayText.Sanitize(path[(path.LastIndexOf('/') + 1)..]) + " failed", null,
                        failure));
                }
            }
            catch (Exception error)
            {
                // A handler that throws must not leave the task faulted unobserved; the editor keeps what it shows.
                CrashLog.Recovered("RepoTabSession.SaveEditor (end not shown)", error);
            }

            return written is not null;
        }
        finally
        {
            EndRunning(running);
        }
    }

    /// <summary>
    /// The save's write (writeEditedFile), off the UI thread: <see cref="EditableFile.Write"/> between the watcher's
    /// own-change marks, then (also after a failure) the refresh the watcher leaves to the caller, held while hidden.
    /// A cancelled session writes nothing.
    /// </summary>
    private byte[] WriteEditedFile(string root, string path, string text, EditableText codec, byte[]? @base)
    {
        _cancel.Token.ThrowIfCancellationRequested();
        RepoWatcher? watcher;
        lock (_gate)
            watcher = _watcher;
        watcher?.BeginOwnChange();
        try
        {
            return EditableFile.Write(root, path, text, codec, @base);
        }
        finally
        {
            watcher?.EndOwnChange();
            Request(load: true, worktrees: true, status: true, holdWhileHidden: true);
        }
    }

    /// <summary>A refused save's toast text (not a disk change), capped and sanitized.</summary>
    private static string SaveMessage(EditableFileRefusal refusal) => CappedLines(refusal.Kind switch
    {
        EditableFileRefusalKind.UnsafePath => "Histq can't save a file at this path.",
        EditableFileRefusalKind.Symlink => "This file is now a symbolic link. Histq does not save through links.",
        EditableFileRefusalKind.NotRegular => "This is no longer a regular file.",
        EditableFileRefusalKind.Binary =>
            "The text has a NUL character near its start, so the file would read as binary. It was not saved.",
        // ERROR_UNABLE_TO_MOVE_REPLACEMENT and its _2: the words of Windows would say that the old file is still there.
        EditableFileRefusalKind.Unreadable when (uint)refusal.Code is 0x80070498 or 0x80070499 =>
            "Windows stopped halfway through the save. The new text is in a .tmp file in the same folder, and still in the editor.",
        _ => "Histq could not save this file: " + ErrorText(refusal.Code) + ".",
    });

    /// <summary>Status reads applied on the UI thread (statusReads), a changed status or not. UI thread.</summary>
    internal int StatusReads { get; private set; }

    /// <summary>A status read was applied (its data shown, or the same entries read again): counted, then the open
    /// editor's file is checked on disk (checkEditorDisk). UI thread.</summary>
    private void NoteStatusRead()
    {
        StatusReads++;
        CheckEditorDisk();
    }

    /// <summary><see cref="NoteStatusRead"/> on the UI thread, for a status read that handed out nothing, and the
    /// submodules read again (<see cref="LoadSubmodules"/>): a submodule's checkout can move with the same status
    /// entries, and the Mac reads them with every status refresh. Any thread.</summary>
    private void EnqueueStatusRead()
    {
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        dispatcher?.TryEnqueue(() =>
        {
            if (_disposed)
                return;
            try
            {
                LoadSubmodules();
                NoteStatusRead();
            }
            catch (Exception error)
            {
                // A dispatcher callback that throws ends the app; the editor keeps what it shows.
                CrashLog.Recovered("RepoTabSession.NoteStatusRead (disk not checked)", error);
            }
        });
    }

    /// <summary>
    /// checkEditorDisk, after each status read: the open text's file read again off the UI thread
    /// (<see cref="ReadEditable"/>) and compared with the base on the UI thread (<see cref="NoteDiskRead"/>). Skipped
    /// while the editor saves or has no text.
    /// </summary>
    private void CheckEditorDisk()
    {
        if (Editor is not { Saving: false, Content: EditorContent.Text text } editor)
            return;
        int check = ++_editorChecks, edits = _editorEdits, loadId = editor.LoadId;
        string path = editor.Path, root = WorktreeRoot;
        byte[] @base = text.Data;
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        _ = Task.Run(() =>
        {
            EditorContent read = ReadEditable(root, path);
            dispatcher?.TryEnqueue(() => NoteDiskRead(read, check, edits, loadId, @base));
        }, CancellationToken.None);
    }

    /// <summary>
    /// noteDiskRead: dropped when a newer check or a save came, or the editor loaded or left since. The base's bytes
    /// clear the notice; a missing file marks it deleted; other bytes (or a refusal) mark an unsaved or edited text
    /// changed, and replace a clean one as a new load (the view keeps its caret).
    /// </summary>
    private void NoteDiskRead(EditorContent read, int check, int edits, int loadId, byte[] @base)
    {
        if (_disposed || check != _editorChecks
            || Editor is not { Saving: false, Content: EditorContent.Text text } editor
            || editor.LoadId != loadId || !ReferenceEquals(text.Data, @base))
        {
            return;
        }

        try
        {
            FileEditor next;
            if (read is EditorContent.Text disk && disk.Data.AsSpan().SequenceEqual(@base))
            {
                if (editor.DiskChange is null)
                    return;
                next = editor with { DiskChange = null };
            }
            else if (read is EditorContent.Refused { Kind: EditorRefusal.Missing })
            {
                if (editor.DiskChange == EditorDiskChange.Deleted)
                    return;
                next = editor with { DiskChange = EditorDiskChange.Deleted };
            }
            else if (editor.Dirty || edits != _editorEdits)
            {
                if (editor.DiskChange == EditorDiskChange.Modified)
                    return;
                next = editor with { DiskChange = EditorDiskChange.Modified };
            }
            else
            {
                _dirtyCheck?.Stop();
                next = new FileEditor(editor.Path, read, ++_editorLoads, editor.ShowsEditor);
            }

            Editor = next;
            EditorChanged?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.NoteDiskRead (not shown)", error);
        }
    }

    /// <summary>The system's words for HResult <paramref name="code"/> (strerror on the Mac), without a final period; 0 is
    /// an error without a number.</summary>
    private static string ErrorText(int code) =>
        code == 0 ? "an unknown error"
        : Marshal.GetExceptionForHR(code)?.Message.TrimEnd('.', ' ', '\r', '\n') is { Length: > 0 } text
            ? text
            : "error 0x" + code.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);

    private void StopEditorRead()
    {
        if (_editorRead is not { } read)
            return;
        read.Cancel();
        read.Dispose();
        _editorRead = null;
    }
}
