// Merge, fast-forward, rebase onto (with Stash & Rebase), cherry-pick, revert, reset, and continue, abort and skip of a
// stopped merge, rebase, cherry-pick, revert or `git am`. Each public operation takes the write lane once. Merge, rebase,
// cherry-pick, revert, reset, continue and skip are journaled with the Mac kinds; one that stops (conflicts) leaves the
// journal's Pending, which the continue or skip that completes the operation turns into one entry (ContinuingStart). A
// fast-forward and an abort are not journaled (as on the Mac); an abort forgets the pending entry. The App calls none of
// these yet (phases 12 and 13 add the dialogs and the operation banner).
//
// Safety: every revision goes after `--end-of-options`, and every id read from the git dir (`sequencer/head`,
// `sequencer/todo`, `rebase-merge/onto`, `orig-head`, an auto-stash) is checked by IsObjectID before it becomes an
// argument. Before git writes, the lane checks every file the operation can write for a folder link (a junction, which
// Git for Windows takes for a plain folder, so git would write the files it points at), with `--literal-pathspecs diff
// --name-only -z --no-renames --no-ext-diff --no-relative` listings run from the top level (a rename as both paths):
// merge and fast-forward of the current branch `HEAD <rev>` (a 3-way merge only writes where ours and theirs differ:
// this covers a file HEAD renamed whose source the other side changes, and needs no merge base, so git refuses
// unrelated histories itself); cherry-pick and revert `<c>^<m> <c>` plus `HEAD <c>` (two of the three pairwise diffs of
// base, ours and theirs); rebase onto every file a commit of `<merge-base>..HEAD` touches (`rev-list | diff-tree --stdin
// -m`, the union, not the net diff: a replay writes a file one commit adds and a later one removes) plus `HEAD <onto>`,
// and with Stash & Rebase also the changed files (its stash push, trial apply and roll-back; no `-u`, so not the
// untracked ones); reset --hard `HEAD <rev>` plus the changed files; continue and skip of a cherry-pick or revert
// sequence the same as a pick or revert for every commit left in `sequencer/todo`, of a rebase `HEAD <orig-head>` plus
// every file a commit of `<onto>..<orig-head>` touches; abort of a merge (or `git am`) `HEAD ORIG_HEAD`, of a
// cherry-pick or revert sequence `HEAD <sequencer/head>`, of a rebase `HEAD <orig-head>`; every abort and skip also the
// changed files (they reset the stopped changes); continue, skip and abort of a merge or rebase also the files of the
// auto-stash git puts back (`MERGE_AUTOSTASH`, `rebase-*/autostash`). Where the first side does not resolve (an unborn
// HEAD, a root commit's parent) every file of the second side is listed instead. Continue of a merge (apart from its
// auto-stash) or of a single stopped pick or revert only commits (no listing); continue and skip of `git am` list the
// paths of every mail it has left and every file of HEAD and of the index (RequireAmRestInsideAsync in
// GitOperations.Patch.cs, as ApplyMailboxAsync), and refuse an am begun with apply options; its abort with no
// ORIG_HEAD on a born HEAD is refused (git would reset to the empty tree and delete the branch). A merge or rebase
// without Stash & Rebase turns git's own auto-stash off (`merge.autoStash`, `rebase.autoStash`), and a merge, revert
// or tag opens no editor.
// Directory renames: every write that runs git's merge machinery (merge, fast-forward, rebase, cherry-pick, revert,
// their continue, skip and abort, a stash apply or pop, a commit that applies `MERGE_AUTOSTASH`) turns git's directory
// rename detection off (`merge.directoryRenames=false`, NoDirectoryRenames). With it on, even at git's default
// (`conflict`), a directory rename on our side (`old/sub/` to `d/sub/`) moves a file the other side adds there
// (`old/sub/new2`, `old/sub/deep/new`) into the renamed folder and writes it before stopping, at a path neither tree
// has (`d/sub/deep/new`, seen with git 2.54): no listing names `d/sub/deep`, so an untracked link at exactly that folder
// was not seen. The trade-off against the Mac: no "file location" conflict, the file stays in the old folder.
//
// Ported from GitOperations.swift at 52c12c9 (ResetMode 121, MergeMode 132-139, merge 1134-1149, isAncestor 1151-1158,
// rebase 1160-1182, rebaseOrRollBack 1184-1202, unmergedPaths 1209-1213, fastForward 1215-1233, cherryPick 1235-1243,
// revert 1245-1251, reset 1314-1323, continueOperation, abortOperation and skipOperation 1365-1393, mainlineFlags
// 1735-1739, sequencerArguments 1741-1751, journalKind 1803-1811); `uncommit` 1325-1328 is not ported (no Mac UI calls
// it).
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
    public Task MergeAsync(string revision, MergeMode? mode, string? expectedHead, CancellationToken ct = default)
    {
        string[] flags = mode switch
        {
            MergeMode.FastForward => ["--ff"],
            MergeMode.FastForwardOnly => ["--ff-only"],
            MergeMode.NoFastForward => ["--no-ff"],
            _ => [],
        };
        return JournaledAsync(UndoJournal.Kind.Merge, $"Merge {ShortRevision(revision)}", UndoJournal.Mode.Carry,
            // An empty `merge.suppressDest` keeps "into <branch>" in the message for every branch (git drops it for main).
            ops => ops.ExecAsync(
                [.. NoAutostash, .. NoDirectoryRenames, "-c", "merge.suppressDest=", "-c", "core.editor=true", "merge",
                 "--no-edit", .. flags, "--end-of-options", revision]),
            guard: async ops =>
            {
                await ops.RequireHeadAsync(expectedHead).ConfigureAwait(false);
                await ops.RequireDiffInsideAsync("HEAD", revision).ConfigureAwait(false);
            },
            ct: ct);
    }

    /// <summary>Refuses with <see cref="GitOperationErrorKind.HeadMoved"/> unless HEAD is
    /// <paramref name="expectedHead"/>: a branch's full ref name, or <c>HEAD</c> for a detached HEAD. Null checks
    /// nothing. In the lane.</summary>
    private async Task RequireHeadAsync(string? expectedHead)
    {
        if (expectedHead is null)
        {
            return;
        }

        var head = await ExecAsync(["symbolic-ref", "-q", "HEAD"], allowedExitCodes: [0, 1]).ConfigureAwait(false);
        var current = head.ExitCode == 0 ? head.Text.TrimEnd('\r', '\n') : "HEAD";
        if (!string.Equals(current, expectedHead, StringComparison.Ordinal))
        {
            throw new GitOperationError(GitOperationErrorKind.HeadMoved, expectedHead);
        }
    }

    /// <summary>Whether <paramref name="ancestor"/> is an ancestor of (or the same commit as)
    /// <paramref name="descendant"/> (<c>merge-base --is-ancestor</c>). A read, outside the lane. Throws
    /// <see cref="GitError"/> when git fails otherwise (an unknown revision).</summary>
    public async Task<bool> IsAncestorAsync(string ancestor, string descendant, CancellationToken ct = default) =>
        (await Runner.RunAsync(
            ["merge-base", "--is-ancestor", "--end-of-options", ancestor, descendant], Cwd, Env,
            allowedExitCodes: [0, 1], ct: ct).ConfigureAwait(false)).ExitCode == 0;

    /// <summary>
    /// Rebases the current branch onto <paramref name="upstream"/>. <paramref name="autostash"/> ("Stash &amp;
    /// Rebase"): the tracked local changes are stashed first (untracked files stay where they are) and put back on the
    /// rebased branch, and nothing changes when anything conflicts: a commit that does not replay cleanly (the rebase is
    /// aborted) or changes that do not apply cleanly to the rebased branch (a trial apply, then a hard reset to where the
    /// branch was). Both throw <see cref="GitOperationErrorKind.RebaseWouldConflict"/> once the branch and the changes
    /// are back as they were. Without it, a conflict stops the rebase (pending until a continue completes it). Refused
    /// with <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it writes (or, with
    /// <paramref name="autostash"/>, stashes, applies or resets) lies below a link.
    /// </summary>
    public Task RebaseAsync(string upstream, bool autostash = false, CancellationToken ct = default)
    {
        // The stash `before` pushed, for the body (`after` gets it as its argument).
        string? stashed = null;
        return JournaledAsync(
            UndoJournal.Kind.Rebase, $"Rebase onto {ShortRevision(upstream)}", UndoJournal.Mode.Carry,
            ops => stashed is { } hash
                ? ops.RebaseOrRollBackAsync(upstream, hash)
                : ops.ExecAsync([.. NoAutostash, .. NoDirectoryRenames, "rebase", "--end-of-options", upstream]),
            guard: async ops =>
            {
                await ops.RequireRebaseOntoInsideAsync(upstream).ConfigureAwait(false);
                if (autostash)
                {
                    // The stash push (no `-u`: the untracked files stay), the trial `stash apply --index` and the
                    // roll-back's `reset --hard` write the changed files too.
                    var top = (await UndoJournal.TopLevelAsync(ops).ConfigureAwait(false)).Ops;
                    await top.RequireWritesInsideAsync(ChangedListing).ConfigureAwait(false);
                }
            },
            before: autostash
                ? async ops => stashed = await ops.SaveAutostashAsync(includeUntracked: false).ConfigureAwait(false)
                : null,
            after: autostash ? (ops, saved, error) => ops.RestoreAutostashAsync(saved, error) : null,
            ct: ct);
    }

    /// <summary>
    /// Fast-forwards the local <paramref name="branch"/> to <paramref name="source"/>, a full ref (<c>refs/heads/x</c>,
    /// <c>refs/remotes/origin/x</c>). Refused (<see cref="GitErrorKind.NonFastForward"/>) unless the branch is an
    /// ancestor of the source. The checked-out branch moves with <c>merge --ff-only</c> (its index and files follow;
    /// refused with <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it writes lies below a link); another
    /// branch with a local <c>fetch . &lt;source&gt;:refs/heads/&lt;branch&gt;</c> (no file changes), which also refuses
    /// a branch checked out in another worktree. Not journaled (as on the Mac).
    /// </summary>
    public async Task FastForwardAsync(string branch, string source, CancellationToken ct = default)
    {
        await ValidateBranchNameAsync(branch).ConfigureAwait(false);
        if (!source.StartsWith("refs/", StringComparison.Ordinal) || !await CheckRefFormatAsync(source).ConfigureAwait(false))
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidBranchName, source);
        }

        await LaneAsync(async ops =>
        {
            var head = await ops.ExecAsync(["symbolic-ref", "-q", "HEAD"], allowedExitCodes: [0, 1]).ConfigureAwait(false);
            if (head.Text.Trim() == "refs/heads/" + branch)
            {
                await ops.RequireDiffInsideAsync("HEAD", source).ConfigureAwait(false);
                await ops.ExecAsync([.. NoAutostash, .. NoDirectoryRenames, "merge", "--ff-only", "--end-of-options", source])
                    .ConfigureAwait(false);
            }
            else
            {
                // Nothing for a submodule comes from here.
                await ops.ExecAsync(
                    ["fetch", "--no-write-fetch-head", "--no-recurse-submodules", "--end-of-options", ".",
                     $"{source}:refs/heads/{branch}"])
                    .ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    // Cherry-pick, revert, reset.

    /// <summary>Cherry-picks <paramref name="commits"/> in order; <paramref name="mainline"/> (1 or 2) picks a merge
    /// relative to that parent. A conflict stops the sequence (pending until a continue completes it). Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a file a pick writes lies below a link.</summary>
    public Task CherryPickAsync(IReadOnlyList<string> commits, int? mainline = null, CancellationToken ct = default)
    {
        if (commits.Count == 0)
        {
            throw new GitOperationError(GitOperationErrorKind.Unsupported, "cherry-pick without commits");
        }

        var flags = MainlineFlags(mainline);
        var title = commits.Count == 1 ? $"Cherry-pick {ShortRevision(commits[0])}" : $"Cherry-pick {commits.Count} commits";
        var picked = commits.ToArray();
        return JournaledAsync(UndoJournal.Kind.CherryPick, title, UndoJournal.Mode.Carry,
            ops => ops.ExecAsync([.. NoDirectoryRenames, "cherry-pick", .. flags, "--end-of-options", .. picked]),
            guard: async ops =>
            {
                foreach (var commit in picked)
                {
                    await ops.RequireCommitInsideAsync(commit, mainline ?? 1).ConfigureAwait(false);
                }
            },
            ct: ct);
    }

    /// <summary>Reverts <paramref name="commit"/>; a merge needs <paramref name="mainline"/> (1 = keep the first
    /// parent's side, 2 = the second's). A conflict stops it (pending until a continue completes it). Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it writes lies below a link.</summary>
    public Task RevertAsync(string commit, int? mainline = null, CancellationToken ct = default)
    {
        var flags = MainlineFlags(mainline);
        return JournaledAsync(UndoJournal.Kind.Revert, $"Revert {ShortRevision(commit)}", UndoJournal.Mode.Carry,
            ops => ops.ExecAsync(
                [.. NoDirectoryRenames, "-c", "core.editor=true", "revert", "--no-edit", .. flags, "--end-of-options", commit]),
            guard: ops => ops.RequireCommitInsideAsync(commit, mainline ?? 1), ct: ct);
    }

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
    public Task ResetAsync(string revision, ResetMode mode, string? expectedHead, CancellationToken ct = default)
    {
        var hard = mode == ResetMode.Hard;
        var flag = mode switch
        {
            ResetMode.Soft => "--soft",
            ResetMode.Mixed => "--mixed",
            _ => "--hard",
        };
        // A hard reset throws the working tree's changes away: the journal keeps them like a discard.
        return JournaledAsync(
            UndoJournal.Kind.Reset, $"Reset to {ShortRevision(revision)}", hard ? UndoJournal.Mode.Discard : UndoJournal.Mode.Index,
            ops => ops.ExecAsync(["reset", "-q", flag, "--end-of-options", revision, "--"]),
            content: hard ? new UndoJournal.ContentScope(["."], null, WholeWorktree: true) : null,
            guard: async ops =>
            {
                await ops.RequireHeadAsync(expectedHead).ConfigureAwait(false);

                if (hard)
                {
                    await ops.RequireDiffInsideAsync("HEAD", revision).ConfigureAwait(false);
                    await ops.RequireChangesInsideAsync().ConfigureAwait(false);
                }
            },
            ct: ct);
    }

    // Continue, abort, skip.

    /// <summary>Continues the stopped <paramref name="operation"/> (<c>--continue</c>, no editor). A continue that
    /// completes it makes it undoable as a whole (back to before it started). Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a file the rest of the operation writes lies below a link,
    /// and with <see cref="GitOperationErrorKind.Unsupported"/> for a <c>git am</c> begun with apply options or whose
    /// session cannot be read.</summary>
    public Task ContinueOperationAsync(RepoState.Operation operation, CancellationToken ct = default)
    {
        var args = SequencerArguments(operation, "--continue");
        return JournaledAsync(JournalKind(operation), "Continue", UndoJournal.Mode.Carry, ops => ops.ExecAsync(args),
            completesOperation: true, guard: ops => ops.RequireRestInsideAsync(operation), ct: ct);
    }

    /// <summary>Aborts the stopped <paramref name="operation"/> (<c>--abort</c>; a merge's or rebase's also puts back
    /// an auto-stash the stopped pull holds) and forgets its pending journal entry. Not journaled. Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it resets lies below a link, and with
    /// <see cref="GitOperationErrorKind.Unsupported"/> for a <c>git am</c> with no ORIG_HEAD on a born HEAD.</summary>
    public Task AbortOperationAsync(RepoState.Operation operation, CancellationToken ct = default)
    {
        var args = SequencerArguments(operation, "--abort");
        return LaneAsync(async ops =>
        {
            await ops.RequireAbortInsideAsync(operation).ConfigureAwait(false);
            await ops.ExecAsync(args).ConfigureAwait(false);
            ops.Journal?.ClearPending();
        }, ct);
    }

    /// <summary>Skips the current commit of a rebase, cherry-pick or revert, or the current patch of a <c>git am</c>
    /// (<c>git merge</c> has no <c>--skip</c>). Refused like <see cref="ContinueOperationAsync"/>, and when a changed
    /// file it resets lies below a link.</summary>
    public Task SkipOperationAsync(RepoState.Operation operation, CancellationToken ct = default)
    {
        if (operation == RepoState.Operation.Merge)
        {
            throw new GitOperationError(GitOperationErrorKind.Unsupported, "git merge --skip");
        }

        var args = SequencerArguments(operation, "--skip");
        return JournaledAsync(JournalKind(operation), "Skip", UndoJournal.Mode.Carry, ops => ops.ExecAsync(args),
            completesOperation: true,
            guard: async ops =>
            {
                // The stopped commit's changes are reset away first.
                await ops.RequireChangesInsideAsync().ConfigureAwait(false);
                await ops.RequireRestInsideAsync(operation).ConfigureAwait(false);
            },
            ct: ct);
    }

    // Helpers (inside the lane: only ExecAsync).

    /// <summary>The <c>git</c> arguments of <paramref name="step"/> (<c>--continue</c>, <c>--abort</c>,
    /// <c>--skip</c>) of <paramref name="operation"/>, with no editor (a continue would open one for the message) and no
    /// directory rename detection (each replays or puts back an auto-stash with git's merge machinery).</summary>
    internal static string[] SequencerArguments(RepoState.Operation operation, string step)
    {
        var verb = operation switch
        {
            RepoState.Operation.Merge => "merge",
            RepoState.Operation.Rebase => "rebase",
            RepoState.Operation.CherryPick => "cherry-pick",
            RepoState.Operation.Revert => "revert",
            RepoState.Operation.Am => "am",
            _ => throw new GitOperationError(GitOperationErrorKind.NoOperationInProgress),
        };
        return [.. NoDirectoryRenames, "-c", "core.editor=true", verb, step];
    }

    private static UndoJournal.Kind JournalKind(RepoState.Operation operation) => operation switch
    {
        RepoState.Operation.Rebase => UndoJournal.Kind.Rebase,
        RepoState.Operation.CherryPick => UndoJournal.Kind.CherryPick,
        RepoState.Operation.Revert => UndoJournal.Kind.Revert,
        RepoState.Operation.Am => UndoJournal.Kind.Am,
        _ => UndoJournal.Kind.Merge,
    };

    private static string[] MainlineFlags(int? mainline) => mainline switch
    {
        null => [],
        < 1 => throw new GitOperationError(
            GitOperationErrorKind.InvalidMainline, mainline.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        _ => ["-m", mainline.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)],
    };

    /// <summary>
    /// <see cref="RebaseAsync"/>'s body with the changes in the stash <paramref name="hash"/>: the tree is clean, so a
    /// failure leaves it as the stash push did and <see cref="RestoreAutostashAsync"/> pops the stash back. A clean trial
    /// apply is reset away too: the real one runs in <c>after</c>, once the journal has recorded the rebase.
    /// </summary>
    private async Task RebaseOrRollBackAsync(string upstream, string hash)
    {
        var original = (await ExecAsync(["rev-parse", "--verify", "HEAD"]).ConfigureAwait(false)).Text.Trim();
        try
        {
            await ExecAsync([.. NoDirectoryRenames, "rebase", "--end-of-options", upstream]).ConfigureAwait(false);
        }
        catch (GitError)
        {
            if (await OperationOrNoneAsync().ConfigureAwait(false) != RepoState.Operation.Rebase)
            {
                throw;
            }

            var stopped = await ConflictedOrNoneAsync().ConfigureAwait(false);
            await ExecAsync([.. NoDirectoryRenames, "rebase", "--abort"]).ConfigureAwait(false);
            throw GitOperationError.RebaseWouldConflict(stopped, localChanges: false);
        }

        var reference = await StashRefAsync(hash).ConfigureAwait(false);
        var clean = await AppliesCleanlyAsync([.. NoDirectoryRenames, "stash", "apply", "--index", "--end-of-options", reference])
            .ConfigureAwait(false);
        var paths = clean ? [] : await ConflictedOrNoneAsync().ConfigureAwait(false);
        await ExecAsync(clean ? ["reset", "-q", "--hard"] : ["reset", "-q", "--hard", "--end-of-options", original, "--"])
            .ConfigureAwait(false);
        if (!clean)
        {
            throw GitOperationError.RebaseWouldConflict(paths, localChanges: true);
        }
    }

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

    /// <summary>The conflicted paths, top-level relative; empty when git cannot tell.</summary>
    private async Task<IReadOnlyList<string>> ConflictedOrNoneAsync()
    {
        try
        {
            return await RepoState.ConflictedPathsAsync(Runner, Cwd, Env).ConfigureAwait(false);
        }
        catch (GitError)
        {
            return [];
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

    /// <summary>
    /// What a pick or revert of <paramref name="commit"/> writes: <c>&lt;c&gt;^&lt;m&gt; &lt;c&gt;</c>
    /// (<paramref name="mainline"/> the parent; a root commit: all its files) plus <c>HEAD &lt;c&gt;</c>. Its 3-way merge
    /// of base, ours (HEAD) and theirs (<c>&lt;c&gt;</c> and <c>&lt;c&gt;^&lt;m&gt;</c>, swapped for a revert) only
    /// writes a path where the three trees are not all equal (directory renames are off: see the header), and two of the
    /// three pairwise diffs name every such path: a file HEAD renamed (<c>A</c> to <c>d/B</c>) whose source the commit
    /// changes is written at the name only HEAD has, which <c>&lt;c&gt;^&lt;m&gt; &lt;c&gt;</c> alone misses.
    /// </summary>
    private async Task RequireCommitInsideAsync(string commit, int mainline)
    {
        await RequireDiffInsideAsync(
            $"{commit}^{mainline.ToString(System.Globalization.CultureInfo.InvariantCulture)}", commit).ConfigureAwait(false);
        await RequireDiffInsideAsync("HEAD", commit).ConfigureAwait(false);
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

    /// <summary>
    /// What a continue (or skip) of <paramref name="operation"/> writes after its stop: for a merge only the files of
    /// the auto-stash it puts back (else only a commit), nothing for a single stopped pick or revert (only a commit); a
    /// cherry-pick or revert sequence what each pick or revert of a commit left in <c>sequencer/todo</c> writes
    /// (<see cref="RequireCommitInsideAsync"/>, <c>m</c> from <c>sequencer/opts</c>); a rebase <c>HEAD
    /// &lt;orig-head&gt;</c> plus every file a commit of <c>&lt;onto&gt;..&lt;orig-head&gt;</c> touches, plus the files
    /// of its auto-stash; a <c>git am</c> the paths of every mail it has left and every file of HEAD and of the index
    /// (<see cref="RequireAmRestInsideAsync"/>).
    /// </summary>
    private async Task RequireRestInsideAsync(RepoState.Operation operation)
    {
        if (operation is RepoState.Operation.Merge or RepoState.Operation.Rebase)
        {
            await RequireAutostashInsideAsync().ConfigureAwait(false);
        }

        switch (operation)
        {
            case RepoState.Operation.CherryPick or RepoState.Operation.Revert:
                var sequencer = await GitPathsAsync(["sequencer/head", "sequencer/todo", "sequencer/opts"]).ConfigureAwait(false);
                if (!Path.Exists(sequencer[0]))
                {
                    return;
                }

                var mainline = await SequencerMainlineAsync(sequencer[2]).ConfigureAwait(false);
                foreach (var commit in TodoCommits(sequencer[1]))
                {
                    await RequireCommitInsideAsync(commit, mainline).ConfigureAwait(false);
                }

                return;
            case RepoState.Operation.Rebase:
                var (onto, origHead) = await RebaseHeadsAsync().ConfigureAwait(false);
                await RequireDiffInsideAsync("HEAD", origHead).ConfigureAwait(false);
                // The commits left to replay are among these.
                await RequireCommitsInsideAsync(onto, origHead).ConfigureAwait(false);
                return;
            case RepoState.Operation.Am:
                await RequireAmRestInsideAsync().ConfigureAwait(false);
                return;
        }
    }

    /// <summary>
    /// What an abort of <paramref name="operation"/> resets: the changed files, plus for a merge (or <c>git am</c>)
    /// <c>HEAD ORIG_HEAD</c> (when ORIG_HEAD exists), for a cherry-pick or revert sequence <c>HEAD
    /// &lt;sequencer/head&gt;</c> (they never write ORIG_HEAD; a single stopped pick or revert resets to HEAD), for a
    /// rebase <c>HEAD &lt;orig-head&gt;</c>. A <c>git am</c> with no ORIG_HEAD on a born HEAD is refused
    /// (<see cref="GitOperationErrorKind.Unsupported"/>): its abort then resets the index and files to the empty tree
    /// and deletes the branch. That is right only for an am begun on an unborn branch, which git cannot tell from a lost
    /// ORIG_HEAD once a patch has made a commit, so such an am is refused too (an unborn HEAD still goes through).
    /// </summary>
    private async Task RequireAbortInsideAsync(RepoState.Operation operation)
    {
        await RequireChangesInsideAsync().ConfigureAwait(false);
        if (operation is RepoState.Operation.Merge or RepoState.Operation.Rebase)
        {
            // A merge's or rebase's abort puts its auto-stash back.
            await RequireAutostashInsideAsync().ConfigureAwait(false);
        }

        switch (operation)
        {
            case RepoState.Operation.Merge or RepoState.Operation.Am:
                if (await ResolvesAsync("ORIG_HEAD").ConfigureAwait(false))
                {
                    await RequireDiffInsideAsync("HEAD", "ORIG_HEAD").ConfigureAwait(false);
                }
                else if (operation == RepoState.Operation.Am && await ResolvesAsync("HEAD").ConfigureAwait(false))
                {
                    throw new GitOperationError(GitOperationErrorKind.Unsupported, "aborting git am without ORIG_HEAD");
                }

                return;
            case RepoState.Operation.CherryPick or RepoState.Operation.Revert:
                var head = (await GitPathsAsync(["sequencer/head"]).ConfigureAwait(false))[0];
                if (Path.Exists(head))
                {
                    await RequireDiffInsideAsync("HEAD", ObjectIDIn(head)).ConfigureAwait(false);
                }

                return;
            case RepoState.Operation.Rebase:
                await RequireDiffInsideAsync("HEAD", (await RebaseHeadsAsync().ConfigureAwait(false)).OrigHead)
                    .ConfigureAwait(false);
                return;
        }
    }

    /// <summary>
    /// The files of the auto-stash a stopped merge or rebase holds (<c>MERGE_AUTOSTASH</c>,
    /// <c>rebase-merge/autostash</c>, <c>rebase-apply/autostash</c>), which its continue, skip or abort applies: every
    /// file the stash commit changes against each of its parents (<c>diff-tree -m</c>: its worktree against HEAD and
    /// against its index commit), plus every file of an untracked-files commit (<c>^3</c>) when it has one. An id that is
    /// not one is refused (<see cref="GitOperationErrorKind.InvalidObjectID"/>).
    /// </summary>
    private async Task RequireAutostashInsideAsync()
    {
        var top = (await UndoJournal.TopLevelAsync(this).ConfigureAwait(false)).Ops;
        foreach (var file in await GitPathsAsync(AutostashFiles).ConfigureAwait(false))
        {
            if (!Path.Exists(file))
            {
                continue;
            }

            var stash = ObjectIDIn(file);
            await top.RequireWritesInsideAsync(
                ["diff-tree", "-r", "-m", "--root", "--no-commit-id", "--name-only", "-z", "--no-renames", "--no-ext-diff",
                 "--no-relative", "--end-of-options", stash]).ConfigureAwait(false);
            if (await ResolvesAsync(stash + "^3").ConfigureAwait(false))
            {
                await top.RequireWritesInsideAsync(
                    ["--literal-pathspecs", "ls-tree", "-r", "--name-only", "-z", "--full-name", "--end-of-options",
                     stash + "^3"]).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The <c>onto</c> and <c>orig-head</c> of the rebase in progress (<c>rebase-merge/</c>, else
    /// <c>rebase-apply/</c>); refused with <see cref="GitOperationErrorKind.NoOperationInProgress"/> when there is
    /// none.</summary>
    private async Task<(string Onto, string OrigHead)> RebaseHeadsAsync()
    {
        var paths = await GitPathsAsync(["rebase-merge", "rebase-apply"]).ConfigureAwait(false);
        var folder = RepoState.RebaseFolder(paths[0], paths[1])
            ?? throw new GitOperationError(GitOperationErrorKind.NoOperationInProgress);
        return (ObjectIDIn(Path.Combine(folder, "onto")), ObjectIDIn(Path.Combine(folder, "orig-head")));
    }

    /// <summary>The <c>mainline</c> of a cherry-pick or revert sequence (its <c>opts</c> file at
    /// <paramref name="opts"/>), 1 without one.</summary>
    private async Task<int> SequencerMainlineAsync(string opts)
    {
        if (!Path.Exists(opts))
        {
            return 1;
        }

        var result = await ExecAsync(["config", "--file", opts, "--get", "options.mainline"], allowedExitCodes: [0, 1])
            .ConfigureAwait(false);
        var text = result.Text.Trim();
        if (result.ExitCode != 0 || text.Length == 0)
        {
            return 1;
        }

        return int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
            out var mainline) && mainline >= 1
            ? mainline
            : throw new GitOperationError(GitOperationErrorKind.InvalidMainline, text);
    }

    /// <summary>The commits of a sequencer <c>todo</c> file (<c>pick &lt;id&gt; …</c> / <c>revert &lt;id&gt; …</c>
    /// lines; blank and <c>#</c> lines skipped). Anything else is refused (<see cref="GitOperationErrorKind.Unsupported"/>,
    /// <see cref="GitOperationErrorKind.InvalidObjectID"/>), so no commit goes unchecked; a missing file too.</summary>
    private static List<string> TodoCommits(string todo)
    {
        string text;
        try
        {
            text = File.ReadAllText(todo);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new GitOperationError(GitOperationErrorKind.Unsupported, "a cherry-pick or revert without its to-do list");
        }

        var commits = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var fields = line.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2 || fields[0] is not ("pick" or "p" or "revert"))
            {
                throw new GitOperationError(GitOperationErrorKind.Unsupported, "a cherry-pick or revert to-do line Histq cannot read");
            }

            commits.Add(IsObjectID(fields[1])
                ? fields[1]
                : throw new GitOperationError(GitOperationErrorKind.InvalidObjectID, fields[1]));
        }

        return commits;
    }

    /// <summary>The object id on the first line of the git-dir file <paramref name="path"/>; refused
    /// (<see cref="GitOperationErrorKind.InvalidObjectID"/>) when it is missing or holds something else.</summary>
    private static string ObjectIDIn(string path) =>
        RepoState.FirstLine(path) is { } line && IsObjectID(line)
            ? line
            : throw new GitOperationError(GitOperationErrorKind.InvalidObjectID, Path.GetFileName(path));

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

    /// <summary>Config for a merge or rebase without Stash &amp; Rebase: git itself never stashes, applies or resets the
    /// local changes (<c>rebase.autoStash</c>, <c>merge.autoStash</c>), which no listing here covers.</summary>
    private static readonly string[] NoAutostash = ["-c", "rebase.autoStash=false", "-c", "merge.autoStash=false"];

    /// <summary>Config for every write that runs git's merge machinery: no directory rename detection, which (even at
    /// git's default, <c>conflict</c>) writes a file the other side adds in a folder our side renamed at a path no listing
    /// names (see the header).</summary>
    private static readonly string[] NoDirectoryRenames = ["-c", "merge.directoryRenames=false"];

    /// <summary>A two-revision listing (revisions follow, after <c>--end-of-options</c>): every path that differs, a
    /// rename as both paths, top-level relative.</summary>
    private static readonly string[] DiffListing =
        ["--literal-pathspecs", "diff", "--name-only", "-z", "--no-renames", "--no-ext-diff", "--no-relative"];
}
