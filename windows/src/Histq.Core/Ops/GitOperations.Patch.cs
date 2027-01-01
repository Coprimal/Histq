// Applying a patch: to the working tree (`git apply`, not journaled), or a mail series as commits (`git am --3way`,
// journaled as `am`). Both run in the Rust core (OPERATIONS in histq_core.h; core/histq-core/src/ops/patch.rs) and take
// the write lane once. A patch is untrusted input: the core checks it as PatchFile.Validate does, and then every path
// that git could write for a folder link (a junction, which Git for Windows takes for a plain folder).
namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>What <see cref="ApplyPatchToWorkingTreeAsync"/> did.</summary>
    public enum PatchApplyOutcome
    {
        /// <summary>Plain <c>git apply</c>: the changes are unstaged, new files untracked.</summary>
        Applied,

        /// <summary><c>git apply --3way</c> merged it cleanly: the result is staged.</summary>
        Merged,

        /// <summary><c>git apply --3way</c> left conflicted files (unmerged stages) to resolve.</summary>
        Conflicts,
    }

    /// <summary>
    /// Applies <paramref name="patch"/> (a diff or a mail series, on stdin) to the working tree from the worktree's top
    /// level, not journaled: plain <c>apply</c> when <c>apply --check</c> passes, else <c>apply --3way</c>. Its exit 1
    /// means conflicts or a refusal (nothing written), so the outcome comes from the unmerged paths before and after; a
    /// refusal throws <see cref="GitError"/> with the tree unchanged. Throws <see cref="PatchFile.InputError"/> as
    /// <see cref="PatchFile.Validate"/> does, and <see cref="GitOperationErrorKind.PathInsideLink"/> when a path of the
    /// patch lies below a link.
    /// </summary>
    public Task<PatchApplyOutcome> ApplyPatchToWorkingTreeAsync(byte[] patch, CancellationToken ct = default) =>
        WriteOpAsync(
            "ops.apply_patch", [],
            reply => Enum.Parse<PatchApplyOutcome>(reply.Decode<Ended>().Outcome, ignoreCase: true), ct, patch);

    /// <summary>The reply of an op that can end well in more than one way.</summary>
    private sealed record Ended(string Outcome);

    /// <summary>
    /// Applies the mail series <paramref name="patch"/> (<paramref name="count"/> patches, on stdin) as commits with
    /// <c>git am --3way</c> from the worktree's top level, journaled as <see cref="UndoJournal.Kind.Am"/> (carry: the
    /// local changes stay). A conflict throws (<see cref="GitErrorKind.Conflict"/>) and leaves the am session for
    /// continue, skip or abort, pending in the journal like a stopped cherry-pick. A stop without conflicts (a patch
    /// that does not apply) is aborted before the error is rethrown, only when no operation was in progress before, am
    /// is in progress now and nothing is unmerged, so an am started elsewhere is never thrown away (<c>am --abort</c>
    /// keeps unrelated local changes). Throws <see cref="PatchFile.InputError"/> as <see cref="PatchFile.Validate"/>
    /// does, <see cref="GitOperationErrorKind.PathInsideLink"/> when a path of a patch, or a file of HEAD (where the
    /// 3-way fallback follows a rename), lies below a link, or when such a file's path is itself a folder link or a
    /// real folder holding one, and <see cref="GitOperationErrorKind.UnreadablePath"/> when a listed path is not
    /// UTF-8.
    /// </summary>
    public Task ApplyMailboxAsync(byte[] patch, int count, CancellationToken ct = default) =>
        WriteOpAsync("ops.apply_mail", new() { ["count"] = count }, ct, patch);
}
