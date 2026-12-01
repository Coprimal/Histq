using System.Diagnostics;
using Histq.App.Diff;
using Histq.App.Shell;
using Histq.Core;

namespace Histq.App.Repo;

/// <summary>The commit box's text, kept on the session while another row is selected (CommitDraft in
/// App/Detail/WIPPanel.swift at fa39b0c). Raw: the fields hold what the boxes hold (a multi-line box's line breaks may be
/// <c>\r</c>; <see cref="RepoTabSession.NormalizeMessage"/> makes them <c>\n</c> before any use).</summary>
internal sealed class CommitDraft
{
    public string Summary { get; set; } = "";

    public string Description { get; set; } = "";

    public bool Amend { get; set; }

    /// <summary>What was typed before Amend filled in HEAD's message; put back when Amend is turned off.</summary>
    public string SavedSummary { get; set; } = "";

    public string SavedDescription { get; set; } = "";

    /// <summary>HEAD's raw message as Amend loaded it into the two fields (normalised); null until it is loaded. An
    /// amend whose fields still read so keeps the message as it is (<c>--no-edit</c>), byte for byte.</summary>
    public string? LoadedSummary { get; set; }

    public string? LoadedDescription { get; set; }

    /// <summary>Nothing typed and Amend off.</summary>
    public bool IsEmpty => Summary.Length == 0 && Description.Length == 0 && !Amend;

    public CommitDraft Copy() => (CommitDraft)MemberwiseClone();
}

/// <summary>What a WIP control's running write does (WIPPanel.Busy at fa39b0c).</summary>
internal enum WriteAction
{
    Stage,
    Unstage,
    Discard,
    StageAll,
    UnstageAll,
    DiscardAll,
    Ignore,
    Commit,
    EditMessage,

    /// <summary>The command bar's Stash (every change) and Pop (the newest stash).</summary>
    Stash,
    Pop,

    /// <summary>A hunk or line apply from a diff (the file's path).</summary>
    Lines,

    /// <summary>A checkout of a branch, a remote branch's tracking branch or a commit: the branch capsule shows it
    /// running (ActionBarAction.checkout at 52c12c9).</summary>
    Checkout,
}

/// <summary>A control whose write runs: a row's action (its root-relative path) or a card's (no path).</summary>
internal readonly record struct WriteKey(WriteAction Action, string Path = "");

/// <summary>A file drawn in Staged (<paramref name="ToStaged"/>) or back in Unstaged while write
/// <paramref name="Write"/> runs, as it was clicked (WIPPanel.Move at fa39b0c).</summary>
internal sealed record WipMove(FileChange File, bool ToStaged, int Write);

/// <summary>
/// The tab's writes (ported from RepoSession.perform and the WIP panel's run in App/Repo/RepoSession.swift and
/// App/Detail/WIPPanel.swift at fa39b0c): one <see cref="GitOperations"/> per tab, on the session's runner (its write
/// lane), with the write environment (<c>GitInvocation.Environment(null, base, Access.Write)</c>: the user's own
/// identity and signing until profiles come) and the worktree's undo journal (<c>Root\undo\&lt;stateKey&gt;.json</c>).
/// <para>
/// Every write runs through the operation runner (<see cref="RunAsync{T}"/>, RepoTabSession.Ops.cs) off the UI thread
/// between the watcher's own-change marks (so its own file changes never trigger a
/// second refresh), then asks for the session's refresh of the status and the refs through <see cref="Request"/>,
/// held while the tab is hidden (#25), also when it failed (it may have done part of its work). A failure shows as one
/// toast (<see cref="WriteFailed"/>: the Mac's hint for the known cases, then git's stderr capped at
/// <see cref="FailureLines"/> lines of <see cref="FailureLineLength"/> characters, the rest counted, #1; a clear sentence
/// for another git's index.lock, which Histq never deletes, and for a path below a link). The entry points are called on the
/// UI thread and return whether the write succeeded; while one runs its controls are busy
/// (<see cref="IsBusy"/>) and the files it moves are drawn in their new card (<see cref="Moves"/>) from the click's
/// frame until a refresh that read the result has been handed out. Every message goes through
/// <see cref="NormalizeMessage"/> before it reaches git. A write still waiting in the lane when the tab closes is
/// cancelled (the session's token); one that runs is never cancelled or killed.
/// </para>
/// </summary>
internal sealed partial class RepoTabSession
{
    /// <summary>The tab's operations, made at the first write once the worktree's top folder is known (under _gate).</summary>
    private GitOperations? _operations;

    // UI thread: the busy controls (a count each: two writes may share one), the moved files by path, the serial each
    // ended move write's refresh needs, the move writes' numbers.
    private readonly Dictionary<WriteKey, int> _busy = [];
    private readonly Dictionary<string, WipMove> _moves = new(StringComparer.Ordinal);
    private readonly Dictionary<int, int> _moveRefresh = [];
    private int _moveWrites;

    /// <summary>The pause before a failed stash write's refresh is asked again.</summary>
    private static readonly TimeSpan StashRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>The longest pause between stash refresh retries: the pause doubles from <see cref="StashRetryDelay"/>
    /// while git keeps failing.</summary>
    private static readonly TimeSpan StashRetryCap = TimeSpan.FromSeconds(30);

    /// <summary>The pause before the next stash refresh retry; back to <see cref="StashRetryDelay"/> once a stash write
    /// is released. UI thread.</summary>
    private TimeSpan _stashRetryPause = StashRetryDelay;

    /// <summary>UI thread: a stash write's refresh is waiting to be asked again (<see cref="RetryStashRefreshAsync"/>).</summary>
    private bool _stashRetrying;

    /// <summary>The commit box's draft for this repo (kept while another row is selected). UI thread.</summary>
    internal CommitDraft Draft { get; set; } = new();

    /// <summary>A write started or ended, or its moves were released: the WIP panel draws its cards again, in the same
    /// call. UI thread.</summary>
    internal event Action? WritesChanged;

    /// <summary>A write failed, or went through with a warning (changes kept in a stash, an apply that cannot be undone):
    /// its title ("Stage", "Commit") and what happened, capped and sanitized; a warning toast. UI thread.</summary>
    internal event Action<string, string>? WriteFailed;

    /// <summary>The files drawn in another card than the status lists them, by path. UI thread.</summary>
    internal IReadOnlyDictionary<string, WipMove> Moves => _moves;

    /// <summary>The control <paramref name="key"/> has a write running. UI thread.</summary>
    internal bool IsBusy(WriteKey key) => _busy.ContainsKey(key);

    /// <summary><paramref name="text"/> with every <c>\r\n</c> and lone <c>\r</c> made <c>\n</c>: a multi-line WinUI
    /// TextBox stores its line breaks as <c>\r</c>. The one helper every message and every compare of one goes
    /// through.</summary>
    internal static string NormalizeMessage(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    // Entry points (UI thread).

    /// <summary>Stages <paramref name="paths"/>; <paramref name="moving"/> are drawn in Staged at once.</summary>
    internal Task<bool> StageAsync(
        IReadOnlyList<string> paths, IReadOnlyList<FileChange>? moving = null, IReadOnlyList<WriteKey>? busy = null) =>
        WriteAsync("Stage", busy ?? Keys(WriteAction.Stage, paths), ops => ops.StageAsync(paths, _cancel.Token), moving, toStaged: true);

    /// <summary>Unstages <paramref name="paths"/> (a rename's old path too); <paramref name="moving"/> are drawn in
    /// Unstaged at once.</summary>
    internal Task<bool> UnstageAsync(
        IReadOnlyList<string> paths, IReadOnlyList<FileChange>? moving = null, IReadOnlyList<WriteKey>? busy = null) =>
        WriteAsync("Unstage", busy ?? Keys(WriteAction.Unstage, paths), ops => ops.UnstageAsync(paths, _cancel.Token), moving,
            toStaged: false);

    internal Task<bool> StageAllAsync(IReadOnlyList<FileChange>? moving = null) =>
        WriteAsync("Stage", [new WriteKey(WriteAction.StageAll)], ops => ops.StageAllAsync(_cancel.Token), moving, toStaged: true);

    internal Task<bool> UnstageAllAsync(IReadOnlyList<FileChange>? moving = null) =>
        WriteAsync("Unstage", [new WriteKey(WriteAction.UnstageAll)], ops => ops.UnstageAllAsync(_cancel.Token), moving,
            toStaged: false);

    /// <summary>Discards the unstaged changes of the tracked <paramref name="paths"/> (the caller confirmed).</summary>
    internal Task<bool> DiscardAsync(IReadOnlyList<string> paths, IReadOnlyList<WriteKey>? busy = null) =>
        WriteAsync("Discard changes", busy ?? Keys(WriteAction.Discard, paths), ops => ops.DiscardAsync(paths, _cancel.Token));

    /// <summary>Deletes the untracked <paramref name="paths"/> (the caller confirmed).</summary>
    internal Task<bool> RemoveUntrackedAsync(IReadOnlyList<string> paths, IReadOnlyList<WriteKey>? busy = null) =>
        WriteAsync("Discard changes", busy ?? Keys(WriteAction.Discard, paths), ops => ops.RemoveUntrackedAsync(paths, _cancel.Token));

    /// <summary>Discard All Changes: index and tracked files back to HEAD, untracked files deleted (the caller
    /// confirmed).</summary>
    internal Task<bool> DiscardAllAsync() =>
        WriteAsync("Discard all changes", [new WriteKey(WriteAction.DiscardAll)],
            ops => ops.DiscardAllAsync(includingUntracked: true, _cancel.Token));

    /// <summary>Adds <paramref name="pattern"/> as a line of <c>.gitignore</c>, or of <c>info/exclude</c> when
    /// <paramref name="exclude"/>; <paramref name="title"/> names it in a failure's toast.</summary>
    internal Task<bool> IgnoreAsync(string pattern, bool exclude, string? title = null) =>
        WriteAsync(title ?? (exclude ? "Exclude Locally" : "Ignore"), [new WriteKey(WriteAction.Ignore)],
            ops => ops.IgnoreAsync(
                pattern, exclude ? GitOperations.IgnoreFile.InfoExclude : GitOperations.IgnoreFile.Gitignore,
                _cancel.Token));

    /// <summary>Commits the index with <paramref name="message"/> (normalised). A stopped pull's changes that git kept
    /// in a stash meanwhile are a warning: the commit is made.</summary>
    internal Task<bool> CommitAsync(string message)
    {
        string text = NormalizeMessage(message);
        // A success toast, as on the Mac (WIPPanel.swift commit at 52c12c9).
        return WriteAsync("Commit", [new WriteKey(WriteAction.Commit)], ops => ops.CommitAsync(text, ct: _cancel.Token),
            autostashIsDone: true, showsSuccess: true);
    }

    /// <summary>Amends HEAD with the index and <paramref name="message"/> (normalised); null keeps HEAD's message as it
    /// is (<c>--no-edit</c>).</summary>
    internal Task<bool> AmendAsync(string? message)
    {
        string? text = message is null ? null : NormalizeMessage(message);
        return WriteAsync("Amend", [new WriteKey(WriteAction.Commit)], ops => ops.AmendAsync(text, ct: _cancel.Token),
            showsSuccess: true);
    }

    /// <summary>Replaces HEAD's message with <paramref name="message"/> (normalised), keeping its tree, parents,
    /// author and the index (commit-tree + update-ref, which refuses when HEAD moved since it was read). With
    /// <paramref name="commit"/> (the commit the editor showed) a HEAD that is another commit by then is refused before
    /// git writes, as is a merge, rebase, cherry-pick, revert or patch apply in progress (the Mac hides Edit then).</summary>
    internal Task<bool> EditHeadMessageAsync(string message, string? commit = null)
    {
        string text = NormalizeMessage(message);
        // A success toast, as on the Mac (CommitDetailPanel.swift save at 52c12c9).
        return WriteAsync("Edit Message", [new WriteKey(WriteAction.EditMessage)], async ops =>
        {
            if (await RepoState.ReadOperationAsync(ops.Runner, ops.Cwd, ops.Env, _cancel.Token).ConfigureAwait(false)
                != RepoState.Operation.None)
            {
                throw new UndoError(UndoErrorKind.OperationInProgress);
            }

            string head = await HeadAsync(ops.Cwd, _cancel.Token).ConfigureAwait(false)
                ?? throw new GitOperationError(GitOperationErrorKind.Unsupported, "editing the message of an unborn branch");
            if (commit is not null && !string.Equals(head, commit, StringComparison.Ordinal))
                throw new GitOperationError(GitOperationErrorKind.Unsupported, "editing a commit that is no longer HEAD");
            await ops.EditHeadMessageAsync(head, text, ct: _cancel.Token).ConfigureAwait(false);
        }, showsSuccess: true);
    }

    /// <summary>A merge, rebase, cherry-pick, revert or patch apply is in progress in the worktree (one
    /// <c>rev-parse</c> with the read environment, off the UI thread): HEAD's message is not edited then. Throws
    /// <see cref="GitError"/> when git fails and <see cref="OperationCanceledException"/> when the session is disposed.
    /// Any thread; only after the first rows.</summary>
    internal async Task<bool> OperationInProgressAsync(CancellationToken ct = default)
    {
        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        string root = WorktreeRoot;
        Dictionary<string, string> env = await ReadEnvironmentAsync(root, linked.Token).ConfigureAwait(false);
        return await RepoState.ReadOperationAsync(runner, root, env, linked.Token).ConfigureAwait(false)
            != RepoState.Operation.None;
    }

    /// <summary>
    /// Stages, unstages, discards or reverts <paramref name="lines"/> of <paramref name="file"/> (RepoSession.apply at
    /// fa39b0c: the diff a table shows, so the patch matches what the user selected) with <see cref="PatchBuilder"/>,
    /// through the write path (the lane, the own-change marks, the refresh, a failure's toast, the file's
    /// <see cref="WriteAction.Lines"/> busy); not journaled, as on the Mac. The caller asked first for a discard or a
    /// revert, and reads the open diff again afterwards (its status entry may not change). A file below a link is refused
    /// before git runs (<see cref="PatchBuilder.ApplyInsideAsync"/>). A patch that cannot be built writes nothing and
    /// returns false, as on the Mac (logged, no toast).
    /// </summary>
    internal Task<bool> ApplyLinesAsync(PatchBuilder.Action action, FileDiff file, IReadOnlyCollection<DiffLineID> lines)
    {
        byte[] patch;
        try
        {
            patch = PatchBuilder.Patch(file, lines, action);
        }
        catch (PatchBuilder.BuildError error)
        {
            Debug.WriteLine($"RepoTabSession: no patch for {file.Path}: {error.Message}");
            return Task.FromResult(false);
        }

        int count = DiffHunkActions.ChangedCount(file, lines);
        string name = file.Path[(file.Path.LastIndexOf('/') + 1)..];
        string title = DiffHunkActions.Verb(action) + " " + DiffHunkActions.LineCount(count, lower: true)
            + " of " + DisplayText.Sanitize(name);
        return WriteAsync(title, [new WriteKey(WriteAction.Lines, file.Path)], ops =>
            PatchBuilder.ApplyInsideAsync(file, patch, action, ops.Runner, ops.Cwd, ops.Env, _cancel.Token));
    }

    /// <summary>
    /// HEAD's message as git stores it (<c>git log -1 --format=%B</c>: raw, never sanitized), read with the read
    /// environment off the UI thread; empty on an unborn branch. Throws <see cref="GitError"/> when git fails and
    /// <see cref="OperationCanceledException"/> when the session is disposed. Any thread; only after the first rows.
    /// </summary>
    internal async Task<string> LastMessageAsync(CancellationToken ct = default)
    {
        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        string root = WorktreeRoot;
        if (await HeadAsync(root, token).ConfigureAwait(false) is not { } head)
            return "";
        Dictionary<string, string> env = await ReadEnvironmentAsync(root, token).ConfigureAwait(false);
        GitResult result = await runner.RunAsync(
            ["log", "-1", "--no-show-signature", "--format=%B", "--end-of-options", head, "--"], root, env, ct: token)
            .ConfigureAwait(false);
        return result.Text;
    }

    /// <summary>A failed write's message (RepoSession.writeMessage at fa39b0c, with the Windows cases), capped and
    /// sanitized line by line.</summary>
    internal static string WriteMessage(Exception error) => CappedLines(WriteText(error));

    /// <summary><see cref="WriteMessage"/> raw: the runner's failure toast caps and sanitizes it with its hint
    /// (<see cref="FailureDetail"/>).</summary>
    private static string WriteText(Exception error) =>
        error switch
        {
            GitError { Kind: GitErrorKind.IndexLock } =>
                "Another git process is using this repository: its index.lock file exists. Wait for it to finish, then "
                + "try again. Histq never deletes the lock; if no git is running, remove .git/index.lock yourself.",
            GitError git => string.IsNullOrWhiteSpace(git.StderrTail) ? "git failed." : git.StderrTail,
            GitOperationError or UndoError or GitExecutableError => error.Message,
            InvalidOperationException => "Histq is still reading this repository. Try again in a moment.",
            _ => UnexpectedWrite(error),
        };

    private static string UnexpectedWrite(Exception error)
    {
        CrashLog.Recovered("RepoTabSession write (failed)", error);
        return error.Message;
    }

    private static List<WriteKey> Keys(WriteAction action, IReadOnlyList<string> paths) =>
        [.. paths.Select(path => new WriteKey(action, path))];

    /// <summary>
    /// Runs <paramref name="write"/> through the operation runner (<see cref="RunAsync(RepoOperation, Func{GitOperations, Task})"/>)
    /// with <paramref name="busy"/> busy and <paramref name="moving"/> drawn in Staged (<paramref name="toStaged"/>) or
    /// Unstaged from now; a failure raises <see cref="WriteFailed"/>, a success with <paramref name="showsSuccess"/> a
    /// success toast. UI thread; returns there.
    /// </summary>
    private Task<bool> WriteAsync(
        string title, IReadOnlyList<WriteKey> busy, Func<GitOperations, Task> write,
        IReadOnlyList<FileChange>? moving = null, bool toStaged = false, bool autostashIsDone = false,
        bool showsSuccess = false) =>
        RunAsync(
            new RepoOperation(title)
            {
                Busy = busy,
                Moving = moving,
                ToStaged = toStaged,
                AutostashIsDone = autostashIsDone,
                ShowsSuccess = showsSuccess,
            },
            (ops, _) => write(ops));

    /// <summary>
    /// The tab's operations: the runner's lane, the write environment, the worktree's top folder (git's status paths
    /// are relative to it) and its undo journal (none without a state folder, or when its key cannot be read). Kept
    /// once the top folder is known; until then (the watcher not set up yet) made for this write in the tab's folder.
    /// Off the UI thread (the journal's key reads the disk).
    /// </summary>
    private GitOperations Operations()
    {
        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        IReadOnlyDictionary<string, string> @base = _base ?? throw new InvalidOperationException("git is not resolved yet");
        lock (_gate)
        {
            if (_operations is { } made)
                return made;
        }

        string? top = _directories?.Worktree;
        string root = top ?? _path;
        UndoJournal? journal = null;
        if (_ownStateDir is { } state)
        {
            try
            {
                journal = new UndoJournal(UndoJournal.FileFor(state, root));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Debug.WriteLine($"RepoTabSession: no undo journal: {error.Message}");
            }
        }

        var operations = new GitOperations(
            runner, root, GitInvocation.Environment(null, @base, GitInvocation.Access.Write), journal);
        if (top is null)
            return operations;
        lock (_gate)
            return _operations ??= operations;
    }

    /// <summary>HEAD's commit (<c>rev-parse --verify</c> with the read environment in <paramref name="root"/>); null
    /// on an unborn branch.</summary>
    private async Task<string?> HeadAsync(string root, CancellationToken ct = default)
    {
        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        Dictionary<string, string> env = await ReadEnvironmentAsync(root, ct).ConfigureAwait(false);
        GitResult result = await runner.RunAsync(
            ["rev-parse", "-q", "--verify", "HEAD^{commit}"], root, env, allowedExitCodes: [0, 1], ct: ct)
            .ConfigureAwait(false);
        string head = result.Text.Trim();
        return result.ExitCode == 0 && GitOperations.IsObjectID(head) ? head : null;
    }

    /// <summary>The move write <paramref name="write"/> ended: its moves wait for a pass that took
    /// <paramref name="serial"/>; when one already ended, a drain releases them (after any data still waiting).</summary>
    private void AwaitRelease(int write, int serial)
    {
        _moveRefresh[write] = serial;
        if (_stashWrites.ContainsKey(write))
            _stashWrites[write] = serial;
        bool queue;
        lock (_gate)
        {
            _releaseWanted = true;
            queue = _doneSerial >= serial && !_drainQueued;
            if (queue)
                _drainQueued = true;
        }

        if (queue)
            Enqueue();
    }

    /// <summary>Drops the moves of the ended writes whose refresh a pass up to <paramref name="done"/> took (read or
    /// failed), and the stash writes whose refresh read the stashes handed out (<see cref="_shownSerial"/>); a stash
    /// write whose refresh's pass ended without that (it failed) stays stale and asks for another refresh. Tells
    /// <see cref="WritesChanged"/>. UI thread (the drain, after the data).</summary>
    private void ReleaseMoves(int done)
    {
        if (_moveRefresh.Count == 0 && _stashWrites.Count == 0)
            return;
        var ended = new HashSet<int>(_moveRefresh.Where(entry => entry.Value <= done).Select(entry => entry.Key));
        foreach (int write in ended)
            _moveRefresh.Remove(write);
        foreach (string path in _moves.Where(entry => ended.Contains(entry.Value.Write)).Select(entry => entry.Key).ToList())
            _moves.Remove(path);
        List<int> fresh = _stashWrites.Where(entry => entry.Value <= _shownSerial).Select(entry => entry.Key).ToList();
        foreach (int write in fresh)
            _stashWrites.Remove(write);
        if (fresh.Count > 0)
            _stashRetryPause = StashRetryDelay;
        if (_stashWrites.Values.Any(serial => serial <= done))
            _ = RetryStashRefreshAsync();
        lock (_gate)
            _releaseWanted = _moveRefresh.Count > 0 || _stashWrites.Count > 0;
        if (ended.Count > 0 || fresh.Count > 0)
            WritesChanged?.Invoke();
    }

    /// <summary>A stash write's refresh failed: after a pause (1 s, doubling up to 30 s while git keeps failing), the
    /// same refresh again; the stale stash writes then wait for its serial. One at a time. UI thread; returns there.</summary>
    private async Task RetryStashRefreshAsync()
    {
        if (_stashRetrying)
            return;
        _stashRetrying = true;
        try
        {
            TimeSpan pause = _stashRetryPause;
            _stashRetryPause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, StashRetryCap.Ticks));
            await Task.Delay(pause);
        }
        finally
        {
            _stashRetrying = false;
        }

        if (_disposed || _stashWrites.Count == 0)
            return;
        int serial = Request(load: true, worktrees: true, status: true, holdWhileHidden: true);
        foreach (int write in _stashWrites.Keys.ToList())
            _stashWrites[write] = Math.Max(_stashWrites[write], serial);
    }
}
