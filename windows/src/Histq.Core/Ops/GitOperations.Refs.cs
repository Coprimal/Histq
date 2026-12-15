// Checkout (a local branch, a remote branch as a new tracking branch, a commit as a detached HEAD), local branches
// (create, rename, delete) and tags (create, lightweight or annotated, delete). Each public operation takes the write
// lane once and is journaled with the Mac kinds (checkout, createBranch, renameBranch, deleteBranch, createTag,
// deleteTag), so undo and redo cover it. The App calls none of these yet (phase 12 adds the checkout prompt and the
// branch and tag dialogs); the API is shaped for that prompt: AutostashMode is its Stash & Checkout / Carry Changes
// answer, or None for a clean worktree. CheckoutFilesAsync (files of a commit into the index and working tree) is the
// exception: a plain write in one lane, not journaled, as on the Mac.
//
// Safety: every name is checked by ValidateBranchNameAsync or ValidateTagNameAsync before git runs (existing names too:
// they become `refs/heads/<name>` / `refs/tags/<name>` for the guard and the journal), and every revision goes after
// `--end-of-options`. Every checkout first checks, inside its lane, every file it writes for a folder link (a junction,
// which Git for Windows takes for a plain folder, so git would write the files it points at): the files that differ
// between HEAD and the target (`diff-tree HEAD <target>`, a rename as both paths); a carried checkout also the files
// changed against HEAD; a Stash & Checkout also the untracked files `stash push -u` removes, all before the stash push.
//
// Ported from GitOperations.swift at 52c12c9 (checkout branch, tracking and commit 204-233, createBranch, renameBranch
// and deleteBranch 861-890, createTag and deleteTag 1560-1575), and checkoutFiles from GitOperations.swift at 888c259
// (239-243, requirePaths 1825-1830); the listing guard for the files a folder path holds (a listed path that is a
// folder link itself, a real folder holding one, or not UTF-8 refused too) and the refusal of `-` and `@{-N}` are new
// here (junctions).
using System.Text;

namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>What a checkout does with the worktree's local changes.</summary>
    public enum AutostashMode
    {
        /// <summary>The worktree is clean (the caller checked): a plain checkout.</summary>
        None,

        /// <summary>The changes go along as they are ("Carry Changes"): git stops, changing nothing, when they
        /// conflict with the target.</summary>
        Carry,

        /// <summary>The changes are stashed first (<c>stash push -u</c>) and put back on the target ("Stash &amp;
        /// Checkout"); when they do not come back cleanly they stay in the stash and the checkout throws
        /// <see cref="GitErrorKind.AutostashKept"/> naming it (the checkout itself happened).</summary>
        Stash,
    }

    // Checkout.

    /// <summary>
    /// Switches to the local branch <paramref name="branch"/>, with the local changes as <paramref name="autostash"/>
    /// says. Refused with <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it writes (or, with
    /// <see cref="AutostashMode.Stash"/>, stashes and removes) lies below a link.
    /// </summary>
    public async Task CheckoutAsync(string branch, AutostashMode autostash = AutostashMode.None, CancellationToken ct = default)
    {
        await ValidateBranchNameAsync(branch).ConfigureAwait(false);
        // The branch's commit, not the name: a tag or other ref of the same name would win in a revision.
        await CheckoutJournaledAsync(
            $"Checkout {branch}", "refs/heads/" + branch, autostash, [],
            ops => ops.ExecAsync(["checkout", "--end-of-options", branch, "--"]), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the local branch <paramref name="localName"/> tracking <paramref name="remoteBranch"/> (e.g.
    /// <c>origin/feature</c>) and switches to it, with the local changes as <paramref name="autostash"/> says (as
    /// <see cref="CheckoutAsync"/>). Undo deletes the new branch.
    /// </summary>
    public async Task CheckoutTrackingAsync(
        string remoteBranch, string localName, AutostashMode autostash = AutostashMode.None, CancellationToken ct = default)
    {
        await ValidateBranchNameAsync(localName).ConfigureAwait(false);
        await CheckoutJournaledAsync(
            $"Checkout {localName}", remoteBranch, autostash, ["refs/heads/" + localName],
            ops => ops.ExecAsync(["checkout", "--track", "-b", localName, "--end-of-options", remoteBranch, "--"]), ct)
            .ConfigureAwait(false);
    }

    /// <summary>Detaches HEAD at <paramref name="revision"/> (a commit id, tag or other revision), carrying the local
    /// changes (so their files are checked as for <see cref="AutostashMode.Carry"/>). Refused like
    /// <see cref="CheckoutAsync"/>.</summary>
    public Task CheckoutCommitAsync(string revision, CancellationToken ct = default) =>
        CheckoutJournaledAsync(
            $"Checkout {ShortRevision(revision)}", revision, AutostashMode.Carry, [],
            ops => ops.ExecAsync(["checkout", "--detach", "--end-of-options", revision, "--"]), ct);

    /// <summary>
    /// Replaces <paramref name="paths"/> (relative to <see cref="Cwd"/>, literal: no pathspec magic) in the index and
    /// working tree with their content at <paramref name="revision"/> (any revision, e.g. a stash's untracked files at
    /// <c>&lt;hash&gt;^3</c>). A plain write in one lane, not journaled (the App confirms first when a file has changes).
    /// Refused with <see cref="GitOperationErrorKind.PathInsideLink"/> when a path, or a file of the revision a folder
    /// path holds, lies below a link, or when such a file's path is itself a folder link or a real folder holding one
    /// (the forced checkout replaces it: <see cref="RequireReplacesInsideAsync"/>); with
    /// <see cref="GitOperationErrorKind.UnreadablePath"/> when a listed path is not UTF-8; with
    /// <see cref="GitOperationErrorKind.Unsupported"/> for a revision
    /// <c>-</c> or <c>@{-N}</c> (checkout and ls-tree read a previous branch differently).
    /// </summary>
    public Task CheckoutFilesAsync(IReadOnlyList<string> paths, string revision, CancellationToken ct = default)
    {
        RequirePaths(paths, Cwd);
        if (revision == "-" || revision.StartsWith("@{-", StringComparison.Ordinal))
        {
            throw new GitOperationError(GitOperationErrorKind.Unsupported, revision);
        }

        return LaneAsync(async ops =>
        {
            // The files the checkout writes: a folder path may hold a link its own path does not show. `checkout` takes a
            // local branch before a tag or other ref of the same name (a revision does not): the listing reads the tree it
            // writes. No `--`: ls-tree takes its first argument as the revision and would take a `--` for a path.
            var listed = revision;
            if (!revision.StartsWith("refs/", StringComparison.Ordinal)
                && (await ops.ExecAsync(["show-ref", "--verify", "--quiet", "refs/heads/" + revision], allowedExitCodes: [0, 1])
                    .ConfigureAwait(false)).ExitCode == 0)
            {
                listed = "refs/heads/" + revision;
            }

            await ops.RequireReplacesInsideAsync(
                ["--literal-pathspecs", "ls-tree", "-r", "-z", "--full-name", "--end-of-options", listed, .. paths])
                .ConfigureAwait(false);
            await ops.ExecAsync(["--literal-pathspecs", "checkout", "--end-of-options", revision, "--", .. paths])
                .ConfigureAwait(false);
        }, ct);
    }

    // Branches.

    /// <summary>Creates the branch <paramref name="name"/> at <paramref name="from"/> (a commit or branch);
    /// <paramref name="checkout"/> also switches to it (carrying the local changes; refused like
    /// <see cref="CheckoutAsync"/>). Undo deletes it.</summary>
    public async Task CreateBranchAsync(string name, string from, bool checkout = false, CancellationToken ct = default)
    {
        await ValidateBranchNameAsync(name).ConfigureAwait(false);
        await JournaledAsync(
            UndoJournal.Kind.CreateBranch, $"Create branch {name}", checkout ? UndoJournal.Mode.Carry : UndoJournal.Mode.Index,
            ops => checkout
                ? ops.ExecAsync(["checkout", "-b", name, "--end-of-options", from, "--"])
                : ops.ExecAsync(["branch", "--end-of-options", name, from]),
            refs: ["refs/heads/" + name],
            // The changed files too, as every carried checkout lists them (CheckoutJournaledAsync).
            guard: checkout ? ops => ops.RequireCheckoutInsideAsync(from, changes: true) : null,
            ct: ct).ConfigureAwait(false);
    }

    /// <summary>Renames the local branch <paramref name="name"/> to <paramref name="newName"/>. Undo names it back.</summary>
    public async Task RenameBranchAsync(string name, string newName, CancellationToken ct = default)
    {
        await ValidateBranchNameAsync(name).ConfigureAwait(false);
        await ValidateBranchNameAsync(newName).ConfigureAwait(false);
        await JournaledAsync(
            UndoJournal.Kind.RenameBranch, $"Rename branch {name} to {newName}", UndoJournal.Mode.Index,
            ops => ops.ExecAsync(["branch", "-m", "--end-of-options", name, newName]),
            refs: ["refs/heads/" + name, "refs/heads/" + newName], ct: ct).ConfigureAwait(false);
    }

    /// <summary>Deletes the local branch <paramref name="name"/>: <c>-d</c>, which git refuses for a branch not merged
    /// into its upstream or HEAD, or <c>-D</c> with <paramref name="force"/> ("Delete Anyway"). Undo puts it back at the
    /// same commit.</summary>
    public async Task DeleteBranchAsync(string name, bool force = false, CancellationToken ct = default)
    {
        await ValidateBranchNameAsync(name).ConfigureAwait(false);
        await JournaledAsync(
            UndoJournal.Kind.DeleteBranch, $"Delete branch {name}", UndoJournal.Mode.Index,
            ops => ops.ExecAsync(["branch", force ? "-D" : "-d", "--end-of-options", name]),
            refs: ["refs/heads/" + name], ct: ct).ConfigureAwait(false);
    }

    // Tags.

    /// <summary>A lightweight tag <paramref name="name"/> at <paramref name="at"/>, or an annotated one when
    /// <paramref name="message"/> is given (passed on stdin, kept as written). Undo deletes it; undo of a delete puts
    /// back the same ref value (an annotated tag's own object).</summary>
    public async Task CreateTagAsync(string name, string at, string? message = null, CancellationToken ct = default)
    {
        await ValidateTagNameAsync(name).ConfigureAwait(false);
        // No editor: `tag.gpgSign` (or `tag.forceSignAnnotated`) makes git sign the tag and ask for a message.
        await JournaledAsync(
            UndoJournal.Kind.CreateTag, $"Create tag {name}", UndoJournal.Mode.Index,
            ops => message is null
                ? ops.ExecAsync(["-c", "core.editor=true", "tag", "--end-of-options", name, at])
                : ops.ExecAsync(
                    ["-c", "core.editor=true", "tag", "-a", "--file=-", "--end-of-options", name, at],
                    Encoding.UTF8.GetBytes(message)),
            refs: ["refs/tags/" + name], ct: ct).ConfigureAwait(false);
    }

    /// <summary>Deletes the tag <paramref name="name"/>. Undo puts it back.</summary>
    public async Task DeleteTagAsync(string name, CancellationToken ct = default)
    {
        await ValidateTagNameAsync(name).ConfigureAwait(false);
        await JournaledAsync(
            UndoJournal.Kind.DeleteTag, $"Delete tag {name}", UndoJournal.Mode.Index,
            ops => ops.ExecAsync(["tag", "-d", "--end-of-options", name]),
            refs: ["refs/tags/" + name], ct: ct).ConfigureAwait(false);
    }

    // Helpers.

    /// <summary>
    /// A checkout journaled as <see cref="UndoJournal.Kind.Checkout"/> (carry mode) to <paramref name="target"/> (the
    /// revision the listing reads, resolving to the commit <paramref name="body"/> lands on). Its guard checks the
    /// files it writes, plus with <see cref="AutostashMode.Carry"/> the changed files, plus with
    /// <see cref="AutostashMode.Stash"/> the files <c>stash push -u</c> removes; with <see cref="AutostashMode.Stash"/>
    /// the changes are saved after the guard and put back after the body (<see cref="RestoreAutostashAsync"/>).
    /// </summary>
    private Task CheckoutJournaledAsync(
        string title, string target, AutostashMode autostash, IReadOnlyList<string> refs, Func<GitOperations, Task> body,
        CancellationToken ct)
    {
        var stash = autostash == AutostashMode.Stash;
        return JournaledAsync(
            UndoJournal.Kind.Checkout, title, UndoJournal.Mode.Carry, body, refs: refs,
            guard: async ops =>
            {
                if (stash)
                {
                    // The untracked and changed files: before `stash push -u` removes them.
                    await ops.RequireStashPushInsideAsync().ConfigureAwait(false);
                }

                await ops.RequireCheckoutInsideAsync(target, changes: autostash == AutostashMode.Carry).ConfigureAwait(false);
            },
            before: stash ? ops => ops.SaveAutostashAsync() : null,
            after: stash ? (ops, saved, error) => ops.RestoreAutostashAsync(saved, error) : null,
            ct: ct);
    }

    /// <summary>
    /// Inside the lane, before a checkout to <paramref name="target"/>: refuses with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it writes lies below a link: every file that
    /// differs between HEAD and the target (the local branch <c>refs/heads/&lt;target&gt;</c> when there is one) (<c>diff-tree -r HEAD &lt;target&gt;</c>, no renames, so a rename source is
    /// listed too; on an unborn HEAD every file of the target). <paramref name="changes"/>: also every file changed
    /// against HEAD, staged or not (on an unborn HEAD every file of the index), which a carried checkout takes along.
    /// Both run from the top level (top-level relative, whole worktree).
    /// </summary>
    private async Task RequireCheckoutInsideAsync(string target, bool changes)
    {
        var top = (await UndoJournal.TopLevelAsync(this).ConfigureAwait(false)).Ops;
        // `checkout` takes a local branch before a tag or other ref of the same name (a revision does not): the listing
        // reads the commit it lands on.
        var branch = "refs/heads/" + target;
        if (!target.StartsWith("refs/", StringComparison.Ordinal)
            && (await ExecAsync(["show-ref", "--verify", "--quiet", branch], allowedExitCodes: [0, 1]).ConfigureAwait(false))
            .ExitCode == 0)
        {
            target = branch;
        }

        var born = (await ExecAsync(["rev-parse", "-q", "--verify", "HEAD^{commit}"], allowedExitCodes: [0, 1])
            .ConfigureAwait(false)).ExitCode == 0;
        // `--` after diff-tree's revisions: a target named like a file is still read as a revision (ls-tree always takes
        // its first argument as one, and would take a `--` for a path).
        await top.RequireWritesInsideAsync(born
            ? ["--literal-pathspecs", "diff-tree", "-r", "--name-only", "-z", "--no-renames", "--no-ext-diff", "--no-relative",
               "--end-of-options", "HEAD", target, "--"]
            : ["--literal-pathspecs", "ls-tree", "-r", "--name-only", "-z", "--full-name", "--end-of-options", target])
            .ConfigureAwait(false);
        if (changes)
        {
            // `:/`: the whole index (pathspec magic, so no `--literal-pathspecs`).
            await top.RequireWritesInsideAsync(born ? ChangedListing : ["ls-files", "-z", "--full-name", "--", ":/"])
                .ConfigureAwait(false);
        }
    }
}
