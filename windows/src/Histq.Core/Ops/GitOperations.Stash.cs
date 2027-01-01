// The stash operations: push (everything, or only some paths; untracked files too), apply, pop, drop, and Apply This
// File. All of these run in the Rust core (OPERATIONS in histq_core.h; core/histq-core/src/ops/stash.rs), which names a
// stash by its commit hash, checks every file git could write or remove for a folder link (a junction, which Git for
// Windows takes for a plain folder) before git writes, and records a push, apply, pop or drop as its own stash entry.
// Apply This File is not journaled. Each takes the write lane once.
//
// StashWorktreeReader.cs reads the stashes.
namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>What a <c>stash apply</c> or <c>pop</c> did.</summary>
    /// <param name="Applied">It applied without conflicts. false: it left conflicted files to resolve (a pop then kept
    /// the stash).</param>
    /// <param name="Undoable">Undo can take it back: the journal recorded it.</param>
    public sealed record StashApplyOutcome(bool Applied, bool Undoable);

    /// <summary>
    /// Stashes the working tree, the index and the untracked files (<c>stash push -u</c>). With
    /// <paramref name="paths"/> (relative to <see cref="Cwd"/>, matched literally), only their changes leave the working
    /// tree (git still records the whole index in the stash). Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a file it would stash and remove lies below a link. Undo
    /// puts the touched paths back as they were and drops the stash; a push with nothing to stash records nothing. Throws
    /// <see cref="GitErrorKind.AutostashKept"/> when it stashed something and then failed, and when it ended a stopped
    /// merge whose auto-stash is a stash of its own now.
    /// </summary>
    public Task StashPushAsync(string? message = null, IReadOnlyList<string>? paths = null, CancellationToken ct = default) =>
        WriteOpAsync(
            "ops.stash_push",
            new() { ["message"] = message, ["paths"] = paths is { Count: > 0 } ? RequireText(paths) : null }, ct);

    /// <summary>Applies the stash whose commit is <paramref name="hash"/> and keeps it. Throws
    /// <see cref="GitOperationErrorKind.StashNotFound"/> when it is no longer listed. Undo puts the paths it touched back
    /// as they were.</summary>
    public Task<StashApplyOutcome> StashApplyAsync(string hash, CancellationToken ct = default) =>
        StashApplyAsync(hash, pop: false, ct);

    /// <summary>Applies the stash whose commit is <paramref name="hash"/> and drops it when it applied cleanly (a
    /// conflicting pop keeps it). Undo puts the paths it touched back as they were and stores the stash back.</summary>
    public Task<StashApplyOutcome> StashPopAsync(string hash, CancellationToken ct = default) =>
        StashApplyAsync(hash, pop: true, ct);

    private Task<StashApplyOutcome> StashApplyAsync(string hash, bool pop, CancellationToken ct) => WriteOpAsync(
        "ops.stash_apply", new() { ["hash"] = hash, ["pop"] = pop }, reply => reply.Decode<StashApplyOutcome>(), ct);

    /// <summary>Drops the stash whose commit is <paramref name="hash"/>. Throws
    /// <see cref="GitOperationErrorKind.StashNotFound"/> when it is no longer listed. Undo stores it back at the top,
    /// with its message.</summary>
    public Task StashDropAsync(string hash, CancellationToken ct = default) =>
        WriteOpAsync("ops.stash_drop", new() { ["hash"] = hash }, ct);

    /// <summary>
    /// "Apply This File": writes <paramref name="path"/> (relative to <see cref="Cwd"/>) as the stash
    /// <paramref name="hash"/> (a full id) has it into the working tree, or removes it when the stash has none; the index
    /// stays. <paramref name="untracked"/>: from the stash's untracked-files commit (<c>&lt;hash&gt;^3</c>). Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when the path, a file of the stash below it or a tracked file
    /// below it the stash lacks lies below a link. Not journaled.
    /// </summary>
    public Task StashRestoreFileAsync(string hash, string path, bool untracked, CancellationToken ct = default) =>
        WriteOpAsync(
            "ops.stash_restore_file",
            new() { ["hash"] = hash, ["path"] = RequireText([path])[0], ["untracked"] = untracked }, ct);
}
