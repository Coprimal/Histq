// The stash operations: push (everything, or only some paths; untracked files too), apply, pop, drop, and Apply This
// File. A stash is named by its commit hash; its `stash@{n}` is looked up inside the lane, so no other write can move it
// in between. Each public operation takes the write lane once; the journal records a push, apply, pop or drop as its own
// stash entry (UndoJournal.Stash.cs), Apply This File is not journaled (as on the Mac).
//
// Safety: before git writes, the lane checks every file it could write or remove for a folder link (a junction, which
// Git for Windows takes for a plain folder): a push the untracked and changed files, an apply or pop the files the stash
// holds and the paths the index changed since its base (renames), Apply This File the path and the files below it that
// it writes or removes.
//
// The auto-stash of a Stash & Rebase (GitOperations.History.cs) is saved and put back here too, inside the rebase's lane:
// it is not journaled as a stash entry (the rebase's entry covers the operation), and a stash that did not come back
// cleanly is never dropped (GitError.AutostashKept names it). That of a checkout is the core's.
//
// Ported from GitOperations.swift at 52c12c9 (stashPush 1398-1406, StashApplyOutcome 1408-1414, stashPop and stashApply
// 1416-1426, stashDrop 1428-1440, stashRestoreFile 1442-1448, stashRef 1471-1478; stashList 1480-1486 is
// UndoJournal.StashListAsync, stashTop 1488-1492 is StashTopAsync; saveAutostash, restoreAutostash and appliesCleanly
// 1495-1545). StashWorktreeReader.swift 1-143 needed no port
// here: StashWorktreeReader.cs already reads the stashes, and the session reads a stash's untracked files from `^3`.
using System.Globalization;

namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>What a <c>stash apply</c> or <c>pop</c> did.</summary>
    /// <param name="Applied">It applied without conflicts. false: it left conflicted files to resolve (a pop then kept
    /// the stash).</param>
    /// <param name="Undoable">Undo can take it back: the journal recorded it
    /// (<see cref="UndoJournal.FinishStashApplyAsync"/>).</param>
    public sealed record StashApplyOutcome(bool Applied, bool Undoable);

    /// <summary>
    /// Stashes the working tree, the index and the untracked files (<c>stash push -u</c>). With
    /// <paramref name="paths"/> (relative to <see cref="Cwd"/>, matched literally), only their changes leave the working
    /// tree (git still records the whole index in the stash). Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it would stash and remove lies below a link. Undo
    /// puts the touched paths back as they were and drops the stash; a push with nothing to stash records nothing.
    /// </summary>
    public Task StashPushAsync(string? message = null, IReadOnlyList<string>? paths = null, CancellationToken ct = default)
    {
        string[] args = message is null ? ["stash", "push", "-u"] : ["stash", "push", "-u", $"--message={message}"];
        if (paths is not { Count: > 0 })
        {
            return StashSaveJournaledAsync(ops => ops.ExecAsync(args), ops => ops.RequireStashPushInsideAsync(), ct);
        }

        return StashSaveJournaledAsync(
            async ops =>
            {
                // From the top level with top-level paths: from a subfolder, `--literal-pathspecs stash push` saves the
                // stash and then fails to remove the changes (git 2.54), leaving them in both places.
                var (top, prefix) = await UndoJournal.TopLevelAsync(ops).ConfigureAwait(false);
                await top.ExecAsync(["--literal-pathspecs", .. args, "--", .. paths.Select(path => prefix + path)])
                    .ConfigureAwait(false);
            },
            ops => ops.RequireStashPushInsideAsync(paths), ct);
    }

    /// <summary>Applies the stash whose commit is <paramref name="hash"/> and keeps it. Throws
    /// <see cref="GitOperationErrorKind.StashNotFound"/> when it is no longer listed. Undo puts the paths it touched back
    /// as they were.</summary>
    public Task<StashApplyOutcome> StashApplyAsync(string hash, CancellationToken ct = default) =>
        StashApplyJournaledAsync("apply", hash, ct);

    /// <summary>Applies the stash whose commit is <paramref name="hash"/> and drops it when it applied cleanly (a
    /// conflicting pop keeps it). Undo puts the paths it touched back as they were and stores the stash back.</summary>
    public Task<StashApplyOutcome> StashPopAsync(string hash, CancellationToken ct = default) =>
        StashApplyJournaledAsync("pop", hash, ct);

    /// <summary>Drops the stash whose commit is <paramref name="hash"/>. Throws
    /// <see cref="GitOperationErrorKind.StashNotFound"/> when it is no longer listed. Undo stores it back at the top,
    /// with its message.</summary>
    public Task StashDropAsync(string hash, CancellationToken ct = default) =>
        LaneAsync(async ops =>
        {
            var stashes = await UndoJournal.StashListAsync(ops).ConfigureAwait(false);
            var position = stashes.FindIndex(stash => stash.Hash == hash);
            if (position < 0)
            {
                throw new GitOperationError(GitOperationErrorKind.StashNotFound, hash);
            }

            await ops.ExecAsync(["stash", "drop", "--end-of-options", StashSelector(position)]).ConfigureAwait(false);
            ops.Journal?.RecordStash(
                UndoJournal.Kind.StashDrop, "Drop stash", new UndoJournal.StashRef(hash, stashes[position].Message), null);
        }, ct);

    /// <summary>
    /// "Apply This File": writes <paramref name="path"/> (relative to <see cref="Cwd"/>) as the stash
    /// <paramref name="hash"/> has it into the working tree; the index stays. <paramref name="untracked"/>: from the
    /// stash's untracked-files commit (<c>&lt;hash&gt;^3</c>). Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when the path, a file of the stash below it or a tracked file
    /// below it the stash lacks lies below a link. Not journaled.
    /// </summary>
    public Task StashRestoreFileAsync(string hash, string path, bool untracked, CancellationToken ct = default)
    {
        // A full id, as the stash list gives (apply, pop and drop match it against `%H`).
        if (!UndoJournal.IsFullObjectID(hash))
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidObjectID, hash);
        }

        var source = untracked ? hash + "^3" : hash;
        return LaneAsync(async ops =>
        {
            RequirePaths([path], ops.Cwd);
            // A literal pathspec still matches a folder: every file of the stash it writes is checked, and every file of
            // the index below it (`restore` without overlay removes one the stash lacks).
            await ops.RequireWritesInsideAsync(
                ["--literal-pathspecs", "ls-tree", "-r", "--name-only", "-z", "--full-name", source, "--", path])
                .ConfigureAwait(false);
            await ops.RequireWritesInsideAsync(["--literal-pathspecs", "ls-files", "-z", "--full-name", "--", path])
                .ConfigureAwait(false);
            await ops.ExecAsync(["--literal-pathspecs", "restore", $"--source={source}", "--worktree", "--", path])
                .ConfigureAwait(false);
        }, ct);
    }

    // Inside the lane (only ExecAsync, never another public operation): the auto-stash and the Stash & Rebase trial
    // (phase 11) use these too.

    /// <summary><c>stash@{n}</c> of the stash whose commit is <paramref name="hash"/>, from <c>stash list</c> (git takes
    /// no bare hash as a stash reference); <see cref="GitOperationErrorKind.StashNotFound"/> when it is not listed.
    /// Inside the lane, so the position cannot go stale.</summary>
    internal async Task<string> StashRefAsync(string hash)
    {
        var stashes = await UndoJournal.StashListAsync(this).ConfigureAwait(false);
        var position = stashes.FindIndex(stash => stash.Hash == hash);
        return position < 0
            ? throw new GitOperationError(GitOperationErrorKind.StashNotFound, hash)
            : StashSelector(position);
    }

    /// <summary>
    /// Refuses with <see cref="GitOperationErrorKind.PathInsideLink"/> when a file a <c>stash push -u</c> stashes and
    /// removes lies below a link: the untracked files (<c>ls-files --others</c>, file by file, never a collapsed
    /// <c>dir/</c>) and the files changed against HEAD (staged or not, a rename as both paths). Without
    /// <paramref name="paths"/> both listings cover the whole worktree, run from the top level; with them (relative to
    /// <see cref="Cwd"/>), the paths themselves are checked first and both listings are limited to them.
    /// </summary>
    internal async Task RequireStashPushInsideAsync(IReadOnlyList<string>? paths = null)
    {
        var changed = ChangedListing;
        if (paths is not { Count: > 0 })
        {
            var top = (await UndoJournal.TopLevelAsync(this).ConfigureAwait(false)).Ops;
            // `:/`: the whole worktree (pathspec magic, so no `--literal-pathspecs`).
            await top.RequireWritesInsideAsync(
                ["ls-files", "--others", "--exclude-standard", "-z", "--full-name", "--", ":/"]).ConfigureAwait(false);
            await top.RequireWritesInsideAsync(changed).ConfigureAwait(false);
            return;
        }

        RequirePaths(paths, Cwd);
        await RequireWritesInsideAsync(
            ["--literal-pathspecs", "ls-files", "--others", "--exclude-standard", "-z", "--full-name", "--", .. paths])
            .ConfigureAwait(false);
        await RequireWritesInsideAsync([.. changed, .. paths]).ConfigureAwait(false);
    }

    /// <summary>Refuses with <see cref="GitOperationErrorKind.PathInsideLink"/> when a file an apply or pop of the stash
    /// <paramref name="hash"/> (a full object id git listed) writes lies below a link: <c>&lt;hash&gt;^1 &lt;hash&gt;</c>
    /// plus the files of its <c>^3</c> untracked-files commit, and every path the index changed since
    /// <c>&lt;hash&gt;^1</c>: the merge follows file renames (each file of a renamed folder too; directory rename
    /// detection, which would move a file the stash adds, is off) between the stash's base and the index, so an edit can
    /// land on a path the stash never named.</summary>
    internal async Task RequireStashWritesInsideAsync(string hash)
    {
        var top = (await UndoJournal.TopLevelAsync(this).ConfigureAwait(false)).Ops;
        RequireInside(top.Cwd, await UndoJournal.StashTouchedAsync(hash, index: false, top).ConfigureAwait(false));
        // Against the index, which the merge takes as its side (a staged rename counts; an unborn HEAD needs no case).
        await top.RequireWritesInsideAsync(
            ["diff", "--cached", "--name-only", "-z", "--no-renames", "--no-ext-diff", "--no-relative", $"{hash}^1", "--"])
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The auto-stash save, for <see cref="JournaledAsync"/>'s <c>before</c>: <c>stash push -u</c> (<c>-u</c> only with
    /// <paramref name="includeUntracked"/>; Stash &amp; Rebase leaves the untracked files where they are). Returns the new
    /// stash's hash; null when there was nothing to save (an empty push leaves <c>refs/stash</c> as it was, so nothing is
    /// put back later). Its caller's guard checked the files it stashes first (<see cref="RequireStashPushInsideAsync"/>
    /// with <c>-u</c>, the changed files without). A push that fails after
    /// saving a stash throws <see cref="GitErrorKind.AutostashKept"/> naming it. Inside the lane.
    /// </summary>
    internal async Task<string?> SaveAutostashAsync(bool includeUntracked = true)
    {
        var top = await StashTopAsync().ConfigureAwait(false);
        try
        {
            await ExecAsync(includeUntracked ? ["stash", "push", "-u"] : ["stash", "push"]).ConfigureAwait(false);
        }
        catch (GitError)
        {
            // A push that saved the stash and then failed (a locked HEAD after the files were reset) may have left the
            // changes only in the stash: name it.
            if (await StashTopAsync().ConfigureAwait(false) is { } kept && kept != top)
            {
                throw GitError.AutostashKept(kept);
            }

            throw;
        }

        var saved = await StashTopAsync().ConfigureAwait(false);
        return saved == top ? null : saved;
    }

    /// <summary>
    /// The auto-stash restore, for <see cref="JournaledAsync"/>'s <c>after</c>, of the stash <paramref name="hash"/>
    /// (null: nothing was saved). When the operation failed (<paramref name="failure"/>), <c>stash pop --index</c> (the
    /// tree is as the push left it). Else <c>stash apply --index</c>, and only when git refused before changing anything
    /// (status as before, e.g. "Conflicts in index") one plain <c>stash apply</c>. Only a clean <c>--index</c> apply
    /// (exit 0, nothing unmerged) drops the stash; every other way out keeps it and throws
    /// <see cref="GitErrorKind.AutostashKept"/> naming it (a plain apply ignores the stashed index, so staged-only content
    /// would exist only in the stash). Inside the lane.
    /// </summary>
    internal async Task RestoreAutostashAsync(string? hash, Exception? failure)
    {
        if (hash is null)
        {
            return;
        }

        // Every way out but a clean restore names the stash: the changes may be nowhere else.
        string reference;
        try
        {
            reference = await StashRefAsync(hash).ConfigureAwait(false);
        }
        catch (Exception error) when (error is GitError or GitOperationError)
        {
            throw GitError.AutostashKept(hash);
        }

        if (failure is not null)
        {
            if (!await AppliesCleanlyAsync([.. NoDirectoryRenames, "stash", "pop", "--index", "--end-of-options", reference])
                    .ConfigureAwait(false))
            {
                throw GitError.AutostashKept(hash);
            }

            return;
        }

        string[] status = ["status", "--porcelain=v1", "-z", "--untracked-files=all"];
        var before = await TextOrNullAsync(status).ConfigureAwait(false);
        if (await AppliesCleanlyAsync([.. NoDirectoryRenames, "stash", "apply", "--index", "--end-of-options", reference])
                .ConfigureAwait(false))
        {
            if (await TextOrNullAsync(["stash", "drop", "--end-of-options", reference]).ConfigureAwait(false) is null)
            {
                throw GitError.AutostashKept(hash);
            }

            return;
        }

        if (before is not null && await TextOrNullAsync(status).ConfigureAwait(false) == before)
        {
            await TextOrNullAsync([.. NoDirectoryRenames, "stash", "apply", "--end-of-options", reference])
                .ConfigureAwait(false);
        }

        throw GitError.AutostashKept(hash);
    }

    /// <summary>Runs a <c>stash apply</c> or <c>pop</c>: true only when it exited 0 and a successful read finds no
    /// unmerged entry anywhere in the worktree (a failed read counts as unclean, so the stash is kept).</summary>
    private async Task<bool> AppliesCleanlyAsync(IReadOnlyList<string> args) =>
        await TextOrNullAsync(args).ConfigureAwait(false) is not null
        && await TextOrNullAsync(["ls-files", "--unmerged", "--", ":/"]).ConfigureAwait(false) is { Length: 0 };

    /// <summary>The output of one command, or null when git failed.</summary>
    private async Task<string?> TextOrNullAsync(IReadOnlyList<string> args)
    {
        try
        {
            return (await ExecAsync(args).ConfigureAwait(false)).Text;
        }
        catch (GitError)
        {
            return null;
        }
    }

    /// <summary>Every path changed against HEAD, staged or not (a rename as both paths), top-level relative: run it on
    /// the top-level operations; paths may follow its <c>--</c>.</summary>
    private static readonly string[] ChangedListing =
        ["--literal-pathspecs", "diff", "--name-only", "-z", "--no-renames", "--no-ext-diff", "--no-relative", "HEAD", "--"];

    /// <summary>Whether the index has unmerged entries anywhere in the worktree (<c>:/</c>, also when
    /// <see cref="Cwd"/> is a subfolder); false when git cannot tell.</summary>
    private async Task<bool> HasUnmergedAsync()
    {
        try
        {
            return (await ExecAsync(["ls-files", "--unmerged", "--", ":/"]).ConfigureAwait(false)).Text.Length > 0;
        }
        catch (GitError)
        {
            return false;
        }
    }

    private static string StashSelector(int position) =>
        string.Create(CultureInfo.InvariantCulture, $"stash@{{{position}}}");
}
