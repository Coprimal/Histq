// Ported from App/Repo/RepoSession.swift at 888c259: the submodule list (submodules, loadSubmodules and readSubmodules,
// 1008-1010 and 3212-3248), a submodule's detail (readSubmoduleDetail, 3262-3296; SubmoduleDetail from
// App/Detail/SubmodulePanel.swift 8-25 at 888c259), its folder (submoduleURL, 3592), the submodule writes (Write
// updateSubmodules to setSubmoduleBranch, 731-742, their isNetwork and needsProfile, 842-857, and perform, 6423-6430,
// titled as RepoMenus.submodule and submodules, App/Graph/GraphMenus.swift 1055-1139, and OperationDialogView.finish,
// App/Repo/OperationDialogs.swift 433-442), the auto-update after a write that moved HEAD (recordedSubmodules,
// autoUpdateSubmodules, skipReason and listed, 6686-6800, the PrefKey.autoUpdateSubmodules gate) and the submodule
// failure hints (FailureHints.hint, App/Repo/RepoActionBar.swift 336-345, 389 and 426-436 at 888c259: a refused remove
// with local modifications, a sign-in refusal among the failed submodules, submoduleAuthText).
using System.Diagnostics;
using System.Globalization;
using Histq.App.Graph;
using Histq.App.Shell;
using Histq.Core;

namespace Histq.App.Repo;

/// <summary>
/// One side of a submodule's pointer change in a diff (SubmodulePointer, App/Detail/SubmodulePanel.swift 302-318 at
/// d4011a0): its <paramref name="Side"/> (<see cref="DiffSide.Commit"/> for a commit's, a stash's or a compare's,
/// <see cref="DiffSide.Unstaged"/> the index to the checkout, <see cref="DiffSide.Staged"/> HEAD to the index), the commit
/// it moved <paramref name="From"/> (null: added on this side) and <paramref name="To"/> (null: removed), whether the
/// submodule is checked out (its commits can be read and it opens in a tab), the commits between read in the checkout
/// (<paramref name="Change"/>; null without one, for a removed one or no move) and the checkout's
/// <paramref name="Uncommitted"/> files (the unstaged side only). Raw: sanitize to show.
/// </summary>
internal sealed record SubmodulePointer(
    DiffSide Side, string? From, string? To, bool IsCheckedOut, SubmoduleChange? Change, int Uncommitted);

/// <summary>
/// A submodule's detail (SubmoduleDetail at 888c259), read off the UI thread: the submodule as listed, and in its checkout
/// the recorded and checked-out commits and the commits between them. All raw: sanitize to show.
/// </summary>
/// <param name="IsNested">Inside another submodule: its pointer lives in that one, so the actions on this repo's index
/// are left out.</param>
/// <param name="Recorded">Null when there is no checkout or it lacks the commit.</param>
/// <param name="CheckedOut">Null when there is no checkout.</param>
/// <param name="Change">Recorded → checked-out commit; null unless the checkout is on another commit.</param>
internal sealed record SubmoduleDetail(
    Submodule Submodule, bool IsNested, SubmoduleChange.Commit? Recorded, SubmoduleChange.Commit? CheckedOut,
    SubmoduleChange? Change)
{
    /// <summary>Inside another submodule of <paramref name="list"/>.</summary>
    internal static bool IsNestedIn(string path, IReadOnlyList<Submodule> list) =>
        list.Any(submodule => path.StartsWith(submodule.Path + "/", StringComparison.Ordinal));
}

/// <summary>
/// The tab's submodules: the list the sidebar's Submodules card shows (<see cref="Submodules"/>,
/// <see cref="SubmoduleReader.ListAsync"/> off the UI thread, read after the first rows and again with each status or
/// refs handed out; a newer read supersedes an older one), a submodule's detail for its panel, the submodule writes
/// through the operation runner (<see cref="RunAsync{T}"/>: running in the footer from the click's frame, git off the UI
/// thread in the write lane; Update, Initialize and Add fetch with the profile's tokens and need the tab's profile, as
/// the Mac's isNetwork and needsProfile say), and the auto-update after a write that moved HEAD
/// (<see cref="RepoOperation.MovesSubmodules"/>): HEAD's gitlinks read before it when
/// <see cref="PrefKey.AutoUpdateSubmodules"/> is on, then <see cref="GitOperations.AutoUpdateSubmodulesAsync"/> as an
/// operation of its own once it went through, its toasts naming what it updated, skipped and failed. Every git message
/// shown has its URL userinfo removed (<see cref="DisplayText.RedactUrlCredentials"/>) before the toasts sanitize it.
/// UI thread; every method returns there.
/// </summary>
internal sealed partial class RepoTabSession
{
    /// <summary>Added to the sign-in hint of a submodule write (submoduleAuthText at 888c259).</summary>
    private const string SubmoduleAuthHint =
        "Submodule fetches use your SSH key, or the connected account's token for https URLs on its host.";

    // UI thread: the list handed out (null before the first read), why the first read failed, the reads' numbers, the
    // read in flight, and the status and refs the last read followed.
    private IReadOnlyList<Submodule>? _submodules;
    private string? _submodulesFailure;
    private int _submoduleReads;
    private CancellationTokenSource? _submoduleRead;
    private object? _submoduleStatusSeen;
    private object? _submoduleRefsSeen;

    /// <summary>The repo's submodules, nested ones included, in index order (each before its own nested ones); empty
    /// without <c>.gitmodules</c>; null until the first read. Raw. UI thread.</summary>
    internal IReadOnlyList<Submodule>? Submodules => _submodules;

    /// <summary>Why the submodules could not be read (a <c>.gitmodules</c> the read could not list), redacted, raw for
    /// the rest; null once a list was read. UI thread.</summary>
    internal string? SubmodulesFailure => _submodulesFailure;

    /// <summary><see cref="Submodules"/> or <see cref="SubmodulesFailure"/> changed. UI thread.</summary>
    internal event Action? SubmodulesChanged;

    /// <summary>The folder of the submodule at <paramref name="path"/> (<c>/</c>-separated, from the top of the
    /// repository): under the worktree's top folder; null for a path <see cref="RepoPath.IsSafe"/> refuses. No
    /// I/O.</summary>
    internal string? SubmoduleFolder(string path) =>
        RepoPath.IsSafe(path)
            ? Path.Combine(WorktreeRoot, path.Replace('/', Path.DirectorySeparatorChar))
            : null;

    /// <summary>
    /// <see cref="SubmoduleFolder"/> for a folder about to be opened or read: null too when the path is below a link
    /// (a junction named like a submodule would send git or a tab to another place), the disk read on a worker, never
    /// in the click's update. A refusal raises the warning toast "Not opened: the folder is below a link". UI thread
    /// to call.
    /// </summary>
    internal async Task<string?> SubmoduleFolderCheckedAsync(string path)
    {
        if (SubmoduleFolder(path) is not { } folder)
            return null;
        string root = WorktreeRoot;
        bool below = await Task.Run(() => RepoPath.IsBelowLink(root, path, leaf: true) || RepoPath.IsLinkEntry(folder)).ConfigureAwait(true);
        if (_disposed)
            return null;
        if (below)
        {
            WriteFailed?.Invoke(Warning("Not opened: the folder is below a link", DisplayText.Sanitize(path)));
            return null;
        }

        return folder;
    }

    /// <summary>
    /// Data was handed out (the drain): the submodules are read again when it carries another status or other refs than
    /// the last read followed (the Mac reads them with every status or refs read). UI thread.
    /// </summary>
    private void LoadSubmodulesAfter(GraphData data)
    {
        object? status = data.Snapshot.Status;
        object? refs = data.Refs;
        if (ReferenceEquals(status, _submoduleStatusSeen) && (refs is null || ReferenceEquals(refs, _submoduleRefsSeen)))
            return;
        _submoduleStatusSeen = status;
        if (refs is not null)
            _submoduleRefsSeen = refs;
        LoadSubmodules();
    }

    /// <summary>
    /// Reads the submodules off the UI thread (<see cref="SubmoduleReader.ListAsync"/> in the worktree's top folder;
    /// without <c>.gitmodules</c> no git runs and the list is empty), cancelling a read in flight, then hands them out
    /// (<see cref="SubmodulesChanged"/>) when they changed. A failed read is logged; it shows only while no list was
    /// read. UI thread.
    /// </summary>
    internal void LoadSubmodules()
    {
        if (_disposed || _runner is null)
            return;
        _submoduleRead?.Cancel();
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
        _submoduleRead = cancel;
        _ = ReadSubmodulesAsync(++_submoduleReads, cancel);
    }

    private async Task ReadSubmodulesAsync(int read, CancellationTokenSource cancel)
    {
        IReadOnlyList<Submodule>? list = null;
        string? failure = null;
        try
        {
            list = await Task.Run(() => ListSubmodulesAsync(cancel.Token), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception error)
        {
            Debug.WriteLine($"RepoTabSession: submodules not read: {error.GetType().Name}");
            failure = SubmoduleText(error);
        }
        finally
        {
            // Only its own read uses it: disposed once that read is over.
            if (ReferenceEquals(_submoduleRead, cancel))
                _submoduleRead = null;
            cancel.Dispose();
        }

        if (_disposed || read != _submoduleReads)
            return;
        bool changed;
        if (list is not null)
        {
            changed = _submodules is null || !_submodules.SequenceEqual(list) || _submodulesFailure is not null;
            _submodules = list;
            _submodulesFailure = null;
        }
        else
        {
            changed = _submodules is null && !string.Equals(failure, _submodulesFailure, StringComparison.Ordinal);
            if (changed)
                _submodulesFailure = failure;
        }

        if (!changed)
            return;
        try
        {
            SubmodulesChanged?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.SubmodulesChanged", error);
        }
    }

    /// <summary>The submodules of the worktree's top folder (<see cref="SubmoduleReader.ListAsync"/>). Off the UI
    /// thread; throws what the reader throws.</summary>
    private async Task<IReadOnlyList<Submodule>> ListSubmodulesAsync(CancellationToken ct)
    {
        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        IReadOnlyDictionary<string, string> @base = _base ?? throw new InvalidOperationException("git is not resolved yet");
        return await SubmoduleReader.ListAsync(runner, WorktreeRoot, @base, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The detail of the submodule at <paramref name="path"/> (readSubmoduleDetail at 888c259), off the UI thread: its
    /// entry of the list handed out (read here when none was), then in its checkout the recorded and checked-out commits
    /// (<see cref="SubmoduleReader.CommitsAsync"/>) and, when they differ, the commits between them
    /// (<see cref="SubmoduleReader.ChangeAsync"/>). Throws <see cref="SubmoduleOperationError"/>
    /// (<see cref="SubmoduleOperationErrorKind.NotASubmodule"/>) for a path the list does not have, what the reader
    /// throws, and <see cref="OperationCanceledException"/>. UI thread to call; the read runs off it.
    /// </summary>
    internal Task<SubmoduleDetail> ReadSubmoduleDetailAsync(string path, CancellationToken ct)
    {
        IReadOnlyList<Submodule>? listed = _submodules;
        return Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
            CancellationToken token = linked.Token;
            GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
            IReadOnlyDictionary<string, string> @base = _base ?? throw new InvalidOperationException("git is not resolved yet");
            IReadOnlyList<Submodule> list = listed ?? await ListSubmodulesAsync(token).ConfigureAwait(false);
            Submodule submodule = list.FirstOrDefault(each => string.Equals(each.Path, path, StringComparison.Ordinal))
                ?? throw new SubmoduleOperationError(SubmoduleOperationErrorKind.NotASubmodule, path);
            bool nested = SubmoduleDetail.IsNestedIn(path, list);
            if (submodule.State is not SubmoduleState.CheckedOut checkedOut
                || SubmoduleFolder(path) is not { } folder
                || RepoPath.IsBelowLink(WorktreeRoot, path, leaf: true)
                || RepoPath.IsLinkEntry(folder))
            {
                return new SubmoduleDetail(submodule, nested, null, null, null);
            }

            string recorded = submodule.RecordedCommit;
            string head = checkedOut.Head;
            IReadOnlyList<string> shas = submodule.IsMoved ? [recorded, head] : [recorded];
            IReadOnlyList<SubmoduleChange.Commit> found =
                await SubmoduleReader.CommitsAsync(runner, folder, @base, shas, token).ConfigureAwait(false);
            SubmoduleChange? change = submodule.IsMoved
                ? await SubmoduleReader.ChangeAsync(runner, folder, @base, recorded, head, token).ConfigureAwait(false)
                : null;
            return new SubmoduleDetail(
                submodule, nested, found.FirstOrDefault(commit => string.Equals(commit.Sha, recorded, StringComparison.Ordinal)),
                found.FirstOrDefault(commit => string.Equals(commit.Sha, head, StringComparison.Ordinal)), change);
        }, CancellationToken.None);
    }

    /// <summary>
    /// The pointer change of the submodule a diff target names (readSubmodulePointers, App/Repo/RepoSession.swift
    /// 4558-4614 at d4011a0), off the UI thread: a commit's or a stash's against its first parent (<c>diff-tree --raw</c>);
    /// a compare's between its two commits, or from its base to the working tree (the base's gitlink, <c>ls-tree</c>, to
    /// the checkout's HEAD); a WIP target's unstaged side (the index's gitlink to the checkout's HEAD, with the checkout's
    /// uncommitted files; one on the recorded commit has no pointer change: <c>From</c> equals <c>To</c>) or staged side
    /// (HEAD's gitlink to the index's, <c>diff-index --cached --raw</c>). In the submodule's checkout the commits between
    /// (<see cref="SubmoduleReader.ChangeAsync"/>, only for a real folder: <see cref="SubmoduleFolder"/> and the reader's
    /// own link checks). Null when git records no gitlink change there. Windows deviation: the Mac reads both WIP sides
    /// for one card each; a Windows WIP target is one side. Throws what the reader throws, and
    /// <see cref="OperationCanceledException"/>. The submodule list is read only for a WIP side and a compare against
    /// the working tree, whose pointer or checkout comes from it, afresh each time (as the Mac's WIP case does,
    /// RepoSession.swift 4678 at d4ecc67), never the one handed out, which may lag a moved checkout. A commit's, a
    /// stash's or a two-commit compare's card reads its gitlinks alone, its checkout found by the reader's own check
    /// (<see cref="SubmoduleReader.IsCheckout"/>: a real folder under the worktree, no link on the way, with its own
    /// <c>.git</c>), so a <c>.gitmodules</c> the list can't read never fails it (the Mac's commit case,
    /// RepoSession.swift 4666 at d4ecc67, reads no list either). Its <c>diff-tree</c> passes
    /// <c>--ignore-submodules=dirty</c> (Windows deviation: the Mac's has none), so git takes no submodule's ignore rule
    /// from <c>.gitmodules</c>: without it git parses that file on meeting a gitlink change and fails on a broken one.
    /// Any thread to call; the read runs off the UI thread.
    /// </summary>
    internal Task<SubmodulePointer?> ReadSubmodulePointerAsync(FileTarget target, CancellationToken ct)
    {
        return Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
            CancellationToken token = linked.Token;
            GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
            IReadOnlyDictionary<string, string> @base = _base ?? throw new InvalidOperationException("git is not resolved yet");
            string root = WorktreeRoot;
            Dictionary<string, string> env = await ReadEnvironmentAsync(root, token).ConfigureAwait(false);
            string path = target.File.Path;
            bool worktreeSide = target.Wip is not null || target.Compare is { Head: null };
            Submodule? submodule = null;
            if (worktreeSide)
            {
                IReadOnlyList<Submodule> list = await ListSubmodulesAsync(token).ConfigureAwait(false);
                submodule = list.FirstOrDefault(each => string.Equals(each.Path, path, StringComparison.Ordinal));
            }

            string? head = submodule?.State is SubmoduleState.CheckedOut checkedOut ? checkedOut.Head : null;

            // The folder, but not one below a link (this runs off the UI thread).
            string? Unlinked(string each) =>
                RepoPath.IsBelowLink(root, each, leaf: true) || SubmoduleFolder(each) is not { } own || RepoPath.IsLinkEntry(own)
                    ? null
                    : SubmoduleFolder(each);

            // ls-tree takes no "--": after its tree every word is a path, so "--" would list a file named so too.
            async Task<string> RawAsync(IReadOnlyList<string> args, IReadOnlyCollection<int>? allowed = null,
                bool separator = true)
            {
                string[] full = separator ? ["--literal-pathspecs", .. args, "--", path] : ["--literal-pathspecs", .. args, path];
                return (await runner.RunAsync(full, root, env, allowedExitCodes: allowed ?? [0], ct: token)
                    .ConfigureAwait(false)).Text;
            }

            (DiffSide Side, string? From, string? To, int Uncommitted)? side = null;
            if (target.Wip is DiffSide.Unstaged)
            {
                if (submodule is not null && head is not null)
                    side = (DiffSide.Unstaged, submodule.RecordedCommit, head, submodule.ChangeCount);
            }
            else if (target.Wip is DiffSide.Staged)
            {
                // An unborn HEAD (exit 128) has nothing staged against it to read.
                string raw = await RawAsync(
                    ["diff-index", "--cached", "-z", "--raw", "--no-abbrev", "--no-renames", "--ignore-submodules=dirty",
                     "--end-of-options", "HEAD"], [0, 128]).ConfigureAwait(false);
                if (Gitlinks(raw) is { } link)
                    side = (DiffSide.Staged, link.From, link.To, 0);
            }
            else if (target.Wip is null && target.Compare is { } compare)
            {
                if (compare.Head is { } compared)
                {
                    string raw = await RawAsync(
                        ["diff-tree", "-r", "-z", "--raw", "--no-abbrev", "--no-renames", "--ignore-submodules=dirty",
                         "--end-of-options", compare.Base, compared]).ConfigureAwait(false);
                    if (Gitlinks(raw) is { } link)
                        side = (DiffSide.Commit, link.From, link.To, 0);
                }
                else
                {
                    // Against the working tree: the base's gitlink to the checkout's HEAD (else the index's gitlink).
                    string tree = await RawAsync(["ls-tree", "-z", "--end-of-options", compare.Base], separator: false)
                        .ConfigureAwait(false);
                    string? from = TreeGitlink(tree);
                    string? to = head ?? submodule?.RecordedCommit;
                    if (from is not null || to is not null)
                        side = (DiffSide.Commit, from, to, 0);
                }
            }
            else if (target.Wip is null)
            {
                string raw = await RawAsync(
                    ["diff-tree", "-r", "-z", "--raw", "--no-abbrev", "--no-renames", "--root", "--diff-merges=first-parent",
                     "--no-commit-id", "--ignore-submodules=dirty", "--end-of-options", target.Commit]).ConfigureAwait(false);
                if (Gitlinks(raw) is { } link)
                    side = (DiffSide.Commit, link.From, link.To, 0);
            }

            if (side is not { } found)
                return null;
            string? folder = worktreeSide
                ? head is not null ? Unlinked(path) : null
                : Unlinked(path) is { } candidate && SubmoduleReader.IsCheckout(candidate, root) ? candidate : null;
            SubmoduleChange? change = folder is not null && found.To is { } movedTo
                && !string.Equals(found.From, movedTo, StringComparison.Ordinal)
                ? await SubmoduleReader.ChangeAsync(runner, folder, @base, found.From, movedTo, token).ConfigureAwait(false)
                : null;
            return new SubmodulePointer(found.Side, found.From, found.To, folder is not null, change, found.Uncommitted);
        }, CancellationToken.None);
    }

    /// <summary>The commits the first <c>--raw -z</c> record's gitlink points to before and after (null on a side with no
    /// gitlink: added, removed, or a type change); null when that record is no gitlink (RawDiffRecord.gitlinks at
    /// d4011a0). An all-zero id (the missing side) reads as none.</summary>
    internal static (string? From, string? To)? Gitlinks(string raw)
    {
        int end = raw.IndexOf('\0', StringComparison.Ordinal);
        string first = end < 0 ? raw : raw[..end];
        string[] fields = first.Split(' ');
        if (fields.Length < 5 || !fields[0].StartsWith(':'))
            return null;
        bool oldLink = fields[0] == ":" + GitlinkMode;
        bool newLink = fields[1] == GitlinkMode;
        if (!oldLink && !newLink)
            return null;
        return (oldLink ? ObjectId(fields[2]) : null, newLink ? ObjectId(fields[3]) : null);
    }

    /// <summary>The commit of the first <c>ls-tree -z</c> record when it is a gitlink; null otherwise.</summary>
    private static string? TreeGitlink(string tree)
    {
        int end = tree.IndexOf('\0', StringComparison.Ordinal);
        string first = end < 0 ? tree : tree[..end];
        int tab = first.IndexOf('\t', StringComparison.Ordinal);
        string[] fields = (tab < 0 ? first : first[..tab]).Split(' ');
        return fields.Length == 3 && fields[0] == GitlinkMode && fields[1] == "commit" ? ObjectId(fields[2]) : null;
    }

    private const string GitlinkMode = "160000";

    /// <summary><paramref name="id"/> when it is a full object id that is not all zeros; null otherwise.</summary>
    private static string? ObjectId(string id) =>
        GitOperations.IsObjectID(id) && id.Any(c => c != '0') ? id : null;

    /// <summary>A failed submodule read's or write's words for display: git's own (its URL userinfo removed), else
    /// Histq's; raw for the rest (sanitize to show).</summary>
    internal static string SubmoduleText(Exception error) =>
        DisplayText.RedactUrlCredentials(error switch
        {
            GitError git => string.IsNullOrWhiteSpace(git.StderrTail) ? "git failed." : git.StderrTail,
            InvalidOperationException => "Histq is still reading this repository. Try again in a moment.",
            _ => error.Message,
        });

    /// <summary>Why <paramref name="name"/> cannot be a submodule's branch (<see cref="GitOperations.ValidateBranchNameAsync"/>,
    /// Core's words, raw), or null when it can (or when the check could not run: Core checks it again before git runs).
    /// The submodule forms' submit check (validate(.branch) at 888c259). Never throws. UI thread; returns there.</summary>
    internal async Task<string?> BranchNameProblemAsync(string name)
    {
        if (_disposed || _runner is not { } runner || _base is null)
            return null;
        try
        {
            return await Task.Run(async () =>
            {
                Dictionary<string, string> env = await ReadEnvironmentAsync(_path, _cancel.Token).ConfigureAwait(false);
                try
                {
                    await new GitOperations(runner, _path, env).ValidateBranchNameAsync(name).ConfigureAwait(false);
                    return null;
                }
                catch (GitOperationError error)
                {
                    return error.Message;
                }
            }, CancellationToken.None);
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException)
                CrashLog.Recovered("RepoTabSession submodule branch check (not run)", error);
            return null;
        }
    }

    // Writes (the submodule menus, the card's menu, the forms and the detail's buttons). Paths and URLs are raw: Core
    // checks them again before git runs, and the toasts sanitize the titles.

    /// <summary>Update (<paramref name="initialize"/> false) or Initialize the submodules at <paramref name="paths"/>
    /// (empty = all), nested ones too, titled "Update submodule &lt;path&gt;", "Initialize submodule &lt;path&gt;" or
    /// "Update submodules". It may fetch: the profile's tokens, and the tab's profile is needed. True when it went
    /// through.</summary>
    internal Task<bool> UpdateSubmodulesAsync(IReadOnlyList<string> paths, bool initialize)
    {
        string title = paths.Count == 1
            ? $"{(initialize ? "Initialize" : "Update")} submodule {paths[0]}"
            : "Update submodules";
        return RunSubmoduleAsync(
            new RepoOperation(title) { ShowsSuccess = true, IsNetwork = true, NeedsProfile = true, Hint = SubmoduleHint },
            (ops, ct) => ops.UpdateSubmodulesAsync(paths, initialize, recursive: true, ct));
    }

    /// <summary>Sync URL (one path: "Sync submodule URL &lt;path&gt;") or Sync All (empty: "Sync submodule URLs"): the
    /// URLs of <c>.gitmodules</c> copied into the config and each submodule's remote. True when it went through.</summary>
    internal Task<bool> SyncSubmodulesAsync(IReadOnlyList<string> paths) =>
        RunSubmoduleAsync(
            new RepoOperation(paths.Count == 1 ? "Sync submodule URL " + paths[0] : "Sync submodule URLs")
            {
                ShowsSuccess = true,
                Hint = SubmoduleHint,
            },
            (ops, ct) => ops.SyncSubmodulesAsync(paths, ct));

    /// <summary>Add Submodule: the repository at <paramref name="url"/> cloned at <paramref name="path"/> (staged), on
    /// <paramref name="branch"/> (null: the remote's default), with its own submodules when
    /// <paramref name="recursive"/>; titled "Add submodule &lt;path&gt;". True when it went through.</summary>
    internal Task<bool> AddSubmoduleAsync(string url, string path, string? branch, bool recursive) =>
        RunSubmoduleAsync(
            new RepoOperation("Add submodule " + path)
            {
                ShowsSuccess = true, IsNetwork = true, NeedsProfile = true, Hint = SubmoduleHint,
            },
            (ops, ct) => ops.AddSubmoduleAsync(url, path, branch, recursive, ct));

    /// <summary>What <see cref="RemoveSubmoduleAsync"/> did.</summary>
    internal enum RemoveSubmoduleOutcome
    {
        Removed,

        /// <summary>git refused it: the submodule has local modifications (its failure toast shown, with the Mac's
        /// hint). Remove Anyway runs it again with force once confirmed.</summary>
        HasChanges,

        Failed,
    }

    /// <summary>
    /// Removes the submodule at <paramref name="path"/> (its folder, its clone in <c>.git/modules</c>; the removal
    /// staged), titled "Remove submodule &lt;path&gt;"; <paramref name="force"/> loses its local changes (pass it only
    /// once the user confirmed). A remove git refuses for "local modifications" is
    /// <see cref="RemoveSubmoduleOutcome.HasChanges"/>, its toast led by the Mac's hint. One refused because
    /// <c>.gitmodules</c> has unstaged changes (git's "please stage your changes to .gitmodules") gets its own hint
    /// first and is <see cref="RemoveSubmoduleOutcome.Failed"/>: Remove Anyway would be refused the same way (M6
    /// follow-up; the Mac matches "local modifications" only). UI thread; returns there.
    /// </summary>
    internal async Task<RemoveSubmoduleOutcome> RemoveSubmoduleAsync(string path, bool force)
    {
        bool hasChanges = false;
        bool gitmodulesUnstaged = false;
        var operation = new RepoOperation("Remove submodule " + path)
        {
            ShowsSuccess = true,
            // Set by the refusal below before the runner's catch asks.
            Hint = error => gitmodulesUnstaged
                ? ".gitmodules has unstaged changes. Stage or discard them, then remove the submodule again."
                : hasChanges
                ? "The submodule has uncommitted changes, untracked files or commits not recorded here."
                : SubmoduleHint(error),
        };
        bool done = await RunSubmoduleAsync(operation, async (ops, ct) =>
        {
            try
            {
                await ops.RemoveSubmoduleAsync(path, force, ct).ConfigureAwait(false);
            }
            catch (GitError error) when (error.StderrTail.Contains(
                "stage your changes to .gitmodules", StringComparison.OrdinalIgnoreCase))
            {
                gitmodulesUnstaged = true;
                throw;
            }
            catch (GitError error) when (!force
                && error.StderrTail.Contains("local modifications", StringComparison.Ordinal))
            {
                hasChanges = true;
                throw;
            }
        });
        return done ? RemoveSubmoduleOutcome.Removed
            : hasChanges ? RemoveSubmoduleOutcome.HasChanges
            : RemoveSubmoduleOutcome.Failed;
    }

    /// <summary>Set URL…: the URL of the submodule at <paramref name="path"/> in <c>.gitmodules</c>, synced into the
    /// config, titled "Set the URL of submodule &lt;path&gt;". True when it went through.</summary>
    internal Task<bool> SetSubmoduleUrlAsync(string path, string url) =>
        RunSubmoduleAsync(
            new RepoOperation("Set the URL of submodule " + path) { ShowsSuccess = true, Hint = SubmoduleHint },
            (ops, ct) => ops.SetSubmoduleUrlAsync(path, url, ct));

    /// <summary>Set Branch…: the branch the submodule at <paramref name="path"/> follows (empty: the remote's default),
    /// titled "Set the branch of submodule &lt;path&gt; to &lt;branch&gt;" or "Follow the default branch in submodule
    /// &lt;path&gt;". True when it went through.</summary>
    internal Task<bool> SetSubmoduleBranchAsync(string path, string branch) =>
        RunSubmoduleAsync(
            new RepoOperation(branch.Length == 0
                ? "Follow the default branch in submodule " + path
                : $"Set the branch of submodule {path} to {branch}")
            {
                ShowsSuccess = true,
            },
            (ops, ct) => ops.SetSubmoduleBranchAsync(path, branch, ct));

    /// <summary>Stage New Pointer: the submodule's checked-out commit recorded in the index, titled "Stage submodule
    /// pointer &lt;path&gt;". True when it went through.</summary>
    internal Task<bool> StageSubmodulePointerAsync(string path) =>
        RunSubmoduleAsync(
            new RepoOperation("Stage submodule pointer " + path)
            {
                Busy = [new WriteKey(WriteAction.Stage, path)],
                ShowsSuccess = true,
            },
            (ops, ct) => ops.StageAsync([path], ct));

    /// <summary>A submodule write through <see cref="RunAsync(RepoOperation, Func{GitOperations, CancellationToken, Task})"/>,
    /// then the submodules read again (a sync or a URL changes no status the refresh would hand out).</summary>
    private async Task<bool> RunSubmoduleAsync(RepoOperation operation, Func<GitOperations, CancellationToken, Task> write)
    {
        bool done = await RunAsync(operation, write);
        LoadSubmodules();
        return done;
    }

    /// <summary>The submodule writes' own hint (FailureHints.hint at 888c259): a sign-in refusal, git's or one among the
    /// failed submodules' messages, gets the sign-in hint with the submodule note; null otherwise (the runner's
    /// <see cref="FailureHint"/> then maps the rest). The Clone dialog's submodule warning adds it too.</summary>
    internal static string? SubmoduleHint(Exception error) => error switch
    {
        GitError { Kind: GitErrorKind.Auth } => AuthHint + " " + SubmoduleAuthHint,
        SubmoduleUpdateFailure update when update.Failures.Any(failure => IsAuthMessage(failure.Message)) =>
            AuthHint + " " + SubmoduleAuthHint,
        _ => null,
    };

    /// <summary>git's sign-in refusals in a message kept as text (isAuthMessage at 888c259).</summary>
    private static bool IsAuthMessage(string message)
    {
        string text = message.ToLowerInvariant();
        return new[]
        {
            "permission denied (publickey", "authentication failed", "could not read username", "could not read password",
            "terminal prompts disabled", "invalid username or password",
        }.Any(phrase => text.Contains(phrase, StringComparison.Ordinal));
    }

    // Auto-update after a write that moved HEAD.

    /// <summary>
    /// HEAD's gitlinks before a write that may move them (recordedSubmodules at 888c259): null when
    /// <see cref="PrefKey.AutoUpdateSubmodules"/> is off, without <c>.gitmodules</c> in <paramref name="root"/>, or when
    /// the read failed (no update then). Off the UI thread (it reads the preferences); a cancellation is thrown.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>?> RecordedSubmodulesAsync(
        GitRunner runner, string root, CancellationToken ct)
    {
        try
        {
            if (!_preferences.Get<bool>(PrefKey.AutoUpdateSubmodules) || _base is not { } @base
                || !File.Exists(Path.Combine(root, ".gitmodules")))
            {
                return null;
            }

            return await SubmoduleReader.RecordedAsync(runner, root, @base, "HEAD", ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Debug.WriteLine($"RepoTabSession: the submodules' recorded commits are not read: {error.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// After a write that went through and moved this repository's pointers (autoUpdateSubmodules at 888c259): unless an
    /// operation is now in progress or files are conflicted (read again here, off the UI thread), the clean submodules
    /// still on the commit recorded in <paramref name="before"/> move to the one recorded now, as an operation of its own
    /// ("Updating submodules" in the footer; the profile's tokens, as an update gets them; the last operation's
    /// not-undoable reason kept). Its toasts name the submodules updated, those left alone and why, and those that failed;
    /// never a failure of the write. Never throws. UI thread; returns there.
    /// </summary>
    private async Task AutoUpdateSubmodulesAfterAsync(IReadOnlyDictionary<string, string> before)
    {
        try
        {
            if (_disposed || !await Task.Run(MayAutoUpdateAsync, CancellationToken.None) || _disposed)
                return;
            var operation = new RepoOperation("Updating submodules") { IsNetwork = true, NotUndoable = _lastNotUndoable };
            OperationResult<SubmoduleAutoUpdate> result = await RunAsync(operation, (ops, ct) =>
                ops.AutoUpdateSubmodulesAsync(
                    before, _base ?? throw new InvalidOperationException("git is not resolved yet"), ct));
            LoadSubmodules();
            if (!result.Done || result.Value is not { } update || _disposed)
                return;
            int updated = update.Updated.Count;
            if (updated > 0)
                OperationSucceeded?.Invoke($"Updated {Count(updated, "submodule")}", Listed(update.Updated, ", "));
            if (update.Skipped.Count > 0)
            {
                WriteFailed?.Invoke(Warning($"{Count(update.Skipped.Count, "submodule")} not updated",
                    Listed([.. update.Skipped.Select(SkipReason)], "\n")));
            }

            if (update.Failed.Count > 0)
            {
                List<string> lines = [.. update.Failed.Select(failure =>
                {
                    string first = DisplayText.RedactUrlCredentials(failure.Message).Trim().Split('\n')[0].Trim();
                    string message = first.Length == 0 ? "git failed." : first;
                    return failure.Path.Length == 0
                        ? "The repository's submodule list could not be read: " + message
                        : $"{failure.Path}: {message}";
                })];
                WriteFailed?.Invoke(Warning("Updating submodules failed", Listed(lines, "\n")));
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession submodule auto-update (not run)", error);
        }
    }

    /// <summary>The auto-update may run: <c>.gitmodules</c> is there and no operation is in progress nor any file
    /// conflicted, as read now. Off the UI thread; false when it cannot be read.</summary>
    private async Task<bool> MayAutoUpdateAsync()
    {
        try
        {
            if (_runner is not { } runner)
                return false;
            string root = WorktreeRoot;
            if (!File.Exists(Path.Combine(root, ".gitmodules")))
                return false;
            Dictionary<string, string> env = await ReadEnvironmentAsync(root, _cancel.Token).ConfigureAwait(false);
            RepoState.Snapshot state = await RepoState.ReadAsync(runner, root, env, _cancel.Token).ConfigureAwait(false);
            return !state.IsOperationInProgress && state.ConflictedPaths.Count == 0;
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException)
                Debug.WriteLine($"RepoTabSession: no submodule auto-update: {error.GetType().Name}");
            return false;
        }
    }

    /// <summary>"vendor/moved has new commits" (skipReason at 888c259).</summary>
    private static string SkipReason(SubmoduleAutoUpdate.Skip skipped) => skipped.Reason switch
    {
        SubmoduleAutoUpdate.Reason.Moved => skipped.Path + " has new commits",
        SubmoduleAutoUpdate.Reason.OnBranch onBranch => $"{skipped.Path} is on branch {onBranch.Branch}, use Update",
        SubmoduleAutoUpdate.Reason.Dirty => skipped.Path + " has uncommitted changes",
        SubmoduleAutoUpdate.Reason.UpdateMode mode => $"{skipped.Path} uses update mode {mode.Mode}",
        _ => skipped.Path + " is new",
    };

    /// <summary>The items joined with <paramref name="separator"/> (listed at 888c259): all of them up to six, else the
    /// first five and "and N more", so a warning's six lines hold them.</summary>
    private static string Listed(IReadOnlyList<string> items, string separator)
    {
        if (items.Count <= 6)
            return string.Join(separator, items);
        return string.Join(separator, items.Take(5))
            + separator + string.Create(CultureInfo.InvariantCulture, $"and {items.Count - 5} more");
    }

    /// <summary>"1 submodule", "3 submodules".</summary>
    private static string Count(int value, string noun) =>
        value == 1 ? "1 " + noun : string.Create(CultureInfo.InvariantCulture, $"{value} {noun}s");
}
