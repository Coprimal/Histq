// Interactive rebase: runs a RebaseTodo on the current branch in one write lane, journaled as a rebase, with git's own
// `--autostash`. The Rust core does it (OPERATIONS in histq_core.h; core/histq-core/src/ops/rebase_todo.rs): it refuses
// what cannot run or would write below a folder link, writes the todo and the messages into the caller's folder, and
// starts git without an editor.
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
    /// <paramref name="folder"/> is an empty folder the caller owns for the todo and message files: keep it until no
    /// rebase is in progress, because the <c>exec</c> lines of a rebase that stopped (conflict, <c>edit</c>) read their
    /// message files only on continue. A conflict throws <see cref="GitErrorKind.Conflict"/> and leaves the rebase in
    /// progress (<see cref="RepoState"/>); an <c>edit</c> row stops it without an error. Local changes ride along
    /// (<c>--autostash</c>): when putting them back conflicts git keeps them in <c>refs/stash</c>, which throws
    /// <see cref="GitErrorKind.AutostashKept"/>. A rebase that stops holds them until it is continued or aborted: that
    /// returns <see cref="RebaseOutcome.AutostashPending"/>, and the conflict is not thrown. Refused before git runs and
    /// before any file is written into <paramref name="folder"/>: with <see cref="UndoErrorKind.OperationInProgress"/>
    /// while any operation is in progress, with <see cref="RebaseTodoError"/> for a todo that cannot run (among them one
    /// whose rows are no longer the commits between its base and HEAD), and with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it writes (or stashes and puts back) lies below a
    /// link.
    /// </summary>
    public Task<RebaseOutcome> InteractiveRebaseAsync(RebaseTodo todo, string folder, CancellationToken ct = default) =>
        WriteOpAsync(
            "ops.rebase_todo",
            new()
            {
                ["base"] = (todo.Upstream as RebaseTodo.Base.Parent)?.Commit,
                ["title"] = todo.Title,
                ["folder"] = folder,
                // Dictionaries, because a null must be sent.
                ["rows"] = todo.Items.Select(item => new Dictionary<string, object?>
                {
                    ["commit"] = item.Commit,
                    ["action"] = item.Action.ToString().ToLowerInvariant(),
                    ["new_message"] = item.NewMessage,
                }),
            },
            reply => reply.Decode<Ended>().Outcome == "autostash_pending"
                ? RebaseOutcome.AutostashPending
                : RebaseOutcome.Done, ct);
}
