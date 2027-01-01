// All of this runs in the Rust core (OPERATIONS in histq_core.h; core/histq-core/src/ops/refs.rs and guards.rs), which
// does what is said below and records it in the undo journal.
//
// Checkout (a local branch, a remote branch as a new tracking branch, a commit as a detached HEAD), local branches
// (create, rename, delete) and tags (create, lightweight or annotated, delete). Each public operation takes the write
// lane once and is journaled with the Mac kinds (checkout, createBranch, renameBranch, deleteBranch, createTag,
// deleteTag), so undo and redo cover it. The App calls none of these yet (phase 12 adds the checkout prompt and the
// branch and tag dialogs); the API is shaped for that prompt: AutostashMode is its Stash & Checkout / Carry Changes
// answer, or None for a clean worktree. CheckoutFilesAsync (files of a commit into the index and working tree) is the
// exception: a plain write in one lane, not journaled, as on the Mac.
//
// Safety: every name is checked as ValidateBranchNameAsync and ValidateTagNameAsync do, before git runs (existing names
// too: they become `refs/heads/<name>` / `refs/tags/<name>` for the guard and the journal), and every revision goes after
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
    public Task CheckoutAsync(string branch, AutostashMode autostash = AutostashMode.None, CancellationToken ct = default) =>
        RunCheckoutAsync(new { branch }, autostash, ct);

    /// <summary>
    /// Creates the local branch <paramref name="localName"/> tracking <paramref name="remoteBranch"/> (e.g.
    /// <c>origin/feature</c>) and switches to it, with the local changes as <paramref name="autostash"/> says (as
    /// <see cref="CheckoutAsync"/>). Undo deletes the new branch.
    /// </summary>
    public Task CheckoutTrackingAsync(
        string remoteBranch, string localName, AutostashMode autostash = AutostashMode.None, CancellationToken ct = default) =>
        RunCheckoutAsync(new { tracking = new { branch = remoteBranch, name = localName } }, autostash, ct);

    /// <summary>Detaches HEAD at <paramref name="revision"/> (a commit id, tag or other revision), carrying the local
    /// changes (so their files are checked as for <see cref="AutostashMode.Carry"/>). Refused like
    /// <see cref="CheckoutAsync"/>.</summary>
    public Task CheckoutCommitAsync(string revision, CancellationToken ct = default) =>
        RunCheckoutAsync(new { commit = revision }, AutostashMode.Carry, ct);

    /// <param name="target"><c>TARGET</c> of histq_core.h.</param>
    private Task RunCheckoutAsync(object target, AutostashMode autostash, CancellationToken ct) =>
        WriteOpAsync(
            "ops.checkout",
            new()
            {
                ["target"] = target,
                ["autostash"] = autostash switch
                {
                    AutostashMode.Carry => "carry",
                    AutostashMode.Stash => "stash",
                    _ => "none",
                },
            }, ct);

    /// <summary>
    /// Replaces <paramref name="paths"/> (relative to <see cref="Cwd"/>, literal: no pathspec magic) in the index and
    /// working tree with their content at <paramref name="revision"/> (any revision, e.g. a stash's untracked files at
    /// <c>&lt;hash&gt;^3</c>). A plain write in one lane, not journaled (the App confirms first when a file has changes).
    /// Refused with <see cref="GitOperationErrorKind.PathInsideLink"/> when a path, or a file of the revision a folder
    /// path holds, lies below a link, or when such a file's path is itself a folder link or a real folder holding one
    /// (the forced checkout replaces it); with
    /// <see cref="GitOperationErrorKind.UnreadablePath"/> when a listed path is not UTF-8; with
    /// <see cref="GitOperationErrorKind.Unsupported"/> for a revision
    /// <c>-</c> or <c>@{-N}</c> (checkout and ls-tree read a previous branch differently).
    /// </summary>
    public Task CheckoutFilesAsync(IReadOnlyList<string> paths, string revision, CancellationToken ct = default) =>
        WriteOpAsync("ops.checkout_files", new() { ["paths"] = RequireText(paths), ["revision"] = revision }, ct);

    // Branches.

    /// <summary>Creates the branch <paramref name="name"/> at <paramref name="from"/> (a commit or branch);
    /// <paramref name="checkout"/> also switches to it (carrying the local changes; refused like
    /// <see cref="CheckoutAsync"/>). Undo deletes it.</summary>
    public Task CreateBranchAsync(string name, string from, bool checkout = false, CancellationToken ct = default) =>
        WriteOpAsync(
            "ops.create_branch", new() { ["name"] = name, ["from"] = from, ["checkout"] = checkout }, ct);

    /// <summary>Renames the local branch <paramref name="name"/> to <paramref name="newName"/>. Undo names it back.</summary>
    public Task RenameBranchAsync(string name, string newName, CancellationToken ct = default) =>
        WriteOpAsync("ops.rename_branch", new() { ["name"] = name, ["new_name"] = newName }, ct);

    /// <summary>Deletes the local branch <paramref name="name"/>: <c>-d</c>, which git refuses for a branch not merged
    /// into its upstream or HEAD, or <c>-D</c> with <paramref name="force"/> ("Delete Anyway"). Undo puts it back at the
    /// same commit.</summary>
    public Task DeleteBranchAsync(string name, bool force = false, CancellationToken ct = default) =>
        WriteOpAsync("ops.delete_branch", new() { ["name"] = name, ["force"] = force }, ct);

    // Tags.

    /// <summary>A lightweight tag <paramref name="name"/> at <paramref name="at"/>, or an annotated one when
    /// <paramref name="message"/> is given (passed on stdin, kept as written). Undo deletes it; undo of a delete puts
    /// back the same ref value (an annotated tag's own object).</summary>
    public Task CreateTagAsync(string name, string at, string? message = null, CancellationToken ct = default) =>
        WriteOpAsync(
            "ops.create_tag", new() { ["name"] = name, ["at"] = at, ["has_message"] = message is not null }, ct,
            message is null ? null : Encoding.UTF8.GetBytes(message));

    /// <summary>Deletes the tag <paramref name="name"/>. Undo puts it back.</summary>
    public Task DeleteTagAsync(string name, CancellationToken ct = default) =>
        WriteOpAsync("ops.delete_tag", new() { ["name"] = name }, ct);
}
