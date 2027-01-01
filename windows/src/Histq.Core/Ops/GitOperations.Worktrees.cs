// The linked worktrees of a repository: add one (checking out a branch, a commit detached, or a new branch started at
// a commit), remove one, and prune the records of those whose folder is gone. These run in the Rust core (OPERATIONS in
// histq_core.h; core/histq-core/src/ops/worktrees.rs). Each takes the runner's write lane exactly once; none is journaled
// (undo never touches another worktree's files).
//
// Safety: git deletes a worktree's folder with all that is ignored in it, and Git for Windows takes a junction for a
// plain folder. So the core removes only what `git worktree list` gives, never the main worktree, the one these
// operations run in, one with another worktree in it, or one whose folder is a link or holds one; and it adds none below
// a link. What is left here is the check of a new worktree's folder for the Add Worktree form.
namespace Histq.Core;

public sealed partial class GitOperations
{
    /// <summary>What a new worktree checks out.</summary>
    public abstract record WorktreeSource
    {
        private WorktreeSource()
        {
        }

        /// <summary>An existing local branch by its short name (<c>develop</c>); git refuses one checked out
        /// elsewhere.</summary>
        public sealed record Branch(string Name) : WorktreeSource;

        /// <summary>A commit by its full or abbreviated object id (resolve a name with <c>rev-parse</c> first):
        /// detached, or the start of a new branch.</summary>
        public sealed record Commit(string Id) : WorktreeSource;
    }

    /// <summary>
    /// Adds a worktree at <paramref name="path"/> (absolute; its parent must exist and it must not) checking out
    /// <paramref name="source"/>, or a new branch <paramref name="newBranch"/> started there, in one lane. Refused with
    /// <see cref="GitOperationErrorKind.InvalidBranchName"/> for a branch that is not an existing local branch or a
    /// bad new name, <see cref="GitOperationErrorKind.InvalidObjectID"/> for a commit that is not an object id, and as
    /// <see cref="ValidateWorktreePath"/> refuses the path. Not journaled.
    /// </summary>
    public Task AddWorktreeAsync(
        string path, WorktreeSource source, string? newBranch = null, CancellationToken ct = default) =>
        WriteOpAsync(
            "worktree.add",
            new()
            {
                ["path"] = RequireText([path])[0],
                ["source"] = source switch
                {
                    WorktreeSource.Branch branch => new { branch = branch.Name },
                    WorktreeSource.Commit commit => new { commit = commit.Id },
                    _ => throw new GitOperationError(GitOperationErrorKind.Unsupported, source.ToString()),
                },
                ["new_branch"] = newBranch,
                // The path is one of this computer, also where the tests run on the Mac.
                ["rules"] = RulesFor(PathFlavor.Host),
            }, ct);

    /// <summary>
    /// A new worktree's folder: <see cref="IsWorktreePathText"/>, no folder on the way to it a link
    /// (<see cref="GitOperationErrorKind.PathInsideLink"/>, the path: <see cref="RepoPath.IsBelowLink"/> from its
    /// root), its parent an existing folder and itself not there yet (read without following a link, so a dangling
    /// link is there); else <see cref="GitOperationErrorKind.InvalidWorktreePath"/>.
    /// </summary>
    public static void ValidateWorktreePath(string path)
    {
        if (!IsWorktreePathText(path))
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidWorktreePath, path);
        }

        var root = Path.GetPathRoot(path) ?? "";
        if (RepoPath.IsBelowLink(root, path[root.Length..]))
        {
            throw new GitOperationError(GitOperationErrorKind.PathInsideLink, path);
        }

        var parent = Path.GetDirectoryName(path);
        if (parent is null || RepoPath.Lstat(parent) != RepoPath.EntryKind.Directory
            || RepoPath.Lstat(path) != RepoPath.EntryKind.Missing)
        {
            throw new GitOperationError(GitOperationErrorKind.InvalidWorktreePath, path);
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> may name a new worktree by the host's rules, as a string only: absolute, not a
    /// root, no trailing separator, no control characters (Unicode Cc and Cf), no empty, <c>.</c> or <c>..</c>
    /// component. Windows: a drive path only (never a UNC or device one), with names NTFS keeps as written.
    /// </summary>
    private static bool IsWorktreePathText(string path) =>
        RepoPath.IsText(path) && NativeCore.Call(
            CoreMessage.Request(
                "ops.check_path", new { kind = "worktree", path, rules = RepoPath.Rules(PathFlavor.Host) }),
            reply => reply.Decode<CheckedName>().Valid);

    /// <summary>
    /// Removes the linked worktree <paramref name="path"/> (as <c>git worktree list</c> gives it) and its folder, in one
    /// lane. Refuses a path the list, read in the same lane, does not have
    /// (<see cref="GitOperationErrorKind.NotAWorktree"/>), the main worktree (<see cref="GitOperationErrorKind.MainWorktree"/>),
    /// the one these operations run in (<see cref="GitOperationErrorKind.CurrentWorktree"/>: git would delete the
    /// folder under the caller), one with another worktree in its folder
    /// (<see cref="GitOperationErrorKind.WorktreeInside"/>, naming that one: git would delete it too), and, with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> naming the link, a worktree whose folder is a link or holds a
    /// folder link (a true Windows symlink too), even with <paramref name="force"/>, or any when git's own records are
    /// refused (<see cref="PruneWorktreesAsync"/>). Git refuses a worktree with changes or untracked files unless
    /// <paramref name="force"/>; pass it only after the user chose to lose them.
    /// </summary>
    public Task RemoveWorktreeAsync(string path, bool force = false, CancellationToken ct = default) =>
        WriteOpAsync("worktree.remove", new() { ["path"] = RequireText([path])[0], ["force"] = force }, ct);

    /// <summary>Drops the records of worktrees whose folder is gone (<c>git worktree prune</c>), in one lane. Refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> when a folder link is among those records: git would follow it
    /// into another repository.</summary>
    public Task PruneWorktreesAsync(CancellationToken ct = default) => WriteOpAsync("worktree.prune", [], ct);
}
