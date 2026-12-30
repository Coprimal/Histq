// Merge, fast-forward, rebase onto (with Stash & Rebase), cherry-pick, revert, reset, and continue, abort and skip of a
// stopped merge, rebase, cherry-pick, revert or `git am`. All of these run in the Rust core (OPERATIONS in histq_core.h;
// core/histq-core/src/ops/history.rs and guards.rs), which does what is said below and records them in the undo journal.
// Each takes the write lane once. One that stops on conflicts stays pending there, and the continue or skip that
// completes it records it as a whole. A fast-forward and an abort are not recorded.
//
// Below them are the guards that pull, `git am` and the interactive rebase, which still run here, share: before git
// writes, they check every file that it can write for a folder link (a junction, which Git for Windows takes for a plain
// folder, so git would write the files it points at). Their listings run from the top level and name a rename as both
// paths. Every revision goes after `--end-of-options`, or is an id that git printed.
//
// Directory renames: every write that runs git's merge machinery turns git's directory rename detection off
// (`merge.directoryRenames=false`, NoDirectoryRenames). With it on, even at git's default (`conflict`), a directory
// rename on our side (`old/sub/` to `d/sub/`) moves a file the other side adds there (`old/sub/new2`,
// `old/sub/deep/new`) into the renamed folder and writes it before stopping, at a path neither tree has
// (`d/sub/deep/new`, seen with git 2.54): no listing names `d/sub/deep`, so an untracked link at exactly that folder was
// not seen. The trade-off against the Mac: no "file location" conflict, the file stays in the old folder.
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
    /// diverged. Refused with <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it writes lies below a link.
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

    // Helpers (inside the lane: only ExecAsync).

    private async Task<RepoState.Operation> OperationOrNoneAsync()
    {
        try
        {
            return await RepoState.ReadOperationAsync(Runner, Cwd, Env).ConfigureAwait(false);
        }
        catch (Exception error) when (UndoJournal.IsExpected(error))
        {
            return RepoState.Operation.None;
        }
    }

    /// <summary>
    /// Refuses with <see cref="GitOperationErrorKind.PathInsideLink"/> when a file that differs between
    /// <paramref name="from"/> and <paramref name="to"/> lies below a link. When <paramref name="from"/> is null or no
    /// commit (an unborn HEAD, a root commit's parent) every file of <paramref name="to"/> is listed. Unrelated
    /// histories need no merge base, so a merge of one reaches git, which refuses it with its own error. Run from the top
    /// level.
    /// </summary>
    private async Task RequireDiffInsideAsync(string? from, string to)
    {
        var top = (await UndoJournal.TopLevelAsync(this).ConfigureAwait(false)).Ops;
        if (from is null || !await top.ResolvesAsync(from).ConfigureAwait(false))
        {
            await top.RequireWritesInsideAsync(
                ["--literal-pathspecs", "ls-tree", "-r", "--name-only", "-z", "--full-name", "--end-of-options", to])
                .ConfigureAwait(false);
            return;
        }

        await top.RequireWritesInsideAsync([.. DiffListing, "--end-of-options", from, to, "--"]).ConfigureAwait(false);
    }

    /// <summary>Before a rebase. It takes its strategy from the first <c>pull.twohead</c> that git reads, so <c>-c</c>
    /// cannot replace the user's, and one such as <c>subtree</c> writes files at paths no listing names.</summary>
    private async Task RequirePlainStrategyAsync()
    {
        var found = await ExecAsync(["config", "-z", "--get-all", "pull.twohead"], allowedExitCodes: [0, 1])
            .ConfigureAwait(false);
        var name = found.Text.Split('\0')[0].Split(' ')[0];
        if (found.ExitCode == 0 && name is not ("ort" or "recursive" or "resolve"))
        {
            throw new GitOperationError(
                GitOperationErrorKind.Unsupported, "a merge strategy other than ort, recursive or resolve");
        }
    }

    /// <summary>What a rebase onto <paramref name="onto"/> writes: every file a commit of <c>&lt;merge-base&gt;..HEAD</c>
    /// touches (the replayed commits, each on its own; with no merge base every commit of HEAD) plus <c>HEAD
    /// &lt;onto&gt;</c> (the checkout of onto).</summary>
    private async Task RequireRebaseOntoInsideAsync(string onto)
    {
        var target = (await ExecAsync(["rev-parse", "--verify", "--end-of-options", onto + "^{commit}"]).ConfigureAwait(false))
            .Text.Trim();
        var mergeBase = await ExecAsync(["merge-base", "HEAD", target], allowedExitCodes: [0, 1]).ConfigureAwait(false);
        await RequireCommitsInsideAsync(mergeBase.ExitCode == 0 ? mergeBase.Text.Trim() : null, "HEAD").ConfigureAwait(false);
        await RequireDiffInsideAsync("HEAD", target).ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses with <see cref="GitOperationErrorKind.PathInsideLink"/> when a file that a commit of
    /// <c>&lt;from&gt;..&lt;to&gt;</c> (null <paramref name="from"/>: every commit of <paramref name="to"/>) touches lies
    /// below a link: the union of every commit's own changes, not the range's net diff, since a replay writes a file one
    /// commit adds and a later one removes in between. Merges are listed against every parent (<c>-m</c>): a rebase drops
    /// them by default and replays their side's commits, which the range lists on their own, but one with
    /// <c>--rebase-merges</c> (or <c>rebase.rebaseMerges</c>) recreates them, conflict resolutions included; listing too
    /// much only refuses more. Plumbing (<c>rev-list</c>, <c>diff-tree --stdin</c>), so no log or diff config changes the
    /// listing. Run from the top level.
    /// </summary>
    private async Task RequireCommitsInsideAsync(string? from, string to)
    {
        var top = (await UndoJournal.TopLevelAsync(this).ConfigureAwait(false)).Ops;
        var commits = (await top.ExecAsync(["rev-list", "--end-of-options", from is null ? to : $"{from}..{to}"])
            .ConfigureAwait(false)).Text;
        if (commits.Trim().Length == 0)
        {
            return;
        }

        await top.RequireWritesInsideAsync(
            ["diff-tree", "--stdin", "-r", "-m", "--root", "--no-commit-id", "--name-only", "-z", "--no-renames",
             "--no-ext-diff", "--no-relative"],
            System.Text.Encoding.UTF8.GetBytes(commits)).ConfigureAwait(false);
    }

    /// <summary>Whether <paramref name="revision"/> names a commit.</summary>
    private async Task<bool> ResolvesAsync(string revision) =>
        (await ExecAsync(["rev-parse", "-q", "--verify", "--end-of-options", revision + "^{commit}"], allowedExitCodes: [0, 1])
            .ConfigureAwait(false)).ExitCode == 0;

    /// <summary>The per-worktree git-dir paths of <paramref name="names"/> (<c>rev-parse --git-path</c>), absolute and
    /// native, so a guard that needs them refuses otherwise: a path on a share while the worktree is local throws
    /// <see cref="GitOperationErrorKind.GitDirOnShare"/>, anything else git prints <see cref="GitError"/>.</summary>
    private async Task<string[]> GitPathsAsync(IReadOnlyList<string> names)
    {
        var text = (await ExecAsync(
            ["rev-parse", "--path-format=absolute", .. names.SelectMany(name => new[] { "--git-path", name })])
            .ConfigureAwait(false)).Text;
        var printed = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var paths = printed.Select(path => LocalPath(path, Cwd)).ToList();
        if (paths.Count == names.Count && paths.All(path => path is not null))
        {
            return paths.Select(path => path!).ToArray();
        }

        var onShare = paths.Count == names.Count && printed.Zip(paths).Any(pair => pair.Second is null
            && (PathFlavor.Host.IsUncOrDevice(pair.First)
                || PathFlavor.Host.IsUncOrDevice(StashWorktreeReader.NativePath(pair.First))));
        throw onShare
            ? new GitOperationError(GitOperationErrorKind.GitDirOnShare)
            : GitError.Other(0, "unexpected rev-parse --git-path output");
    }

    /// <summary>Config for a pull without an auto-stash: git itself never stashes, applies or resets the
    /// local changes (<c>rebase.autoStash</c>, <c>merge.autoStash</c>), which no listing here covers.</summary>
    private static readonly string[] NoAutostash = ["-c", "rebase.autoStash=false", "-c", "merge.autoStash=false"];

    /// <summary>Config for every write that runs git's merge machinery: no directory rename detection, which (even at
    /// git's default, <c>conflict</c>) writes a file the other side adds in a folder our side renamed at a path no listing
    /// names (see the header). And no other strategy from <c>pull.twohead</c>: <c>subtree</c> moves all files into a
    /// folder. A rebase does not take that from here (<see cref="RequirePlainStrategyAsync"/>).</summary>
    private static readonly string[] NoDirectoryRenames =
        ["-c", "pull.twohead=ort", "-c", "merge.directoryRenames=false"];

    /// <summary>A two-revision listing (revisions follow, after <c>--end-of-options</c>): every path that differs, a
    /// rename as both paths, top-level relative.</summary>
    private static readonly string[] DiffListing =
        ["--literal-pathspecs", "diff", "--name-only", "-z", "--no-renames", "--no-ext-diff", "--no-relative"];
}
