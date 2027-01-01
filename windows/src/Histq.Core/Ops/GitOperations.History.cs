// Merge, fast-forward, rebase onto (with Stash & Rebase), cherry-pick, revert, reset, and continue, abort and skip of a
// stopped merge, rebase, cherry-pick, revert or `git am`. All of these run in the Rust core (OPERATIONS in histq_core.h;
// core/histq-core/src/ops/history.rs and guards.rs), which does what is said below and records them in the undo journal.
// Each takes the write lane once. One that stops on conflicts stays pending there, and the continue or skip that
// completes it records it as a whole. A fast-forward and an abort are not recorded.
//
// Directory renames: every write that runs git's merge machinery turns git's directory rename detection off (RepoRules).
// With it on, even at git's default (`conflict`), a directory rename on our side (`old/sub/` to `d/sub/`) moves a file the
// other side adds there into the renamed folder, at a path neither tree has, so no listing names it and a link at exactly
// that folder is not seen. The trade-off against the Mac: no "file location" conflict, the file stays in the old folder.
namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>What a reset keeps.</summary>
    public enum ResetMode
    {
        /// <summary>The index and the files stay (<c>--soft</c>).</summary>
        Soft,

        /// <summary>The files stay, the index follows (<c>--mixed</c>).</summary>
        Mixed,

        /// <summary>The index and the files follow, local changes are thrown away (<c>--hard</c>; undo puts them
        /// back).</summary>
        Hard,
    }

    /// <summary>How a merge may end.</summary>
    public enum MergeMode
    {
        /// <summary>Fast-forward when possible, else a merge commit (<c>--ff</c>).</summary>
        FastForward,

        /// <summary>Refuse unless a fast-forward is possible (<c>--ff-only</c>,
        /// <see cref="GitErrorKind.NonFastForward"/>).</summary>
        FastForwardOnly,

        /// <summary>Always a merge commit (<c>--no-ff</c>).</summary>
        NoFastForward,
    }

    // Merge, rebase, fast-forward.

    /// <summary>
    /// Merges <paramref name="revision"/> into the current branch; a null <paramref name="mode"/> passes no flag (git's
    /// config decides). A conflict throws <see cref="GitErrorKind.Conflict"/> and leaves the merge in progress
    /// (<see cref="RepoState"/>; the journal keeps it pending until a continue completes it);
    /// <see cref="MergeMode.FastForwardOnly"/> throws <see cref="GitErrorKind.NonFastForward"/> when the branches
    /// diverged. Refused with <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it writes lies below a link,
    /// and with <see cref="GitOperationErrorKind.Unsupported"/> when <c>branch.&lt;name&gt;.mergeOptions</c>
    /// names another strategy, a strategy option or an auto-stash: no check could then tell which files git writes.
    /// </summary>
    public Task MergeAsync(string revision, MergeMode? mode = null, CancellationToken ct = default) =>
        MergeAsync(revision, mode, null, ct);

    /// <summary><see cref="MergeAsync(string, MergeMode?, CancellationToken)"/>, refused with
    /// <see cref="GitOperationErrorKind.HeadMoved"/> (nothing changed) unless HEAD is still
    /// <paramref name="expectedHead"/> when the write lane is taken (as <see cref="ResetAsync(string, ResetMode,
    /// string?, CancellationToken)"/>). Null checks nothing.</summary>
    public Task MergeAsync(string revision, MergeMode? mode, string? expectedHead, CancellationToken ct = default) =>
        WriteOpAsync(
            "ops.merge",
            new()
            {
                ["revision"] = revision,
                ["mode"] = mode switch
                {
                    MergeMode.FastForward => "fast_forward",
                    MergeMode.FastForwardOnly => "fast_forward_only",
                    MergeMode.NoFastForward => "no_fast_forward",
                    _ => null,
                },
                ["expected_head"] = expectedHead,
            }, ct);

    /// <summary>Whether <paramref name="ancestor"/> is an ancestor of (or the same commit as)
    /// <paramref name="descendant"/> (<c>merge-base --is-ancestor</c>). A read, outside the lane. Throws
    /// <see cref="GitError"/> when git fails otherwise (an unknown revision).</summary>
    public Task<bool> IsAncestorAsync(string ancestor, string descendant, CancellationToken ct = default) => RunOpAsync(
        "ops.is_ancestor", new() { ["ancestor"] = ancestor, ["descendant"] = descendant },
        reply => reply.Decode<Ancestry>().IsAncestor, ct: ct);

    private sealed record Ancestry(bool IsAncestor);

    /// <summary>
    /// Rebases the current branch onto <paramref name="upstream"/>. <paramref name="autostash"/> ("Stash &amp;
    /// Rebase"): the tracked local changes are stashed first (untracked files stay where they are) and put back on the
    /// rebased branch, and nothing changes when anything conflicts: a commit that does not replay cleanly (the rebase is
    /// aborted) or changes that do not apply cleanly to the rebased branch (a trial apply, then a hard reset to where the
    /// branch was). Both throw <see cref="GitOperationErrorKind.RebaseWouldConflict"/> once the branch and the changes
    /// are back as they were. Without it, a conflict stops the rebase (pending until a continue completes it). Refused
    /// with <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it writes (or, with
    /// <paramref name="autostash"/>, stashes, applies or resets) lies below a link, and with
    /// <see cref="GitOperationErrorKind.Unsupported"/> when another operation is still stopped and there is
    /// <paramref name="autostash"/>.
    /// </summary>
    public Task RebaseAsync(string upstream, bool autostash = false, CancellationToken ct = default) =>
        WriteOpAsync("ops.rebase", new() { ["onto"] = upstream, ["autostash"] = autostash }, ct);

    /// <summary>
    /// Fast-forwards the local <paramref name="branch"/> to <paramref name="source"/>, a full ref (<c>refs/heads/x</c>,
    /// <c>refs/remotes/origin/x</c>). Refused (<see cref="GitErrorKind.NonFastForward"/>) unless the branch is an
    /// ancestor of the source. The checked-out branch moves with <c>merge --ff-only</c> (its index and files follow;
    /// refused with <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it writes lies below a link); another
    /// branch with a local <c>fetch . &lt;source&gt;:refs/heads/&lt;branch&gt;</c> (no file changes), which also refuses
    /// a branch checked out in another worktree. Not journaled (as on the Mac).
    /// </summary>
    public Task FastForwardAsync(string branch, string source, CancellationToken ct = default) =>
        WriteOpAsync("ops.fast_forward", new() { ["branch"] = branch, ["source"] = source }, ct);

    // Cherry-pick, revert, reset.

    /// <summary>Cherry-picks <paramref name="commits"/> in order; <paramref name="mainline"/> (1 or 2) picks a merge
    /// relative to that parent. A conflict stops the sequence (pending until a continue completes it). Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a file a pick writes lies below a link.</summary>
    public Task CherryPickAsync(IReadOnlyList<string> commits, int? mainline = null, CancellationToken ct = default) =>
        WriteOpAsync("ops.cherry_pick", new() { ["commits"] = commits, ["mainline"] = mainline }, ct);

    /// <summary>Reverts <paramref name="commit"/>; a merge needs <paramref name="mainline"/> (1 = keep the first
    /// parent's side, 2 = the second's). A conflict stops it (pending until a continue completes it). Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it writes lies below a link.</summary>
    public Task RevertAsync(string commit, int? mainline = null, CancellationToken ct = default) =>
        WriteOpAsync("ops.revert", new() { ["commit"] = commit, ["mainline"] = mainline }, ct);

    /// <summary>
    /// Moves the current branch to <paramref name="revision"/>: soft keeps the index and files, mixed keeps the files,
    /// hard resets both (undo puts the thrown-away changes back, like a discard). A hard reset is refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it writes lies below a link.
    /// </summary>
    public Task ResetAsync(string revision, ResetMode mode, CancellationToken ct = default) =>
        ResetAsync(revision, mode, null, ct);

    /// <summary>
    /// <see cref="ResetAsync(string, ResetMode, CancellationToken)"/>, refused with
    /// <see cref="GitOperationErrorKind.HeadMoved"/> (nothing changed) unless HEAD is still
    /// <paramref name="expectedHead"/> when the write lane is taken: the full ref name of its branch
    /// (<c>refs/heads/main</c>), or <c>HEAD</c> for a detached HEAD. Null checks nothing.
    /// </summary>
    public Task ResetAsync(string revision, ResetMode mode, string? expectedHead, CancellationToken ct = default) =>
        WriteOpAsync(
            "ops.reset",
            new()
            {
                ["revision"] = revision,
                ["mode"] = mode switch
                {
                    ResetMode.Soft => "soft",
                    ResetMode.Mixed => "mixed",
                    _ => "hard",
                },
                ["expected_head"] = expectedHead,
            }, ct);

    // Continue, abort, skip.

    /// <summary>Continues the stopped <paramref name="operation"/> (<c>--continue</c>, no editor). A continue that
    /// completes it makes it undoable as a whole (back to before it started). Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a file the rest of the operation writes lies below a link,
    /// and with <see cref="GitOperationErrorKind.Unsupported"/> for a <c>git am</c> begun with apply options or whose
    /// session cannot be read.</summary>
    public Task ContinueOperationAsync(RepoState.Operation operation, CancellationToken ct = default) =>
        SequencerAsync(operation, "continue", ct);

    /// <summary>Aborts the stopped <paramref name="operation"/> (<c>--abort</c>; a merge's or rebase's also puts back
    /// an auto-stash the stopped pull holds) and forgets its pending journal entry. Not journaled. Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it resets lies below a link, and with
    /// <see cref="GitOperationErrorKind.Unsupported"/> for a <c>git am</c> with no ORIG_HEAD on a born HEAD.</summary>
    public Task AbortOperationAsync(RepoState.Operation operation, CancellationToken ct = default) =>
        SequencerAsync(operation, "abort", ct);

    /// <summary>Skips the current commit of a rebase, cherry-pick or revert, or the current patch of a <c>git am</c>
    /// (<c>git merge</c> has no <c>--skip</c>). Refused like <see cref="ContinueOperationAsync"/>, and when a changed
    /// file it resets lies below a link.</summary>
    public Task SkipOperationAsync(RepoState.Operation operation, CancellationToken ct = default) =>
        SequencerAsync(operation, "skip", ct);

    private Task SequencerAsync(RepoState.Operation operation, string step, CancellationToken ct) => WriteOpAsync(
        "ops.sequencer",
        new()
        {
            ["operation"] = operation == RepoState.Operation.None ? null : RepoState.Describe(operation),
            ["step"] = step,
        }, ct);
}
