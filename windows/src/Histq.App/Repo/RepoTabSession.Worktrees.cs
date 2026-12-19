// Ported from App/Repo/RepoSession.swift at 888c259: the Add Worktree form's checks and write (addWorktreeWrite,
// 3477-3532), the worktree writes' titles (removeWorktree and pruneWorktrees in run, 6556-6600, with the names of
// GraphMenus.swift 1001-1054 and 1199-1206); a remove git refuses for "modified or untracked" files gets the Mac's hint
// (FailureHints.hint, App/Repo/RepoActionBar.swift 332-335 at 888c259), and its caller offers Force Remove. The merge
// inside another worktree (mergeInWorktree, 6503-6549, its toasts in run, 6610-6650) is ported from RepoSession.swift at
// 888c259 too.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.Core;

namespace Histq.App.Repo;

/// <summary>Where a new worktree starts, as the Add Worktree form has it (WorktreeForm.Start at 888c259): a local branch
/// by its short name, or any revision (resolved to a commit id before the write runs). Raw.</summary>
internal abstract record WorktreeStart
{
    private WorktreeStart()
    {
    }

    internal sealed record Branch(string Name) : WorktreeStart;

    internal sealed record Revision(string Text) : WorktreeStart;
}

/// <summary>A checked Add Worktree: the new folder's <paramref name="Path"/>, what it checks out, the new branch (null
/// for none) and the <paramref name="FolderName"/> its title names. Raw.</summary>
internal sealed record WorktreeAdd(
    string Path, GitOperations.WorktreeSource Source, string? NewBranch, string FolderName);

/// <summary>
/// The tab's worktree writes (the Worktrees card's and the branch menus' items call these): Add, Remove, Force Remove and
/// Prune, each through the operation runner (<see cref="RunAsync{T}"/>: running in the footer from the click's frame,
/// git off the UI thread in the write lane, the status, the refs and the worktree list read again after it), with a
/// success toast. None is journaled (Core). The window side of a removal (its tabs' leave prompts first, then its tabs
/// closed and forgotten) is <see cref="WindowManager"/>'s. UI thread; every method returns there.
/// </summary>
internal sealed partial class RepoTabSession
{
    /// <summary>What <see cref="RemoveWorktreeAsync"/> did.</summary>
    internal enum RemoveWorktreeOutcome
    {
        Removed,

        /// <summary>git refused it: the worktree has uncommitted changes or untracked files (its failure toast shown,
        /// with the Mac's hint). Force Remove runs it again with force once confirmed.</summary>
        HasChanges,

        Failed,
    }

    /// <summary>
    /// Why the new worktree folder <paramref name="name"/> under <paramref name="parent"/> (both raw, as the form has
    /// them) is refused, in the Mac's words (addWorktreeWrite's folder checks): a name that cannot be a folder's, no
    /// absolute parent, an item already there, or <see cref="GitOperations.ValidateWorktreePath"/>'s refusal (a link on
    /// the way: Core's own message). Null when it can be made. Off the UI thread (it reads the disk); never throws. The
    /// form checks it as typed; <see cref="PrepareAddWorktreeAsync"/> checks it again.
    /// </summary>
    internal static Task<string?> WorktreePathProblemAsync(string parent, string name) =>
        Task.Run(() => WorktreePathProblem(parent, name, out _));

    /// <summary>
    /// The Add Worktree form's submit (addWorktreeWrite at 888c259), off the UI thread: the folder
    /// (<see cref="WorktreePathProblemAsync"/>), the new branch's name (<see cref="GitOperations.ValidateBranchNameAsync"/>,
    /// Core's message), and a revision resolved to a commit id (<c>rev-parse --verify --end-of-options
    /// &lt;rev&gt;^{commit}</c>: "&lt;revision&gt; is not a commit."). The write to run, or why not (raw: sanitize it to
    /// show it). UI thread; returns there; never throws.
    /// </summary>
    internal async Task<(WorktreeAdd? Add, string? Problem)> PrepareAddWorktreeAsync(
        string parent, string name, WorktreeStart start, string? newBranch)
    {
        if (_disposed || _runner is not { } runner || _base is null)
            return (null, "The repository is not ready.");
        try
        {
            return await Task.Run(() => PrepareAsync(runner), CancellationToken.None);
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException)
                CrashLog.Recovered("RepoTabSession worktree check (not run)", error);
            return (null, "The repository could not be read.");
        }

        async Task<(WorktreeAdd?, string?)> PrepareAsync(GitRunner git)
        {
            if (WorktreePathProblem(parent, name, out string path) is { } problem)
                return (null, problem);
            Dictionary<string, string> env;
            try
            {
                env = await ReadEnvironmentAsync(_path, _cancel.Token).ConfigureAwait(false);
            }
            catch (GitError)
            {
                return (null, "The repository could not be read.");
            }

            if (newBranch is not null)
            {
                try
                {
                    await new GitOperations(git, _path, env).ValidateBranchNameAsync(newBranch).ConfigureAwait(false);
                }
                catch (GitOperationError error)
                {
                    return (null, error.Message);
                }
            }

            GitOperations.WorktreeSource source;
            switch (start)
            {
                case WorktreeStart.Branch branch:
                    source = new GitOperations.WorktreeSource.Branch(branch.Name);
                    break;
                case WorktreeStart.Revision revision:
                    string text = revision.Text.Trim();
                    // `--end-of-options`: a revision typed as `-x` is a revision, never an option.
                    GitResult? result = HasControl(text) ? null : await git.RunAsync(
                        ["rev-parse", "--verify", "--quiet", "--end-of-options", text + "^{commit}"], _path, env,
                        timeout: TimeSpan.FromSeconds(10), allowedExitCodes: [0, 1], ct: _cancel.Token)
                        .ConfigureAwait(false);
                    string id = result?.Text.Trim() ?? "";
                    if (result?.ExitCode != 0 || !GitOperations.IsObjectID(id))
                        return (null, $"{text} is not a commit.");
                    source = new GitOperations.WorktreeSource.Commit(id);
                    break;
                default:
                    return (null, "The repository could not be read.");
            }

            return (new WorktreeAdd(path, source, newBranch, name), null);
        }
    }

    /// <summary>Add Worktree: <paramref name="add"/> (from <see cref="PrepareAddWorktreeAsync"/>), titled "Add worktree
    /// &lt;folder name&gt;". Core checks the path, the branch and the commit again in its lane. True when it went
    /// through.</summary>
    internal Task<bool> AddWorktreeAsync(WorktreeAdd add) =>
        RunAsync(new RepoOperation("Add worktree " + add.FolderName) { ShowsSuccess = true },
            (ops, ct) => ops.AddWorktreeAsync(add.Path, add.Source, add.NewBranch, ct));

    /// <summary>
    /// Removes the linked worktree <paramref name="path"/> (as the worktree list has it) and its folder, titled "Remove
    /// worktree &lt;name&gt;" ("Force remove worktree &lt;name&gt;" with <paramref name="force"/>, which loses its
    /// changes: pass it only once the user confirmed). A remove git refuses for "modified or untracked" files is
    /// <see cref="RemoveWorktreeOutcome.HasChanges"/>, its toast led by the Mac's hint. Core's refusals (the main
    /// worktree, this tab's own, one not listed, one that holds a link to another folder, which is never removed, even
    /// with force) are the failure toast, a link's with a hint of its own. The caller asks the worktree's tabs about
    /// their unsaved text first and closes them after.
    /// </summary>
    internal async Task<RemoveWorktreeOutcome> RemoveWorktreeAsync(string path, bool force)
    {
        string name = PathFlavor.Host.LastComponent(path);
        bool hasChanges = false;
        var operation = new RepoOperation((force ? "Force remove worktree " : "Remove worktree ") + name)
        {
            ShowsSuccess = true,
            // Set by the refusal below before the runner's catch asks.
            Hint = error => hasChanges
                ? "The worktree has uncommitted changes or untracked files."
                : error is GitOperationError { Kind: GitOperationErrorKind.PathInsideLink }
                    ? "Histq never removes a worktree that holds a link to another folder (a symbolic link or junction, "
                        + "such as a node_modules folder): git would delete what it points to. Delete the link first."
                    : null,
        };
        bool done = await RunAsync(operation, async (ops, ct) =>
        {
            try
            {
                await ops.RemoveWorktreeAsync(path, force, ct).ConfigureAwait(false);
            }
            catch (GitError error) when (!force
                && error.StderrTail.Contains("modified or untracked", StringComparison.Ordinal))
            {
                hasChanges = true;
                throw;
            }
        });
        return done ? RemoveWorktreeOutcome.Removed
            : hasChanges ? RemoveWorktreeOutcome.HasChanges
            : RemoveWorktreeOutcome.Failed;
    }

    /// <summary>Prune Worktrees: drops the records of the worktrees whose folder is gone, titled "Prune worktrees". True
    /// when it went through.</summary>
    internal Task<bool> PruneWorktreesAsync() =>
        RunAsync(new RepoOperation("Prune worktrees") { ShowsSuccess = true }, (ops, ct) => ops.PruneWorktreesAsync(ct));

    /// <summary>What <see cref="MergeInWorktreeAsync"/> did.</summary>
    internal enum MergeInWorktreeOutcome
    {
        Merged,

        /// <summary>It stopped on conflicts in that worktree (the Mac's warning toast shown): its tab resolves them.</summary>
        Conflicts,

        Failed,
    }

    /// <summary>
    /// Merges <paramref name="revision"/> (a full ref) into <paramref name="branch"/> (a short name, raw) inside the other
    /// worktree at <paramref name="path"/> (as the worktree list has it) that has it checked out, as
    /// <paramref name="mode"/> says (Fast-forward only: "Fast-forward &lt;branch&gt; to …"), titled
    /// <paramref name="title"/> (raw, "… (in worktree &lt;name&gt;)"); the Mac's <c>Write.mergeInWorktree</c>. Through the
    /// operation runner (running in this tab's footer from the click's frame), off the UI thread: first the Mac's
    /// re-checks (the menu's list may be stale; <see cref="MergeInWorktreeWriteAsync"/>), then a journaled merge with
    /// that worktree's own undo journal, never this tab's operations or journal, so Undo is in that worktree's tab. Its
    /// toasts are the Mac's: "&lt;branch&gt; is already up to date." or "&lt;branch&gt; is now at &lt;short&gt;. Undo it
    /// from &lt;name&gt;'s tab."; a stop on conflicts is a warning, "Resolve them in &lt;name&gt;'s tab, then commit."; a
    /// refusal is the failure toast with its reason. The window side (that worktree's tab opened on its conflicts, its
    /// open tabs' refs read again) is <see cref="WindowManager.MergeInWorktreeAsync"/>'s. UI thread; returns there.
    /// </summary>
    internal async Task<MergeInWorktreeOutcome> MergeInWorktreeAsync(
        string path, string branch, string revision, GitOperations.MergeMode? mode, string title)
    {
        string name = PathFlavor.Host.LastComponent(path);
        bool conflicts = false;
        var operation = new RepoOperation(title)
        {
            NeedsProfile = true,
            // Set by the write below before the runner's catch asks: the warning below replaces the failure toast.
            OffersInstead = _ => conflicts,
        };
        OperationResult<(string? Before, string? After)> result = await RunAsync(operation, async (ops, ct) =>
        {
            try
            {
                return await MergeInWorktreeWriteAsync(ops.Runner, path, branch, revision, mode, ct)
                    .ConfigureAwait(false);
            }
            catch (GitError error) when (error.Kind == GitErrorKind.Conflict)
            {
                conflicts = true;
                throw;
            }
        });
        if (conflicts)
        {
            // The conflicts are in the other worktree, not in this tab's WIP panel: its tab opens on them.
            if (!_disposed)
                WriteFailed?.Invoke(Warning(title + " stopped on conflicts", $"Resolve them in {name}'s tab, then commit."));
            return MergeInWorktreeOutcome.Conflicts;
        }

        if (!result.Done)
            return MergeInWorktreeOutcome.Failed;
        (string? before, string? after) = result.Value;
        if (!_disposed)
        {
            string detail = after is not null && string.Equals(after, before, StringComparison.Ordinal)
                ? $"{branch} is already up to date."
                : (after is { } tip ? $"{branch} is now at {tip[..7]}. " : "") + $"Undo it from {name}'s tab.";
            OperationSucceeded?.Invoke(title, detail);
        }

        return MergeInWorktreeOutcome.Merged;
    }

    /// <summary>
    /// <see cref="MergeInWorktreeAsync"/>'s write (mergeInWorktree, RepoSession.swift 6505-6549 at 888c259), on this
    /// tab's <paramref name="runner"/>: refused (<see cref="GitError.Other"/> with the Mac's words) unless the worktree
    /// list (read in this tab's folder) still has <c>refs/heads/&lt;branch&gt;</c> checked out at <paramref name="path"/>
    /// (matched by the repo key: <see cref="SameWorktree"/>), it is not prunable, its folder is a local one
    /// (<see cref="MayProbe"/>, then <see cref="LocalWorktreeFolder"/>: the list is the repo's own, untrusted, so nothing
    /// at a listed path is probed before that) and exists, nothing is in progress there and it has no conflicted paths;
    /// then a new <see cref="GitOperations"/> for that folder, with this tab's profile and that
    /// worktree's own journal file (<see cref="UndoJournal.FileFor"/> of this tab's state folder: the file its own tab
    /// reads), merges there, refused in the lane unless HEAD there is still the branch. Returns HEAD there before and
    /// after. Off the UI thread.
    /// </summary>
    private async Task<(string? Before, string? After)> MergeInWorktreeWriteAsync(
        GitRunner runner, string path, string branch, string revision, GitOperations.MergeMode? mode,
        CancellationToken ct)
    {
        string name = PathFlavor.Host.LastComponent(path);
        string branchRef = "refs/heads/" + branch;
        // The list first, read here (the same from any worktree); nothing at the listed path is probed on disk (the
        // folder's existence last, at its vetted real path) before it is matched and found local: a record that names
        // a share would have Windows connect to it.
        Dictionary<string, string> env = await ReadEnvironmentAsync(_path, ct).ConfigureAwait(false);
        WorktreeList worktrees = await StashWorktreeReader.WorktreesAsync(runner, _path, env, ct).ConfigureAwait(false);
        string? key = null;
        Worktree? worktree = worktrees.FirstOrDefault(listed => SameWorktree(listed.Path, path, ref key));
        if (worktree is null || !string.Equals(worktree.Branch, branchRef, StringComparison.Ordinal))
            throw Refuse($"Worktree {name} no longer has {branch} checked out.");
        if (worktree.IsPrunable)
            throw Refuse($"Worktree {name} is gone: Prune Worktrees removes its record.");
        // Windows only: a folder that leads to a share or a device is never written in, nor probed.
        if (!MayProbe(worktree.Path))
            throw Refuse(NotLocal);
        if (LocalWorktreeFolder(worktree) is not { } target)
            throw Refuse(IsMissing(worktree.Path) ? $"The folder of worktree {name} is missing." : NotLocal);
        // git cannot even start in a missing folder.
        if (!IsFolder(target))
            throw Refuse($"The folder of worktree {name} is missing.");
        Dictionary<string, string> targetEnv = await ReadEnvironmentAsync(target, ct).ConfigureAwait(false);
        RepoState.Snapshot state = await RepoState.ReadAsync(runner, target, targetEnv, ct).ConfigureAwait(false);
        string? inProgress = state.Operation switch
        {
            RepoState.Operation.None => null,
            RepoState.Operation.Merge => "merge",
            RepoState.Operation.Rebase => "rebase",
            RepoState.Operation.CherryPick => "cherry-pick",
            RepoState.Operation.Revert => "revert",
            RepoState.Operation.Am => "patch series",
            _ => "git operation",
        };
        if (inProgress is not null)
            throw Refuse($"{name} is in the middle of a {inProgress}: finish or abort it in its tab first.");
        if (state.ConflictedPaths.Count > 0)
            throw Refuse($"{name} has unresolved conflicts: resolve them in its tab first.");

        // The journal file the worktree's own tab uses (OperationsWithProfile). Not locked against that tab writing it
        // at the same moment: one entry could be lost then, as on the Mac.
        IReadOnlyDictionary<string, string> @base = _base ?? throw new InvalidOperationException("git is not resolved yet");
        (_, Profile? profile, _) = OperationsWithProfile();
        UndoJournal? journal = null;
        if (_ownStateDir is { } stateDir)
        {
            try
            {
                journal = new UndoJournal(UndoJournal.FileFor(stateDir, target));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Debug.WriteLine($"RepoTabSession: no undo journal for the worktree: {error.Message}");
            }
        }

        var there = new GitOperations(runner, target, profile, @base, journal);
        string? before = await HeadAsync(target, ct).ConfigureAwait(false);
        await there.MergeAsync(revision, mode, branchRef, ct).ConfigureAwait(false);
        string? after = await HeadAsync(target, ct).ConfigureAwait(false);
        return (before, after);

        static GitError Refuse(string reason) => GitError.Other(1, reason);
    }

    /// <summary>The folder checks of <see cref="WorktreePathProblemAsync"/>; <paramref name="path"/> gets the new folder's
    /// path. Windows: <c>\</c> separates too, so it cannot be in a name; a name NTFS refuses (a reserved device name, a
    /// colon, a trailing dot) is refused by <see cref="GitOperations.ValidateWorktreePath"/> under an existing parent,
    /// and named here as the name's problem, not the parent's. Nothing that follows a link is probed before the parent
    /// is found on a drive of this computer (<see cref="IsLocalDrive"/>) with no link on the way to it, Core's link walk
    /// (<see cref="GitOperations.ValidateWorktreePath"/>, else <see cref="HasLinkOnTheWay"/>): a junction or a symlink
    /// to a share would have Windows connect to it. Off the UI thread.</summary>
    private static string? WorktreePathProblem(string parent, string name, out string path)
    {
        path = "";
        if (name.Length == 0 || name.Contains('/', StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal)
            || name is "." or ".." || HasControl(name))
        {
            return $"\"{name}\" cannot be a folder name.";
        }

        if (parent.Length == 0 || HasControl(parent) || !Path.IsPathFullyQualified(parent))
            return "Choose the folder to create the worktree in.";
        // Windows only: Core refuses a network or device path; said here before anything is probed there (a mapped or
        // other network drive too: Windows is asked for the drive's type only).
        if (PathFlavor.Host.IsUncOrDevice(parent) || !IsLocalDrive(parent))
            return NotLocal;
        path = Path.Combine(parent, name);
        try
        {
            // Core's link walk from the drive root (read without following any link) runs before its other probes.
            GitOperations.ValidateWorktreePath(path);
            return null;
        }
        catch (GitOperationError error) when (error.Kind == GitOperationErrorKind.PathInsideLink)
        {
            return error.Message;
        }
        catch (Exception error) when (error is GitOperationError or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            // Refused for its text (before Core's link walk) or for what it found: walked again here, so the probes below
            // follow no link.
        }

        if (HasLinkOnTheWay(parent))
            return new GitOperationError(GitOperationErrorKind.PathInsideLink, path).Message;
        if (IsTaken(path))
            return $"{KeyPaths.Abbreviated(path)} already exists.";
        return IsFolder(parent) ? $"\"{name}\" cannot be a folder name." : $"{KeyPaths.Abbreviated(parent)} is not a folder.";
    }

    /// <summary>The refusal of a folder on a share, a device or a drive that is not this computer's (Windows only).</summary>
    private const string NotLocal =
        "A worktree needs a folder on a drive of this computer, not a network or device path.";

    /// <summary>Whether the listed worktree path <paramref name="listed"/> is <paramref name="path"/>: the same path as
    /// written (no I/O), else the same repo key (<see cref="RepoKeys.RepoKey(string)"/>, read only for paths
    /// <see cref="MayProbe"/> allows; <paramref name="key"/> keeps <paramref name="path"/>'s once read). Off the UI
    /// thread.</summary>
    private static bool SameWorktree(string listed, string path, ref string? key)
    {
        PathFlavor flavor = PathFlavor.Host;
        if (flavor.KeysEqual(flavor.Standardized(listed), flavor.Standardized(path)))
            return true;
        if (!MayProbe(listed) || !MayProbe(path))
            return false;
        key ??= RepoKeys.RepoKey(path);
        return flavor.KeysEqual(RepoKeys.RepoKey(listed), key);
    }

    /// <summary>
    /// Whether the listed worktree <paramref name="path"/> may be opened or revealed: <see cref="MayProbe"/>, then
    /// <see cref="LocalWorktreeFolder"/>, before anything touches the disk (the list is the repo's own, untrusted). A
    /// folder that is merely missing passes (its action says so itself); a network, device or relative path, a drive
    /// that is not this computer's, or a link that leads to a share is refused with the Warning toast
    /// "Not opened: ..." and false. The disk reads run off the UI thread; the caller acts after the await. UI thread.
    /// </summary>
    internal async Task<bool> WorktreeMayBeOpenedAsync(string path)
    {
        Worktree? listed = Volatile.Read(ref _worktrees).FirstOrDefault(each => string.Equals(each.Path, path, StringComparison.Ordinal))?.Worktree;
        bool allowed = listed is not null
            && await Task.Run(() => MayProbe(path) && (LocalWorktreeFolder(listed) is not null || IsMissing(path)))
                .ConfigureAwait(true);
        if (_disposed)
            return false;
        if (!allowed)
            WriteFailed?.Invoke(Warning("Not opened: the folder is not a local one", DisplayText.Sanitize(path)));
        return allowed;
    }

    /// <summary>A worktree path (as the list has it) whose links may be read: not refused as a string
    /// (<see cref="StashWorktreeReader.IsRefusedPath"/>: a network, device or relative path) and on a drive of this
    /// computer (<see cref="IsLocalDrive"/>). Nothing is probed on disk.</summary>
    private static bool MayProbe(string path) =>
        !StashWorktreeReader.IsRefusedPath(path, PathFlavor.Host) && IsLocalDrive(path);

    /// <summary>
    /// Windows: the drive of <paramref name="path"/> (fully qualified) is a volume of this computer (fixed, removable,
    /// RAM or CD, as Core's local-volume check), asking Windows for the drive root's type only, which never reaches a
    /// share: a mapped network drive is not. Always true elsewhere (the Mac build's paths have no drive).
    /// </summary>
    private static bool IsLocalDrive(string path)
    {
        if (!OperatingSystem.IsWindows())
            return true;
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            return root is { Length: > 0 } && !PathFlavor.Host.IsUncOrDevice(root)
                && new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram
                    or DriveType.CDRom;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
            or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a folder from <paramref name="path"/>'s drive root down to <paramref name="path"/> itself is a link or
    /// cannot be read (<see cref="RepoPath.IsBelowLink"/>: each read without following any link; the walk stops at the
    /// first missing one), or the path is not a plain one; true when it cannot be told (fail closed). Only for a path
    /// <see cref="IsLocalDrive"/> allows. Off the UI thread.
    /// </summary>
    private static bool HasLinkOnTheWay(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string root = Path.GetPathRoot(full) ?? "";
            string rest = full[root.Length..].TrimEnd('\\', '/');
            // A placeholder leaf: IsBelowLink walks the folders on the way to the leaf, here each folder of the path.
            return root.Length == 0
                || RepoPath.IsBelowLink(root, rest.Length == 0 ? "x" : rest + Path.DirectorySeparatorChar + "x");
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
            or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>A listed worktree folder (<see cref="MayProbe"/> allowed) that <see cref="LocalWorktreeFolder"/> found no
    /// real path for is missing, not refused: no link on the way to it (<see cref="HasLinkOnTheWay"/>, so the existence
    /// check follows none) and no folder there. Off the UI thread.</summary>
    private static bool IsMissing(string path) => !HasLinkOnTheWay(path) && !IsFolder(path);

    /// <summary>Something is at <paramref name="path"/>: a file, a folder or a link (a dangling one too); false when it
    /// cannot be read. Never throws.</summary>
    private static bool IsTaken(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsFolder(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>A control or format character (the Mac's CharacterSet.controlCharacters).</summary>
    private static bool HasControl(string text) =>
        text.EnumerateRunes().Any(rune =>
            Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format);
}
