// Interactive rebase: runs a RebaseTodo on the current branch in one write lane, journaled as a rebase (UndoJournal
// Kind.Rebase), with git's own `--autostash` (never the app-side stash of RebaseAsync's Stash & Rebase). In the lane,
// before anything is written: refused while any operation is in progress (the folder may hold the message files of a
// stopped rebase, which its `exec` lines read only on Continue); refused when a todo commit is no longer among the
// commits the rebase replays (HEAD moved since the todo was built); then every file the rebase writes is checked for a
// folder link (a junction, which Git for Windows takes for a plain folder): a parent base that is an ancestor of HEAD
// (from a commit, squash, reword) every file a commit of `<base>..HEAD` touches, a base that is not (onto a branch)
// what RebaseAsync lists (RequireRebaseOntoInsideAsync: `<merge-base>..HEAD` plus `HEAD <onto>`), a root base every file
// a commit of HEAD touches, plus the changed files `--autostash` stashes and puts back (RequireChangesInsideAsync). Only
// then are the todo and message files written into the caller's folder.
//
// The sequence editor goes through the command's extra environment (`GIT_SEQUENCE_EDITOR="cp '<todo>'"`, the todo in
// its `C:/` form on Windows); a local write never carries a token.
//
// Ported from RebaseTodo.swift at d4011a0 (interactiveRebase and rebase 278-317). Deviations: one lane (the Mac reads
// the pending auto-stash in a second one), returns RebaseOutcome instead of a Bool, refuses an operation in progress
// itself (the Mac's RepoSession does, 6514-6523), checks the todo's commits against the replayed range, adds the link
// guards and `merge.directoryRenames=false`.
namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>How <see cref="InteractiveRebaseAsync"/> ended.</summary>
    public enum RebaseOutcome
    {
        /// <summary>Rebased, or stopped at an <c>edit</c> row with no local changes; the local changes (if any were
        /// stashed) are back.</summary>
        Done,

        /// <summary>The rebase stopped (an <c>edit</c> row, or conflicts) and git holds the local changes in
        /// <c>rebase-merge/autostash</c> until it is continued or aborted.</summary>
        AutostashPending,
    }

    /// <summary>
    /// Runs <paramref name="todo"/> on the current branch (journaled as a rebase, so a completed one can be undone).
    /// <paramref name="folder"/> is an existing folder the caller owns for the todo and message files: keep it until no
    /// rebase is in progress, because the <c>exec</c> lines of a rebase that stopped (conflict, <c>edit</c>) read their
    /// message files only on continue. A conflict throws <see cref="GitErrorKind.Conflict"/> and leaves the rebase in
    /// progress (<see cref="RepoState"/>); an <c>edit</c> row stops it without an error. Local changes ride along
    /// (<c>--autostash</c>): when putting them back conflicts git keeps them in <c>refs/stash</c>, which throws
    /// <see cref="GitErrorKind.AutostashKept"/>. A rebase that stops holds them until it is continued or aborted: that
    /// returns <see cref="RebaseOutcome.AutostashPending"/>, and the conflict is not thrown. Refused before git runs and
    /// before any file is written into <paramref name="folder"/>: with <see cref="UndoErrorKind.OperationInProgress"/>
    /// while any operation is in progress, with <see cref="RebaseTodoError"/> for a todo that cannot run (a row no longer
    /// between its base and HEAD among them; a commit added on top since it was built is not a row, so the rebase leaves
    /// it out, as on the Mac), and with <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it writes (or
    /// stashes and puts back) lies below a link.
    /// </summary>
    public async Task<RebaseOutcome> InteractiveRebaseAsync(RebaseTodo todo, string folder, CancellationToken ct = default)
    {
        string? editor = null;
        var pending = false;
        try
        {
            await JournaledAsync(
                UndoJournal.Kind.Rebase, todo.Title, UndoJournal.Mode.Carry,
                ops => ops.InteractiveRebaseBodyAsync(todo, editor!),
                guard: async ops =>
                {
                    await ops.RequireInteractiveRebaseInsideAsync(todo).ConfigureAwait(false);
                    var file = todo.Write(folder, ops.Runner.Executable);
                    editor = "cp " + RebaseTodo.ShellQuoted(GitInvocation.ShellPath(file));
                },
                before: ops => ops.StashTopAsync(),
                after: async (ops, top, _) =>
                {
                    if (await ops.StashTopAsync().ConfigureAwait(false) is { } now && now != top)
                    {
                        throw GitError.AutostashKept(now);
                    }

                    pending = await ops.AutostashPendingAsync().ConfigureAwait(false);
                },
                ct: ct).ConfigureAwait(false);
        }
        catch (GitError error) when (error.Kind == GitErrorKind.Conflict && pending)
        {
            return RebaseOutcome.AutostashPending;
        }

        return pending ? RebaseOutcome.AutostashPending : RebaseOutcome.Done;
    }

    /// <summary>The refusals of <see cref="InteractiveRebaseAsync"/>, in the lane: an operation in progress, a todo commit
    /// outside the replayed range, a file below a link.</summary>
    private async Task RequireInteractiveRebaseInsideAsync(RebaseTodo todo)
    {
        if (await RepoState.ReadOperationAsync(Runner, Cwd, Env).ConfigureAwait(false) != RepoState.Operation.None)
        {
            throw new UndoError(UndoErrorKind.OperationInProgress);
        }

        await RequirePlainStrategyAsync().ConfigureAwait(false);
        var parent = (todo.Upstream as RebaseTodo.Base.Parent)?.Commit;
        if (parent is not null && !IsObjectID(parent))
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidObjectID, parent);
        }

        // git replays the todo's own commits, the guards below list `<base>..HEAD`: every row must be among them.
        var replayed = (await ExecAsync(["rev-list", "--end-of-options", parent is null ? "HEAD" : $"{parent}..HEAD"])
                .ConfigureAwait(false)).Text
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (!todo.Items.All(item => replayed.Contains(item.Commit)))
        {
            throw new RebaseTodoError(RebaseTodoErrorKind.CommitsChanged);
        }

        if (parent is null)
        {
            await RequireCommitsInsideAsync(null, "HEAD").ConfigureAwait(false);
        }
        else if ((await ExecAsync(["merge-base", "--is-ancestor", parent, "HEAD"], allowedExitCodes: [0, 1])
                     .ConfigureAwait(false)).ExitCode == 0)
        {
            await RequireCommitsInsideAsync(parent, "HEAD").ConfigureAwait(false);
        }
        else
        {
            await RequireRebaseOntoInsideAsync(parent).ConfigureAwait(false);
        }

        await RequireChangesInsideAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="InteractiveRebaseAsync"/>'s body: <c>rebase -i</c> with <paramref name="editor"/> as the sequence
    /// editor. git puts the auto-stashed changes back with a plain <c>stash apply</c>, so staged ones come back unstaged:
    /// a rebase that ended on the same tree (a squash, a reorder, a reword) takes the index back as it was, before the
    /// journal records the state after it.
    /// </summary>
    private async Task InteractiveRebaseBodyAsync(RebaseTodo todo, string editor)
    {
        var top = await StashTopAsync().ConfigureAwait(false);
        var tree = (await TextOrNullAsync(["rev-parse", "HEAD^{tree}"]).ConfigureAwait(false))?.Trim();
        var index = (await TextOrNullAsync(["write-tree"]).ConfigureAwait(false))?.Trim();
        await ExecAsync(todo.Arguments, extraEnv: new Dictionary<string, string> { ["GIT_SEQUENCE_EDITOR"] = editor })
            .ConfigureAwait(false);
        if (index is null || index == tree || await StashTopAsync().ConfigureAwait(false) != top
            || await AutostashPendingAsync().ConfigureAwait(false)
            || (await TextOrNullAsync(["rev-parse", "HEAD^{tree}"]).ConfigureAwait(false))?.Trim() != tree)
        {
            return;
        }

        // Not `-m`: it refuses the files that differ from the index, which here are the local changes.
        await ExecAsync(["read-tree", "--end-of-options", index]).ConfigureAwait(false);
    }
}
