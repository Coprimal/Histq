// The interactive rebase of a repo tab. Ported from RepoSession.swift at d4011a0: firstParentLine,
// rebaseUnavailableReason, squashSelection and rebaseOntoUnavailableReason (5655-5708; the sheet's requests are
// RebaseRequest, InteractiveRebaseView.cs), loadRebaseTodo and buildTodo (5761-5778), startRebase (5781-5784),
// removeRebaseFilesIfDone and removeFolder (5786-5808), the rebase starts' count and generation in perform (6307-6320),
// Write.interactiveRebase's run (6514-6523) and its outcome's toasts in run (6604-6618: a pending auto-stash, an edit
// stop). Deviations: the reasons read the graph's own log (the session keeps none); the toasts wait for the refresh
// read after the write, so a stop is told from the state git is in.
using Histq.App.Graph;
using Histq.App.Rebase;
using Histq.App.Shell;
using Histq.Core;

namespace Histq.App.Repo;

/// <summary>
/// The interactive rebase sheet's session side: why its menu items are off (<see cref="RebaseUnavailableReason"/>,
/// <see cref="SquashSelection"/>, <see cref="RebaseOntoUnavailableReason"/>, read from the graph's log and HEAD's
/// first-parent line), the todo built off the UI thread (<see cref="LoadRebaseTodoAsync"/>) and its run
/// (<see cref="StartRebaseAsync"/>). The todo and message files live in the tab's own rebase folder
/// (<c>Root\rebase\&lt;stateKey&gt;</c>, never in <c>.git</c>): recreated empty for each start while no operation is in
/// progress (a stopped rebase's <c>exec</c> lines read their message files only on Continue), and removed once a state
/// read shows no rebase in progress and no start is under way.
/// </summary>
internal sealed partial class RepoTabSession
{
    /// <summary>Interactive rebases being started (UI thread): their files must stay while one runs (no rebase shows in
    /// the operation state until git has read the todo).</summary>
    private int _rebaseStarts;

    /// <summary>The rebase folder may hold files of a rebase that ended (or of one from before a relaunch): the next
    /// state read without a rebase removes it. UI thread.</summary>
    private bool _rebaseFilesMayExist = true;

    /// <summary>Guards <see cref="_rebaseGeneration"/> and the folder's removal.</summary>
    private readonly Lock _rebaseLock = new();

    /// <summary>Bumped (under <see cref="_rebaseLock"/>) as a rebase starts, before it writes its files: a removal off
    /// the UI thread compares it with the value it saw at its check and removes under the same lock, so a Start in
    /// between never has its todo deleted.</summary>
    private int _rebaseGeneration;

    /// <summary>HEAD's first-parent line in a log the menus asked about, kept per snapshot and HEAD so the questions of
    /// one menu walk it once (the chain holds that snapshot's indices). UI thread.</summary>
    private (RepoSnapshot Snapshot, string Head, FirstParentLine Line)? _firstParentLine;

    /// <summary>The <see cref="FirstParentLine"/> of <paramref name="data"/>'s HEAD walked on past commit
    /// <paramref name="index"/> (only to the first merge with <paramref name="toMerge"/>); null without HEAD's commit.
    /// UI thread.</summary>
    private FirstParentLine? FirstParentLineOf(GraphData data, int index, bool toMerge = false)
    {
        if ((data.Refs ?? ShownRefs)?.Head?.Commit is not { } head)
            return null;
        if (_firstParentLine is not { } cached || !ReferenceEquals(cached.Snapshot, data.Snapshot)
            || !string.Equals(cached.Head, head, StringComparison.Ordinal))
        {
            cached = (data.Snapshot, head, new FirstParentLine(head));
            _firstParentLine = cached;
        }

        cached.Line.Walk(index, data.Snapshot.Commits, data.Snapshot.CommitIndex, toMerge);
        return cached.Line;
    }

    /// <summary>An operation in progress keeps every rebase item off (its reason); null otherwise. UI thread.</summary>
    private string? RebaseOperationReason =>
        OperationState is { IsOperationInProgress: true } ? new UndoError(UndoErrorKind.OperationInProgress).Message : null;

    /// <summary>Why "Interactive Rebase from Here…" (and Edit Message on an older commit) cannot start at
    /// <paramref name="commit"/> in <paramref name="data"/> (its tooltip); null when it can. UI thread.</summary>
    internal string? RebaseUnavailableReason(string commit, GraphData data)
    {
        if (RebaseOperationReason is { } busy)
            return busy;
        FirstParentLine.Place? place = data.Snapshot.CommitIndex.TryGetValue(commit, out int index)
            && index < data.Snapshot.Commits.Count
                ? FirstParentLineOf(data, index)?.PlaceOf(index)
                : null;
        return place switch
        {
            FirstParentLine.Place.LinePlace => null,
            FirstParentLine.Place.PastMergePlace =>
                "A merge lies between this commit and HEAD; an interactive rebase would flatten it.",
            _ => "This commit is not on the current branch.",
        };
    }

    /// <summary>The selected commits "Squash N Commits…" would fold (graph order), with why it cannot when the
    /// selection is not a run of commits on the current branch's first-parent line before its first merge. UI
    /// thread.</summary>
    internal (IReadOnlyList<string> Commits, string? Reason) SquashSelection(
        IReadOnlyList<GraphItem> selection, GraphData data)
    {
        List<string> selected = [.. selection.Where(item => item.Kind == GraphItemKind.Commit).Select(item => item.Id)];
        if (selected.Count < 2)
            return (selected, new RebaseTodoError(RebaseTodoErrorKind.SelectionTooSmall).Message);
        if (RebaseOperationReason is { } busy)
            return (selected, busy);
        RepoSnapshot snapshot = data.Snapshot;
        List<int> indices = [.. selected
            .Select(hash => snapshot.CommitIndex.TryGetValue(hash, out int at) && at < snapshot.Commits.Count ? at : -1)
            .Where(at => at >= 0)];
        FirstParentLine? line = indices.Count > 0 ? FirstParentLineOf(data, indices.Max(), toMerge: true) : null;
        List<int> positions = [.. indices.Select(at => line?.LinePositionOf(at)).OfType<int>()];
        return positions.Count == selected.Count && positions.Max() - positions.Min() + 1 == selected.Count
            ? (selected, null)
            : (selected, new RebaseTodoError(RebaseTodoErrorKind.NonContiguousSelection).Message);
    }

    /// <summary>Why "Interactive Rebase … onto …" cannot start (its tooltip); null when it can. The sheet shows the rest
    /// (nothing to replay, a merge in the range). UI thread.</summary>
    internal string? RebaseOntoUnavailableReason() => RebaseOperationReason;

    /// <summary>Edit Message on an older commit that cannot be reworded: a warning toast with
    /// <paramref name="reason"/> (raw; the toast sanitizes it), as the Mac's editTapped posts it. UI thread.</summary>
    internal void WarnEditMessage(string reason)
    {
        if (!_disposed)
            WriteFailed?.Invoke(Warning("Edit Message", reason));
    }

    /// <summary>
    /// The todo of a rebase sheet, built with the read environment off the UI thread: the commits from a commit to HEAD,
    /// the squash of the selected commits, or the current branch's commits a branch lacks. Throws
    /// <see cref="RebaseTodoError"/> when the commits do not allow it, <see cref="GitError"/> when git fails and
    /// <see cref="OperationCanceledException"/> when <paramref name="ct"/> or the session ends. UI thread; returns there.
    /// </summary>
    internal async Task<RebaseTodo> LoadRebaseTodoAsync(RebaseRequest request, CancellationToken ct)
    {
        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        string root = WorktreeRoot;
        return await Task.Run(async () =>
        {
            Dictionary<string, string> env = await ReadEnvironmentAsync(root, token).ConfigureAwait(false);
            return request switch
            {
                RebaseRequest.FromCommit from =>
                    await RebaseTodo.FromCommitAsync(from.Commit, runner, root, env, token).ConfigureAwait(false),
                RebaseRequest.Squash squash =>
                    await RebaseTodo.SquashAsync(squash.Commits, runner, root, env, token).ConfigureAwait(false),
                RebaseRequest.Onto onto =>
                    await RebaseTodo.OntoAsync(onto.Commit, onto.Name, runner, root, env, token).ConfigureAwait(false),
                _ => throw new ArgumentOutOfRangeException(nameof(request)),
            };
        }, token);
    }

    /// <summary>
    /// The sheet's Start: runs <paramref name="todo"/> as a write titled as its journal entry ("Interactive rebase",
    /// "Squash 3 commits"), with the tab's profile (it writes commits), git's own auto-stash and the submodules
    /// following. Once the refresh read after it is handed out: a stop with the local changes held by git is the pull's
    /// warning ("… stopped", "Changes come back after continue or abort."); a stop at an edit row the Mac's "… stopped"
    /// toast; otherwise the success toast. A conflict is the runner's "… stopped on conflicts" toast, the selection left
    /// as it is (the conflicted rows show in the WIP panel); changes kept in a stash its warning. The rebase folder goes
    /// once no rebase is in progress. UI thread; returns there with the write's result.
    /// </summary>
    internal async Task<OperationResult<GitOperations.RebaseOutcome>> StartRebaseAsync(RebaseTodo todo)
    {
        if (_disposed)
            return default;
        string title = todo.Title;
        _rebaseStarts++;
        _rebaseFilesMayExist = true;
        lock (_rebaseLock)
            _rebaseGeneration++;
        bool kept = false;
        OperationResult<GitOperations.RebaseOutcome> result;
        try
        {
            var operation = new RepoOperation(title)
            {
                Busy = [new WriteKey(WriteAction.InteractiveRebase)],
                NeedsProfile = true,
                ChangesStashes = true,
                AutostashIsDone = true,
                MovesSubmodules = true,
            };
            result = await RunAsync(operation, async (ops, ct) =>
            {
                try
                {
                    return await InteractiveRebaseAsync(ops, todo, ct).ConfigureAwait(false);
                }
                catch (GitError error) when (error.Kind == GitErrorKind.AutostashKept)
                {
                    // The runner's warning: the rebase went through, the changes are in that stash.
                    kept = true;
                    throw;
                }
            });
        }
        finally
        {
            _rebaseStarts--;
        }

        if (!_disposed)
            _ = RebaseEndedAsync(title, result, kept);
        return result;
    }

    /// <summary>The write of <see cref="StartRebaseAsync"/> (Write.interactiveRebase at d4011a0): refused while any
    /// operation is in progress (the folder may hold the files of a rebase stopped at a conflict: never replaced then),
    /// else the tab's rebase folder recreated empty and the todo run in it. Off the UI thread.</summary>
    private async Task<GitOperations.RebaseOutcome> InteractiveRebaseAsync(
        GitOperations ops, RebaseTodo todo, CancellationToken ct)
    {
        if (await RepoState.ReadOperationAsync(ops.Runner, ops.Cwd, ops.Env, ct).ConfigureAwait(false)
            != RepoState.Operation.None)
        {
            throw new UndoError(UndoErrorKind.OperationInProgress);
        }

        string folder = RebaseFolder(ops.Cwd)
            ?? throw new GitOperationError(GitOperationErrorKind.Unsupported, "an interactive rebase without a state folder");
        if (RepoPath.IsLinkEntry(folder))
            throw new GitOperationError(GitOperationErrorKind.Unsupported, "the rebase folder is a link");
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);
        return await ops.InteractiveRebaseAsync(todo, folder, ct).ConfigureAwait(false);
    }

    /// <summary>The tab's rebase folder (StatePaths.RebaseFolder: <c>Root\rebase\&lt;stateKey&gt;</c>); null without a
    /// state folder. Reads the disk (the key): off the UI thread.</summary>
    private string? RebaseFolder(string root) =>
        _ownStateDir is { } state ? Path.Combine(state, "rebase", RepoKeys.StateKey(root)) : null;

    /// <summary>After a rebase's write: once its refresh is handed out, the outcome's toast (a failure had its own) and
    /// the folder removed when no rebase is in progress. Never throws. UI thread.</summary>
    private async Task RebaseEndedAsync(string title, OperationResult<GitOperations.RebaseOutcome> result, bool kept)
    {
        try
        {
            if (result.Done && !kept && result.Value == GitOperations.RebaseOutcome.AutostashPending)
            {
                // It waits for the refresh itself, then words the stop from the conflicted paths.
                await PullStoppedAsync(title, result.Refresh);
            }
            else
            {
                await ShownAfterAsync(result.Refresh);
                if (_disposed)
                    return;
                bool fresh = _shownSerial >= result.Refresh || _drainedDone >= result.Refresh;
                if (result.Done && !kept && fresh && OperationState is { IsOperationInProgress: true })
                    WriteFailed?.Invoke(new WriteProblem(ToastKind.Failure, title + " stopped", "Continue or abort it above the graph."));
                else if (result.Done && !kept)
                    OperationSucceeded?.Invoke(title, null);
            }

            // Only on a state read after the write: an older one may not show the rebase that just stopped.
            if (!_disposed && (_shownSerial >= result.Refresh || _drainedDone >= result.Refresh))
                RemoveRebaseFilesIfDone();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession interactive rebase (outcome)", error);
        }
    }

    /// <summary>
    /// Removes the tab's rebase folder once no rebase is in progress or starting (the operation state handed out has
    /// none): the <c>exec</c> lines of a stopped rebase read their message files only on Continue, so the folder lives
    /// exactly as long as the rebase. Off the UI thread, git's state read again first; the removal is skipped when a
    /// rebase started meanwhile (<see cref="_rebaseGeneration"/>). UI thread.
    /// </summary>
    private void RemoveRebaseFilesIfDone()
    {
        if (_disposed || !_rebaseFilesMayExist || _rebaseStarts > 0 || _runner is not { } runner
            || OperationState is not { } state || state.Operation == RepoState.Operation.Rebase)
        {
            return;
        }

        _rebaseFilesMayExist = false;
        int generation;
        lock (_rebaseLock)
            generation = _rebaseGeneration;
        string root = WorktreeRoot;
        CancellationToken token = _cancel.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                if (RebaseFolder(root) is not { } folder || !Directory.Exists(folder))
                    return;
                Dictionary<string, string> env = await ReadEnvironmentAsync(root, token).ConfigureAwait(false);
                if (await RepoState.ReadOperationAsync(runner, root, env, token).ConfigureAwait(false)
                    == RepoState.Operation.Rebase)
                {
                    return;
                }

                lock (_rebaseLock)
                {
                    if (generation == _rebaseGeneration && !RepoPath.IsLinkEntry(folder) && Directory.Exists(folder))
                        Directory.Delete(folder, recursive: true);
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Left for the next state read without a rebase after the next start.
                System.Diagnostics.Debug.WriteLine($"RepoTabSession: the rebase folder not removed: {error.GetType().Name}");
            }
        }, CancellationToken.None);
    }
}
