// The linked worktrees of a repository: add one (checking out a branch, a commit detached, or a new branch started at
// a commit), remove one, and prune the records of those whose folder is gone. Each public operation takes the runner's
// write lane exactly once; none is journaled (undo never touches another worktree's files).
//
// Safety: a new worktree's path passes ValidateWorktreePath and goes after `--end-of-options` with the revision; a
// branch is a short name that exists (`refs/heads/x` would detach), a commit an object id, a new branch passes
// ValidateBranchNameAsync. A remove takes only a path `git worktree list` gives (read in the same lane), never the
// main worktree or the one these operations run in. Junctions (security): Git for Windows takes a junction for a plain
// folder, so `git worktree remove` would delete the files a junction inside the worktree points at; the remove is
// refused (PathInsideLink) when the worktree folder is a link or holds a folder link anywhere below it
// (RepoPath.FirstLinkIn, strict: a true Windows symlink too), and an add when a folder on the way to the new worktree
// is a link.
//
// Ported from GitOperations.swift at 888c259 (WorktreeSource, addWorktree, addWorktreeArguments, validateWorktreePath,
// removeWorktree, removeWorktreeArguments, pruneWorktrees 1058-1164). Deviations: Windows rules in
// ValidateWorktreePath (a drive path only: no UNC or device path, no colon beyond the drive (an alternate data stream),
// no reserved device name, no character NTFS forbids, no trailing dot or space, `\` separates too); the parent and the
// new folder are read without following a link (a dangling link counts as there); the link guards above.
using System.Globalization;
using System.Text;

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
    public async Task AddWorktreeAsync(
        string path, WorktreeSource source, string? newBranch = null, CancellationToken ct = default)
    {
        if (newBranch is not null)
        {
            await ValidateBranchNameAsync(newBranch).ConfigureAwait(false);
        }

        if (source is WorktreeSource.Branch branch
            && (!IsSafeName(branch.Name) || !await CheckRefFormatAsync("refs/heads/" + branch.Name).ConfigureAwait(false)))
        {
            // A short name: `refs/heads/x` would be taken as a commit and detach. Checked as a ref that exists (below),
            // so a name git would take for a remote-tracking branch or a commit never gets that far.
            throw new GitOperationError(GitOperationErrorKind.InvalidBranchName, branch.Name);
        }

        var args = AddWorktreeArguments(path, source, newBranch);
        await LaneAsync(async ops =>
        {
            if (source is WorktreeSource.Branch named)
            {
                var exists = await ops.ExecAsync(
                    ["show-ref", "--verify", "--quiet", "refs/heads/" + named.Name], allowedExitCodes: [0, 1])
                    .ConfigureAwait(false);
                if (exists.ExitCode != 0)
                {
                    throw new GitOperationError(GitOperationErrorKind.InvalidBranchName, named.Name);
                }
            }

            // Again in the lane: the path's folders may have changed since the first check.
            ValidateWorktreePath(path);
            await ops.ExecAsync(args).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>worktree add [-b &lt;new&gt; | --detach] --end-of-options &lt;path&gt; &lt;commit-ish&gt;</c>: the path and the
    /// revision can never be read as options. Throws for a path <see cref="ValidateWorktreePath"/> refuses, a commit
    /// that is not an object id, or a branch or new branch name that is empty or starts with <c>-</c>
    /// (<see cref="AddWorktreeAsync"/> also checks them with <c>check-ref-format</c>).
    /// </summary>
    public static IReadOnlyList<string> AddWorktreeArguments(string path, WorktreeSource source, string? newBranch)
    {
        ValidateWorktreePath(path);
        var args = new List<string> { "worktree", "add" };
        if (newBranch is not null)
        {
            if (!IsSafeName(newBranch))
            {
                throw new GitOperationError(GitOperationErrorKind.InvalidBranchName, newBranch);
            }

            args.AddRange(["-b", newBranch]);
        }

        string revision;
        switch (source)
        {
            case WorktreeSource.Branch branch:
                if (!IsSafeName(branch.Name))
                {
                    throw new GitOperationError(GitOperationErrorKind.InvalidBranchName, branch.Name);
                }

                revision = branch.Name;
                break;
            case WorktreeSource.Commit commit:
                if (!IsObjectID(commit.Id))
                {
                    throw new GitOperationError(GitOperationErrorKind.InvalidObjectID, commit.Id);
                }

                if (newBranch is null)
                {
                    args.Add("--detach");
                }

                revision = commit.Id;
                break;
            default:
                throw new GitOperationError(GitOperationErrorKind.Unsupported, source.ToString() ?? "");
        }

        args.AddRange(["--end-of-options", path, revision]);
        return args;
    }

    /// <summary>
    /// A new worktree's folder: <see cref="IsWorktreePathText"/> by the host's rules, no folder on the way to it a link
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
    /// Whether <paramref name="path"/> may name a new worktree by <paramref name="flavor"/>'s rules (the host's by
    /// default), as a string only: absolute, not a root, no trailing separator, no control characters (Unicode Cc and
    /// Cf), no empty, <c>.</c> or <c>..</c> component. Windows: a drive path (<c>C:\</c> or <c>C:/</c>; never a UNC,
    /// device or drive-relative one), <c>\</c> and <c>/</c> both separate, and each component is a name NTFS keeps as
    /// written (<see cref="RepoPath.IsSafeWindowsName"/>: no colon (an alternate data stream), no reserved device name,
    /// no forbidden character, no trailing dot or space).
    /// </summary>
    internal static bool IsWorktreePathText(string path, PathFlavor? flavor = null)
    {
        var rules = flavor ?? PathFlavor.Host;
        if (path.EnumerateRunes().Any(rune =>
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format))
        {
            return false;
        }

        string rest;
        if (rules == PathFlavor.Windows)
        {
            if (rules.IsUncOrDevice(path) || path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':'
                || path[2] is not ('\\' or '/'))
            {
                return false;
            }

            rest = path[3..];
        }
        else
        {
            if (path.Length < 2 || path[0] != '/')
            {
                return false;
            }

            rest = path[1..];
        }

        foreach (var part in RepoPath.Parts(rest, rules))
        {
            if (part.Length == 0 || part is "." or ".."
                || (rules == PathFlavor.Windows && !RepoPath.IsSafeWindowsName(part)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Removes the linked worktree <paramref name="path"/> (as <c>git worktree list</c> gives it) and its folder, in one
    /// lane. Refuses a path the list, read in the same lane, does not have
    /// (<see cref="GitOperationErrorKind.NotAWorktree"/>), the main worktree (<see cref="GitOperationErrorKind.MainWorktree"/>)
    /// and the one these operations run in (<see cref="GitOperationErrorKind.CurrentWorktree"/>: git would delete the
    /// folder under the caller), and, with <see cref="GitOperationErrorKind.PathInsideLink"/> naming the link, a
    /// worktree whose folder is a link or holds a folder link (<see cref="RepoPath.FirstLinkIn"/>, a true Windows
    /// symlink too), even with <paramref name="force"/>. Git refuses a worktree with changes or untracked files unless
    /// <paramref name="force"/>; pass it only after the user chose to lose them.
    /// </summary>
    public Task RemoveWorktreeAsync(string path, bool force = false, CancellationToken ct = default) =>
        LaneAsync(async ops =>
        {
            var listed = StashWorktreeReader.ParseWorktrees(
                (await ops.ExecAsync(StashWorktreeReader.WorktreeArguments).ConfigureAwait(false)).Stdout,
                PathFlavor.Host);
            var comparison = PathFlavor.Host.KeyComparison;
            var worktree = listed.FirstOrDefault(entry => string.Equals(entry.Path, path, comparison))
                ?? throw new GitOperationError(GitOperationErrorKind.NotAWorktree, path);
            if (worktree.IsMain)
            {
                throw new GitOperationError(GitOperationErrorKind.MainWorktree, path);
            }

            var target = RealFolder(path);
            var here = RealFolder(ops.Cwd);
            if (string.Equals(here, target, comparison)
                || here.StartsWith(Path.EndsInDirectorySeparator(target) ? target : target + Path.DirectorySeparatorChar,
                    comparison))
            {
                throw new GitOperationError(GitOperationErrorKind.CurrentWorktree, path);
            }

            if (RepoPath.FirstLinkIn(path) is { } link)
            {
                throw new GitOperationError(GitOperationErrorKind.PathInsideLink, link);
            }

            await ops.ExecAsync(RemoveWorktreeArguments(path, force)).ConfigureAwait(false);
        }, ct);

    /// <summary><c>worktree remove [--force] --end-of-options &lt;path&gt;</c>.</summary>
    public static IReadOnlyList<string> RemoveWorktreeArguments(string path, bool force) =>
        ["worktree", "remove", .. force ? new[] { "--force" } : [], "--end-of-options", path];

    /// <summary>Drops the records of worktrees whose folder is gone (<c>git worktree prune</c>), in one lane.</summary>
    public Task PruneWorktreesAsync(CancellationToken ct = default) =>
        LaneAsync(ops => ops.ExecAsync(["worktree", "prune"]), ct);

    /// <summary><paramref name="folder"/> with its links resolved, without a trailing separator; as written (full)
    /// when it does not exist.</summary>
    private static string RealFolder(string folder) =>
        Path.TrimEndingDirectorySeparator(WorkspaceDisk.Host.RealPath(folder) ?? Path.GetFullPath(folder));
}
